using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tools;

namespace Harness.IntegrationTests;

/// <summary>Plan 17 exit: deny priority, protected paths, admitted modes and evidence invalidation.</summary>
public sealed class PolicyV2Tests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);
    private readonly string _work;

    public PolicyV2Tests()
    {
        _work = Path.Combine(_bed.Root, "work");
        Directory.CreateDirectory(Path.Combine(_work, "secret"));
        File.WriteAllText(Path.Combine(_work, "open.txt"), "open");
        File.WriteAllText(Path.Combine(_work, "secret", "keys.txt"), "TOP-SECRET");
    }

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void NarrowerDeny_WinsOverWiderAllow()
    {
        var ctx = Start(new FolderRule(_work, Access.Allow, Access.Allow, Access.Deny),
            new FolderRule(Path.Combine(_work, "secret"), Access.Deny, Access.Deny, Access.Deny));
        Assert.True(_bed.Exec(ctx, "fs_read", new { path = Path.Combine(_work, "open.txt") }).Ok);
        var denied = _bed.Exec(ctx, "fs_read", new { path = Path.Combine(_work, "secret", "keys.txt") });
        Assert.False(denied.Ok);
        Assert.DoesNotContain("TOP-SECRET", denied.ResultJson);
    }

    [Fact]
    public void ProtectedData_IsDeniedEvenInsideGrantedFolder()
    {
        // A corrupted policy row that covers the application data folder still cannot reach it.
        var ctx = Start(new FolderRule(_bed.Root, Access.Allow, Access.Allow, Access.Allow));
        File.WriteAllText(Path.Combine(_bed.Data.Root, "inside.txt"), "APP-DATA");
        var result = _bed.Exec(ctx, "fs_read", new { path = Path.Combine(_bed.Data.Root, "inside.txt") });
        Assert.False(result.Ok);
        Assert.Contains("ProtectedPath", result.ResultJson);
    }

    [Fact]
    public void WriteIntoDotGit_IsProtected_EvenWithWriteAllow()
    {
        Directory.CreateDirectory(Path.Combine(_work, ".git"));
        var ctx = Start(new FolderRule(_work, Access.Allow, Access.Allow, Access.Deny));
        var result = _bed.Exec(ctx, "WriteFile", new { path = Path.Combine(_work, ".git", "config"), content = "[core]" });
        Assert.False(result.Ok);
        Assert.Contains("ProtectedPath", result.ResultJson);
    }

    [Fact]
    public void Admission_NoToolsAndSandbox_AreNeverSilentlyWidened()
    {
        var profile = new ProviderProfile { Id = Guid.NewGuid(), ProviderId = "x" };
        var open = new ProviderCapabilities { NativeToolsOff = true, ToolTransports = ["json"] };
        var native = new ProviderCapabilities { NativeToolsOff = false, ToolTransports = ["json"] };
        var granted = new PermissionPolicy { Folders = [new FolderRule(_work, Access.Allow, Access.Ask, Access.Deny)] };
        string[] registered = ["fs_read", "fs_write", "shell_run"];

        var noTools = ToolAdmission.Resolve(granted with { Mode = ExecutionMode.NoTools }, open, profile, _ => null, registered, _ => true);
        Assert.Null(noTools.Blocker);
        Assert.Empty(noTools.Tools);
        Assert.NotNull(ToolAdmission.Resolve(granted with { Mode = ExecutionMode.NoTools }, native, profile, _ => null, registered, _ => true).Blocker);
        Assert.NotNull(ToolAdmission.Resolve(granted with { Mode = ExecutionMode.BrokerPlusSandbox }, open, profile, _ => null, registered, _ => true).Blocker);
        Assert.NotNull(ToolAdmission.Resolve(granted, native, profile, _ => null, registered, _ => true).Blocker);
        var brokerOnly = ToolAdmission.Resolve(granted, open, profile, _ => null, registered, _ => true);
        Assert.Equal(["fs_read", "fs_write"], brokerOnly.Tools); // shell needs a profile in the policy and a verified sandbox
    }

    [Fact]
    public void McpEvidence_OfAnotherCliVersion_FallsBackToJson()
    {
        var profile = new ProviderProfile { Id = Guid.NewGuid(), ProviderId = "claude", Settings = new() { ["toolTransport"] = "mcp" } };
        var caps = Harness.Providers.Claude.ClaudeMatrix.WithBoundary(new ProviderCapabilities { ToolVersion = "2.1.307" });
        var policy = new PermissionPolicy { Folders = [new FolderRule(_work, Access.Allow, Access.Deny, Access.Deny)] };
        var oldProof = new ToolModeEvidence
        {
            Transport = "mcp", Status = EvidenceStatus.Verified, CliVersion = "2.1.306",
            Fingerprint = Harness.Providers.Claude.ClaudeMatrix.WithBoundary(new ProviderCapabilities { ToolVersion = "2.1.306" }).TransportFingerprints["mcp"],
        };
        var stale = ToolAdmission.Resolve(policy, caps, profile, t => t == "mcp" ? oldProof : null, ["fs_read"], _ => false);
        Assert.Equal("json", stale.Transport);
        var fresh = ToolAdmission.Resolve(policy, caps, profile,
            t => t == "mcp" ? oldProof with { CliVersion = "2.1.307", Fingerprint = caps.TransportFingerprints["mcp"] } : null, ["fs_read"], _ => false);
        Assert.Equal("mcp", fresh.Transport);
    }

    [Fact]
    public async Task NoToolsTurn_RejectsToolCommandsFromTheModel()
    {
        var prompts = new System.Collections.Concurrent.ConcurrentBag<string>();
        var answered = 0;
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken _)
        {
            prompts.Add(r.SystemPrompt);
            var cmd = Interlocked.Increment(ref answered) == 1
                ? new AgentCommand("read", "fs_read", JsonSerializer.SerializeToElement(new { path = Path.Combine(_work, "open.txt") }))
                : new AgentCommand("done", "SubmitReport", JsonSerializer.SerializeToElement(new { result = "готово" }));
            return Task.FromResult(new ProviderTurnResult
            {
                Success = true, OutputJson = JsonSerializer.Serialize(new { commands = new[] { cmd } }, CommandJson.Options),
            });
        }
        using var local = new TestBed(Handler, withTools: true);
        var (team, agents) = local.BuildTeam();
        local.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = agents["Root"].Id, Version = 1, Mode = ExecutionMode.NoTools,
                Folders = [new FolderRule(_work, Access.Allow, Access.Deny, Access.Deny)],
            });
            return 0;
        });
        var root = local.StartTask(team);
        await local.DrainAsync();
        Assert.Contains(prompts, p => p.Contains(ToolPrompt.None));
        Assert.Empty(local.Store.Read(s => s.Tools.ListInvocations(agents["Root"].Id, null, 10)));
        var history = local.Store.Read(s => s.History.List(agents["Root"].Id, 0, 100));
        Assert.Contains(history, h => h.Kind == HistoryKind.CommandResult && h.Content.Contains("Инструменты не выданы этому ходу"));
        Assert.Equal(TicketStatus.Review, local.Ticket(root.Id).Status);
    }

    private RunContext Start(params FolderRule[] folders)
    {
        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = agents["Root"].Id, Version = 1, Folders = folders });
            return 0;
        });
        return _bed.ActAs(agents["Root"], _bed.StartTask(team));
    }
}
