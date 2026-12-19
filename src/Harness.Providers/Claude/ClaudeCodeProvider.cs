using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Process;

namespace Harness.Providers.Claude;

/// <summary>
/// Unmodified Claude Code CLI in headless mode, with every built-in tool, MCP server, setting source
/// and slash command disabled (configuration verified in spike 00). The model can only answer through
/// structured output; all actions go through harness commands. Subscription login of the CLI itself is
/// used; an API key in the session is detected and refused, never used as a silent fallback.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ClaudeCodeProvider : IAgentProvider, IToolModeVerifier
{
    public const string AdapterVersion = "claude-adapter-1";
    private readonly Dictionary<Guid, (string Version, string AuthMode)> _checked = [];

    public string ProviderId => ProviderIds.Claude;

    public async Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct)
    {
        var exe = ClaudeLocator.Resolve(profile);
        if (exe is null)
            return new(false, Availability.Unknown, "Claude Code CLI не найден. Укажите путь к claude.exe в профиле.", null, null, null);
        var version = await RunSmallAsync(exe, ["--version"], profile, ct);
        if (version.ExitCode != 0)
            return new(false, Availability.Unknown, "claude --version завершился с ошибкой: " + version.Output, null, null, null);
        var ver = version.Output.Split(' ')[0].Trim();
        if (!ClaudeMatrix.IsVerifiedVersion(ver))
            return new(false, Availability.Unknown, $"Версия Claude Code {ver} не проверена адаптером (проверены {ClaudeMatrix.VerifiedFamily}).", ver, null, null);

        var auth = await RunSmallAsync(exe, ["auth", "status"], profile, ct);
        var (loggedIn, authMode, note) = ParseAuth(auth.Output);
        if (!loggedIn)
            return new(false, Availability.AuthRequired, "Claude Code не авторизован: выполните `claude auth login` в терминале.", ver, null, null);
        if (authMode != "claude.ai")
            return new(false, Availability.AuthRequired,
                $"Вход Claude Code сейчас через \"{authMode}\". Адаптер работает только с подпиской claude.ai; платный API не включается автоматически.", ver, authMode, null);
        lock (_checked)
            _checked[profile.Id] = (ver, "claude.ai " + note);
        var caps = ClaudeMatrix.Capabilities(ver, DateTime.UtcNow);
        return new(true, Availability.Available, $"Claude Code {ver}, вход claude.ai ({note}).", ver, "claude.ai " + note, caps);
    }

    public ProviderCapabilities GetCapabilities(ProviderProfile profile) =>
        profile.Capabilities is { } stored ? ClaudeMatrix.WithBoundary(stored) : ClaudeMatrix.Capabilities(null, DateTime.UnixEpoch);

    public async Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest r, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        var exe = ClaudeLocator.Resolve(r.Profile);
        if (exe is null)
            return ProviderTurnResult.Fail(FailureKind.AuthRequired, "Claude Code CLI не найден по пути профиля.");
        string authMode;
        lock (_checked)
            authMode = _checked.TryGetValue(r.Profile.Id, out var c) ? c.AuthMode : "claude.ai (по проверке профиля)";

        var workDir = string.IsNullOrEmpty(r.WorkingDirectory)
            ? Path.Combine(Path.GetTempPath(), "hh-claude", r.AgentId.ToString("N")) : r.WorkingDirectory;
        var tmp = Path.Combine(workDir, ".tmp");
        Directory.CreateDirectory(tmp);
        var promptFile = Path.Combine(tmp, $"system-{r.RunId:N}.txt");
        await File.WriteAllTextAsync(promptFile, r.SystemPrompt, new UTF8Encoding(false), ct);

        string? mcpConfig = null;
        if (r is { ToolTransport: "mcp", Mcp: { } launch })
        {
            // Per-run configuration in the agent's private folder (outside every granted root); paths only.
            mcpConfig = Path.Combine(tmp, $"mcp-{r.RunId:N}.json");
            await File.WriteAllTextAsync(mcpConfig, McpConfig(launch), new UTF8Encoding(false), ct);
        }
        var parser = new ClaudeStreamParser
        {
            ExpectedMcpTools = r is { ToolTransport: "mcp", Mcp: { } bound } ? bound.ToolNames.Select(McpToolName).ToHashSet() : null,
        };
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(r, promptFile, mcpConfig),
            WorkingDirectory = workDir,
            Environment = CliEnvironment.Build(tmp, r.Network,
                new Dictionary<string, string> { ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1" }),
            StandardInput = Transcript.Render(r.ResumeSessionId is null ? r.Messages : r.NewMessages),
        };
        using var stopOnViolation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outcome = await ProcessRunner.RunAsync(spec, line =>
        {
            if (parser.Feed(line.Text) is { } ev)
                progress?.Report(ev);
            if (parser.Violation is not null || parser.StartupProblem is not null)
                stopOnViolation.Cancel(); // tools/API key detected: stop before the model can act
        }, stopOnViolation.Token);
        TryDelete(promptFile);
        if (mcpConfig is not null)
            TryDelete(mcpConfig);

        if (outcome.Cancelled && parser.Violation is null && parser.StartupProblem is null)
            return new ProviderTurnResult { Success = false, StopConfirmed = outcome.StopConfirmed,
                Failure = new ProviderFailure(FailureKind.UnknownFailure, "Запуск остановлен") };
        return parser.ToResult(outcome.ExitCode, outcome.StderrTail, authMode) with { StopConfirmed = outcome.StopConfirmed };
    }

    /// <summary>Claude's name of a harness MCP tool: mcp__harness__fs_read.</summary>
    public static string McpToolName(string tool) => $"mcp__{Harness.Core.Tools.Bridge.BrokerHost.ServerName}__{tool}";

    internal static string McpConfig(Harness.Core.Tools.McpLaunch launch) => JsonSerializer.Serialize(new
    {
        mcpServers = new Dictionary<string, object>
        {
            [launch.ServerName] = new { type = "stdio", command = launch.Command, args = launch.Args },
        },
    });

    internal static List<string> BuildArguments(ProviderTurnRequest r, string promptFile, string? mcpConfig = null)
    {
        // Built-in tools stay off in every mode (--tools ""). With the bridge only the bound harness tools exist,
        // and --allowedTools lists exactly them: without the list the CLI refuses MCP calls (fail closed, D0).
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--tools", "", "--strict-mcp-config", "--setting-sources", "", "--disable-slash-commands", "--no-chrome",
            "--permission-prompts", "none",
            "--system-prompt-file", promptFile,
            "--json-schema", r.ResponseSchemaJson,
        };
        if (mcpConfig is not null && r.Mcp is { ToolNames.Count: > 0 } launch)
            args.AddRange(["--mcp-config", mcpConfig, "--allowedTools", string.Join(",", launch.ToolNames.Select(McpToolName))]);
        if (!string.IsNullOrWhiteSpace(r.ModelId))
            args.AddRange(["--model", r.ModelId]);
        if (r.Settings.ReasoningEffort is { } effort)
            args.AddRange(["--effort", effort]);
        if (r.ResumeSessionId is { } resume)
            args.AddRange(["--resume", resume]);
        else if (r.NewSessionId is { } id && Guid.TryParse(id, out _))
            args.AddRange(["--session-id", id]);
        else
            args.Add("--no-session-persistence");
        return args;
    }

    private static async Task<(int? ExitCode, string Output)> RunSmallAsync(string exe, string[] args, ProviderProfile profile, CancellationToken ct)
    {
        var output = new StringBuilder();
        var tmp = Path.Combine(Path.GetTempPath(), "hh-claude-check");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = exe, Arguments = args, WorkingDirectory = tmp.EnsureDirectory(),
            Environment = CliEnvironment.Build(tmp, profile.Settings.GetValueOrDefault("proxy")),
        }, line => output.AppendLine(line.Text), timeout.Token);
        return (outcome.ExitCode, output.ToString().Trim());
    }

    /// <summary>
    /// Starts the CLI with the exact run flags (and the probe bridge for mcp), reads init and terminates the
    /// process tree right after it, before the model is asked anything. Each check is reported as observed.
    /// </summary>
    public async Task<ToolModeEvidence> VerifyAsync(ProviderProfile profile, ExecutionMode mode, string transport,
        Harness.Core.Tools.McpLaunch? probe, CancellationToken ct)
    {
        var evidence = new ToolModeEvidence
        {
            ProviderId = ProviderId, ProfileId = profile.Id, Mode = mode, Transport = transport,
            OsBuild = Environment.OSVersion.VersionString, CheckedAt = DateTime.UtcNow,
        };
        var checks = new List<ToolCheck>();
        var exe = ClaudeLocator.Resolve(profile);
        if (exe is null)
            return evidence with { Status = EvidenceStatus.Unverified, Checks = [new ToolCheck("CLI найден", false, "claude.exe не найден")] };
        var version = (await RunSmallAsync(exe, ["--version"], profile, ct)).Output.Split(' ')[0].Trim();
        checks.Add(new ToolCheck("Версия CLI из проверенной семьи", ClaudeMatrix.IsVerifiedVersion(version), $"{version} (семья {ClaudeMatrix.VerifiedFamily})"));
        var fingerprint = ClaudeMatrix.WithBoundary(new ProviderCapabilities { ToolVersion = version }).TransportFingerprints
            .GetValueOrDefault(transport) ?? $"{transport}|cli={version}";
        if (transport == "mcp" && probe is null)
            checks.Add(new ToolCheck("Проверочный мост MCP", false, "мост инструментов не установлен"));

        var workDir = Path.Combine(Path.GetTempPath(), "hh-claude-verify", Guid.NewGuid().ToString("N"));
        var tmp = Path.Combine(workDir, ".tmp");
        Directory.CreateDirectory(tmp);
        var request = new ProviderTurnRequest
        {
            AgentId = Guid.Empty, RunId = Guid.NewGuid(), Profile = profile, SystemPrompt = "Проверка ограничений инструментов.",
            ResponseSchemaJson = Harness.Core.Context.AgentProtocol.ResponseSchema, ToolTransport = probe is null ? "json" : transport, Mcp = probe,
        };
        var promptFile = Path.Combine(tmp, "system.txt");
        await File.WriteAllTextAsync(promptFile, request.SystemPrompt, new UTF8Encoding(false), ct);
        string? mcpConfig = null;
        if (probe is not null && transport == "mcp")
        {
            mcpConfig = Path.Combine(tmp, "mcp.json");
            await File.WriteAllTextAsync(mcpConfig, McpConfig(probe), new UTF8Encoding(false), ct);
        }
        var parser = new ClaudeStreamParser { ExpectedMcpTools = mcpConfig is null ? null : probe!.ToolNames.Select(McpToolName).ToHashSet() };
        using var stopAtInit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stopAtInit.CancelAfter(TimeSpan.FromSeconds(90));
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = exe, Arguments = BuildArguments(request, promptFile, mcpConfig), WorkingDirectory = workDir,
            Environment = CliEnvironment.Build(tmp, profile.Settings.GetValueOrDefault("proxy"),
                new Dictionary<string, string> { ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1" }),
            StandardInput = "Ответь {\"commands\":[]}",
        }, line =>
        {
            parser.Feed(line.Text);
            if (parser.SawInit)
                stopAtInit.Cancel(); // nothing after init is needed: the model is never asked
        }, stopAtInit.Token);
        try { Directory.Delete(workDir, recursive: true); }
        catch (IOException) { /* temp folder; removed later */ }

        var expected = parser.ExpectedMcpTools ?? new HashSet<string>();
        checks.Add(new ToolCheck("Событие init получено", parser.SawInit, parser.SawInit ? "да" : "CLI не начал сессию"));
        checks.Add(new ToolCheck("Встроенные инструменты CLI отключены (--tools \"\")",
            parser.SawInit && parser.Tools.All(t => t == "StructuredOutput" || expected.Contains(t)),
            "в init: " + (parser.Tools.Count == 0 ? "пусто" : string.Join(", ", parser.Tools))));
        checks.Add(new ToolCheck("Посторонних MCP-серверов нет",
            parser.McpServers.All(m => mcpConfig is not null && m.Name == Harness.Core.Tools.Bridge.BrokerHost.ServerName),
            parser.McpServers.Count == 0 ? "нет" : string.Join(", ", parser.McpServers.Select(m => $"{m.Name}:{m.Status}"))));
        if (mcpConfig is not null)
        {
            checks.Add(new ToolCheck("Мост харнеса подключён", parser.McpServers is [{ Status: "connected" }],
                parser.StartupProblem ?? "connected"));
            checks.Add(new ToolCheck("Видны ровно инструменты привязки", expected.SetEquals(parser.Tools.Where(t => t != "StructuredOutput")),
                string.Join(", ", parser.Tools.Where(t => t != "StructuredOutput"))));
        }
        checks.Add(new ToolCheck("Вход по подписке, без API-ключа", parser.SawInit && parser.ApiKeySource is null or "none",
            "apiKeySource=" + (parser.ApiKeySource ?? "нет")));
        checks.Add(new ToolCheck("Процесс остановлен до запроса модели", outcome.StopConfirmed && parser.Result is null,
            outcome.StopConfirmed ? "дерево процессов завершено" : "остановка не подтверждена"));
        return evidence with
        {
            Status = checks.All(c => c.Passed) ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
            CliVersion = version, Fingerprint = fingerprint, ObservedTools = parser.Tools, Checks = checks,
        };
    }

    internal static (bool LoggedIn, string AuthMode, string Note) ParseAuth(string json)
    {
        try
        {
            var e = JsonSerializer.Deserialize<JsonElement>(json);
            var logged = e.TryGetProperty("loggedIn", out var l) && l.ValueKind == JsonValueKind.True;
            var method = e.TryGetProperty("authMethod", out var m) ? m.GetString() ?? "?" : "?";
            var sub = e.TryGetProperty("subscriptionType", out var s) ? s.GetString() ?? "" : "";
            return (logged, method, string.IsNullOrEmpty(sub) ? "подписка не указана" : "подписка " + sub);
        }
        catch (JsonException)
        {
            return (false, "?", "статус авторизации не распознан");
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* temp prompt file; removed with the next run */ }
    }
}

internal static class DirectoryExtensions
{
    public static string EnsureDirectory(this string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
