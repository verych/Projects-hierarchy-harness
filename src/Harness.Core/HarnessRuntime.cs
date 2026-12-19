using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Runtime;
using Harness.Core.Security;
using Harness.Core.Teams;
using Harness.Core.Tickets;
using Harness.Core.Workspaces;

namespace Harness.Core;

/// <summary>
/// Composition of Core components with plain constructor calls. The App and the tests create one
/// instance; there is no container magic and no service locator.
/// </summary>
public sealed class HarnessRuntime : IDisposable
{
    private const string LimitsKey = "app.limits";
    private AppLimits _limits;

    public HarnessRuntime(IHarnessStore store, IEnumerable<IAgentProvider> providers, string agentsRoot,
        Func<HarnessRuntime, IEnumerable<Tools.IToolExecutor>>? tools = null, SecretMasker? masker = null,
        IReadOnlyList<string>? protectedRoots = null, BridgeOptions? bridge = null, string? fileBackupDirectory = null,
        Func<string, string?>? secrets = null)
    {
        Store = store;
        Masker = masker ?? new SecretMasker();
        Log = new RuntimeLog(Masker);
        Providers = new ProviderRegistry(providers);
        _limits = store.Read(s => s.Settings.Get(LimitsKey)) is { } json
            ? JsonSerializer.Deserialize<AppLimits>(json) ?? new AppLimits()
            : new AppLimits();
        AgentsRoot = agentsRoot;

        Mailbox = new Mailbox(Log);
        Cards = new Context.AgentCards(Providers);
        Workflow = new TicketWorkflow(Log, Mailbox) { Cards = Cards };
        TicketControl = new TicketControl(Log, Workflow);
        Teams = new TeamEditor(store, Log, Providers);
        Lifecycle = new RunLifecycle(Log);
        Failures = new FailureHandler(Log, Lifecycle, Workflow, Mailbox, () => _limits);
        Approvals = new Tools.ApprovalService(store, Log, Mailbox);
        Workspaces = new WorkspaceService(store, Log, protectedRoots ?? [agentsRoot]);
        WorkspaceIntegration = new WorkspaceIntegration(store, Log);
        WorkspaceRelease = Workspaces.ReleaseForTickets;
        if (fileBackupDirectory is not null && OperatingSystem.IsWindows())
        {
            Backups = new Tools.Files.FileBackupStore(store, Log, fileBackupDirectory);
            if (Harness.Core.Tools.Git.SafeGit.Locate() is { } gitExe)
                Git = new Harness.Core.Tools.Git.SafeGit(gitExe, Path.Combine(fileBackupDirectory, "..", "runtime", "git-safe-home"));
            var git = Git;
            Reconciler = new Tools.ToolReconciler(store, Log, git is null ? null : (repo, _) => OperatingSystem.IsWindows() ? git.Head(repo) : null);
        }
        if (OperatingSystem.IsWindows())
            Shell = new Tools.Shell.ShellRunner(store, Log);
        Func<string, bool> shellAdmitted = profile => OperatingSystem.IsWindows() && Shell?.IsAdmitted(profile) == true;
        ShellAdmitted = shellAdmitted;
        Tools = new Tools.ToolBroker(store, Log, Approvals, tools?.Invoke(this) ?? []);
        Commands = new CommandProcessor(store, Log, Workflow, TicketControl, Mailbox, () => _limits, Tools);
        if (bridge is not null && OperatingSystem.IsWindows())
            Bridge = new Tools.Bridge.BrokerHost(store, Log, bridge.RuntimeDirectory, bridge.BridgeExecutable, bridge.VerifyClientImage);
        ToolModes = new Tools.ToolModeChecker(store, Log, Providers, Tools, shellAdmitted, Bridge);
        // Proxy credentials are masked everywhere from the moment they are resolved for a run.
        Func<string, string?>? maskedSecrets = secrets is null ? null : reference =>
        {
            var value = secrets(reference);
            foreach (var part in (value ?? "").Split(':', 2))
                Masker.Register(part);
            return value;
        };
        Secrets = maskedSecrets;
        var planner = new TurnPlanner(Providers, Lifecycle, () => Tools.Operations, () => OperatingSystem.IsWindows() && Bridge?.IsAvailable == true,
            shellAdmitted, maskedSecrets, Cards);
        var executor = new RunExecutor(store, Log, Lifecycle, planner, Failures, new ContextCompactor(store, Log),
            new TurnOutcomeHandler(store, Log, Lifecycle, Commands), agentsRoot, Tools, Bridge);
        Actions = new TicketActionExecutor(store, Log, Lifecycle, Workflow, Mailbox, (s, ids) => WorkspaceRelease?.Invoke(s, ids));
        Runs = new RunControl(store, Log, Lifecycle, Workflow, TicketControl, Mailbox, () => _limits);
        Recovery = new StartupRecovery(store, Log, Lifecycle, Workflow);
        Scheduler = new Scheduler(store, Log, Lifecycle, executor, Providers, Actions,
            new ControlSweep(store, Log, Lifecycle, Workflow), new InboxDispatcher(store, Log, Lifecycle, Workflow, Mailbox),
            () => _limits, Workflow, Failures, Approvals, Workspaces);
        Schedules = new Schedules.ScheduleService(store, Log, Workflow, Mailbox, () => _limits, Providers, maskedSecrets);
        Scheduler.ScheduleTick = () => Schedules.Tick(DateTime.UtcNow);
        Commands.Schedules = new Schedules.ScheduleCommands(Schedules);
        if (OperatingSystem.IsWindows() && Backups is { } backups)
            Scheduler.Maintenance = () => { if (OperatingSystem.IsWindows()) backups.Cleanup(); };
    }

    public IHarnessStore Store { get; }
    public SecretMasker Masker { get; }
    public RuntimeLog Log { get; }
    public ProviderRegistry Providers { get; }
    public string AgentsRoot { get; }
    public Mailbox Mailbox { get; }
    /// <summary>Capability cards and ticket conditions generated from profiles, policies and adapter capabilities.</summary>
    public Context.AgentCards Cards { get; }
    public TicketWorkflow Workflow { get; }
    public TicketControl TicketControl { get; }
    public TeamEditor Teams { get; }
    public RunLifecycle Lifecycle { get; }
    public FailureHandler Failures { get; }
    public Tools.ApprovalService Approvals { get; }
    public WorkspaceService Workspaces { get; }
    public WorkspaceIntegration WorkspaceIntegration { get; }
    public Tools.ToolBroker Tools { get; }
    /// <summary>MCP bridge host; null when the bridge executable is not part of this installation.</summary>
    public Tools.Bridge.BrokerHost? Bridge { get; }
    public Tools.ToolModeChecker ToolModes { get; }
    /// <summary>ShellRunner in an AppContainer sandbox; profiles run only after the sandbox passed its probes here.</summary>
    public Tools.Shell.ShellRunner? Shell { get; }
    public Func<string, bool> ShellAdmitted { get; }
    public Schedules.ScheduleService Schedules { get; }
    /// <summary>Secret lookup (DPAPI store of the host) that also registers the value in the masker.</summary>
    public Func<string, string?>? Secrets { get; }
    /// <summary>Point backups of changed files; null when the host gives no protected folder for them.</summary>
    public Tools.Files.FileBackupStore? Backups { get; }
    public Tools.ToolReconciler? Reconciler { get; }
    /// <summary>git.exe with the safe profile, when Git is installed.</summary>
    public Harness.Core.Tools.Git.SafeGit? Git { get; }
    public CommandProcessor Commands { get; }
    public TicketActionExecutor Actions { get; }
    public RunControl Runs { get; }
    public StartupRecovery Recovery { get; }
    public Scheduler Scheduler { get; }

    /// <summary>Optional hook set by the workspace component (stage 12) to release write leases.</summary>
    public Func<IDataSession, IReadOnlyCollection<Guid>, string?>? WorkspaceRelease { get; set; }

    public AppLimits Limits => _limits;

    public void SaveLimits(AppLimits limits)
    {
        if (limits.GlobalConcurrency is < 1 or > 64 || limits.DefaultMaxRuns < 1 || limits.DefaultMaxTickets < 1
            || limits.DefaultMaxRetries < 0 || limits.DefaultDeadlineMinutes < 1 || limits.MaxRetryBackoffSeconds < 1)
            throw HarnessException.Invalid("Лимиты должны быть положительными и конечными.");
        Store.Write(s =>
        {
            s.Settings.Set(LimitsKey, JsonSerializer.Serialize(limits));
            return Log.Emit(s, new EventScope(), EventTypes.TeamChanged, "Изменены лимиты исполнения", byUser: true, details: limits);
        });
        _limits = limits;
    }

    /// <summary>Startup order: recovery first, then the scheduler loop.</summary>
    public StartupRecovery.Report Start()
    {
        var report = Recovery.Recover();
        Schedules.Recover(DateTime.UtcNow);
        if (OperatingSystem.IsWindows() && Bridge is not null)
        {
            Bridge.RevokeAllStale();
            Bridge.Start();
        }
        Scheduler.Start();
        return report;
    }

    public void Dispose()
    {
        Scheduler.Dispose();
        if (OperatingSystem.IsWindows())
            Bridge?.Dispose();
    }
}

/// <summary>Where the MCP bridge lives and where per-turn binding files go (protected, outside agent roots).</summary>
public sealed record BridgeOptions(string RuntimeDirectory, string BridgeExecutable, bool VerifyClientImage = true);
