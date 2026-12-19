using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tools;

namespace Harness.IntegrationTests;

/// <summary>Executable contract for the next adapter/executor: one Core entry, one durable journal.</summary>
public sealed class ToolBrokerTests
{
    [Fact]
    public void SameCall_ReplaysOriginalResult_ChangedPayloadConflicts()
    {
        using var bed = new TestBed(withTools: true);
        var (context, folder) = Setup(bed);
        var first = bed.Exec(context, "ReadFile", new { path = "input.txt" }, "read-1");
        Assert.True(first.Ok, first.ResultJson);
        File.WriteAllText(Path.Combine(folder, "input.txt"), "changed outside");
        var replay = bed.Exec(context, "ReadFile", new { path = "input.txt" }, "read-1");
        Assert.True(replay.Replayed);
        Assert.Equal(first.ResultJson, replay.ResultJson);
        Assert.Contains("Conflict", bed.Exec(context, "ReadFile", new { path = "other.txt" }, "read-1").ResultJson);
        Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(null, context.Run.Id, 100)));
    }

    [Fact]
    public async Task ConcurrentDuplicate_DoesNotEnterExecutorTwice()
    {
        using var bed = new TestBed(withTools: true);
        var (context, _) = Setup(bed);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var executions = 0;
        bed.Gateway!.BeforeSideEffect = _ =>
        {
            Interlocked.Increment(ref executions);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var first = Task.Run(() => bed.Exec(context, "ReadFile", new { path = "input.txt" }, "same"));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var duplicate = bed.Exec(context, "ReadFile", new { path = "input.txt" }, "same");
            Assert.False(duplicate.Ok);
            Assert.Contains("ToolInProgress", duplicate.ResultJson);
        }
        finally { release.Set(); }
        Assert.True((await first).Ok);
        Assert.Equal(1, executions);
        Assert.True(bed.Exec(context, "ReadFile", new { path = "input.txt" }, "same").Replayed);
    }

    [Fact]
    public async Task Session_BindsIdentityAndPolicy_AndClosesWithTurn()
    {
        using var bed = new TestBed(withTools: true);
        var (context, _) = Setup(bed);
        using var session = bed.Runtime.Tools.OpenSession(context.Run.Id, TimeSpan.FromMinutes(1));
        var read = Command("read", "ReadFile", new { path = "input.txt" });
        Assert.True((await session.CallAsync(read, CancellationToken.None)).Ok);
        Assert.False((await session.CallAsync(Command("spoof", "ReadFile", new { path = "input.txt", agentId = Guid.NewGuid() }),
            CancellationToken.None)).Ok);
        bed.Store.Write(s => { var p = s.Settings.GetPolicy(context.Agent.Id); s.Settings.UpsertPolicy(p with { Version = 2 }); return 0; });
        Assert.False((await session.CallAsync(read, CancellationToken.None)).Ok); // cached results also require current authority
        using var next = bed.Runtime.Tools.OpenSession(context.Run.Id, TimeSpan.FromMinutes(1));
        next.Dispose();
        Assert.False((await next.CallAsync(read, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task SessionOfCompletedRun_CannotReadEvenWithStillGrantedPolicy()
    {
        using var bed = new TestBed(withTools: true);
        var (context, _) = Setup(bed);
        using var session = bed.Runtime.Tools.OpenSession(context.Run.Id, TimeSpan.FromMinutes(1));
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(context.Run.Id)!, RunStatus.Completed); return 0; });
        Assert.False((await session.CallAsync(Command("late", "ReadFile", new { path = "input.txt" }), CancellationToken.None)).Ok);
    }

    [Fact]
    public void CorruptedOrLegacyGrant_CannotOpenProtectedData()
    {
        using var bed = new TestBed(withTools: true);
        var (context, _) = Setup(bed);
        var secret = Path.Combine(bed.Data.Root, "private.txt");
        File.WriteAllText(secret, "PRIVATE-APPLICATION-DATA");
        bed.Store.Write(s =>
        {
            var policy = s.Settings.GetPolicy(context.Agent.Id);
            s.Settings.UpsertPolicy(policy with { Folders = [new FolderRule(bed.Root, Access.Allow, Access.Ask, Access.Deny)], Version = 2 });
            return 0;
        });
        var result = bed.Exec(context, "ReadFile", new { path = secret });
        Assert.False(result.Ok);
        Assert.DoesNotContain("PRIVATE-APPLICATION-DATA", result.ResultJson);
    }

    [Fact]
    public void Approval_ReplaysSavedArguments_OnlyFromHost_AndHidesPrivatePayload()
    {
        using var bed = new TestBed(withTools: true);
        var (context, folder) = Setup(bed);
        var payload = new { path = "output.txt", content = "PRIVATE-REPLAY-CONTENT" };
        Assert.True(bed.Exec(context, "WriteFile", payload, "write-1").AwaitingApproval);
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());
        bed.Runtime.Approvals.Decide(approval.Id, true);
        Assert.True(bed.Exec(context, "WriteFile", payload, "write-1").AwaitingApproval);
        Assert.False(File.Exists(Path.Combine(folder, "output.txt"))); // retransmission cannot consume approval
        Assert.True(bed.CompleteApproved(context).Ok);
        Assert.Equal("PRIVATE-REPLAY-CONTENT", File.ReadAllText(Path.Combine(folder, "output.txt")));
        Assert.True(bed.Exec(context, "WriteFile", payload, "write-1").Replayed);
        Assert.Equal(ApprovalState.Used, bed.Store.Read(s => s.Tools.GetApproval(approval.Id)!.State));
        var invocation = Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(null, context.Run.Id, 100)));
        Assert.Contains("PRIVATE-REPLAY-CONTENT", invocation.ArgumentsJson);
        Assert.DoesNotContain("PRIVATE-REPLAY-CONTENT", JsonSerializer.Serialize(invocation, CommandJson.Options));
    }

    [Fact]
    public void Restart_InvalidatesUnstartedApproval_WithoutInventingUnknownSideEffect()
    {
        using var bed = new TestBed(withTools: true);
        var (context, folder) = Setup(bed);
        bed.Exec(context, "WriteFile", new { path = "output.txt", content = "saved" });
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());
        bed.Runtime.Approvals.Decide(approval.Id, true);
        var report = bed.Runtime.Recovery.Recover();
        Assert.Equal(0, report.UnknownTools);
        Assert.Equal(ApprovalState.Expired, bed.Store.Read(s => s.Tools.GetApproval(approval.Id)!.State));
        Assert.False(File.Exists(Path.Combine(folder, "output.txt")));
        Assert.Equal(ToolInvocationState.Failed, Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(null, context.Run.Id, 100))).State);
    }

    [Fact]
    public async Task Scheduler_ReleasesSlot_AndExecutesApprovalBeforeNextModelTurn()
    {
        var calls = 0;
        string target = "";
        Guid? originalRun = null;
        using var bed = new TestBed((request, _) =>
        {
            Assert.NotNull(request.Tools);
            var turn = Interlocked.Increment(ref calls);
            if (turn == 1)
            {
                originalRun = request.RunId;
                return Task.FromResult(Reply(Command("write", "WriteFile", new { path = "output.txt", content = "host replay" }),
                    Command("premature-report", "SubmitReport", new { result = "must not execute while awaiting approval" })));
            }
            Assert.Equal(originalRun, request.RunId);
            Assert.Equal("host replay", File.ReadAllText(target));
            Assert.Contains(request.Messages, m => m.Content.Contains("host replay", StringComparison.Ordinal)
                || m.Content.Contains("sha256", StringComparison.Ordinal));
            return Task.FromResult(Reply(Command("done", "SubmitReport", new { result = "done" })));
        }, limits: new AppLimits { GlobalConcurrency = 1 }, withTools: true);
        var (team, agents) = bed.BuildTeam();
        var folder = Grant(bed, agents["Root"]);
        target = Path.Combine(folder, "output.txt");
        var ticket = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(1, calls);
        Assert.Equal(0, bed.Runtime.Scheduler.ActiveCount);
        Assert.Equal(RunStatus.Waiting, Assert.Single(bed.Runs(agents["Root"].Id)).Status);
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        await bed.DrainAsync();
        Assert.Equal(2, calls);
        Assert.Equal(TicketStatus.Review, bed.Ticket(ticket.Id).Status);
    }

    [Fact]
    public async Task UnknownEffect_BlocksRunBeforeAnotherModelTurn()
    {
        var calls = 0;
        using var bed = new TestBed((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Reply(Command("write", "WriteFile", new { path = "output.txt", content = "published" })));
        }, withTools: true);
        var (team, agents) = bed.BuildTeam();
        var folder = Grant(bed, agents["Root"]);
        var ticket = bed.StartTask(team);
        await bed.DrainAsync();
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        bed.Gateway!.AfterSideEffect = _ => throw new IOException("Lost result after publication");
        await bed.DrainAsync();
        Assert.Equal("published", File.ReadAllText(Path.Combine(folder, "output.txt")));
        Assert.Equal(1, calls);
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(ticket.Id).Status);
        Assert.Equal(RunStatus.Failed, Assert.Single(bed.Runs(agents["Root"].Id)).Status);
        Assert.Equal(ToolInvocationState.OutcomeUnknown, Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(null, null, 100))).State);
    }

    private static (RunContext Context, string Folder) Setup(TestBed bed)
    {
        var (team, agents) = bed.BuildTeam();
        var folder = Grant(bed, agents["Root"]);
        return (bed.ActAs(agents["Root"], bed.StartTask(team)), folder);
    }

    private static string Grant(TestBed bed, Agent agent)
    {
        var folder = Path.Combine(bed.Root, "project");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "input.txt"), "original");
        bed.Store.Write(s => { s.Settings.UpsertPolicy(new LegacyPolicy { AgentId = agent.Id, Version = 1,
            AllowedTools = ["ReadFile", "WriteFile"], Directories = [new DirectoryGrant(folder, true, true, false)] }); return 0; });
        return folder;
    }

    private static AgentCommand Command(string id, string operation, object payload)
        => new(id, operation, JsonSerializer.SerializeToElement(payload, CommandJson.Options));

    private static ProviderTurnResult Reply(params AgentCommand[] commands) => new()
    {
        Success = true, OutputJson = JsonSerializer.Serialize(new { commands }, CommandJson.Options),
    };
}
