using System.Text.Json;
using Harness.Core.Model;

namespace Harness.Core.Commands;

/// <summary>
/// Command envelope produced by a model. It carries no identity: the trusted author is resolved
/// by the runtime from the active run (spec 04 command contract). Fields such as SenderId inside
/// the payload are not accepted.
/// </summary>
public sealed record AgentCommand(string CommandId, string Operation, JsonElement Payload, long? ExpectedVersion = null);

/// <summary>Trusted execution context of one active run, built by the runtime, never by the model.</summary>
public sealed record RunContext(AgentRun Run, Agent Agent)
{
    public string AuthorKey => $"agent:{Agent.Id}";
}

public sealed record CommandOutcome(bool Ok, string ResultJson, string? Error, bool Replayed = false)
{
    /// <summary>The operation waits for a user approval; the run releases its slot until the decision.</summary>
    public bool AwaitingApproval { get; init; }
    /// <summary>Core must stop this run for reconciliation; a new model-generated id is not a retry permit.</summary>
    public bool OutcomeUnknown { get; init; }

    public static CommandOutcome Success(object result) => new(true, JsonSerializer.Serialize(result, CommandJson.Options), null);
    public static CommandOutcome Rejected(string code, string error) =>
        new(false, JsonSerializer.Serialize(new { error, code }, CommandJson.Options), error);
}

public static class CommandJson
{
    /// <summary>Cyrillic stays readable for the model and the journal; HTML-sensitive characters are still escaped.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };
}

/// <summary>The closed set of agent operations. Anything else is rejected.</summary>
public static class Operations
{
    public const string ListDirectReports = "ListDirectReports";
    public const string ReadTicket = "ReadTicket";
    public const string CreateChildTicket = "CreateChildTicket";
    public const string SendParentMessage = "SendParentMessage";
    public const string SendChildMessage = "SendChildMessage";
    public const string SubmitReport = "SubmitReport";
    public const string SetPlan = "SetPlan";
    public const string AcceptResult = "AcceptResult";
    public const string RequestChanges = "RequestChanges";
    public const string SetBlocked = "SetBlocked";
    public const string RequestRetry = "RequestRetry";
    public const string ReassignTicket = "ReassignTicket";
    public const string CancelTicket = "CancelTicket";
    public const string FailTicket = "FailTicket";
    public const string ReadArtifact = "ReadArtifact";
    public const string ShareArtifact = "ShareArtifact";
    public const string ListFiles = "ListFiles";
    public const string ReadFile = "ReadFile";
    public const string WriteFile = "WriteFile";
    public const string RunCommand = "RunCommand";
    public const string RequestSchedule = "RequestSchedule";
    public const string ListOwnSchedules = "ListOwnSchedules";
    public const string PauseOwnSchedule = "PauseOwnSchedule";
    public const string CancelOwnSchedule = "CancelOwnSchedule";
    public const string GetScheduleStatus = "GetScheduleStatus";

    /// <summary>Ticket operations plus every broker tool v1 and its legacy alias.</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        new[]
        {
            ListDirectReports, ReadTicket, CreateChildTicket, SendParentMessage, SendChildMessage, SubmitReport, SetPlan,
            AcceptResult, RequestChanges, SetBlocked, RequestRetry, ReassignTicket, CancelTicket, FailTicket,
            ReadArtifact, ShareArtifact, RunCommand,
            RequestSchedule, ListOwnSchedules, PauseOwnSchedule, CancelOwnSchedule, GetScheduleStatus,
        }.Concat(Tools.ToolCatalog.All.Select(t => t.Name)).Concat(Tools.ToolCatalog.LegacyAliases.Keys),
        StringComparer.Ordinal);

    /// <summary>Read operations return data to the model and continue the same run with another turn.</summary>
    public static readonly IReadOnlySet<string> ReadOnly = new HashSet<string>(
        new[] { ListDirectReports, ReadTicket, ReadArtifact, ListOwnSchedules, GetScheduleStatus }
            .Concat(Tools.ToolCatalog.All.Where(t => !t.Mutating).Select(t => t.Name))
            .Concat(Tools.ToolCatalog.LegacyAliases.Where(a => Tools.ToolCatalog.Find(a.Value) is { Mutating: false }).Select(a => a.Key)),
        StringComparer.Ordinal);

    /// <summary>Operations executed by the tool broker outside the ticket transaction.</summary>
    public static bool IsBrokerTool(string operation) => operation == RunCommand || Tools.ToolCatalog.IsTool(operation);
}
