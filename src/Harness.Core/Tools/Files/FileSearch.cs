using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Core.Tools.Files;

/// <summary>
/// fs_search: streaming scan under one root. Bounded by maxResults, a timeout and cancellation; bulky
/// folders (.git, node_modules, bin, obj, dist) are skipped, binary and very large files are counted, not
/// read. Only the first <see cref="MaxScanBytes"/> of a file are scanned. Nothing is copied or held in memory
/// beyond one line buffer per file.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class FileSearch
{
    public const long MaxScanBytes = 16L << 20;
    private const int MaxLineChars = 300;

    public sealed record Match(string Path, int Line, string Text);

    public sealed record Result(string Root, IReadOnlyList<Match> Matches, int FilesScanned, int SkippedBinary, int SkippedLarge,
        int SkippedLinks, int SkippedExcluded, bool Truncated, bool TimedOut);

    public static Result Run(FileTree tree, string root, string pattern, bool regex, bool caseSensitive, string? glob, int maxResults,
        TimeSpan timeout, CancellationToken ct)
    {
        var matcher = Matcher(pattern, regex, caseSensitive);
        var clock = Stopwatch.StartNew();
        var matches = new List<Match>();
        int scanned = 0, binary = 0, large = 0, links = 0, excluded = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        var timedOut = false;
        var truncated = false;
        bool Expired()
        {
            ct.ThrowIfCancellationRequested();
            return clock.Elapsed >= timeout;
        }
        while (stack.Count > 0 && matches.Count < maxResults)
        {
            ct.ThrowIfCancellationRequested();
            if (Expired())
            {
                timedOut = true;
                break;
            }
            var directory = stack.Pop();
            IReadOnlyList<FileTree.Entry> entries;
            try
            {
                entries = tree.List(directory, 100_000, out var more);
                truncated |= more;
            }
            catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException)
            {
                continue; // an unreadable or vanished folder is skipped, never followed
            }
            foreach (var entry in entries.Reverse())
            {
                if (entry.Link)
                    links++;
                else if (entry.Directory && FileTree.SearchExclusions.Contains(entry.Name))
                    excluded++;
                else if (entry.Directory)
                    stack.Push(entry.FullPath);
            }
            foreach (var entry in entries.Where(e => !e.Directory && !e.Link))
            {
                if (matches.Count >= maxResults)
                    break;
                if (Expired())
                {
                    timedOut = true;
                    break;
                }
                if (glob is not null && !FileSystemName.MatchesSimpleExpression(glob, entry.Name, ignoreCase: true))
                    continue;
                if (entry.Size > MaxScanBytes)
                {
                    large++;
                    continue;
                }
                switch (ScanFile(tree, entry.FullPath, root, matcher, matches, maxResults, Expired))
                {
                    case ScanOutcome.Binary: binary++; break;
                    case ScanOutcome.Scanned: scanned++; break;
                    case ScanOutcome.TimedOut: timedOut = true; break;
                }
                if (timedOut)
                    break;
            }
            if (timedOut)
                break;
        }
        return new Result(root, matches, scanned, binary, large, links, excluded, truncated || timedOut || matches.Count >= maxResults, timedOut);
    }

    private enum ScanOutcome { Scanned, Binary, Skipped, TimedOut }

    private static ScanOutcome ScanFile(FileTree tree, string path, string root, Func<string, bool> matcher, List<Match> matches, int max,
        Func<bool> expired)
    {
        try
        {
            using var handle = tree.OpenFile(path);
            using var stream = new FileStream(handle, FileAccess.Read, 64 * 1024);
            var head = new byte[4096];
            var headLength = stream.Read(head, 0, head.Length);
            var encoding = TextDecoding.Detect(head.AsSpan(0, headLength));
            if (encoding == "binary")
                return ScanOutcome.Binary;
            stream.Position = TextDecoding.BomLength(encoding, head.AsSpan(0, headLength));
            using var reader = new StreamReader(new BoundedStream(stream, MaxScanBytes), TextDecoding.ForWrite(encoding), false, 64 * 1024);
            var relative = System.IO.Path.GetRelativePath(root, path);
            var number = 0;
            while (matches.Count < max)
            {
                if (expired())
                    return ScanOutcome.TimedOut;
                if (reader.ReadLine() is not { } line)
                    break;
                number++;
                if (matcher(line))
                    matches.Add(new Match(relative, number, line.Length > MaxLineChars ? line[..MaxLineChars] + "..." : line));
            }
            return ScanOutcome.Scanned;
        }
        catch (Exception ex) when (ex is HarnessException { Code: "AccessDenied" } or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return ScanOutcome.Skipped;
        }
    }

    private static Func<string, bool> Matcher(string pattern, bool regex, bool caseSensitive)
    {
        if (!regex)
        {
            var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return line => line.Contains(pattern, comparison);
        }
        Regex compiled;
        try
        {
            compiled = new Regex(pattern, RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
                TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException ex)
        {
            throw HarnessException.Invalid("Некорректное регулярное выражение: " + ex.Message);
        }
        return line =>
        {
            try
            {
                return compiled.IsMatch(line);
            }
            catch (RegexMatchTimeoutException)
            {
                throw HarnessException.Invalid("Регулярное выражение слишком сложное для поиска.");
            }
        };
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes of the inner stream.</summary>
    private sealed class BoundedStream(Stream inner, long limit) : Stream
    {
        private long _left = limit;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0)
                return 0;
            var read = inner.Read(buffer, offset, (int)Math.Min(count, _left));
            _left -= read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
