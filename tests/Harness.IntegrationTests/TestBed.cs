using Harness.Core;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tickets;
using Harness.Providers.Test;
using Harness.Storage;
using Microsoft.Data.Sqlite;

namespace Harness.IntegrationTests;

/// <summary>Real SQLite database in a temp folder plus a runtime wired with plain constructors.</summary>
public sealed class TestBed : IDisposable
{
    public TestBed(Func<ProviderTurnRequest, CancellationToken, Task<ProviderTurnResult>>? handler = null,
        IEnumerable<IAgentProvider>? extraProviders = null, AppLimits? limits = null, bool withTools = false, bool bridge = false,
        bool requirePlan = false)
    {
        Root = Path.Combine(Path.GetTempPath(), "hh-tests", Guid.NewGuid().ToString("N"));
        Data = new DataDirectory(Path.Combine(Root, "data"));
        Directory.CreateDirectory(Data.Root);
        Store = new SqliteHarnessStore(Data.DatabasePath);
        Store.Initialize(Data.BackupDirectory);
        Provider = new ScriptedProvider(handler);
        var agentsRoot = Path.Combine(Root, "agents");
        Runtime = new HarnessRuntime(Store, [Provider, .. extraProviders ?? []], agentsRoot,
            withTools ? rt =>
            {
                var evaluator = new Core.Tools.PermissionEvaluator(rt.Store, [Data.Root, agentsRoot], rt.Workspaces.CheckWrite);
                Gateway = new Core.Tools.FileToolExecutor(evaluator, rt.Log, rt.Backups);
                Git = rt.Git is null ? null : new Core.Tools.Git.GitToolExecutor(evaluator, rt.Store, rt.Git, () => ("Harness Test", "test@harness.local"));
                var executors = new List<Core.Tools.IToolExecutor> { Gateway };
                if (Git is not null)
                    executors.Add(Git);
                if (rt.Shell is not null)
                    executors.Add(new Core.Tools.Shell.ShellToolExecutor(evaluator, rt.Shell, rt.Log));
                return executors;
            } : null,
            protectedRoots: [Data.Root, agentsRoot],
            bridge: bridge ? new BridgeOptions(Path.Combine(Data.Root, "runtime"), BridgeExecutable) : null,
            fileBackupDirectory: Path.Combine(Data.Root, "file-backups"));
        // Older scripted scenarios delegate straight away; the plan rule has its own tests (and real smoke).
        Runtime.Commands.RequirePlan = requirePlan;
        if (bridge)
            Runtime.Bridge!.Start();
        if (limits is not null)
            Runtime.SaveLimits(limits);
    }

    /// <summary>
    /// The real Harness.ToolBroker.exe built next to the tests (same configuration), or the one from a published
    /// package when HH_BRIDGE_EXE points at it (plan 27.4: the bridge from the installed package).
    /// </summary>
    public static string BridgeExecutable
    {
        get
        {
            if (Environment.GetEnvironmentVariable("HH_BRIDGE_EXE") is { Length: > 0 } published)
                return published;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HierarchyHarness.slnx")))
                dir = dir.Parent;
            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
            return Path.Combine(dir!.FullName, "src", "Harness.ToolBroker", "bin", configuration, "net10.0-windows", "win-x64", "Harness.ToolBroker.exe");
        }
    }

    public string Root { get; }
    public DataDirectory Data { get; }
    public SqliteHarnessStore Store { get; }
    public ScriptedProvider Provider { get; }
    public Core.Tools.FileToolExecutor? Gateway { get; private set; }
    public Core.Tools.Git.GitToolExecutor? Git { get; private set; }
    public HarnessRuntime Runtime { get; }

    /// <summary>Builds a team: root -> each path "A/B/C" creates the chain. Returns name -> agent.</summary>
    public (Team Team, Dictionary<string, Agent> Agents) BuildTeam(params string[] paths)
    {
        var team = Runtime.Teams.CreateTeam("Команда", "Root", "Заказчик");
        var agents = new Dictionary<string, Agent> { ["Root"] = Store.Read(s => s.Teams.GetAgent(team.RootAgentId))! };
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            var parent = "Root";
            foreach (var name in parts)
            {
                if (!agents.ContainsKey(name))
                    agents[name] = Runtime.Teams.AddAgent(agents[parent].Id, name, name + " role");
                parent = name;
            }
        }
        return (team, agents);
    }

    public void SetInstructions(Agent agent, string instructions) => Configure(agent, u => u with { Instructions = instructions });

    public Agent Configure(Agent agent, Func<Core.Teams.AgentUpdate, Core.Teams.AgentUpdate> change)
    {
        var a = Store.Read(s => s.Teams.GetAgent(agent.Id))!;
        return Runtime.Teams.UpdateAgent(change(new Core.Teams.AgentUpdate
        {
            AgentId = a.Id, ExpectedConfigVersion = a.ConfigVersion, Name = a.Name, Role = a.Role,
            RoleDescription = a.RoleDescription, Instructions = a.Instructions, ProviderId = a.ProviderId, ProfileId = a.ProfileId,
            ModelId = a.ModelId, Model = a.Model, Run = a.Run, Context = a.Context, IsEnabled = a.IsEnabled,
        }));
    }

    /// <summary>Provider handler that never answers until cancelled (a hanging CLI).</summary>
    public static async Task<ProviderTurnResult> Hang(ProviderTurnRequest r, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return ProviderTurnResult.Fail(FailureKind.UnknownFailure, "unreachable");
    }

    public IReadOnlyList<AgentRun> Runs(Guid agentId) => Store.Read(s => s.Runs.ListByAgent(agentId, 100));

    public IReadOnlyList<RuntimeEvent> Events(string type) =>
        Store.Read(s => s.Events.Query(new EventQuery { Types = [type], MaxDetail = EventDetail.Diagnostic, Limit = 200 }));

    /// <summary>Runs scheduler passes until nothing changes (no runnable work) or the pass limit is hit.</summary>
    public async Task DrainAsync(int maxPasses = 200)
    {
        long lastSeq = -1;
        var quiet = 0;
        for (var i = 0; i < maxPasses; i++)
        {
            Runtime.Scheduler.RunOnce();
            await Runtime.Scheduler.WhenIdleAsync();
            var seq = Store.Read(s => s.Events.MaxSequence());
            quiet = seq == lastSeq ? quiet + 1 : 0;
            if (quiet >= 2)
                return;
            lastSeq = seq;
        }
    }

    public Ticket Ticket(Guid id) => Store.Read(s => s.Tickets.Get(id))!;

    /// <summary>Creates and claims a Running run for the agent's current assignment, as the scheduler would.</summary>
    public Core.Commands.RunContext ActAs(Agent agent, Ticket ticket) => Store.Write(s =>
    {
        var a = s.Teams.GetAgent(agent.Id)!;
        var t = s.Tickets.Get(ticket.Id)!;
        foreach (var old in s.Runs.ListByAgent(a.Id, 100).Where(r => !r.IsTerminal))
            Runtime.Lifecycle.SetStatus(s, old, old.Status is RunStatus.Running ? RunStatus.Completed : RunStatus.Cancelled, "test");
        var run = Runtime.Lifecycle.CreateRun(s, a, t, null, false)!;
        Assert.True(s.Runs.TryAcquireExecution(a.Id, run.Id, s.Now));
        Runtime.Lifecycle.SetStatus(s, run, RunStatus.Running);
        Runtime.Workflow.MarkInProgress(s, t);
        return new Core.Commands.RunContext(run, a);
    });

    public Core.Commands.CommandOutcome Exec(Core.Commands.RunContext ctx, string operation, object payload, string? commandId = null)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToElement(payload, Core.Commands.CommandJson.Options);
        return Runtime.Commands.ExecuteAsync(ctx, new Core.Commands.AgentCommand(commandId ?? Guid.NewGuid().ToString(), operation, json),
            CancellationToken.None).GetAwaiter().GetResult();
    }

    public static Guid ResultId(Core.Commands.CommandOutcome o, string name = "ticketId")
    {
        Assert.True(o.Ok, o.ResultJson);
        using var doc = System.Text.Json.JsonDocument.Parse(o.ResultJson);
        return doc.RootElement.GetProperty(name).GetGuid();
    }

    /// <summary>Exercises the same host replay as RunExecutor, without asking the model to repeat a write.</summary>
    public Core.Commands.CommandOutcome CompleteApproved(Core.Commands.RunContext context)
    {
        var id = Store.Read(s => s.Tools.ListWaitingInvocations(context.Run.Id)
            .Single(i => i.ApprovalId is { } approval && s.Tools.GetApproval(approval)?.State == ApprovalState.Approved).Id);
        Runtime.Tools.ResumeApprovedAsync(context.Run.Id, CancellationToken.None).GetAwaiter().GetResult();
        return Store.Read(s => System.Text.Json.JsonSerializer.Deserialize<Core.Commands.CommandOutcome>(
            s.Tools.GetInvocation(id)!.OutcomeJson!, Core.Commands.CommandJson.Options))!;
    }

    public Ticket StartTask(Team team, string title = "Сделать авторизацию") =>
        Runtime.Runs.StartTask(team.Id, new NewTicket(title, "Описание: " + title, "Готово и проверено"));

    public void Dispose()
    {
        Runtime.Dispose();
        Store.ReleasePool(); // only this bed's database: other tests run in parallel

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp folder cleanup is best effort.
        }
    }
}
