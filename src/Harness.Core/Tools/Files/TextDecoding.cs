using System.Text;

namespace Harness.Core.Tools.Files;

/// <summary>Decoded range of a file. Offsets are bytes; a cut multi-byte character is left for the next range.</summary>
public sealed record DecodedText(string Text, string Encoding, int UsedBytes, int SkippedLeadingBytes);

/// <summary>
/// Text detection for fs_read/fs_search: BOM first, then strict UTF-8, then (for auto) Windows-1251 as the
/// common legacy code page of Russian projects. A NUL byte without a UTF-16 BOM means binary.
/// </summary>
public static class TextDecoding
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static TextDecoding() => System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Detects the file encoding from its first bytes (BOM or content).</summary>
    public static string Detect(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            return "utf-8";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return "utf-16le";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return "utf-16be";
        if (head.Contains((byte)0))
            return "binary";
        return IsUtf8(head) ? "utf-8" : "windows-1251";
    }

    public static int BomLength(string encoding, ReadOnlySpan<byte> head) => encoding switch
    {
        "utf-8" when head.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) => 3,
        "utf-16le" when head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) => 2,
        "utf-16be" when head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) => 2,
        _ => 0,
    };

    /// <summary>Decodes a byte range. Leading continuation bytes of a split character are skipped and reported.</summary>
    public static DecodedText Decode(ReadOnlySpan<byte> bytes, string encoding, bool atEnd)
    {
        switch (encoding)
        {
            case "utf-8":
                var skip = 0;
                while (skip < Math.Min(3, bytes.Length) && (bytes[skip] & 0xC0) == 0x80)
                    skip++;
                var span = bytes[skip..];
                var used = atEnd ? span.Length : CompleteUtf8Length(span);
                try
                {
                    return new DecodedText(StrictUtf8.GetString(span[..used]), encoding, skip + used, skip);
                }
                catch (DecoderFallbackException)
                {
                    throw HarnessException.Invalid("Файл не является корректным UTF-8. Укажите encoding явно (windows-1251, latin1).");
                }
            case "utf-16le" or "utf-16be":
                var even = bytes.Length & ~1;
                var codec = encoding == "utf-16le" ? System.Text.Encoding.Unicode : System.Text.Encoding.BigEndianUnicode;
                var text = codec.GetString(bytes[..even]);
                if (!atEnd && text.Length > 0 && char.IsHighSurrogate(text[^1]))
                {
                    text = text[..^1];
                    even -= 2;
                }
                return new DecodedText(text, encoding, even, 0);
            case "windows-1251":
                return new DecodedText(System.Text.Encoding.GetEncoding(1251).GetString(bytes), encoding, bytes.Length, 0);
            case "latin1":
                return new DecodedText(System.Text.Encoding.Latin1.GetString(bytes), encoding, bytes.Length, 0);
            default:
                throw HarnessException.Invalid("Двоичный файл: чтение как текста не поддерживается.");
        }
    }

    public static Encoding ForWrite(string encoding) => encoding switch
    {
        "utf-16le" => new UnicodeEncoding(false, true),
        "utf-16be" => new UnicodeEncoding(true, true),
        "windows-1251" => System.Text.Encoding.GetEncoding(1251),
        "latin1" => System.Text.Encoding.Latin1,
        _ => new UTF8Encoding(false),
    };

    private static bool IsUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            StrictUtf8.GetCharCount(bytes[..CompleteUtf8Length(bytes)]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Length without a trailing incomplete UTF-8 sequence.</summary>
    private static int CompleteUtf8Length(ReadOnlySpan<byte> bytes)
    {
        for (var back = 1; back <= Math.Min(3, bytes.Length); back++)
        {
            var b = bytes[^back];
            if ((b & 0xC0) == 0x80)
                continue; // continuation byte, look further back for the lead byte
            var need = (b & 0x80) == 0 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 1;
            return need > back ? bytes.Length - back : bytes.Length;
        }
        return bytes.Length;
    }
}
