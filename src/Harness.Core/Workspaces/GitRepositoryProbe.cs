using System.Diagnostics;
using System.Runtime.Versioning;
using Harness.Core.Tools;

namespace Harness.Core.Workspaces;

/// <summary>Read-only Git metadata probe for a user-selected repository root.</summary>
[SupportedOSPlatform("windows")]
internal static class GitRepositoryProbe
{
    public const int MaxStatusEntries = 200;
    /// <summary>Integration needs the complete list; beyond this it refuses instead of applying a part.</summary>
    public const int MaxIntegrationEntries = 10_000;
    public const int MaxDiffChars = 60_000;

    public static string BaseCommit(string root)
    {
        var top = PathGuard.Normalize(Run(root, 5_000, "rev-parse", "--show-toplevel").Trim());
        if (!string.Equals(top, root, StringComparison.OrdinalIgnoreCase))
            throw HarnessException.Invalid("Выберите корень Git-репозитория, а не вложенный каталог.");
        var commit = Run(root, 5_000, "rev-parse", "--verify", "HEAD^{commit}").Trim();
        if (commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit))
            throw HarnessException.Invalid("Git вернул некорректный идентификатор исходного commit.");
        return commit;
    }

    public static void AddWorktree(string repository, string path, string branch, string commit)
    {
        // The selected repository is trusted as a Git source; worktrees share its Git metadata.
        if (BranchCommit(repository, branch) is { } existing)
        {
            if (!string.Equals(existing, commit, StringComparison.OrdinalIgnoreCase))
                throw HarnessException.Conflict($"Ветка {branch} уже существует и указывает не на исходный commit; требуется ручное решение.");
            Run(repository, 30_000, "worktree", "add", path, branch); // reuse, e.g. after a previous release
            return;
        }
        Run(repository, 30_000, "worktree", "add", "-b", branch, path, commit);
    }

    /// <summary>Commit the branch points at, or null when it does not exist. Git absence still throws.</summary>
    public static string? BranchCommit(string repository, string branch)
    {
        var (code, output, _) = RunExitCode(repository, 5_000, "rev-parse", "--verify", $"refs/heads/{branch}");
        return code == 0 ? output.Trim() : null;
    }

    /// <summary>Current commit of the given worktree or repository, trimmed.</summary>
    public static string HeadCommit(string path) => Run(path, 5_000, "rev-parse", "--verify", "HEAD^{commit}").Trim();

    /// <summary>Removes a worktree. Force only with an explicit user decision; a plain dirty tree is refused by Git itself.</summary>
    public static void RemoveWorktree(string repository, string path, bool force)
    {
        if (force) Run(repository, 30_000, "worktree", "remove", "--force", path);
        else Run(repository, 30_000, "worktree", "remove", path);
    }

    public static void PruneWorktrees(string repository) => Run(repository, 30_000, "worktree", "prune");

    public static string DirtyState(string path)
    {
        if (!Directory.Exists(path)) return "Missing";
        try { return Run(path, 5_000, "status", "--porcelain=v1", "--untracked-files=normal").Trim().Length == 0 ? "Clean" : "Dirty"; }
        catch { return "Unknown"; }
    }

    /// <summary>Porcelain status entries "XY path" relative to the given root, bounded. --no-renames keeps one entry per file.</summary>
    public static (IReadOnlyList<string> Entries, bool Truncated) ChangedFiles(string path, int max = MaxStatusEntries)
    {
        if (!Directory.Exists(path)) return ([], false);
        var output = Run(path, 30_000, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames");
        var entries = new List<string>();
        var truncated = false;
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entries.Count == max) { truncated = true; break; }
            entries.Add(entry);
        }
        return (entries, truncated);
    }

    /// <summary>Tracked changes against the base commit, capped so a huge diff cannot exhaust memory.</summary>
    public static (string Diff, bool Truncated) Diff(string path, string baseCommit)
    {
        if (!Directory.Exists(path)) return ("", false);
        return RunCapped(path, MaxDiffChars, 30_000, "diff", "--no-color", "--no-ext-diff", baseCommit, "--");
    }

    private static string Run(string root, int timeoutMs, params string[] args)
    {
        using var process = new Process { StartInfo = Start(root, args) };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                throw HarnessException.Busy("Git не ответил за отведённое время.");
            }
            var output = stdout.GetAwaiter().GetResult();
            var error = stderr.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
                throw HarnessException.Invalid($"Git завершился с кодом {process.ExitCode}: {error[..Math.Min(error.Length, 500)]}");
            return output;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw HarnessException.Invalid("Git не найден. Установите Git for Windows и повторите проверку.");
        }
    }

    /// <summary>Like Run, but keeps at most cap characters of stdout and reports whether more output existed.</summary>
    private static (string Output, bool Truncated) RunCapped(string root, int cap, int timeoutMs, params string[] args)
    {
        using var process = new Process { StartInfo = Start(root, args) };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                throw HarnessException.Busy("Git не ответил за отведённое время.");
            }
            var error = stderr.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
                throw HarnessException.Invalid($"Git завершился с кодом {process.ExitCode}: {error[..Math.Min(error.Length, 500)]}");
            var raw = stdout.GetAwaiter().GetResult();
            var truncated = raw.Length > cap;
            return (truncated ? raw[..cap] : raw, truncated);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw HarnessException.Invalid("Git не найден. Установите Git for Windows и повторите проверку.");
        }
    }

    /// <summary>Runs Git and returns the raw exit code instead of throwing on it (existence checks).</summary>
    private static (int Code, string Stdout, string Stderr) RunExitCode(string root, int timeoutMs, params string[] args)
    {
        using var process = new Process { StartInfo = Start(root, args) };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                throw HarnessException.Busy("Git не ответил за отведённое время.");
            }
            return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw HarnessException.Invalid("Git не найден. Установите Git for Windows и повторите проверку.");
        }
    }

    private static ProcessStartInfo Start(string root, string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(root);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return start;
    }
}
