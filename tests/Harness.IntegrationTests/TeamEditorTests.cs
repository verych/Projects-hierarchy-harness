using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Teams;

namespace Harness.IntegrationTests;

/// <summary>Stage 03 exit: four levels, 20 agents, cycles, other team, independent settings, private data not copied.</summary>
public sealed class TeamEditorTests
{
    [Fact]
    public void FourLevelsAndTwentyAgents_SurviveReopen()
    {
        using var bed = new TestBed();
        var paths = new List<string> { "PM/TechLead/BackendLead/Dev1", "PM/TechLead/FrontendLead/Dev2" };
        for (var i = 0; i < 15; i++)
            paths.Add($"PM/TechLead/BackendLead/Extra{i}");
        var (team, agents) = bed.BuildTeam([.. paths]);
        Assert.True(agents.Count >= 20);

        var reopened = new Storage.SqliteHarnessStore(bed.Data.DatabasePath);
        reopened.Initialize(bed.Data.BackupDirectory);
        var loaded = reopened.Read(s => s.Teams.ListAgents(team.Id, false));
        Assert.Equal(agents.Count, loaded.Count);
        Assert.Null(TreeRules.ValidateTeam(reopened.Read(s => s.Teams.GetTeam(team.Id))!, loaded));
        Assert.Equal(agents["BackendLead"].Id, loaded.Single(a => a.Name == "Dev1").ParentId);
    }

    [Fact]
    public void MoveToOwnDescendant_IsRejected()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("PM/TechLead/Dev");
        var ex = Assert.Throws<HarnessException>(() => bed.Runtime.Teams.MoveAgent(a["PM"].Id, a["Dev"].Id));
        Assert.Contains("цикл", ex.Message);
        Assert.NotNull(bed.Runtime.Teams.CheckMove(a["PM"].Id, a["Dev"].Id));
    }

    [Fact]
    public void MoveToAnotherTeam_IsRejected()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A");
        var (_, b) = bed.BuildTeam("B");
        var ex = Assert.Throws<HarnessException>(() => bed.Runtime.Teams.MoveAgent(a["A"].Id, b["B"].Id));
        Assert.Contains("другой команды", ex.Message);
    }

    [Fact]
    public void RootCannotBeMovedOrDeletedAlone()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("A");
        Assert.Throws<HarnessException>(() => bed.Runtime.Teams.MoveAgent(team.RootAgentId, a["A"].Id));
        Assert.Throws<HarnessException>(() => bed.Runtime.Teams.ArchiveAgent(team.RootAgentId, withSubtree: true));
    }

    [Fact]
    public void ValidMove_ChangesParentAndTeamVersion()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("A/X", "B");
        var before = bed.Store.Read(s => s.Teams.GetTeam(team.Id))!.Version;
        bed.Runtime.Teams.MoveAgent(a["X"].Id, a["B"].Id);
        Assert.Equal(a["B"].Id, bed.Store.Read(s => s.Teams.GetAgent(a["X"].Id))!.ParentId);
        Assert.True(bed.Store.Read(s => s.Teams.GetTeam(team.Id))!.Version > before);
    }

    [Fact]
    public void ArchiveWithReparent_MovesDirectChildrenUp_AndKeepsHistory()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev1", "Lead/Dev2");
        bed.Runtime.Teams.ArchiveAgent(a["Lead"].Id, withSubtree: false);
        var all = bed.Store.Read(s => s.Teams.ListAgents(team.Id, includeArchived: true));
        Assert.True(all.Single(x => x.Id == a["Lead"].Id).IsArchived);
        Assert.All(all.Where(x => x.Name.StartsWith("Dev")), d => Assert.Equal(team.RootAgentId, d.ParentId));
    }

    [Fact]
    public void ArchiveSubtree_ArchivesEveryone_NoPhysicalDelete()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev1/Intern");
        bed.Runtime.Teams.ArchiveAgent(a["Lead"].Id, withSubtree: true);
        var all = bed.Store.Read(s => s.Teams.ListAgents(team.Id, includeArchived: true));
        Assert.Equal(4, all.Count);
        Assert.Equal(3, all.Count(x => x.IsArchived));
    }

    [Fact]
    public void Settings_AreIndependentPerAgent_AndVersioned()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A", "B");
        var before = bed.Store.Read(s => s.Teams.GetAgent(a["B"].Id))!;
        var updated = bed.Runtime.Teams.UpdateAgent(Update(a["A"], m => m with { ReasoningEffort = "high", Temperature = 0.3 }));
        Assert.Equal(2, updated.ConfigVersion);
        var b = bed.Store.Read(s => s.Teams.GetAgent(a["B"].Id))!;
        Assert.Null(b.Model.ReasoningEffort);
        Assert.Equal(before.ConfigVersion, b.ConfigVersion);
    }

    [Fact]
    public void UnsupportedReasoningValue_IsRejectedWithExplanation()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A");
        var ex = Assert.Throws<HarnessException>(() =>
            bed.Runtime.Teams.UpdateAgent(Update(a["A"], m => m with { ReasoningEffort = "ultra" })));
        Assert.Contains("не поддерживается", ex.Message);
    }

    [Fact]
    public void StaleConfigVersion_IsAConflict()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A");
        bed.Runtime.Teams.UpdateAgent(Update(a["A"], m => m));
        var ex = Assert.Throws<HarnessException>(() => bed.Runtime.Teams.UpdateAgent(Update(a["A"], m => m)));
        Assert.Equal("Conflict", ex.Code);
    }

    [Fact]
    public void Duplicate_CopiesSettingsOnly()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A");
        bed.SetInstructions(a["A"], "секретные инструкции A");
        bed.Store.Write(s =>
        {
            s.History.UpsertMemory(new AgentMemory(Guid.NewGuid(), a["A"].Id, "личная память A", s.Now));
            s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = a["A"].Id, Git = new GitRules { Read = true }, Version = 1 });
            return 0;
        });
        var copy = bed.Runtime.Teams.DuplicateSettings(a["A"].Id);
        Assert.Equal("секретные инструкции A", copy.Instructions);
        Assert.Null(bed.Store.Read(s => s.History.GetMemory(copy.Id)));
        var copied = bed.Store.Read(s => s.Settings.GetPolicy(copy.Id));
        Assert.False(copied.Git.Read);
        Assert.Empty(copied.Folders);
        Assert.Empty(bed.Store.Read(s => s.Runs.ListSessions(copy.Id)));
    }

    [Fact]
    public void HundredNodes_AndDeepTree_HaveNoArtificialLimit()
    {
        using var bed = new TestBed();
        var team = bed.Runtime.Teams.CreateTeam("Большая");
        var parent = team.RootAgentId;
        for (var i = 0; i < 100; i++)
            parent = bed.Runtime.Teams.AddAgent(parent, $"Узел {i}", "Роль").Id; // a 100-deep chain
        var agents = bed.Store.Read(s => s.Teams.ListAgents(team.Id, false));
        Assert.Equal(101, agents.Count);
        Assert.Equal(101, TreeRules.Subtree(agents, team.RootAgentId).Count);
    }

    private static AgentUpdate Update(Agent a, Func<ModelSettings, ModelSettings> model) => new()
    {
        AgentId = a.Id, ExpectedConfigVersion = 1, Name = a.Name, Role = a.Role, ProviderId = a.ProviderId,
        ModelId = a.ModelId, Model = model(a.Model), Run = a.Run, Context = a.Context, IsEnabled = true,
    };
}
