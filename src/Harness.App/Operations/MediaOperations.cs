using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Providers;

namespace Harness.App.Operations;

/// <summary>
/// Illustrations of reports for the user. The page itself never loads anything from outside (CSP img-src 'self' data:):
/// the host fetches an image by a direct https link through the application's network route, or takes an SVG artifact,
/// and returns it as a data URL. Only image types, at most 8 MB, no local or private network addresses.
/// </summary>
public sealed class MediaOperations(HarnessRuntime rt)
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/gif", "image/webp", "image/svg+xml"];
    private readonly ConcurrentDictionary<string, string> _cache = new();

    public void Register(BridgeDispatcher d) => d.Register("media.image", async (p, ct) =>
    {
        var source = p.Str("source", 2000).Trim();
        p.NoOtherFields();
        if (_cache.TryGetValue(source, out var cached))
            return new { dataUrl = cached };
        var dataUrl = source.StartsWith("artifact:", StringComparison.OrdinalIgnoreCase) ? FromArtifact(source[9..]) : await FromWebAsync(source, ct);
        if (_cache.Count < 200)
            _cache[source] = dataUrl;
        return (object?)new { dataUrl };
    });

    private string FromArtifact(string id)
    {
        if (!Guid.TryParse(id.Trim(), out var artifactId))
            throw HarnessException.Invalid("artifact: ожидается идентификатор артефакта.");
        var content = rt.Store.Read(s => s.Tools.GetArtifact(artifactId))?.Content ?? throw HarnessException.NotFound("Артефакт");
        var text = content.Trim();
        if (text.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return text;
        // An SVG goes to an <img>: scripts and external loads inside it are not executed in that context.
        if (text.Contains("<svg", StringComparison.OrdinalIgnoreCase))
            return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        throw HarnessException.Invalid("Артефакт не является изображением (ожидается SVG или data:image).");
    }

    private async Task<string> FromWebAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw HarnessException.Invalid("Изображение: нужна прямая ссылка http(s) или artifact:<id>.");
        // A Cyrillic domain goes over the wire in its punycode form: HTTP headers carry ASCII only.
        if (uri.Host != uri.IdnHost)
            uri = new UriBuilder(uri) { Host = uri.IdnHost }.Uri;
        if (await IsLocalAsync(uri.Host))
            throw HarnessException.Denied("Изображения с локальных и внутренних адресов не загружаются.");
        var network = rt.Store.Read(s => NetworkProfiles.Resolve(new Core.Model.NetworkSettings(), null, NetworkProfiles.ForApp(s), rt.Secrets));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        // Wikimedia answers 429 to clients without a project link in the User-Agent (its UA policy).
        request.Headers.UserAgent.ParseAdd("HierarchyHarness/0.4 (https://github.com/verych/Projects-hierarchy-harness)");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage sent;
        try
        {
            sent = await HttpRoutes.For(network).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (HttpRequestException ex)
        {
            throw HarnessException.Invalid("Изображение не загрузилось: адрес недоступен (" + ex.Message + ").");
        }
        using var response = sent;
        if (!response.IsSuccessStatusCode)
            throw HarnessException.Invalid($"Изображение не загрузилось: HTTP {(int)response.StatusCode}.");
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        if (!ImageTypes.Contains(type))
            throw HarnessException.Invalid($"По ссылке не изображение ({(type.Length == 0 ? "тип не указан" : type)}): нужна прямая ссылка на файл картинки.");
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw HarnessException.Invalid("Изображение больше 8 МБ.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
                throw HarnessException.Invalid("Изображение больше 8 МБ.");
            buffer.Write(chunk, 0, read);
        }
        return $"data:{type};base64,{Convert.ToBase64String(buffer.ToArray())}";
    }

    private static async Task<bool> IsLocalAsync(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host);
        }
        catch (SocketException)
        {
            return false; // unresolved here: the route (proxy) resolves it; nothing local is known
        }
        return addresses.Any(a => IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || IsPrivateV4(a));
    }

    private static bool IsPrivateV4(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] == 127;
    }
}
