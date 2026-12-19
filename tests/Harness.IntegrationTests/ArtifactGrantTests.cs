using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Harness.Core.Model;
using static Harness.IntegrationTests.TicketFlowTests;

namespace Harness.IntegrationTests;

public sealed class ArtifactGrantTests
{
    [Fact]
    public void ExplicitShare_GrantsOnlyTheRecipient_AndVersionsSnapshots()
    {
        using var bed = new TestBed();
        var (team, agents) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var dev1Ticket = Delegate(bed, agents["Root"], root, agents["Dev1"]);
        var dev2Ticket = Delegate(bed, agents["Root"], root, agents["Dev2"]);
        var dev1 = bed.ActAs(agents["Dev1"], bed.Ticket(dev1Ticket));
        var dev2 = bed.ActAs(agents["Dev2"], bed.Ticket(dev2Ticket));
        var manager = bed.ActAs(agents["Root"], bed.Ticket(root.Id));

        var first = bed.Exec(dev1, "ShareArtifact", new { recipient = "manager", name = "result.txt", content = "version one" });
        Assert.True(first.Ok, first.ResultJson);
        using var firstJson = JsonDocument.Parse(first.ResultJson);
        var firstId = firstJson.RootElement.GetProperty("artifactId").GetGuid();
        Assert.Equal(1, firstJson.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("version one"))),
            firstJson.RootElement.GetProperty("sha256").GetString());

        Assert.False(bed.Exec(dev2, "ReadArtifact", new { artifactId = firstId }).Ok);
        var managerRead = bed.Exec(manager, "ReadArtifact", new { artifactId = firstId });
        Assert.True(managerRead.Ok, managerRead.ResultJson);
        using var readJson = JsonDocument.Parse(managerRead.ResultJson);
        Assert.Equal("version one", readJson.RootElement.GetProperty("content").GetString());

        var second = bed.Exec(dev1, "ShareArtifact", new { recipient = "manager", name = "result.txt", content = "version two" });
        Assert.True(second.Ok, second.ResultJson);
        using var secondJson = JsonDocument.Parse(second.ResultJson);
        Assert.Equal(2, secondJson.RootElement.GetProperty("version").GetInt32());
        Assert.NotEqual(firstId, secondJson.RootElement.GetProperty("artifactId").GetGuid());
        Assert.True(bed.Exec(manager, "ReadArtifact", new { artifactId = firstId }).Ok);
        Assert.Equal(2, bed.Store.Read(s => s.Tools.ListArtifactsByTicket(dev1Ticket).Count));
    }

    [Fact]
    public void ShareToAssignee_WakesTheSubordinate_ShareToManagerOnlyLeavesANote()
    {
        using var bed = new TestBed();
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var devTicket = Delegate(bed, agents["Root"], root, agents["Dev"]);
        var manager = bed.ActAs(agents["Root"], bed.Ticket(root.Id));
        var before = bed.Store.Read(s => s.Messages.ListPendingFor(agents["Dev"].Id).Count);

        // The subordinate asked for the draft and waits; the material comes as an artifact, and that must wake it.
        Assert.True(bed.Exec(manager, "ShareArtifact", new { recipient = "assignee", ticketId = devTicket, name = "draft.md", content = "черновик" }).Ok);
        Assert.Equal(before + 1, bed.Store.Read(s => s.Messages.ListPendingFor(agents["Dev"].Id).Count));
        Assert.Contains(bed.Store.Read(s => s.Messages.ListByTicket(devTicket)), m => m.Kind == MessageKind.Info && m.Body.Contains("draft.md"));

        var dev = bed.ActAs(agents["Dev"], bed.Ticket(devTicket));
        var managerPending = bed.Store.Read(s => s.Messages.ListPendingFor(agents["Root"].Id).Count);
        Assert.True(bed.Exec(dev, "ShareArtifact", new { recipient = "manager", name = "notes.md", content = "заметки" }).Ok);
        Assert.Equal(managerPending, bed.Store.Read(s => s.Messages.ListPendingFor(agents["Root"].Id).Count));
        Assert.Contains(bed.Store.Read(s => s.Messages.ListByTicket(devTicket)), m => m.Kind == MessageKind.Info && m.Body.Contains("notes.md"));
    }

    [Fact]
    public void FileRead_DoesNotAutomaticallyExportAnArtifact()
    {
        using var bed = new TestBed(withTools: true);
        var (team, agents) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ticketId = Delegate(bed, agents["Root"], root, agents["Dev"]);
        var folder = Path.Combine(bed.Root, "shared");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "private.txt"), "private content");
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new LegacyPolicy
            {
                AgentId = agents["Dev"].Id, Directories = [new DirectoryGrant(folder, true, false, false)],
                AllowedTools = ["ReadFile"], Version = 1,
            });
            return 0;
        });
        var dev = bed.ActAs(agents["Dev"], bed.Ticket(ticketId));
        Assert.True(bed.Exec(dev, "ReadFile", new { path = "private.txt" }).Ok);
        Assert.Empty(bed.Store.Read(s => s.Tools.ListArtifactsByTicket(ticketId)));
        Assert.False(bed.Exec(dev, "ReadArtifact", new { artifactId = Guid.NewGuid() }).Ok);
    }
}
