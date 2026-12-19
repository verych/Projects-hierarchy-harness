using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Harness.Core.Tools.Bridge;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Harness.ToolBroker;

/// <summary>
/// Harness.ToolBroker.exe mcp-stdio --binding-file &lt;path&gt;. Reads the one-time binding, authenticates
/// to Core over the pipe and exposes exactly the bound tools. Identity never comes from tool arguments:
/// Core knows the run from the authenticated connection. Exit codes: 0 normal end, 2 usage or binding error.
/// </summary>
public static class Program
{
    private const string ServerName = "harness";
    /// <summary>Tool use id that Claude Code attaches to tools/call; the stable idempotency key of a model call.</summary>
    private const string ClaudeToolUseId = "claudecode/toolUseId";

    public static async Task<int> Main(string[] args)
    {
        // The stdio protocol and diagnostics must not depend on the Windows console code page.
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is not ["mcp-stdio", "--binding-file", var bindingPath])
        {
            await Console.Error.WriteLineAsync("Использование: Harness.ToolBroker mcp-stdio --binding-file <путь>");
            return 2;
        }
        Binding? binding;
        try
        {
            binding = JsonSerializer.Deserialize<Binding>(await File.ReadAllTextAsync(bindingPath), WireMessage.Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            await Console.Error.WriteLineAsync("Файл привязки недоступен: " + ex.GetType().Name);
            return 2;
        }
        if (binding is not { Pipe.Length: > 0, Nonce.Length: > 0 })
        {
            await Console.Error.WriteLineAsync("Файл привязки повреждён.");
            return 2;
        }

        await using var pipe = new NamedPipeClientStream(".", binding.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        IReadOnlyList<WireTool> tools;
        var core = new CoreConnection(pipe);
        try
        {
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(connect.Token);
            tools = await core.HelloAsync(binding.Nonce, connect.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException
            or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            await Console.Error.WriteLineAsync("Ядро харнеса отклонило привязку или недоступно: " + ex.Message);
            return 2;
        }
        _ = core.PumpAsync();

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = ServerName, Version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0" },
            // Plan 16.1: negotiate 2025-11-25 via initialize. A 2026-07-28 server/discover is answered with
            // UnsupportedProtocolVersion listing 2025-11-25, which makes the client fall back to initialize.
            ProtocolVersion = "2025-11-25",
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                {
                    Tools = tools.Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = t.InputSchema }).ToList(),
                }),
                CallToolHandler = async (request, ct) =>
                {
                    var name = request.Params?.Name ?? "";
                    if (tools.All(t => t.Name != name))
                        throw new McpProtocolException($"Инструмент {name} не входит в привязку.", McpErrorCode.InvalidParams);
                    var meta = request.Params?.Meta;
                    var callId = meta is not null && meta.TryGetPropertyValue(ClaudeToolUseId, out var node)
                        && node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                    var arguments = JsonSerializer.SerializeToElement(request.Params?.Arguments ?? new Dictionary<string, JsonElement>());
                    var result = await core.CallAsync(callId, name, arguments, ct);
                    return new CallToolResult
                    {
                        Content = [new TextContentBlock { Text = result.ResultJson ?? "{}" }],
                        IsError = result.Ok != true,
                    };
                },
            },
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
        return 0;
    }

    private sealed record Binding(string Pipe, string Nonce, Guid BindingId);

    /// <summary>Correlates tool calls with Core results over one authenticated pipe.</summary>
    private sealed class CoreConnection(Stream pipe)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly WireReader _reader = new(pipe);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<WireMessage>> _waiting = new();
        private long _next;
        private volatile bool _closed;

        public async Task<IReadOnlyList<WireTool>> HelloAsync(string nonce, CancellationToken ct)
        {
            await WireMessage.WriteAsync(pipe, new WireMessage { Type = "hello", ProtocolVersion = WireMessage.Protocol, Nonce = nonce }, _gate, ct);
            var reply = await _reader.ReadAsync(ct);
            return reply is { Type: "welcome", Tools: { } tools }
                ? tools
                : throw new InvalidDataException(reply?.Message ?? "Нет ответа ядра.");
        }

        public async Task PumpAsync()
        {
            try
            {
                while (await _reader.ReadAsync(CancellationToken.None) is { } message)
                    if (message is { Type: "result", Id: { } id } && _waiting.TryRemove(id, out var waiter))
                        waiter.TrySetResult(message);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ObjectDisposedException)
            {
                // Core closed the binding (end of turn, revocation, restart): every waiting call fails below.
            }
            _closed = true;
            foreach (var waiter in _waiting.Values)
                waiter.TrySetResult(Lost());
        }

        public async Task<WireMessage> CallAsync(string? callId, string name, JsonElement arguments, CancellationToken ct)
        {
            if (_closed)
                return Lost();
            var id = Interlocked.Increment(ref _next);
            var waiter = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting[id] = waiter;
            await using var cancel = ct.Register(() =>
                _ = WireMessage.WriteAsync(pipe, new WireMessage { Type = "cancel", Id = id }, _gate, CancellationToken.None));
            try
            {
                await WireMessage.WriteAsync(pipe, new WireMessage { Type = "call", Id = id, CallId = callId, Name = name, Arguments = arguments },
                    _gate, ct);
            }
            catch (IOException)
            {
                _waiting.TryRemove(id, out _);
                return Lost();
            }
            if (_closed)
                waiter.TrySetResult(Lost());
            return await waiter.Task.WaitAsync(ct);
        }

        /// <summary>The bridge cannot know whether Core executed the call: it never claims success or failure.</summary>
        private static WireMessage Lost() => new()
        {
            Type = "result", Ok = false,
            ResultJson = """{"code":"OutcomeUnknown","error":"Связь с ядром харнеса потеряна. Не повторяй действие: исход проверит ядро."}""",
        };
    }
}
