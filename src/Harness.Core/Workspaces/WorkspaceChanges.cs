namespace Harness.Core.Workspaces;

/// <summary>One porcelain status entry of the lease directory: "XY path" as produced by Git.</summary>
public sealed record WorkspaceFileChange(string Status, string Path);

/// <summary>Recorded tool result of the lease assignment, shown instead of raw console output.</summary>
public sealed record WorkspaceToolResult(Guid Id, string Tool, string State, string? Summary, bool Truncated);

/// <summary>Read-only change report of one lease: bounded status, diff against the base commit and tool journal.</summary>
public sealed record WorkspaceChanges(
    Guid LeaseId,
    Guid WorkspaceId,
    string GitPath,
    string? BaseCommit,
    IReadOnlyList<WorkspaceFileChange> Files,
    bool FilesTruncated,
    string? Diff,
    bool DiffTruncated,
    string? DiffError,
    IReadOnlyList<WorkspaceToolResult> Tools);
