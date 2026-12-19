using System.Text;
using System.Text.Json;
using Harness.Core;
using Harness.Core.Commands;
using Harness.Core.Model;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 18-19: file operations in place with versions, point backups, restore and reconciliation.
/// Acceptance 13: 20.1 items 1-8, 20.2 items 12-14 and 19, 20.3 items 25-26; 12: 20 items 17, 19, 26-27.
/// </summary>
public sealed class FileOpsTests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);
    private readonly string _work;

    public FileOpsTests()
    {
        _work = Path.Combine(_bed.Root, "project");
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "line1\nline2\nline3\n");
    }

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void Write_CreatesWithVersion_CreateOnlyNeverOverwrites()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var created = Ok(_bed.Exec(ctx, "fs_write", new { path = "new.txt", content = "hello" }));
        Assert.Equal(Sha("hello"), created.GetProperty("afterVersion").GetString());
        Assert.True(created.GetProperty("created").GetBoolean());
        var again = _bed.Exec(ctx, "fs_write", new { path = "new.txt", content = "other", createOnly = true });
        Assert.Contains("Conflict", again.ResultJson);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_work, "new.txt")));
    }

    [Fact]
    public void Patch_Edits_MatchDespiteOtherWhitespace_AndPointToTheNearestLine()
    {
        File.WriteAllText(Path.Combine(_work, "text.md"), "Первый абзац статьи.\n\nВторой  абзац,\nперенесённый по строкам.\n");
        var ctx = Start(Access.Allow, Access.Allow);
        var version = Stat(ctx, "text.md");
        var loose = _bed.Exec(ctx, "fs_patch", new { path = "text.md", expectedVersion = version,
            edits = new[] { new { old = "Второй абзац, перенесённый по строкам.", @new = "Второй абзац." } } });
        Assert.True(loose.Ok, loose.ResultJson);
        Assert.Equal("Первый абзац статьи.\n\nВторой абзац.\n", File.ReadAllText(Path.Combine(_work, "text.md")));
        var missing = _bed.Exec(ctx, "fs_patch", new { path = "text.md", expectedVersion = Stat(ctx, "text.md"),
            edits = new[] { new { old = "Первый абзац этой статьи", @new = "x" } } }, "missing");
        Assert.Contains("Первый абзац статьи.", missing.ResultJson); // the hint shows the real line
    }

    [Fact]
    public void Write_OverTheVersionThisRunSaw_NeedsNoVersion_AnOutsideChangeStillConflicts()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        Ok(_bed.Exec(ctx, "fs_read", new { path = "readme.txt" }));
        Ok(_bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "моя версия" }, "w1"));
        Ok(_bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "моя версия 2" }, "w2")); // over its own write
        Assert.Equal("моя версия 2", File.ReadAllText(Path.Combine(_work, "readme.txt")));
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "правка в редакторе");
        var blind = _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "затёрло бы" }, "w3");
        Assert.False(blind.Ok);
        Assert.Equal("правка в редакторе", File.ReadAllText(Path.Combine(_work, "readme.txt")));
    }

    [Fact]
    public void Stat_And_WholeRead_CountWords_HtmlByVisibleText()
    {
        File.WriteAllText(Path.Combine(_work, "a.html"), "<html><body><h1>Три слова тут</h1><p>и ещё 2</p></body></html>");
        var ctx = Start(Access.Allow, Access.Deny);
        Assert.Equal(6, Ok(_bed.Exec(ctx, "fs_stat", new { path = "a.html" })).GetProperty("words").GetInt32());
        Assert.Equal(6, Ok(_bed.Exec(ctx, "fs_read", new { path = "a.html" })).GetProperty("words").GetInt32());
    }

    [Fact]
    public void Patch_Edits_ReplaceExactFragments_KeepCrlf_AndRefuseAmbiguity()
    {
        File.WriteAllText(Path.Combine(_work, "crlf.txt"), "один\r\nдва\r\nтри\r\nдва\r\n");
        var ctx = Start(Access.Allow, Access.Allow);
        var version = Stat(ctx, "crlf.txt");
        var ambiguous = _bed.Exec(ctx, "fs_patch", new { path = "crlf.txt", expectedVersion = version, edits = new[] { new { old = "два", @new = "2" } } });
        Assert.False(ambiguous.Ok);
        Assert.Contains("2 раз", ambiguous.ResultJson);
        // An old text written with LF matches the CRLF file; the file keeps its CRLF.
        var done = _bed.Exec(ctx, "fs_patch", new
        {
            path = "crlf.txt", expectedVersion = version,
            edits = new[] { new { old = "один\nдва", @new = "1\nдва" }, new { old = "три", @new = "3" } },
        }, "edits-ok");
        Assert.True(done.Ok, done.ResultJson);
        Assert.Equal("1\r\nдва\r\n3\r\nдва\r\n", File.ReadAllText(Path.Combine(_work, "crlf.txt")));
    }

    [Fact]
    public void Write_Append_GrowsTheFileByParts_WithTheVersionOfThePreviousWrite()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var first = Ok(_bed.Exec(ctx, "fs_write", new { path = "article.md", content = "# Раздел 1\n", append = true }));
        Assert.True(first.GetProperty("created").GetBoolean()); // appending to a missing file creates it
        var second = Ok(_bed.Exec(ctx, "fs_write",
            new { path = "article.md", content = "# Раздел 2\n", append = true, expectedVersion = first.GetProperty("afterVersion").GetString() }));
        Assert.Equal("# Раздел 1\n# Раздел 2\n", File.ReadAllText(Path.Combine(_work, "article.md")));
        Assert.Equal(Sha("# Раздел 1\n# Раздел 2\n"), second.GetProperty("afterVersion").GetString());
        var stale = _bed.Exec(ctx, "fs_write",
            new { path = "article.md", content = "# Раздел 3\n", append = true, expectedVersion = first.GetProperty("afterVersion").GetString() });
        Assert.Contains("Conflict", stale.ResultJson); // a part is never appended to a version the writer did not see
    }

    [Fact]
    public void Write_LargeContent_IsWritten_AndOversizedArgumentsPointToAppend()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var big = new string('ж', 200_000); // a long research note: well over the old 64 KB bound
        Ok(_bed.Exec(ctx, "fs_write", new { path = "research.md", content = big, createOnly = true }));
        Assert.Equal(big, File.ReadAllText(Path.Combine(_work, "research.md")));
        var huge = _bed.Exec(ctx, "fs_write", new { path = "huge.md", content = new string('x', 1_100_000), createOnly = true });
        Assert.False(huge.Ok);
        Assert.Contains("append", huge.ResultJson);
    }

    [Fact]
    public void Write_ExistingNeedsVersion_StaleVersionConflicts_CurrentReplacesWithBackup()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        Assert.Contains("expectedVersion", _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "x" }).ResultJson);
        var version = Stat(ctx, "readme.txt");
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "changed in the IDE\n");
        var stale = _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "agent text", expectedVersion = version });
        Assert.False(stale.Ok);
        Assert.Contains("Conflict", stale.ResultJson);
        Assert.Equal("changed in the IDE\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));

        var current = Stat(ctx, "readme.txt");
        var write = Ok(_bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "agent text", expectedVersion = current }));
        Assert.Equal("agent text", File.ReadAllText(Path.Combine(_work, "readme.txt")));
        var backup = _bed.Store.Read(s => s.Tools.GetBackup(write.GetProperty("backupId").GetGuid()))!;
        Assert.Equal("Active", backup.State);
        Assert.Equal(current, backup.Version);
        var invocation = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 20)).First(i => i.Tool == "fs_write" && i.State == ToolInvocationState.Completed);
        Assert.Equal((current, Sha("agent text"), backup.Id), (invocation.BeforeVersion, invocation.AfterVersion, invocation.BackupId));
        Assert.Contains("\"kind\":\"write\"", invocation.EffectJson);
        Assert.Empty(Directory.GetFiles(_work, ".hh-*"));
    }

    [Fact]
    public void Patch_EditsWithExpectedSha_StaleShaAndAmbiguousPatchChangeNothing()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        File.WriteAllText(Path.Combine(_work, "crlf.txt"), "a\r\nb\r\nc\r\n");
        var version = Stat(ctx, "crlf.txt");
        const string patch = "--- a/crlf.txt\n+++ b/crlf.txt\n@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n";
        Ok(_bed.Exec(ctx, "fs_patch", new { path = "crlf.txt", patch, expectedVersion = version }));
        Assert.Equal("a\r\nB\r\nc\r\n", File.ReadAllText(Path.Combine(_work, "crlf.txt"))); // line endings kept

        var stale = _bed.Exec(ctx, "fs_patch", new { path = "crlf.txt", patch, expectedVersion = version });
        Assert.Contains("Conflict", stale.ResultJson);
        File.WriteAllText(Path.Combine(_work, "dup.txt"), "x\ny\nx\ny\n");
        var ambiguous = _bed.Exec(ctx, "fs_patch", new { path = "dup.txt", patch = "@@ -9,2 +9,2 @@\n x\n-y\n+z\n", expectedVersion = Stat(ctx, "dup.txt") });
        Assert.False(ambiguous.Ok);
        Assert.Contains("нескольким", ambiguous.ResultJson);
        Assert.Equal("x\ny\nx\ny\n", File.ReadAllText(Path.Combine(_work, "dup.txt")));
    }

    [Fact]
    public void ExternalWriterDuringPublication_IsBlocked_NotSilentlyOverwritten()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var target = Path.Combine(_work, "readme.txt");
        var version = Stat(ctx, "readme.txt");
        Exception? external = null, ideSave = null;
        _bed.Gateway!.Hooks.BeforePublish = _ =>
        {
            // The held handle denies writing and replacing: an IDE save fails instead of being lost.
            try { File.WriteAllText(target, "IDE edit"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { external = ex; }
            var ideTemp = target + ".ide";
            File.WriteAllText(ideTemp, "IDE atomic save");
            try { File.Move(ideTemp, target, overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ideSave = ex; }
            File.Delete(ideTemp);
        };
        Ok(_bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "agent", expectedVersion = version }));
        Assert.NotNull(external);
        Assert.NotNull(ideSave);
        Assert.Equal("agent", File.ReadAllText(target));
    }

    [Fact]
    public async Task TwoWorkersSameVersion_ExactlyOneWrites()
    {
        var (team, agents) = _bed.BuildTeam("A", "B");
        foreach (var name in new[] { "A", "B" })
            Grant(agents[name], Access.Allow, Access.Allow);
        var root = _bed.StartTask(team);
        var a = _bed.ActAs(agents["A"], Delegate(root, agents["A"]));
        var b = _bed.ActAs(agents["B"], Delegate(root, agents["B"]));
        var version = Stat(a, "readme.txt");
        var results = await Task.WhenAll(
            Task.Run(() => _bed.Exec(a, "fs_write", new { path = Path.Combine(_work, "readme.txt"), content = "from A", expectedVersion = version })),
            Task.Run(() => _bed.Exec(b, "fs_write", new { path = Path.Combine(_work, "readme.txt"), content = "from B", expectedVersion = version })));
        Assert.Single(results, r => r.Ok);
        Assert.Single(results, r => !r.Ok && (r.ResultJson.Contains("Conflict") || r.ResultJson.Contains("Busy")));
        var text = File.ReadAllText(Path.Combine(_work, "readme.txt"));
        Assert.True(text is "from A" or "from B");
    }

    [Fact]
    public async Task Delete_IsNotRecursiveByDefault_FileNeedsVersion_BackupAllowsRestore()
    {
        var ctx = Start(Access.Allow, Access.Allow, Access.Allow);
        Directory.CreateDirectory(Path.Combine(_work, "dir"));
        File.WriteAllText(Path.Combine(_work, "dir", "inner.txt"), "inner");
        Assert.Contains("recursive", _bed.Exec(ctx, "fs_delete", new { path = "dir" }).ResultJson);
        Assert.Contains("expectedVersion", _bed.Exec(ctx, "fs_delete", new { path = "readme.txt" }).ResultJson);
        var deleted = Ok(_bed.Exec(ctx, "fs_delete", new { path = "readme.txt", expectedVersion = Stat(ctx, "readme.txt") }));
        Assert.False(File.Exists(Path.Combine(_work, "readme.txt")));

        var backupId = deleted.GetProperty("backupId").GetGuid();
        var preview = _bed.Runtime.Backups!.Preview(backupId);
        Assert.False(preview.ChangedSince);
        await _bed.Runtime.Backups.RestoreAsync(backupId, overwriteChanges: false, CancellationToken.None);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));
    }

    [Fact]
    public async Task Restore_OverNewerChanges_NeedsSeparateConfirmation_AndBacksUpTheNewerState()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var write = Ok(_bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "agent", expectedVersion = Stat(ctx, "readme.txt") }));
        var backupId = write.GetProperty("backupId").GetGuid();
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "user edit after the agent");
        var preview = _bed.Runtime.Backups!.Preview(backupId);
        Assert.True(preview.ChangedSince);
        await Assert.ThrowsAsync<HarnessException>(() => _bed.Runtime.Backups.RestoreAsync(backupId, false, CancellationToken.None));
        Assert.Equal("user edit after the agent", File.ReadAllText(Path.Combine(_work, "readme.txt")));
        await _bed.Runtime.Backups.RestoreAsync(backupId, true, CancellationToken.None);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));
        Assert.Contains(_bed.Store.Read(s => s.Tools.ListBackups(null, Path.Combine(_work, "readme.txt"), 10)),
            b => b.Version == Sha("user edit after the agent")); // the overwritten newer state is kept too
    }

    [Fact]
    public void RecursiveDelete_AlwaysNeedsApproval_ChangedTreeVoidsIt()
    {
        var ctx = Start(Access.Allow, Access.Allow, Access.Allow);
        var tree = Path.Combine(_work, "old");
        Directory.CreateDirectory(Path.Combine(tree, "sub"));
        File.WriteAllText(Path.Combine(tree, "a.txt"), "a");
        File.WriteAllText(Path.Combine(tree, "sub", "b.txt"), "b");
        var request = _bed.Exec(ctx, "fs_delete", new { path = "old", recursive = true });
        Assert.True(request.AwaitingApproval, request.ResultJson); // even with Delete=Allow
        var approval = Assert.Single(_bed.Runtime.Approvals.Pending());
        Assert.Contains("sub", approval.Preview);
        File.WriteAllText(Path.Combine(tree, "c.txt"), "added after the approval request");
        _bed.Runtime.Approvals.Decide(approval.Id, true);
        var outcome = _bed.CompleteApproved(ctx);
        Assert.False(outcome.Ok);
        Assert.Contains("Conflict", outcome.ResultJson);
        Assert.True(File.Exists(Path.Combine(tree, "a.txt")));

        File.Delete(Path.Combine(tree, "c.txt"));
        Assert.True(_bed.Exec(ctx, "fs_delete", new { path = "old", recursive = true }).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        var done = _bed.CompleteApproved(ctx);
        Assert.True(done.Ok, done.ResultJson);
        Assert.False(Directory.Exists(tree));
        Assert.Equal(2, JsonDocument.Parse(done.ResultJson).RootElement.GetProperty("backupIds").GetArrayLength());
    }

    [Fact]
    public void QuotaOrDiskFull_ForMandatoryBackup_LeavesFileUnchanged()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        _bed.Store.Write(s =>
        {
            var p = s.Settings.GetPolicy(ctx.Agent.Id);
            s.Settings.UpsertPolicy(p with { MaxBackupBytesPerRun = 4, Version = p.Version + 1 });
            return 0;
        });
        var quota = _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "x", expectedVersion = Stat(ctx, "readme.txt") });
        Assert.Contains("QuotaExceeded", quota.ResultJson);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));

        _bed.Store.Write(s =>
        {
            var p = s.Settings.GetPolicy(ctx.Agent.Id);
            s.Settings.UpsertPolicy(p with { MaxBackupBytesPerRun = 1L << 30, Version = p.Version + 1 });
            return 0;
        });
        _bed.Runtime.Backups!.FreeSpace = _ => 1024;
        var full = _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "x", expectedVersion = Stat(ctx, "readme.txt") });
        Assert.Contains("DiskFull", full.ResultJson);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));
    }

    [Fact]
    public void CrashAfterPublish_IsOutcomeUnknown_ReconciledAsApplied_NoRetry()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        _bed.Gateway!.AfterSideEffect = _ => throw new InvalidOperationException("crash between NTFS and SQLite");
        Assert.Throws<InvalidOperationException>(() =>
            _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "applied", expectedVersion = Stat(ctx, "readme.txt") }));
        var unknown = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)).Single(i => i.Tool == "fs_write");
        Assert.Equal(ToolInvocationState.OutcomeUnknown, unknown.State);
        // Retention never removes the copy of an unknown outcome.
        _bed.Store.Write(s =>
        {
            foreach (var b in s.Tools.ListBackups(null, null, 10)) { b.RetainUntil = s.Now.AddDays(-1); s.Tools.UpdateBackup(b); }
            return 0;
        });
        Assert.Equal(0, _bed.Runtime.Backups!.Cleanup());
        var result = _bed.Runtime.Reconciler!.Reconcile(unknown.Id);
        Assert.Equal(ToolInvocationState.Completed, result.State);
        Assert.Equal(1, _bed.Runtime.Backups.Cleanup());
    }

    [Fact]
    public void CrashBeforePublish_IsReconciledAsNotApplied()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        _bed.Gateway!.Hooks.BeforePublish = _ => throw new InvalidOperationException("crash right before publication");
        Assert.Throws<InvalidOperationException>(() =>
            _bed.Exec(ctx, "fs_write", new { path = "readme.txt", content = "never", expectedVersion = Stat(ctx, "readme.txt") }));
        var unknown = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)).Single(i => i.Tool == "fs_write");
        Assert.Equal(ToolInvocationState.OutcomeUnknown, unknown.State);
        Assert.Equal(ToolInvocationState.Failed, _bed.Runtime.Reconciler!.Reconcile(unknown.Id).State);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(Path.Combine(_work, "readme.txt")));
    }

    [Fact]
    public void MoveAndMkdir_RespectBothSides()
    {
        var ctx = Start(Access.Allow, Access.Allow);
        Ok(_bed.Exec(ctx, "fs_mkdir", new { path = @"docs\deep" }));
        Assert.True(Directory.Exists(Path.Combine(_work, "docs", "deep")));
        Ok(_bed.Exec(ctx, "fs_move", new { source = "readme.txt", destination = "renamed.txt" }));
        Assert.True(File.Exists(Path.Combine(_work, "renamed.txt")));
        File.WriteAllText(Path.Combine(_work, "taken.txt"), "taken");
        Assert.Contains("Conflict", _bed.Exec(ctx, "fs_move", new { source = "renamed.txt", destination = "taken.txt" }).ResultJson);
        // Leaving the folder needs Delete on the source side.
        var moved = _bed.Exec(ctx, "fs_move", new { source = "renamed.txt", destination = @"docs\renamed.txt" });
        Assert.False(moved.Ok);
        Assert.True(File.Exists(Path.Combine(_work, "renamed.txt")));
    }

    [Fact]
    public void Read_RangesEncodingsAndBinary()
    {
        var ctx = Start(Access.Allow, Access.Deny);
        File.WriteAllBytes(Path.Combine(_work, "cp1251.txt"), Encoding.GetEncoding(1251).GetBytes("Привет, мир"));
        var cp = Ok(_bed.Exec(ctx, "fs_read", new { path = "cp1251.txt" }));
        Assert.Equal("Привет, мир", cp.GetProperty("content").GetString());
        Assert.Equal("windows-1251", cp.GetProperty("encoding").GetString());

        File.WriteAllText(Path.Combine(_work, "big.txt"), string.Concat(Enumerable.Range(0, 5000).Select(i => $"строка {i}\n")));
        var first = Ok(_bed.Exec(ctx, "fs_read", new { path = "big.txt", length = 1001 }));
        var next = first.GetProperty("nextOffset").GetInt64();
        Assert.True(next is > 900 and <= 1001); // a cut UTF-8 character is left for the next range
        var second = Ok(_bed.Exec(ctx, "fs_read", new { path = "big.txt", offset = next, length = 100 }));
        Assert.Equal(next, second.GetProperty("offset").GetInt64());

        File.WriteAllBytes(Path.Combine(_work, "data.bin"), [1, 0, 2, 0, 3]);
        Assert.Contains("Двоичный", _bed.Exec(ctx, "fs_read", new { path = "data.bin" }).ResultJson);
    }

    [Fact]
    public void Search_IsBounded_SkipsBulkyFolders_AndDeniedSubtrees()
    {
        var ctx = Start(Access.Allow, Access.Deny);
        Directory.CreateDirectory(Path.Combine(_work, "node_modules", "lib"));
        File.WriteAllText(Path.Combine(_work, "node_modules", "lib", "x.js"), "NEEDLE");
        Directory.CreateDirectory(Path.Combine(_work, "src"));
        for (var i = 0; i < 30; i++)
            File.WriteAllText(Path.Combine(_work, "src", $"f{i}.cs"), $"// file {i}\nvar NEEDLE = {i};\n");
        var result = Ok(_bed.Exec(ctx, "fs_search", new { root = ".", pattern = "needle", maxResults = 10 }));
        Assert.Equal(10, result.GetProperty("matches").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("node_modules", result.GetRawText());
        var regex = Ok(_bed.Exec(ctx, "fs_search", new { root = ".", pattern = @"NEEDLE = 2\d;", regex = true, caseSensitive = true, glob = "*.cs" }));
        Assert.Equal(10, regex.GetProperty("matches").GetArrayLength());
    }

    [Fact]
    public void SyntheticProject5Gb_IsReadAndSearchedInPlace_And100KbEditTouchesOnlyThatFile()
        => CheckSyntheticProject(5);

    [Fact]
    public void SyntheticProject50Gb_IsReadAndSearchedInPlace_And100KbEditTouchesOnlyThatFile()
        => CheckSyntheticProject(50);

    private void CheckSyntheticProject(int gigabytes)
    {
        var ctx = Start(Access.Allow, Access.Allow);
        var big = Path.Combine(_work, "assets");
        Directory.CreateDirectory(big);
        for (var i = 0; i < gigabytes; i++)
            Sparse(Path.Combine(big, $"video{i}.bin"), 1L << 30); // Logical GB, sparse: almost nothing on disk
        var source = Path.Combine(_work, "src.txt");
        File.WriteAllText(source, string.Concat(Enumerable.Range(0, 7000).Select(i => $"line {i:D6} payload\n"))); // ~100 KB
        var originalLength = new FileInfo(source).Length;
        var before = IoCounters();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);

        var search = Ok(_bed.Exec(ctx, "fs_search", new { root = ".", pattern = "line 006999" }));
        Assert.Equal(1, search.GetProperty("matches").GetArrayLength());
        var tail = Ok(_bed.Exec(ctx, "fs_read", new { path = @"assets\video3.bin", offset = (1L << 30) - 16, length = 16, encoding = "latin1" }));
        Assert.Equal("TAIL-OF-GB-FILE!", tail.GetProperty("content").GetString());
        Assert.Null(tail.GetProperty("version").GetString()); // never hashes a 1 GB file on a read
        var version = Ok(_bed.Exec(ctx, "fs_read", new { path = "src.txt", length = 16 })).GetProperty("version").GetString()!;
        var edit = Ok(_bed.Exec(ctx, "fs_patch", new { path = "src.txt", patch = "@@ -3,1 +3,1 @@\n-line 000002 payload\n+line 000002 edited\n", expectedVersion = version }));

        var read = IoCounters() - before;
        Assert.True(read < 64L << 20, $"read {read} bytes for a {gigabytes} GB tree");
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - allocated < 256L << 20);
        var backup = _bed.Store.Read(s => s.Tools.GetBackup(edit.GetProperty("backupId").GetGuid()))!;
        Assert.Equal(originalLength, new FileInfo(backup.StoragePath).Length); // only that file was copied, as it was before the edit
        Assert.Single(Directory.GetFiles(_bed.Runtime.Backups!.Directory, "*.bin", SearchOption.AllDirectories));
    }

    private Core.Commands.RunContext Start(Access read, Access write, Access delete = Access.Deny)
    {
        var (team, agents) = _bed.BuildTeam();
        Grant(agents["Root"], read, write, delete);
        return _bed.ActAs(agents["Root"], _bed.StartTask(team));
    }

    private void Grant(Agent agent, Access read, Access write, Access delete = Access.Deny) => _bed.Store.Write(s =>
    {
        s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = agent.Id, Version = 1, Folders = [new FolderRule(_work, read, write, delete)] });
        return 0;
    });

    private Ticket Delegate(Ticket root, Agent to)
    {
        var lead = _bed.ActAs(_bed.Store.Read(s => s.Teams.GetAgent(root.AssignedToAgentId))!, root);
        var id = TestBed.ResultId(_bed.Exec(lead, "CreateChildTicket", new
        {
            assigneeAgentId = to.Id, title = "Правка " + to.Name, description = "Изменить файл", acceptanceCriteria = "Готово",
        }));
        return _bed.Ticket(id);
    }

    private string Stat(Core.Commands.RunContext ctx, string path) =>
        Ok(_bed.Exec(ctx, "fs_stat", new { path = Path.IsPathFullyQualified(path) ? path : Path.Combine(_work, path) })).GetProperty("version").GetString()!;

    private static JsonElement Ok(CommandOutcome outcome)
    {
        Assert.True(outcome.Ok, outcome.ResultJson);
        return JsonDocument.Parse(outcome.ResultJson).RootElement;
    }

    private static string Sha(string text) => Core.Tools.Files.FileVersion.Of(Encoding.UTF8.GetBytes(text));

    private static void Sparse(string path, long size)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        if (!DeviceIoControl(stream.SafeFileHandle, 0x000900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("FSCTL_SET_SPARSE failed");
        stream.SetLength(size);
        stream.Position = size - 16;
        stream.Write("TAIL-OF-GB-FILE!"u8);
    }

    private static long IoCounters()
    {
        GetProcessIoCounters(System.Diagnostics.Process.GetCurrentProcess().Handle, out var counters);
        return (long)counters.ReadTransferCount;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct IoCountersStruct
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCountersStruct counters);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
