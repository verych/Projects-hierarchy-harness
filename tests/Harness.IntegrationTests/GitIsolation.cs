using System.Runtime.CompilerServices;

namespace Harness.IntegrationTests;

/// <summary>
/// Tests run plain git to build fixture repositories. Without this the developer's own config leaks in:
/// commit.gpgsign starts a GPG prompt, hooks and templates run, defaults differ. Every git started by the
/// test process gets an empty global config and no system config, as SafeGit does for the product.
/// </summary>
internal static class GitIsolation
{
    [ModuleInitializer]
    internal static void Init()
    {
        var config = Path.Combine(Path.GetTempPath(), "harness-tests-gitconfig");
        File.WriteAllText(config, "");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");
    }
}
