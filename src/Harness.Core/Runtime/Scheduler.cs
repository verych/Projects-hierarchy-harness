using System.Collections.Concurrent;
using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tools;
using Harness.Core.Workspaces;

namespace Harness.Core.Runtime;

/// <summary>
/// Durable-queue scheduler. The inbox lives in SQLite; this loop only wakes on signals and a short
/// tick. One execution owner per AgentId, a global limit and per-account limits; Waiting, Paused and
/// RetryPending runs hold no slot, so a manager waiting for its report never deadlocks limit=1.
/// </summary>
public sealed class Scheduler : IDisposable
{
    private sealed record ActiveRun(Guid AgentId, string AccountKey, Task Task, CancellationTokenSource Cts);

    private readonly IHarnessStore _store;
    private readonly RuntimeLog _log;
    private readonly RunLifecycle _lifecycle;
    private readonly RunExecutor _executor;
    private readonly ProviderRegistry _providers;
    private readonly TicketActionExecutor _actions;
    private readonly ControlSweep _control;
    private readonly InboxDispatcher _inbox;
    private readonly Func<AppLimits> _limits;
    private readonly Tickets.TicketWorkflow _workflow;
    private readonly FailureHandler _failures;
    private readonly ApprovalService _approvals;
    private readonly WorkspaceService _workspaces;
    private readonly ConcurrentDictionary<Guid, ActiveRun> _active = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public Scheduler(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, RunExecutor executor, ProviderRegistry providers,
        TicketActionExecutor actions, ControlSweep control, InboxDispatcher inbox, Func<AppLimits> limits,
        Tickets.TicketWorkflow workflow, FailureHandler failures, ApprovalService approvals, WorkspaceService workspaces)
    {
        _workflow = workflow;
        _failures = failures;
        _approvals = approvals;
        _workspaces = workspaces;
        _store = store;
        _log = log;
        _lifecycle = lifecycle;
        _executor = executor;
        _providers = providers;
        _actions = actions;
        _control = control;
        _inbox = inbox;
        _limits = limits;
        store.EventsCommitted += _ => Wake();
    }

    public int ActiveCount => _active.Count;

    /// <summary>Housekeeping (backup retention) run at most every ten minutes from the loop, never inside a transaction.</summary>
    public Action? Maintenance { get; set; }
    /// <summary>Schedules and resource watches: reserve due occurrences and deliver queued ones (short transactions only).</summary>
    public Action? ScheduleTick { get; set; }
    private DateTime _lastMaintenance = DateTime.MinValue;

    public void Wake()
    {
        if (_signal.CurrentCount == 0)
            _signal.Release();
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    public async Task StopAsync()
    {
        _stop.Cancel();
        foreach (var a in _active.Values)
            a.Cts.Cancel();
        await Task.WhenAll(_active.Values.Select(a => a.Task));
        if (_loop is not null)
            await _loop;
    }

    /// <summary>One deterministic pass; tests call it directly instead of the background loop.</summary>
    public void RunOnce()
    {
        if (_store.WriteFault is not null)
            return; // no new external actions without reliable journaling
        _approvals.ExpirePending();
        ScheduleTick?.Invoke();
        if (Maintenance is not null && DateTime.UtcNow - _lastMaintenance > TimeSpan.FromMinutes(10))
        {
            _lastMaintenance = DateTime.UtcNow;
            Maintenance();
        }
        _actions.ProcessAll();
        _control.Sweep(_active.Keys.ToHashSet(), CancelActive);
        _workspaces.ReleaseFinished();
        _control.FireDueRetries();
        var wake = _inbox.Dispatch();
        StartRunnable(wake);
    }

    /// <summary>Waits until no run is executing (for tests and orderly shutdown).</summary>
    public async Task WhenIdleAsync() => await Task.WhenAll(_active.Values.Select(a => a.Task));

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                RunOnce();
            }
            catch (StorageWriteException)
            {
                // WriteFault is set; the next pass returns early until the user fixes storage.
            }
            catch (Exception ex) when (ex is ConcurrencyException or DataIntegrityException or HarnessException)
            {
                // A concurrent change won the race; the next pass re-reads the state.
            }
            try
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(1), _stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void CancelActive(Guid runId)
    {
        if (_active.TryGetValue(runId, out var a))
            a.Cts.Cancel();
    }

    private void StartRunnable(IReadOnlySet<Guid> wakeRuns)
    {
        var limits = _limits();
        var candidates = _store.Read(s => s.Runs.ListNonTerminal()
            .Where(r => r.Status == RunStatus.Queued || (r.Status == RunStatus.Waiting && wakeRuns.Contains(r.Id)))
            .OrderBy(r => r.CreatedAt).ToList());
        foreach (var run in candidates)
        {
            if (_active.Count >= limits.GlobalConcurrency)
                return;
            var cfg = AgentSnapshot.Parse(run.ConfigSnapshotJson);
            var maxForAccount = _store.Read(s => _providers.ResolveProfile(s,
                new Agent { Id = run.AgentId, ProviderId = cfg.ProviderId, ProfileId = cfg.ProfileId }))?.MaxConcurrency ?? 1;
            var account = ProviderRegistry.AccountKey(cfg.ProviderId, cfg.ProfileId);
            if (_active.Values.Count(a => a.AccountKey == account) >= maxForAccount)
                continue;
            if (_active.Values.Any(a => a.AgentId == run.AgentId))
                continue;
            if (_control.IsPaused(run))
                continue;
            if (!_store.Write(s => Claim(s, run.Id)))
                continue;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var task = Task.Run(() => ExecuteGuardedAsync(run.Id, cts.Token));
            _active[run.Id] = new ActiveRun(run.AgentId, account, task, cts);
        }
    }

    private bool Claim(IDataSession s, Guid runId)
    {
        var run = s.Runs.Get(runId);
        if (run is null || run.Status is not (RunStatus.Queued or RunStatus.Waiting))
            return false;
        var agent = s.Teams.GetAgent(run.AgentId);
        var ticket = s.Tickets.Get(run.TicketId);
        if (agent is null || !agent.IsEnabled || agent.IsArchived || ticket is null || ticket.IsTerminal
            || ticket.AssignedToAgentId != run.AgentId || ticket.AssignmentEpoch != run.AssignmentEpoch
            || ticket.Status is TicketStatus.Blocked or TicketStatus.Review)
            return false;
        if (!s.Runs.TryAcquireExecution(run.AgentId, run.Id, s.Now))
            return false;
        _lifecycle.SetStatus(s, run, RunStatus.Running);
        _workflow.MarkInProgress(s, ticket);
        return true;
    }

    private async Task ExecuteGuardedAsync(Guid runId, CancellationToken ct)
    {
        try
        {
            await _executor.ExecuteAsync(runId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryRecordCrash(runId, ex);
        }
        finally
        {
            if (_active.TryRemove(runId, out var a))
                a.Cts.Dispose();
            Wake();
        }
    }

    private void TryRecordCrash(Guid runId, Exception ex)
    {
        try
        {
            _store.Write(s =>
            {
                var run = s.Runs.Get(runId);
                if (run is null || run.IsTerminal)
                    return 0;
                if (run.Status != RunStatus.Running)
                {
                    _lifecycle.SetStatus(s, run, run.Status == RunStatus.PauseRequested ? RunStatus.Paused : RunStatus.Cancelled, "Остановлен");
                    return 0;
                }
                var cfg = AgentSnapshot.Parse(run.ConfigSnapshotJson);
                _failures.Record(s, run, new ProviderFailure(FailureKind.UnknownFailure, $"Внутренняя ошибка исполнения: {ex.GetType().Name}: {ex.Message}"),
                    ProviderRegistry.AccountKey(cfg.ProviderId, cfg.ProfileId), 0, allowRetry: false);
                return 0;
            });
        }
        catch (StorageWriteException)
        {
            // Storage is broken: WriteFault stops everything; nothing more can be recorded.
        }
    }

    /// <summary>Cancels running work. Tokens are not disposed: executor tasks may still observe them.</summary>
    public void Dispose() => _stop.Cancel();
}
