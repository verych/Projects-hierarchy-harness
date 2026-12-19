using System.Text.RegularExpressions;

namespace Harness.Core.Security;

/// <summary>
/// Masks secrets before anything reaches disk, push or export. Known literal secrets (API keys of
/// profiles) are registered explicitly; common token shapes are matched by pattern.
/// </summary>
public sealed partial class SecretMasker
{
    public const string Mask = "***";
    private readonly object _gate = new();
    private string[] _literals = [];

    /// <summary>Longest text a secret can span; streaming masking keeps this much as a tail.</summary>
    public int MaxSecretLength { get; private set; } = 200;

    public void Register(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < 6)
            return;
        lock (_gate)
        {
            if (_literals.Contains(secret))
                return;
            _literals = [.. _literals, secret];
            MaxSecretLength = Math.Max(MaxSecretLength, secret.Length + 16);
        }
    }

    public string Apply(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        var result = text;
        foreach (var literal in _literals)
            result = result.Replace(literal, Mask, StringComparison.Ordinal);
        result = TokenPattern().Replace(result, Mask);
        result = BearerPattern().Replace(result, m => m.Groups[1].Value + Mask);
        result = KeyValuePattern().Replace(result, m => m.Groups[1].Value + Mask);
        return result;
    }

    /// <summary>Creates a masker for one output stream where a secret may be split between chunks.</summary>
    public StreamingMasker Stream() => new(this);

    // sk-..., sk-ant-..., ghp_..., xox?-..., AIza..., JWT-like triples.
    [GeneratedRegex(@"\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|xox[abpr]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"(?i)(\bbearer\s+)[A-Za-z0-9._\-+/=]{8,}")]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)(\b(?:api[_-]?key|token|password|passwd|secret|authorization)\s*[=:]\s*[""']?)[^\s""',;]{4,}")]
    private static partial Regex KeyValuePattern();
}

/// <summary>
/// Masks a chunked stream: text is released only when it cannot be the beginning of a secret
/// continued in the next chunk. Call <see cref="Flush"/> at the end of the stream.
/// </summary>
public sealed class StreamingMasker(SecretMasker masker)
{
    private string _pending = "";

    public string Push(string chunk)
    {
        _pending += chunk;
        var keep = masker.MaxSecretLength;
        if (_pending.Length <= keep)
            return "";
        // Release up to the last whitespace before the kept tail so tokens are never cut in half.
        var cut = _pending.Length - keep;
        var boundary = _pending.LastIndexOfAny([' ', '\n', '\r', '\t'], cut);
        if (boundary <= 0)
        {
            // A single huge "word" can not be held forever: bounded buffer, mask it as a whole.
            if (_pending.Length < 64 * 1024)
                return "";
            boundary = _pending.Length - 1;
        }
        var ready = _pending[..(boundary + 1)];
        _pending = _pending[(boundary + 1)..];
        return masker.Apply(ready);
    }

    public string Flush()
    {
        var rest = masker.Apply(_pending);
        _pending = "";
        return rest;
    }
}
