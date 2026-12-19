using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Codex;

/// <summary>
/// Normalizes `codex exec --json` JSONL as described by the official non-interactive mode docs
/// (thread.started, turn.started, item.*, turn.completed, turn.failed, error). Not verified against a
/// running CLI on this machine: fixtures are documentation-derived. Any executed tool item
/// (command_execution, file_change, mcp_tool_call, web_search) is a boundary violation.
/// </summary>
public sealed class CodexEventParser
{
    private static readonly HashSet<string> ToolItems = ["command_execution", "file_change", "mcp_tool_call", "web_search"];

    public string? ThreadId { get; private set; }
    public string? LastAgentMessage { get; private set; }
    public bool TurnCompleted { get; private set; }
    public string? Error { get; private set; }
    public string? Violation { get; private set; }
    public ProviderUsage? Usage { get; private set; }
    /// <summary>Unisolated mode: native Codex actions are allowed and reported to the log instead of stopping the turn.</summary>
    public bool AllowNativeTools { get; init; }
    public int NativeActions { get; private set; }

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
            return new ProviderEvent(ProviderEventKind.Diagnostic, "Непарсируемая строка вывода Codex пропущена");
        }
        switch (Str(e, "type"))
        {
            case "thread.started":
                ThreadId = Str(e, "thread_id");
                return new ProviderEvent(ProviderEventKind.Started, "codex thread " + ThreadId);
            case "item.started" or "item.completed":
                return OnItem(e);
            case "turn.completed":
                TurnCompleted = true;
                if (e.TryGetProperty("usage", out var u))
                    Usage = new ProviderUsage(Long(u, "input_tokens"), Long(u, "output_tokens"), null);
                return new ProviderEvent(ProviderEventKind.Finished, "turn.completed");
            case "turn.failed":
                Error = e.TryGetProperty("error", out var err) ? Str(err, "message") ?? err.ToString() : "turn.failed";
                return new ProviderEvent(ProviderEventKind.Diagnostic, "Codex: " + Error);
            case "error":
                Error = Str(e, "message") ?? "error";
                return new ProviderEvent(ProviderEventKind.Retry, "Codex: " + Error);
            default:
                return null;
        }
    }

    public ProviderTurnResult ToResult(int? exitCode, string stderrTail)
    {
        if (Violation is not null)
            return ProviderTurnResult.Fail(FailureKind.ToolFailure, Violation);
        if (!TurnCompleted || LastAgentMessage is null)
            return Classify(Error ?? $"Codex завершился (exit={exitCode?.ToString() ?? "?"}) без turn.completed. stderr: {Tail(stderrTail)}", exitCode);
        try
        {
            var output = JsonSerializer.Deserialize<JsonElement>(ExtractObject(LastAgentMessage));
            if (output.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            return new ProviderTurnResult { Success = true, OutputJson = output.GetRawText(), ProviderSessionId = ThreadId, Usage = Usage };
        }
        catch (JsonException)
        {
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Итоговое сообщение Codex не является JSON-объектом по схеме.");
        }
    }

    private ProviderEvent? OnItem(JsonElement e)
    {
        if (!e.TryGetProperty("item", out var item))
            return null;
        var kind = Str(item, "type") ?? Str(item, "item_type") ?? "";
        if (ToolItems.Contains(kind) && AllowNativeTools)
        {
            var completed = Str(e, "type") == "item.completed";
            if (completed)
                NativeActions++;
            return new ProviderEvent(completed ? ProviderEventKind.NativeAction : ProviderEventKind.Diagnostic,
                $"Codex ({kind}, {Str(e, "type")}): {Describe(item)}");
        }
        if (ToolItems.Contains(kind))
        {
            Violation ??= $"Codex попытался выполнить собственный инструмент ({kind}): режим не допущен границей исполнения.";
            return new ProviderEvent(ProviderEventKind.Diagnostic, Violation);
        }
        if (kind == "agent_message" && Str(e, "type") == "item.completed")
            LastAgentMessage = Str(item, "text");
        return new ProviderEvent(ProviderEventKind.TextDelta, kind);
    }

    /// <summary>The model may wrap the JSON in a code fence or a sentence: the outermost object is taken.</summary>
    internal static string ExtractObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    private static string Describe(JsonElement item)
    {
        var text = Str(item, "command") ?? Str(item, "tool") ?? Str(item, "query")
            ?? (item.TryGetProperty("changes", out var c) ? c.ToString() : null) ?? item.ToString();
        if (Str(item, "server") is { } server)
            text = server + "." + text;
        if (Str(item, "status") is { } status)
            text += " [" + status + "]";
        return text.Length <= 300 ? text : text[..300];
    }

    private static ProviderTurnResult Classify(string text, int? exitCode)
    {
        var lower = text.ToLowerInvariant();
        var kind = lower.Contains("429") || lower.Contains("rate limit") || lower.Contains("usage limit") ? FailureKind.RateLimited
            : lower.Contains("401") || lower.Contains("login") || lower.Contains("unauthorized") ? FailureKind.AuthRequired
            : lower.Contains("stream disconnected") || lower.Contains("network") || lower.Contains("connection") ? FailureKind.NetworkUnavailable
            : exitCode is not null and not 0 ? FailureKind.ProcessCrashed
            : FailureKind.ProviderError;
        return ProviderTurnResult.Fail(kind, "Codex: " + Tail(text));
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    private static string Tail(string s) => s.Length <= 400 ? s : s[^400..];
}
