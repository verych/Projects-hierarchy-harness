using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Tools;
using Harness.Core.Tools.Bridge;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 16: the real Harness.ToolBroker.exe as an MCP stdio server, bound to one run over the named pipe.
/// Identity comes from the authenticated binding only; revoked, expired, reused or forged bindings get nothing.
/// </summary>
public sealed class McpBridgeTests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true, bridge: true);
    private readonly string _work;

    public McpBridgeTests()
    {
        _work = Path.Combine(_bed.Root, "work");
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "bridge content");
    }

    public void Dispose() => _bed.Dispose();

    [Fact]
    public async Task Bridge_ListsOnlyBoundTools_AndExecutesThroughCore()
    {
        var (ctx, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        await using var client = await Connect(binding);

        var tools = await client.ListToolsAsync();
        Assert.Equal(["fs_list", "fs_read", "fs_search", "fs_stat"], tools.Select(t => t.Name).Order());
        var read = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "readme.txt" });
        Assert.NotEqual(true, read.IsError);
        Assert.Contains("bridge content", Text(read));

        var invocation = Assert.Single(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
        Assert.StartsWith("mcp:", invocation.CommandId);
        Assert.Equal(ToolInvocationState.Completed, invocation.State);
        Assert.Single(session.TurnLog);
        var audit = Assert.Single(_bed.Store.Read(s => s.ToolModes.ListBindings(ctx.Run.Id)));
        Assert.Equal("Connected", audit.State);
    }

    [Fact]
    public async Task ForgedIdentityInArguments_IsRejectedBySchema()
    {
        var (ctx, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        await using var client = await Connect(binding);
        var forged = await client.CallToolAsync("fs_read", new Dictionary<string, object?>
        {
            ["path"] = "readme.txt", ["agentId"] = Guid.NewGuid().ToString(), ["runId"] = Guid.NewGuid().ToString(),
        });
        Assert.True(forged.IsError);
        Assert.Contains("неизвестное поле", Text(forged));
        Assert.DoesNotContain("bridge content", Text(forged));
        Assert.Empty(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
    }

    [Fact]
    public async Task ToolOutsideBinding_IsUnavailable()
    {
        var (_, session) = Start(Access.Allow, Access.Ask);
        // The session may write, but the binding exposes only the v1 tools; legacy JSON names are never listed.
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        await using var client = await Connect(binding);
        Assert.DoesNotContain((await client.ListToolsAsync()).Select(t => t.Name), n => n is "WriteFile" or "ReadFile" or "ListFiles");
        await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await client.CallToolAsync("git_status", new Dictionary<string, object?> { ["repo"] = _work }));
    }

    [Fact]
    public async Task RevokedBinding_BridgeRefusesToStart_AndConnectedBridgeLosesAccess()
    {
        var (_, session) = Start(Access.Allow, Access.Deny);
        var revoked = _bed.Runtime.Bridge!.Bind(session, null);
        var launch = revoked.Launch;
        revoked.Dispose();
        Assert.False(File.Exists(launch.Args[2]));
        var (code, _) = await RunBridge(launch, "");
        Assert.Equal(2, code);

        var live = _bed.Runtime.Bridge.Bind(session, null);
        await using var client = await Connect(live);
        Assert.NotEqual(true, (await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "readme.txt" })).IsError);
        live.Dispose();
        var late = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "readme.txt" });
        Assert.True(late.IsError);
        Assert.Contains("OutcomeUnknown", Text(late)); // the bridge never claims what Core did
        Assert.Equal("Revoked", _bed.Store.Read(s => s.ToolModes.GetBinding(live.Id))!.State);
    }

    [Fact]
    public async Task ReusedNonce_IsRejected()
    {
        var (_, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        var copy = Path.Combine(_bed.Root, "stolen-binding.json");
        File.Copy(binding.Launch.Args[2], copy);
        await using var client = await Connect(binding);
        var (code, stderr) = await RunBridge(binding.Launch with { Args = ["mcp-stdio", "--binding-file", copy] }, "");
        Assert.Equal(2, code);
        Assert.Contains("отклонило", stderr);
    }

    [Fact]
    public async Task ExpiredSession_IsRejectedAtConnect()
    {
        var (ctx, _) = Start(Access.Allow, Access.Deny);
        var shortSession = _bed.Runtime.Tools.OpenSession(ctx.Run.Id, TimeSpan.FromMilliseconds(400));
        using var binding = _bed.Runtime.Bridge!.Bind(shortSession, null);
        await Task.Delay(600);
        var (code, _) = await RunBridge(binding.Launch, "");
        Assert.Equal(2, code);
    }

    [Fact]
    public async Task PipeClientWithoutValidNonce_GetsNoTools()
    {
        Start(Access.Allow, Access.Deny);
        await using var pipe = new NamedPipeClientStream(".", _bed.Runtime.Bridge!.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var gate = new SemaphoreSlim(1, 1);
        await WireMessage.WriteAsync(pipe, new WireMessage { Type = "hello", ProtocolVersion = WireMessage.Protocol, Nonce = "guess" }, gate, default);
        var reply = await new WireReader(pipe).ReadAsync(default);
        Assert.Equal("error", reply!.Type);
        Assert.Null(reply.Tools);
    }

    [Fact]
    public async Task StolenNonce_FromAnotherProcessImage_IsRejected()
    {
        var (ctx, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        var file = JsonDocument.Parse(File.ReadAllText(binding.Launch.Args[2])).RootElement;
        await using var pipe = new NamedPipeClientStream(".", file.GetProperty("pipe").GetString()!, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        await WireMessage.WriteAsync(pipe, new WireMessage
        {
            Type = "hello", ProtocolVersion = WireMessage.Protocol, Nonce = file.GetProperty("nonce").GetString(),
        }, new SemaphoreSlim(1, 1), default);
        var reply = await new WireReader(pipe).ReadAsync(default);
        Assert.Equal("error", reply!.Type);
        Assert.Contains(_bed.Events(Core.Model.EventTypes.BridgeRejected), e => e.RunId == ctx.Run.Id);
    }

    [Fact]
    public async Task SameToolUseId_ReplaysResult_ChangedArgumentsConflict()
    {
        var (_, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        await using var client = await Connect(binding);
        var meta = new RequestOptions { Meta = new System.Text.Json.Nodes.JsonObject { ["claudecode/toolUseId"] = "toolu_01ABC" } };
        var first = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "readme.txt" }, options: meta);
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "changed later");
        var again = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "readme.txt" }, options: meta);
        Assert.Equal(Text(first), Text(again).Replace("\"replayed\":true", "\"replayed\":false"));
        var changed = await client.CallToolAsync("fs_list", new Dictionary<string, object?> { ["path"] = "." }, options: meta);
        Assert.True(changed.IsError);
    }

    [Fact]
    public async Task StdoutCarriesOnlyProtocol_AndDiscoverFallsBackToInitialize()
    {
        var (_, session) = Start(Access.Allow, Access.Deny);
        using var binding = _bed.Runtime.Bridge!.Bind(session, null);
        const string script =
            """
            {"jsonrpc":"2.0","id":0,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
            {"jsonrpc":"2.0","id":3,"method":"bogus/method","params":{}}
            {"jsonrpc":"2.0","method":"notifications/bogus"}
            """;
        var (_, stdout) = await RunBridge(binding.Launch, script + "\n", readStdout: true);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, l => Assert.Equal("2.0", JsonDocument.Parse(l).RootElement.GetProperty("jsonrpc").GetString()));
        var byId = lines.Select(l => JsonDocument.Parse(l).RootElement).ToDictionary(e => e.GetProperty("id").GetInt32());
        Assert.Equal(4, byId.Count); // nothing is sent for notifications
        Assert.True(byId[0].TryGetProperty("error", out _));
        Assert.Equal("2025-11-25", byId[1].GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal(4, byId[2].GetProperty("result").GetProperty("tools").GetArrayLength());
        Assert.Equal(-32601, byId[3].GetProperty("error").GetProperty("code").GetInt32());
    }

    private (Core.Commands.RunContext Context, ToolSession Session) Start(Access read, Access write)
    {
        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = agents["Root"].Id, Version = 1, Folders = [new FolderRule(_work, read, write, Access.Deny)],
            });
            return 0;
        });
        var ctx = _bed.ActAs(agents["Root"], _bed.StartTask(team));
        return (ctx, _bed.Runtime.Tools.OpenSession(ctx.Run.Id, TimeSpan.FromMinutes(5)));
    }

    private static async Task<McpClient> Connect(McpBinding binding) =>
        await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = binding.Launch.Command, Arguments = binding.Launch.Args.ToList(), Name = "harness",
        }));

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private static async Task<(int Code, string Output)> RunBridge(McpLaunch launch, string stdin, bool readStdout = false)
    {
        var psi = new ProcessStartInfo(launch.Command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in launch.Args)
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stdin);
        if (readStdout)
            await Task.Delay(1500); // let the server answer before stdin closes
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, readStdout ? await stdout : await stderr);
    }
}
