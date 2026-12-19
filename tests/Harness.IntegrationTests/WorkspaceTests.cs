using System.Diagnostics;
using Harness.Core;
using Harness.Core.Model;
using static Harness.IntegrationTests.TicketFlowTests;

namespace Harness.IntegrationTests;

public sealed class WorkspaceTests
{
    [Fact]
    public void SharedRepository_AllowsOnlyItsCurrentWriter_AndReleasesAfterStop()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var (team, agents) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var firstTicket = Delegate(bed, agents["Root"], root, agents["Dev1"]);
        var secondTicket = Delegate(bed, agents["Root"], root, agents["Dev2"]);
        foreach (var agent in new[] { agents["Dev1"], agents["Dev2"] })
        {
            bed.Store.Write(s =>
            {
                s.Settings.UpsertPolicy(new LegacyPolicy
                {
                    AgentId = agent.Id, Directories = [new DirectoryGrant(repo, true, true, false)],
                    AllowedTools = ["ReadFile", "WriteFile"], Version = 1,
                });
                return 0;
            });
        }
        var first = bed.ActAs(agents["Dev1"], bed.Ticket(firstTicket));
        var second = bed.ActAs(agents["Dev2"], bed.Ticket(secondTicket));
        var workspace = bed.Runtime.Workspaces.CreateShared(team.Id, "Project", repo);
        Assert.Equal(repo, workspace.RepositoryPath);
        Assert.Matches("^[0-9a-fA-F]{40,64}$", workspace.BaseCommit!);

        Assert.False(bed.Exec(first, "WriteFile", new { path = "one.txt", content = "one" }).Ok);
        Assert.Empty(bed.Runtime.Approvals.Pending());
        var lease = bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, first.Run.Id);
        Assert.Equal(lease.Id, bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, first.Run.Id).Id);
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, second.Run.Id));
        Assert.True(bed.Exec(second, "ReadFile", new { path = "readme.txt" }).Ok);
        Assert.False(bed.Exec(second, "WriteFile", new { path = "two.txt", content = "two" }).Ok);
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.ReleaseStopped(lease.Id));

        var request = bed.Exec(first, "WriteFile", new { path = "one.txt", content = "one" });
        Assert.True(request.AwaitingApproval, request.ResultJson);
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        Assert.True(bed.CompleteApproved(first).Ok);
        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "one.txt")));

        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(first.Run.Id)!, RunStatus.Completed); return 0; });
        bed.Runtime.Workspaces.ReleaseStopped(lease.Id);
        Assert.Empty(bed.Runtime.Workspaces.Leases(workspace.Id));
        var secondLease = bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, second.Run.Id);
        Assert.Equal(agents["Dev2"].Id, secondLease.AgentId);
        Assert.False(bed.Exec(first, "WriteFile", new { path = "late.txt", content = "late" }).Ok);
    }

    /// <summary>
    /// Criterion 28 of document 09 for the new mode "in place" (plan 18.5, 27.5): two employees write into the
    /// same source folder without a lease, the same file version lets exactly one of them write and the other gets
    /// Conflict, different files do not block each other, and .git stays out of reach of file tools.
    /// </summary>
    [Fact]
    public void InPlaceProject_TwoWritersWithoutLease_SameVersionConflicts_NoSilentOverwrite()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var (team, agents) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var firstTicket = Delegate(bed, agents["Root"], root, agents["Dev1"]);
        var secondTicket = Delegate(bed, agents["Root"], root, agents["Dev2"]);
        foreach (var agent in new[] { agents["Dev1"], agents["Dev2"] })
            bed.Store.Write(s =>
            {
                s.Settings.UpsertPolicy(new PermissionPolicy
                {
                    AgentId = agent.Id, Version = 1, Folders = [new FolderRule(repo, Access.Allow, Access.Allow, Access.Deny)],
                });
                return 0;
            });
        var first = bed.ActAs(agents["Dev1"], bed.Ticket(firstTicket));
        var second = bed.ActAs(agents["Dev2"], bed.Ticket(secondTicket));
        var workspace = bed.Runtime.Workspaces.CreateInPlace(team.Id, "Project", repo);
        Assert.True(workspace.InPlace);
        Assert.True(bed.Runtime.Workspaces.List(team.Id).Single().InPlace); // stored, not only returned
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, first.Run.Id));

        var readme = Path.Combine(repo, "readme.txt");
        var version = System.Text.Json.JsonDocument.Parse(bed.Exec(first, "fs_stat", new { path = readme }).ResultJson)
            .RootElement.GetProperty("version").GetString();
        var won = bed.Exec(first, "fs_write", new { path = readme, content = "first", expectedVersion = version });
        Assert.True(won.Ok, won.ResultJson);
        var lost = bed.Exec(second, "fs_write", new { path = readme, content = "second", expectedVersion = version });
        Assert.False(lost.Ok);
        Assert.Contains("Conflict", lost.ResultJson);
        Assert.Equal("first", File.ReadAllText(readme));

        Assert.True(bed.Exec(first, "fs_write", new { path = Path.Combine(repo, "a.txt"), content = "a", createOnly = true }).Ok);
        Assert.True(bed.Exec(second, "fs_write", new { path = Path.Combine(repo, "b.txt"), content = "b", createOnly = true }).Ok);
        Assert.False(bed.Exec(second, "fs_write", new { path = Path.Combine(repo, ".git", "config"), content = "x" }).Ok);
        Assert.Empty(bed.Runtime.Workspaces.Leases(workspace.Id));
    }

    [Fact]
    public void Registration_RejectsOverlappingAndProtectedRoots()
    {
        using var bed = new TestBed();
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var (team, _) = bed.BuildTeam();
        bed.Runtime.Workspaces.CreateShared(team.Id, "First", repo);
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.CreateShared(team.Id, "Duplicate", repo));
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.CreateShared(team.Id, "Private", bed.Data.Root));
    }

    [Fact]
    public void WriterCanBeAssignedBeforeTheQueuedAgentStarts()
    {
        using var bed = new TestBed();
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(repo, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var queued = bed.Store.Write(s => bed.Runtime.Lifecycle.CreateRun(s, agents["Dev"], s.Tickets.Get(ticketId)!, null, false)!);
        Assert.Equal(RunStatus.Queued, queued.Status);
        var workspace = bed.Runtime.Workspaces.CreateShared(team.Id, "Project", repo);

        var lease = bed.Runtime.Workspaces.AcquireSharedWriter(workspace.Id, queued.Id);
        Assert.Equal(ticketId, lease.TicketId);
        Assert.Equal(queued.AssignmentEpoch, lease.AssignmentEpoch);
    }

    [Fact]
    public void Worktrees_IsolateTwoAssignments_TrackDirtyState_AndRetainStoppedTree()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var firstTicket = Delegate(bed, agents["Root"], root, agents["Dev1"]);
        var secondTicket = Delegate(bed, agents["Root"], root, agents["Dev2"]);
        foreach (var agent in new[] { agents["Dev1"], agents["Dev2"] })
            bed.Store.Write(s =>
            {
                s.Settings.UpsertPolicy(new LegacyPolicy
                {
                    AgentId = agent.Id,
                    Directories = [new DirectoryGrant(trees, true, true, false), new DirectoryGrant(repo, true, true, false)],
                    AllowedTools = ["ReadFile", "WriteFile"], Version = 1,
                });
                return 0;
            });
        var first = bed.ActAs(agents["Dev1"], bed.Ticket(firstTicket));
        var second = bed.ActAs(agents["Dev2"], bed.Ticket(secondTicket));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        Assert.True(workspace.UseWorktrees);
        Assert.Equal(trees, workspace.WorktreeRoot);
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Overlapping", repo, repo));

        var one = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, first.Run.Id);
        var two = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, second.Run.Id);
        Assert.NotEqual(one.Path, two.Path);
        Assert.NotEqual(one.Branch, two.Branch);
        Assert.True(Directory.Exists(one.Path));
        Assert.True(Directory.Exists(two.Path));
        Assert.Equal("Clean", bed.Runtime.Workspaces.DirtyState(one));
        Assert.Equal("Clean", bed.Runtime.Workspaces.DirtyState(two));
        Assert.Equal(one.Id, bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, first.Run.Id).Id);
        Assert.False(bed.Exec(first, "WriteFile", new { path = Path.Combine(two.Path, "alien.txt"), content = "no" }).Ok);
        Assert.False(bed.Exec(first, "WriteFile", new { path = Path.Combine(repo, "source.txt"), content = "no" }).Ok);
        Assert.False(bed.Exec(first, "WriteFile", new { path = Path.Combine(one.Path, ".git"), content = "no" }).Ok);

        var request = bed.Exec(first, "WriteFile", new { path = Path.Combine(one.Path, "own.txt"), content = "yes" });
        Assert.True(request.AwaitingApproval, request.ResultJson);
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        Assert.True(bed.CompleteApproved(first).Ok);
        Assert.Equal("Dirty", bed.Runtime.Workspaces.DirtyState(one));
        Assert.Equal("Clean", bed.Runtime.Workspaces.DirtyState(two));

        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(first.Run.Id)!, RunStatus.Completed); return 0; });
        bed.Runtime.Workspaces.ReleaseStopped(one.Id);
        Assert.Equal("Releasing", bed.Runtime.Workspaces.Leases(workspace.Id).Single(l => l.Id == one.Id).State);
        Assert.True(File.Exists(Path.Combine(one.Path, "own.txt")));
        Assert.Equal("Dirty", bed.Runtime.Workspaces.DirtyState(one));
        Assert.False(bed.Exec(first, "WriteFile", new { path = Path.Combine(one.Path, "late.txt"), content = "no" }).Ok);
    }

    [Fact]
    public void FailedGitWorktreeCreation_RetainsInspectableIntent()
    {
        using var bed = new TestBed();
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(trees, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var run = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        var branch = $"harness/{workspace.Id:N}/{ticketId:N}-e{run.Run.AssignmentEpoch}";
        // The branch must exist and point away from the current HEAD; an equal commit is reused instead.
        Git(repo, "branch", branch);
        File.WriteAllText(Path.Combine(repo, "extra.txt"), "x");
        Git(repo, "add", "extra.txt");
        Git(repo, "-c", "user.name=Harness Test", "-c", "user.email=harness@example.invalid", "commit", "-q", "-m", "second");

        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, run.Run.Id));
        var lease = Assert.Single(bed.Runtime.Workspaces.Leases(workspace.Id));
        Assert.Equal("NeedsInspection", lease.State);
        Assert.Equal(branch, lease.Branch);
        Assert.Throws<HarnessException>(() => bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, run.Run.Id));
    }

    [Fact]
    public void ChangesView_ShowsNewAndModifiedFiles_DiffAndToolResults()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id,
                Directories = [new DirectoryGrant(trees, true, true, false), new DirectoryGrant(repo, true, true, false)],
                AllowedTools = ["ReadFile", "WriteFile"], Version = 1,
            });
            return 0;
        });
        var ctx = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);

        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "new.txt"), "created");
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "readme.txt"), "changed");

        var changes = bed.Runtime.Workspaces.Changes(lease.Id);
        Assert.Equal(lease.Id, changes.LeaseId);
        Assert.Equal(lease.Path, changes.GitPath);
        Assert.Equal(workspace.BaseCommit, changes.BaseCommit);
        Assert.Contains(changes.Files, f => f.Status == "??" && f.Path == "new.txt");
        Assert.Contains(changes.Files, f => f.Status.Contains('M') && f.Path == "readme.txt");
        Assert.False(changes.FilesTruncated);
        Assert.NotNull(changes.Diff);
        Assert.Contains("-project", changes.Diff);
        Assert.Contains("+changed", changes.Diff);
        Assert.False(changes.DiffTruncated);
        Assert.Null(changes.DiffError);
        Assert.Equal(2, changes.Tools.Count);
        Assert.All(changes.Tools, t =>
        {
            Assert.Equal("WriteFile", t.Tool);
            Assert.Equal("Completed", t.State);
            Assert.StartsWith("Записано байт", t.Summary!);
            Assert.False(t.Truncated);
        });
    }

    [Fact]
    public void ChangesView_MarksTruncatedLargeDiff()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(trees, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var ctx = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);

        // A tracked file must be changed: untracked files never appear in git diff.
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "readme.txt"), new string('a', 65_000));

        var changes = bed.Runtime.Workspaces.Changes(lease.Id);
        Assert.True(changes.DiffTruncated);
        Assert.True(changes.Diff!.Length <= Core.Workspaces.GitRepositoryProbe.MaxDiffChars + 20);
        var write = Assert.Single(changes.Tools);
        Assert.Equal("Completed", write.State);
        Assert.StartsWith("Записано байт", write.Summary!);
    }

    [Fact]
    public void Integrate_CopiesWorktreeResult_OnlyToCleanRepositoryOnBaseCommit()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(trees, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var ctx = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "new.txt"), "created");
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "readme.txt"), "changed");

        Assert.Throws<HarnessException>(() => bed.Runtime.WorkspaceIntegration.Integrate(lease.Id));
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(ctx.Run.Id)!, RunStatus.Completed); return 0; });

        var applied = bed.Runtime.WorkspaceIntegration.Integrate(lease.Id);
        Assert.Equal(2, applied.Count);
        Assert.Equal("created", File.ReadAllText(Path.Combine(repo, "new.txt")));
        Assert.Equal("changed", File.ReadAllText(Path.Combine(repo, "readme.txt")));
        Assert.True(Directory.Exists(lease.Path));

        // The user continues in the source repository: integration onto a different commit is refused.
        Git(repo, "add", "-A");
        Git(repo, "-c", "user.name=Harness Test", "-c", "user.email=harness@example.invalid", "commit", "-q", "-m", "user");
        Assert.Throws<HarnessException>(() => bed.Runtime.WorkspaceIntegration.Integrate(lease.Id));
    }

    [Fact]
    public void FinishRelease_SavesHandoffArtifact_RequiresAckForDirtyTree_AndRemovesWorktree()
    {
        using var bed = new TestBed(withTools: true);
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(trees, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var ctx = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        var workspace = bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "own.txt"), "precious");
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(ctx.Run.Id)!, RunStatus.Completed); return 0; });
        bed.Runtime.Workspaces.ReleaseStopped(lease.Id);

        Assert.Throws<HarnessException>(() => bed.Runtime.WorkspaceIntegration.FinishRelease(lease.Id, discardChanges: false));
        bed.Runtime.WorkspaceIntegration.FinishRelease(lease.Id, discardChanges: true);
        Assert.False(Directory.Exists(lease.Path));
        Assert.Empty(bed.Runtime.Workspaces.Leases(workspace.Id));
        var artifact = Assert.Single(bed.Store.Read(s => s.Tools.ListArtifactsByTicket(ticketId)));
        Assert.StartsWith("worktree-handoff-", artifact.Name);
        Assert.Contains("own.txt", artifact.Content);
        Assert.Contains("precious", artifact.Content);

        // A clean worktree is removed without the acknowledgement.
        var second = bed.Store.Write(s => bed.Runtime.Lifecycle.CreateRun(s, agents["Dev"], bed.Ticket(ticketId), null, false)!);
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(second.Id)!, RunStatus.Running); return 0; });
        var other = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, second.Id);
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(second.Id)!, RunStatus.Completed); return 0; });
        bed.Runtime.Workspaces.ReleaseStopped(other.Id);
        bed.Runtime.WorkspaceIntegration.FinishRelease(other.Id, discardChanges: false);
        Assert.False(Directory.Exists(other.Path));
    }

    [Fact]
    public void NewWorktree_StartsFromCurrentHead_AfterCommitsInSourceRepository()
    {
        using var bed = new TestBed(withTools: true);
        var (repo, workspace, ctx) = WorktreeProject(bed);
        File.WriteAllText(Path.Combine(repo, "later.txt"), "later");
        Git(repo, "add", "later.txt");
        Git(repo, "-c", "user.name=Harness Test", "-c", "user.email=harness@example.invalid", "commit", "-q", "-m", "later");

        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);
        Assert.NotEqual(workspace.BaseCommit, lease.BaseCommit);
        Assert.True(File.Exists(Path.Combine(lease.Path, "later.txt")));
        Assert.Equal(lease.BaseCommit, bed.Runtime.Workspaces.Changes(lease.Id).BaseCommit);
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "new.txt"), "created");
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(ctx.Run.Id)!, RunStatus.Completed); return 0; });

        Assert.Single(bed.Runtime.WorkspaceIntegration.Integrate(lease.Id));
        Assert.Equal("created", File.ReadAllText(Path.Combine(repo, "new.txt")));
    }

    [Fact]
    public void Integrate_FailureMidway_RollsSourceRepositoryBack()
    {
        using var bed = new TestBed(withTools: true);
        var (repo, workspace, ctx) = WorktreeProject(bed);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "readme.txt"), "changed");
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "a.txt"), "a");
        ApproveAndWrite(bed, ctx, Path.Combine(lease.Path, "z.txt"), "z");
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(ctx.Run.Id)!, RunStatus.Completed); return 0; });

        bed.Runtime.WorkspaceIntegration.BeforeIntegrationStep = n => { if (n == 2) throw new IOException("файл занят"); };
        var ex = Assert.Throws<HarnessException>(() => bed.Runtime.WorkspaceIntegration.Integrate(lease.Id));
        Assert.Contains("возвращён в прежнее состояние", ex.Message);
        Assert.Equal("project", File.ReadAllText(Path.Combine(repo, "readme.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "a.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "z.txt")));

        bed.Runtime.WorkspaceIntegration.BeforeIntegrationStep = null;
        Assert.Equal(3, bed.Runtime.WorkspaceIntegration.Integrate(lease.Id).Count);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(repo, "readme.txt")));
    }

    [Fact]
    public void FinishRelease_AfterManualDeletion_PrunesSoTheBranchCanBeReused()
    {
        using var bed = new TestBed(withTools: true);
        var (_, workspace, ctx) = WorktreeProject(bed);
        var lease = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, ctx.Run.Id);
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(ctx.Run.Id)!, RunStatus.Completed); return 0; });
        bed.Runtime.Workspaces.ReleaseStopped(lease.Id);
        Directory.Delete(lease.Path, recursive: true);

        bed.Runtime.WorkspaceIntegration.FinishRelease(lease.Id, discardChanges: false);
        var again = bed.Store.Write(s => bed.Runtime.Lifecycle.CreateRun(s, ctx.Agent, bed.Ticket(ctx.Run.TicketId), null, false)!);
        bed.Store.Write(s => { bed.Runtime.Lifecycle.SetStatus(s, s.Runs.Get(again.Id)!, RunStatus.Running); return 0; });
        var reused = bed.Runtime.Workspaces.AcquireWorktree(workspace.Id, again.Id);
        Assert.Equal(lease.Branch, reused.Branch);
        Assert.True(Directory.Exists(reused.Path));
    }

    private static (string Repo, Workspace Workspace, Core.Commands.RunContext Ctx) WorktreeProject(TestBed bed)
    {
        var repo = InitGitRepository(Path.Combine(bed.Root, "repository"));
        var trees = Path.Combine(bed.Root, "trees");
        Directory.CreateDirectory(trees);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(trees, true, true, false)],
                AllowedTools = ["WriteFile"], Version = 1,
            });
            return 0;
        });
        var ctx = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        return (repo, bed.Runtime.Workspaces.CreateWorktreeProject(team.Id, "Parallel", repo, trees), ctx);
    }

    private static void ApproveAndWrite(TestBed bed, Core.Commands.RunContext ctx, string path, string content)
    {
        var request = bed.Exec(ctx, "WriteFile", new { path, content });
        Assert.True(request.AwaitingApproval, request.ResultJson);
        bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);
        Assert.True(bed.CompleteApproved(ctx).Ok);
    }

    private static string InitGitRepository(string path)
    {
        Directory.CreateDirectory(path);
        Git(path, "init", "-q");
        File.WriteAllText(Path.Combine(path, "readme.txt"), "project");
        Git(path, "add", "readme.txt");
        Git(path, "-c", "user.name=Harness Test", "-c", "user.email=harness@example.invalid",
            "commit", "-q", "-m", "base");
        return path;
    }

    private static void Git(string path, params string[] args)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        } };
        process.StartInfo.ArgumentList.Add("-C");
        process.StartInfo.ArgumentList.Add(path);
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        Assert.True(process.WaitForExit(10_000), "git timeout");
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }
}
