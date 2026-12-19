using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Claude;

/// <summary>
/// Normalizes `claude -p --output-format stream-json --verbose` lines (format verified in spike 00 with
/// 2.1.306). Exit code alone is never success: a valid result event with structured_output is required.
/// The init event is checked for the tool set and API-key billing before trusting anything else.
/// </summary>
public sealed class ClaudeStreamParser
{
    public string? SessionId { get; private set; }
    public string? ApiKeySource { get; private set; }
    public IReadOnlyList<string> Tools { get; private set; } = [];
    /// <summary>MCP servers reported by init with their connection status.</summary>
    public IReadOnlyList<(string? Name, string? Status)> McpServers { get; private set; } = [];
    public bool SawInit { get; private set; }
    public JsonElement? Result { get; private set; }
    public int RetryCount { get; private set; }
    public string? LastRetryError { get; private set; }
    /// <summary>Set when the stream violates the admitted configuration: the process must be stopped.</summary>
    public string? Violation { get; private set; }
    /// <summary>The bound harness MCP server did not come up: no security issue, but the turn cannot use its tools.</summary>
    public string? StartupProblem { get; private set; }
    /// <summary>Claude names of the bound harness tools (mcp__harness__x); null when the bridge is not used.</summary>
    public IReadOnlySet<string>? ExpectedMcpTools { get; init; }
    /// <summary>The model's own safety filter stopped the answer; classified separately from tool denials.</summary>
    public bool Refused { get; private set; }
    /// <summary>From rate_limit_event: the real reset time reported by the CLI, never guessed.</summary>
    public string? RateLimitStatus { get; private set; }
    public DateTime? RateLimitResetsAt { get; private set; }

    /// <summary>Returns a progress event worth reporting, if any.</summary>
    public ProviderEvent? Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        JsonElement e;
        try
        {
            e = JsonSerializer.Deserialize<JsonElement>(line);
        }
        catch (JsonException)
        {
            return new ProviderEvent(ProviderEventKind.Diagnostic, "Непарсируемая строка вывода CLI пропущена");
        }
        var type = Str(e, "type");
        var subtype = Str(e, "subtype");
        switch (type)
        {
            case "system" when subtype == "init":
                SawInit = true;
                SessionId = Str(e, "session_id");
                ApiKeySource = Str(e, "apiKeySource");
                Tools = e.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
                    ? tools.EnumerateArray().Select(t => t.GetString() ?? "").ToList() : [];
                CheckInit(e);
                return new ProviderEvent(ProviderEventKind.Started, $"claude init, модель {Str(e, "model")}");
            case "system" when subtype == "api_retry":
                RetryCount++;
                LastRetryError = $"{Str(e, "error")} status={Raw(e, "error_status")}";
                return new ProviderEvent(ProviderEventKind.Retry, $"Claude CLI повторяет запрос к API (попытка {Raw(e, "attempt")}): {LastRetryError}");
            case "assistant":
                return new ProviderEvent(ProviderEventKind.TextDelta, "assistant");
            case "stream_event":
                // Partial chunks of a long answer: the turn is alive even when the whole message takes minutes.
                return new ProviderEvent(ProviderEventKind.TextDelta, "");
            case "rate_limit_event" when e.TryGetProperty("rate_limit_info", out var info):
                RateLimitStatus = Str(info, "status");
                if (info.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.Number)
                    RateLimitResetsAt = DateTimeOffset.FromUnixTimeSeconds(resets.GetInt64()).UtcDateTime;
                return new ProviderEvent(ProviderEventKind.Diagnostic,
                    $"Лимит подписки: {RateLimitStatus}, тип {Str(info, "rateLimitType")}, использовано {Raw(info, "utilization")}");
            case "result":
                Refused = Str(e, "stop_reason") == "refusal" || (Str(e, "terminal_reason") ?? "").Contains("refusal", StringComparison.OrdinalIgnoreCase);
                Result = e.Clone();
                SessionId = Str(e, "session_id") ?? SessionId;
                return new ProviderEvent(ProviderEventKind.Finished, "result");
            default:
                return null; // unknown safe events are skipped
        }
    }

    public ProviderTurnResult ToResult(int? exitCode, string stderrTail, string authMode)
    {
        if (Violation is not null)
            return ProviderTurnResult.Fail(FailureKind.AuthRequired, Violation);
        if (StartupProblem is not null)
            return ProviderTurnResult.Fail(FailureKind.ToolFailure, StartupProblem);
        if (Refused)
            return ProviderTurnResult.Fail(FailureKind.ModelRefused,
                "Модель отказалась отвечать по своему фильтру безопасности. Это не отказ прав харнеса.") with { ProviderSessionId = SessionId };
        if (Result is not { } r)
        {
            if (RetryCount > 0)
                return ProviderTurnResult.Fail(FailureKind.NetworkUnavailable, $"Нет результата после {RetryCount} повторов CLI: {LastRetryError}");
            return ProviderTurnResult.Fail(exitCode is 0 ? FailureKind.ProviderError : FailureKind.ProcessCrashed,
                $"CLI завершился (exit={exitCode?.ToString() ?? "?"}) без итогового события result. stderr: {Tail(stderrTail)}");
        }
        var usage = new ProviderUsage(Long(r, "usage", "input_tokens"), Long(r, "usage", "output_tokens"),
            r.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDecimal() : null);
        if (r.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
            return Classify(r, RateLimitStatus == "rejected", RateLimitStatus == "rejected" ? RateLimitResetsAt : null) with { Usage = usage, ProviderSessionId = SessionId, AuthMode = authMode };
        if (!r.TryGetProperty("structured_output", out var output) || output.ValueKind != JsonValueKind.Object)
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Ответ без structured_output: результат не принят.") with { ProviderSessionId = SessionId };
        return new ProviderTurnResult
        {
            Success = true, OutputJson = output.GetRawText(), ProviderSessionId = SessionId, Usage = usage, AuthMode = authMode,
        };
    }

    private void CheckInit(JsonElement e)
    {
        if (ApiKeySource is { } src && src != "none")
            Violation = $"Claude CLI использует API-ключ ({src}) вместо выбранного входа: платный режим без явного выбора запрещён.";
        else if (Tools.Any(t => t != "StructuredOutput" && ExpectedMcpTools?.Contains(t) != true))
            Violation = "Claude CLI запустился с инструментами вне привязки (" + string.Join(", ", Tools.Where(t => t != "StructuredOutput"
                && ExpectedMcpTools?.Contains(t) != true)) + "): режим не допущен границей исполнения.";
        else if (e.TryGetProperty("mcp_servers", out var mcp) && mcp.ValueKind == JsonValueKind.Array)
        {
            var servers = mcp.EnumerateArray().Select(m => (Name: Str(m, "name"), Status: Str(m, "status"))).ToList();
            McpServers = servers;
            if (ExpectedMcpTools is null && servers.Count > 0)
                Violation = "Claude CLI подключил MCP-серверы: режим не допущен.";
            else if (ExpectedMcpTools is not null && servers.Any(m => m.Name != Harness.Core.Tools.Bridge.BrokerHost.ServerName))
                Violation = "Claude CLI подключил посторонний MCP-сервер: режим не допущен.";
            else if (ExpectedMcpTools is not null && (servers.Count != 1 || servers[0].Status != "connected"))
                StartupProblem = "Мост инструментов харнеса не подключился к CLI (статус " + (servers.FirstOrDefault().Status ?? "нет") + ").";
        }
    }

    private static ProviderTurnResult Classify(JsonElement r, bool rateLimited, DateTime? resetsAt)
    {
        var status = r.TryGetProperty("api_error_status", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : (int?)null;
        var text = Str(r, "result") ?? "";
        var evidence = $"Claude CLI: {Tail(text)} (api_error_status={status?.ToString() ?? "null"}, terminal_reason={Str(r, "terminal_reason")})";
        var lower = text.ToLowerInvariant();
        if (status == 429 || lower.Contains("rate limit") || lower.Contains("usage limit") || rateLimited)
            return ProviderTurnResult.Fail(FailureKind.RateLimited, evidence, resetsAt);
        if (status is 401 or 403 || lower.Contains("login") || lower.Contains("authenticat") || lower.Contains("oauth"))
            return ProviderTurnResult.Fail(FailureKind.AuthRequired, evidence);
        if (lower.Contains("econnreset") || lower.Contains("connection") || lower.Contains("enotfound") || lower.Contains("etimedout"))
            return ProviderTurnResult.Fail(FailureKind.NetworkUnavailable, evidence);
        return ProviderTurnResult.Fail(FailureKind.ProviderError, evidence);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Raw(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "";

    private static long? Long(JsonElement e, string obj, string name) =>
        e.TryGetProperty(obj, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    private static string Tail(string s) => s.Length <= 400 ? s : s[^400..];
}
