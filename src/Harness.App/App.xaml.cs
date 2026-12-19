using System.Windows;
using Harness.Storage;

namespace Harness.App;

/// <summary>Startup: one owner of the data folder, recovery before the scheduler, then the window.</summary>
public partial class App : Application
{
    private AppHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var dataRoot = Arg(e.Args, "--data") ?? DataDirectory.DefaultRoot;
        var agentsRoot = Arg(e.Args, "--agents") ?? DataDirectory.DefaultAgentsRoot;
        try
        {
            _host = AppHost.Create(dataRoot, agentsRoot, Harness.App.MainWindow.PickFolderAsync);
            _host.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or SchemaTooNewException or IOException)
        {
            MessageBox.Show(ex.Message, "Hierarchy Harness", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        var window = new MainWindow(_host, Arg(e.Args, "--dev-url"));
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _host?.Dispose();
        base.OnExit(e);
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
