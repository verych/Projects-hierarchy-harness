using System.Text;

namespace Harness.Providers.Process;

/// <summary>
/// Splits a byte stream into UTF-8 lines. Multi-byte characters split between reads are kept by the
/// decoder; an overlong line is cut and flagged instead of growing memory without bound.
/// The last line without a newline is returned only by <see cref="Finish"/> and marked incomplete.
/// </summary>
public sealed class LineSplitter(int maxLineChars = 4 * 1024 * 1024)
{
    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly char[] _chars = new char[8192];
    private bool _overflow;

    public sealed record Line(string Text, bool Truncated, bool Complete);

    public IEnumerable<Line> Push(byte[] buffer, int count)
    {
        var lines = new List<Line>();
        var offset = 0;
        while (offset < count)
        {
            var take = Math.Min(count - offset, 4096);
            var n = _decoder.GetChars(buffer, offset, take, _chars, 0, flush: false);
            offset += take;
            for (var i = 0; i < n; i++)
            {
                var ch = _chars[i];
                if (ch == '\n')
                {
                    lines.Add(new Line(_line.ToString().TrimEnd('\r'), _overflow, true));
                    _line.Clear();
                    _overflow = false;
                }
                else if (_line.Length < maxLineChars)
                    _line.Append(ch);
                else
                    _overflow = true;
            }
        }
        return lines;
    }

    public Line? Finish()
    {
        var n = _decoder.GetChars([], 0, 0, _chars, 0, flush: true);
        _line.Append(_chars, 0, n);
        if (_line.Length == 0)
            return null;
        var last = new Line(_line.ToString(), _overflow, Complete: false);
        _line.Clear();
        return last;
    }
}
