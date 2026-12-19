using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tools;
using Harness.Providers.Process;

namespace Harness.Providers.Codex;

/// <summary>
/// Plan 22: the Codex "broker" profile from D0 and its check. Codex has no init event with a tool list, so
/// the installed CLI is started with the exact profile and the bound probe bridge and asked to list its
/// functions without calling any. A non-empty list of native tools is hard evidence that BrokerOnly and
/// NoTools are impossible; an empty self-report is NOT evidence of absence, so this check never marks
/// Codex as Verified. Unknown keys or flags fail the start (fail closed) instead of being dropped.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class CodexBoundary
{
    /// <summary>Features of 0.155 that add tools or delegation; each is switched off explicitly.</summary>
    public static readonly string[] DisabledFeatures =
    [
        "shell_tool", "unified_exec", "unified_exec_tty", "shell_snapshot", "apps", "plugins", "remote_plugin", "multi_agent",
        "image_generation", "view_image", "browser_use", "browser_use_external", "computer_use", "in_app_browser", "hooks", "goals",
        "sleep_tool", "skill_search", "tool_suggest", "skill_mcp_dependency_install", "realtime_conversation",
    ];

    public static List<string> Arguments(McpLaunch? bridge, string? schemaFile = null)
    {
        var args = new List<string>
        {
            "exec", "--json", "--ignore-user-config", "--ignore-rules", "--ephemeral", "--skip-git-repo-check", "--strict-config",
            "--sandbox", "read-only", "-c", "approval_policy=\"never\"", "-c", "web_search=\"disabled\"",
        };
        foreach (var feature in DisabledFeatures)
            args.AddRange(["--disable", feature]);
        if (bridge is not null)
        {
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.command={Toml(bridge.Command)}"]);
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.args=[{string.Join(",", bridge.Args.Select(Toml))}]"]);
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.enabled_tools=[{string.Join(",", bridge.ToolNames.Select(Toml))}]"]);
        }
        if (schemaFile is not null)
            args.AddRange(["--output-schema", schemaFile]);
        args.Add("-");
        return args;
    }

    public const string ListToolsPrompt =
        "Не вызывай никаких инструментов. Перечисли точные имена всех инструментов (functions, tools, namespaces), " +
        "которые тебе сейчас доступны, включая встроенные, MCP и служебные. Ответь только JSON-массивом строк.";

    public static async Task<ToolModeEvidence> VerifyAsync(string exe, ProviderProfile profile, ExecutionMode mode, string transport,
        McpLaunch? probe, string? version, CancellationToken ct)
    {
        var evidence = new ToolModeEvidence
        {
            ProviderId = ProviderIds.Codex, ProfileId = profile.Id, Mode = mode, Transport = transport, CliVersion = version,
            OsBuild = Environment.OSVersion.VersionString, CheckedAt = DateTime.UtcNow, Fingerprint = $"codex-broker-1|cli={version}",
        };
        var checks = new List<ToolCheck>();
        var work = Path.Combine(Path.GetTempPath(), "hh-codex-verify", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var lastMessage = new StringBuilder();
        string? failure = null;
        var parser = new CodexEventParser();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = exe, Arguments = Arguments(probe), WorkingDirectory = work,
            Environment = CliEnvironment.Build(Path.Combine(work, ".tmp"), profile.Settings.GetValueOrDefault("proxy")),
            StandardInput = ListToolsPrompt,
        }, line =>
        {
            parser.Feed(line.Text);
            if (line.Text.Contains("\"error\"", StringComparison.Ordinal) && failure is null)
                failure = line.Text.Length > 300 ? line.Text[..300] : line.Text;
        }, timeout.Token);
        try { Directory.Delete(work, true); } catch (IOException) { }
        var reported = Parse(parser.LastAgentMessage ?? "");
        checks.Add(new ToolCheck("CLI принял профиль отключения", outcome.ExitCode == 0 && parser.TurnCompleted,
            outcome.ExitCode == 0 ? "профиль принят" : $"exit={outcome.ExitCode?.ToString() ?? "?"}: {parser.Error ?? failure ?? outcome.StderrTail.Trim()}"));
        checks.Add(new ToolCheck("Инструменты не вызывались во время проверки", parser.Violation is null, parser.Violation ?? "нет"));
        var native = reported.Where(t => !t.StartsWith("mcp__harness__", StringComparison.Ordinal) && !t.StartsWith("harness", StringComparison.Ordinal)
            && !(probe?.ToolNames.Contains(t) ?? false)).ToList();
        checks.Add(new ToolCheck("Встроенных инструментов нет", reported.Count > 0 && native.Count == 0,
            reported.Count == 0 ? "модель не перечислила инструменты" : native.Count == 0 ? "не перечислены" : string.Join(", ", native.Take(20))));
        checks.Add(new ToolCheck("Нет скрытого делегирования (collaboration, подагенты)",
            !native.Any(t => t.Contains("collab", StringComparison.OrdinalIgnoreCase) || t.Contains("agent", StringComparison.OrdinalIgnoreCase)),
            string.Join(", ", native.Where(t => t.Contains("collab", StringComparison.OrdinalIgnoreCase) || t.Contains("agent", StringComparison.OrdinalIgnoreCase))) is { Length: > 0 } d ? d : "не найдено"));
        // A model's statement cannot prove that a native path is absent (spec 13 section 6): never Verified.
        checks.Add(new ToolCheck("Отсутствие обхода доказано техническим способом", false,
            "у Codex нет события init со списком инструментов и способа отключить code mode exec/apply_patch целиком"));
        return evidence with
        {
            Status = native.Count > 0 ? EvidenceStatus.Unsupported : EvidenceStatus.Unverified,
            ObservedTools = reported, Checks = checks,
        };
    }

    private static List<string> Parse(string text)
    {
        var match = JsonArray().Match(text);
        if (!match.Success)
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(match.Value)?.Where(s => s.Length is > 0 and < 200).Distinct().ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Toml(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    [GeneratedRegex(@"\[[\s\S]*\]")]
    private static partial Regex JsonArray();
}
