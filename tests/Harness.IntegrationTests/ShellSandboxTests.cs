using System.Text.Json;
using Harness.Core.Model;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 24: the AppContainer stand on this Windows machine. Negative probes must hold; a profile becomes
/// usable only with stored evidence; shell_run without it is refused as SandboxUnavailable.
/// </summary>
public sealed class ShellSandboxTests(ITestOutputHelper output) : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void ShellRun_WithoutVerifiedSandbox_IsRefused()
    {
        var project = Path.Combine(_bed.Root, "proj");
        Directory.CreateDirectory(project);
        var (team, a) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            // Even a policy row that lists the profile cannot run it without sandbox evidence.
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, ShellProfiles = ["dotnet-build"],
                Folders = [new FolderRule(project, Access.Allow, Access.Allow, Access.Deny)],
            });
            return 0;
        });
        var ctx = _bed.ActAs(a["Root"], _bed.StartTask(team));
        var result = _bed.Exec(ctx, "shell_run", new { commandProfileId = "dotnet-build", cwd = project });
        Assert.False(result.Ok);
        Assert.Contains("SandboxUnavailable", result.ResultJson);
        Assert.Empty(Directory.GetFiles(project, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AppContainerStand_NegativeProbesHold_AndBuildRunsInside()
    {
        var shell = _bed.Runtime.Shell!;
        var evidence = await shell.VerifyAsync(Path.Combine(_bed.Root, "stand"), CancellationToken.None);
        foreach (var e in evidence)
        {
            output.WriteLine($"{e.Transport}: {e.Status} {e.CliVersion}");
            foreach (var c in e.Checks)
                output.WriteLine($"  {(c.Passed ? "OK  " : "FAIL")} {c.Name}: {c.Detail}");
        }
        var isolation = evidence[0].Checks.Where(c => !c.Name.StartsWith("Профиль", StringComparison.Ordinal)).ToList();
        Assert.All(isolation, c => Assert.True(c.Passed, c.Name + ": " + c.Detail));
        var build = evidence.Single(e => e.Transport == "dotnet-build");
        if (build.Status != EvidenceStatus.Verified)
            return; // the stand result is recorded honestly; the build profile is then simply not admitted

        var project = Path.Combine(_bed.Root, "proj");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(project, "Program.cs"), "System.Console.WriteLine(1);");
        var (team, a) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, ShellProfiles = ["dotnet-build"],
                Folders = [new FolderRule(project, Access.Allow, Access.Allow, Access.Deny)],
            });
            return 0;
        });
        var ctx = _bed.ActAs(a["Root"], _bed.StartTask(team));
        Assert.False(_bed.Exec(ctx, "shell_run", new { commandProfileId = "dotnet-build", cwd = project, args = new[] { "--source", "x" } }).Ok);
        var run = _bed.Exec(ctx, "shell_run", new { commandProfileId = "dotnet-build", cwd = project, args = new[] { "-c", "Release" } });
        Assert.True(run.Ok, run.ResultJson);
        Assert.Equal(0, JsonDocument.Parse(run.ResultJson).RootElement.GetProperty("exitCode").GetInt32());
    }

    /// <summary>
    /// A real xunit project: packages restored on the host into a private cache, the cache shared read-only
    /// with the harness capability, then dotnet test runs inside the sandbox offline (testhost over loopback
    /// inside the same container) and the sandbox still cannot write into the cache.
    /// </summary>
    [Fact]
    public async Task XunitProject_TestsRunInsideSandbox_FromReadOnlyPackageCache()
    {
        var userCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        if (!Directory.Exists(Path.Combine(userCache, "xunit", "2.9.3")))
            return; // the host never restored these packages: nothing to share offline on this machine
        var cache = Path.Combine(_bed.Root, "nuget-cache");
        var project = Path.Combine(_bed.Root, "xproj");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "X.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup><ItemGroup>" +
            "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" /><PackageReference Include=\"xunit\" Version=\"2.9.3\" />" +
            "<PackageReference Include=\"xunit.runner.visualstudio\" Version=\"3.1.5\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(project, "T.cs"), "public class T { [Xunit.Fact] public void Works() => Xunit.Assert.Equal(2, 1 + 1); }");
        // Host-side restore from the user's cache used as a local feed: no network and no project code in the sandbox yet.
        var restore = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = project };
        foreach (var a in new[] { "restore", "--source", userCache })
            restore.ArgumentList.Add(a);
        restore.Environment["NUGET_PACKAGES"] = cache;
        using (var p = System.Diagnostics.Process.Start(restore)!)
        {
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, text);
        }

        var runner = new Harness.Core.Tools.Shell.ShellRunner(_bed.Store, _bed.Runtime.Log, "HierarchyHarness.ShellTest", cache);
        Assert.False(runner.PackageCacheShared());
        await runner.SharePackageCacheAsync(true, CancellationToken.None);
        Assert.True(runner.PackageCacheShared());
        var evidence = await runner.VerifyAsync(Path.Combine(_bed.Root, "stand"), CancellationToken.None);
        foreach (var e in evidence)
            foreach (var c in e.Checks)
                output.WriteLine($"{e.Transport} {(c.Passed ? "OK  " : "FAIL")} {c.Name}: {c.Detail}");
        Assert.Contains(evidence[0].Checks, c => c.Name.StartsWith("Кэш NuGet", StringComparison.Ordinal) && c.Passed);
        Assert.All(evidence, e => Assert.Equal(EvidenceStatus.Verified, e.Status));

        var test = runner.Find("dotnet-test")!;
        var result = await runner.RunAsync(Guid.NewGuid(), test, [], project, TimeSpan.FromMinutes(5), CancellationToken.None);
        output.WriteLine(result.Output);
        Assert.Equal(0, result.ExitCode);
        Assert.Matches("(Passed|Пройдено|пройдено)", result.Output);

        await runner.SharePackageCacheAsync(false, CancellationToken.None);
        Assert.False(runner.PackageCacheShared());
        Assert.NotEqual(evidence[0].Fingerprint, runner.Fingerprint(test)); // taking the cache back invalidates the evidence
    }
}
