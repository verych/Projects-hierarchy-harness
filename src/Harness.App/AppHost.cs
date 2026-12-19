using Harness.App.Bridge;
using Harness.App.Operations;
using Harness.Core;
using Harness.Core.Providers;
using Harness.Core.Tools;
using Harness.Core.Tools.Git;
using Harness.Providers.Claude;
using Harness.Providers.Codex;
using Harness.Providers.OpenAiApi;
using Harness.Providers.Test;
using Harness.Storage;

namespace Harness.App;

/// <summary>
/// Composition root of the desktop app with plain constructors: data folder ownership, storage with
/// migrations, providers, runtime and the bridge operations. No UI types here, so it is testable.
/// </summary>
public sealed class AppHost : IDisposable
{
    private AppHost(DataDirectory data, SqliteHarnessStore store, SecretStore secrets, HarnessRuntime runtime, BridgeDispatcher bridge)
    {
        Data = data;
        Store = store;
        Secrets = secrets;
        Runtime = runtime;
        Bridge = bridge;
    }

    public DataDirectory Data { get; }
    public SqliteHarnessStore Store { get; }
    public SecretStore Secrets { get; }
    public HarnessRuntime Runtime { get; }
    public BridgeDispatcher Bridge { get; }

    public static AppHost Create(string dataRoot, string agentsRoot, Func<Task<string?>> pickFolder)
    {
        var data = new DataDirectory(dataRoot);
        data.AcquireOwnership();
        HostLog.Path = Path.Combine(data.Root, "host.log");
        var store = new SqliteHarnessStore(data.DatabasePath);
        store.Initialize(data.BackupDirectory);
        var secrets = new SecretStore(data.SecretsDirectory);

        IAgentProvider[] providers =
        [
            new ScriptedProvider(),
            new ClaudeCodeProvider(),
            new CodexProvider(),
            new OpenAiApiProvider(secrets.Load),
        ];
        var runtime = new HarnessRuntime(store, providers, agentsRoot,
            rt =>
            {
                var evaluator = new PermissionEvaluator(rt.Store, [data.Root, agentsRoot], rt.Workspaces.CheckWrite);
                var identity = new Lazy<(string, string)?>(() => rt.Git is { } g ? SafeGit.UserIdentity(g.Executable) : null);
                var executors = new List<IToolExecutor> { new FileToolExecutor(evaluator, rt.Log, rt.Backups) };
                if (rt.Git is { } git)
                    executors.Add(new GitToolExecutor(evaluator, rt.Store, git, () => identity.Value));
                if (rt.Shell is { } shell)
                    executors.Add(new Core.Tools.Shell.ShellToolExecutor(evaluator, shell, rt.Log));
                return executors;
            },
            protectedRoots: [data.Root, agentsRoot],
            bridge: new BridgeOptions(Path.Combine(data.Root, "runtime"), Path.Combine(AppContext.BaseDirectory, "broker", "Harness.ToolBroker.exe")),
            fileBackupDirectory: Path.Combine(data.Root, "file-backups"),
            secrets: secrets.Load);
        foreach (var profile in store.Read(s => s.Settings.ListProfiles()))
        {
            if (profile.SecretRef is { } reference)
                runtime.Masker.Register(secrets.Load(reference)); // secrets are masked everywhere from the first event
        }

        var bridge = new BridgeDispatcher(runtime.Masker);
        new TeamOperations(runtime).Register(bridge);
        new WorkOperations(runtime).Register(bridge);
        new ViewOperations(runtime).Register(bridge);
        new MediaOperations(runtime).Register(bridge);
        new SettingsOperations(runtime, secrets).Register(bridge);
        new SystemOperations(runtime, data.Root, data.ExportDirectory, pickFolder).Register(bridge);
        new DiagnosticsOperations(runtime, data.ExportDirectory).Register(bridge);
        new ToolOperations(runtime, new PolicyEditor(store, runtime.Log, [data.Root, agentsRoot], runtime.ShellAdmitted),
            Path.Combine(data.Root, "runtime")).Register(bridge);
        new WorkspaceOperations(runtime).Register(bridge);
        new NetworkOperations(runtime, secrets).Register(bridge);
        new ScheduleOperations(runtime).Register(bridge);
        return new AppHost(data, store, secrets, runtime, bridge);
    }

    public Core.Runtime.StartupRecovery.Report Start() => Runtime.Start();

    public void Dispose()
    {
        try
        {
            Runtime.Scheduler.StopAsync().Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // Shutdown: running CLI processes die with the job object anyway.
        }
        Runtime.Dispose();
        Data.Dispose();
    }
}
