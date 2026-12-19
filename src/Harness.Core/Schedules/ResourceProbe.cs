using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Schedules;

/// <summary>Outcome of one check: state, short evidence and the network error class when the probe itself failed.</summary>
public sealed record ProbeResult(ResourceState State, string Evidence);

/// <summary>
/// HTTP(S) GET/HEAD or TCP check without any LLM (spec 11 D5). Bounded time and body, redirects are not
/// followed blindly: each hop is checked against the allowed hosts again. A refused connection means the
/// resource is down (Unavailable); DNS, proxy and timeout problems are ProbeError, never a false "down".
/// </summary>
public static class ResourceProbe
{
    private const int MaxRedirects = 3;
    private const int MaxBodyBytes = 64 * 1024;

    public static async Task<ProbeResult> RunAsync(ProbeDefinition probe, EffectiveNetwork network, Func<string, int, bool> allowed,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(probe.TimeoutSeconds, 1, 60)));
        try
        {
            if (probe.Type == "tcp" && !allowed(probe.Host!, probe.Port!.Value))
                return new ProbeResult(ResourceState.ProbeError, "адрес не входит в разрешённые для проверок");
            return probe.Type == "tcp" ? await TcpAsync(probe, timeout.Token) : await HttpAsync(probe, network, allowed, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(ResourceState.ProbeError, "тайм-аут проверки");
        }
    }

    private static async Task<ProbeResult> TcpAsync(ProbeDefinition probe, CancellationToken ct)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(probe.Host!, probe.Port!.Value, ct);
            return new ProbeResult(ResourceState.Available, $"TCP {probe.Host}:{probe.Port} принимает соединения");
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused)
        {
            return new ProbeResult(ResourceState.Unavailable, $"TCP {probe.Host}:{probe.Port}: соединение отклонено");
        }
        catch (SocketException ex)
        {
            return new ProbeResult(ResourceState.ProbeError, $"TCP {probe.Host}:{probe.Port}: {ex.SocketErrorCode}");
        }
    }

    private static async Task<ProbeResult> HttpAsync(ProbeDefinition probe, EffectiveNetwork network, Func<string, int, bool> allowed, CancellationToken ct)
    {
        var http = HttpRoutes.For(network, followRedirects: false);
        var url = new Uri(probe.Url!);
        for (var hop = 0; ; hop++)
        {
            if (!allowed(url.Host, url.Port))
                return new ProbeResult(ResourceState.ProbeError, $"адрес {url.Host}:{url.Port} не входит в разрешённые для проверок");
            using var request = new HttpRequestMessage(probe.Method == "HEAD" ? HttpMethod.Head : HttpMethod.Get, url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("HierarchyHarness-Watch", "1"));
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                && network.Mode != NetworkMode.CustomHttpProxy)
            {
                return new ProbeResult(ResourceState.Unavailable, $"{url.Host}: соединение отклонено");
            }
            catch (HttpRequestException ex)
            {
                return new ProbeResult(ResourceState.ProbeError, $"{url.Host}: {ex.HttpRequestError} {(int?)ex.StatusCode}".Trim());
            }
            using (response)
            {
                var code = (int)response.StatusCode;
                if (code is >= 300 and < 400 && response.Headers.Location is { } location && hop < MaxRedirects)
                {
                    url = location.IsAbsoluteUri ? location : new Uri(url, location);
                    continue;
                }
                if (code == 407)
                    return new ProbeResult(ResourceState.ProbeError, "прокси требует авторизацию (407)");
                await DrainAsync(response, ct);
                var ok = probe.ExpectedStatus.EndsWith("xx", StringComparison.Ordinal)
                    ? code / 100 == probe.ExpectedStatus[0] - '0'
                    : code.ToString() == probe.ExpectedStatus;
                return new ProbeResult(ok ? ResourceState.Available : ResourceState.Unavailable, $"HTTP {code} {url.Host}{url.AbsolutePath}");
            }
        }
    }

    private static async Task DrainAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[8192];
        var total = 0;
        int n;
        while (total < MaxBodyBytes && (n = await body.ReadAsync(buffer, ct)) > 0)
            total += n;
    }

    /// <summary>Host allowlist of the user ("example.org", "*.local", "192.168.1.10:8080").</summary>
    public static bool Matches(IEnumerable<string> allowlist, string host, int port) => allowlist.Any(entry =>
    {
        var parts = entry.Trim().Split(':');
        var name = parts[0];
        if (parts.Length > 1 && int.TryParse(parts[1], out var p) && p != port)
            return false;
        return name.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(name[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, host, StringComparison.OrdinalIgnoreCase);
    });
}
