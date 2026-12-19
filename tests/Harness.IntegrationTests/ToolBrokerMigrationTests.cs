using Harness.Core;
using Harness.Core.Model;
using Harness.Providers.Test;
using Harness.Storage;
using Microsoft.Data.Sqlite;

namespace Harness.IntegrationTests;

public sealed class ToolBrokerMigrationTests
{
    [Fact]
    public void VersionFive_UpgradesToPolicyV2WithoutGrantExpansion_AndExpiresUnreplayableApprovals()
    {
        using var data = new DataDirectory(Path.Combine(Path.GetTempPath(), "hh-tests", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(data.Root);
        using (var connection = new SqliteConnection($"Data Source={data.DatabasePath};Pooling=False"))
        {
            connection.Open();
            MigrationRunner.Apply(connection, data.BackupDirectory, targetVersion: 5);
        }
        var store = new SqliteHarnessStore(data.DatabasePath);
        using var runtime = new HarnessRuntime(store, [new ScriptedProvider()], Path.Combine(data.Root, "agents"));
        var team = runtime.Teams.CreateTeam("Before upgrade");
        var ticket = runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Task", "Description", "Done"));
        var worker = runtime.Teams.AddAgent(team.RootAgentId, "Worker", "dev");
        var lister = runtime.Teams.AddAgent(team.RootAgentId, "Lister", "dev");
        var run = store.Write(s =>
        {
            var agent = s.Teams.GetAgent(team.RootAgentId)!;
            return runtime.Lifecycle.CreateRun(s, agent, s.Tickets.Get(ticket.Id)!, null, false)!;
        });
        var folder = System.Text.Json.JsonEncodedText.Encode(@"C:\Legacy\Project").ToString();
        void LegacyPolicy(SqliteConnection c, Guid agent, string tools, long version) => c.Exec(null,
            "INSERT INTO PermissionPolicy (AgentId, DirectoriesJson, AllowedToolsJson, Version) VALUES ($a, $d, $t, $v)",
            ("$a", agent), ("$d", "[{\"path\":\"" + folder + "\",\"read\":true,\"write\":true,\"execute\":true}]"),
            ("$t", tools), ("$v", version));
        var invocationId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        using (var connection = new SqliteConnection($"Data Source={data.DatabasePath};Pooling=False"))
        {
            connection.Open();
            LegacyPolicy(connection, team.RootAgentId, "[\"ReadFile\"]", 7);
            LegacyPolicy(connection, worker.Id, "[\"ListFiles\",\"ReadFile\",\"WriteFile\"]", 3);
            LegacyPolicy(connection, lister.Id, "[\"ListFiles\"]", 2);
            connection.Exec(null, "INSERT INTO ToolInvocation (Id, RunId, AgentId, TicketId, AssignmentEpoch, Tool, " +
                "SafeArgsJson, ArgsHash, State, CreatedAt) VALUES ($id,$run,$agent,$ticket,1,'WriteFile','{}','old','Started',$at)",
                ("$id", invocationId), ("$run", run.Id), ("$agent", team.RootAgentId), ("$ticket", ticket.Id), ("$at", DateTime.UtcNow));
            connection.Exec(null, "INSERT INTO Approval (Id, RunId, AgentId, TicketId, AssignmentEpoch, Tool, ArgsHash, " +
                "Description, Preview, State, CreatedAt, ExpiresAt) " +
                "VALUES ($id,$run,$agent,$ticket,1,'WriteFile','old','Legacy','preview','Approved',$at,$expires)",
                ("$id", approvalId), ("$run", run.Id), ("$agent", team.RootAgentId), ("$ticket", ticket.Id),
                ("$at", DateTime.UtcNow), ("$expires", DateTime.UtcNow.AddHours(1)));
        }

        store.Initialize(data.BackupDirectory);

        Assert.NotNull(store.LastBackupPath);
        var policy = store.Read(s => s.Settings.GetPolicy(team.RootAgentId));
        Assert.Equal(8, policy.Version); // bumped: bindings and decisions under the old rules are stale
        var root = Assert.Single(policy.Folders);
        Assert.Equal((Access.Allow, Access.Deny, Access.Deny), (root.Read, root.Write, root.Delete));
        Assert.Equal(ExecutionMode.BrokerOnly, policy.Mode);
        Assert.False(policy.Git.Read);
        Assert.Empty(policy.ShellProfiles); // the old Execute flag never becomes a shell profile
        var writer = Assert.Single(store.Read(s => s.Settings.GetPolicy(worker.Id)).Folders);
        Assert.Equal((Access.Allow, Access.Ask, Access.Deny), (writer.Read, writer.Write, writer.Delete));
        var listOnly = Assert.Single(store.Read(s => s.Settings.GetPolicy(lister.Id)).Folders);
        Assert.Equal((Access.Deny, Access.Deny, Access.Deny), (listOnly.Read, listOnly.Write, listOnly.Delete));
        Assert.Equal(ApprovalState.Expired, store.Read(s => s.Tools.GetApproval(approvalId)!.State));
        var invocation = store.Read(s => s.Tools.GetInvocation(invocationId))!;
        Assert.Null(invocation.CommandId);
        Assert.Null(invocation.ArgumentsJson);
        Assert.Equal(ToolInvocationState.Running, invocation.State); // legacy Started keeps its meaning
        Assert.Equal(1, runtime.Recovery.Recover().UnknownTools);
        Assert.Equal(ToolInvocationState.OutcomeUnknown, store.Read(s => s.Tools.GetInvocation(invocationId)!.State));
    }

    [Fact]
    public void VersionEleven_RenamesQwenProviderToApi_InAgentsAndRunSnapshots()
    {
        using var data = new DataDirectory(Path.Combine(Path.GetTempPath(), "hh-tests", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(data.Root);
        using (var connection = new SqliteConnection($"Data Source={data.DatabasePath};Pooling=False"))
        {
            connection.Open();
            MigrationRunner.Apply(connection, data.BackupDirectory, targetVersion: 11);
        }
        var store = new SqliteHarnessStore(data.DatabasePath);
        using var runtime = new HarnessRuntime(store, [new ScriptedProvider()], Path.Combine(data.Root, "agents"));
        var team = runtime.Teams.CreateTeam("Before rename");
        var ticket = runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Task", "Description", "Done"));
        var run = store.Write(s => runtime.Lifecycle.CreateRun(s, s.Teams.GetAgent(team.RootAgentId)!, s.Tickets.Get(ticket.Id)!, null, false)!);
        using (var connection = new SqliteConnection($"Data Source={data.DatabasePath};Pooling=False"))
        {
            connection.Open();
            connection.Exec(null, "UPDATE Agent SET ProviderId = 'qwen' WHERE Id = $a", ("$a", team.RootAgentId));
            connection.Exec(null, "UPDATE AgentRun SET ConfigSnapshotJson = replace(ConfigSnapshotJson, '\"providerId\":\"test\"', '\"providerId\":\"qwen\"') WHERE Id = $r",
                ("$r", run.Id));
        }

        store.Initialize(data.BackupDirectory);

        Assert.Equal(ProviderIds.Api, store.Read(s => s.Teams.GetAgent(team.RootAgentId)!.ProviderId));
        var snapshot = store.Read(s => s.Runs.Get(run.Id)!.ConfigSnapshotJson);
        Assert.Contains("\"providerId\":\"api\"", snapshot);
        Assert.DoesNotContain("qwen", snapshot);
    }
}
