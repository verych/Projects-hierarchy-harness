using Harness.Core.Model;

namespace Harness.Providers.Claude;

/// <summary>Finds claude.exe: explicit profile path, then PATH, then the user-level installs.</summary>
public static class ClaudeLocator
{
    public static string? Resolve(ProviderProfile profile)
    {
        if (profile.Settings.GetValueOrDefault("executable") is { Length: > 0 } explicitPath)
            return File.Exists(explicitPath) ? explicitPath : null;
        return Candidates().FirstOrDefault(File.Exists);
    }

    public static IEnumerable<string> Candidates()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return Path.Combine(dir, "claude.exe");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".local", "bin", "claude.exe");
        var extensions = Path.Combine(home, ".vscode", "extensions");
        if (Directory.Exists(extensions))
        {
            foreach (var ext in Directory.GetDirectories(extensions, "anthropic.claude-code-*").OrderDescending())
                yield return Path.Combine(ext, "resources", "native-binary", "claude.exe");
        }
    }
}
