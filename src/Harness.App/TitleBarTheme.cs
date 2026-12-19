using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Harness.App;

/// <summary>
/// The native title bar follows the Windows app theme (dark or light), like the page inside it does through
/// prefers-color-scheme, and switches when the user changes the theme while the app is open.
/// </summary>
internal static class TitleBarTheme
{
    private const int DwmUseImmersiveDarkMode = 20; // DWMWA_USE_IMMERSIVE_DARK_MODE, Windows 10 20H1 and later

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Attach(Window window)
    {
        window.SourceInitialized += (_, _) => Apply(window);
        UserPreferenceChangedEventHandler changed = (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General)
                window.Dispatcher.Invoke(() => Apply(window));
        };
        SystemEvents.UserPreferenceChanged += changed;
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= changed;
    }

    private static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        var dark = AppsUseDarkTheme() ? 1 : 0;
        // Older Windows without the attribute keep the default bar: the call just fails, nothing else depends on it.
        _ = DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private static bool AppsUseDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
    }
}
