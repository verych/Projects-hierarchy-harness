using System.Text;
using System.Text.Json;
using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Runtime;

/// <summary>
/// Personal compaction of one agent's history with its own provider in a separate stateless request.
/// It never mixes contexts: input is only this agent's previous summary and its own entries.
/// One attempt per turn; failure blocks the run instead of looping.
/// </summary>
public sealed class ContextCompactor(IHarnessStore store, RuntimeLog log)
{
    /// <summary>Kinds of a failed compaction call that are worth the normal bounded retry (the history itself is fine).</summary>
    private static readonly FailureKind[] Transient = [FailureKind.NetworkUnavailable, FailureKind.RateLimited, FailureKind.ProcessCrashed, FailureKind.ExecutionTimeout];

    /// <summary>Upper size of one summary request; older history beyond it is folded by the next portion.</summary>
    public const int MaxInputChars = 40_000;

    public async Task<ProviderFailure?> CompactAsync(TurnPlan plan, CancellationToken ct)
    {
        var candidates = plan.Context.CompactionCandidates;
        if (!plan.Config.Context.CompressionEnabled)
            return new(FailureKind.ProviderError, "Контекст превышает лимит, а сжатие отключено в настройках сотрудника.");
        if (candidates.Count == 0)
            return new(FailureKind.ProviderError, "Контекст превышает лимит даже без старой истории: уменьшите инструкции или увеличьте лимит.");

        // A summary of earlier tasks is not folded in: the new one describes only the task of this run.
        var (latest, previous) = store.Read(s =>
        {
            var last = s.History.GetLatestSummary(plan.Run.AgentId);
            var ofTask = last is not null && s.Tickets.Get(plan.Run.TicketId) is { } t && s.Tickets.Get(t.RootTicketId) is { } root
                && ContextBuilder.SummaryOfTask(last, root);
            return (last, ofTask ? last : null);
        });
        var input = new StringBuilder();
        if (previous is not null)
            input.AppendLine("Предыдущая сводка:").AppendLine(previous.Content).AppendLine();
        input.AppendLine("Записи истории:");
        // A summary needs the gist of a huge entry (an article, a report), not its full text. A long-lived employee's
        // history is folded in portions of the oldest entries: one giant request is what networks and proxies drop.
        var chosen = new List<AgentHistoryEntry>();
        foreach (var e in candidates)
        {
            var text = e.Content.Length <= ContextBuilder.SqueezeEntryChars ? e.Content
                : e.Content[..2000] + $"\n...[сокращено для сводки, всего {e.Content.Length} символов]...\n" + e.Content[^500..];
            var line = $"#{e.Id} {e.Kind}: {text}";
            if (chosen.Count > 0 && input.Length + line.Length > MaxInputChars)
                break;
            input.AppendLine(line);
            chosen.Add(e);
        }
        candidates = chosen;

        var result = await plan.Provider.RunTurnAsync(new ProviderTurnRequest
        {
            AgentId = plan.Run.AgentId, RunId = plan.Run.Id, Profile = plan.Profile, ModelId = plan.Config.ModelId,
            SystemPrompt = AgentProtocol.CompactionPrompt,
            Messages = [new ProviderMessage("user", input.ToString())], NewMessages = [],
            ResponseSchemaJson = AgentProtocol.SummarySchema, WorkingDirectory = "", Timeout = TimeSpan.FromSeconds(plan.Config.Run.StepTimeoutSeconds),
        }, null, ct);

        var summary = result.Success ? ReadSummary(result.OutputJson) : null;
        if (summary is null)
            return new(result.Failure is { Kind: var kind } && Transient.Contains(kind) ? kind : FailureKind.ProviderError,
                "Сжатие контекста не удалось: " + (result.Failure?.Evidence ?? "ответ без поля summary"), result.Failure?.RetryAfter);

        store.Write(s =>
        {
            s.History.InsertSummary(new AgentSummary
            {
                Id = Guid.NewGuid(), AgentId = plan.Run.AgentId, Version = (latest?.Version ?? 0) + 1,
                CoversFromEntryId = previous?.CoversFromEntryId ?? candidates[0].Id, CoversToEntryId = candidates[^1].Id,
                Content = log.Masker.Apply(summary), IsEstimate = true, CreatedAt = s.Now,
            });
            TurnPlanner.SupersedeSession(s, plan.Session?.Id);
            return log.Emit(s, EventScope.Of(plan.Run), EventTypes.ContextCompacted,
                $"Личная история сжата: записи #{candidates[0].Id}..#{candidates[^1].Id}", detail: EventDetail.Detailed,
                details: new { from = candidates[0].Id, to = candidates[^1].Id, estimateTokens = plan.Context.EstimatedTokens });
        });
        return null;
    }

    private static string? ReadSummary(string? json)
    {
        if (json is null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("summary", out var v) && v.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
