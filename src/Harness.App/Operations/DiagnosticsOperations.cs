using System.Text.Json;
using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.App.Operations;

/// <summary>
/// Diagnostic export: versions, runs, failures and the masked runtime log. Private conversations and
/// personal histories are excluded unless the user explicitly asks; secrets are masked in any case.
/// </summary>
public sealed class DiagnosticsOperations(HarnessRuntime rt, string exportRoot)
{
    public void Register(BridgeDispatcher d) => d.Register("diagnostics.export", p =>
    {
        var team = p.OptId("teamId");
        var includePrivate = p.OptBool("includePrivate", false);
        p.NoOtherFields();
        return new { path = Export(team, includePrivate) };
    });

    public string Export(Guid? teamId, bool includePrivate)
    {
        Directory.CreateDirectory(exportRoot);
        var path = Path.Combine(exportRoot, $"diagnostics-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        var data = rt.Store.Read(s => new
        {
            app = SystemOperations.Version,
            exportedAtUtc = DateTime.UtcNow,
            includePrivate,
            writeFault = rt.Store.WriteFault,
            limits = rt.Limits,
            profiles = s.Settings.ListProfiles().Select(x => new { x.Id, x.ProviderId, x.Name, x.Settings, hasSecret = x.SecretRef is not null, x.Capabilities }),
            availability = s.Settings.ListAvailability(),
            events = AllEvents(s, teamId).Select(EventDto.From),
            runs = s.Runs.ListNonTerminal().Select(RunDto.From),
            failures = s.Runs.ListFailures(null, null, 1000),
            privateHistory = includePrivate && teamId is { } t
                ? s.Teams.ListAgents(t, true).ToDictionary(a => a.Id.ToString(), a => s.History.List(a.Id, 0, 5000))
                : null,
        });
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions(BridgeDispatcher.Json) { WriteIndented = true });
        File.WriteAllText(path, rt.Masker.Apply(json));
        return path;
    }

    private static IEnumerable<RuntimeEvent> AllEvents(IDataSession s, Guid? teamId)
    {
        long cursor = 0;
        while (true)
        {
            var page = s.Events.Query(new EventQuery { TeamId = teamId, AfterSequence = cursor, MaxDetail = EventDetail.Diagnostic, IncludeHeartbeat = true, Limit = 200 });
            if (page.Count == 0)
                yield break;
            foreach (var e in page)
                yield return e;
            cursor = page[^1].Sequence;
        }
    }
}
