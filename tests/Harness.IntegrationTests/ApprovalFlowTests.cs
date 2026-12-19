using System.Text.Json;
using Harness.Core;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 20: an operation with AskUser does not start before the user's decision; the run waits without an
/// LLM slot; Core alone executes the stored arguments, once; stale, expired or repeated decisions do nothing.
/// Acceptance 13: 20.2 items 15-17; 12: 20 items 15-17, 22.
/// </summary>
public sealed class ApprovalFlowTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "hh-tests", "approval-" + Guid.NewGuid().ToString("N"));

    public ApprovalFlowTests()
    {
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, "config.txt"), "original");
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    [Fact]
    public async Task AskInsideTurn_ReleasesSlot_NothingChangesBeforeClick_CoreReplaysOnce()
    {
        var calls = 0;
        string? seenResult = null;
        async Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct)
        {
            if (r.AgentId == _writer)
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    var version = JsonDocument.Parse((await r.Tools!.CallAsync(Command("stat", "fs_stat", new { path = Path.Combine(_work, "config.txt") }), ct, true)).ResultJson)
                        .RootElement.GetProperty("version").GetString();
                    var ask = await r.Tools.CallAsync(Command("write", "fs_write",
                        new { path = Path.Combine(_work, "config.txt"), content = "approved", expectedVersion = version }), ct, true);
                    Assert.True(ask.AwaitingApproval, ask.ResultJson);
                    // The session refuses further calls until Core replays the approved one.
                    Assert.Contains("ApprovalPending", (await r.Tools.CallAsync(Command("again", "fs_stat", new { path = _work }), ct, true)).ResultJson);
                    return Reply();
                }
                seenResult = string.Join("\n", r.Messages.Select(m => m.Content));
                return Reply(Command("done", "SubmitReport", new { result = "записано" }));
            }
            return await Harness.Providers.Test.DemoBehavior.RespondAsync(r, ct);
        }
        using var bed = new TestBed(Handler, withTools: true, limits: new AppLimits { GlobalConcurrency = 1 });
        var (team, agents) = bed.BuildTeam("Writer", "Other");
        _writer = agents["Writer"].Id;
        Grant(bed, agents["Writer"], Access.Ask);
        var root = bed.StartTask(team);
        var ticket = Delegate(bed, agents["Root"], root, agents["Writer"]);
        Delegate(bed, agents["Root"], root, agents["Other"]);
        await bed.DrainAsync();

        var waiting = bed.Runs(agents["Writer"].Id).Single(r => !r.IsTerminal);
        Assert.Equal(RunStatus.Waiting, waiting.Status);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_work, "config.txt"))); // nothing before the click
        Assert.Contains(bed.Runs(agents["Other"].Id), r => r.Status == RunStatus.Completed); // limit=1 slot was released
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());

        bed.Runtime.Approvals.Decide(approval.Id, true);
        Assert.Throws<HarnessException>(() => bed.Runtime.Approvals.Decide(approval.Id, true)); // double click
        await bed.DrainAsync();
        Assert.Equal("approved", File.ReadAllText(Path.Combine(_work, "config.txt")));
        Assert.Contains("\"operation\":\"fs_write\",\"outcome\":{\"ok\":true", seenResult ?? ""); // the next turn got Core's result, not an instruction to repeat
        Assert.Equal(TicketStatus.Review, bed.Ticket(ticket).Status);
        var writes = bed.Store.Read(s => s.Tools.ListInvocations(agents["Writer"].Id, null, 20)).Where(i => i.Tool == "fs_write").ToList();
        Assert.Equal(ToolInvocationState.Completed, Assert.Single(writes).State);
        Assert.Equal(ApprovalState.Used, bed.Store.Read(s => s.Tools.GetApproval(approval.Id))!.State);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ApprovalForOldFileVersion_DoesNotOverwriteNewerChange()
    {
        using var bed = new TestBed(withTools: true);
        var ctx = Start(bed, Access.Ask);
        var version = Version(bed, ctx);
        Assert.True(bed.Exec(ctx, "fs_write", new { path = Path.Combine(_work, "config.txt"), content = "agent", expectedVersion = version }).AwaitingApproval);
        File.WriteAllText(Path.Combine(_work, "config.txt"), "user changed it meanwhile");
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        var outcome = bed.CompleteApproved(ctx);
        Assert.False(outcome.Ok);
        Assert.Contains("Conflict", outcome.ResultJson);
        Assert.Equal("user changed it meanwhile", File.ReadAllText(Path.Combine(_work, "config.txt")));
    }

    [Fact]
    public async Task UnansweredAskAtNight_ExpiresAndNeverRuns()
    {
        using var bed = new TestBed(withTools: true);
        var ctx = Start(bed, Access.Ask);
        Assert.True(bed.Exec(ctx, "fs_write", new { path = Path.Combine(_work, "config.txt"), content = "night", expectedVersion = Version(bed, ctx) }).AwaitingApproval);
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={bed.Data.DatabasePath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE Approval SET ExpiresAt = '2000-01-01T00:00:00.0000000Z' WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", approval.Id.ToString());
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(1, bed.Runtime.Approvals.ExpirePending());
        await bed.Runtime.Tools.ResumeApprovedAsync(ctx.Run.Id, CancellationToken.None);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_work, "config.txt")));
        Assert.Throws<HarnessException>(() => bed.Runtime.Approvals.Decide(approval.Id, true));
        var write = bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)).Single(i => i.Tool == "fs_write");
        Assert.Equal(ToolInvocationState.Failed, write.State);
    }

    [Fact]
    public void ApprovalAfterRestart_IsNotReused()
    {
        using var bed = new TestBed(withTools: true);
        var ctx = Start(bed, Access.Ask);
        Assert.True(bed.Exec(ctx, "fs_write", new { path = Path.Combine(_work, "config.txt"), content = "x", expectedVersion = Version(bed, ctx) }).AwaitingApproval);
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());
        bed.Runtime.Approvals.Decide(approval.Id, true);
        bed.Runtime.Recovery.Recover(); // the application restarted before Core replayed the call
        Assert.Equal(ApprovalState.Expired, bed.Store.Read(s => s.Tools.GetApproval(approval.Id))!.State);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_work, "config.txt")));
    }

    private Guid _writer;

    private RunContext Start(TestBed bed, Access write)
    {
        var (team, agents) = bed.BuildTeam();
        Grant(bed, agents["Root"], write);
        return bed.ActAs(agents["Root"], bed.StartTask(team));
    }

    private void Grant(TestBed bed, Agent agent, Access write) => bed.Store.Write(s =>
    {
        s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = agent.Id, Version = 1, Folders = [new FolderRule(_work, Access.Allow, write, Access.Deny)] });
        return 0;
    });

    private string Version(TestBed bed, RunContext ctx) =>
        JsonDocument.Parse(bed.Exec(ctx, "fs_stat", new { path = Path.Combine(_work, "config.txt") }).ResultJson).RootElement.GetProperty("version").GetString()!;

    private static Guid Delegate(TestBed bed, Agent lead, Ticket root, Agent to)
    {
        var ctx = bed.ActAs(lead, root);
        return TestBed.ResultId(bed.Exec(ctx, "CreateChildTicket", new
        {
            assigneeAgentId = to.Id, title = "Задача " + to.Name, description = "Сделать", acceptanceCriteria = "Готово",
        }));
    }

    private static AgentCommand Command(string id, string operation, object payload) =>
        new(id, operation, JsonSerializer.SerializeToElement(payload, CommandJson.Options));

    private static ProviderTurnResult Reply(params AgentCommand[] commands) =>
        new() { Success = true, OutputJson = JsonSerializer.Serialize(new { commands }, CommandJson.Options) };
}
