using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

/// <summary>
/// SQLite implementation of the storage boundary. One writer at a time (process-level gate plus
/// BEGIN IMMEDIATE), WAL for concurrent readers, foreign keys on every connection, bounded busy timeout.
/// </summary>
public sealed class SqliteHarnessStore : IHarnessStore
{
    private const int SqliteFull = 13;
    private const int SqliteIoErr = 10;
    private readonly object _writeGate = new();
    private readonly string _connectionString;
    private readonly Func<DateTime> _clock;
    private volatile string? _writeFault;
    private int? _testMaxPages;

    public SqliteHarnessStore(string databasePath, Func<DateTime>? clock = null)
    {
        DatabasePath = databasePath;
        _clock = clock ?? (() => DateTime.UtcNow);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 5,
            Pooling = true,
        }.ToString();
    }

    public string DatabasePath { get; }
    public string? LastBackupPath { get; private set; }
    public event Action<IReadOnlyList<RuntimeEvent>>? EventsCommitted;
    public string? WriteFault => _writeFault;

    /// <summary>Creates or upgrades the schema. A newer unknown schema leaves the store read-only.</summary>
    public void Initialize(string backupDirectory)
    {
        using var c = OpenConnection();
        c.Exec(null, "PRAGMA journal_mode = WAL");
        try
        {
            LastBackupPath = MigrationRunner.Apply(c, backupDirectory);
        }
        catch (SchemaTooNewException ex)
        {
            _writeFault = ex.Message;
            throw;
        }
    }

    /// <summary>Test hook: limits the database size so disk-full can be reproduced.</summary>
    internal void LimitPages(int maxPages)
    {
        // Keep the test limit on this store, not on whichever pooled connection happens to be
        // returned next. Other fixtures clear connection pools, which used to make disk-full flaky.
        _testMaxPages = maxPages;
    }

    public T Read<T>(Func<IDataSession, T> work)
    {
        using var c = OpenConnection();
        using var tx = c.BeginTransaction(deferred: true);
        var session = new SqliteSession(c, tx, _clock());
        return work(session);
    }

    public T Write<T>(Func<IDataSession, T> work)
    {
        T result;
        List<RuntimeEvent> events;
        lock (_writeGate)
        {
            // A preceding writer may have faulted while this caller was waiting for the gate.
            if (_writeFault is not null)
                throw new StorageWriteException("WriteFault", _writeFault);
            try
            {
                using var c = OpenConnection();
                using var tx = c.BeginTransaction(deferred: false);
                var session = new SqliteSession(c, tx, _clock());
                result = work(session);
                tx.Commit();
                events = session.AppendedEvents;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteFull or SqliteIoErr)
            {
                _writeFault = ex.SqliteErrorCode == SqliteFull
                    ? "Нет места для записи базы данных. Новые действия остановлены до освобождения места."
                    : "Ошибка записи базы данных. Новые действия остановлены.";
                throw new StorageWriteException(ex.SqliteErrorCode == SqliteFull ? "DiskFull" : "IoError", _writeFault, ex);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 /* CONSTRAINT */)
            {
                // Constraint messages come from our own triggers/indexes; they contain no secrets.
                throw new DataIntegrityException(ex.Message);
            }
        }
        if (events.Count > 0)
        {
            // Push happens after the commit and is best effort: a broken listener must not turn a
            // committed write into an error for the caller (stage 13 crash point "после commit до push").
            try { EventsCommitted?.Invoke(events); }
            catch { /* The listener failure is host-side; data is already durable. */ }
        }
        return result;
    }

    /// <summary>
    /// Closes the pooled connections of this database only, so its files can be deleted or replaced. ClearAllPools
    /// would also tear down connections of other stores in the same process while they are in use.
    /// </summary>
    public void ReleasePool()
    {
        using var c = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(c);
    }

    /// <summary>Clears a write fault after the user freed space; the next write proves it.</summary>
    public void ResetWriteFault() => _writeFault = null;

    public string CreateBackup(string backupDirectory, string label)
    {
        lock (_writeGate)
        {
            using var c = OpenConnection();
            return MigrationRunner.Backup(c, backupDirectory, label);
        }
    }

    /// <summary>Restores a backup over the database. All other connections must be closed by the caller.</summary>
    public static void Restore(string backupPath, string databasePath)
    {
        SqliteConnection.ClearAllPools();
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        source.Open();
        dest.Open();
        source.BackupDatabase(dest);
    }

    private SqliteConnection OpenConnection()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        c.Exec(null, "PRAGMA foreign_keys = ON");
        if (_testMaxPages is { } maxPages)
            c.Exec(null, $"PRAGMA max_page_count = {maxPages}");
        return c;
    }
}
