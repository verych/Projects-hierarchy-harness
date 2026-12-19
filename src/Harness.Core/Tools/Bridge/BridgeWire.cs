using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Harness.Core.Tools.Bridge;

/// <summary>
/// Line protocol between Harness.ToolBroker.exe and Core over the per-app named pipe. The file is
/// compiled into both assemblies, so the bridge never references Core, SQLite or settings.
/// One UTF-8 JSON object per line; a line longer than <see cref="MaxLineBytes"/> ends the connection.
/// </summary>
public sealed record WireMessage
{
    public const int Protocol = 1;
    public const int MaxLineBytes = 4 * 1024 * 1024;

    /// <summary>hello, welcome, error, call, result, cancel.</summary>
    public string Type { get; init; } = "";
    public int? ProtocolVersion { get; init; }
    public string? Nonce { get; init; }
    public long? Id { get; init; }
    /// <summary>Stable id of the model's tool call (Claude tool_use id) for idempotency, if the client sent one.</summary>
    public string? CallId { get; init; }
    public string? Name { get; init; }
    public JsonElement? Arguments { get; init; }
    public bool? Ok { get; init; }
    public string? ResultJson { get; init; }
    public bool? ApprovalRequired { get; init; }
    public string? Code { get; init; }
    public string? Message { get; init; }
    public IReadOnlyList<WireTool>? Tools { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteAsync(Stream stream, WireMessage message, SemaphoreSlim gate, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        await gate.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(bytes, ct);
            await stream.WriteAsync("\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            gate.Release();
        }
    }
}

public sealed record WireTool(string Name, string Description, JsonElement InputSchema);

/// <summary>Bounded line reader: returns null at end of stream and throws on an oversized line.</summary>
public sealed class WireReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly MemoryStream _line = new();
    private int _start;
    private int _end;

    public async Task<WireMessage?> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newline >= 0)
            {
                _line.Write(_buffer, _start, newline - _start);
                _start = newline + 1;
                var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                _line.SetLength(0);
                if (text.Length == 0)
                    continue;
                return JsonSerializer.Deserialize<WireMessage>(text, WireMessage.Json)
                    ?? throw new InvalidDataException("Пустое сообщение канала.");
            }
            _line.Write(_buffer, _start, _end - _start);
            if (_line.Length > WireMessage.MaxLineBytes)
                throw new InvalidDataException("Сообщение канала больше допустимого размера.");
            _start = 0;
            _end = await stream.ReadAsync(_buffer, ct);
            if (_end == 0)
                return null;
        }
    }
}
