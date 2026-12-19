using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace Harness.Core.Tools.Git;

/// <summary>
/// git.exe with an exact argument array and a safe profile (spec 13 section 14): no system or global
/// config, an empty trusted hooks folder, no pager, external diff, textconv, fsmonitor, editor,
/// credential helpers or signing, no network protocols, literal pathspecs, bounded output and a timeout.
/// Repository-local configuration is still read, so executable drivers there are checked separately.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SafeGit(string executable, string safeHome)
{
    public const int MaxOutputChars = 400_000;

    public string Executable { get; } = executable;

    /// <summary>The git.exe found on PATH, as an absolute path, or null.</summary>
    public static string? Locate()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), "git.exe");
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    public sealed record Output(int Code, string Stdout, string Stderr, bool Truncated);

    public Output Run(string repo, int timeoutMs, params string[] args) => RunWithInput(repo, timeoutMs, null, args);

    // A separate name: with an overload Run(repo, timeout, string? stdin, params args) the first git argument bound to stdin.
    public Output RunWithInput(string repo, int timeoutMs, string? stdin, params string[] args)
    {
        var hooks = Path.Combine(safeHome, "empty-hooks");
        Directory.CreateDirectory(hooks);
        var globalConfig = Path.Combine(safeHome, "empty.gitconfig");
        if (!File.Exists(globalConfig))
            File.WriteAllText(globalConfig, "");
        var start = new ProcessStartInfo(Executable)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin is not null,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "windir", "SystemDrive", "TEMP", "TMP", "COMPUTERNAME", "PROCESSOR_ARCHITECTURE" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                start.Environment[name] = value;
        start.Environment["PATH"] = Path.GetDirectoryName(Executable) + ";" + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        start.Environment["HOME"] = safeHome;
        start.Environment["USERPROFILE"] = safeHome;
        start.Environment["XDG_CONFIG_HOME"] = safeHome;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = globalConfig;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        foreach (var arg in new[]
        {
            "-C", repo, "--no-pager",
            "-c", "core.hooksPath=" + hooks, "-c", "core.fsmonitor=false", "-c", "core.pager=cat", "-c", "core.editor=",
            "-c", "diff.external=", "-c", "commit.gpgSign=false", "-c", "tag.gpgSign=false", "-c", "gpg.program=",
            "-c", "credential.helper=", "-c", "core.askPass=", "-c", "core.sshCommand=", "-c", "protocol.allow=never",
            "-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "core.untrackedCache=false",
        })
            start.ArgumentList.Add(arg);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        process.Start();
        var stderr = process.StandardError.ReadToEndAsync();
        if (stdin is not null)
        {
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }
        var sb = new StringBuilder();
        var buffer = new char[16 * 1024];
        var truncated = false;
        var read = process.StandardOutput.ReadAsync(buffer, 0, buffer.Length);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (!read.Wait(Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)))
            {
                process.Kill(entireProcessTree: true);
                throw new IOException("git не ответил за отведённое время.");
            }
            if (read.Result == 0)
                break;
            if (sb.Length < MaxOutputChars)
                sb.Append(buffer, 0, Math.Min(read.Result, MaxOutputChars - sb.Length));
            else
                truncated = true;
            read = process.StandardOutput.ReadAsync(buffer, 0, buffer.Length);
        }
        if (!process.WaitForExit(Math.Max(1000, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)))
        {
            process.Kill(entireProcessTree: true);
            throw new IOException("git не завершился вовремя.");
        }
        return new Output(process.ExitCode, sb.ToString(), stderr.Result.Length > 2000 ? stderr.Result[..2000] : stderr.Result, truncated);
    }

    public string Ok(string repo, int timeoutMs, params string[] args)
    {
        var output = Run(repo, timeoutMs, args);
        if (output.Code != 0)
            throw HarnessException.Invalid($"git {args.FirstOrDefault()} завершился с ошибкой: {output.Stderr.Trim()}");
        return output.Stdout;
    }

    /// <summary>Current HEAD commit, "" for an unborn branch, null when it cannot be read.</summary>
    public string? Head(string repo)
    {
        var output = Run(repo, 10_000, "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        return output.Code == 0 ? output.Stdout.Trim() : output.Code == 1 ? "" : null;
    }

    /// <summary>
    /// Executable settings a stage or commit could run despite the safe profile: filter drivers (clean,
    /// smudge, process) from the repository config or its includes. Returns a human reason or null.
    /// </summary>
    public string? ExecutableConfig(string repo)
    {
        var output = Run(repo, 10_000, "config", "--local", "--includes", "--name-only", "--get-regexp", @"^filter\.");
        var filters = output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return filters.Length == 0 ? null
            : "В конфигурации репозитория есть фильтры Git (" + string.Join(", ", filters.Take(3)) + "): они исполняют код при stage, " +
              "без проверенной песочницы ОС эта операция запрещена.";
    }

    /// <summary>Identity for commits from the user's own global config, read without executing anything.</summary>
    public static (string Name, string Email)? UserIdentity(string executable)
    {
        string Get(string key)
        {
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "config", "--global", "--get", key })
                start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return text;
        }
        var name = Get("user.name");
        var email = Get("user.email");
        return name.Length > 0 && email.Length > 0 ? (name, email) : null;
    }
}
