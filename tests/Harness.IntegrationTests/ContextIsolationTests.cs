using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 05 exit: distinguishable private markers of A and B never mix, before and after compaction,
/// restart or provider change; sessions are owned by exactly one agent; overflow blocks clearly.
/// </summary>
public sealed class ContextIsolationTests
{
    private static readonly ProviderProfile ClaudeProfile = new()
    {
        Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "fake", IsConfirmed = true, MaxConcurrency = 4,
    };

    [Fact]
    public async Task PrivateMarkers_NeverReachAnotherAgent()
    {
        var seen = new System.Collections.Concurrent.ConcurrentBag<(Guid Agent, string Text)>();
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct)
        {
            seen.Add((r.AgentId, r.SystemPrompt + string.Join("\n", r.Messages.Select(m => m.Content))));
            return Harness.Providers.Test.DemoBehavior.RespondAsync(r, ct);
        }
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam("Lead/DevA", "Lead/DevB");
        bed.SetInstructions(a["DevA"], "MARKER-A-PRIVATE");
        bed.SetInstructions(a["DevB"], "MARKER-B-PRIVATE");
        bed.SetInstructions(a["Lead"], "MARKER-LEAD-PRIVATE");
        bed.Store.Write(s =>
        {
            s.History.UpsertMemory(new AgentMemory(Guid.NewGuid(), a["DevA"].Id, "MEMORY-A", s.Now));
            return 0;
        });
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);

        Assert.Contains(seen, x => x.Agent == a["DevA"].Id && x.Text.Contains("MARKER-A-PRIVATE") && x.Text.Contains("MEMORY-A"));
        Assert.DoesNotContain(seen, x => x.Agent != a["DevA"].Id && (x.Text.Contains("MARKER-A-PRIVATE") || x.Text.Contains("MEMORY-A")));
        Assert.DoesNotContain(seen, x => x.Agent != a["DevB"].Id && x.Text.Contains("MARKER-B-PRIVATE"));
        Assert.DoesNotContain(seen, x => x.Agent != a["Lead"].Id && x.Text.Contains("MARKER-LEAD-PRIVATE"));
        // The global runtime log is never part of a model input.
        Assert.DoesNotContain(seen, x => x.Text.Contains("Пользователь поручил:"));
    }

    [Fact]
    public async Task Sessions_AreOwnedByOneAgent_AndResumeOnlyItsOwn()
    {
        var fake = new FakeResumableProvider();
        using var bed = new TestBed(extraProviders: [fake]);
        bed.Store.Write(s => { s.Settings.UpsertProfile(ClaudeProfile); return 0; });
        var (team, a) = bed.BuildTeam("DevA", "DevB");
        foreach (var name in new[] { "Root", "DevA", "DevB" })
            bed.Configure(a[name], u => u with { ProviderId = ProviderIds.Claude, ProfileId = ClaudeProfile.Id, ModelId = "fam-a-small" });
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);

        var bySession = fake.Requests.GroupBy(r => r.ResumeSessionId ?? r.NewSessionId).ToList();
        Assert.All(bySession, g => Assert.Single(g.Select(r => r.AgentId).Distinct()));
        Assert.Contains(fake.Requests, r => r.AgentId == a["Root"].Id && r.ResumeSessionId is not null);
        var sessions = bed.Store.Read(s => s.Runs.ListSessions(a["Root"].Id));
        Assert.All(fake.Requests.Where(r => r.ResumeSessionId is not null && r.AgentId == a["Root"].Id),
            r => Assert.Contains(sessions, x => x.ProviderSessionId == r.ResumeSessionId));
    }

    [Fact]
    public async Task ModelFamilyChange_StartsNewSession_KeepsLogicalHistory()
    {
        var fake = new FakeResumableProvider();
        using var bed = new TestBed(extraProviders: [fake]);
        bed.Store.Write(s => { s.Settings.UpsertProfile(ClaudeProfile); return 0; });
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with { ProviderId = ProviderIds.Claude, ProfileId = ClaudeProfile.Id, ModelId = "fam-a-small" });
        var first = bed.StartTask(team, "первая задача MARK-1");
        await bed.DrainAsync();

        // The same task goes on with another model family: a new provider session, the task history stays.
        bed.Configure(a["Root"], u => u with { ModelId = "fam-b" });
        bed.Runtime.Runs.ReturnRoot(first.Id, "доработай");
        await bed.DrainAsync();

        var last = fake.Requests.Last(r => r.AgentId == a["Root"].Id);
        Assert.Equal("fam-b", last.ModelId);
        var newSessionStart = fake.Requests.First(r => r.AgentId == a["Root"].Id && r.ModelId == "fam-b");
        Assert.Null(newSessionStart.ResumeSessionId);
        Assert.Contains(newSessionStart.Messages, m => m.Content.Contains("MARK-1")); // logical history kept
        var sessions = bed.Store.Read(s => s.Runs.ListSessions(a["Root"].Id));
        Assert.Contains(sessions, s => s.ModelKey == "fam-a" && s.State == "Superseded");
        Assert.Contains(sessions, s => s.ModelKey == "fam-b" && s.State == "Active");
    }

    [Fact]
    public async Task Compaction_IsPersonal_WithProvenance()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("DevA", "DevB");
        bed.SetInstructions(a["DevB"], "MARKER-B-PRIVATE");
        // The limit leaves room for one round of the task next to the system prompt with capability cards, not for three.
        bed.Configure(a["Root"], u => u with { Context = u.Context with { ContextLimitTokens = 6000, ReserveForResponseTokens = 200, KeepRecentEntries = 2 } });
        var t = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("задача", new string('я', 4500), "готово"));
        await bed.DrainAsync();
        for (var i = 0; i < 2; i++)
        {
            bed.Runtime.Runs.ReturnRoot(t.Id, $"замечания {i}: " + new string('ю', 4500));
            await bed.DrainAsync();
        }
        var summaries = bed.Store.Read(s => s.History.ListSummaries(a["Root"].Id));
        Assert.NotEmpty(summaries);
        Assert.All(summaries, s => Assert.True(s.CoversToEntryId >= s.CoversFromEntryId));
        Assert.DoesNotContain(summaries, s => s.Content.Contains("MARKER-B-PRIVATE"));
        Assert.Empty(bed.Store.Read(s => s.History.ListSummaries(a["DevA"].Id)));
        Assert.NotEmpty(bed.Events(EventTypes.ContextCompacted));
    }

    [Fact]
    public async Task ContextOverflowWithoutCompression_BlocksWithClearReason()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with
        {
            Instructions = new string('ж', 3000),
            Context = u.Context with { ContextLimitTokens = 500, CompressionEnabled = false },
        });
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(root.Id).Status);
        var failure = Assert.Single(bed.Store.Read(s => s.Runs.ListFailures(a["Root"].Id, null, 5)));
        Assert.Contains("сжатие отключено", failure.Evidence);
        Assert.Single(bed.Runs(a["Root"].Id)); // no endless chain of attempts
    }
}
