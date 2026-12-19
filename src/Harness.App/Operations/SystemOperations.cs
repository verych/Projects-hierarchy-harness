using System.Diagnostics;
using Harness.App.Bridge;
using Harness.Core;

namespace Harness.App.Operations;

/// <summary>Host services: health/version, folder picker, opening links and exports by explicit user action only.</summary>
public sealed class SystemOperations(HarnessRuntime rt, string dataRoot, string exportRoot, Func<Task<string?>> pickFolder)
{
    public static string Version => typeof(SystemOperations).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public void Register(BridgeDispatcher d)
    {
        d.Register("system.health", p =>
        {
            p.NoOtherFields();
            return new
            {
                version = Version,
                protocolVersion = BridgeDispatcher.ProtocolVersion,
                dataDirectory = dataRoot,
                writeFault = rt.Store.WriteFault,
                activeRuns = rt.Scheduler.ActiveCount,
            };
        });
        d.Register("system.pickFolder", async (p, _) =>
        {
            p.NoOtherFields();
            return await pickFolder();
        });
        d.Register("system.openExternal", p =>
        {
            var url = p.Str("url", 2000);
            p.NoOtherFields();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                throw HarnessException.Invalid("Открываются только ссылки http/https.");
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        });
        d.Register("system.revealExport", p =>
        {
            var path = Path.GetFullPath(p.Str("path", 1000));
            p.NoOtherFields();
            if (!path.StartsWith(Path.GetFullPath(exportRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw HarnessException.Denied("Показывать можно только файлы экспорта диагностики.");
            // Explorer parses its own command line; the path is validated above and cannot contain quotes.
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            return true;
        });
    }
}
