using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Core.Tools.Files;

/// <summary>
/// The one documented patch format of fs_patch: unified diff of a single file. Hunks are matched by
/// their old lines (context and removals). A hunk that matches nowhere, or in several places without its
/// stated line number deciding, is rejected: an ambiguous patch is never guessed. Line endings of the
/// file (LF or CRLF) and the final newline are preserved unless the patch says otherwise.
/// </summary>
public static partial class UnifiedPatch
{
    public sealed record Result(string Text, int Hunks);

    private sealed record Hunk(int OldStart, List<string> Old, List<string> New, bool OldNoEol, bool NewNoEol);

    public static Result Apply(string original, string patch)
    {
        var hunks = Parse(patch);
        if (hunks.Count == 0)
            throw HarnessException.Invalid("Патч не содержит ни одного блока @@.");
        var newline = original.Contains("\r\n") ? "\r\n" : "\n";
        var endsWithNewline = original.Length == 0 || original.EndsWith('\n');
        var lines = Split(original);
        var offset = 0;
        var cursor = 0;
        foreach (var hunk in hunks)
        {
            var expected = Math.Max(0, hunk.OldStart - 1) + offset;
            var at = Locate(lines, hunk, expected, cursor);
            lines.RemoveRange(at, hunk.Old.Count);
            lines.InsertRange(at, hunk.New);
            offset += hunk.New.Count - hunk.Old.Count;
            cursor = at + hunk.New.Count;
            var touchesEnd = at + hunk.New.Count == lines.Count;
            if (touchesEnd && hunk.NewNoEol)
                endsWithNewline = false;
            else if (touchesEnd && hunk.OldNoEol && !hunk.NewNoEol)
                endsWithNewline = true;
        }
        var text = string.Join(newline, lines);
        if (endsWithNewline && lines.Count > 0)
            text += newline;
        return new Result(text, hunks.Count);
    }

    private static int Locate(List<string> lines, Hunk hunk, int expected, int notBefore)
    {
        if (hunk.Old.Count == 0)
        {
            // Pure insertion "@@ -N,0" goes after line N: only the stated line number can place it.
            var offset = expected - Math.Max(0, hunk.OldStart - 1);
            var position = hunk.OldStart + offset;
            if (position < notBefore || position > lines.Count)
                throw HarnessException.Invalid($"Вставка патча после строки {hunk.OldStart} вне файла.");
            return position;
        }
        if (Matches(lines, hunk.Old, expected) && expected >= notBefore)
            return expected;
        var found = new List<int>();
        for (var i = notBefore; i + hunk.Old.Count <= lines.Count; i++)
            if (Matches(lines, hunk.Old, i))
                found.Add(i);
        return found.Count switch
        {
            0 => throw HarnessException.Invalid($"Блок патча (строка {hunk.OldStart}) не совпадает с содержимым файла: перечитайте файл и пересоберите патч."),
            1 => found[0],
            _ => throw HarnessException.Invalid($"Блок патча (строка {hunk.OldStart}) подходит к нескольким местам файла: добавьте контекст."),
        };
    }

    private static bool Matches(List<string> lines, List<string> old, int at)
    {
        if (at < 0 || at + old.Count > lines.Count)
            return false;
        for (var i = 0; i < old.Count; i++)
            if (!string.Equals(lines[at + i].TrimEnd('\r'), old[i].TrimEnd('\r'), StringComparison.Ordinal))
                return false;
        return true;
    }

    private static List<Hunk> Parse(string patch)
    {
        var hunks = new List<Hunk>();
        Hunk? current = null;
        var lastKind = ' ';
        foreach (var raw in patch.Replace("\r\n", "\n").Split('\n'))
        {
            var header = HunkHeader().Match(raw);
            if (header.Success)
            {
                current = new Hunk(int.Parse(header.Groups[1].Value), [], [], false, false);
                hunks.Add(current);
                continue;
            }
            if (current is null)
            {
                if (raw.StartsWith("--- ", StringComparison.Ordinal) || raw.StartsWith("+++ ", StringComparison.Ordinal)
                    || raw.StartsWith("diff ", StringComparison.Ordinal) || raw.StartsWith("index ", StringComparison.Ordinal) || raw.Length == 0)
                    continue;
                throw HarnessException.Invalid("До первого блока @@ в патче допустимы только заголовки ---/+++.");
            }
            if (raw.StartsWith("--- ", StringComparison.Ordinal) && current.Old.Count + current.New.Count > 0 && hunks.Count > 0)
                throw HarnessException.Invalid("Патч затрагивает несколько файлов: fs_patch меняет один файл.");
            if (raw.Length == 0)
                continue; // trailing empty line of the patch text
            switch (raw[0])
            {
                case ' ':
                    current.Old.Add(raw[1..]);
                    current.New.Add(raw[1..]);
                    break;
                case '-':
                    current.Old.Add(raw[1..]);
                    break;
                case '+':
                    current.New.Add(raw[1..]);
                    break;
                case '\\':
                    hunks[^1] = current = lastKind switch
                    {
                        '-' => current with { OldNoEol = true },
                        '+' => current with { NewNoEol = true },
                        _ => current with { OldNoEol = true, NewNoEol = true },
                    };
                    continue;
                default:
                    throw HarnessException.Invalid($"Неизвестная строка патча: {Short(raw)}");
            }
            lastKind = raw[0];
        }
        return hunks;
    }

    private static List<string> Split(string text)
    {
        if (text.Length == 0)
            return [];
        var normalized = text.Replace("\r\n", "\n");
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        return [.. normalized.Split('\n')];
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] : s;

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+\d+(?:,\d+)? @@")]
    private static partial Regex HunkHeader();
}
