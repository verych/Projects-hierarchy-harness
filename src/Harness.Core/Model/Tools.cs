namespace Harness.Core.Model;

/// <summary>Deny, ask the user for one concrete operation, or allow. Unknown always means Deny.</summary>
public enum Access { Deny, Ask, Allow }

/// <summary>What the tool needs from a folder rule.</summary>
public enum Need { Read, Write, Delete }

/// <summary>Requested tool boundary of an employee (spec 12 section 5). The admitted mode is computed per run.</summary>
public enum ExecutionMode { BrokerOnly, BrokerPlusSandbox, NoTools }

/// <summary>Rights of one folder. The most specific folder containing a path decides, so a narrower rule can restrict.</summary>
public sealed record FolderRule(string Path, Access Read, Access Write, Access Delete)
{
    public Access For(Need need) => need switch
    {
        Need.Read => Read,
        Need.Write => Write,
        Need.Delete => Delete,
        _ => Access.Deny,
    };
}

/// <summary>Git rights. Reset, clean, push, rebase and force are not offered in v1 whatever is stored here.</summary>
public sealed record GitRules
{
    public bool Read { get; init; }
    public Access Stage { get; init; }
    public Access Commit { get; init; }
}

/// <summary>Per-agent access policy v2 (spec 12, 13). Deny by default: an empty policy grants nothing.</summary>
public sealed record PermissionPolicy
{
    public const long DefaultBackupBytesPerRun = 1L << 30;
    public const int DefaultToolOutputBytes = 256 * 1024;

    public Guid AgentId { get; init; }
    public IReadOnlyList<FolderRule> Folders { get; init; } = [];
    public GitRules Git { get; init; } = new();
    /// <summary>Verified shell command profiles; empty by default and refused while no OS sandbox is verified.</summary>
    public IReadOnlyList<string> ShellProfiles { get; init; } = [];
    /// <summary>Third-party MCP servers. Only the harness bridge exists in v1; anything listed here is not started.</summary>
    public IReadOnlyList<string> McpServers { get; init; } = [];
    public ExecutionMode Mode { get; init; } = ExecutionMode.BrokerOnly;
    public long MaxBackupBytesPerRun { get; init; } = DefaultBackupBytesPerRun;
    public int MaxToolOutputBytes { get; init; } = DefaultToolOutputBytes;
    public long Version { get; init; }
}

/// <summary>Intent/result journal of one side effect. OutcomeUnknown is never retried automatically.</summary>
public sealed class ToolInvocation
{
    public Guid Id { get; init; }
    public Guid RunId { get; init; }
    public Guid AgentId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public string Tool { get; init; } = "";
    /// <summary>Masked arguments safe for display.</summary>
    public string SafeArgsJson { get; init; } = "{}";
    public string ArgsHash { get; init; } = "";
    /// <summary>Unique within the trusted run. Null for invocations made before migration 006.</summary>
    public string? CommandId { get; init; }
    public string? RequestHash { get; init; }
    public long? PolicyVersion { get; init; }
    public Guid? ApprovalId { get; set; }
    /// <summary>Private normalized payload for host replay, never serialized into administrative views.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ArgumentsJson { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OutcomeJson { get; set; }
    public ToolInvocationState State { get; set; }
    public string? ResultSummary { get; set; }
    public bool ResultTruncated { get; set; }
    /// <summary>Normalized error code of spec 13 section 17.1 (AccessDenied, Conflict, OutcomeUnknown ...).</summary>
    public string? ErrorCode { get; set; }
    /// <summary>Main affected object for display and reconciliation (full path, repository).</summary>
    public string? Target { get; set; }
    public string? BeforeVersion { get; set; }
    public string? AfterVersion { get; set; }
    /// <summary>Planned effect recorded before the side effect; reconciliation of OutcomeUnknown compares it with reality.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectJson { get; set; }
    public Guid? BackupId { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? FinishedAt { get; set; }
}

/// <summary>User decision for one concrete dangerous operation; changed arguments need a new approval.</summary>
public sealed class Approval
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public Guid RunId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public string Tool { get; init; } = "";
    public string ArgsHash { get; init; } = "";
    public Guid? ToolInvocationId { get; init; }
    public string Description { get; init; } = "";
    /// <summary>Preview shown to the user (diff or arguments), already masked.</summary>
    public string Preview { get; init; } = "";
    public ApprovalState State { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    public DateTime? DecidedAt { get; set; }
}

/// <summary>Content-addressed snapshot of a file or text handed over explicitly along one edge.</summary>
public sealed record Artifact
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public Guid OwnerAgentId { get; init; }
    public Guid TicketId { get; init; }
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "text";
    /// <summary>Snapshot content (bounded). The original path is informational only, never reopened by reference.</summary>
    public string Content { get; init; } = "";
    public string? SourcePath { get; init; }
    public string Sha256 { get; init; } = "";
    public int Version { get; init; } = 1;
    public DateTime CreatedAt { get; init; }
}

public sealed record ArtifactGrant(Guid ArtifactId, Guid RecipientAgentId, Guid TicketId, string Reason, Guid GrantedByAgentId, DateTime At);

public sealed class Workspace
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public string Name { get; set; } = "";
    public string RepositoryPath { get; set; } = "";
    public bool UseWorktrees { get; set; }
    /// <summary>Writes in the source folder without a lease; expectedVersion catches conflicts (spec 13, plan 18.5).</summary>
    public bool InPlace { get; set; }
    public string? WorktreeRoot { get; set; }
    /// <summary>Source commit at registration. New worktrees start from the current HEAD and keep their own base.</summary>
    public string? BaseCommit { get; set; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>One writable directory lease: the shared root or a worktree of one assignment.</summary>
public sealed class WorkspaceLease
{
    public Guid Id { get; init; }
    public Guid WorkspaceId { get; init; }
    public Guid AgentId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public string Path { get; init; } = "";
    public string? Branch { get; init; }
    public bool IsWorktree { get; init; }
    /// <summary>Creating, Active, NeedsInspection, Releasing, Released.</summary>
    public string State { get; set; } = "Active";
    /// <summary>Source commit the worktree was created from; null for shared leases and leases before migration 005.</summary>
    public string? BaseCommit { get; init; }
    public DateTime CreatedAt { get; init; }
}

public enum EvidenceStatus { Verified, Unverified, Unsupported }

/// <summary>One concrete negative or positive check of a tool boundary, shown to the user as is.</summary>
public sealed record ToolCheck(string Name, bool Passed, string Detail);

/// <summary>
/// Proof that a provider profile really enforces a tool mode over a transport: CLI version, OS build,
/// the configuration fingerprint and the actually observed tool set. A different version or
/// configuration fingerprint invalidates it; "Unverified" is never shown as protected.
/// </summary>
public sealed record ToolModeEvidence
{
    public string ProviderId { get; init; } = "";
    public Guid? ProfileId { get; init; }
    public ExecutionMode Mode { get; init; }
    /// <summary>json (commands in the structured answer), mcp (Harness.ToolBroker bridge) or http (function calls).</summary>
    public string Transport { get; init; } = "";
    public EvidenceStatus Status { get; init; }
    public string? CliVersion { get; init; }
    public string OsBuild { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public IReadOnlyList<string> ObservedTools { get; init; } = [];
    public IReadOnlyList<ToolCheck> Checks { get; init; } = [];
    public DateTime CheckedAt { get; init; }
}

/// <summary>Audit record of one MCP bridge binding (plan 16.3). The nonce secret is never stored, only its hash.</summary>
public sealed class BrokerBinding
{
    public Guid Id { get; init; }
    public Guid RunId { get; init; }
    public Guid AgentId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public long PolicyVersion { get; init; }
    public string? ProviderSessionId { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string NonceHash { get; init; } = "";
    /// <summary>Active, Connected, Revoked.</summary>
    public string State { get; set; } = "Active";
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    public DateTime? ConnectedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }
}

/// <summary>Verified copy of one file taken before a destructive change. Not a project snapshot.</summary>
public sealed class FileBackup
{
    public Guid Id { get; init; }
    public Guid? ToolInvocationId { get; init; }
    public Guid? RunId { get; init; }
    public Guid? AgentId { get; init; }
    public string OriginalPath { get; init; } = "";
    public string? Identity { get; init; }
    /// <summary>Content version of the copy (sha256:hash:size).</summary>
    public string Version { get; init; } = "";
    public long Bytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string StoragePath { get; init; } = "";
    /// <summary>Reserved, Active, Restored, Purged, Failed.</summary>
    public string State { get; set; } = "Reserved";
    public DateTime CreatedAt { get; init; }
    public DateTime? VerifiedAt { get; set; }
    public DateTime RetainUntil { get; set; }
    public DateTime? RestoredAt { get; set; }
    public string? Note { get; set; }
}
