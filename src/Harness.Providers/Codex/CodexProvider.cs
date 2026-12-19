using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Process;

namespace Harness.Providers.Codex;

/// <summary>
/// Official Codex CLI in `codex exec --json` mode. Codex 0.155 cannot switch its own tools off (D0, stage 22),
/// so the strict boundary is not admitted. The owner may run Codex without isolation: profile setting
/// isolation=off. Then Codex works with its own shell, apply_patch and subagents under the Windows user
/// of the application, harness tools come through the MCP bridge (or commands in the answer), and every
/// native action is shown in the run log. Without that setting the adapter stays blocked.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CodexProvider : IAgentProvider, IToolModeVerifier
{
    public const string AdapterVersion = "codex-adapter-2";

    public const string Blocker =
        "у Codex CLI 0.155 нельзя технически отключить все собственные инструменты: даже с профилем отключения остаются " +
        "apply_patch, functions.exec (code mode) и collaboration.* (скрытое делегирование), а sandbox read-only допускает чтение. " +
        "BrokerOnly и NoTools недоказуемы, проверенной песочницы для BrokerPlusSandbox нет (D0, этап 22). " +
        "Запуск возможен только с явным выбором «Без изоляции» в профиле.";

    public const string UnisolatedNote =
        "Codex без изоляции по решению владельца: его собственные инструменты (shell, apply_patch, подагенты) работают " +
        "с правами пользователя Windows этого приложения, права папок харнеса на них не действуют. Действия видны в журнале запуска.";

    public string ProviderId => ProviderIds.Codex;

    public static bool IsUnisolated(ProviderProfile profile) => profile.Settings.GetValueOrDefault("isolation") == "off";

    /// <summary>Codex sandbox for its own shell commands; danger-full-access by default in the unisolated mode.</summary>
    public static string SandboxMode(ProviderProfile profile) => profile.Settings.GetValueOrDefault("codexSandbox") switch
    {
        "read-only" => "read-only",
        "workspace-write" => "workspace-write",
        _ => "danger-full-access",
    };

    public async Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct)
    {
        var exe = Locate(profile);
        if (exe is null)
            return new(false, Availability.Unknown, "Codex CLI не найден (codex.exe/codex.cmd). Установите его и укажите путь в профиле.", null, null, Capabilities(null, profile));
        var version = (await RunSmallAsync(exe, ["--version"], profile, ct)).Replace("codex-cli", "").Trim();
        var login = await RunSmallAsync(exe, ["login", "status"], profile, ct);
        var mode = login.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase) ? "ChatGPT" :
            login.Contains("API key", StringComparison.OrdinalIgnoreCase) ? "API key" : "неизвестно";
        var caps = Capabilities(version, profile);
        if (mode != "ChatGPT")
            return new(false, Availability.AuthRequired,
                $"Codex {version}, вход: {mode}. Нужен вход по подписке ChatGPT: выполните `codex login` в терминале.", version, mode, caps);
        if (!IsUnisolated(profile))
            return new(false, Availability.Available, $"Codex {version}, вход: ChatGPT. Адаптер не допущен: {Blocker}", version, mode, caps);
        var proxy = profile.Settings.GetValueOrDefault("proxy");
        return new(true, Availability.Available,
            $"Codex {version}, вход: ChatGPT, без изоляции, sandbox Codex {SandboxMode(profile)}, " +
            (string.IsNullOrWhiteSpace(proxy) ? "без прокси." : "прокси " + proxy + "."),
            version, mode, caps);
    }

    public ProviderCapabilities GetCapabilities(ProviderProfile profile) => (profile.Capabilities ?? Capabilities(null, profile)) with
    {
        AdmissionBlocker = IsUnisolated(profile) ? null : Blocker,
        Unisolated = IsUnisolated(profile),
        NativeAbilities = Abilities(profile),
        NativeToolsOff = false,
        ToolTransports = ["mcp", "json"],
        SupportsResume = true,
    };

    /// <summary>Web search of Codex (built-in ChatGPT search), on by default in the unisolated mode; webSearch=off switches it off.</summary>
    public static bool WebSearch(ProviderProfile profile) => profile.Settings.GetValueOrDefault("webSearch") != "off";

    /// <summary>What the model itself can do in the unisolated mode, as shown to managers in capability cards.</summary>
    public static IReadOnlyList<string> Abilities(ProviderProfile profile) => !IsUnisolated(profile) ? [] :
        WebSearch(profile)
            ? ["веб-поиск в интернете", "свои shell-команды", "правка файлов", "просмотр картинок (view_image)", "подагенты Codex"]
            : ["свои shell-команды", "правка файлов", "просмотр картинок (view_image)", "подагенты Codex"];

    public const string RepairPrompt =
        "Твой последний ответ не разобран: харнес принимает только один JSON-объект {\"commands\":[...],\"note\":\"...\"} без текста вокруг. " +
        "Повтори итог этого хода строго в этом формате. Большой текст не вставляй в команды целиком: передай его ShareArtifact, а в отчёте дай суть.";

    /// <summary>Runs the D0 broker profile with the probe bridge and records the tools the CLI really offers.</summary>
    public async Task<ToolModeEvidence> VerifyAsync(ProviderProfile profile, ExecutionMode mode, string transport,
        Harness.Core.Tools.McpLaunch? probe, CancellationToken ct)
    {
        var exe = Locate(profile);
        if (exe is null)
            return new ToolModeEvidence
            {
                ProviderId = ProviderId, ProfileId = profile.Id, Mode = mode, Transport = transport, Status = EvidenceStatus.Unverified,
                OsBuild = Environment.OSVersion.VersionString, CheckedAt = DateTime.UtcNow, Checks = [new ToolCheck("CLI найден", false, "codex.exe не найден")],
            };
        var version = (await RunSmallAsync(exe, ["--version"], profile, ct)).Replace("codex-cli", "").Trim();
        return await CodexBoundary.VerifyAsync(exe, profile, mode, transport, probe, version, ct);
    }

    public async Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest r, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        if (!IsUnisolated(r.Profile))
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Адаптер Codex не допущен: " + Blocker);
        var exe = Locate(r.Profile);
        if (exe is null)
            return ProviderTurnResult.Fail(FailureKind.AuthRequired, "Codex CLI не найден по пути профиля.");
        var workDir = string.IsNullOrEmpty(r.WorkingDirectory)
            ? Path.Combine(Path.GetTempPath(), "hh-codex", r.AgentId.ToString("N")) : r.WorkingDirectory;
        var tmp = Path.Combine(workDir, ".tmp");
        Directory.CreateDirectory(tmp);

        var (result, thread) = await ExecAsync(exe, r, workDir, tmp, Prompt(r), progress, ct);
        // An answer that is not the protocol JSON is repaired once inside the same thread before it counts as a failure:
        // a blind retry would redo the whole work and most likely fail the same way.
        if (result is { Success: false, Failure.Kind: FailureKind.ProviderError, StopConfirmed: true } && thread is not null
            && result.Failure.Evidence.Contains("JSON", StringComparison.Ordinal) && !ct.IsCancellationRequested)
        {
            progress?.Report(new ProviderEvent(ProviderEventKind.Diagnostic, "Codex: ответ не по формату, одна попытка исправить в той же сессии"));
            (result, _) = await ExecAsync(exe, r with { ResumeSessionId = thread }, workDir, tmp, RepairPrompt, progress, ct);
        }
        return result;
    }

    private static async Task<(ProviderTurnResult Result, string? Thread)> ExecAsync(string exe, ProviderTurnRequest r, string workDir, string tmp,
        string prompt, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        var parser = new CodexEventParser { AllowNativeTools = true };
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(r, SandboxMode(r.Profile)),
            WorkingDirectory = workDir,
            Environment = CliEnvironment.Build(tmp, r.Network),
            StandardInput = prompt,
        };
        var outcome = await ProcessRunner.RunAsync(spec, line =>
        {
            if (parser.Feed(line.Text) is { } ev)
                progress?.Report(ev);
        }, ct);
        if (outcome.Cancelled)
            return (new ProviderTurnResult { Success = false, StopConfirmed = outcome.StopConfirmed,
                Failure = new ProviderFailure(FailureKind.UnknownFailure, "Запуск остановлен") }, parser.ThreadId);
        var result = parser.ToResult(outcome.ExitCode, outcome.StderrTail) with { AuthMode = "ChatGPT", StopConfirmed = outcome.StopConfirmed };
        // A repaired answer still belongs to the original thread.
        return (result.Success && result.ProviderSessionId is null ? result with { ProviderSessionId = r.ResumeSessionId } : result, parser.ThreadId ?? r.ResumeSessionId);
    }

    /// <summary>
    /// Codex has no system prompt flag: a new session gets the harness instructions at the top of the prompt,
    /// a resumed one only the entries it has not seen. The answer contract is the same JSON as for other adapters.
    /// </summary>
    internal static string Prompt(ProviderTurnRequest r)
    {
        var transcript = Transcript.Render(r.ResumeSessionId is null ? r.Messages : r.NewMessages);
        return r.ResumeSessionId is null
            ? "<harness-instructions>\n" + r.SystemPrompt + "\n</harness-instructions>\n\n" + transcript +
              "\n\nОтветь одним JSON-объектом по протоколу харнеса, без текста вокруг."
            : transcript + "\n\nОтветь одним JSON-объектом по протоколу харнеса, без текста вокруг.";
    }

    /// <summary>
    /// codex exec [resume id] with JSONL events, no user config (its MCP servers, plugins and trust list do not leak in),
    /// approvals off, the chosen Codex sandbox and the bound harness bridge. The prompt comes from stdin.
    /// --output-schema is not used: OpenAI strict schemas do not allow the free-form payload object of the protocol.
    /// </summary>
    internal static List<string> BuildArguments(ProviderTurnRequest r, string sandbox)
    {
        var args = new List<string> { "exec" };
        if (r.ResumeSessionId is { } resume)
            args.AddRange(["resume", resume]);
        args.AddRange(["--json", "--skip-git-repo-check", "--ignore-user-config", "--ignore-rules",
            "-c", "approval_policy=\"never\"", "-c", $"sandbox_mode=\"{sandbox}\""]);
        // Web search reaches Codex both as its own tool and through the ChatGPT apps connector: both follow the profile switch.
        args.AddRange(WebSearch(r.Profile) ? ["-c", "web_search=\"live\""] : ["-c", "web_search=\"disabled\"", "--disable", "apps"]);
        if (!string.IsNullOrWhiteSpace(r.ModelId))
            args.AddRange(["-m", r.ModelId]);
        if (r.Settings.ReasoningEffort is { } effort)
            args.AddRange(["-c", $"model_reasoning_effort=\"{effort}\""]);
        if (r is { ToolTransport: "mcp", Mcp: { } bridge })
        {
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.command={Toml(bridge.Command)}"]);
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.args=[{string.Join(",", bridge.Args.Select(Toml))}]"]);
            args.AddRange(["-c", $"mcp_servers.{bridge.ServerName}.enabled_tools=[{string.Join(",", bridge.ToolNames.Select(Toml))}]"]);
        }
        args.Add("-"); // prompt from stdin
        return args;
    }

    private static string Toml(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static ProviderCapabilities Capabilities(string? version, ProviderProfile? profile = null) => new()
    {
        AdapterVersion = AdapterVersion,
        ToolVersion = version,
        CheckedAt = DateTime.UtcNow,
        StructuredOutput = "JSON в последнем сообщении (strict-схема OpenAI не допускает свободный payload)",
        SupportsCancel = true,
        SupportsResume = true,
        FromVerifiedMatrix = false,
        AllowsCustomModel = true,
        Models = DiscoverModels(),
        Notes = "Модели из кэша Codex CLI (CODEX_HOME/models_cache.json).",
        AdmissionBlocker = profile is not null && IsUnisolated(profile) ? null : Blocker,
        Unisolated = profile is not null && IsUnisolated(profile),
        NativeToolsOff = false,
        ToolTransports = ["mcp", "json"],
    };

    /// <summary>Models listed by the CLI's own cache; falls back to one documented id when the cache is missing.</summary>
    internal static List<ModelCapability> DiscoverModels()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } h
            ? h : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "models_cache.json")));
            var list = doc.RootElement.GetProperty("models").EnumerateArray()
                .Where(m => m.TryGetProperty("visibility", out var v) && v.GetString() == "list")
                .Select(m => new ModelCapability
                {
                    Id = m.GetProperty("slug").GetString()!,
                    DisplayName = m.TryGetProperty("display_name", out var d) ? d.GetString() ?? "" : "",
                    ContextTokens = m.TryGetProperty("context_window", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 200_000,
                    ReasoningEfforts = m.TryGetProperty("supported_reasoning_levels", out var levels)
                        ? levels.EnumerateArray().Select(l => l.GetProperty("effort").GetString()!).ToList() : [],
                    Family = m.GetProperty("slug").GetString()!,
                }).ToList();
            if (list.Count > 0)
                return list;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            // no cache yet: the documented default below
        }
        return [new ModelCapability { Id = "gpt-5-codex", DisplayName = "GPT Codex", ReasoningEfforts = ["low", "medium", "high"], ContextTokens = 200_000, Family = "gpt-codex" }];
    }

    internal static string? Locate(ProviderProfile profile)
    {
        if (profile.Settings.GetValueOrDefault("executable") is { Length: > 0 } p)
            return File.Exists(p) ? p : null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var onPath = dirs.SelectMany(d => new[] { Path.Combine(d, "codex.exe"), Path.Combine(d, "codex.cmd") }).FirstOrDefault(File.Exists);
        if (onPath is not null)
            return onPath;
        // The VS Code extension ships its own CLI binary (D0 found 0.155 there).
        var extensions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vscode", "extensions");
        return Directory.Exists(extensions)
            ? Directory.GetDirectories(extensions, "openai.chatgpt-*").OrderDescending()
                .Select(d => Path.Combine(d, "bin", "windows-x86_64", "codex.exe")).FirstOrDefault(File.Exists)
            : null;
    }

    private static async Task<string> RunSmallAsync(string exe, string[] args, ProviderProfile profile, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var tmp = Path.Combine(Path.GetTempPath(), "hh-codex-check");
        Directory.CreateDirectory(tmp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = exe, Arguments = args, WorkingDirectory = tmp, Environment = CliEnvironment.Build(tmp, profile.Settings.GetValueOrDefault("proxy")),
        }, line => sb.AppendLine(line.Text), timeout.Token);
        // `codex login status` prints to stderr.
        return (sb + "\n" + outcome.StderrTail).Trim();
    }
}
