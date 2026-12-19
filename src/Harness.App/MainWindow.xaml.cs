using System.Text.Json;
using System.Windows;
using Harness.App.Bridge;
using Harness.App.Operations;
using Harness.Core.Model;
using Microsoft.Web.WebView2.Core;

namespace Harness.App;

/// <summary>
/// Hosts the packaged React UI from a trusted virtual origin. Navigation outside it, new windows,
/// downloads, permission prompts and host objects are refused (spec 07.1 and WebView2 security guidance).
/// Only wiring lives here; logic is in Core and the bridge operations.
/// </summary>
public partial class MainWindow : Window
{
    private const string Host = "app.harness.local";
    private readonly AppHost _app;
    private readonly string? _devUrl;

    public MainWindow(AppHost app, string? devUrl)
    {
        InitializeComponent();
        TitleBarTheme.Attach(this);
        _app = app;
#if DEBUG
        _devUrl = devUrl;
#else
        _devUrl = null; // the dev server is never used by release builds
#endif
        Loaded += async (_, _) => await InitializeWebAsync();
    }

    public static Task<string?> PickFolderAsync() => Application.Current.Dispatcher.InvokeAsync(() =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите разрешённый каталог" };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }).Task;

    private async Task InitializeWebAsync()
    {
        try
        {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HierarchyHarness", "webview");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await Web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowError("Не найден Microsoft Edge WebView2 Runtime. Установите его с сайта Microsoft и перезапустите приложение.");
            return;
        }
        var core = Web.CoreWebView2;
        Harden(core.Settings);
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        core.SetVirtualHostNameToFolderMapping(Host, root, CoreWebView2HostResourceAccessKind.DenyCors);
        if (_devUrl is not null)
            _app.Bridge.AllowedOrigin = new Uri(_devUrl).GetLeftPart(UriPartial.Authority);

        core.NavigationStarting += (_, e) => { if (!IsAppUri(e.Uri)) e.Cancel = true; };
        core.FrameNavigationStarting += (_, e) => { if (!IsAppUri(e.Uri)) e.Cancel = true; };
        core.NewWindowRequested += (_, e) => e.Handled = true; // external links go through system.openExternal
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.ProcessFailed += (_, _) => Dispatcher.InvokeAsync(() => core.Reload());
        core.WebMessageReceived += OnWebMessage;
        _app.Store.EventsCommitted += events => Dispatcher.InvokeAsync(() => Push(core, events));

        if (_devUrl is null && !File.Exists(Path.Combine(root, "index.html")))
        {
            ShowError("Не найден собранный интерфейс (wwwroot/index.html). Соберите src/Harness.Web: npm run build.");
            return;
        }
        core.Navigate(_devUrl ?? $"https://{Host}/index.html");
    }

    private static void Harden(CoreWebView2Settings s)
    {
        s.AreHostObjectsAllowed = false;
        s.IsWebMessageEnabled = true;
        s.AreDefaultScriptDialogsEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
#if DEBUG
        s.AreDevToolsEnabled = true;
#else
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
#endif
    }

    private bool IsAppUri(string uri) =>
        uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase) ||
        (_devUrl is not null && uri.StartsWith(_app.Bridge.AllowedOrigin + "/", StringComparison.OrdinalIgnoreCase));

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string message;
        try
        {
            message = e.TryGetWebMessageAsString();
        }
        catch (ArgumentException)
        {
            return; // only string messages are part of the protocol
        }
        var origin = e.Source;
        var response = await Task.Run(() => _app.Bridge.HandleAsync(origin, message, CancellationToken.None));
        if (response is not null)
            Web.CoreWebView2?.PostWebMessageAsString(response);
    }

    private static void Push(CoreWebView2 core, IReadOnlyList<RuntimeEvent> events)
    {
        var json = JsonSerializer.Serialize(new { kind = "push", events = events.Select(EventDto.From) }, BridgeDispatcher.Json);
        core.PostWebMessageAsString(json);
    }

    private void ShowError(string text)
    {
        Web.Visibility = Visibility.Collapsed;
        LoadError.Text = text;
        LoadError.Visibility = Visibility.Visible;
    }
}
