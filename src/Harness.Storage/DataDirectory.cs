namespace Harness.Storage;

/// <summary>
/// Application data folder: local user profile, outside agent working folders. Owned by exactly
/// one application process through an exclusive lock file.
/// </summary>
public sealed class DataDirectory : IDisposable
{
    private FileStream? _lock;

    public DataDirectory(string root)
    {
        Root = Path.GetFullPath(root);
        if (Root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Сетевой каталог для базы данных не поддерживается в первой версии.");
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "harness.db");
    public string BackupDirectory => Path.Combine(Root, "backups");
    public string SecretsDirectory => Path.Combine(Root, "secrets");
    public string ExportDirectory => Path.Combine(Root, "exports");

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HierarchyHarness", "data");

    /// <summary>Default root for isolated agent working directories; deliberately not under <see cref="Root"/>.</summary>
    public static string DefaultAgentsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HierarchyHarness", "agents");

    /// <summary>Takes the single-owner lock. Throws when another process already owns the folder.</summary>
    public void AcquireOwnership()
    {
        Directory.CreateDirectory(Root);
        try
        {
            _lock = new FileStream(Path.Combine(Root, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("Каталог данных уже используется другим процессом приложения.", ex);
        }
    }

    public void Dispose() => _lock?.Dispose();
}
