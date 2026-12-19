using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Harness.IntegrationTests;

/// <summary>
/// Controlled test endpoint for stage 07.4: raw TCP, so a test can return any status, header or a
/// stream cut in the middle. Every response is scripted by the test; nothing here is a real model server.
/// </summary>
public sealed class FakeOpenAiServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string, Stream, Task> _respond;

    public FakeOpenAiServer(Func<string, string, Stream, Task> respond)
    {
        _respond = respond;
        _listener.Start();
        _ = AcceptLoop();
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
    public List<string> Bodies { get; } = [];

    public static async Task Write(Stream s, string text) => await s.WriteAsync(Encoding.UTF8.GetBytes(text));

    public static string Sse(params string[] contentParts)
    {
        var sb = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
        foreach (var part in contentParts)
            sb.Append("data: ").Append(System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = part } } } })).Append("\n\n");
        return sb.ToString();
    }

    public const string Done =
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":5}}\n\ndata: [DONE]\n\n";

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            _ = Handle(client);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var (path, body) = await ReadRequest(stream);
            lock (Bodies)
                Bodies.Add(body);
            try
            {
                await _respond(path, body, stream);
            }
            catch (IOException)
            {
                // The client went away (cancel test): fine.
            }
        }
    }

    private static async Task<(string Path, string Body)> ReadRequest(NetworkStream stream)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
            header.Append((char)one[0]);
        var lines = header.ToString().Split("\r\n");
        var path = lines[0].Split(' ').ElementAtOrDefault(1) ?? "/";
        var length = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(l => int.Parse(l.Split(':')[1].Trim())).FirstOrDefault();
        var body = new byte[length];
        var read = 0;
        while (read < length)
            read += await stream.ReadAsync(body.AsMemory(read));
        return (path, Encoding.UTF8.GetString(body));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
