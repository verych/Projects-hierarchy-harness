using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Harness.IntegrationTests;

/// <summary>
/// Minimal local HTTP proxy for network profile tests: forwards absolute-URI HTTP requests and CONNECT
/// tunnels, or answers every request with a fixed status (407, 502). Records what went through it.
/// With an upstream HTTP proxy, CONNECT tunnels are chained through it (real providers need it from here).
/// </summary>
public sealed class TestProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly int? _fixedStatus;
    private readonly Uri? _upstream;

    public TestProxy(int? fixedStatus = null, string? upstream = null)
    {
        _fixedStatus = fixedStatus;
        _upstream = string.IsNullOrEmpty(upstream) ? null : new Uri(upstream);
        _listener.Start();
        _ = Accept();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    public List<string> Requests { get; } = [];

    private async Task Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Handle(client);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
                header.Append((char)one[0]);
            var first = header.ToString().Split("\r\n")[0];
            lock (Requests)
                Requests.Add(first);
            if (_fixedStatus is { } status)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return;
            }
            var parts = first.Split(' ');
            if (parts[0] == "CONNECT")
            {
                var target = parts[1].Split(':');
                using var upstream = new TcpClient();
                if (_upstream is { } chain)
                {
                    await upstream.ConnectAsync(chain.Host, chain.Port);
                    await upstream.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {parts[1]} HTTP/1.1\r\nHost: {parts[1]}\r\n\r\n"));
                    var reply = new StringBuilder();
                    while (!reply.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await upstream.GetStream().ReadAsync(one) == 1)
                        reply.Append((char)one[0]);
                    if (!reply.ToString().Split(' ').ElementAtOrDefault(1)?.StartsWith('2') ?? true)
                    {
                        await stream.WriteAsync("HTTP/1.1 502 Upstream refused\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                        return;
                    }
                }
                else
                    await upstream.ConnectAsync(target[0], int.Parse(target[1]));
                await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
                await Task.WhenAny(upstream.GetStream().CopyToAsync(stream), stream.CopyToAsync(upstream.GetStream()));
                return;
            }
            var uri = new Uri(parts[1]);
            using var server = new TcpClient();
            await server.ConnectAsync(uri.Host, uri.Port);
            var rewritten = header.ToString().Replace(parts[1], uri.PathAndQuery);
            var s = server.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes(rewritten));
            await Task.WhenAny(s.CopyToAsync(stream), stream.CopyToAsync(s));
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
