using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.App.Operations;

// Administrative DTOs for the UI. Agent-facing views live in Core.Commands.TicketViews; these two never mix.

public sealed record AgentDto(
    Guid Id, Guid TeamId, Guid? ParentId, string Name, string Role, string RoleDescription, string Instructions,
    string ProviderId, Guid? ProfileId, string ModelId, ModelSettings Model, RunSettings Run, ContextSettings Context,
    bool IsEnabled, long ConfigVersion, double X, double Y, AgentStatusView? Status)
{
    public static AgentDto From(Agent a, AgentStatusView? status) => new(a.Id, a.TeamId, a.ParentId, a.Name, a.Role,
        a.RoleDescription, a.Instructions, a.ProviderId, a.ProfileId, a.ModelId, a.Model, a.Run, a.Context, a.IsEnabled,
        a.ConfigVersion, a.CanvasX, a.CanvasY, status);
}

public sealed record TeamDto(Guid Id, string Name, Guid RootAgentId, long Version, IReadOnlyList<AgentDto> Agents);

public sealed record TicketDto(
    Guid Id, Guid TeamId, Guid? ParentTicketId, Guid RootTicketId, TicketOrigin Origin, Guid? CreatedByAgentId,
    Guid AssignedToAgentId, string Title, string Description, string AcceptanceCriteria, int Priority, TicketStatus Status,
    DateTime CreatedAt, DateTime UpdatedAt, DateTime? CompletedAt, long Version, long AssignmentEpoch, string? BlockReason,
    Guid? RetryOfTicketId, string? ResultText, string? PendingAction)
{
    public static TicketDto From(Ticket t, PendingTicketAction? action = null) => new(t.Id, t.TeamId, t.ParentTicketId,
        t.RootTicketId, t.Origin, t.CreatedByAgentId, t.AssignedToAgentId, t.Title, t.Description, t.AcceptanceCriteria,
        t.Priority, t.Status, t.CreatedAt, t.UpdatedAt, t.CompletedAt, t.Version, t.AssignmentEpoch, t.BlockReason,
        t.RetryOfTicketId, t.ResultText, action?.Action.ToString());
}

public sealed record EventDto(
    long Sequence, Guid Id, Guid? TeamId, Guid? AgentId, Guid? TicketId, Guid? RunId, Guid CorrelationId, DateTime TimestampUtc,
    string Type, EventSeverity Severity, EventDetail Detail, string Summary, string SafeDetailsJson, bool ByUser)
{
    public static EventDto From(RuntimeEvent e) => new(e.Sequence, e.Id, e.TeamId, e.AgentId, e.TicketId, e.RunId,
        e.CorrelationId, e.TimestampUtc, e.Type, e.Severity, e.Detail, e.Summary, e.SafeDetailsJson, e.ByUser);
}

public sealed record MessageDto(Guid Id, Guid TicketId, long AssignmentEpoch, PartyKind SenderKind, Guid? SenderAgentId,
    PartyKind RecipientKind, Guid? RecipientAgentId, MessageKind Kind, string Body, DateTime CreatedAt)
{
    public static MessageDto From(TicketMessage m) => new(m.Id, m.TicketId, m.AssignmentEpoch, m.SenderKind, m.SenderAgentId,
        m.RecipientKind, m.RecipientAgentId, m.Kind, m.Body, m.CreatedAt);
}

public sealed record RunDto(Guid Id, Guid AgentId, Guid TicketId, long AssignmentEpoch, RunStatus Status, string? WaitReason,
    long ConfigVersion, Guid? PreviousRunId, int Turns, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt,
    DateTime? LastProgressAt, DateTime? NextAttemptAt, string? Error, bool PotentiallyActive, string ProviderId, string ModelId)
{
    public static RunDto From(AgentRun r)
    {
        var cfg = Harness.Core.Context.AgentSnapshot.Parse(r.ConfigSnapshotJson);
        return new(r.Id, r.AgentId, r.TicketId, r.AssignmentEpoch, r.Status, r.WaitReason, r.ConfigVersion, r.PreviousRunId, r.Turns,
            r.CreatedAt, r.StartedAt, r.FinishedAt, r.LastProgressAt, r.NextAttemptAt, r.Error, r.PotentiallyActive, cfg.ProviderId, cfg.ModelId);
    }
}
