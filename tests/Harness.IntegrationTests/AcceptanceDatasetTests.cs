using System.Diagnostics;
using Harness.Core;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 14.1/14.7 groundwork: a reproducible dataset (four levels, twenty agents, a 100-node UI tree,
/// 50 000 events, privacy markers, two project folders) plus server-side feed measurements. The UI-side
/// p95 (canvas, rendering) needs the running app and is verified manually per 09-acceptance.
/// </summary>
public sealed class AcceptanceDatasetTests
{
    private const int EventCount = 50_000;

    [Fact]
    public async Task Dataset_IsReproducible_AndFeedQueriesStayWithinBudget()
    {
        using var bed = new TestBed(withTools: true);
        var (team, agents) = BuildAcceptanceTeam(bed);
        Assert.Equal(21, agents.Count); // root + 20
        var uiTeam = bed.Runtime.Teams.CreateTeam("UI-нагрузка", "Корень", "Заказчик");
        Assert.Equal(100, BuildUiTree(bed, uiTeam));

        // Privacy markers inside one agent's logical history; no other agent may ever see them (04/05).
        var dev1 = agents["Младший1"];
        bed.Store.Write(s =>
        {
            s.History.Insert(new AgentHistoryEntry
            {
                Id = 0, AgentId = dev1.Id, Kind = HistoryKind.Note,
                Content = "MARKER-ALPHA-7f3a9: приватная заметка исполнителя", CreatedAt = s.Now,
            });
            return 0;
        });

        var repo1 = InitRepo(Path.Combine(bed.Root, "project-one"));
        var repo2 = InitRepo(Path.Combine(bed.Root, "project-two"));
        bed.Runtime.Workspaces.CreateShared(team.Id, "Проект-1", repo1);
        bed.Runtime.Workspaces.CreateShared(team.Id, "Проект-2", repo2);
        Assert.Equal(2, bed.Runtime.Workspaces.List(team.Id).Count);

        FillEvents(bed, team.Id);
        var total = bed.Store.Read(s => s.Events.MaxSequence());
        Assert.True(total >= EventCount, $"событий {total}, ожидалось не менее {EventCount}");

        // Feed measurements (spec 09: p95 ≤ 1 s for a page of ≤ 200 events; 30 repeats after warm-up).
        var page = await Measure(bed, () => bed.Store.Read(s => s.Events.Query(new EventQuery
        { TeamId = team.Id, Limit = 200 })));
        var filtered = await Measure(bed, () => bed.Store.Read(s => s.Events.Query(new EventQuery
        { TeamId = team.Id, Types = [EventTypes.ToolStarted, EventTypes.ToolFinished], Limit = 200 })));
        var search = await Measure(bed, () => bed.Store.Read(s => s.Events.Query(new EventQuery
        { TeamId = team.Id, Search = "Младший1", Limit = 200 })));
        Assert.True(page < 1000, $"первая страница p95={page:F0} мс");
        Assert.True(filtered < 1000, $"фильтр p95={filtered:F0} мс");
        Assert.True(search < 1000, $"поиск p95={search:F0} мс");

        // Privacy markers never leak into the shared feed the user sees.
        var feed = bed.Store.Read(s => s.Events.Query(new EventQuery { TeamId = team.Id, Limit = 500 }));
        Assert.DoesNotContain(feed, e => e.Summary.Contains("MARKER-ALPHA"));
        // A page is never larger than the spec allows.
        Assert.True(page > 0);
    }

    private static (Team Team, Dictionary<string, Agent> Agents) BuildAcceptanceTeam(TestBed bed)
    {
        // Four levels, twenty employees: 5 × (менеджер -> ведущий -> старший -> младший).
        var paths = new List<string>();
        for (var i = 1; i <= 5; i++)
            paths.Add($"Менеджер{i}/Ведущий{i}/Старший{i}/Младший{i}");
        return bed.BuildTeam(paths.ToArray());
    }

    private static int BuildUiTree(TestBed bed, Team team)
    {
        var root = bed.Store.Read(s => s.Teams.GetAgent(team.RootAgentId))!;
        var count = 1;
        var frontier = new List<Agent> { root };
        while (count < 100)
        {
            var next = new List<Agent>();
            foreach (var parent in frontier)
            {
                for (var k = 0; k < 3 && count < 100; k++)
                {
                    next.Add(bed.Runtime.Teams.AddAgent(parent.Id, $"Узел-{count}", "роль"));
                    count++;
                }
            }
            frontier = next;
        }
        return count;
    }

    private static void FillEvents(TestBed bed, Guid teamId)
    {
        bed.Store.Write(s =>
        {
            for (var i = 0; i < EventCount; i += 500)
            {
                for (var j = 0; j < 500; j++)
                {
                    var agent = (i + j) % 20 + 1;
                    bed.Runtime.Log.Emit(s, new EventScope(teamId), EventTypes.AgentWorking,
                        $"Сотрудник Младший{agent}: шаг {i + j}, состояние работы обновлено",
                        EventSeverity.Info, EventDetail.Brief, details: new { step = i + j });
                }
            }
            return 0;
        });
    }

    private static async Task<double> Measure(TestBed bed, Func<IReadOnlyList<RuntimeEvent>> query)
    {
        var samples = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            var result = query();
            sw.Stop();
            Assert.True(result.Count <= 200);
            if (i >= 10) samples.Add(sw.Elapsed.TotalMilliseconds); // warm-up excluded
            await Task.Yield();
        }
        samples.Sort();
        return samples[(int)(samples.Count * 0.95)];
    }

    private static string InitRepo(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "readme.txt"), "project");
        Run(path, "init", "-q");
        Run(path, "add", "readme.txt");
        Run(path, "-c", "user.name=Harness Test", "-c", "user.email=harness@example.invalid", "commit", "-q", "-m", "base");
        return path;
    }

    private static void Run(string path, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { RedirectStandardError = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(path);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = System.Diagnostics.Process.Start(psi)!;
        Assert.True(p.WaitForExit(20_000));
        Assert.Equal(0, p.ExitCode);
    }
}
