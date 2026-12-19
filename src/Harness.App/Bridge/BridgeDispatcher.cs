using System.Text.Json;
using System.Text.Json.Serialization;
using Harness.Core;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Security;

namespace Harness.App.Bridge;

/// <summary>
/// Typed administrative channel between the React UI and the host (spec 07.1). Checks origin, size,
/// protocol version and the concrete operation; there is no generic "execute" of any kind.
/// The UI bridge is never reachable by providers or agents.
/// </summary>
public sealed class BridgeDispatcher(SecretMasker masker)
{
    public const int ProtocolVersion = 1;
    public const string TrustedOrigin = "https://app.harness.local";
    public const int MaxMessageChars = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>For nested request objects: unknown members are an error, not silently ignored.</summary>
    public static readonly JsonSerializerOptions Strict = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private readonly Dictionary<string, Func<Payload, CancellationToken, Task<object?>>> _operations = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Operations => _operations.Keys;

    /// <summary>The only origin accepted. A dev server origin is set only by DEBUG builds.</summary>
    public string AllowedOrigin { get; set; } = TrustedOrigin;

    public void Register(string name, Func<Payload, CancellationToken, Task<object?>> handler) => _operations.Add(name, handler);

    public void Register(string name, Func<Payload, object?> handler) =>
        _operations.Add(name, (p, _) => Task.FromResult(handler(p)));

    /// <summary>Returns the JSON response, or null when the message must be dropped silently (wrong origin).</summary>
    public async Task<string?> HandleAsync(string origin, string message, CancellationToken ct)
    {
        if (!IsTrustedOrigin(origin))
            return null;
        if (message.Length > MaxMessageChars)
            return Respond("?", null, new BridgeError("TooLarge", "Сообщение слишком большое.", NewCorrelation()));

        BridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<BridgeRequest>(message, Json);
        }
        catch (JsonException)
        {
            return Respond("?", null, new BridgeError("BadRequest", "Некорректный JSON запроса.", NewCorrelation()));
        }
        if (request is null || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 100)
            return Respond("?", null, new BridgeError("BadRequest", "Нет RequestId.", NewCorrelation()));
        if (request.ProtocolVersion != ProtocolVersion)
            return Respond(request.RequestId, null, new BridgeError("ProtocolVersion",
                $"Несовместимая версия протокола UI ({request.ProtocolVersion}), ожидается {ProtocolVersion}. Перезапустите приложение.", NewCorrelation()));
        if (!_operations.TryGetValue(request.Operation ?? "", out var handler))
            return Respond(request.RequestId, null, new BridgeError("UnknownOperation", "Неизвестная операция.", NewCorrelation()));

        try
        {
            var payload = new Payload(request.Payload.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement(new { }) : request.Payload);
            var result = await handler(payload, ct);
            return Respond(request.RequestId, result, null);
        }
        catch (HarnessException ex)
        {
            return Respond(request.RequestId, null, new BridgeError(ex.Code, ex.Message, NewCorrelation()));
        }
        catch (StorageWriteException ex)
        {
            return Respond(request.RequestId, null, new BridgeError(ex.Code, ex.Message, NewCorrelation()));
        }
        catch (Exception ex) when (ex is ConcurrencyException or DataIntegrityException)
        {
            return Respond(request.RequestId, null, new BridgeError("Conflict", "Данные изменились параллельно. Обновите вид и повторите.", NewCorrelation()));
        }
        catch (Exception ex)
        {
            // No stack trace and no raw message in the UI: only a correlation id that is logged locally.
            var correlation = NewCorrelation();
            HostLog.Write($"[{correlation}] {request.Operation}: {masker.Apply(ex.ToString())}");
            return Respond(request.RequestId, null, new BridgeError("Internal", "Внутренняя ошибка. Код для диагностики: " + correlation, correlation));
        }
    }

    public bool IsTrustedOrigin(string origin) =>
        origin.StartsWith(AllowedOrigin + "/", StringComparison.OrdinalIgnoreCase) || string.Equals(origin, AllowedOrigin, StringComparison.OrdinalIgnoreCase);

    private static string Respond(string requestId, object? result, BridgeError? error) =>
        JsonSerializer.Serialize(new BridgeResponse("response", requestId, result, error), Json);

    private static string NewCorrelation() => Guid.NewGuid().ToString("N")[..12];
}

public sealed record BridgeRequest(int ProtocolVersion, string RequestId, string? Operation, JsonElement Payload);

public sealed record BridgeError(string Code, string Message, string CorrelationId);

public sealed record BridgeResponse(string Kind, string RequestId, object? Result, BridgeError? Error);
