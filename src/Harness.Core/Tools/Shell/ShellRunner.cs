using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools.Shell;

/// <summary>
/// A reviewed command profile (spec 13 section 13): full executable path, fixed leading arguments, a narrow
/// rule for extra arguments, limits. Not a raw exec: the agent chooses a profile, a working folder and a few
/// checked arguments; the code that runs (MSBuild targets, tests) is contained by the OS sandbox, not by this list.
/// </summary>
public sealed record CommandProfile(string Id, string Description, string Executable, IReadOnlyList<string> Fixed,
    Func<IReadOnlyList<string>, string?> CheckArgs, TimeSpan MaxTime);

/// <summary>
/// ShellRunner (plan 24): command profiles in a Windows AppContainer with a kill-on-close job. A profile is
/// admitted only after the sandbox passed the negative probes on this machine and the profile's own smoke
/// worked; the evidence is stored per profile, Windows build and tool version. Without it nothing runs.
/// The sandbox has no network, so packages come only from the user's NuGet cache, and only after the user
/// shared it: one read-only ACE for the harness capability, set once (the cache is large) and shared by all containers.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellRunner(IHarnessStore store, RuntimeLog log, string containerPrefix = "HierarchyHarness.Shell", string? packageCache = null)
{
    public const string ProviderKey = "shell";
    public const string PackageCapability = "hierarchyHarnessPackageCacheRead";

    public IReadOnlyList<CommandProfile> Profiles { get; } = BuiltIn();

    /// <summary>The user's NuGet global packages folder (NUGET_PACKAGES of the host or the default under the profile).</summary>
    public string PackageCache { get; } = packageCache ?? (System.Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
        ? configured : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".nuget", "packages"));

    public AppContainerSandbox Sandbox(Guid agentId) =>
        new($"{containerPrefix}.{agentId:N}"[..Math.Min(64, containerPrefix.Length + 33)], [PackageCapability]);

    public CommandProfile? Find(string id) => Profiles.FirstOrDefault(p => p.Id == id);

    public string Fingerprint(CommandProfile profile) =>
        $"appcontainer-2|{System.Environment.OSVersion.Version}|{profile.Executable}|{(File.Exists(profile.Executable) ? File.GetLastWriteTimeUtc(profile.Executable).Ticks : 0)}" +
        $"|packages={(PackageCacheShared() ? PackageCache : "-")}";

    /// <summary>True when the package cache grants read to the harness capability.</summary>
    public bool PackageCacheShared()
    {
        if (!Directory.Exists(PackageCache))
            return false;
        var sid = new SecurityIdentifier(AppContainerSandbox.CapabilitySid(PackageCapability));
        return new DirectoryInfo(PackageCache).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(r => r.IdentityReference == sid && r.AccessControlType == AccessControlType.Allow);
    }

    /// <summary>
    /// Shares the package cache read-only with every sandbox, or takes it back. Windows writes the inherited
    /// ACE into the whole tree, which takes a while on a large cache; it is done once, not per run.
    /// </summary>
    public Task SharePackageCacheAsync(bool share, CancellationToken ct) => Task.Run(() =>
    {
        var sid = new SecurityIdentifier(AppContainerSandbox.CapabilitySid(PackageCapability));
        Directory.CreateDirectory(PackageCache);
        var dir = new DirectoryInfo(PackageCache);
        var security = dir.GetAccessControl();
        security.PurgeAccessRules(sid);
        if (share)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
        store.Write(s => log.Emit(s, new EventScope(), EventTypes.ToolModeChecked,
            share ? $"Песочнице команд выдан кэш NuGet только на чтение: {PackageCache}" : "Доступ песочницы к кэшу NuGet снят", byUser: true));
    }, ct);

    /// <summary>True when the sandbox evidence for this profile is Verified and still matches this machine.</summary>
    public bool IsAdmitted(string profileId) => Find(profileId) is { } profile && store.Read(s =>
        s.ToolModes.GetEvidence(ProviderKey, null, ExecutionMode.BrokerOnly, profileId)) is { Status: EvidenceStatus.Verified } proof
        && proof.Fingerprint == Fingerprint(profile);

    public IReadOnlyList<ToolModeEvidence> Evidence() => store.Read(s => s.ToolModes.ListEvidence(ProviderKey, null));

    /// <summary>
    /// The research stand: negative probes of the sandbox (read, write, delete outside, PowerShell, Node, network,
    /// process tree) plus each profile's smoke. Stores one evidence row per profile.
    /// </summary>
    public async Task<IReadOnlyList<ToolModeEvidence>> VerifyAsync(string workRoot, CancellationToken ct)
    {
        var sandbox = new AppContainerSandbox($"{containerPrefix}.Verify", [PackageCapability]);
        var checks = await ShellProbes.RunAsync(sandbox, workRoot, PackageCacheShared() ? PackageCache : null, ct);
        var isolation = checks.All(c => c.Passed);
        var results = new List<ToolModeEvidence>();
        foreach (var profile in Profiles)
        {
            var smoke = isolation ? await ShellProbes.SmokeAsync(this, sandbox, profile, workRoot, ct) : new ToolCheck($"Профиль {profile.Id} работает в песочнице", false, "изоляция не подтверждена");
            var all = checks.Append(smoke).ToList();
            results.Add(new ToolModeEvidence
            {
                ProviderId = ProviderKey, Mode = ExecutionMode.BrokerOnly, Transport = profile.Id,
                Status = all.All(c => c.Passed) ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
                CliVersion = File.Exists(profile.Executable) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(profile.Executable).ProductVersion : null,
                OsBuild = System.Environment.OSVersion.VersionString, Fingerprint = Fingerprint(profile), Checks = all, CheckedAt = DateTime.UtcNow,
            });
        }
        store.Write(s =>
        {
            foreach (var e in results)
                s.ToolModes.UpsertEvidence(e);
            return log.Emit(s, new EventScope(), EventTypes.ToolModeChecked,
                "Проверка песочницы команд: " + string.Join(", ", results.Select(r => $"{r.Transport} {r.Status}")), byUser: true);
        });
        return results;
    }

    /// <summary>Runs one admitted profile for an agent in its own container; the work folder is granted only for the run.</summary>
    public async Task<SandboxResult> RunAsync(Guid agentId, CommandProfile profile, IReadOnlyList<string> args, string workFolder,
        TimeSpan timeout, CancellationToken ct)
    {
        var sandbox = Sandbox(agentId);
        var home = Path.Combine(sandbox.Folder(), "home");
        Directory.CreateDirectory(home);
        var revoke = sandbox.Grant(workFolder, FileSystemRights.Modify | FileSystemRights.Synchronize);
        try
        {
            return await sandbox.RunAsync(profile.Executable, [.. profile.Fixed, .. args], workFolder, Environment(profile, home, Packages(home)), timeout, ct);
        }
        finally
        {
            revoke();
        }
    }

    /// <summary>The shared read-only cache when the user granted it, otherwise an empty folder of the container.</summary>
    internal string Packages(string home) => PackageCacheShared() ? PackageCache : Path.Combine(home, "nuget");

    internal static Dictionary<string, string> Environment(CommandProfile profile, string home, string packages)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Machine folders only (NuGet and MSBuild resolve them and fail on an empty path); nothing from the user's profile.
        foreach (var name in new[] { "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS",
                     "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
                     "ProgramData", "ALLUSERSPROFILE" })
            if (System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                env[name] = value;
        env["PATH"] = Path.GetDirectoryName(profile.Executable) + ";" + Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows), "System32");
        env["TEMP"] = env["TMP"] = Path.Combine(home, "tmp");
        Directory.CreateDirectory(env["TEMP"]);
        env["USERPROFILE"] = env["HOME"] = env["APPDATA"] = env["LOCALAPPDATA"] = home;
        env["DOTNET_CLI_HOME"] = home;
        env["NUGET_PACKAGES"] = packages;
        env["DOTNET_NOLOGO"] = env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["MSBUILDDISABLENODEREUSE"] = "1";
        // No network in the sandbox: skip what would only try it (workload notices, tool PATH setup).
        env["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
        env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        return env;
    }

    private static List<CommandProfile> BuiltIn()
    {
        var dotnet = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        static string? Check(IReadOnlyList<string> args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (a is "-c" or "--configuration")
                {
                    if (i + 1 >= args.Count || args[i + 1] is not ("Debug" or "Release"))
                        return "-c допускает только Debug или Release.";
                    i++;
                }
                else if (a == "--no-restore")
                    continue;
                else if (a.StartsWith('-') || a.Contains("..") || Path.IsPathRooted(a) || a.IndexOfAny([';', '&', '|', '%', '"', '\'']) >= 0)
                    return $"Аргумент {a} не разрешён профилем.";
            }
            return null;
        }
        return
        [
            new("dotnet-build", "dotnet build проекта в рабочей папке", dotnet, ["build", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false"], Check, TimeSpan.FromMinutes(20)),
            new("dotnet-test", "dotnet test проекта в рабочей папке", dotnet, ["test", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false"], Check, TimeSpan.FromMinutes(30)),
        ];
    }
}

/// <summary>shell_run executor: profile, working folder and arguments are checked by Core; the process runs only in the verified sandbox.</summary>
[SupportedOSPlatform("windows")]
public sealed class ShellToolExecutor(PermissionEvaluator permissions, ShellRunner runner, RuntimeLog log) : IToolExecutor
{
    public IReadOnlySet<string> Operations { get; } = new HashSet<string>(StringComparer.Ordinal) { "shell_run" };

    public PreparedToolOperation Prepare(RunContext context, AgentCommand command)
    {
        var p = new Payload(command.Payload);
        var (profile, args, decision) = Read(context.Run.Id, command.Operation, p, null);
        var timeout = p.OptInt("timeoutSec", (int)profile.MaxTime.TotalSeconds, 1, (int)profile.MaxTime.TotalSeconds);
        p.NoOtherFields();
        var payload = JsonSerializer.SerializeToElement(new { commandProfileId = profile.Id, args, cwd = decision.Path.FullPath, timeoutSec = timeout }, CommandJson.Options);
        return new PreparedToolOperation(command with { Payload = payload }, decision.PolicyVersion, decision.Access == Access.Ask,
            payload.GetRawText(), $"{profile.Id} в {decision.Path.FullPath}",
            $"Команда: {profile.Executable} {string.Join(' ', profile.Fixed.Concat(args))}\nПапка: {decision.Path.FullPath}\n" +
            "Запуск в песочнице AppContainer: без сети, без доступа к файлам вне этой папки.") { Target = decision.Path.FullPath };
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, AgentCommand command, CancellationToken ct)
    {
        var p = new Payload(command.Payload);
        CommandProfile profile;
        IReadOnlyList<string> args;
        PathDecision decision;
        int timeout;
        try
        {
            (profile, args, decision) = Read(context.Run.Run.Id, command.Operation, p, context.PolicyVersion);
            timeout = p.OptInt("timeoutSec", 600, 1, 3600);
            p.NoOtherFields();
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "shell", profile = profile.Id, cwd = decision.Path.FullPath }));
        }
        catch (HarnessException ex)
        {
            throw new ToolNotExecutedException(ex.Message, ex);
        }
        var result = await runner.RunAsync(context.Run.Agent.Id, profile, args, decision.Path.FullPath, TimeSpan.FromSeconds(timeout), ct);
        if (result.TimedOut || result.Cancelled || !result.TreeStopped)
            // The build may have written part of its artifacts in the work folder: the outcome is reconciled, not retried.
            throw new IOException(result.TimedOut ? "Команда прервана по тайм-ауту." : "Команда остановлена до завершения.");
        var cap = decision.Policy.MaxToolOutputBytes / 2;
        var output = log.Masker.Apply(result.Output.Length > cap ? "...[начало обрезано]\n" + result.Output[^cap..] : result.Output);
        var tests = TestRunSummary.Parse(result.Output);
        return new(new { profile = profile.Id, exitCode = result.ExitCode, tests, output, truncated = result.OutputTruncated || result.Output.Length > cap },
            $"{profile.Id}: код {result.ExitCode}" + (tests is null ? "" : ", тесты: " + tests), result.OutputTruncated);
    }

    private (CommandProfile Profile, IReadOnlyList<string> Args, PathDecision Decision) Read(Guid runId, string operation, Payload p, long? policyVersion)
    {
        var profile = runner.Find(p.Str("commandProfileId", 100)) ?? throw HarnessException.Invalid("Неизвестный профиль команды.");
        var args = p.OptStrings("args", 50);
        var decision = permissions.ResolvePath(runId, operation, p.Str("cwd", 1000), Need.Write, policyVersion);
        if (!decision.Policy.ShellProfiles.Contains(profile.Id))
            throw HarnessException.Denied($"Профиль {profile.Id} не выдан сотруднику.");
        if (!runner.IsAdmitted(profile.Id))
            throw new HarnessException("SandboxUnavailable", $"Профиль {profile.Id} не допущен: песочница ОС не проверена на этой машине.");
        if (!Directory.Exists(decision.Path.FullPath))
            throw HarnessException.Invalid("cwd должен быть каталогом.");
        if (profile.CheckArgs(args) is { } problem)
            throw HarnessException.Invalid(problem);
        return (profile, args, decision);
    }
}
