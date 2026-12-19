using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Network;

/// <summary>One observed step of a connection check.</summary>
public sealed record NetworkStep(string Name, bool Ok, string Detail, long Milliseconds);

/// <summary>Result of "Проверить подключение" with the diagnostic code of spec 11 section E5.</summary>
public sealed record NetworkCheck(bool Ok, string Code, string Route, IReadOnlyList<NetworkStep> Steps);

/// <summary>
/// Checks the effective route of one employee without spending model requests: proxy TCP, HTTP CONNECT to
/// the provider endpoint and TLS through the tunnel (or DNS, TCP and TLS directly). Codes: ProxyUnavailable,
/// ProxyAuthenticationRequired, ProxyTunnelFailed, ProxyTlsError, DnsFailure, ProviderUnavailable,
/// NetworkUnknown. Credentials never appear in the steps.
/// </summary>
public static class NetworkProbe
{
    public static async Task<NetworkCheck> CheckAsync(EffectiveNetwork network, string host, int port, bool tls, CancellationToken ct)
    {
        var steps = new List<NetworkStep>();
        var route = network.Mode switch
        {
            NetworkMode.CustomHttpProxy => $"через прокси {network.SafeProxy} ({network.Source})",
            NetworkMode.System => $"системные настройки ({network.Source})",
            _ => $"напрямую ({network.Source}); системный VPN/TUN может всё равно перехватывать трафик",
        };
        try
        {
            if (network is { Mode: NetworkMode.CustomHttpProxy, ProxyUrl: { } url })
                return await ViaProxyAsync(new Uri(url), host, port, tls, steps, route, ct);
            if (network.Mode == NetworkMode.System && HttpClient.DefaultProxy.GetProxy(new Uri($"https://{host}:{port}/")) is { } system
                && system.Host != host)
                return await ViaProxyAsync(system, host, port, tls, steps, route, ct);
            return await DirectAsync(host, port, tls, steps, route, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            steps.Add(new NetworkStep("Тайм-аут", false, "нет ответа за отведённое время", 0));
            return new NetworkCheck(false, "NetworkUnknown", route, steps);
        }
    }

    private static async Task<NetworkCheck> DirectAsync(string host, int port, bool tls, List<NetworkStep> steps, string route, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
            steps.Add(new NetworkStep("DNS", true, $"{host}: {string.Join(", ", addresses.Take(3).Select(a => a.ToString()))}", clock.ElapsedMilliseconds));
        }
        catch (SocketException ex)
        {
            steps.Add(new NetworkStep("DNS", false, ex.Message, clock.ElapsedMilliseconds));
            return new NetworkCheck(false, "DnsFailure", route, steps);
        }
        using var client = new TcpClient();
        if (!await Connect(client, host, port, "TCP до сервера провайдера", steps, ct))
            return new NetworkCheck(false, "ProviderUnavailable", route, steps);
        if (tls && !await Tls(client.GetStream(), host, "TLS с сервером провайдера", steps, ct))
            return new NetworkCheck(false, "ProviderUnavailable", route, steps);
        return new NetworkCheck(true, "Ok", route, steps);
    }

    private static async Task<NetworkCheck> ViaProxyAsync(Uri proxy, string host, int port, bool tls, List<NetworkStep> steps, string route, CancellationToken ct)
    {
        using var client = new TcpClient();
        if (!await Connect(client, proxy.Host, proxy.Port, "TCP до прокси", steps, ct))
            return new NetworkCheck(false, "ProxyUnavailable", route, steps);
        var stream = client.GetStream();
        var clock = Stopwatch.StartNew();
        var request = new StringBuilder($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n");
        if (proxy.UserInfo.Length > 0)
            request.Append("Proxy-Authorization: Basic ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(proxy.UserInfo)))).Append("\r\n");
        request.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), ct);
        var status = await ReadStatusAsync(stream, ct);
        if (status == 407)
        {
            steps.Add(new NetworkStep("CONNECT через прокси", false, "407: прокси требует авторизацию", clock.ElapsedMilliseconds));
            return new NetworkCheck(false, "ProxyAuthenticationRequired", route, steps);
        }
        if (status != 200)
        {
            steps.Add(new NetworkStep("CONNECT через прокси", false, status is null ? "прокси закрыл соединение" : $"ответ {status}", clock.ElapsedMilliseconds));
            return new NetworkCheck(false, "ProxyTunnelFailed", route, steps);
        }
        steps.Add(new NetworkStep("CONNECT через прокси", true, $"туннель до {host}:{port}", clock.ElapsedMilliseconds));
        if (tls && !await Tls(stream, host, "TLS через туннель", steps, ct))
            return new NetworkCheck(false, "ProxyTlsError", route, steps);
        return new NetworkCheck(true, "Ok", route, steps);
    }

    private static async Task<bool> Connect(TcpClient client, string host, int port, string name, List<NetworkStep> steps, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            steps.Add(new NetworkStep(name, true, $"{host}:{port}", clock.ElapsedMilliseconds));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            steps.Add(new NetworkStep(name, false, $"{host}:{port}: {(ex is SocketException s ? s.SocketErrorCode.ToString() : "тайм-аут")}", clock.ElapsedMilliseconds));
            return false;
        }
    }

    private static async Task<bool> Tls(Stream stream, string host, string name, List<NetworkStep> steps, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await using var ssl = new SslStream(stream, leaveInnerStreamOpen: true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // Certificate validation stays on: a TLS error is reported, never bypassed (spec 11 E8).
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);
            steps.Add(new NetworkStep(name, true, $"{ssl.SslProtocol}", clock.ElapsedMilliseconds));
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            steps.Add(new NetworkStep(name, false, ex.Message, clock.ElapsedMilliseconds));
            return false;
        }
    }

    private static async Task<int?> ReadStatusAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && header.Length < 8192)
        {
            if (await stream.ReadAsync(one, timeout.Token) == 0)
                break;
            header.Append((char)one[0]);
        }
        var parts = header.ToString().Split(' ', 3);
        return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : null;
    }

    /// <summary>Endpoint whose reachability matters for a provider; the API provider uses its configured server.</summary>
    public static (string Host, int Port, bool Tls) Endpoint(ProviderProfile profile) => profile.ProviderId switch
    {
        ProviderIds.Claude => ("api.anthropic.com", 443, true),
        ProviderIds.Codex => ("chatgpt.com", 443, true),
        _ when Uri.TryCreate(profile.Settings.GetValueOrDefault("baseUrl"), UriKind.Absolute, out var u) => (u.Host, u.Port, u.Scheme == "https"),
        _ => ("localhost", 80, false),
    };
}
