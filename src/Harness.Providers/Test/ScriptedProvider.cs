using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.Test;

/// <summary>
/// Deterministic provider for tests and labelled demos ("тестовый"). Not a real model: by default it
/// follows <see cref="DemoBehavior"/>; tests pass their own handler. Never counted as a real smoke test.
/// </summary>
public sealed class ScriptedProvider(Func<ProviderTurnRequest, CancellationToken, Task<ProviderTurnResult>>? handler = null)
    : IAgentProvider
{
    public const string ModelId = "scripted";
    private readonly Func<ProviderTurnRequest, CancellationToken, Task<ProviderTurnResult>> _handler = handler ?? DemoBehavior.RespondAsync;
    private int _calls;

    public string ProviderId => ProviderIds.Test;

    public int Calls => _calls;

    public Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct) =>
        Task.FromResult(new ProviderCheckResult(true, Availability.Available, "Тестовый провайдер: ответы по сценарию, не реальная модель.",
            "scripted-1", "none", GetCapabilities(profile)));

    public ProviderCapabilities GetCapabilities(ProviderProfile profile) => new()
    {
        AdapterVersion = "test-1",
        ToolVersion = "scripted-1",
        CheckedAt = DateTime.UnixEpoch,
        StructuredOutput = "json (сценарий)",
        SupportsCancel = true,
        SupportsResume = false,
        FromVerifiedMatrix = true,
        Models =
        [
            new ModelCapability
            {
                Id = ModelId, DisplayName = "Сценарий (тест)", ReasoningEfforts = ["low", "medium", "high"], ThinkingModes = ["auto"],
                SupportsTemperature = true, SupportsMaxOutputTokens = true, ContextTokens = 100_000, Family = "scripted",
            },
        ],
        Notes = "Детерминированный тестовый адаптер. Используется для тестов и демонстраций с явной меткой.",
        NativeToolsOff = true,
        ToolTransports = ["json"],
    };

    public async Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest request, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        progress?.Report(new ProviderEvent(ProviderEventKind.Started, "scripted"));
        var result = await _handler(request, ct);
        progress?.Report(new ProviderEvent(ProviderEventKind.Finished, "scripted"));
        return result with { AuthMode = "none (тестовый провайдер)" };
    }
}
