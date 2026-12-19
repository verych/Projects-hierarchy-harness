using Harness.Providers.Process;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 00.5 / 08.5: cancel reaches child processes, the stop is confirmed and nothing writes afterwards.
/// A "cancelled" line printed by a CLI would not be accepted as proof: the job object is checked.
/// </summary>
public sealed class ProcessRunnerTests
{
    private static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    [Fact]
    public async Task Cancel_KillsChildTree_AndNoLateWriteHappens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hh-proc", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "late-write.txt");
        // The parent starts a child that writes a file after 3 seconds; we cancel after 1 second.
        var script = $"Start-Process -NoNewWindow -FilePath '{PowerShell}' -ArgumentList '-NoProfile','-Command','Start-Sleep 3; Set-Content -Path ''{marker}'' -Value late'; Start-Sleep 30";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = PowerShell,
            Arguments = ["-NoProfile", "-NonInteractive", "-Command", script],
            WorkingDirectory = dir,
            Environment = CliEnvironment.Build(Path.Combine(dir, "tmp"), (string?)null),
        }, _ => { }, cts.Token);

        Assert.True(outcome.Cancelled);
        Assert.True(outcome.StopConfirmed);
        await Task.Delay(4000);
        Assert.False(File.Exists(marker), "дочерний процесс пережил отмену и записал файл");
    }

    [Fact]
    public async Task CleanEnvironment_DoesNotLeakApiKeys()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-ant-should-not-leak");
        try
        {
            var lines = new List<string>();
            var dir = Path.Combine(Path.GetTempPath(), "hh-proc", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            await ProcessRunner.RunAsync(new ProcessSpec
            {
                FileName = PowerShell,
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Get-ChildItem env: | ForEach-Object { $_.Name }"],
                WorkingDirectory = dir,
                Environment = CliEnvironment.Build(Path.Combine(dir, "tmp"), (string?)null),
            }, l => lines.Add(l.Text), CancellationToken.None);
            Assert.Contains("PATH", lines, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(lines, l => CliEnvironment.Forbidden.Contains(l.Trim()));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
        }
    }

    [Fact]
    public async Task ExitCodeAndStdout_AreReported()
    {
        var lines = new List<string>();
        var dir = Path.GetTempPath();
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = PowerShell,
            Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Write-Output 'строка'; exit 3"],
            WorkingDirectory = dir,
            Environment = CliEnvironment.Build(Path.Combine(dir, "hh-proc-tmp"), (string?)null),
        }, l => lines.Add(l.Text), CancellationToken.None);
        Assert.Equal(3, outcome.ExitCode);
        Assert.True(outcome.StopConfirmed);
        Assert.Contains(lines, l => l.Length > 0);
    }

    [Fact]
    public async Task StdoutLimit_TerminatesTheProcess_AndIsReported()
    {
        var lines = 0;
        var dir = Path.GetTempPath();
        // 500 short lines (~11 KB) against a 1 KB cap: complete lines are delivered, then the runner
        // stops pumping, kills the live process tree and reports the truncation.
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = PowerShell,
            Arguments = ["-NoProfile", "-NonInteractive", "-Command", "1..500 | ForEach-Object { Write-Output ('a' * 20) }; Start-Sleep 30"],
            WorkingDirectory = dir,
            MaxStdoutBytes = 1024,
            Environment = CliEnvironment.Build(Path.Combine(dir, "hh-proc-tmp"), (string?)null),
        }, _ => Interlocked.Increment(ref lines), CancellationToken.None);
        Assert.True(outcome.StdoutTruncated);
        Assert.True(outcome.StopConfirmed);
        Assert.False(outcome.Cancelled);
        Assert.True(lines > 0, "ни одна строка не дошла до колбэка до обрезки");
        Assert.True(lines < 500, "вывод не был ограничен");
    }
}
