using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Test;

/// <summary>
/// Rule-based stand-in for a model, reconstructed only from the agent's own logical context:
/// a manager delegates one sub-ticket per direct report, answers questions, accepts reports,
/// reassigns failed work and reports up; a leaf submits a result. Markers in private instructions
/// simulate problems: [test:fail=RateLimited], [test:hang], [test:question], [test:slow=ms].
/// </summary>
public static partial class DemoBehavior
{
    public static async Task<ProviderTurnResult> RespondAsync(ProviderTurnRequest r, CancellationToken ct)
    {
        if (r.ResponseSchemaJson.Contains("\"summary\"", StringComparison.Ordinal))
            return Ok(JsonSerializer.Serialize(new { summary = "Сводка (тест): " + Shorten(r.Messages.LastOrDefault()?.Content ?? "", 400) }));
        if (Marker(r.SystemPrompt, "slow") is { } slow && int.TryParse(slow, out var ms))
            await Task.Delay(ms, ct);
        if (r.SystemPrompt.Contains("[test:hang]", StringComparison.Ordinal))
            await Task.Delay(Timeout.Infinite, ct);
        if (Marker(r.SystemPrompt, "fail") is { } kind && Enum.TryParse<FailureKind>(kind, out var failure))
            return ProviderTurnResult.Fail(failure, $"Имитация сбоя {failure} (тестовый провайдер)");

        var state = DemoState.From(r);
        return Ok(JsonSerializer.Serialize(new { commands = Decide(r, state), note = "тестовый провайдер" }));
    }

    private static List<object> Decide(ProviderTurnRequest r, DemoState st)
    {
        var commands = new List<object>();
        var n = 0;
        object Cmd(string op, object payload) => new { commandId = $"{r.RunId:N}-{st.Turn}-{n++}", operation = op, payload };

        foreach (var q in st.QuestionsFromChildren)
            commands.Add(Cmd("SendChildMessage", new { ticketId = q, text = "Ответ руководителя (тест): продолжай по брифу." }));
        foreach (var rep in st.ReportsFromChildren)
            commands.Add(Cmd("AcceptResult", new { ticketId = rep, comment = "Принято (тест)" }));
        foreach (var f in st.FailedChildren)
        {
            var alternative = st.Reports.FirstOrDefault(c => c != st.AssigneeOf.GetValueOrDefault(f) && !st.FailedAgents.Contains(c));
            commands.Add(alternative != Guid.Empty
                ? Cmd("ReassignTicket", new { ticketId = f, newAssigneeAgentId = alternative, reason = "Сбой исполнителя (тест)" })
                : Cmd("CancelTicket", new { ticketId = f, reason = "Сбой исполнителя, замены нет (тест)" }));
        }
        if (commands.Count > 0)
            return commands;

        if (st.Reports.Count > 0 && !st.Delegated)
        {
            foreach (var child in st.Reports)
                commands.Add(Cmd("CreateChildTicket", new
                {
                    assigneeAgentId = child, title = $"Часть задачи: {st.Title}", description = $"Выполни свою часть: {st.Title}",
                    acceptanceCriteria = "Отчёт о выполнении",
                }));
            return commands;
        }
        if (st.Delegated && st.OpenChildren > 0)
            return commands; // wait for reports
        if (!st.Delegated && r.SystemPrompt.Contains("[test:question]", StringComparison.Ordinal) && !st.GotAnswer)
            return st.AskedQuestion ? commands : [Cmd("SendParentMessage", new { kind = "Question", text = "Уточните приоритет (тест)?" })];
        commands.Add(Cmd("SubmitReport", new
        {
            result = st.Delegated ? $"Итог по \"{st.Title}\": подзадачи выполнены (тест)." : $"Готово: {st.Title} (тестовый провайдер).",
            waivedChildTicketIds = st.CancelledChildren,
        }));
        return commands;
    }

    private static ProviderTurnResult Ok(string json) => new() { Success = true, OutputJson = json };

    private static string? Marker(string prompt, string name)
    {
        var m = Regex.Match(prompt, @"\[test:" + name + @"=([A-Za-z0-9]+)\]");
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static string Shorten(string s, int max) => s.Length <= max ? s : s[..max];

    [GeneratedRegex(@"agentId=([0-9a-fA-F-]{36})")]
    internal static partial Regex AgentIdPattern();

    [GeneratedRegex(@"\[Входящее \| от: (?<from>[^|]+) \| тикет: (?<ticket>[0-9a-fA-F-]{36}) ""(?<title>[^""]*)"" \| вид: (?<kind>\w+)\]")]
    internal static partial Regex InboundPattern();
}
