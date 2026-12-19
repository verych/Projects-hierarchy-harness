using System.Diagnostics;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Tools.Files;

namespace Harness.IntegrationTests;

public sealed class FileSearchTests : IDisposable
{
    private readonly TestBed _bed = new();
    private string Root => _bed.Root;
    private FileTree Tree(Func<string, bool>? protectedPath = null) =>
        new([new FolderRule(Root, Access.Allow, Access.Deny, Access.Deny)], protectedPath ?? (_ => false));

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void CancellationDuringListing_StopsBeforeScanningShortFiles()
    {
        File.WriteAllText(Path.Combine(Root, "cancel.txt"), "needle");
        using var stop = new CancellationTokenSource();
        var tree = Tree(path =>
        {
            if (path.EndsWith("cancel.txt", StringComparison.Ordinal)) stop.Cancel();
            return false;
        });
        Assert.Throws<OperationCanceledException>(() =>
            FileSearch.Run(tree, Root, "needle", false, false, null, 100, TimeSpan.FromSeconds(5), stop.Token));
    }

    [Fact]
    public void TimeoutInsideOnlyFile_IsReportedAsIncomplete()
    {
        var directory = Path.Combine(Root, "search");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "large.txt"), string.Concat(Enumerable.Repeat("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!\n", 300_000)));
        var clock = Stopwatch.StartNew();
        var result = FileSearch.Run(Tree(), directory, "a{16}b", true, true, null, 100, TimeSpan.FromMilliseconds(20), default);
        Assert.True(result.TimedOut);
        Assert.True(result.Truncated);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Search took {clock.Elapsed}");
    }

    [Fact]
    public void PathologicalRegex_ReturnsErrorInsteadOfEmptySuccess()
    {
        var directory = Path.Combine(Root, "regex");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "input.txt"), new string('a', 10_000) + "!");
        var error = Assert.Throws<HarnessException>(() =>
            FileSearch.Run(Tree(), directory, "(a+)+$", true, true, null, 100, TimeSpan.FromSeconds(5), default));
        Assert.Equal("Validation", error.Code);
    }
}
