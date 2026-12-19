using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools.Bridge;

/// <summary>
/// Core side of the MCP bridge (plan 16.2-16.3). One named pipe per application, ACL of the current
/// user only, no network access. A run binding is created by the trusted executor for one turn; its
/// one-time nonce lives only in a binding file in the protected runtime folder. Every call is executed
/// through the turn's <see cref="ToolSession"/>, so Core re-checks run, assignment and policy each time.
/// The same Windows SID is not an isolation boundary: this only scopes what a bound bridge may ask for.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BrokerHost : IDisposable
{
    public const string ServerName = "harness";
    private readonly IHarnessStore _store;
    private readonly RuntimeLog _log;
    private readonly string _runtimeDirectory;
    private readonly bool _verifyClientImage;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _connections = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _accept;

    private sealed record Pending(Guid BindingId, ToolSession? Session, IReadOnlyList<string> Tools);

    public BrokerHost(IHarnessStore store, RuntimeLog log, string runtimeDirectory, string bridgeExecutable, bool verifyClientImage = true)
    {
        _store = store;
        _log = log;
        _runtimeDirectory = Path.GetFullPath(runtimeDirectory);
        BridgeExecutable = Path.GetFullPath(bridgeExecutable);
        _verifyClientImage = verifyClientImage;
        PipeName = "HierarchyHarness.Broker." + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    }

    public string PipeName { get; }
    public string BridgeExecutable { get; }
    public bool IsAvailable => File.Exists(BridgeExecutable);

    public void Start() => _accept ??= Task.Run(AcceptLoopAsync);

    /// <summary>Binds the turn's session. Disposing the result revokes the binding; a revoked binding never revives.</summary>
    public McpBinding Bind(ToolSession session, string? providerSessionId)
    {
        if (!session.IsOpen)
            throw HarnessException.Denied("Сессия инструментов уже закрыта.");
        var tools = session.Tools.Where(t => ToolCatalog.All.Any(d => d.Name == t)).ToList();
        var binding = _store.Write(s =>
        {
            var context = ToolRunAccess.RequireRunning(s, session.RunId);
            var b = NewBinding(context.Run, s.Settings.GetPolicy(context.Agent.Id).Version, providerSessionId, tools, session.ExpiresAt, s.Now);
            s.ToolModes.InsertBinding(b.Binding);
            return b;
        });
        return Publish(binding.Binding, binding.Nonce, session, tools);
    }

    /// <summary>
    /// A binding without a run for "Проверить ограничения": the CLI sees the tool list, every call is refused.
    /// The audit row is not written because there is no run to attach it to.
    /// </summary>
    public McpBinding BindProbe(IReadOnlyList<string> tools, TimeSpan lifetime)
    {
        var nonce = Nonce();
        var binding = new BrokerBinding { Id = Guid.NewGuid(), Tools = tools.ToList(), NonceHash = Hash(nonce),
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow + lifetime };
        return Publish(binding, nonce, null, tools);
    }

    public void Revoke(Guid bindingId, string reason)
    {
        foreach (var (hash, pending) in _pending)
            if (pending.BindingId == bindingId)
                _pending.TryRemove(hash, out _);
        if (_connections.TryRemove(bindingId, out var connection))
            connection.Cancel();
        TryDeleteDirectory(Path.Combine(_runtimeDirectory, bindingId.ToString("N")));
        try
        {
            _store.Write(s =>
            {
                if (s.ToolModes.GetBinding(bindingId) is not { State: not "Revoked" } binding)
                    return 0;
                binding.State = "Revoked";
                binding.RevokedAt = s.Now;
                binding.RevokeReason = reason;
                s.ToolModes.UpdateBinding(binding);
                if (s.Runs.Get(binding.RunId) is { } run)
                    _log.Emit(s, EventScope.Of(run), EventTypes.BindingRevoked, $"Привязка инструментов отозвана: {reason}",
                        detail: EventDetail.Diagnostic, details: new { bindingId });
                return 0;
            });
        }
        catch (StorageWriteException)
        {
            // In-memory revocation above already closed it; the audit row stays Active until restart cleanup.
        }
    }

    /// <summary>After a restart every previous binding is dead: its process ended with the old job object.</summary>
    public int RevokeAllStale() => _store.Write(s =>
    {
        var open = s.ToolModes.ListOpenBindings();
        foreach (var b in open)
        {
            b.State = "Revoked";
            b.RevokedAt = s.Now;
            b.RevokeReason = "перезапуск приложения";
            s.ToolModes.UpdateBinding(b);
        }
        TryDeleteDirectory(_runtimeDirectory);
        return open.Count;
    });

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var c in _connections.Values)
            c.Cancel();
    }

    private (BrokerBinding Binding, string Nonce) NewBinding(AgentRun run, long policyVersion, string? providerSessionId,
        IReadOnlyList<string> tools, DateTime expiresAt, DateTime now)
    {
        var nonce = Nonce();
        return (new BrokerBinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, AgentId = run.AgentId, TicketId = run.TicketId, AssignmentEpoch = run.AssignmentEpoch,
            PolicyVersion = policyVersion, ProviderSessionId = providerSessionId, Tools = tools, NonceHash = Hash(nonce),
            State = "Active", CreatedAt = now, ExpiresAt = expiresAt,
        }, nonce);
    }

    private McpBinding Publish(BrokerBinding binding, string nonce, ToolSession? session, IReadOnlyList<string> tools)
    {
        var folder = Path.Combine(_runtimeDirectory, binding.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "binding.json");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, new BindingFile(PipeName, nonce, binding.Id), WireMessage.Json);
        _pending[binding.NonceHash] = new Pending(binding.Id, session, tools);
        var launch = new McpLaunch(BridgeExecutable, ["mcp-stdio", "--binding-file", file], ServerName, tools);
        return new McpBinding(this, binding.Id, launch, folder);
    }

    private async Task AcceptLoopAsync()
    {
        var first = true;
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
                    0, 0, Security());
                first = false;
                await server.WaitForConnectionAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                await Task.Delay(200);
                continue;
            }
            _ = Task.Run(() => ServeAsync(server));
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        var gate = new SemaphoreSlim(1, 1);
        var reader = new WireReader(pipe);
        Pending? pending = null;
        using var hello = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        hello.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var first = await reader.ReadAsync(hello.Token);
            var problem = first is not { Type: "hello", ProtocolVersion: WireMessage.Protocol, Nonce.Length: > 0 }
                ? "Нет приветствия с одноразовым ключом привязки."
                : !_pending.TryRemove(Hash(first.Nonce!), out pending)
                    ? "Ключ привязки неизвестен, уже использован или отозван."
                    : _verifyClientImage && !IsTrustedClient(pipe) ? "Клиент канала не является доверенным мостом харнеса." : null;
            if (problem is null && pending!.Session is { } session && !session.IsOpen)
                problem = "Привязка истекла вместе с ходом.";
            if (problem is null && pending!.Session is not null)
                problem = MarkConnected(pending.BindingId);
            if (problem is not null)
            {
                Reject(pending, problem);
                await WireMessage.WriteAsync(pipe, new WireMessage { Type = "error", Code = "BindingRejected", Message = problem }, gate, _stop.Token);
                return;
            }
            await ServeBoundAsync(pipe, reader, gate, pending!);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidDataException)
        {
            // A broken or slow client gets nothing; in-flight calls were cancelled by ServeBoundAsync.
        }
    }

    private async Task ServeBoundAsync(NamedPipeServerStream pipe, WireReader reader, SemaphoreSlim gate, Pending pending)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _connections[pending.BindingId] = connection;
        var calls = new ConcurrentDictionary<long, CancellationTokenSource>();
        try
        {
            var tools = pending.Tools.Select(name => ToolCatalog.Find(name)!)
                .Select(d => new WireTool(d.Name, d.Description, d.Schema)).ToList();
            await WireMessage.WriteAsync(pipe, new WireMessage { Type = "welcome", Tools = tools }, gate, connection.Token);
            while (await reader.ReadAsync(connection.Token) is { } message)
            {
                if (message is { Type: "call", Id: { } id, Name: { } name })
                {
                    var callCts = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    calls[id] = callCts;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var outcome = await CallAsync(pending.Session, message, name, callCts.Token);
                            await WireMessage.WriteAsync(pipe, new WireMessage
                            {
                                Type = "result", Id = id, Ok = outcome.Ok, ResultJson = outcome.ResultJson, ApprovalRequired = outcome.AwaitingApproval,
                            }, gate, connection.Token);
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            // The client is gone; the journal already holds whatever happened.
                        }
                        finally
                        {
                            if (calls.TryRemove(id, out var done))
                                done.Dispose();
                        }
                    });
                }
                else if (message is { Type: "cancel", Id: { } cancelId } && calls.TryGetValue(cancelId, out var cancel))
                    cancel.Cancel();
            }
        }
        finally
        {
            foreach (var c in calls.Values)
                c.Cancel();
            _connections.TryRemove(pending.BindingId, out _);
        }
    }

    private static async Task<CommandOutcome> CallAsync(ToolSession? session, WireMessage message, string name, CancellationToken ct)
    {
        if (session is null)
            return CommandOutcome.Rejected("AccessDenied", "Проверочная привязка: вызовы инструментов не исполняются.");
        var callId = message.CallId is { Length: > 0 and <= 90 } id && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            ? "mcp:" + id : "mcp:" + Guid.NewGuid().ToString("N");
        var arguments = message.Arguments is { ValueKind: JsonValueKind.Object } args ? args : JsonSerializer.SerializeToElement(new { });
        var outcome = await session.CallAsync(new AgentCommand(callId, name, arguments), ct, recordInTurnLog: true);
        if (!outcome.AwaitingApproval)
            return outcome;
        // The model must yield: Core executes the stored arguments after the decision, never a new model call.
        return outcome with
        {
            ResultJson = JsonSerializer.Serialize(new
            {
                code = "ApprovalRequired",
                approval = JsonSerializer.Deserialize<JsonElement>(outcome.ResultJson),
                instruction = "Операция ждёт решения пользователя. Не повторяй её и заверши ход ответом {\"commands\":[]}. " +
                              "Ядро само выполнит сохранённый вызов после разрешения и пришлёт результат следующим сообщением.",
            }, CommandJson.Options),
        };
    }

    private string? MarkConnected(Guid bindingId) => _store.Write(s =>
    {
        var binding = s.ToolModes.GetBinding(bindingId);
        if (binding is not { State: "Active" } || binding.ExpiresAt <= s.Now)
            return "Привязка отозвана или истекла.";
        binding.State = "Connected";
        binding.ConnectedAt = s.Now;
        s.ToolModes.UpdateBinding(binding);
        if (s.Runs.Get(binding.RunId) is { } run)
            _log.Emit(s, EventScope.Of(run), EventTypes.BridgeConnected, "Мост инструментов подключён",
                detail: EventDetail.Diagnostic, details: new { bindingId, tools = binding.Tools });
        return null;
    });

    private void Reject(Pending? pending, string problem)
    {
        try
        {
            _store.Write(s =>
            {
                var run = pending is null ? null : s.ToolModes.GetBinding(pending.BindingId) is { } b ? s.Runs.Get(b.RunId) : null;
                return _log.Emit(s, run is null ? new EventScope() : EventScope.Of(run), EventTypes.BridgeRejected,
                    "Отклонено подключение к мосту инструментов: " + problem, EventSeverity.Warning, EventDetail.Detailed);
            });
        }
        catch (StorageWriteException)
        {
            // The rejection itself does not depend on the audit record.
        }
    }

    private bool IsTrustedClient(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(Path.GetFullPath(process.MainModule?.FileName ?? ""), BridgeExecutable, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    private static string Nonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string nonce) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(nonce)));

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still open by a dying bridge is removed with the next cleanup.
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

    private sealed record BindingFile(string Pipe, string Nonce, Guid BindingId);
}

[SupportedOSPlatform("windows")]
/// <summary>A bound turn. Dispose revokes it: the nonce is forgotten, the connection closed, the file deleted.</summary>
public sealed class McpBinding(BrokerHost host, Guid id, McpLaunch launch, string folder) : IDisposable
{
    public Guid Id { get; } = id;
    public McpLaunch Launch { get; } = launch;
    /// <summary>Protected per-binding folder (outside every agent root) for the CLI's MCP configuration.</summary>
    public string Folder { get; } = folder;

    public void Dispose() => host.Revoke(Id, "ход завершён");
}
