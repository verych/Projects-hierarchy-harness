using System.Text.Json;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Security;

namespace Harness.Core.Runtime;

/// <summary>Ids an event is about. Kept as a small value to avoid long parameter lists.</summary>
public readonly record struct EventScope(Guid? TeamId = null, Guid? AgentId = null, Guid? TicketId = null, Guid? RunId = null)
{
    public static EventScope Of(Ticket t) => new(t.TeamId, t.AssignedToAgentId, t.Id);
    public static EventScope Of(AgentRun r) => new(r.TeamId, r.AgentId, r.TicketId, r.Id);
}

/// <summary>Writes masked runtime events inside the caller's transaction.</summary>
public sealed class RuntimeLog(SecretMasker masker)
{
    public SecretMasker Masker { get; } = masker;

    public RuntimeEvent Emit(IDataSession s, EventScope scope, string type, string summary,
        EventSeverity severity = EventSeverity.Info, EventDetail detail = EventDetail.Brief,
        object? details = null, bool byUser = false, Guid? correlationId = null)
    {
        var ev = new RuntimeEvent
        {
            Id = Guid.NewGuid(),
            TeamId = scope.TeamId,
            AgentId = scope.AgentId,
            TicketId = scope.TicketId,
            RunId = scope.RunId,
            CorrelationId = correlationId ?? scope.RunId ?? scope.TicketId ?? Guid.NewGuid(),
            TimestampUtc = s.Now,
            Type = type,
            Severity = severity,
            Detail = detail,
            Summary = Masker.Apply(Truncate(summary, 500)),
            SafeDetailsJson = Masker.Apply(details is null ? "{}" : JsonSerializer.Serialize(details, JsonOptions)),
            ByUser = byUser,
        };
        var seq = s.Events.Append(ev);
        return ev with { Sequence = seq };
    }

    public static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + " ...[обрезано]";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
