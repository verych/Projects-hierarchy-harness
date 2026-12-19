using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace Harness.Providers.Process;

public sealed record ProcessSpec
{
    public string FileName { get; init; } = "";
    /// <summary>Passed one by one via ArgumentList: no shell string is ever built from user text.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string WorkingDirectory { get; init; } = "";
    /// <summary>The complete environment. Nothing is inherited from the application process.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string? StandardInput { get; init; }
    public long MaxStdoutBytes { get; init; } = 64L * 1024 * 1024;
    public int StderrTailChars { get; init; } = 16 * 1024;
}

public sealed record ProcessOutcome(int? ExitCode, string StderrTail, bool Cancelled, bool StopConfirmed, bool StdoutTruncated);

/// <summary>
/// Runs one CLI process inside a kill-on-close job object with a clean environment and bounded
/// output. Cancellation terminates the whole tree and confirms that no process of the job survived.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ProcessRunner
{
    public static async Task<ProcessOutcome> RunAsync(ProcessSpec spec, Action<LineSplitter.Line> onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in spec.Arguments)
            psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in spec.Environment)
            psi.Environment[k] = v;

        using var job = new JobObject();
        using var process = new System.Diagnostics.Process { StartInfo = psi };
        process.Start();
        job.Assign(process);

        var stderr = new StringBuilder();
        var stderrTask = ReadStderrAsync(process, stderr, spec.StderrTailChars);
        await WriteStdinAsync(process, spec.StandardInput);
        var truncated = false;
        var cancelled = false;
        try
        {
            truncated = await PumpStdoutAsync(process, spec.MaxStdoutBytes, onLine, ct);
            if (truncated)
            {
                // A producer over the cap may be blocked on a full pipe forever: stop it before waiting.
                job.Terminate();
            }
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        if (cancelled)
            job.Terminate();
        var exited = await WaitExitAsync(process, TimeSpan.FromSeconds(10));
        if (!cancelled && !truncated)
            job.Terminate(); // children left behind by a finished CLI must not outlive the run
        var confirmed = exited && await WaitJobEmptyAsync(job, TimeSpan.FromSeconds(5));
        await Task.WhenAny(stderrTask, Task.Delay(2000));
        int? code = exited ? process.ExitCode : null;
        string tail;
        lock (stderr)
            tail = stderr.ToString();
        return new ProcessOutcome(code, tail, cancelled, confirmed, truncated);
    }

    private static async Task WriteStdinAsync(System.Diagnostics.Process process, string? input)
    {
        try
        {
            if (input is not null)
                await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited before reading stdin; its exit code tells the rest.
        }
    }

    private static async Task<bool> PumpStdoutAsync(System.Diagnostics.Process process, long maxBytes,
        Action<LineSplitter.Line> onLine, CancellationToken ct)
    {
        var splitter = new LineSplitter();
        var buffer = new byte[16 * 1024];
        var stream = process.StandardOutput.BaseStream;
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += n;
            foreach (var line in splitter.Push(buffer, n))
                onLine(line);
            if (total > maxBytes)
                return true;
        }
        if (splitter.Finish() is { } last)
            onLine(last);
        return false;
    }

    private static async Task ReadStderrAsync(System.Diagnostics.Process process, StringBuilder tail, int max)
    {
        var buffer = new char[4096];
        int n;
        while ((n = await process.StandardError.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            lock (tail)
            {
                tail.Append(buffer, 0, n);
                if (tail.Length > max)
                    tail.Remove(0, tail.Length - max);
            }
        }
    }

    private static async Task<bool> WaitExitAsync(System.Diagnostics.Process process, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return process.HasExited;
        }
    }

    private static async Task<bool> WaitJobEmptyAsync(JobObject job, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (job.ActiveProcesses() == 0)
                return true;
            await Task.Delay(50);
        }
        return job.ActiveProcesses() == 0;
    }
}
