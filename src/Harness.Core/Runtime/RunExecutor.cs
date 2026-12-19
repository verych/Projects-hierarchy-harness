using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Runtime;

/// <summary>
/// Drives one claimed run turn by turn: plan in a short transaction, call the provider outside any
/// transaction with a progress watchdog, then validate and execute the returned commands.
/// Yields when the run leaves Running (Waiting, Completed, Failed, RetryPending, Paused, Cancelled).
/// </summary>
public sealed class RunExecutor(
    IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TurnPlanner planner, FailureHandler failures,
    ContextCompactor compactor, TurnOutcomeHandler outcomes, string agentsRoot, Tools.ToolBroker tools,
    Tools.Bridge.BrokerHost? bridge = null)
{
    private const int MaxCompactionPortions = 20;

    public async Task ExecuteAsync(Guid runId, CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            // Waiting preserves RunId. A user decision wakes this run, and Core replays the saved
            // operation before asking the model for anything. No approval is transferred to a new run.
            if (await tools.ResumeApprovedAsync(runId, stopToken))
            {
                store.Write(s =>
                {
                    var run = s.Runs.Get(runId)!;
                    if (run.Status == RunStatus.Running)
                        lifecycle.SetStatus(s, run, RunStatus.Waiting, "Ждёт подтверждения пользователя");
                    return 0;
                });
                return;
            }
            var start = store.Write(s => planner.Begin(s, runId));
            if (start.Failure is { } early)
            {
                FailRun(runId, early, allowRetry: false);
                return;
            }
            if (start.Plan is not { } plan)
                return;

            // First the free local step: huge old entries go to the model as head and tail. Only when that is not
            // enough, the model folds the history into a summary.
            if (!plan.FitsLimit)
                plan = store.Write(s => planner.Begin(s, runId, squeeze: true)).Plan;
            if (plan is null)
                return;
            if (!plan.FitsLimit)
            {
                // Portion by portion, oldest first, until the context fits or nothing old is left to fold.
                // The first call always runs: it also explains why nothing can be folded (compression off, no old history).
                for (var portion = 0; !plan.FitsLimit && (portion == 0 || plan.Context.CompactionCandidates.Count > 0) && portion < MaxCompactionPortions; portion++)
                {
                    if (await compactor.CompactAsync(plan, stopToken) is { } problem)
                    {
                        // A network or limit failure of the summary call is retried like any turn; a broken history is not.
                        FailRun(runId, problem, allowRetry: problem.Kind != FailureKind.ProviderError);
                        return;
                    }
                    plan = store.Write(s => planner.Begin(s, runId, squeeze: true)).Plan;
                    if (plan is null)
                        return;
                }
                if (!plan.FitsLimit)
                {
                    FailRun(runId, new ProviderFailure(FailureKind.ProviderError,
                        $"Контекст ~{plan.Context.EstimatedTokens} токенов (оценка) не помещается в лимит {plan.LimitTokens} даже после сжатия."), allowRetry: false);
                    return;
                }
            }

            // One tool session per turn: it covers in-turn calls (MCP, HTTP) and the JSON commands of the answer.
            Tools.ToolSession? session;
            try
            {
                session = plan.Tools.Tools.Count > 0 ? tools.OpenSession(runId, TimeSpan.FromHours(1), plan.Tools.Tools) : null;
            }
            catch (HarnessException ex) when (ex.Code == "OutcomeUnknown")
            {
                FailRun(runId, new ProviderFailure(FailureKind.ToolFailure, ex.Message), allowRetry: false, plan);
                return;
            }
            catch (HarnessException)
            {
                return; // the run left Running meanwhile (pause, cancel, reassignment)
            }
            using (session)
            {
                var result = await CallProviderAsync(plan, session, stopToken);
                if (stopToken.IsCancellationRequested || result is null)
                {
                    ConfirmStop(runId, result);
                    return;
                }
                if (!result.Success)
                {
                    FailRun(runId, result.Failure ?? new ProviderFailure(FailureKind.UnknownFailure, "Провайдер не вернул результат"),
                        allowRetry: result.StopConfirmed, plan, potentiallyActive: !result.StopConfirmed);
                    return;
                }
                if (!await outcomes.HandleAsync(plan, result, session, stopToken))
                    return;
            }
        }
        // A stop that arrived between turns (before any provider call) is confirmed here too, not one sweep later.
        if (stopToken.IsCancellationRequested)
            ConfirmStop(runId, null);
    }

    private async Task<ProviderTurnResult?> CallProviderAsync(TurnPlan plan, Tools.ToolSession? toolSession, CancellationToken stopToken)
    {
        // Work is event driven: a turn lives as long as the provider shows activity (tokens, tool calls, commands),
        // however long that is. Only silence longer than StepTimeoutSeconds means a hung process.
        var idle = TimeSpan.FromSeconds(plan.Config.Run.StepTimeoutSeconds);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        var lastProgress = DateTime.UtcNow;
        var progress = new Progress<ProviderEvent>(e =>
        {
            lastProgress = DateTime.UtcNow;
            if (e.Kind is ProviderEventKind.Retry or ProviderEventKind.Diagnostic or ProviderEventKind.NativeAction)
                TryLog(plan, e);
            if (e.Kind == ProviderEventKind.NativeAction)
                TurnPlanner.NoteProgress(plan.Run.Id);
        });
        using var idleTimer = new Timer(_ =>
        {
            if (DateTime.UtcNow - lastProgress > idle)
                watchdog.Cancel();
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        var workDir = Path.Combine(agentsRoot, plan.Run.AgentId.ToString("N"));
        Directory.CreateDirectory(workDir);
        // The binding lives exactly as long as this provider call: revoked on return, cancel or crash.
        using var binding = toolSession is not null && plan.Tools.Transport == Tools.ToolAdmission.Mcp && bridge is not null && OperatingSystem.IsWindows()
            ? bridge.Bind(toolSession, plan.Resume ? plan.Session?.ProviderSessionId : null) : null;
        var request = new ProviderTurnRequest
        {
            AgentId = plan.Run.AgentId, RunId = plan.Run.Id, Profile = plan.Profile, ModelId = plan.Config.ModelId,
            Settings = plan.Config.Model, SystemPrompt = plan.Context.SystemPrompt, Messages = plan.Context.Messages,
            NewMessages = plan.Context.NewMessages,
            ResumeSessionId = plan.Resume ? plan.Session!.ProviderSessionId : null,
            NewSessionId = plan.Session is { } sess && !plan.Resume ? sess.ProviderSessionId ?? sess.Id.ToString() : null,
            ResponseSchemaJson = Context.AgentProtocol.ResponseSchema, WorkingDirectory = workDir, Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            Tools = toolSession,
            ToolTransport = toolSession is null ? "" : binding is not null ? Tools.ToolAdmission.Mcp
                : plan.Tools.Transport == Tools.ToolAdmission.Mcp ? Tools.ToolAdmission.Json : plan.Tools.Transport,
            Mcp = OperatingSystem.IsWindows() ? binding?.Launch : null,
            Network = plan.Network,
        };
        try
        {
            var result = await plan.Provider.RunTurnAsync(request, progress, watchdog.Token);
            if (watchdog.IsCancellationRequested && !stopToken.IsCancellationRequested)
                return Timeout(plan, idle, result.StopConfirmed);
            return result;
        }
        catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
        {
            return Timeout(plan, idle, stopConfirmed: true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static ProviderTurnResult Timeout(TurnPlan plan, TimeSpan idle, bool stopConfirmed) => new()
    {
        Success = false, StopConfirmed = stopConfirmed,
        Failure = new ProviderFailure(FailureKind.ExecutionTimeout,
            $"Провайдер молчит дольше {idle.TotalSeconds:0} с: ни ответа, ни действий, процесс считается зависшим"),
    };

    /// <summary>Pause/cancel: terminal state only after the adapter confirmed the stop.</summary>
    private void ConfirmStop(Guid runId, ProviderTurnResult? result) => store.Write(s =>
    {
        var run = s.Runs.Get(runId)!;
        if (result is { StopConfirmed: false })
        {
            run.PotentiallyActive = true;
            s.Runs.Update(run);
            return log.Emit(s, EventScope.Of(run), EventTypes.ProcessExited,
                "Остановка процесса не подтверждена: запуск потенциально активен", EventSeverity.Error);
        }
        var to = run.Status switch
        {
            RunStatus.PauseRequested => RunStatus.Paused,
            RunStatus.Cancelling => RunStatus.Cancelled,
            _ => (RunStatus?)null,
        };
        if (to is { } target)
            lifecycle.SetStatus(s, run, target, target == RunStatus.Paused ? "Пауза подтверждена" : "Отмена подтверждена");
        return log.Emit(s, EventScope.Of(run), EventTypes.ProcessExited, "Процесс провайдера остановлен", detail: EventDetail.Diagnostic);
    });

    private void FailRun(Guid runId, ProviderFailure failure, bool allowRetry, TurnPlan? plan = null, bool potentiallyActive = false)
        => store.Write(s =>
    {
        var run = s.Runs.Get(runId)!;
        if (run.IsTerminal)
            return 0;
        if (potentiallyActive)
        {
            // Unknown process state: no automatic retry and no new writer until the user checks it.
            run.PotentiallyActive = true;
            s.Runs.Update(run);
        }
        if (run.Status != RunStatus.Running)
        {
            // Pause/cancel was requested while the call failed: honour the user's request.
            lifecycle.SetStatus(s, run, run.Status == RunStatus.PauseRequested ? RunStatus.Paused : RunStatus.Cancelled, failure.Evidence);
            return 0;
        }
        var cfg = Context.AgentSnapshot.Parse(run.ConfigSnapshotJson);
        if (plan?.Session is { } session && !plan.Resume)
            TurnPlanner.SupersedeSession(s, session.Id);
        failures.Record(s, run, failure, plan?.AccountKey ?? ProviderRegistry.AccountKey(cfg.ProviderId, cfg.ProfileId),
            cfg.Run.MaxRetries, allowRetry);
        return 0;
    });

    private void TryLog(TurnPlan plan, ProviderEvent e)
    {
        try
        {
            store.Write(s => log.Emit(s, EventScope.Of(plan.Run), e.Kind == ProviderEventKind.Retry ? EventTypes.RetryScheduled : EventTypes.ProviderOutput,
                RuntimeLog.Truncate(e.Text, 300), e.Kind == ProviderEventKind.Retry ? EventSeverity.Warning : EventSeverity.Info, EventDetail.Diagnostic));
        }
        catch (StorageWriteException)
        {
            // The executor stops on the next write; diagnostics are not worth crashing the callback.
        }
    }
}
