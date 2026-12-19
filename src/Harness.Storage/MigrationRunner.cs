using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

/// <summary>
/// Versioned migrations from embedded NNN_name.sql files, tracked by PRAGMA user_version.
/// A consistent backup (SQLite online backup API) is made before upgrading a non-empty database.
/// </summary>
internal static class MigrationRunner
{
    public sealed record Migration(int Version, string Name, string Sql);

    public static IReadOnlyList<Migration> Load()
    {
        var asm = typeof(MigrationRunner).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.Ordinal) && n.Contains(".Migrations.", StringComparison.Ordinal))
            .Select(n => ToMigration(asm, n))
            .OrderBy(m => m.Version)
            .ToList();
    }

    public static int LatestVersion => Load().Max(m => m.Version);

    public static int GetVersion(SqliteConnection c) => Convert.ToInt32(c.Scalar(null, "PRAGMA user_version"));

    /// <summary>Applies pending migrations. Returns the backup path when a backup was made.</summary>
    public static string? Apply(SqliteConnection c, string backupDirectory, int? targetVersion = null)
    {
        var migrations = Load();
        var current = GetVersion(c);
        var target = targetVersion ?? migrations.Max(m => m.Version);
        if (current > LatestVersion)
            throw new SchemaTooNewException(current, LatestVersion);
        var pending = migrations.Where(m => m.Version > current && m.Version <= target).ToList();
        if (pending.Count == 0)
            return null;

        string? backup = current > 0 ? Backup(c, backupDirectory, $"before-v{pending[0].Version}") : null;
        foreach (var m in pending)
            ApplyOne(c, m);
        return backup;
    }

    public static string Backup(SqliteConnection c, string backupDirectory, string label)
    {
        Directory.CreateDirectory(backupDirectory);
        var path = Path.Combine(backupDirectory, $"harness-{label}-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db");
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        dest.Open();
        c.BackupDatabase(dest);
        return path;
    }

    private static void ApplyOne(SqliteConnection c, Migration m)
    {
        // Deferred FKs (Team.RootAgentId) are checked at commit, so the whole migration is one transaction.
        using var tx = c.BeginTransaction(deferred: false);
        c.Exec(tx, m.Sql);
        c.Exec(tx, $"PRAGMA user_version = {m.Version}");
        tx.Commit();
    }

    private static Migration ToMigration(Assembly asm, string resourceName)
    {
        // Resource name: Harness.Storage.Migrations.001_initial.sql
        var file = resourceName[(resourceName.IndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..];
        var version = int.Parse(file[..3]);
        using var stream = asm.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return new Migration(version, file, reader.ReadToEnd());
    }
}

public sealed class SchemaTooNewException(int found, int known)
    : Exception($"База данных создана более новой версией приложения (схема {found}, известна {known}). Запись запрещена.")
{
    public int Found { get; } = found;
    public int Known { get; } = known;
}
