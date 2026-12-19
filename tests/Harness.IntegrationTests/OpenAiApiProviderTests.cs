using System.Net;
using System.Net.Sockets;
using Harness.Core.Context;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.OpenAiApi;
using static Harness.IntegrationTests.FakeOpenAiServer;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 07.4 against a controlled endpoint. These are artificially reproduced server errors; the real
/// server smoke is a separate report.
/// </summary>
public sealed class OpenAiApiProviderTests
{
    private static ProviderTurnRequest Request(string url, ModelSettings? settings = null) => new()
    {
        AgentId = Guid.NewGuid(), RunId = Guid.NewGuid(),
        Profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Api, IsConfirmed = true,
            Settings = new() { ["baseUrl"] = url, ["model"] = "qwen-test", ["structuredMode"] = "json_schema" },
        },
        ModelId = "qwen-test", SystemPrompt = "sys", Messages = [new ProviderMessage("user", "привет")],
        ResponseSchemaJson = AgentProtocol.ResponseSchema, Settings = settings ?? new ModelSettings(),
    };

    [Fact]
    public async Task StreamingJson_IsAssembled_AndUnsupportedDefaultsAreNotSent()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, Sse("{\"comm", "ands\":[]}") + Done));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, CancellationToken.None);
        Assert.True(r.Success, r.Failure?.Evidence);
        Assert.Equal("{\"commands\":[]}", r.OutputJson);
        Assert.Equal(5, r.Usage!.OutputTokens);
        var body = server.Bodies.Single();
        Assert.Contains("\"stream\":true", body);
        Assert.Contains("json_schema", body);
        Assert.DoesNotContain("temperature", body);
        Assert.DoesNotContain("reasoning", body);
    }

    [Fact]
    public async Task ExplicitSettings_AreSent()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, Sse("{\"commands\":[]}") + Done));
        await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl, new ModelSettings { Temperature = 0.2, MaxOutputTokens = 300 }), null, CancellationToken.None);
        Assert.Contains("\"temperature\":0.2", server.Bodies.Single());
        Assert.Contains("\"max_tokens\":300", server.Bodies.Single());
    }

    [Fact]
    public async Task Status429WithoutRetryAfter_IsRateLimitedWithoutGuess()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, "HTTP/1.1 429 Too Many Requests\r\nContent-Length: 4\r\nConnection: close\r\n\r\nbusy"));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, CancellationToken.None);
        Assert.Equal(FailureKind.RateLimited, r.Failure!.Kind);
        Assert.Null(r.Failure.RetryAfter);
    }

    [Fact]
    public async Task Status429WithRetryAfter_KeepsRealTime()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 120\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, CancellationToken.None);
        Assert.NotNull(r.Failure!.RetryAfter);
        Assert.InRange(r.Failure.RetryAfter!.Value, DateTime.UtcNow.AddSeconds(100), DateTime.UtcNow.AddSeconds(130));
    }

    [Fact]
    public async Task Unauthorized_IsAuthRequired()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, CancellationToken.None);
        Assert.Equal(FailureKind.AuthRequired, r.Failure!.Kind);
    }

    [Fact]
    public async Task CutStream_IsNeverExecuted()
    {
        using var server = new FakeOpenAiServer((_, _, s) => Write(s, Sse("{\"commands\":[{\"commandId\":\"1\",\"operation\":\"SubmitRep")));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, CancellationToken.None);
        Assert.False(r.Success);
        Assert.Null(r.OutputJson);
    }

    [Fact]
    public async Task InvalidJson_AndLengthStop_AreRejected()
    {
        using var bad = new FakeOpenAiServer((_, _, s) => Write(s, Sse("not json at all") + Done));
        Assert.Equal(FailureKind.ProviderError, (await new OpenAiApiProvider().RunTurnAsync(Request(bad.BaseUrl), null, CancellationToken.None)).Failure!.Kind);
        using var cut = new FakeOpenAiServer((_, _, s) => Write(s, Sse("{\"commands\":[]}") +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"));
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(cut.BaseUrl), null, CancellationToken.None);
        Assert.Contains("лимиту длины", r.Failure!.Evidence);
    }

    [Fact]
    public async Task ServerDown_IsNetworkUnavailable_ForThatEndpoint()
    {
        var port = FreePort();
        var r = await new OpenAiApiProvider().RunTurnAsync(Request($"http://127.0.0.1:{port}/v1"), null, CancellationToken.None);
        Assert.Equal(FailureKind.NetworkUnavailable, r.Failure!.Kind);
        Assert.Contains("Локальный", r.Failure.Evidence);
        Assert.DoesNotContain("VPN", r.Failure.Evidence);
    }

    [Fact]
    public async Task Cancel_StopsWaiting()
    {
        using var server = new FakeOpenAiServer(async (_, _, s) =>
        {
            await Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n\r\n");
            await Task.Delay(30_000);
        });
        using var cts = new CancellationTokenSource(500);
        var r = await new OpenAiApiProvider().RunTurnAsync(Request(server.BaseUrl), null, cts.Token);
        Assert.False(r.Success);
        Assert.Contains("сервер мог продолжить", r.Failure!.Evidence);
    }

    [Fact]
    public async Task NoHeadersWithinConnectTimeout_IsReportedAsFirstResponseTimeout()
    {
        using var server = new FakeOpenAiServer(async (_, _, _) => await Task.Delay(10_000));
        var request = Request(server.BaseUrl);
        request.Profile.Settings["connectTimeoutSeconds"] = "1";
        var r = await new OpenAiApiProvider().RunTurnAsync(request, null, CancellationToken.None);
        Assert.Equal(FailureKind.ExecutionTimeout, r.Failure!.Kind);
        Assert.Contains("первого ответа", r.Failure.Evidence);
    }

    [Fact]
    public async Task SlowStreamAfterHeaders_IsNotCutByConnectTimeout()
    {
        using var server = new FakeOpenAiServer(async (_, _, s) =>
        {
            await Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
            await Task.Delay(1_500);
            await Write(s, Sse("{\"commands\":[]}") + Done);
        });
        var request = Request(server.BaseUrl);
        request.Profile.Settings["connectTimeoutSeconds"] = "1";
        var r = await new OpenAiApiProvider().RunTurnAsync(request, null, CancellationToken.None);
        Assert.True(r.Success, r.Failure?.Evidence);
    }

    [Fact]
    public async Task Check_DiscoversModels_AndReportsMissingModel()
    {
        using var server = new FakeOpenAiServer((path, _, s) => Write(s,
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n{\"data\":[{\"id\":\"qwen-other\"}]}"));
        var check = await new OpenAiApiProvider().CheckAsync(Request(server.BaseUrl).Profile, CancellationToken.None);
        Assert.False(check.Ok);
        Assert.Contains("qwen-other", check.Message);
        Assert.Equal("qwen-other", Assert.Single(check.Capabilities!.Models).Id);
        Assert.Empty(check.Capabilities.Models[0].ReasoningEfforts);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
