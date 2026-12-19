using System.Text.Json;
using Harness.Core.Providers;

namespace Harness.Providers.Test;

/// <summary>State of the demo agent derived from its own context only (no access to anything else).</summary>
internal sealed class DemoState
{
    public int Turn { get; private set; }
    public string Title { get; private set; } = "";
    public List<Guid> Reports { get; } = [];
    public bool Delegated { get; private set; }
    public int OpenChildren { get; private set; }
    public bool AskedQuestion { get; private set; }
    public bool GotAnswer { get; private set; }
    public List<Guid> QuestionsFromChildren { get; } = [];
    public List<Guid> ReportsFromChildren { get; } = [];
    public List<Guid> FailedChildren { get; } = [];
    public List<Guid> CancelledChildren { get; } = [];
    public HashSet<Guid> FailedAgents { get; } = [];
    public Dictionary<Guid, Guid> AssigneeOf { get; } = [];

    public static DemoState From(ProviderTurnRequest r)
    {
        var st = new DemoState();
        foreach (var m in DemoBehavior.AgentIdPattern().Matches(r.SystemPrompt).Cast<System.Text.RegularExpressions.Match>())
            st.Reports.Add(Guid.Parse(m.Groups[1].Value));

        var open = new HashSet<Guid>();
        var pendingQuestions = new List<Guid>();
        var pendingReports = new List<Guid>();
        var pendingFailures = new List<Guid>();
        foreach (var msg in r.Messages)
        {
            if (msg.Role == "assistant")
            {
                st.Turn++;
                st.AskedQuestion |= msg.Content.Contains("\"Question\"", StringComparison.Ordinal);
                pendingQuestions.Clear();
                pendingReports.Clear();
                pendingFailures.Clear();
                continue;
            }
            foreach (var created in CreatedTickets(msg.Content))
            {
                st.Delegated = true;
                open.Add(created.Ticket);
                st.AssigneeOf[created.Ticket] = created.Assignee;
            }
            var inbound = DemoBehavior.InboundPattern().Match(msg.Content);
            if (!inbound.Success)
                continue;
            var ticket = Guid.Parse(inbound.Groups["ticket"].Value);
            var kind = inbound.Groups["kind"].Value;
            var fromChild = inbound.Groups["from"].Value.StartsWith("подчинённый", StringComparison.Ordinal);
            if (kind is "Assignment" or "Handoff" or "ChangesRequested" && !open.Contains(ticket))
                st.Title = inbound.Groups["title"].Value;
            if (kind == "Answer" && !fromChild)
                st.GotAnswer = true;
            if (fromChild && kind == "Question")
                pendingQuestions.Add(ticket);
            if (kind == "Report" && open.Contains(ticket))
            {
                pendingReports.Add(ticket);
                open.Remove(ticket);
            }
            if (kind == "Failure" && open.Contains(ticket) && msg.Content.Contains("Автоповтора не будет", StringComparison.Ordinal))
            {
                pendingFailures.Add(ticket);
                if (st.AssigneeOf.TryGetValue(ticket, out var failedAgent))
                    st.FailedAgents.Add(failedAgent);
            }
            if (kind == "Info" && open.Contains(ticket) && msg.Content.Contains("Cancelled", StringComparison.Ordinal))
            {
                open.Remove(ticket);
                st.CancelledChildren.Add(ticket);
            }
        }
        st.QuestionsFromChildren.AddRange(pendingQuestions.Distinct());
        st.ReportsFromChildren.AddRange(pendingReports.Distinct());
        st.FailedChildren.AddRange(pendingFailures.Distinct());
        st.OpenChildren = open.Count;
        return st;
    }

    /// <summary>Ticket ids created by own CreateChildTicket commands, read from own command results.</summary>
    private static List<(Guid Ticket, Guid Assignee)> CreatedTickets(string content)
    {
        var list = new List<(Guid, Guid)>();
        var newline = content.IndexOf('\n');
        if (!content.StartsWith("[Результаты", StringComparison.Ordinal) || newline < 0)
            return list;
        try
        {
            using var doc = JsonDocument.Parse(content[newline..]);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("operation", out var op) && op.GetString() == "CreateChildTicket"
                    && item.TryGetProperty("ok", out var ok) && ok.GetBoolean()
                    && item.TryGetProperty("result", out var res)
                    && res.TryGetProperty("ticketId", out var id) && res.TryGetProperty("assigneeAgentId", out var who))
                    list.Add((id.GetGuid(), who.GetGuid()));
            }
        }
        catch (JsonException)
        {
            // Not our command results: nothing to learn from it.
        }
        return list;
    }
}
