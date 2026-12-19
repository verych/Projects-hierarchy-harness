using System.Collections.Concurrent;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Test;

namespace Harness.IntegrationTests;

/// <summary>
/// Provider that keeps its own per-session history like a CLI does, to test session binding:
/// it records every request so tests can prove which agent used which session.
/// </summary>
public sealed class FakeResumableProvider : IAgentProvider
{
    public ConcurrentQueue<ProviderTurnRequest> Requests { get; } = new();
    public ConcurrentDictionary<string, List<string>> SessionTranscripts { get; } = new();

    public string ProviderId => ProviderIds.Claude;

    public Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct) =>
        Task.FromResult(new ProviderCheckResult(true, Availability.Available, "fake", "fake-1", "fake", GetCapabilities(profile)));

    public ProviderCapabilities GetCapabilities(ProviderProfile profile) => new()
    {
        AdapterVersion = "fake", SupportsResume = true, SupportsCancel = true, NativeToolsOff = true, ToolTransports = ["json"],
        Models =
        [
            new ModelCapability { Id = "fam-a-small", Family = "fam-a", ContextTokens = 100_000 },
            new ModelCapability { Id = "fam-a-large", Family = "fam-a", ContextTokens = 100_000 },
            new ModelCapability { Id = "fam-b", Family = "fam-b", ContextTokens = 100_000 },
        ],
    };

    public async Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest request, IProgress<ProviderEvent>? progress, CancellationToken ct)
    {
        Requests.Enqueue(request);
        var id = request.ResumeSessionId ?? request.NewSessionId ?? Guid.NewGuid().ToString();
        if (request.ResumeSessionId is not null && !SessionTranscripts.ContainsKey(id))
            return ProviderTurnResult.Fail(FailureKind.ProviderError, "resume of unknown session");
        var transcript = SessionTranscripts.GetOrAdd(id, _ => []);
        lock (transcript)
            transcript.AddRange((request.ResumeSessionId is null ? request.Messages : request.NewMessages).Select(m => m.Content));
        // Behave like the demo agent but over the full logical context the harness gave us.
        var result = await DemoBehavior.RespondAsync(request, ct);
        return result with { ProviderSessionId = id };
    }
}
