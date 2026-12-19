using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Tools;

/// <summary>Tool mode actually admitted for one turn. A blocker stops the run; it is never silently weakened.</summary>
public sealed record AdmittedTools(ExecutionMode Mode, string Transport, IReadOnlyList<string> Tools, string? Blocker, string Explanation)
{
    public static AdmittedTools Blocked(ExecutionMode mode, string why) => new(mode, "", [], why, why);
}

/// <summary>
/// Separates the requested mode of the employee from the mode the provider can really enforce (plan 17.3).
/// BrokerOnly and NoTools need a technical switch-off of native tools; BrokerPlusSandbox needs a verified
/// sandbox, which no adapter has yet. The MCP bridge is used only with evidence for this exact CLI version
/// and configuration; otherwise the JSON transport (also BrokerOnly) stays, without weakening anything.
/// </summary>
public static class ToolAdmission
{
    public const string Json = "json";
    public const string Mcp = "mcp";
    public const string Http = "http";

    public static AdmittedTools Resolve(PermissionPolicy policy, ProviderCapabilities caps, ProviderProfile profile,
        Func<string, ToolModeEvidence?> evidence, IReadOnlyCollection<string> registered, Func<string, bool> shellAdmitted)
    {
        if (caps.Unisolated)
            return Unisolated(policy, caps, profile, registered, shellAdmitted);
        switch (policy.Mode)
        {
            case ExecutionMode.NoTools:
                return caps.NativeToolsOff
                    ? new AdmittedTools(ExecutionMode.NoTools, Json, [], null, "Без инструментов: встроенные инструменты CLI отключены, инструменты харнеса не выдаются.")
                    : AdmittedTools.Blocked(ExecutionMode.NoTools,
                        "Режим без инструментов не доказан: у этого CLI нельзя технически отключить собственные инструменты.");
            case ExecutionMode.BrokerPlusSandbox:
                return AdmittedTools.Blocked(ExecutionMode.BrokerPlusSandbox,
                    "BrokerPlusSandbox не допущен: для этого адаптера нет проверенной песочницы ОС. Выберите BrokerOnly или NoTools.");
            case ExecutionMode.BrokerOnly when !caps.NativeToolsOff:
                return AdmittedTools.Blocked(ExecutionMode.BrokerOnly,
                    "BrokerOnly недоступен: у CLI остаются встроенные инструменты, обходящие Broker.");
        }
        var tools = Granted(policy, registered, shellAdmitted);
        var preferred = profile.Settings.GetValueOrDefault("toolTransport") is { Length: > 0 } p ? p : Json;
        if (!caps.ToolTransports.Contains(preferred))
            preferred = caps.ToolTransports.Contains(Json) ? Json : caps.ToolTransports.FirstOrDefault() ?? Json;
        if (preferred == Mcp)
        {
            var proof = evidence(Mcp);
            var expected = caps.TransportFingerprints.GetValueOrDefault(Mcp);
            if (proof is not { Status: EvidenceStatus.Verified } || expected is null || proof.Fingerprint != expected)
                return new AdmittedTools(ExecutionMode.BrokerOnly, Json, tools, null,
                    "Мост MCP не подтверждён для этой версии CLI и настроек: инструменты идут командами в ответе (тоже BrokerOnly).");
            return new AdmittedTools(ExecutionMode.BrokerOnly, Mcp, tools, null, $"BrokerOnly через MCP, проверено {proof.CheckedAt:yyyy-MM-dd HH:mm} UTC.");
        }
        return new AdmittedTools(ExecutionMode.BrokerOnly, preferred, tools, null,
            preferred == Http ? "BrokerOnly: вызовы функций модели исполняет ядро." : "BrokerOnly: инструменты идут командами в структурированном ответе.");
    }

    private static List<string> Granted(PermissionPolicy policy, IReadOnlyCollection<string> registered, Func<string, bool> shellAdmitted) =>
        registered.Where(op => ToolCatalog.IsGranted(policy, op)
                && (ToolCatalog.Find(op)!.Right != ToolRight.Shell || policy.ShellProfiles.Any(shellAdmitted)))
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Owner's explicit choice for a CLI whose own tools cannot be removed: the run is admitted, the harness tools
    /// of the policy are given (MCP without evidence, since the boundary is not claimed), and the explanation says
    /// plainly that the CLI's own tools are not limited by the harness rights.
    /// </summary>
    private static AdmittedTools Unisolated(PermissionPolicy policy, ProviderCapabilities caps, ProviderProfile profile,
        IReadOnlyCollection<string> registered, Func<string, bool> shellAdmitted)
    {
        var tools = policy.Mode == ExecutionMode.NoTools ? [] : Granted(policy, registered, shellAdmitted);
        var preferred = profile.Settings.GetValueOrDefault("toolTransport") is { Length: > 0 } p && caps.ToolTransports.Contains(p)
            ? p : caps.ToolTransports.FirstOrDefault() ?? Json;
        return new AdmittedTools(policy.Mode, preferred, tools, null,
            "Без изоляции по решению владельца: собственные инструменты CLI работают с правами пользователя Windows, " +
            "права папок харнеса ограничивают только инструменты харнеса" + (preferred == Mcp ? " (мост MCP)." : " (команды в ответе)."));
    }
}
