using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Process;

/// <summary>
/// Minimal environment for CLI adapters. API keys, provider overrides and the application's own
/// variables are never inherited; a proxy is passed only when the profile names it explicitly.
/// </summary>
public static class CliEnvironment
{
    private static readonly string[] Passed =
    [
        "SystemRoot", "windir", "SystemDrive", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
        "USERNAME", "USERDOMAIN", "COMPUTERNAME", "ProgramData", "ProgramFiles", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
    ];

    private static readonly string[] ProxyNames = ["HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "ALL_PROXY"];

    /// <summary>
    /// Environment for one run with its effective network (spec 11 E3): Direct sets no proxy variables, System
    /// copies a snapshot of this process's proxy variables, CustomHttpProxy sets exactly the chosen ones.
    /// Windows variable names are case-insensitive, so one name per variable is written.
    /// </summary>
    public static Dictionary<string, string> Build(string tempDirectory, EffectiveNetwork network, IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = Build(tempDirectory, (string?)null, extra);
        foreach (var name in ProxyNames)
            env.Remove(name);
        switch (network.Mode)
        {
            case NetworkMode.System:
                foreach (var name in ProxyNames)
                    if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                        env[name] = value;
                break;
            case NetworkMode.CustomHttpProxy when network.ProxyUrl is { } url:
                env["HTTPS_PROXY"] = url;
                env["HTTP_PROXY"] = url;
                env["NO_PROXY"] = network.NoProxy ?? "localhost,127.0.0.1,::1";
                break;
        }
        return env;
    }

    public static Dictionary<string, string> Build(string tempDirectory, string? proxy, IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Passed)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                env[name] = value;
        }
        var system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        env["PATH"] = system32;
        Directory.CreateDirectory(tempDirectory);
        env["TEMP"] = tempDirectory;
        env["TMP"] = tempDirectory;
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            env["HTTPS_PROXY"] = proxy;
            env["HTTP_PROXY"] = proxy;
            env["NO_PROXY"] = "localhost,127.0.0.1,::1";
        }
        foreach (var (k, v) in extra ?? new Dictionary<string, string>())
            env[k] = v;
        return env;
    }

    /// <summary>Names that would switch a CLI to paid API billing or another provider; never passed.</summary>
    public static readonly IReadOnlySet<string> Forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX",
        "OPENAI_API_KEY", "CODEX_API_KEY", "OPENAI_BASE_URL",
    };
}
