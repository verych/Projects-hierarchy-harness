namespace Harness.App.Bridge;

/// <summary>Plain local diagnostic log of the host (already masked by callers). Bounded size.</summary>
public static class HostLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 5 * 1024 * 1024;

    public static string? Path { get; set; }

    public static void Write(string line)
    {
        if (Path is null)
            return;
        lock (Gate)
        {
            try
            {
                if (File.Exists(Path) && new FileInfo(Path).Length > MaxBytes)
                    File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTime.UtcNow:O} {line}{Environment.NewLine}");
            }
            catch (IOException)
            {
                // Diagnostics must never break the application.
            }
        }
    }
}
