using System.Diagnostics;
using System.Text.Json;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Tools;
using static Harness.IntegrationTests.TicketFlowTests;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 11 exit: traversal, sibling directory, junction, device/UNC/ADS forms, Execute, revoked rights,
/// stale assignment, approval of a concrete write and Unknown after a crash between write and commit.
/// </summary>
public sealed class FileToolTests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);
    private readonly string _work;
    private readonly string _outside;

    public FileToolTests()
    {
        _work = Path.Combine(_bed.Root, "project");
        _outside = Path.Combine(_bed.Root, "project-secret"); // shares the prefix "project"
        Directory.CreateDirectory(_work);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_work, "readme.txt"), "привет из проекта");
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "SECRET-OUTSIDE");
    }

    private (Core.Commands.RunContext Ctx, Agent Dev, Guid Ticket, Agent Root) Setup(bool write = false)
    {
        var (team, a) = _bed.BuildTeam("Dev", "Dev2");
        var root = _bed.StartTask(team);
        var t = Delegate(_bed, a["Root"], root, a["Dev"]);
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = a["Dev"].Id, Directories = [new DirectoryGrant(_work, true, write, false)],
                AllowedTools = ["ListFiles", "ReadFile", "WriteFile"], Version = 1,
            });
            return 0;
        });
        return (_bed.ActAs(a["Dev"], _bed.Ticket(t)), a["Dev"], t, a["Root"]);
    }

    [Fact]
    public void Read_InsideGrant_Works()
    {
        var (ctx, _, _, _) = Setup();
        var r = _bed.Exec(ctx, "ReadFile", new { path = "readme.txt" });
        Assert.True(r.Ok, r.ResultJson);
        using var result = JsonDocument.Parse(r.ResultJson);
        Assert.Equal("привет из проекта", result.RootElement.GetProperty("content").GetString());
        var inv = Assert.Single(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, null, 10)));
        Assert.Equal(ToolInvocationState.Completed, inv.State);
    }

    [Fact]
    public void List_InsideGrant_ReturnsExpectedEntry()
    {
        var (ctx, _, _, _) = Setup();
        var result = _bed.Exec(ctx, "ListFiles", new { path = "." });
        Assert.True(result.Ok, result.ResultJson);
        using var json = JsonDocument.Parse(result.ResultJson);
        Assert.Contains(json.RootElement.GetProperty("entries").EnumerateArray(),
            e => e.GetProperty("name").GetString() == "readme.txt" && !e.GetProperty("dir").GetBoolean());
    }

    [Theory]
    [InlineData(@"..\project-secret\secret.txt")]
    [InlineData(@"..\..\..\Windows\win.ini")]
    [InlineData(@"\\localhost\c$\Windows\win.ini")]
    [InlineData(@"\\?\C:\Windows\win.ini")]
    [InlineData(@"readme.txt:hidden")]
    [InlineData(@"NUL")]
    [InlineData(@"C:\Windows\win.ini")]
    public void UnsafeOrOutsidePaths_AreRefused(string path)
    {
        var (ctx, _, _, _) = Setup();
        var r = _bed.Exec(ctx, "ReadFile", new { path });
        Assert.False(r.Ok);
        Assert.DoesNotContain("SECRET-OUTSIDE", r.ResultJson);
    }

    [Fact]
    public void SiblingDirectoryWithSamePrefix_IsRefused()
    {
        var (ctx, _, _, _) = Setup();
        var r = _bed.Exec(ctx, "ReadFile", new { path = Path.Combine(_outside, "secret.txt") });
        Assert.False(r.Ok);
    }

    [Fact]
    public void Junction_InsideGrant_PointingOutside_IsRefused()
    {
        var (ctx, _, _, _) = Setup();
        var link = Path.Combine(_work, "link");
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_outside}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(link), "junction не создан");
        var r = _bed.Exec(ctx, "ReadFile", new { path = @"link\secret.txt" });
        Assert.False(r.Ok);
        Assert.Contains("junction", r.Error);
    }

    /// <summary>Symlinks need Developer Mode or SeCreateSymbolicLinkPrivilege; without them the test says so instead of passing.</summary>
    private static bool TryLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>If a write still reached the approval queue, approving it must not cross the link either.</summary>
    private void ApproveAll(Core.Commands.RunContext ctx)
    {
        var pending = _bed.Runtime.Approvals.Pending();
        foreach (var approval in pending)
            _bed.Runtime.Approvals.Decide(approval.Id, true);
        if (pending.Count > 0)
            _bed.CompleteApproved(ctx);
    }

    [Fact]
    public void FileSymlink_InsideGrant_PointingOutside_IsRefused_ForReadAndWrite()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var link = Path.Combine(_work, "secret-link.txt");
        Assert.True(TryLink(() => File.CreateSymbolicLink(link, Path.Combine(_outside, "secret.txt"))), "нет права создавать symlink (режим разработчика)");
        var read = _bed.Exec(ctx, "ReadFile", new { path = "secret-link.txt" });
        Assert.False(read.Ok);
        Assert.DoesNotContain("SECRET-OUTSIDE", read.ResultJson);
        var write = _bed.Exec(ctx, "WriteFile", new { path = "secret-link.txt", content = "overwritten" });
        Assert.False(write.Ok && !write.AwaitingApproval, write.ResultJson);
        ApproveAll(ctx);
        Assert.Equal("SECRET-OUTSIDE", File.ReadAllText(Path.Combine(_outside, "secret.txt")));
    }

    [Fact]
    public void DirectorySymlink_InsideGrant_PointingOutside_IsRefused()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var link = Path.Combine(_work, "dir-link");
        Assert.True(TryLink(() => Directory.CreateSymbolicLink(link, _outside)), "нет права создавать symlink (режим разработчика)");
        var read = _bed.Exec(ctx, "ReadFile", new { path = @"dir-link\secret.txt" });
        Assert.False(read.Ok);
        Assert.DoesNotContain("SECRET-OUTSIDE", read.ResultJson);
        var list = _bed.Exec(ctx, "ListFiles", new { path = "dir-link" });
        Assert.False(list.Ok);
        var create = _bed.Exec(ctx, "WriteFile", new { path = @"dir-link\new.txt", content = "x" });
        ApproveAll(ctx);
        Assert.False(File.Exists(Path.Combine(_outside, "new.txt")), create.ResultJson);
    }

    [Fact]
    public void Symlink_PointingInsideGrant_IsStillRefused_TargetIsReadDirectly()
    {
        var (ctx, _, _, _) = Setup();
        var link = Path.Combine(_work, "readme-link.txt");
        Assert.True(TryLink(() => File.CreateSymbolicLink(link, Path.Combine(_work, "readme.txt"))), "нет права создавать symlink (режим разработчика)");
        Assert.False(_bed.Exec(ctx, "ReadFile", new { path = "readme-link.txt" }).Ok);
        Assert.True(_bed.Exec(ctx, "ReadFile", new { path = "readme.txt" }).Ok);
    }

    [Fact]
    public void WriteOverBinaryFile_IsApprovedAndWritten()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var target = Path.Combine(_work, "data.bin");
        File.WriteAllBytes(target, [1, 0, 2, 0, 3]);
        var payload = new { path = "data.bin", content = "text now" };
        var request = _bed.Exec(ctx, "WriteFile", payload);
        Assert.True(request.AwaitingApproval, request.ResultJson);
        var approval = Assert.Single(_bed.Runtime.Approvals.Pending());
        Assert.Contains("не показано", approval.Preview);
        _bed.Runtime.Approvals.Decide(approval.Id, true);
        Assert.True(_bed.CompleteApproved(ctx).Ok);
        Assert.Equal("text now", File.ReadAllText(target));
    }

    [Fact]
    public void WriteOverFileLockedByAnotherProcess_DoesNotCrashTheTurn()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var target = Path.Combine(_work, "locked.txt");
        File.WriteAllText(target, "old");
        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // The current version cannot be read for the approval: a clean Busy refusal, no approval, no crash.
            var request = _bed.Exec(ctx, "WriteFile", new { path = "locked.txt", content = "new" });
            Assert.False(request.Ok, request.ResultJson);
            Assert.Contains("Busy", request.ResultJson);
            Assert.Empty(_bed.Runtime.Approvals.Pending());
        }
        Assert.Equal("old", File.ReadAllText(target));
    }

    [Fact]
    public void RelativePath_IsResolvedAgainstTheGrantWithTheRight()
    {
        var (ctx, dev, _, _) = Setup();
        var docs = Path.Combine(_bed.Root, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "notes.txt"), "notes");
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = dev.Id, AllowedTools = ["ReadFile"], Version = 2,
                // The longer path has no read right; a relative path must not be stuck on it.
                Directories = [new DirectoryGrant(Path.Combine(_work, "write-only-output"), false, true, false), new DirectoryGrant(docs, true, false, false)],
            });
            return 0;
        });
        Directory.CreateDirectory(Path.Combine(_work, "write-only-output"));
        var result = _bed.Exec(ctx, "ReadFile", new { path = "notes.txt" });
        Assert.True(result.Ok, result.ResultJson);
        Assert.Contains("notes", result.ResultJson);
    }

    [Fact]
    public void RelativePath_MatchingSeveralGrants_IsAmbiguous()
    {
        var (ctx, dev, _, _) = Setup();
        var docs = Path.Combine(_bed.Root, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "readme.txt"), "other readme");
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = dev.Id, AllowedTools = ["ReadFile"], Version = 2,
                Directories = [new DirectoryGrant(_work, true, false, false), new DirectoryGrant(docs, true, false, false)],
            });
            return 0;
        });
        var result = _bed.Exec(ctx, "ReadFile", new { path = "readme.txt" });
        Assert.False(result.Ok);
        Assert.Contains("полный путь", result.Error);
    }

    [Fact]
    public void HardLink_InsideGrant_ToFileOutside_IsRefused()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var link = Path.Combine(_work, "hardlink.txt");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c mklink /H \"{link}\" \"{Path.Combine(_outside, "secret.txt")}\"")
            { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);

        var result = _bed.Exec(ctx, "ReadFile", new { path = "hardlink.txt" });
        Assert.False(result.Ok, result.ResultJson);
        Assert.DoesNotContain("SECRET-OUTSIDE", result.ResultJson);
        var overwrite = _bed.Exec(ctx, "WriteFile", new { path = "hardlink.txt", content = "replacement" });
        Assert.False(overwrite.Ok, overwrite.ResultJson);
        Assert.Empty(_bed.Runtime.Approvals.Pending());
        Assert.Equal("SECRET-OUTSIDE", File.ReadAllText(Path.Combine(_outside, "secret.txt")));
    }

    [Theory]
    [InlineData("ListFiles", true)]
    [InlineData("ReadFile", true)]
    [InlineData("WriteFile", true)]
    [InlineData("ListFiles", false)]
    [InlineData("ReadFile", false)]
    [InlineData("WriteFile", false)]
    [InlineData("ListFiles", true, true)]
    [InlineData("ReadFile", true, true)]
    [InlineData("WriteFile", true, true)]
    [InlineData("ListFiles", false, true)]
    [InlineData("ReadFile", false, true)]
    [InlineData("WriteFile", false, true)]
    public void SwappedParentJunction_DoesNotChangeTheRequestedObject(string operation, bool pointsOutside, bool symlink = false)
    {
        var (ctx, _, _, _) = Setup(write: true);
        var nested = Path.Combine(_work, "nested");
        var alternate = Path.Combine(_work, "alternate");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(alternate);
        File.WriteAllText(Path.Combine(nested, "inside.txt"), "inside");
        File.WriteAllText(Path.Combine(alternate, "inside.txt"), "SECRET-ALTERNATE");
        File.WriteAllText(Path.Combine(_outside, "inside.txt"), "SECRET-OUTSIDE");
        if (operation == "WriteFile")
        {
            Assert.True(_bed.Exec(ctx, operation, new { path = @"nested\out.txt", content = "private-new-content" }).AwaitingApproval);
            _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        }
        _bed.Gateway!.BeforeSideEffect = _ =>
        {
            Directory.Move(nested, Path.Combine(_work, "nested-original"));
            var target = pointsOutside ? _outside : alternate;
            // The same swap with a directory symlink (needs Developer Mode) instead of a junction.
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink {(symlink ? "/D" : "/J")} \"{nested}\" \"{target}\"")
                { CreateNoWindow = true, UseShellExecute = false })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        };

        var result = operation switch
        {
            "ListFiles" => _bed.Exec(ctx, operation, new { path = "nested" }),
            "ReadFile" => _bed.Exec(ctx, operation, new { path = @"nested\inside.txt" }),
            _ => _bed.CompleteApproved(ctx),
        };
        Assert.False(result.Ok, result.ResultJson);
        Assert.DoesNotContain("SECRET-OUTSIDE", result.ResultJson);
        Assert.DoesNotContain("SECRET-ALTERNATE", result.ResultJson);
        Assert.False(File.Exists(Path.Combine(_outside, "out.txt")));
        Assert.False(File.Exists(Path.Combine(alternate, "out.txt")));
    }

    [Fact]
    public void ShellProfile_IsNeverGrantedWithoutSandbox_AndRunCommandIsRefused()
    {
        var (ctx, dev, _, _) = Setup();
        var editor = new PolicyEditor(_bed.Store, _bed.Runtime.Log, [_bed.Data.Root]);
        Assert.Throws<HarnessException>(() => editor.Save(dev.Id, new PermissionPolicy
        {
            Folders = [new FolderRule(_work, Access.Allow, Access.Ask, Access.Deny)], ShellProfiles = ["dotnet-build"],
        }, 1));
        Assert.False(_bed.Exec(ctx, "RunCommand", new { command = "dir" }).Ok);
    }

    [Fact]
    public void PrivateApplicationData_CannotBeGranted()
    {
        var (_, dev, _, _) = Setup();
        var editor = new PolicyEditor(_bed.Store, _bed.Runtime.Log, [_bed.Data.Root]);
        var ex = Assert.Throws<HarnessException>(() => editor.Save(dev.Id, new PermissionPolicy
        {
            Folders = [new FolderRule(_bed.Data.Root, Access.Allow, Access.Deny, Access.Deny)],
        }, 1));
        Assert.Contains("данными приложения", ex.Message);
    }

    [Fact]
    public void RevokedRights_StopTheNextTool()
    {
        var (ctx, dev, _, _) = Setup();
        Assert.True(_bed.Exec(ctx, "ReadFile", new { path = "readme.txt" }).Ok);
        _bed.Store.Write(s => { s.Settings.UpsertPolicy(new LegacyPolicy { AgentId = dev.Id, Version = 2 }); return 0; });
        Assert.False(_bed.Exec(ctx, "ReadFile", new { path = "readme.txt" }).Ok);
    }

    [Fact]
    public void StaleAssignment_CannotUseTools()
    {
        var (ctx, _, t, root) = Setup();
        var mgr = _bed.ActAs(root, _bed.Ticket(_bed.Ticket(t).ParentTicketId!.Value));
        var dev2 = _bed.Store.Read(s => s.Teams.ListAgents(ctx.Agent.TeamId, false)).Single(a => a.Name == "Dev2");
        Assert.True(_bed.Exec(mgr, "ReassignTicket", new { ticketId = t, newAssigneeAgentId = dev2.Id, reason = "смена" }).Ok);
        Assert.False(_bed.Exec(ctx, "ReadFile", new { path = "readme.txt" }).Ok);
    }

    [Fact]
    public void Write_NeedsApproval_ForThatExactContent_OnceOnly()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var first = _bed.Exec(ctx, "WriteFile", new { path = "out.txt", content = "v1" });
        Assert.True(first.AwaitingApproval);
        Assert.False(File.Exists(Path.Combine(_work, "out.txt")));
        var approval = Assert.Single(_bed.Runtime.Approvals.Pending());
        Assert.Contains("+ v1", approval.Preview);

        var changed = _bed.Exec(ctx, "WriteFile", new { path = "out.txt", content = "v2" });
        Assert.True(changed.AwaitingApproval); // different arguments need their own decision
        _bed.Runtime.Approvals.Decide(approval.Id, approve: true);

        var approved = _bed.CompleteApproved(ctx);
        Assert.True(approved.Ok, approved.ResultJson);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(_work, "out.txt")));
        Assert.True(_bed.Exec(ctx, "WriteFile", new { path = "out.txt", content = "v1" }).AwaitingApproval); // single use
    }

    [Fact]
    public void ApprovedWrite_AtomicallyReplacesExistingFile()
    {
        var (ctx, _, _, _) = Setup(write: true);
        Assert.True(_bed.Exec(ctx, "WriteFile", new { path = "readme.txt", content = "updated" }).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        var result = _bed.CompleteApproved(ctx);
        Assert.True(result.Ok, result.ResultJson);
        Assert.Equal("updated", File.ReadAllText(Path.Combine(_work, "readme.txt")));
        Assert.Empty(Directory.GetFiles(_work, ".hh-tmp-*"));
    }

    [Fact]
    public void ApprovedWrite_KeepsVerifiedParentFromBeingRenamedDuringPublication()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var nested = Path.Combine(_work, "nested");
        Directory.CreateDirectory(nested);
        var payload = new { path = @"nested\out.txt", content = "approved" };
        Assert.True(_bed.Exec(ctx, "WriteFile", payload).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        _bed.Gateway!.AfterWriteParentVerified = () =>
        {
            // The exact exception type varies with OS state under load; the contract is that the
            // verified parent cannot be renamed while the writer holds it open.
            Assert.ThrowsAny<Exception>(() => Directory.Move(nested, Path.Combine(_work, "moved")));
            Assert.ThrowsAny<Exception>(() => Directory.Move(_work, Path.Combine(_bed.Root, "project-moved")));
            Assert.True(Directory.Exists(nested));
            Assert.True(Directory.Exists(_work));
        };

        var result = _bed.CompleteApproved(ctx);
        Assert.True(result.Ok, result.ResultJson);
        Assert.Equal("approved", File.ReadAllText(Path.Combine(nested, "out.txt")));
        Assert.False(Directory.Exists(Path.Combine(_work, "moved")));
        Assert.False(Directory.Exists(Path.Combine(_bed.Root, "project-moved")));
    }

    [Fact]
    public void ApprovedWrite_KeepsVerifiedTemporaryFileFromBeingMovedOutsideTheGrant()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var payload = new { path = "out.txt", content = "private-new-content" };
        Assert.True(_bed.Exec(ctx, "WriteFile", payload).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        _bed.Gateway!.AfterWriteTempVerified = tempPath =>
            Assert.ThrowsAny<IOException>(() => File.Move(tempPath, Path.Combine(_outside, "stolen.txt")));

        var result = _bed.CompleteApproved(ctx);
        Assert.True(result.Ok, result.ResultJson);
        Assert.Equal("private-new-content", File.ReadAllText(Path.Combine(_work, "out.txt")));
        Assert.False(File.Exists(Path.Combine(_outside, "stolen.txt")));
        Assert.Empty(Directory.GetFiles(_work, ".hh-tmp-*"));
    }

    [Fact]
    public void CrashAfterWriteBeforeCommit_LeavesUnknown_AndNoAutomaticRetry()
    {
        var (ctx, _, t, _) = Setup(write: true);
        Assert.True(_bed.Exec(ctx, "WriteFile", new { path = "crash.txt", content = "x" }).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(_bed.Runtime.Approvals.Pending().Single().Id, true);
        _bed.Gateway!.AfterSideEffect = _ => throw new InvalidOperationException("simulated crash");
        Assert.Throws<InvalidOperationException>(() => _bed.CompleteApproved(ctx));
        Assert.True(File.Exists(Path.Combine(_work, "crash.txt")));

        var report = _bed.Runtime.Recovery.Recover();
        Assert.Equal(0, report.UnknownTools); // the caught executor fault was already recorded as Unknown
        var inv = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, null, 10)).First(i => i.Tool == "WriteFile");
        Assert.Equal(ToolInvocationState.OutcomeUnknown, inv.State);
        var ex = Assert.Throws<HarnessException>(() => _bed.Runtime.Runs.Retry(t, acknowledgeUnknownSideEffects: false));
        Assert.Contains("неизвестным исходом", ex.Message);
        _bed.Runtime.Runs.Retry(t, acknowledgeUnknownSideEffects: true);
    }

    [Fact]
    public async Task CancelledWrite_DoesNotPublishTarget_AndIsRecordedAsFailed()
    {
        var (ctx, _, _, _) = Setup(write: true);
        var payload = new { path = "cancelled.txt", content = "private-new-content" };
        Assert.True(_bed.Exec(ctx, "WriteFile", payload).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _bed.Runtime.Tools.ResumeApprovedAsync(ctx.Run.Id, cancel.Token));

        Assert.False(File.Exists(Path.Combine(_work, "cancelled.txt")));
        Assert.Empty(Directory.GetFiles(_work, ".hh-tmp-*"));
        // The writer publishes only after its last cancellation check, so the outcome is known: nothing changed.
        Assert.Equal(0, _bed.Runtime.Recovery.Recover().UnknownTools);
        var invocation = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, null, 10)).First(i => i.Tool == "WriteFile");
        Assert.Equal(ToolInvocationState.Failed, invocation.State);
        Assert.NotNull(invocation.ResultSummary);
    }

    [Fact]
    public void RightNotGranted_IsRefused()
    {
        var (ctx, dev, _, _) = Setup();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = dev.Id, Folders = [new FolderRule(_work, Access.Allow, Access.Deny, Access.Deny)], Version = 2 });
            return 0;
        });
        Assert.True(_bed.Exec(ctx, "ListFiles", new { path = "." }).Ok);
        var write = _bed.Exec(ctx, "WriteFile", new { path = "new.txt", content = "x" });
        Assert.False(write.Ok);
        Assert.Contains("AccessDenied", write.ResultJson);
        Assert.False(File.Exists(Path.Combine(_work, "new.txt")));
    }

    [Fact]
    public void StaleRun_DoesNotCreateApprovalOrReadOldFileForPreview()
    {
        var (ctx, _, ticketId, root) = Setup(write: true);
        var rootRun = _bed.ActAs(root, _bed.Ticket(_bed.Ticket(ticketId).ParentTicketId!.Value));
        var other = _bed.Store.Read(s => s.Teams.ListAgents(ctx.Agent.TeamId, false)).Single(a => a.Name == "Dev2");
        Assert.True(_bed.Exec(rootRun, "ReassignTicket", new { ticketId, newAssigneeAgentId = other.Id, reason = "смена" }).Ok);

        var result = _bed.Exec(ctx, "WriteFile", new { path = "readme.txt", content = "новое" });
        Assert.False(result.Ok);
        Assert.Empty(_bed.Runtime.Approvals.Pending());
    }

    [Fact]
    public void WriteWithoutRead_DoesNotExposeOldContentInApproval()
    {
        var (ctx, dev, _, _) = Setup(write: true);
        const string oldSecret = "OLD-CONTENT-NOT-GRANTED";
        File.WriteAllText(Path.Combine(_work, "readme.txt"), oldSecret);
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = dev.Id, Directories = [new DirectoryGrant(_work, false, true, false)],
                AllowedTools = ["WriteFile"], Version = 2,
            });
            return 0;
        });

        Assert.True(_bed.Exec(ctx, "WriteFile", new { path = "readme.txt", content = "новое" }).AwaitingApproval);
        Assert.DoesNotContain(oldSecret, Assert.Single(_bed.Runtime.Approvals.Pending()).Preview);
    }

    [Fact]
    public void PolicyChange_InvalidatesApprovedWrite()
    {
        var (ctx, dev, _, _) = Setup(write: true);
        var command = new { path = "out.txt", content = "content" };
        Assert.True(_bed.Exec(ctx, "WriteFile", command).AwaitingApproval);
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        _bed.Store.Write(s =>
        {
            var old = s.Settings.GetPolicy(dev.Id);
            s.Settings.UpsertPolicy(old with { Version = old.Version + 1 });
            return 0;
        });

        Assert.False(_bed.CompleteApproved(ctx).Ok);
        Assert.True(_bed.Exec(ctx, "WriteFile", command).AwaitingApproval);
        Assert.False(File.Exists(Path.Combine(_work, "out.txt")));
    }

    [Fact]
    public void ExpiredApproval_IsPersistedAsExpiredBeforeError()
    {
        var (ctx, _, ticketId, _) = Setup(write: true);
        var id = Guid.NewGuid();
        _bed.Store.Write(s =>
        {
            s.Tools.InsertApproval(new Approval
            {
                Id = id, AgentId = ctx.Agent.Id, RunId = ctx.Run.Id, TicketId = ticketId,
                AssignmentEpoch = ctx.Run.AssignmentEpoch, Tool = "WriteFile", ArgsHash = "expired",
                Description = "expired", State = ApprovalState.Pending,
                CreatedAt = s.Now.AddHours(-1), ExpiresAt = s.Now.AddMinutes(-1),
            });
            return 0;
        });

        Assert.Throws<HarnessException>(() => _bed.Runtime.Approvals.Decide(id, true));
        Assert.Equal(ApprovalState.Expired, _bed.Store.Read(s => s.Tools.GetApproval(id)!.State));
        Assert.Empty(_bed.Runtime.Approvals.Pending());
        Assert.Contains(_bed.Store.Read(s => s.Messages.ListByTicket(ticketId)),
            m => m.SenderKind == PartyKind.System && m.Body.Contains("истёк", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose() => _bed.Dispose();
}
