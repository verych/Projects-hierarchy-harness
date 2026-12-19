using System.Text.Json;
using Harness.Core.Commands;

namespace Harness.Core.Tools.Files;

/// <summary>
/// The second form of fs_patch: exact replacements "old -> new", applied in order. Models make far fewer mistakes
/// with them than with unified diffs. Every old text must occur exactly once (an ambiguous edit is never guessed);
/// an old text written with LF matches a CRLF file and keeps the file's line endings.
/// </summary>
public static class TextEdits
{
    public sealed record Edit(string Old, string New);

    /// <summary>The edits of a payload, or null when it has none (then it is a unified diff).</summary>
    public static IReadOnlyList<Edit>? Read(Payload p)
    {
        if (!p.Root.TryGetProperty("edits", out var v) || v.ValueKind == JsonValueKind.Null)
            return null;
        var edits = p.Obj<List<Edit>>("edits", CommandJson.Options);
        if (edits.Count == 0 || edits.Count > 200)
            throw HarnessException.Invalid("edits: от 1 до 200 замен вида {\"old\",\"new\"}.");
        return edits;
    }

    public static string Apply(string text, IReadOnlyList<Edit> edits)
    {
        var crlf = text.Contains("\r\n");
        for (var i = 0; i < edits.Count; i++)
        {
            var (old, replacement) = (edits[i].Old ?? "", edits[i].New ?? "");
            if (old.Length == 0)
                throw HarnessException.Invalid($"Замена {i + 1}: old пустой. Чтобы дописать в конец, используй fs_write с append.");
            if (crlf && !old.Contains("\r\n") && Count(text, old) == 0)
                (old, replacement) = (old.Replace("\n", "\r\n"), replacement.Replace("\r\n", "\n").Replace("\n", "\r\n"));
            var count = Count(text, old);
            if (count == 0 && Loose(text, old) is { } match)
            {
                // Models retype a fragment with other spaces or line breaks: the same words in the same order are the same place.
                text = string.Concat(text.AsSpan(0, match.Index), replacement, text.AsSpan(match.Index + match.Length));
                continue;
            }
            if (count != 1)
                throw HarnessException.Invalid(count == 0
                    ? $"Замена {i + 1}: текст old в файле не найден. Перечитай файл (fs_read) и возьми точный фрагмент." + Nearest(text, old)
                    : $"Замена {i + 1}: текст old встречается {count} раз. Возьми фрагмент длиннее, чтобы он был единственным.");
            var at = text.IndexOf(old, StringComparison.Ordinal);
            text = string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length));
        }
        return text;
    }

    /// <summary>The only place where old matches when any run of whitespace may differ; null if none or several.</summary>
    private static System.Text.RegularExpressions.Match? Loose(string text, string old)
    {
        var words = old.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return null;
        var pattern = string.Join(@"\s+", words.Select(System.Text.RegularExpressions.Regex.Escape));
        var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2));
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>The file line most like the first line of old, so the next attempt copies the real text.</summary>
    private static string Nearest(string text, string old)
    {
        var first = old.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (first is null)
            return "";
        var probe = first.Length > 40 ? first[..40] : first;
        var words = probe.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var best = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
            .Select(l => (Line: l, Score: words.Count(w => l.Contains(w, StringComparison.Ordinal))))
            .OrderByDescending(x => x.Score).FirstOrDefault();
        return best.Score > 0 ? $" Похожая строка в файле: \"{(best.Line.Length > 200 ? best.Line[..200] + "..." : best.Line)}\"." : "";
    }

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
