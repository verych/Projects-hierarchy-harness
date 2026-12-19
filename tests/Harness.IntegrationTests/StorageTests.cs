using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Storage;
using Microsoft.Data.Sqlite;

namespace Harness.IntegrationTests;

/// <summary>Stage 02 exit: new/previous DB, FK, crash before commit, duplicates, second process, write failures.</summary>
public sealed class StorageTests
{
    [Fact]
    public void NewDatabase_IsCreatedAtLatestSchema()
    {
        using var bed = new TestBed();
        using var c = new SqliteConnection($"Data Source={bed.Data.DatabasePath}");
        c.Open();
        Assert.Equal(MigrationRunner.LatestVersion, MigrationRunner.GetVersion(c));
    }

    [Fact]
    public void PreviousSchema_IsUpgradedWithBackup_AndKeepsData()
    {
        var dir = new DataDirectory(Path.Combine(Path.GetTempPath(), "hh-tests", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir.Root);
        using (var c = new SqliteConnection($"Data Source={dir.DatabasePath};Pooling=False"))
        {
            c.Open();
            MigrationRunner.Apply(c, dir.BackupDirectory, targetVersion: 1);
            Assert.Equal(1, MigrationRunner.GetVersion(c));
        }
        var store = new SqliteHarnessStore(dir.DatabasePath);
        // Data written by the previous version must survive the upgrade.
        var team = new Harness.Core.HarnessRuntime(store, [], dir.Root).Teams.CreateTeam("Старая команда");

        store.Initialize(dir.BackupDirectory);

        Assert.NotNull(store.LastBackupPath);
        Assert.True(File.Exists(store.LastBackupPath));
        Assert.Equal("Старая команда", store.Read(s => s.Teams.GetTeam(team.Id))!.Name);
        using var check = new SqliteConnection($"Data Source={dir.DatabasePath};Pooling=False");
        check.Open();
        Assert.Equal(MigrationRunner.LatestVersion, MigrationRunner.GetVersion(check));
    }

    [Fact]
    public void NewerUnknownSchema_IsNotOpenedForWriting()
    {
        using var bed = new TestBed();
        using (var c = new SqliteConnection($"Data Source={bed.Data.DatabasePath};Pooling=False"))
        {
            c.Open();
            c.Exec(null, "PRAGMA user_version = 99");
        }
        var store = new SqliteHarnessStore(bed.Data.DatabasePath);
        Assert.Throws<SchemaTooNewException>(() => store.Initialize(bed.Data.BackupDirectory));
        Assert.Throws<StorageWriteException>(() => store.Write(s => { s.Settings.Set("x", "y"); return 0; }));
    }

    [Fact]
    public void ParentFromAnotherTeam_IsRejectedByDatabase()
    {
        using var bed = new TestBed();
        var (_, a) = bed.BuildTeam("A");
        var (team2, _) = bed.BuildTeam();
        Assert.Throws<DataIntegrityException>(() => bed.Store.Write(s =>
        {
            var agent = s.Teams.GetAgent(a["A"].Id)!;
            agent.ParentId = team2.RootAgentId;
            s.Teams.UpdateAgent(agent);
            return 0;
        }));
    }

    [Fact]
    public void FailureBeforeCommit_LeavesNothing_AndPushesNoEvents()
    {
        using var bed = new TestBed();
        var pushed = 0;
        bed.Store.EventsCommitted += e => pushed += e.Count;
        Assert.Throws<InvalidOperationException>(() => bed.Store.Write<int>(s =>
        {
            bed.Runtime.Log.Emit(s, new EventScope(), EventTypes.TeamChanged, "должно откатиться");
            s.Settings.Set("rolled", "back");
            throw new InvalidOperationException("crash before commit");
        }));
        Assert.Null(bed.Store.Read(s => s.Settings.Get("rolled")));
        Assert.Equal(0, pushed);
        Assert.Empty(bed.Store.Read(s => s.Events.Query(new EventQuery { Search = "откатиться" })));
    }

    [Fact]
    public void EventsArePushedOnlyAfterCommit_WithSequence()
    {
        using var bed = new TestBed();
        List<RuntimeEvent> pushed = [];
        bed.Store.EventsCommitted += e => pushed.AddRange(e);
        bed.Runtime.Teams.CreateTeam("T");
        Assert.Single(pushed);
        Assert.True(pushed[0].Sequence > 0);
    }

    [Fact]
    public void BrokenPushListener_DoesNotFailTheCommittedWrite()
    {
        using var bed = new TestBed();
        bed.Store.EventsCommitted += _ => throw new InvalidOperationException("push сломан");
        var id = bed.Runtime.Teams.CreateTeam("T").Id;
        Assert.Equal("T", bed.Store.Read(s => s.Teams.GetTeam(id)!.Name));
        Assert.NotEmpty(bed.Store.Read(s => s.Events.Query(new EventQuery { Search = "T", Limit = 10 })));
    }

    [Fact]
    public void DuplicateProcessedCommandAndAssignmentEpoch_AreRejected()
    {
        using var bed = new TestBed();
        bed.Store.Write(s => { s.Messages.InsertProcessed(new ProcessedCommand("agent:x", "c1", "h", "{}", s.Now)); return 0; });
        Assert.Throws<DataIntegrityException>(() =>
            bed.Store.Write(s => { s.Messages.InsertProcessed(new ProcessedCommand("agent:x", "c1", "h2", "{}", s.Now)); return 0; }));

        var (team, _) = bed.BuildTeam();
        var ticket = bed.StartTask(team);
        Assert.Throws<DataIntegrityException>(() => bed.Store.Write(s =>
        {
            s.Tickets.InsertAssignment(new TicketAssignment(ticket.Id, 1, null, team.RootAgentId, "dup", "test", null, s.Now));
            return 0;
        }));
    }

    [Fact]
    public void StaleTicketVersion_IsAConflict()
    {
        using var bed = new TestBed();
        var (team, _) = bed.BuildTeam();
        var ticket = bed.StartTask(team);
        Assert.Throws<ConcurrencyException>(() => bed.Store.Write(s =>
        {
            var t = s.Tickets.Get(ticket.Id)!;
            t.Title = "changed";
            s.Tickets.Update(t, expectedVersion: t.Version - 1);
            return 0;
        }));
    }

    [Fact]
    public void SecondProcess_CannotOwnTheSameDataFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "hh-tests", Guid.NewGuid().ToString("N"));
        using var first = new DataDirectory(root);
        first.AcquireOwnership();
        using var second = new DataDirectory(root);
        Assert.Throws<InvalidOperationException>(second.AcquireOwnership);
    }

    [Fact]
    public void DiskFull_StopsWritesWithUnderstandableError()
    {
        using var bed = new TestBed();
        int pages;
        using (var c = new SqliteConnection($"Data Source={bed.Data.DatabasePath};Pooling=False"))
        {
            c.Open();
            pages = Convert.ToInt32(c.Scalar(null, "PRAGMA page_count"));
        }
        bed.Store.LimitPages(pages + 2);
        bed.Store.ReleasePool(); // exercise a fresh connection, not the one configured by LimitPages
        var big = new string('x', 200_000);
        var ex = Assert.Throws<StorageWriteException>(() => bed.Store.Write(s => { s.Settings.Set("big", big); return 0; }));
        Assert.Equal("DiskFull", ex.Code);
        Assert.NotNull(bed.Store.WriteFault);
        Assert.Throws<StorageWriteException>(() => bed.Store.Write(s => { s.Settings.Set("small", "1"); return 0; }));
    }

    [Fact]
    public void WriterQueuedBehindDiskFull_DoesNotWriteAfterFault()
    {
        using var bed = new TestBed();
        using (var connection = new SqliteConnection($"Data Source={bed.Data.DatabasePath};Pooling=False"))
        {
            connection.Open();
            bed.Store.LimitPages(Convert.ToInt32(connection.Scalar(null, "PRAGMA page_count")) + 2);
        }
        Exception? queuedError = null;
        var queued = new Thread(() =>
        {
            try { bed.Store.Write(s => { s.Settings.Set("queued", "must not be written"); return 0; }); }
            catch (Exception ex) { queuedError = ex; }
        }) { IsBackground = true };
        try
        {
            var error = Assert.Throws<StorageWriteException>(() => bed.Store.Write(s =>
            {
                queued.Start();
                // This writer holds the gate. The other caller has entered Write and waits for it.
                Assert.True(SpinWait.SpinUntil(() => (queued.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
                s.Settings.Set("big", new string('x', 200_000));
                return 0;
            }));
            Assert.Equal("DiskFull", error.Code);
        }
        finally
        {
            Assert.True(queued.Join(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal("WriteFault", Assert.IsType<StorageWriteException>(queuedError).Code);
        Assert.Null(bed.Store.Read(s => s.Settings.Get("queued")));
    }

    [Fact]
    public void Backup_CanBeRestored()
    {
        using var bed = new TestBed();
        var (team, _) = bed.BuildTeam("A");
        var backup = bed.Store.CreateBackup(bed.Data.BackupDirectory, "manual");
        bed.Runtime.Teams.RenameTeam(team.Id, "После бэкапа");

        SqliteHarnessStore.Restore(backup, bed.Data.DatabasePath);

        var restored = new SqliteHarnessStore(bed.Data.DatabasePath);
        restored.Initialize(bed.Data.BackupDirectory);
        Assert.Equal("Команда", restored.Read(s => s.Teams.GetTeam(team.Id))!.Name);
        Assert.Equal(2, restored.Read(s => s.Teams.ListAgents(team.Id, false)).Count);
    }

    [Fact]
    public void Secrets_AreEncryptedAtRest()
    {
        using var bed = new TestBed();
        var secrets = new SecretStore(bed.Data.SecretsDirectory);
        var reference = secrets.Save("sk-test-very-secret-value-123456");
        var raw = File.ReadAllBytes(Path.Combine(bed.Data.SecretsDirectory, reference + ".bin"));
        Assert.DoesNotContain("very-secret", System.Text.Encoding.UTF8.GetString(raw));
        Assert.Equal("sk-test-very-secret-value-123456", secrets.Load(reference));
    }
}
