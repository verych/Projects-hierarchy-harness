using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tools;

namespace Harness.Core.Runtime;

public sealed record TurnPlan
{
    public required AgentRun Run { get; init; }
    public required AgentSnapshot Config { get; init; }
    public required ProviderProfile Profile { get; init; }
    public required IAgentProvider Provider { get; init; }
    public required BuiltContext Context { get; init; }
    public AgentSession? Session { get; init; }
    public bool Resume { get; init; }
    public int LimitTokens { get; init; }
    public string AccountKey { get; init; } = "";
    /// <summary>Tool mode admitted for this turn; an empty tool list means the turn gets no session.</summary>
    public AdmittedTools Tools { get; init; } = new(ExecutionMode.NoTools, "", [], null, "");
    public EffectiveNetwork Network { get; init; } = EffectiveNetwork.Direct;
    public bool FitsLimit => Context.EstimatedTokens + Config.Context.ReserveForResponseTokens <= LimitTokens;
}

/// <summary>
/// Prepares one turn inside a transaction: inbox delivery, turn counter, snapshot provider/profile,
/// personal context and the agent's own provider session (ownership checked before any resume).
/// </summary>
public sealed class TurnPlanner(ProviderRegistry providers, RunLifecycle lifecycle,
    Func<IReadOnlyCollection<string>>? registeredTools = null, Func<bool>? mcpAvailable = null, Func<string, bool>? shellAdmitted = null,
    Func<string, string?>? secrets = null, AgentCards? cards = null)
{
    public const int DefaultContextTokens = 32_000;

    /// <summary>Overall turns of one run, in multiples of the per-stretch turn limit.</summary>
    public const int OverallTurnsFactor = 5;

    /// <summary>Turn counter of each run at the last turn that brought new inbound messages or changed something.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> TurnsAtLastInbound = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> Progressed = new();

    /// <summary>A turn that changed something (a file written, a ticket created) is progress: the next turn starts the count again.</summary>
    public static void NoteProgress(Guid runId) => Progressed[runId] = true;

    public sealed record Start(TurnPlan? Plan, string? StopReason, ProviderFailure? Failure);

    public Start Begin(IDataSession s, Guid runId, bool squeeze = false)
    {
        var run = s.Runs.Get(runId);
        if (run is null || run.Status != RunStatus.Running)
            return new(null, "запуск не активен", null);
        var cfg = AgentSnapshot.Parse(run.ConfigSnapshotJson);
        var delivered = lifecycle.DeliverInbox(s, run);
        run.Turns++;
        run.LastProgressAt = s.Now;
        s.Runs.Update(run);
        // The turn limit guards against an agent spinning on its own: a turn that brings new messages (a report of a
        // subordinate, an answer) starts the count again, so a manager is not stopped for receiving its team's work.
        if (delivered > 0 | Progressed.TryRemove(run.Id, out _) || !TurnsAtLastInbound.ContainsKey(run.Id))
            TurnsAtLastInbound[run.Id] = run.Turns - 1;
        // Progress resets the count, so a run that keeps "progressing" in a loop is still stopped by an overall ceiling.
        if (run.Turns > cfg.Run.MaxTurns * OverallTurnsFactor)
            return new(null, null, new ProviderFailure(FailureKind.ProviderError,
                $"Запуск сделал {run.Turns} ходов без сдачи результата: это больше общего предела ({cfg.Run.MaxTurns * OverallTurnsFactor})."));
        if (run.Turns - TurnsAtLastInbound[run.Id] > cfg.Run.MaxTurns)
            return new(null, null, new ProviderFailure(FailureKind.ProviderError,
                $"Достигнут лимит ходов ({cfg.Run.MaxTurns}) подряд без новых сообщений, без изменений и без сдачи результата."));

        var agent = s.Teams.GetAgent(run.AgentId)!;
        var snapshotAgent = new Agent { Id = agent.Id, TeamId = agent.TeamId, ProviderId = cfg.ProviderId, ProfileId = cfg.ProfileId };
        var provider = providers.Get(cfg.ProviderId);
        var profile = providers.ResolveProfile(s, snapshotAgent);
        if (provider is null || profile is null)
            return new(null, null, new ProviderFailure(FailureKind.AuthRequired,
                $"Не настроено подключение провайдера {cfg.ProviderId}: выберите профиль в настройках."));
        if (!profile.IsConfirmed)
            return new(null, null, new ProviderFailure(FailureKind.AuthRequired, "Подключение не подтверждено пользователем."));

        var caps = provider.GetCapabilities(profile);
        if (caps.AdmissionBlocker is { } blocker)
            return new(null, null, new ProviderFailure(FailureKind.ProviderError, "Адаптер не допущен к запуску: " + blocker));
        var policy = s.Settings.GetPolicy(run.AgentId);
        var tools = ToolAdmission.Resolve(policy, caps, profile, t => s.ToolModes.GetEvidence(cfg.ProviderId, profile.Id, policy.Mode, t),
            registeredTools?.Invoke() ?? [], shellAdmitted ?? (_ => false));
        if (tools.Blocker is { } toolBlocker)
            return new(null, null, new ProviderFailure(FailureKind.ToolFailure, "Режим инструментов не допущен: " + toolBlocker));
        if (tools.Transport == ToolAdmission.Mcp && mcpAvailable?.Invoke() != true)
            tools = tools with { Transport = ToolAdmission.Json, Explanation = "Мост MCP не установлен: инструменты идут командами в ответе (BrokerOnly)." };
        var model = caps.FindModel(cfg.ModelId);
        var session = caps.SupportsResume
            ? ResolveSession(s, run.AgentId, cfg, profile, model?.Family ?? cfg.ModelId, s.Tickets.Get(run.TicketId)?.RootTicketId) : null;
        var context = ContextBuilder.Build(s, run.AgentId, cfg, session?.LastSentEntryId ?? 0, ToolPrompt.For(tools), cards, squeeze, run.TicketId);
        return new(new TurnPlan
        {
            Run = run, Config = cfg, Profile = profile, Provider = provider, Context = context, Session = session,
            Resume = session is { ProviderSessionId: not null, LastSentEntryId: > 0 },
            LimitTokens = cfg.Context.ContextLimitTokens ?? model?.ContextTokens ?? DefaultContextTokens,
            AccountKey = ProviderRegistry.AccountKey(cfg.ProviderId, profile.Id),
            Tools = tools,
            Network = NetworkProfiles.Resolve(cfg.Network, profile, NetworkProfiles.ForApp(s), secrets),
        }, null, null);
    }

    /// <summary>
    /// Own session for this provider/profile/model family and user task; other active sessions of the agent are superseded.
    /// Coming back to an earlier task starts a fresh session from the harness history of that task.
    /// </summary>
    private static AgentSession ResolveSession(IDataSession s, Guid agentId, AgentSnapshot cfg, ProviderProfile profile, string modelKey, Guid? rootTicketId)
    {
        var existing = s.Runs.FindActiveSession(agentId, cfg.ProviderId, profile.Id, modelKey, rootTicketId);
        if (existing is not null && existing.AgentId == agentId)
            return existing;
        foreach (var other in s.Runs.ListSessions(agentId).Where(x => x.State == "Active"))
        {
            other.State = "Superseded";
            other.UpdatedAt = s.Now;
            s.Runs.UpdateSession(other);
        }
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), AgentId = agentId, ProviderId = cfg.ProviderId, ProfileId = profile.Id, ModelKey = modelKey, RootTicketId = rootTicketId,
            State = "Active", CreatedAt = s.Now, UpdatedAt = s.Now,
        };
        s.Runs.InsertSession(session);
        return session;
    }

    /// <summary>After compaction the provider-held history differs from the logical one: start a new session.</summary>
    public static void SupersedeSession(IDataSession s, Guid? sessionId)
    {
        if (sessionId is not { } id || s.Runs.GetSession(id) is not { } session)
            return;
        session.State = "Superseded";
        session.UpdatedAt = s.Now;
        s.Runs.UpdateSession(session);
    }
}
