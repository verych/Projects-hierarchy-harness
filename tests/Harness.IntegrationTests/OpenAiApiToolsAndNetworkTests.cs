using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Network;
using Harness.Providers.Process;
using Harness.Providers.OpenAiApi;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 23: API (OpenAI-compatible HTTP) function calls go straight to Core through the turn's session, with the original
/// tool_call_id, bounded rounds and no execution of a cut stream. Plan 26: per-employee routes, no
/// environment leaks, proxy failures classified, a proxy change never touches tool rights.
/// </summary>
public sealed class OpenAiApiToolsAndNetworkTests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);
    private readonly string _work;

    public OpenAiApiToolsAndNetworkTests()
    {
        _work = Path.Combine(_bed.Root, "work");
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, "notes.txt"), "API-SECRET-NOTE");
    }

    public void Dispose() => _bed.Dispose();

    private static string ToolCallSse(params (string Id, string Name, string Args)[] calls)
    {
        var sb = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
        for (var i = 0; i < calls.Length; i++)
        {
            var (id, name, args) = calls[i];
            // Arguments arrive split across deltas, as real servers send them.
            sb.Append("data: ").Append(JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] {
                new { index = i, id, function = new { name, arguments = args[..(args.Length / 2)] } } } } } } })).Append("\n\n");
            sb.Append("data: ").Append(JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] {
                new { index = i, function = new { arguments = args[(args.Length / 2)..] } } } } } } })).Append("\n\n");
        }
        sb.Append("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n");
        return sb.ToString();
    }

    private (OpenAiApiProvider Provider, ProviderProfile Profile, FakeOpenAiServer Server) Api(Func<int, string, string> respond)
    {
        var count = 0;
        var server = new FakeOpenAiServer(async (_, body, stream) => await FakeOpenAiServer.Write(stream, respond(Interlocked.Increment(ref count), body)));
        var profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Api, Name = "api", IsConfirmed = true,
            Settings = new() { ["baseUrl"] = server.BaseUrl, ["model"] = "qwen3", ["toolTransport"] = "http" },
        };
        return (new OpenAiApiProvider(), profile, server);
    }

    private ProviderTurnRequest Request(ProviderProfile profile, Core.Tools.ToolSession session) => new()
    {
        AgentId = session.RunId, RunId = session.RunId, Profile = profile, ModelId = "qwen3", SystemPrompt = "test",
        Messages = [new ProviderMessage("user", "прочитай заметку")], ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema,
        Tools = session, ToolTransport = "http", Timeout = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task FunctionCall_IsExecutedByCore_AndResultReturnedWithToolCallId()
    {
        var path = JsonSerializer.Serialize(new { path = Path.Combine(_work, "notes.txt") });
        var (api, profile, server) = Api((n, body) => n == 1
            ? ToolCallSse(("call_abc", "fs_read", path))
            : FakeOpenAiServer.Sse("{\"commands\":[],\"note\":\"прочитал\"}") + FakeOpenAiServer.Done);
        using var _ = server;
        var (ctx, session) = Start(Access.Allow, Access.Deny);
        var result = await api.RunTurnAsync(Request(profile, session), null, CancellationToken.None);
        Assert.True(result.Success, result.Failure?.Evidence);
        var second = JsonDocument.Parse(server.Bodies[1]).RootElement;
        Assert.Contains("\"tools\"", server.Bodies[0]);
        var toolMessage = second.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("tool", toolMessage.GetProperty("role").GetString());
        Assert.Equal("call_abc", toolMessage.GetProperty("tool_call_id").GetString());
        Assert.Contains("API-SECRET-NOTE", toolMessage.GetProperty("content").GetString());
        var invocation = Assert.Single(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
        Assert.Equal($"api:{ctx.Run.Id:N}:call_abc", invocation.CommandId);
        Assert.Single(session.TurnLog);
    }

    [Fact]
    public async Task CutStreamMidCall_IsNeverExecuted()
    {
        var (api, profile, server) = Api((_, _) =>
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"fs_read\",\"arguments\":\"{\\\"pa\"}}]}}]}\n\n");
        using var _ = server;
        var (ctx, session) = Start(Access.Allow, Access.Deny);
        var result = await api.RunTurnAsync(Request(profile, session), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
    }

    [Fact]
    public async Task AskInsideTurn_EndsTurn_OtherCallsOfTheResponseAreNotRun()
    {
        var version = Core.Tools.Files.FileVersion.Of(Encoding.UTF8.GetBytes("API-SECRET-NOTE"));
        var write = JsonSerializer.Serialize(new { path = Path.Combine(_work, "notes.txt"), content = "new", expectedVersion = version });
        var read = JsonSerializer.Serialize(new { path = Path.Combine(_work, "notes.txt") });
        var (api, profile, server) = Api((_, _) => ToolCallSse(("w1", "fs_write", write), ("r1", "fs_read", read)));
        using var _ = server;
        var (ctx, session) = Start(Access.Allow, Access.Ask);
        var result = await api.RunTurnAsync(Request(profile, session), null, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Single(server.Bodies); // no further model round while the approval waits
        Assert.Equal("API-SECRET-NOTE", File.ReadAllText(Path.Combine(_work, "notes.txt")));
        Assert.Single(_bed.Runtime.Approvals.Pending());
        Assert.Single(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
    }

    [Fact]
    public async Task EndlessToolCalls_StopAtRoundLimit()
    {
        var read = JsonSerializer.Serialize(new { path = Path.Combine(_work, "notes.txt") });
        var (api, profile, server) = Api((n, _) => ToolCallSse(($"r{n}", "fs_read", read)));
        using var _ = server;
        var (_, session) = Start(Access.Allow, Access.Deny);
        var result = await api.RunTurnAsync(Request(profile, session), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(FailureKind.ToolFailure, result.Failure!.Kind);
        Assert.Equal(OpenAiApiProvider.MaxToolRounds + 1, server.Bodies.Count);
    }

    [Fact]
    public async Task TwoEmployees_UseTheirOwnRoutes_Concurrently()
    {
        using var proxy = new TestProxy();
        var (api, profile, server) = Api((_, _) => FakeOpenAiServer.Sse("{\"commands\":[]}") + FakeOpenAiServer.Done);
        using var _ = server;
        var (_, session) = Start(Access.Allow, Access.Deny);
        var viaProxy = Request(profile, session) with
        {
            Network = new EffectiveNetwork(NetworkMode.CustomHttpProxy, "сотрудник") { ProxyUrl = proxy.Url, NoProxy = "example.invalid" },
        };
        var direct = Request(profile, session) with { Network = EffectiveNetwork.Direct };
        var results = await Task.WhenAll(api.RunTurnAsync(viaProxy, null, CancellationToken.None), api.RunTurnAsync(direct, null, CancellationToken.None));
        Assert.All(results, r => Assert.True(r.Success, r.Failure?.Evidence));
        Assert.Single(proxy.Requests, r => r.Contains("/v1/chat/completions"));
        Assert.Equal(2, server.Bodies.Count);
    }

    /// <summary>Plan 26.5: a provider rate limit behind a working proxy stays RateLimited with Retry-After, not a proxy or network failure.</summary>
    [Fact]
    public async Task RateLimitBehindWorkingProxy_IsRateLimited_NotANetworkFailure()
    {
        using var proxy = new TestProxy();
        var (api, profile, server) = Api((_, _) =>
            "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 30\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
        using var _ = server;
        var (_, session) = Start(Access.Allow, Access.Deny);
        var result = await api.RunTurnAsync(Request(profile, session) with
        {
            Network = new EffectiveNetwork(NetworkMode.CustomHttpProxy, "сотрудник") { ProxyUrl = proxy.Url, NoProxy = "example.invalid" },
        }, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(FailureKind.RateLimited, result.Failure!.Kind);
        Assert.NotNull(result.Failure.RetryAfter);
        Assert.Single(proxy.Requests, r => r.Contains("/v1/chat/completions"));
    }

    [Fact]
    public void CliEnvironment_PerMode_NoLeakFromHost()
    {
        Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://host-proxy:1");
        try
        {
            var tmp = Path.Combine(_bed.Root, "env");
            var direct = CliEnvironment.Build(tmp, EffectiveNetwork.Direct);
            Assert.DoesNotContain(direct.Keys, k => k.Contains("PROXY", StringComparison.OrdinalIgnoreCase));
            var custom = CliEnvironment.Build(tmp, new EffectiveNetwork(NetworkMode.CustomHttpProxy, "сотрудник") { ProxyUrl = "http://127.0.0.1:10809", NoProxy = "localhost" });
            Assert.Equal("http://127.0.0.1:10809", custom["https_proxy"]); // one case-insensitive name per variable
            Assert.Equal("localhost", custom["NO_PROXY"]);
            var system = CliEnvironment.Build(tmp, new EffectiveNetwork(NetworkMode.System, "приложение"));
            Assert.Equal("http://host-proxy:1", system["HTTPS_PROXY"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", null);
        }
        Assert.Throws<Core.HarnessException>(() => NetworkProfiles.Validate(new NetworkSettings { Mode = NetworkMode.CustomHttpProxy, ProxyUrl = "socks5://127.0.0.1:10808" }));
        Assert.Throws<Core.HarnessException>(() => NetworkProfiles.Validate(new NetworkSettings { Mode = NetworkMode.CustomHttpProxy, ProxyUrl = "http://user:pw@127.0.0.1:1" }));
    }

    [Fact]
    public async Task ProbeClassifies407_502_AndRefusedProxy()
    {
        using var auth = new TestProxy(407);
        using var bad = new TestProxy(502);
        var check407 = await NetworkProbe.CheckAsync(Custom(auth.Url), "api.anthropic.com", 443, true, CancellationToken.None);
        Assert.Equal("ProxyAuthenticationRequired", check407.Code);
        Assert.Equal("ProxyTunnelFailed", (await NetworkProbe.CheckAsync(Custom(bad.Url), "api.anthropic.com", 443, true, CancellationToken.None)).Code);
        Assert.Equal("ProxyUnavailable", (await NetworkProbe.CheckAsync(Custom("http://127.0.0.1:1"), "api.anthropic.com", 443, true, CancellationToken.None)).Code);
    }

    [Fact]
    public void Resolution_EmployeeThenProfileThenApp_AndSnapshotPerRun()
    {
        var profile = new ProviderProfile { Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Settings = new() { ["proxy"] = "http://127.0.0.1:2080" } };
        var app = new NetworkSettings { Mode = NetworkMode.Direct };
        Assert.Equal(("профиль подключения", NetworkMode.CustomHttpProxy), Pair(NetworkProfiles.Resolve(new(), profile, app, null)));
        Assert.Equal(("сотрудник", NetworkMode.Direct), Pair(NetworkProfiles.Resolve(new() { Mode = NetworkMode.Direct }, profile, app, null)));
        Assert.Equal(("приложение", NetworkMode.Direct), Pair(NetworkProfiles.Resolve(new(), new ProviderProfile(), app, null)));

        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s => { NetworkProfiles.SetForAgent(s, agents["Root"].Id, new() { Mode = NetworkMode.System }); return 0; });
        var ctx = _bed.ActAs(agents["Root"], _bed.StartTask(team));
        _bed.Store.Write(s => { NetworkProfiles.SetForAgent(s, agents["Root"].Id, new() { Mode = NetworkMode.Direct }); return 0; });
        var snapshot = Core.Context.AgentSnapshot.Parse(_bed.Store.Read(s => s.Runs.Get(ctx.Run.Id))!.ConfigSnapshotJson);
        Assert.Equal(NetworkMode.System, snapshot.Network.Mode); // the active run keeps its own route
    }

    private static (string, NetworkMode) Pair(EffectiveNetwork n) => (n.Source, n.Mode);

    private static EffectiveNetwork Custom(string url) => new(NetworkMode.CustomHttpProxy, "тест") { ProxyUrl = url, SafeProxy = url };

    private (Core.Commands.RunContext, Core.Tools.ToolSession) Start(Access read, Access write)
    {
        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = agents["Root"].Id, Version = 1, Folders = [new FolderRule(_work, read, write, Access.Deny)] });
            return 0;
        });
        var ctx = _bed.ActAs(agents["Root"], _bed.StartTask(team));
        return (ctx, _bed.Runtime.Tools.OpenSession(ctx.Run.Id, TimeSpan.FromMinutes(5)));
    }
}
