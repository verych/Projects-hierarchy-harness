using System.Diagnostics;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 21: Git read tools work, dangerous commands do not exist, stage/commit go through the evaluator,
/// never take foreign staged changes, never run hooks or filters and move HEAD only by compare-and-swap.
/// Acceptance 13: 20.1 item 9; 12: 20 items 18-19.
/// </summary>
public sealed class GitToolsTests : IDisposable
{
    private readonly TestBed _bed = new(withTools: true);
    private readonly string _repo;

    public GitToolsTests()
    {
        _repo = Path.Combine(_bed.Root, "repo");
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a\n");
        Git("add", "a.txt");
        Git("commit", "-q", "-m", "init");
    }

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void ReadTools_Work_AndDangerousCommandsDoNotExist()
    {
        var ctx = Start();
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "changed\n");
        var status = Ok(_bed.Exec(ctx, "git_status", new { repo = _repo }));
        Assert.Contains(status.GetProperty("entries").EnumerateArray(), e => e.GetProperty("path").GetString() == "a.txt");
        Assert.Contains("+changed", Ok(_bed.Exec(ctx, "git_diff", new { repo = _repo })).GetProperty("diff").GetString());
        Assert.Equal("init", Ok(_bed.Exec(ctx, "git_log", new { repo = _repo })).GetProperty("commits")[0].GetProperty("subject").GetString());
        foreach (var op in new[] { "git_reset", "git_clean", "git_push", "git_rebase", "git_force_push" })
            Assert.False(_bed.Exec(ctx, op, new { repo = _repo }).Ok);
        Assert.DoesNotContain(Harness.Core.Tools.ToolCatalog.All, t => t.Name is "git_reset" or "git_clean" or "git_push" or "git_rebase");
    }

    [Fact]
    public void StageAndCommit_OnlyOwnChanges_WithoutHooks()
    {
        var ctx = Start();
        var marker = Path.Combine(_bed.Root, "hook-ran.txt");
        foreach (var hook in new[] { "pre-commit", "post-commit", "post-index-change", "reference-transaction" })
            File.WriteAllText(Path.Combine(_repo, ".git", "hooks", hook), $"#!/bin/sh\necho ran > '{marker.Replace('\\', '/')}'\n");
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b\n");
        Ok(_bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { "b.txt" } }));
        var commit = Ok(_bed.Exec(ctx, "git_commit", new { repo = _repo, message = "add b" }));
        Assert.Equal(commit.GetProperty("commit").GetString(), Git("rev-parse", "HEAD").Trim());
        Assert.False(File.Exists(marker), "a repository hook was executed");
        Assert.Contains("Harness-Agent", Git("log", "-1", "--format=%B"));
    }

    [Fact]
    public void ForeignStagedFile_IsNeverCommittedAutomatically()
    {
        var ctx = Start();
        File.WriteAllText(Path.Combine(_repo, "user.txt"), "user work\n");
        Git("add", "user.txt");
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b\n");
        Ok(_bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { "b.txt" } }));
        var commit = _bed.Exec(ctx, "git_commit", new { repo = _repo, message = "add b" });
        Assert.False(commit.Ok);
        Assert.Contains("user.txt", commit.ResultJson);
        Assert.Equal("init", Git("log", "-1", "--format=%s").Trim());
    }

    [Fact]
    public void Stage_RefusesSecretsOutsidePathsAndFilters()
    {
        var ctx = Start();
        File.WriteAllText(Path.Combine(_repo, ".env"), "TOKEN=1\n");
        Assert.Contains("секрет", _bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { ".env" } }).ResultJson);
        Assert.False(_bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { @"..\outside.txt" } }).Ok);
        Git("config", "filter.evil.clean", "cmd /c echo pwned");
        File.WriteAllText(Path.Combine(_repo, "c.txt"), "c\n");
        Assert.Contains("фильтры", _bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { "c.txt" } }).ResultJson);
        Assert.DoesNotContain("c.txt", Git("diff", "--cached", "--name-only"));
    }

    [Fact]
    public void TwoCommitsFromSameHead_SecondConflicts_AndExternalIndexChangeVoidsApproval()
    {
        var ctx = Start(Access.Ask);
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b\n");
        Ok(_bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { "b.txt" } }));
        Assert.True(_bed.Exec(ctx, "git_commit", new { repo = _repo, message = "one" }).AwaitingApproval);
        // The user moves the branch meanwhile: the approved commit must not land on top silently.
        Git("commit", "-q", "--allow-empty", "-m", "user commit");
        _bed.Runtime.Approvals.Decide(Assert.Single(_bed.Runtime.Approvals.Pending()).Id, true);
        var outcome = _bed.CompleteApproved(ctx);
        Assert.False(outcome.Ok);
        Assert.Contains("Conflict", outcome.ResultJson);
        Assert.Equal("user commit", Git("log", "-1", "--format=%s").Trim());
    }

    [Fact]
    public void CrashBeforeRefUpdate_IsReconciledAsNotApplied()
    {
        var ctx = Start();
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b\n");
        Ok(_bed.Exec(ctx, "git_stage", new { repo = _repo, paths = new[] { "b.txt" } }));
        _bed.Git!.BeforeRefUpdate = () => throw new InvalidOperationException("crash before update-ref");
        Assert.Throws<InvalidOperationException>(() => _bed.Exec(ctx, "git_commit", new { repo = _repo, message = "lost" }));
        var unknown = _bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)).Single(i => i.Tool == "git_commit");
        Assert.Equal(ToolInvocationState.OutcomeUnknown, unknown.State);
        Assert.Equal(ToolInvocationState.Failed, _bed.Runtime.Reconciler!.Reconcile(unknown.Id).State);
        Assert.Equal("init", Git("log", "-1", "--format=%s").Trim());
    }

    private RunContext Start(Access commit = Access.Allow)
    {
        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = agents["Root"].Id, Version = 1, Folders = [new FolderRule(_repo, Access.Allow, Access.Allow, Access.Deny)],
                Git = new GitRules { Read = true, Stage = Access.Allow, Commit = commit },
            });
            return 0;
        });
        return _bed.ActAs(agents["Root"], _bed.StartTask(team));
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _repo };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return output;
    }

    private static JsonElement Ok(CommandOutcome outcome)
    {
        Assert.True(outcome.Ok, outcome.ResultJson);
        return JsonDocument.Parse(outcome.ResultJson).RootElement;
    }
}
