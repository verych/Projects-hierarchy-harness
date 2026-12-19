using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Harness.Core.Model;

namespace Harness.Core.Providers;

/// <summary>
/// One HttpClient per effective route (spec 11 E4): Direct never uses a proxy, System the system proxy,
/// CustomHttpProxy its own WebProxy with credentials from the secret store. HttpClient.DefaultProxy of the
/// process is never changed; clients are reused by route and recycle connections every five minutes.
/// </summary>
public static class HttpRoutes
{
    private static readonly ConcurrentDictionary<string, HttpClient> Clients = new();

    public static HttpClient For(EffectiveNetwork network, bool followRedirects = true) =>
        Clients.GetOrAdd($"{network.Mode}|{network.ProxyUrl}|{network.NoProxy}|{followRedirects}", _ => new HttpClient(Handler(network, followRedirects))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        });

    public static SocketsHttpHandler Handler(EffectiveNetwork network, bool followRedirects)
    {
        IWebProxy? proxy = network.Mode == NetworkMode.System ? HttpClient.DefaultProxy : null;
        if (network is { Mode: NetworkMode.CustomHttpProxy, ProxyUrl: { } url })
        {
            var uri = new Uri(url);
            var web = new WebProxy(new Uri($"{uri.Scheme}://{uri.Host}:{uri.Port}"))
            {
                BypassList = (network.NoProxy ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(h => "^" + Regex.Escape(h).Replace(@"\*", ".*") + "$").ToArray(),
            };
            if (uri.UserInfo.Length > 0)
            {
                var parts = uri.UserInfo.Split(':', 2);
                web.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts.ElementAtOrDefault(1) ?? ""));
            }
            proxy = web;
        }
        return new SocketsHttpHandler
        {
            UseProxy = proxy is not null, Proxy = proxy, AllowAutoRedirect = followRedirects,
            ConnectTimeout = TimeSpan.FromSeconds(600), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
    }
}
