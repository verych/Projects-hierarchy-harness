using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Records a failed attempt independently of the LLM: FailureRecord with evidence, Blocked ticket,
/// a System message to the direct manager (or the user for the root) and a bounded automatic retry
/// only for transient kinds. AuthRequired and unknown outcomes are never retried by a timer.
/// </summary>
public sealed class FailureHandler(RuntimeLog log, RunLifecycle runs, TicketWorkflow workflow, Mailbox mail, Func<AppLimits> limits)
{
    private static readonly FailureKind[] Transient =
        [FailureKind.RateLimited, FailureKind.NetworkUnavailable, FailureKind.ProcessCrashed, FailureKind.ExecutionTimeout, FailureKind.ProviderError];

    public void Record(IDataSession s, AgentRun run, ProviderFailure failure, string accountKey, int maxRetries, bool allowRetry = true)
    {
        var ticket = s.Tickets.Get(run.TicketId)!;
        var agent = s.Teams.GetAgent(run.AgentId)!;
        var previousFailures = s.Runs.ListByTicket(ticket.Id)
            .Count(r => r.AssignmentEpoch == run.AssignmentEpoch && r.Id != run.Id && r.Status == RunStatus.Failed);
        // A protocol error or a hang on the same input repeats itself: one changed retry, then the manager decides.
        var epochRuns = s.Runs.ListByTicket(ticket.Id).Where(r => r.AssignmentEpoch == run.AssignmentEpoch).Select(r => r.Id).ToHashSet();
        var sameAgain = Deterministic.Contains(failure.Kind)
            && s.Runs.ListFailures(null, ticket.Id, 50).Any(f => f.Kind == failure.Kind && f.RunId != run.Id && f.RunId is { } fr && epochRuns.Contains(fr));
        var budget = s.Tickets.GetBudget(ticket.RootTicketId);
        var autoRetry = allowRetry && Transient.Contains(failure.Kind) && previousFailures < maxRetries && !sameAgain
            && budget is not null && budget.UsedRetries < budget.MaxRetries && budget.ExhaustedReason(s.Now) is null;

        var options = ticket.Origin == TicketOrigin.User
            ? new[] { "Повторить", "Ожидать", "Изменить настройки корня", "Отменить" }
            : new[] { "RequestRetry", "SetBlocked (ожидать)", "ReassignTicket", "CancelTicket", "FailTicket", "SendParentMessage Escalation" };
        var record = new FailureRecord
        {
            Id = Guid.NewGuid(), AgentId = run.AgentId, TicketId = run.TicketId, RunId = run.Id, Kind = failure.Kind,
            OccurredAt = s.Now, Evidence = log.Masker.Apply(failure.Evidence), LastProgressAt = run.LastProgressAt,
            RetryAfter = failure.RetryAfter, RecoveryOptions = options,
        };
        s.Runs.InsertFailure(record);
        UpdateAvailability(s, accountKey, failure);
        log.Emit(s, EventScope.Of(run), EventTypeOf(failure.Kind), $"{agent.Name}: {Describe(failure.Kind)}",
            EventSeverity.Error, EventDetail.Brief,
            new { kind = failure.Kind.ToString(), evidence = record.Evidence, retryAfter = failure.RetryAfter, autoRetry });

        DateTime? next = autoRetry ? NextAttempt(s.Now, previousFailures, failure.RetryAfter, limits().MaxRetryBackoffSeconds) : null;
        run.NextAttemptAt = next;
        runs.SetStatus(s, run, autoRetry ? RunStatus.RetryPending : RunStatus.Failed, $"{failure.Kind}: {Short(record.Evidence)}");
        if (!ticket.IsTerminal)
            workflow.Block(s, ticket, $"Сбой исполнителя: {Describe(failure.Kind)}");
        if (autoRetry)
            log.Emit(s, EventScope.Of(run), EventTypes.RetryScheduled, $"Автоповтор {agent.Name} в {next:HH:mm:ss} UTC", EventSeverity.Info);
        // No retry is blind, automatic or asked by the manager: the assignee learns what broke and what to do differently.
        mail.ToAssignee(s, ticket, PartyKind.System, null, MessageKind.Info,
            $"Прошлая попытка сорвалась: {Describe(failure.Kind)} ({Short(record.Evidence)}). {Advice(failure.Kind, record.Evidence)}", wake: false);

        var text = $"Сбой исполнителя {agent.Name} по задаче \"{ticket.Title}\" (TicketId {ticket.Id}).\n" +
                   $"Причина: {Describe(failure.Kind)}. Доказательства: {Short(record.Evidence)}.\n" +
                   (failure.RetryAfter is { } ra ? $"Провайдер сообщил время повтора: {ra:u}.\n" : "Время восстановления провайдер не сообщил.\n") +
                   (autoRetry ? $"Запланирован автоматический повтор ({next:u})." : "Автоповтора не будет. Нужно решение: " + string.Join(", ", options) + ".") +
                   ConfirmedResults(s, ticket);
        mail.ToCreator(s, ticket, PartyKind.System, null, MessageKind.Failure, text, wake: !autoRetry);
    }

    private static readonly FailureKind[] Deterministic = [FailureKind.ProviderError, FailureKind.ExecutionTimeout];

    /// <summary>What to change on the next attempt, written to the assignee with the retry.</summary>
    public static string Advice(FailureKind kind, string? evidence = null) => evidence is not null && TooLong(evidence)
        ? "Прошлый ответ получился слишком длинным и оборвался. Не повторяй его: проверь, что уже сделано (ReadTicket, fs_read), " +
          "и продолжай короткими ответами - большой текст пиши в файл по разделу за ход (fs_write с append), в отчёте давай путь к файлу и краткое содержание."
        : kind switch
    {
        FailureKind.ProviderError => "Не повторяй ход целиком: проверь, что уже сделано (ReadTicket), и ответь строго одним JSON по протоколу; большой текст передай ShareArtifact.",
        FailureKind.ExecutionTimeout => "Проверь, что уже сделано, и продолжай мелкими шагами: большую работу дели на части и передавай по мере готовности.",
        FailureKind.RateLimited => "Это лимит провайдера, а не твоя ошибка: продолжай с того места, где остановился.",
        _ => "Проверь, что уже сделано, прежде чем повторять действия.",
    };

    /// <summary>A cut or looping answer: the cure is shorter answers, not the same answer again.</summary>
    private static bool TooLong(string evidence) =>
        evidence.Contains("лимиту длины", StringComparison.OrdinalIgnoreCase) || evidence.Contains("repeating the same chunk", StringComparison.OrdinalIgnoreCase)
        || evidence.Contains("max_tokens", StringComparison.OrdinalIgnoreCase);

    public static string Describe(FailureKind kind) => kind switch
    {
        FailureKind.RateLimited => "лимит провайдера",
        FailureKind.NetworkUnavailable => "сеть недоступна",
        FailureKind.AuthRequired => "требуется авторизация",
        FailureKind.ProcessCrashed => "процесс CLI завершился с ошибкой",
        FailureKind.ExecutionTimeout => "провайдер молчал дольше допустимого (завис)",
        FailureKind.ToolFailure => "ошибка инструмента",
        FailureKind.ProviderError => "ошибка провайдера или ответ не по протоколу",
        _ => "причина неизвестна",
    };

    public static DateTime NextAttempt(DateTime now, int attempt, DateTime? retryAfter, int capSeconds)
    {
        var seconds = Math.Min(capSeconds, 5 * Math.Pow(2, attempt));
        var jitter = 1 + (Random.Shared.NextDouble() * 0.4 - 0.2);
        var backoff = now.AddSeconds(seconds * jitter);
        return retryAfter is { } ra && ra > backoff ? ra : backoff;
    }

    private static string ConfirmedResults(IDataSession s, Ticket ticket)
    {
        var artifacts = s.Tools.ListArtifactsByTicket(ticket.Id).Where(a => a.OwnerAgentId == ticket.AssignedToAgentId).ToList();
        return artifacts.Count == 0 ? "" : "\nПодтверждённые артефакты: " + string.Join(", ", artifacts.Select(a => $"{a.Name} ({a.Id})"));
    }

    private static void UpdateAvailability(IDataSession s, string accountKey, ProviderFailure f)
    {
        var availability = f.Kind switch
        {
            FailureKind.RateLimited => Availability.RateLimited,
            FailureKind.NetworkUnavailable => Availability.NetworkUnavailable,
            FailureKind.AuthRequired => Availability.AuthRequired,
            _ => (Availability?)null,
        };
        if (availability is { } a)
            s.Settings.UpsertAvailability(new AvailabilitySnapshot(accountKey, a, Short(f.Evidence), s.Now));
    }

    private static string EventTypeOf(FailureKind kind) => kind switch
    {
        FailureKind.RateLimited => EventTypes.AgentRateLimited,
        FailureKind.NetworkUnavailable => EventTypes.NetworkUnavailable,
        FailureKind.AuthRequired => EventTypes.ProviderAuthFailed,
        FailureKind.ProcessCrashed => EventTypes.ProcessExited,
        _ => EventTypes.FailureRecorded,
    };

    private static string Short(string s) => s.Length <= 300 ? s : s[..300] + "...";
}
