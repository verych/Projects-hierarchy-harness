using System.Text;

namespace Harness.Core.Tools;

/// <summary>Small line diff for approval previews (LCS on bounded input; large files get a summary).</summary>
public static class LineDiff
{
    private const int MaxLines = 1500;
    private const int MaxOutputLines = 300;

    public static string Unified(string? oldText, string newText)
    {
        var a = (oldText ?? "").Replace("\r\n", "\n").Split('\n');
        var b = newText.Replace("\r\n", "\n").Split('\n');
        if (oldText is null)
            return "Новый файл, строк: " + b.Length + "\n" + string.Join("\n", b.Take(MaxOutputLines).Select(l => "+ " + l)) + More(b.Length);
        if (a.Length > MaxLines || b.Length > MaxLines)
            return $"Файл большой: было строк {a.Length}, станет {b.Length}. Построчный diff не строится.";

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var sb = new StringBuilder();
        int x = 0, y = 0, lines = 0;
        while ((x < a.Length || y < b.Length) && lines < MaxOutputLines)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y]) { x++; y++; continue; }
            if (y < b.Length && (x == a.Length || lcs[x, y + 1] >= lcs[x + 1, y]))
                sb.Append("+ ").AppendLine(b[y++]);
            else
                sb.Append("- ").AppendLine(a[x++]);
            lines++;
        }
        return sb.Length == 0 ? "Содержимое не меняется." : sb.ToString() + (lines >= MaxOutputLines ? "...[diff обрезан]" : "");
    }

    private static string More(int n) => n > MaxOutputLines ? "\n...[обрезано]" : "";
}
