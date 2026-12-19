namespace Harness.Core.Model;

public enum ScheduleKind { CronTask, IntervalTask, ResourceWatch }

public enum ScheduleState { Active, Paused, Completed, Expired, Cancelled }

/// <summary>What happens to slots missed while the application was closed or the PC slept (spec 11 D9).</summary>
public enum MissedRunPolicy { Skip, RunLatestWithinGrace, RunOnceImmediately }

/// <summary>What happens when the previous occurrence still runs: skip it or keep exactly one waiting.</summary>
public enum OverlapPolicy { Skip, QueueOne }

public enum ScheduleRunStatus { Queued, Running, Completed, Skipped, Failed, Interrupted }

/// <summary>Observed state of a watched resource. ProbeError (DNS, proxy, timeout) is never a reliable "Unavailable".</summary>
public enum ResourceState { Unknown, Unavailable, Available, ProbeError }

/// <summary>
/// A periodic instruction or a resource watch owned by one employee. Owner, target and creator are separate
/// facts and give no extra rights: every occurrence goes through the normal tickets, ACL and queue.
/// </summary>
public sealed class Schedule
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public Guid TargetAgentId { get; init; }
    /// <summary>Ticket the schedule belongs to (required for watches and for non-root targets).</summary>
    public Guid? TicketId { get; init; }
    public Guid? CreatedByAgentId { get; init; }
    public bool CreatedByUser { get; init; }
    public string Name { get; set; } = "";
    public ScheduleKind Kind { get; init; }
    /// <summary>Five-field cron (minute hour day month weekday), calculated in <see cref="TimeZoneId"/>.</summary>
    public string? CronExpression { get; init; }
    /// <summary>Fixed-rate interval: slots are AnchorUtc + k * IntervalSeconds, never measured from the end of a run.</summary>
    public int? IntervalSeconds { get; init; }
    public DateTime? AnchorUtc { get; init; }
    public string TimeZoneId { get; init; } = "UTC";
    /// <summary>Instruction or probe definition; secrets are never stored here.</summary>
    public string PayloadJson { get; init; } = "{}";
    public ScheduleState State { get; set; } = ScheduleState.Active;
    public DateTime? NextDueUtc { get; set; }
    public DateTime? LastScheduledForUtc { get; set; }
    public MissedRunPolicy MissedRunPolicy { get; init; }
    public OverlapPolicy OverlapPolicy { get; init; }
    public int? MaxLatenessSeconds { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public int? MaxChecks { get; init; }
    public int ChecksDone { get; set; }
    public string? WatchStateJson { get; set; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; set; }
    public long Version { get; set; }
}

/// <summary>One planned occurrence. (ScheduleId, ScheduledForUtc) is unique, so a slot is never queued twice.</summary>
public sealed class ScheduleRun
{
    public Guid Id { get; init; }
    public Guid ScheduleId { get; init; }
    public DateTime ScheduledForUtc { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public ScheduleRunStatus Status { get; set; }
    public Guid? TicketId { get; set; }
    public string? ErrorCode { get; set; }
    public string? SafeDetailsJson { get; set; }
}

/// <summary>Probe definition of a ResourceWatch: HTTP(S) GET/HEAD with expected status class, or a TCP connect.</summary>
public sealed record ProbeDefinition
{
    public string Type { get; init; } = "http";
    public string Method { get; init; } = "GET";
    public string? Url { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    /// <summary>"2xx" or an exact code such as "200".</summary>
    public string ExpectedStatus { get; init; } = "2xx";
    public int TimeoutSeconds { get; init; } = 10;
    public int SuccessThreshold { get; init; } = 1;
    public int FailureThreshold { get; init; } = 1;
    public bool StopOnSuccess { get; init; } = true;
    public bool NotifyInitialAvailable { get; init; }
    /// <summary>For cron/interval tasks: the instruction sent to the target employee.</summary>
    public string? Instruction { get; init; }
}

public sealed record WatchState
{
    public ResourceState Observed { get; init; } = ResourceState.Unknown;
    public DateTime? LastCheckedAtUtc { get; init; }
    public DateTime? LastChangedAtUtc { get; init; }
    public int ConsecutiveSuccesses { get; init; }
    public int ConsecutiveFailures { get; init; }
    public string? LastNotifiedTransition { get; init; }
    public string? LastEvidence { get; init; }
}
