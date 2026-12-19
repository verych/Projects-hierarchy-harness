using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Runtime;

/// <summary>
/// Stores the model output in the agent's own history, executes its commands one by one and decides
/// the next state: another turn, Waiting (slot released) or Completed.
/// </summary>
public sealed class TurnOutcomeHandler(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, CommandProcessor processor)
{
    private const int MaxCommandsPerTurn = 20;

    /// <summary>Returns true when the run should take another turn right away.</summary>
    public async Task<bool> HandleAsync(TurnPlan plan, ProviderTurnResult result, Tools.ToolSession? tools, CancellationToken stopToken)
    {
        var output = log.Masker.Apply(result.OutputJson ?? "");
        var turnLog = tools?.TurnLog ?? [];
        store.Write(s =>
        {
            if (turnLog.Count > 0)
            {
                // In-turn calls (MCP, HTTP) become part of the agent's own history before its answer, so a
                // new provider session or a stateless model still knows what it read and changed.
                s.History.Insert(new AgentHistoryEntry
                {
                    AgentId = plan.Run.AgentId, Kind = HistoryKind.CommandResult, TicketId = plan.Run.TicketId, RunId = plan.Run.Id,
                    Content = log.Masker.Apply(RuntimeLog.Truncate(JsonSerializer.Serialize(turnLog.Select(c => new
                    {
                        c.CommandId, c.Operation, ok = c.Ok, result = RuntimeLog.Truncate(c.ResultJson, 20_000),
                    }), CommandJson.Options), 200_000)),
                    CreatedAt = s.Now,
                });
            }
            var entryId = s.History.Insert(new AgentHistoryEntry
            {
                AgentId = plan.Run.AgentId, Kind = HistoryKind.ModelOutput, TicketId = plan.Run.TicketId, RunId = plan.Run.Id,
                Content = output, CreatedAt = s.Now,
            });
            UpdateSession(s, plan, result, entryId);
            s.Settings.UpsertAvailability(new AvailabilitySnapshot(plan.AccountKey, Availability.Available, "Последний ответ получен", s.Now));
            return log.Emit(s, EventScope.Of(plan.Run), EventTypes.AgentWorking, "Ответ модели получен", detail: EventDetail.Detailed,
                details: new { inputTokens = result.Usage?.InputTokens, outputTokens = result.Usage?.OutputTokens, costUsd = result.Usage?.CostUsd, authMode = result.AuthMode });
        });

        var (commands, parseError) = Parse(output);
        var results = new List<object>();
        var again = parseError is not null;
        var awaitingApproval = false;
        if (parseError is not null)
            results.Add(new { error = parseError });

        var ctx = new RunContext(plan.Run, store.Read(s => s.Teams.GetAgent(plan.Run.AgentId))!);
        foreach (var cmd in commands)
        {
            if (stopToken.IsCancellationRequested)
            {
                results.Add(new { cmd.CommandId, skipped = "запуск останавливается: команда не выполнена" });
                continue;
            }
            var outcome = await processor.ExecuteAsync(ctx, cmd, stopToken, tools, requireSession: true);
            if (outcome.Ok && !outcome.Replayed && !Operations.ReadOnly.Contains(cmd.Operation) && !NotProgress.Contains(cmd.Operation))
                TurnPlanner.NoteProgress(plan.Run.Id);
            again |= !outcome.Ok || Operations.ReadOnly.Contains(cmd.Operation);
            awaitingApproval |= outcome.AwaitingApproval;
            results.Add(new { cmd.CommandId, cmd.Operation, ok = outcome.Ok, replayed = outcome.Replayed, result = JsonSerializer.Deserialize<JsonElement>(outcome.ResultJson) });
            if (outcome.OutcomeUnknown)
                throw new HarnessException("OutcomeUnknown", outcome.Error ?? "Неизвестный исход инструмента: требуется сверка.");
            if (outcome.AwaitingApproval)
            {
                results.Add(new { note = "Ожидание подтверждения: последующие команды этого ответа не выполнялись." });
                break;
            }
        }

        return store.Write(s => Decide(s, plan, commands.Count, results, again, awaitingApproval));
    }

    private bool Decide(IDataSession s, TurnPlan plan, int commandCount, List<object> results, bool again, bool awaitingApproval)
    {
        var run = s.Runs.Get(plan.Run.Id)!;
        var ticket = s.Tickets.Get(run.TicketId)!;
        var outstanding = Outstanding(s, run, ticket);
        // An MCP/HTTP call may have asked for approval inside the turn: the run waits without a slot.
        awaitingApproval |= s.Tools.ListWaitingInvocations(run.Id).Count > 0;
        if (!again && outstanding is null && ticket.Status is TicketStatus.InProgress)
        {
            // Nothing to wait for: waiting would hang forever, so the agent takes another turn (bounded by MaxTurns).
            var waiting = s.Tickets.ListChildren(ticket.Id).Where(c => NeedsManager(s, c)).ToList();
            if (waiting.Count > 0)
                results.Add(new { note = "Подзадачи ждут твоего решения, кроме тебя их никто не сдвинет: " +
                    string.Join("; ", waiting.Select(c => c.Status == TicketStatus.Review
                        ? $"{c.Id} \"{c.Title}\" сдана - прими (AcceptResult с criteriaCheck) или верни (RequestChanges)"
                        : $"{c.Id} \"{c.Title}\" остановлена ({c.BlockReason}) - RequestRetry, ReassignTicket или CancelTicket")) + "." });
            else if (commandCount == 0)
                results.Add(new { note = "Ты не дал ни одной команды. Сдай результат (SubmitReport), поручи работу или задай вопрос руководителю." });
            again = true;
        }
        if (results.Count > 0)
        {
            s.History.Insert(new AgentHistoryEntry
            {
                AgentId = run.AgentId, Kind = HistoryKind.CommandResult, TicketId = run.TicketId, RunId = run.Id,
                Content = log.Masker.Apply(JsonSerializer.Serialize(results, CommandJson.Options)), CreatedAt = s.Now,
            });
        }
        if (run.Status != RunStatus.Running)
            return false; // pause/cancel requested meanwhile: the executor loop observes it and stops
        if (ticket.Status is TicketStatus.Review or TicketStatus.Done || ticket.IsTerminal)
        {
            lifecycle.SetStatus(s, run, RunStatus.Completed, "Результат сдан");
            return false;
        }
        if (awaitingApproval)
        {
            lifecycle.SetStatus(s, run, RunStatus.Waiting, "Ждёт подтверждения пользователя");
            return false;
        }
        if (again && ticket.Status != TicketStatus.Blocked)
            return true;
        lifecycle.SetStatus(s, run, RunStatus.Waiting, outstanding ?? (ticket.Status == TicketStatus.Blocked ? "Задача заблокирована" : "Ждёт сообщений"));
        return false;
    }

    /// <summary>What the agent legitimately waits for: open sub-tickets or an unanswered question to its manager.</summary>
    /// <summary>A sub-ticket that does not move until its manager decides: handed in, or stopped with no retry or action pending.</summary>
    private static bool NeedsManager(IDataSession s, Ticket c) =>
        c.Status == TicketStatus.Review
        || c.Status == TicketStatus.Blocked && s.Tickets.GetAction(c.Id) is null
            && c.BlockReason?.StartsWith("Участник:", StringComparison.Ordinal) != true // a hold the manager set on purpose
            && !s.Runs.ListByTicket(c.Id).Any(r => r.Status is RunStatus.RetryPending or RunStatus.Queued or RunStatus.Running);

    /// <summary>Commands that only look or talk: a turn of them alone is not progress (a model can repeat them forever).</summary>
    private static readonly HashSet<string> NotProgress =
        ["fs_stat", "fs_list", "fs_read", "fs_search", Operations.SendParentMessage, Operations.SendChildMessage, Operations.SetPlan, Operations.SetBlocked];

    public static string? Outstanding(IDataSession s, AgentRun run, Ticket ticket)
    {
        // Only work still moving with a subordinate is waited for. A sub-ticket handed in or stopped without a retry waits for
        // this agent, not the other way round: sleeping on it would leave both waiting for each other.
        if (s.Tickets.ListChildren(ticket.Id).Any(c => !c.IsTerminal && !NeedsManager(s, c)))
            return "Ждёт подчинённых";
        var last = s.Messages.ListByTicket(ticket.Id).LastOrDefault(m => m.AssignmentEpoch == ticket.AssignmentEpoch);
        if (last is { Kind: MessageKind.Question } && last.SenderAgentId == run.AgentId)
            return "Ждёт ответа руководителя";
        return null;
    }

    private static void UpdateSession(IDataSession s, TurnPlan plan, ProviderTurnResult result, long modelOutputEntryId)
    {
        if (plan.Session is null || s.Runs.GetSession(plan.Session.Id) is not { } session || session.AgentId != plan.Run.AgentId)
            return;
        session.ProviderSessionId = result.ProviderSessionId ?? session.ProviderSessionId ?? plan.Session.Id.ToString();
        session.LastSentEntryId = modelOutputEntryId;
        session.UpdatedAt = s.Now;
        s.Runs.UpdateSession(session);
    }

    internal static (List<AgentCommand> Commands, string? Error) Parse(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (!doc.RootElement.TryGetProperty("commands", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return ([], "Ответ не по протоколу: нужен объект с массивом commands.");
            if (arr.GetArrayLength() > MaxCommandsPerTurn)
                return ([], $"Слишком много команд за ход (максимум {MaxCommandsPerTurn}).");
            var list = new List<AgentCommand>();
            foreach (var c in arr.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object)
                    return ([], "Каждая команда должна быть объектом.");
                var id = c.TryGetProperty("commandId", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : "";
                var op = c.TryGetProperty("operation", out var opEl) && opEl.ValueKind == JsonValueKind.String ? opEl.GetString()! : "";
                var payload = c.TryGetProperty("payload", out var p) ? p.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                long? expected = c.TryGetProperty("expectedVersion", out var ev) && ev.ValueKind == JsonValueKind.Number ? ev.GetInt64() : null;
                list.Add(new AgentCommand(id, op, payload, expected));
            }
            return (list, null);
        }
        catch (JsonException)
        {
            return ([], "Ответ не является корректным JSON: команды не выполнены.");
        }
    }
}
