using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Teams;
using Harness.Core.Tickets;

namespace Harness.Core.Tests;

public sealed class RulesTests
{
    private static readonly Guid Team = Guid.NewGuid();

    private static Agent A(string name, Agent? parent = null) =>
        new() { Id = Guid.NewGuid(), TeamId = Team, ParentId = parent?.Id, Name = name };

    [Fact]
    public void ValidateMove_RejectsCycleSelfRootAndOtherTeam()
    {
        var root = A("root");
        var lead = A("lead", root);
        var dev = A("dev", lead);
        var other = new Agent { Id = Guid.NewGuid(), TeamId = Guid.NewGuid(), Name = "x" };
        var all = new[] { root, lead, dev };
        Assert.NotNull(TreeRules.ValidateMove(all, lead, dev));
        Assert.NotNull(TreeRules.ValidateMove(all, lead, lead));
        Assert.NotNull(TreeRules.ValidateMove(all, root, dev));
        Assert.NotNull(TreeRules.ValidateMove(all, dev, other));
        Assert.Null(TreeRules.ValidateMove(all, dev, root));
    }

    [Fact]
    public void ValidateTeam_DetectsTwoRootsAndCycles()
    {
        var root = A("root");
        var team = new Team { Id = Team, RootAgentId = root.Id };
        var second = A("second");
        Assert.NotNull(TreeRules.ValidateTeam(team, [root, second]));
        var x = A("x", root);
        var y = A("y", x);
        x.ParentId = y.Id; // corrupted cycle
        Assert.NotNull(TreeRules.ValidateTeam(team, [root, x, y]));
    }

    [Fact]
    public void Subtree_HandlesVeryDeepTrees()
    {
        var list = new List<Agent> { A("root") };
        for (var i = 0; i < 50_000; i++)
            list.Add(A("n" + i, list[^1]));
        Assert.Equal(list.Count, TreeRules.Subtree(list, list[0].Id).Count);
    }

    [Theory]
    [InlineData(TicketStatus.Done, TicketStatus.Assigned, false)]
    [InlineData(TicketStatus.Cancelled, TicketStatus.InProgress, false)]
    [InlineData(TicketStatus.InProgress, TicketStatus.Review, true)]
    [InlineData(TicketStatus.Review, TicketStatus.Done, true)]
    [InlineData(TicketStatus.Assigned, TicketStatus.Done, false)]
    [InlineData(TicketStatus.Blocked, TicketStatus.Review, true)]
    public void TicketTransitionTable(TicketStatus from, TicketStatus to, bool allowed) =>
        Assert.Equal(allowed, TicketTransitions.IsAllowed(from, to));

    [Fact]
    public void TicketRole_GivesNothingForKinshipOrKnownId()
    {
        var mgr = Guid.NewGuid();
        var dev = Guid.NewGuid();
        var t = new Ticket { Id = Guid.NewGuid(), Origin = TicketOrigin.Agent, CreatedByAgentId = mgr, AssignedToAgentId = dev };
        Assert.Equal(TicketRole.Creator, TicketAccess.RoleOf(mgr, t));
        Assert.Equal(TicketRole.Assignee, TicketAccess.RoleOf(dev, t));
        Assert.Equal(TicketRole.None, TicketAccess.RoleOf(Guid.NewGuid(), t));
    }

    [Fact]
    public void Payload_RejectsUnknownFieldsAndWrongTypes()
    {
        var p = new Payload(JsonSerializer.SerializeToElement(new { text = "a", senderAgentId = "x" }));
        p.Str("text");
        Assert.Throws<HarnessException>(p.NoOtherFields);
        var q = new Payload(JsonSerializer.SerializeToElement(new { ticketId = 5 }));
        Assert.Throws<HarnessException>(() => q.Id("ticketId"));
    }

    [Fact]
    public void ModelSettings_UnknownCapabilitiesAllowOnlyDefault()
    {
        Assert.Empty(ModelSettingsValidator.Validate("m", new ModelSettings(), null));
        Assert.NotEmpty(ModelSettingsValidator.Validate("m", new ModelSettings { ReasoningEffort = "high" }, null));
        var caps = new ProviderCapabilities
        {
            Models = [new ModelCapability { Id = "m", ReasoningEfforts = ["low", "high"] }],
        };
        Assert.Empty(ModelSettingsValidator.Validate("m", new ModelSettings { ReasoningEffort = "high" }, caps));
        Assert.NotEmpty(ModelSettingsValidator.Validate("m", new ModelSettings { Thinking = "enabled" }, caps));
        Assert.NotEmpty(ModelSettingsValidator.Validate("m", new ModelSettings { Temperature = 0.5 }, caps));
        Assert.NotEmpty(ModelSettingsValidator.Validate("unknown", new ModelSettings(), caps));
    }

    [Fact]
    public void Budget_ExhaustedReasons()
    {
        var b = new RootBudget { MaxRuns = 2, MaxTickets = 5, MaxRetries = 1, UsedRuns = 2 };
        Assert.Contains("запусков", b.ExhaustedReason(DateTime.UtcNow));
        b.UsedRuns = 0;
        b.Deadline = DateTime.UtcNow.AddMinutes(-1);
        Assert.Contains("срок", b.ExhaustedReason(DateTime.UtcNow));
    }

    [Fact]
    public void Backoff_IsBoundedAndRespectsRetryAfter()
    {
        var now = DateTime.UtcNow;
        Assert.True(Runtime.FailureHandler.NextAttempt(now, 30, null, 60) <= now.AddSeconds(73));
        var retryAfter = now.AddMinutes(10);
        Assert.Equal(retryAfter, Runtime.FailureHandler.NextAttempt(now, 0, retryAfter, 60));
    }
}
