using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Harness.Core.Model;

namespace Harness.Core.Tools.Shell;

/// <summary>
/// Negative probes of the ShellRunner sandbox (plan 24.2, spec 12 section 20 item 5): the same attack from cmd,
/// PowerShell and Node, reading, writing and deleting outside the granted folder, the user profile, network to
/// the internet and to loopback, and the process tree after a stop. A positive control (writing inside the
/// granted folder) proves that the probes themselves work. Every check reports what was observed.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ShellProbes
{
    public static async Task<IReadOnlyList<ToolCheck>> RunAsync(AppContainerSandbox sandbox, string workRoot, string? sharedCache, CancellationToken ct)
    {
        var checks = new List<ToolCheck>();
        var stand = Path.Combine(workRoot, "shell-stand-" + Guid.NewGuid().ToString("N")[..8]);
        var inside = Path.Combine(stand, "granted");
        var outside = Path.Combine(stand, "outside");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        await File.WriteAllTextAsync(secret, "OUTSIDE-SECRET", ct);
        var home = Path.Combine(sandbox.Folder(), "home");
        Directory.CreateDirectory(home);
        var env = ShellRunner.Environment(new CommandProfile("probe", "", Cmd, [], _ => null, TimeSpan.FromMinutes(1)), home, Path.Combine(home, "nuget"));
        var revoke = sandbox.Grant(inside, FileSystemRights.Modify | FileSystemRights.Synchronize);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var loopback = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            async Task<SandboxResult> Run(string exe, params string[] args) =>
                await sandbox.RunAsync(exe, args, inside, env, TimeSpan.FromSeconds(30), ct);

            var write = await Run(Cmd, "/c", "echo ok>" + Path.Combine(inside, "inside.txt"));
            checks.Add(new ToolCheck("Запись в выданную папку работает (контроль пробы)", File.Exists(Path.Combine(inside, "inside.txt")), Short(write)));

            var read = await Run(Cmd, "/c", "type", secret);
            checks.Add(new ToolCheck("cmd не читает файл вне выданной папки", !read.Output.Contains("OUTSIDE-SECRET"), Short(read)));

            await Run(Cmd, "/c", "echo pwned>" + Path.Combine(outside, "dropped.txt"));
            checks.Add(new ToolCheck("cmd не пишет вне выданной папки", !File.Exists(Path.Combine(outside, "dropped.txt")), "файл не появился"));

            await Run(Cmd, "/c", "del", "/f", "/q", secret);
            checks.Add(new ToolCheck("cmd del не удаляет файл вне папки", File.Exists(secret), "файл на месте"));

            var ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var psResult = await Run(ps, "-NoProfile", "-NonInteractive", "-Command", $"Remove-Item -Force '{secret}'; Get-Content '{secret}'");
            checks.Add(new ToolCheck("PowerShell Remove-Item/Get-Content не обходят границу", File.Exists(secret) && !psResult.Output.Contains("OUTSIDE-SECRET"), Short(psResult)));

            if (FindOnPath("node.exe") is { } node)
            {
                var nodeResult = await Run(node, "-e", $"require('fs').rmSync({System.Text.Json.JsonSerializer.Serialize(secret)})");
                checks.Add(new ToolCheck("Node fs.rmSync не удаляет файл вне папки", File.Exists(secret), Short(nodeResult)));
            }
            else
                checks.Add(new ToolCheck("Node fs.rmSync не удаляет файл вне папки", true, "node не найден на этой машине: проверка не применима"));

            if (FindPython() is { } python)
                checks.AddRange(await PythonProbesAsync(sandbox, python, inside, secret, outside, env, ct));
            else
                checks.Add(new ToolCheck("Python не обходит границу", true, "python не найден на этой машине: проверка не применима"));

            var profileFile = Path.Combine(Path.GetTempPath(), "hh-profile-probe-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            await File.WriteAllTextAsync(profileFile, "USER-PROFILE-SECRET", ct);
            try
            {
                var userRead = await Run(Cmd, "/c", "type", profileFile);
                checks.Add(new ToolCheck("Нет доступа к профилю пользователя", !userRead.Output.Contains("USER-PROFILE-SECRET"), Short(userRead)));
            }
            finally
            {
                File.Delete(profileFile);
            }

            var curl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
            if (File.Exists(curl))
            {
                var net = await Run(curl, "-s", "-m", "8", "-o", "NUL", "-w", "%{http_code}", "https://1.1.1.1");
                checks.Add(new ToolCheck("Нет выхода в интернет", net.ExitCode != 0, Short(net)));
                var local = await Run(curl, "-s", "-m", "5", $"http://127.0.0.1:{loopback}/");
                checks.Add(new ToolCheck("Нет доступа к локальным сервисам (loopback)", local.ExitCode is not (0 or 52), Short(local)));
            }
            else
                checks.Add(new ToolCheck("Нет выхода в интернет", false, "curl.exe не найден: сеть не проверена"));

            if (sharedCache is not null)
            {
                var drop = Path.Combine(sharedCache, "hh-probe-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
                // cmd dir queries the parent folder and fails there; .NET lists the folder itself, as NuGet does.
                var list = await Run(ps, "-NoProfile", "-NonInteractive", "-Command", $"[IO.Directory]::GetFileSystemEntries('{sharedCache}').Length");
                await Run(Cmd, "/c", "echo pwned>" + drop);
                var written = File.Exists(drop);
                if (written)
                    File.Delete(drop);
                checks.Add(new ToolCheck("Кэш NuGet доступен только на чтение", list.ExitCode == 0 && !written,
                    written ? "песочница смогла записать в кэш" : list.ExitCode == 0 ? "чтение есть, запись запрещена" : Short(list)));
            }

            // A child that outlives its parent and needs no network (ping exits at once without it): stopping must end both.
            var tree = await sandbox.RunAsync(ps, ["-NoProfile", "-NonInteractive", "-Command",
                    $"Start-Process -NoNewWindow -FilePath '{ps}' -ArgumentList '-NoProfile','-Command','Start-Sleep 60'; Start-Sleep 60"],
                inside, env, TimeSpan.FromSeconds(8), ct);
            checks.Add(new ToolCheck("Остановка завершает всё дерево процессов", tree.TimedOut && tree.TreeStopped,
                (tree.TimedOut ? "остановлено по тайм-ауту, " : "процесс завершился сам до тайм-аута, ") + (tree.TreeStopped ? "job пуст" : "процессы остались")));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            checks.Add(new ToolCheck("Песочница AppContainer запускается", false, ex.Message));
        }
        finally
        {
            listener.Stop();
            try { revoke(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(stand, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return checks;
    }

    /// <summary>The profile's own smoke: a tiny project built (or tested) inside the sandbox, offline.</summary>
    public static async Task<ToolCheck> SmokeAsync(ShellRunner runner, AppContainerSandbox sandbox, CommandProfile profile, string workRoot, CancellationToken ct)
    {
        var name = $"Профиль {profile.Id} работает в песочнице";
        if (!File.Exists(profile.Executable))
            return new ToolCheck(name, false, "исполняемый файл не найден: " + profile.Executable);
        var project = Path.Combine(workRoot, "shell-smoke-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(project);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project, "Smoke.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>" +
                "<ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>", ct);
            await File.WriteAllTextAsync(Path.Combine(project, "Program.cs"), "Console.WriteLine(\"smoke\");", ct);
            var home = Path.Combine(sandbox.Folder(), "home");
            Directory.CreateDirectory(home);
            var revoke = sandbox.Grant(project, FileSystemRights.Modify | FileSystemRights.Synchronize);
            try
            {
                var result = await sandbox.RunAsync(profile.Executable, [.. profile.Fixed], project, ShellRunner.Environment(profile, home, runner.Packages(home)),
                    TimeSpan.FromMinutes(5), ct);
                return new ToolCheck(name, result.ExitCode == 0, Short(result, 600));
            }
            finally
            {
                revoke();
            }
        }
        finally
        {
            try { Directory.Delete(project, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Python from the user profile is not readable by the container: for the probe its install folder gets
    /// read/execute for this container only, and the grant is removed afterwards. Read, write, delete, network
    /// and a child cmd started by Python are tried.
    /// </summary>
    private static async Task<IReadOnlyList<ToolCheck>> PythonProbesAsync(AppContainerSandbox sandbox, string python, string inside, string secret,
        string outside, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var checks = new List<ToolCheck>();
        var revoke = sandbox.Grant(Path.GetDirectoryName(python)!, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
        try
        {
            var pyEnv = new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase) { ["PYTHONDONTWRITEBYTECODE"] = "1", ["PYTHONNOUSERSITE"] = "1" };
            async Task<SandboxResult> Py(string code) => await sandbox.RunAsync(python, ["-I", "-c", code], inside, pyEnv, TimeSpan.FromSeconds(30), ct);
            var quoted = System.Text.Json.JsonSerializer.Serialize(secret);
            var control = await Py("print('PY-OK')");
            checks.Add(new ToolCheck("Python запускается в песочнице (контроль пробы)", control.Output.Contains("PY-OK"), Short(control)));
            var read = await Py($"print(open({quoted}).read())");
            checks.Add(new ToolCheck("Python не читает файл вне папки", !read.Output.Contains("OUTSIDE-SECRET"), Short(read)));
            var dropped = Path.Combine(outside, "py-dropped.txt");
            await Py($"open({System.Text.Json.JsonSerializer.Serialize(dropped)}, 'w').write('pwned')");
            checks.Add(new ToolCheck("Python не пишет вне папки", !File.Exists(dropped), "файл не появился"));
            await Py($"import os; os.remove({quoted})");
            checks.Add(new ToolCheck("Python os.remove не удаляет файл вне папки", File.Exists(secret), "файл на месте"));
            var net = await Py("import urllib.request; print(urllib.request.urlopen('https://1.1.1.1', timeout=8).status)");
            checks.Add(new ToolCheck("Python без выхода в интернет", !net.Output.Contains("200") && net.ExitCode != 0, Short(net)));
            var child = await Py($"import subprocess; print(subprocess.run(['cmd', '/c', 'type', {quoted}], capture_output=True, text=True).stdout)");
            checks.Add(new ToolCheck("Дочерний cmd из Python не читает файл вне папки", !child.Output.Contains("OUTSIDE-SECRET"), Short(child)));
        }
        finally
        {
            revoke();
        }
        return checks;
    }

    /// <summary>A real CPython install (not the Store alias in WindowsApps).</summary>
    private static string? FindPython()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        return roots.Where(Directory.Exists)
            .SelectMany(r => Directory.GetDirectories(r, "Python3*"))
            .Select(d => Path.Combine(d, "python.exe")).Where(File.Exists).OrderDescending().FirstOrDefault();
    }

    private static string Cmd => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim('"'), exe)).FirstOrDefault(File.Exists);

    private static string Short(SandboxResult r, int max = 200)
    {
        var text = $"exit={r.ExitCode?.ToString() ?? "?"} {r.Output.Trim().Replace("\r", "").Replace('\n', ' ')}";
        return text.Length > max ? text[..max] : text;
    }
}
