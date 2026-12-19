using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.OpenAiApi;

/// <summary>
/// Any OpenAI-compatible server: /v1/chat/completions endpoint with SSE streaming
/// (Ollama, llama.cpp server, vLLM, LM Studio expose it). The harness owns the logical history; the
/// server keeps no memory. Partial or cut streams are never executed. A cancelled HTTP wait does not
/// prove the server stopped generating; that is reported, not hidden.
/// </summary>
public sealed class OpenAiApiProvider(Func<string, string?>? secretResolver = null, HttpMessageHandler? handler = null) : IAgentProvider
{
    public const string AdapterVersion = "qwen-openai-1";
    // The handler connect timeout is only a backstop at the settings maximum; the profile's own caps govern.
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(600) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public string ProviderId => ProviderIds.Api;

    /// <summary>The route of this turn; an active turn keeps the client it started with, a new profile affects the next turn.</summary>
    private HttpClient Http(ProviderTurnRequest r) =>
        handler is not null || r.Network.Mode == NetworkMode.Direct ? _http : HttpRoutes.For(r.Network);

    public async Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct)
    {
        var settings = OpenAiApiSettings.From(profile);
        if (settings.Problem is { } problem)
            return new(false, Availability.Unknown, problem, null, null, null);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds + 5));
            using var req = new HttpRequestMessage(HttpMethod.Get, settings.Url("models"));
            Authorize(req, profile);
            using var resp = await _http.SendAsync(req, timeout.Token);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(false, Availability.AuthRequired, $"Сервер {settings.BaseUrl} отклонил ключ ({(int)resp.StatusCode}).", null, "api-key", null);
            var body = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(timeout.Token) : "";
            var models = ParseModels(body);
            var caps = OpenAiApiCapabilities.Build(settings, models, DateTime.UtcNow, resp.Headers.Server.ToString(), ParseContexts(body),
                profile.Settings.ContainsKey("contextTokens"));
            var known = models.Count == 0 ? "список моделей сервер не вернул" : "модели: " + string.Join(", ", models.Take(8));
            var hasModel = models.Count == 0 || models.Contains(settings.Model, StringComparer.OrdinalIgnoreCase);
            return new(hasModel, hasModel ? Availability.Available : Availability.Unknown,
                $"Endpoint {settings.BaseUrl} отвечает (HTTP {(int)resp.StatusCode}); {known}." +
                (hasModel ? "" : $" Модели {settings.Model} нет на сервере."), resp.Headers.Server.ToString(), settings.AuthMode, caps);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or SocketException)
        {
            return new(false, Availability.NetworkUnavailable,
                $"Endpoint {settings.BaseUrl} недоступен: {ex.Message}. Это проверка конкретного адреса, а не индикатор VPN.", null, null, null);
        }
    }

    public ProviderCapabilities GetCapabilities(ProviderProfile profile) =>
        profile.Capabilities?.WithBoundary() ?? OpenAiApiCapabilities.Build(OpenAiApiSettings.From(profile), [], DateTime.UnixEpoch, null);

    /// <summary>Upper bound of model -> tool calls -> model rounds inside one turn; all rounds share the turn deadline.</summary>
    public const int MaxToolRounds = 8;

    /// <summary>
    /// One turn. With the http tool transport the harness tools are offered as OpenAI function calls and every
    /// complete call goes straight to Core through the turn's session (plan 23): answer, validated calls, results
    /// with the original tool_call_id, next answer. A cut stream never executes a call; ApprovalRequired ends
    /// the turn so the slot is released, and Core replays the operation after the decision.
    /// </summary>
    public async Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest r, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        var settings = OpenAiApiSettings.From(r.Profile);
        if (settings.Problem is { } problem)
            return ProviderTurnResult.Fail(FailureKind.AuthRequired, problem);
        var session = r is { ToolTransport: "http", Tools: { } s } ? s : null;
        var tools = session is null ? null : FunctionTools(session);
        using var turnCap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // No total cap of a streamed answer: the executor watches silence between chunks. A finite request
        // timeout (direct adapter calls, tests) is still honoured.
        var executorCapWins = r.Timeout != Timeout.InfiniteTimeSpan;
        if (executorCapWins)
            turnCap.CancelAfter(r.Timeout);
        var turn = new List<JsonNode>();
        for (var round = 0; ; round++)
        {
            var (sse, failure) = await SendAsync(r, settings, OpenAiApiRequest.Build(r, settings, turn, tools), turnCap, executorCapWins, progress, ct);
            if (failure is not null)
                return failure;
            if (!sse!.HasToolCalls)
                return sse.ToResult(settings.AuthMode);
            if (session is null)
                return ProviderTurnResult.Fail(FailureKind.ProviderError, "Модель вызвала функцию, но инструменты этому ходу не выданы.");
            var (calls, bad) = sse.CompleteToolCalls();
            if (bad is not null)
                return bad;
            if (round >= MaxToolRounds)
                return ProviderTurnResult.Fail(FailureKind.ToolFailure, $"Превышен лимит раундов вызова инструментов за ход ({MaxToolRounds}).");
            var ids = calls.Select((c, i) => c.Id is { Length: > 0 and <= 80 } id && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
                ? id : $"call_{round}_{i}").ToList();
            turn.Add(new JsonObject
            {
                ["role"] = "assistant", ["content"] = null,
                ["tool_calls"] = new JsonArray(calls.Select((c, i) => (JsonNode)new JsonObject
                {
                    ["id"] = ids[i], ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
                }).ToArray()),
            });
            var waiting = false;
            for (var i = 0; i < calls.Count; i++)
            {
                var outcome = waiting
                    ? CommandOutcome.Rejected("ApprovalPending", "Предыдущая операция ждёт решения пользователя: этот вызов не выполнялся.")
                    : await CallAsync(session, r.RunId, ids[i], calls[i], turnCap.Token);
                waiting |= outcome.AwaitingApproval;
                turn.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = ids[i], ["content"] = outcome.ResultJson });
            }
            if (waiting)
                return new ProviderTurnResult
                {
                    Success = true, AuthMode = settings.AuthMode, Usage = sse.Usage,
                    OutputJson = """{"commands":[],"note":"Операция ждёт решения пользователя; ядро выполнит её после разрешения."}""",
                };
        }
    }

    private static JsonArray FunctionTools(Harness.Core.Tools.ToolSession session) => new(session.Tools
        .Select(Harness.Core.Tools.ToolCatalog.Find).OfType<Harness.Core.Tools.ToolDefinition>()
        .Where(t => session.Tools.Contains(t.Name))
        .Select(t => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.InputSchema) },
        }).ToArray());

    /// <summary>The provider's tool_call_id keys the durable journal row; it identifies a call, it never grants anything.</summary>
    private static async Task<CommandOutcome> CallAsync(Harness.Core.Tools.ToolSession session, Guid runId, string id, SseReader.ToolCall call,
        CancellationToken ct)
    {
        JsonElement arguments;
        try
        {
            arguments = JsonSerializer.Deserialize<JsonElement>(call.Arguments.Length == 0 ? "{}" : call.Arguments);
        }
        catch (JsonException)
        {
            return CommandOutcome.Rejected("InvalidArguments", "Аргументы вызова не являются корректным JSON.");
        }
        if (arguments.ValueKind != JsonValueKind.Object)
            return CommandOutcome.Rejected("InvalidArguments", "Аргументы вызова должны быть JSON-объектом.");
        return await session.CallAsync(new AgentCommand($"api:{runId:N}:{id}", call.Name, arguments), ct, recordInTurnLog: true);
    }

    private async Task<(SseReader? Reader, ProviderTurnResult? Failure)> SendAsync(ProviderTurnRequest r, OpenAiApiSettings settings, string body,
        CancellationTokenSource turnCap, bool executorCapWins, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, settings.Url("chat/completions"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        Authorize(req, r.Profile);
        // connectTimeoutSeconds caps only the wait for response headers; the stream itself runs under turnCap.
        using var headersCap = CancellationTokenSource.CreateLinkedTokenSource(turnCap.Token);
        headersCap.CancelAfter(TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds));
        var waitingHeaders = true;
        try
        {
            using var resp = await Http(r).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCap.Token);
            waitingHeaders = false;
            headersCap.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!resp.IsSuccessStatusCode)
                return (null, await HttpFailureAsync(resp, settings, ct));
            progress?.Report(new ProviderEvent(ProviderEventKind.Started, $"HTTP {(int)resp.StatusCode} {settings.BaseUrl}"));
            await using var stream = await resp.Content.ReadAsStreamAsync(turnCap.Token);
            return (await SseReader.ReadAsync(stream, progress, turnCap.Token), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The HTTP wait is cancelled; the server may keep generating, but nothing of it will be used.
            return (null, new ProviderTurnResult
            {
                Success = false, StopConfirmed = true,
                Failure = new ProviderFailure(FailureKind.UnknownFailure, "Ожидание ответа отменено; сервер мог продолжить генерацию."),
            });
        }
        catch (OperationCanceledException) when (waitingHeaders && !turnCap.IsCancellationRequested)
        {
            return (null, ProviderTurnResult.Fail(FailureKind.ExecutionTimeout,
                $"Сервер API {settings.BaseUrl} не начал отвечать за таймаут первого ответа профиля ({settings.ConnectTimeoutSeconds} с)."));
        }
        catch (OperationCanceledException)
        {
            return (null, ProviderTurnResult.Fail(FailureKind.ExecutionTimeout,
                $"Ответ сервера API не уложился в срок запуска ({r.Timeout.TotalSeconds:0} с)."));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return (null, ProviderTurnResult.Fail(FailureKind.NetworkUnavailable,
                $"{(settings.IsLocal ? "Локальный" : "Сетевой")} сервер API {settings.BaseUrl} недоступен или оборвал соединение: {ex.Message}"));
        }
    }

    private static async Task<ProviderTurnResult> HttpFailureAsync(HttpResponseMessage resp, OpenAiApiSettings settings, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);
        var evidence = $"HTTP {(int)resp.StatusCode} от {settings.BaseUrl}: {(body.Length > 300 ? body[..300] : body)}";
        DateTime? retryAfter = resp.Headers.RetryAfter switch
        {
            { Delta: { } d } => DateTime.UtcNow + d,
            { Date: { } date } => date.UtcDateTime,
            _ => null,
        };
        var kind = (int)resp.StatusCode switch
        {
            429 => FailureKind.RateLimited,
            401 or 403 => FailureKind.AuthRequired,
            >= 500 => FailureKind.ProviderError,
            _ => FailureKind.ProviderError,
        };
        return ProviderTurnResult.Fail(kind, evidence, retryAfter);
    }

    private void Authorize(HttpRequestMessage req, ProviderProfile profile)
    {
        if (profile.SecretRef is { } reference && secretResolver?.Invoke(reference) is { Length: > 0 } key)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>Context sizes reported per model by OpenAI-compatible servers (LiteLLM, vLLM, LM Studio, Ollama gateways).</summary>
    internal static Dictionary<string, int> ParseContexts(string json)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var e = JsonSerializer.Deserialize<JsonElement>(json);
            if (!e.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var m in data.EnumerateArray())
            {
                if (!m.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } name)
                    continue;
                foreach (var field in new[] { "max_input_tokens", "context_length", "max_model_len", "context_window" })
                    if (m.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0)
                    {
                        result[name] = n;
                        break;
                    }
            }
        }
        catch (JsonException)
        {
            // no sizes: the profile value stays
        }
        return result;
    }

    private static List<string> ParseModels(string json)
    {
        try
        {
            var e = JsonSerializer.Deserialize<JsonElement>(json);
            return e.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "").Where(s => s.Length > 0).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
