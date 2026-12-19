using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Process;

namespace Harness.Providers.OpenAiApi;

/// <summary>
/// Reads an OpenAI-style SSE stream. Success needs a finish_reason or [DONE] and a content that parses
/// as a JSON object; anything else (cut connection, partial JSON, length stop) is a failure.
/// </summary>
public sealed class SseReader
{
    private const int MaxContentChars = 2 * 1024 * 1024;
    private readonly StringBuilder _content = new();
    private string? _finishReason;
    private bool _done;
    private ProviderUsage? _usage;
    private string? _streamError;
    private readonly SortedDictionary<int, (string? Id, string? Name, StringBuilder Arguments)> _calls = [];

    /// <summary>A complete function call of the model (OpenAI tool_calls), assembled from stream deltas.</summary>
    public sealed record ToolCall(string? Id, string Name, string Arguments);

    public bool HasToolCalls => _calls.Count > 0;

    public static async Task<SseReader> ReadAsync(Stream stream, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        var reader = new SseReader();
        var splitter = new LineSplitter();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            foreach (var line in splitter.Push(buffer, n))
            {
                reader.Feed(line.Text);
                progress?.Report(new ProviderEvent(ProviderEventKind.TextDelta, ""));
            }
            if (reader._done)
                break;
        }
        return reader;
    }

    internal void Feed(string line)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal))
            return;
        var data = line[5..].Trim();
        if (data == "[DONE]")
        {
            _done = true;
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
                _streamError = err.ToString();
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                _usage = new ProviderUsage(Num(u, "prompt_tokens"), Num(u, "completion_tokens"), null);
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return;
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                && _content.Length < MaxContentChars)
                _content.Append(c.GetString());
            if (choice.TryGetProperty("delta", out var d) && d.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : _calls.Count;
                    var current = _calls.GetValueOrDefault(index, (null, null, new StringBuilder()));
                    if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                        current.Id = id.GetString();
                    if (call.TryGetProperty("function", out var f))
                    {
                        if (f.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            current.Name = (current.Name ?? "") + n.GetString();
                        if (f.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String && current.Arguments.Length < MaxContentChars)
                            current.Arguments.Append(a.GetString());
                    }
                    _calls[index] = current;
                }
            }
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                _finishReason = fr.GetString();
        }
        catch (JsonException)
        {
            _streamError ??= "непарсируемый фрагмент потока";
        }
    }

    /// <summary>
    /// Function calls of a finished response. A cut stream, a length stop or a call without a name is never
    /// executed: the caller gets a failure instead of a guess.
    /// </summary>
    public (IReadOnlyList<ToolCall> Calls, ProviderTurnResult? Failure) CompleteToolCalls()
    {
        if (_streamError is not null)
            return ([], ProviderTurnResult.Fail(FailureKind.ProviderError, "Ошибка в потоке сервера: " + _streamError));
        if (_finishReason is null && !_done)
            return ([], ProviderTurnResult.Fail(FailureKind.NetworkUnavailable, "Поток оборван посреди вызова инструмента: вызов не исполняется."));
        if (_finishReason == "length")
            return ([], ProviderTurnResult.Fail(FailureKind.ProviderError, "Вызов инструмента обрезан по лимиту длины: не исполняется."));
        if (_calls.Values.Any(c => string.IsNullOrWhiteSpace(c.Name)))
            return ([], ProviderTurnResult.Fail(FailureKind.ProviderError, "Модель вернула вызов инструмента без имени."));
        return (_calls.Values.Select(c => new ToolCall(c.Id, c.Name!, c.Arguments.ToString())).ToList(), null);
    }

    public ProviderUsage? Usage => _usage;

    public ProviderTurnResult ToResult(string authMode)
    {
        if (_streamError is not null)
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Ошибка в потоке сервера: " + _streamError);
        if (_finishReason is null && !_done)
            return ProviderTurnResult.Fail(FailureKind.NetworkUnavailable, "Поток ответа оборван до завершения: частичный ответ не исполняется.");
        if (_finishReason == "length")
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Ответ обрезан по лимиту длины: частичный JSON не исполняется.");
        var text = StripFences(_content.ToString());
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            return new ProviderTurnResult { Success = true, OutputJson = doc.RootElement.GetRawText(), Usage = _usage, AuthMode = authMode };
        }
        catch (JsonException)
        {
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "Ответ модели не является JSON-объектом по протоколу.");
        }
    }

    /// <summary>Some servers wrap JSON in a ```json fence even in json mode.</summary>
    private static string StripFences(string s)
    {
        var t = s.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal))
            return t;
        var first = t.IndexOf('\n');
        var last = t.LastIndexOf("```", StringComparison.Ordinal);
        return first > 0 && last > first ? t[(first + 1)..last].Trim() : t;
    }

    private static long? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
}
