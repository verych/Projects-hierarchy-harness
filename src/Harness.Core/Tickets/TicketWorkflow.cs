using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tickets;

/// <summary>Deadline is the assigner's own words ("к 18:00", "1 час"); it is written into the conditions, not enforced as a timeout.</summary>
public sealed record NewTicket(string Title, string Description, string AcceptanceCriteria, int Priority = 0, string? Deadline = null);

/// <summary>
/// Ticket state changes inside the caller's transaction. Each change checks the transition table,
/// the expected Version, writes the audit event and the addressed messages atomically.
/// </summary>
public sealed class TicketWorkflow(RuntimeLog log, Mailbox mail)
{
    /// <summary>Capability cards for the "Условия" block of assignments; without them the assignment is the plain brief.</summary>
    public Context.AgentCards? Cards { get; set; }

    public const string NoCriteriaNote =
        "Критерии готовности заказчик не задал: определи их сам, с учётом того, что умеет вся твоя команда, включая команды подчинённых (см. карточки): " +
        "не обещай невозможного и не урезай то, что команда может. Планку ставь по лучшему, что команда умеет: например, если результат - материал для людей (статья, пост, обзор), а в команде есть поиск картинок, иллюстрация нужна в каждом смысловом разделе, а не одна-две. Сообщи их заказчику одним сообщением (SendParentMessage kind=Progress) " +
        "и сразу начинай работу, ответа не жди: заказчик поправит, если захочет. Пиши по-человечески: короткий нумерованный список, " +
        "каждый пункт с новой строки, по сути задачи, без технических деталей того, как команда будет работать.";

    /// <summary>Assignment text: the brief, a note about missing criteria for the root and the conditions block.</summary>
    private string Assignment(IDataSession s, Ticket t, string? deadline)
    {
        var text = Brief(t);
        if (t.Origin == TicketOrigin.User && string.IsNullOrWhiteSpace(t.AcceptanceCriteria))
            text += "\n" + NoCriteriaNote;
        if (Cards is not null && s.Teams.GetAgent(t.AssignedToAgentId) is { } assignee)
            text += "\n\n" + Cards.Conditions(s, t, assignee, deadline);
        return text;
    }

    public Ticket CreateRoot(IDataSession s, Team team, NewTicket brief, AppLimits limits, Guid? retryOf = null)
    {
        Validate(brief);
        var id = Guid.NewGuid();
        var t = NewTicketRow(id, team.Id, null, id, TicketOrigin.User, null, team.RootAgentId, brief, s.Now, retryOf);
        s.Tickets.Insert(t);
        s.Tickets.InsertBudget(new RootBudget
        {
            RootTicketId = id, MaxRuns = limits.DefaultMaxRuns, MaxTickets = limits.DefaultMaxTickets,
            MaxRetries = limits.DefaultMaxRetries, Deadline = s.Now.AddMinutes(limits.DefaultDeadlineMinutes),
        });
        s.Tickets.InsertAssignment(new TicketAssignment(id, 1, null, team.RootAgentId, "Поручение пользователя", "user", null, s.Now));
        log.Emit(s, EventScope.Of(t), EventTypes.TaskCreated, $"Пользователь поручил: {t.Title}", byUser: true);
        mail.ToAssignee(s, t, PartyKind.User, null, MessageKind.Assignment, Assignment(s, t, brief.Deadline));
        return t;
    }

    /// <summary>Creates a ticket for a direct report of the creator, under the ticket the creator works on.</summary>
    public Ticket CreateChild(IDataSession s, Ticket parentTicket, Agent creator, Agent assignee, NewTicket brief,
        IReadOnlyList<Guid> dependsOn, Guid? retryOf = null)
    {
        Validate(brief);
        if (parentTicket.AssignedToAgentId != creator.Id || parentTicket.IsTerminal)
            throw HarnessException.Denied("Дочерний тикет создаётся только в открытом тикете, исполнителем которого вы являетесь.");
        if (!TicketAccess.IsDirectReport(creator, assignee))
            throw HarnessException.Denied("Поручение можно дать только своему непосредственному подчинённому.");
        if (!assignee.IsEnabled)
            throw HarnessException.Invalid($"Сотрудник {assignee.Name} отключён.");
        ChargeTicket(s, parentTicket.RootTicketId);

        var t = NewTicketRow(Guid.NewGuid(), parentTicket.TeamId, parentTicket.Id, parentTicket.RootTicketId,
            TicketOrigin.Agent, creator.Id, assignee.Id, brief, s.Now, retryOf);
        s.Tickets.Insert(t);
        s.Tickets.InsertAssignment(new TicketAssignment(t.Id, 1, null, assignee.Id, "Делегирование", "agent", null, s.Now));
        foreach (var dep in dependsOn.Distinct())
            AddDependency(s, t, dep);
        log.Emit(s, new(t.TeamId, creator.Id, t.Id), EventTypes.TaskAssigned, $"{creator.Name} поручил {assignee.Name}: {t.Title}");
        mail.ToAssignee(s, t, PartyKind.Agent, creator.Id, MessageKind.Assignment, Assignment(s, t, brief.Deadline));
        if (UnmetDependency(s, t) is { } waitFor)
            Block(s, t, $"Ожидает зависимость: {waitFor}");
        return t;
    }

    public void MarkInProgress(IDataSession s, Ticket t)
    {
        if (t.Status == TicketStatus.Assigned)
            SetStatus(s, t, TicketStatus.InProgress, "Запуск исполнителя", "system");
    }

    public void Block(IDataSession s, Ticket t, string reason, string author = "system")
    {
        if (t.Status == TicketStatus.Blocked)
        {
            Save(s, t, () => t.BlockReason = reason);
            return;
        }
        var resume = t.Status;
        SetStatus(s, t, TicketStatus.Blocked, reason, author, () =>
        {
            t.ResumeStatus = resume;
            t.BlockReason = reason;
        });
    }

    /// <summary>Returns the ticket to its ResumeStatus; never declares it finished.</summary>
    public void Unblock(IDataSession s, Ticket t, string reason, string author = "system")
    {
        if (t.Status != TicketStatus.Blocked)
            return;
        var to = t.ResumeStatus ?? TicketStatus.Assigned;
        SetStatus(s, t, to, reason, author, () =>
        {
            t.BlockReason = null;
            t.ResumeStatus = null;
        });
    }

    public void SubmitReport(IDataSession s, Ticket t, Agent assignee, string result, IReadOnlyCollection<Guid> waivedChildren)
    {
        if (t.AssignedToAgentId != assignee.Id)
            throw HarnessException.Denied("Отчёт сдаёт только текущий исполнитель тикета.");
        if (t.Status != TicketStatus.InProgress)
            throw HarnessException.Invalid($"Отчёт можно сдать только из InProgress (сейчас {t.Status}).");
        if (string.IsNullOrWhiteSpace(result))
            throw HarnessException.Invalid("Отчёт пустой.");
        var children = s.Tickets.ListChildren(t.Id);
        if (children.FirstOrDefault(c => !c.IsTerminal) is { } open)
            throw HarnessException.Invalid($"Подзадача \"{open.Title}\" ещё не закрыта: дождитесь результата или отмените её.");
        if (children.FirstOrDefault(c => c.Status != TicketStatus.Done && !waivedChildren.Contains(c.Id)) is { } failed)
            throw HarnessException.Invalid($"Подзадача \"{failed.Title}\" в статусе {failed.Status}. Укажите её в waivedChildTicketIds и обоснуйте в отчёте.");

        SetStatus(s, t, TicketStatus.Review, "Исполнитель сдал результат", "agent", () => t.ResultText = result);
        mail.ToCreator(s, t, PartyKind.Agent, assignee.Id, MessageKind.Report, result + ReportFacts(s, t, children));
    }

    /// <summary>
    /// Facts from the journal attached to a report, so the reviewer checks the assignee's words against them:
    /// sub-tasks with status and close reason, artifacts handed over on this ticket, failed attempts.
    /// </summary>
    public static string ReportFacts(IDataSession s, Ticket t, IReadOnlyList<Ticket> children)
    {
        var artifacts = s.Tools.ListArtifactsByTicket(t.Id).Where(a => a.OwnerAgentId == t.AssignedToAgentId).ToList();
        var failed = s.Runs.ListByTicket(t.Id).Count(r => r.Status == RunStatus.Failed);
        var files = ChangedFiles(s, t);
        if (children.Count == 0 && artifacts.Count == 0 && failed == 0 && files.Count == 0)
            return "";
        var sb = new System.Text.StringBuilder("\n\n[Справка харнеса по журналу]");
        // Whatever the report says, the reader learns which files the work produced (a model's own commands included).
        foreach (var f in files)
            sb.Append($"\n- Файл в рабочей папке: {f.FullName} ({f.Length / 1024} КБ, изменён {f.LastWriteTimeUtc:HH:mm} UTC)");
        foreach (var c in children)
        {
            var who = s.Teams.GetAgent(c.AssignedToAgentId)?.Name ?? "?";
            sb.Append($"\n- Подзадача \"{c.Title}\" ({who}): {c.Status}");
            if (c.Status is TicketStatus.Cancelled or TicketStatus.Failed
                && s.Messages.ListByTicket(c.Id).LastOrDefault(m => m.Kind == MessageKind.Cancelled) is { } closed)
                sb.Append(" - ").Append(closed.Body.Length > 300 ? closed.Body[..300] : closed.Body);
            var childFails = s.Runs.ListByTicket(c.Id).Count(r => r.Status == RunStatus.Failed);
            if (childFails > 0)
                sb.Append($"; сбоев запусков: {childFails}");
        }
        foreach (var a in artifacts)
            sb.Append($"\n- Артефакт \"{a.Name}\" v{a.Version}, artifactId={a.Id}, {a.Content.Length} символов");
        if (failed > 0)
            sb.Append($"\n- Сбоев запусков исполнителя по этой задаче: {failed}");
        return sb.ToString();
    }

    /// <summary>
    /// Documents in the team folders written while this ticket was worked on, newest first. Pictures and helper files are left
    /// out (they live inside the documents), so the list names the results, not the scaffolding.
    /// </summary>
    private static List<FileInfo> ChangedFiles(IDataSession s, Ticket t)
    {
        string[] documents = [".html", ".htm", ".md", ".txt", ".pdf", ".docx", ".csv", ".json"];
        var found = new List<FileInfo>();
        foreach (var folder in Tools.TeamFolders.List(s, t.TeamId))
        {
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                found.AddRange(new DirectoryInfo(folder.Path).EnumerateFiles("*", options).Take(5000)
                    .Where(f => f.LastWriteTimeUtc >= t.CreatedAt && documents.Contains(f.Extension, StringComparer.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be read only leaves the list shorter.
            }
        }
        return found.OrderByDescending(f => f.LastWriteTimeUtc).Take(10).ToList();
    }

    public void Accept(IDataSession s, Ticket t, PartyKind by, Guid? byAgentId, string comment)
    {
        RequireCreator(t, by, byAgentId);
        if (t.Status != TicketStatus.Review)
            throw HarnessException.Invalid($"Принять можно только результат в Review (сейчас {t.Status}).");
        SetStatus(s, t, TicketStatus.Done, "Результат принят", AuthorName(by), () => t.CompletedAt = s.Now);
        mail.ToAssignee(s, t, by, byAgentId, MessageKind.Accepted, string.IsNullOrWhiteSpace(comment) ? "Принято." : comment, wake: false);
        log.Emit(s, EventScope.Of(t), EventTypes.TaskCompleted, $"Выполнено: {t.Title}", byUser: by == PartyKind.User);
        ReleaseDependents(s, t);
    }

    public void RequestChanges(IDataSession s, Ticket t, PartyKind by, Guid? byAgentId, string comments)
    {
        RequireCreator(t, by, byAgentId);
        if (t.Status != TicketStatus.Review)
            throw HarnessException.Invalid($"Вернуть на доработку можно только из Review (сейчас {t.Status}).");
        if (string.IsNullOrWhiteSpace(comments))
            throw HarnessException.Invalid("Укажите замечания для доработки.");
        SetStatus(s, t, TicketStatus.Assigned, "Возврат на доработку", AuthorName(by));
        mail.ToAssignee(s, t, by, byAgentId, MessageKind.ChangesRequested, comments);
    }

    /// <summary>
    /// Final close to Cancelled/Failed after runs are confirmed stopped. Unfinished children are cancelled first.
    /// </summary>
    public void Close(IDataSession s, Ticket t, TicketStatus terminal, string reason, string author)
    {
        if (terminal is not (TicketStatus.Cancelled or TicketStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(terminal));
        foreach (var child in s.Tickets.ListChildren(t.Id).Where(c => !c.IsTerminal))
            Close(s, child, TicketStatus.Cancelled, "Отменён вместе с родительской задачей", author);
        if (t.IsTerminal)
            return;
        SetStatus(s, t, terminal, reason, author, () => t.CompletedAt = s.Now);
        mail.ToAssignee(s, t, PartyKind.System, null, MessageKind.Cancelled, $"Тикет закрыт ({terminal}): {reason}", wake: false);
        NotifyDependents(s, t);
    }

    public void AddDependency(IDataSession s, Ticket t, Guid dependsOnId)
    {
        var dep = s.Tickets.Get(dependsOnId);
        if (dep is null || dep.Id == t.Id || dep.ParentTicketId != t.ParentTicketId || dep.CreatedByAgentId != t.CreatedByAgentId)
            throw HarnessException.Denied("Зависимость возможна только между подзадачами одного постановщика в одной задаче.");
        if (DependsTransitively(s, dep.Id, t.Id))
            throw HarnessException.Invalid("Зависимость создаёт цикл.");
        s.Tickets.InsertDependency(new TicketDependency(t.Id, dep.Id, IsRequired: true));
    }

    public static string Brief(Ticket t) =>
        $"Задача: {t.Title}\nОписание: {t.Description}\nКритерии готовности: {t.AcceptanceCriteria}\nTicketId: {t.Id}";

    public void SetStatus(IDataSession s, Ticket t, TicketStatus to, string reason, string author, Action? mutate = null)
    {
        TicketTransitions.Require(t, to);
        var from = t.Status;
        Save(s, t, () =>
        {
            t.Status = to;
            mutate?.Invoke();
        });
        log.Emit(s, EventScope.Of(t), EventTypes.TicketStatusChanged, $"{t.Title}: {from} -> {to} ({reason})",
            severity: to is TicketStatus.Blocked or TicketStatus.Failed ? EventSeverity.Warning : EventSeverity.Info,
            details: new { from = from.ToString(), to = to.ToString(), reason, author }, byUser: author == "user");
    }

    private static void Save(IDataSession s, Ticket t, Action mutate)
    {
        var expected = t.Version;
        mutate();
        t.Version = expected + 1;
        t.UpdatedAt = s.Now;
        s.Tickets.Update(t, expected);
    }

    private void ReleaseDependents(IDataSession s, Ticket done)
    {
        foreach (var d in s.Tickets.ListDependents(done.Id))
        {
            var dependent = s.Tickets.Get(d.TicketId);
            if (dependent is { Status: TicketStatus.Blocked } && UnmetDependency(s, dependent) is null
                && dependent.BlockReason?.StartsWith("Ожидает зависимость", StringComparison.Ordinal) == true)
                Unblock(s, dependent, "Зависимость выполнена");
        }
    }

    private void NotifyDependents(IDataSession s, Ticket closed)
    {
        foreach (var d in s.Tickets.ListDependents(closed.Id).Where(d => d.IsRequired))
        {
            var dependent = s.Tickets.Get(d.TicketId);
            if (dependent is null || dependent.IsTerminal)
                continue;
            Block(s, dependent, $"Обязательная зависимость \"{closed.Title}\" в статусе {closed.Status}: нужно решение постановщика");
            mail.ToCreator(s, dependent, PartyKind.System, null, MessageKind.Info,
                $"Тикет \"{dependent.Title}\" заблокирован: зависимость \"{closed.Title}\" завершилась как {closed.Status}.");
        }
    }

    private static string? UnmetDependency(IDataSession s, Ticket t) =>
        s.Tickets.ListDependencies(t.Id).Where(d => d.IsRequired)
            .Select(d => s.Tickets.Get(d.DependsOnTicketId))
            .FirstOrDefault(dep => dep is not null && dep.Status != TicketStatus.Done)?.Title;

    private static bool DependsTransitively(IDataSession s, Guid fromId, Guid targetId)
    {
        var stack = new Stack<Guid>([fromId]);
        var seen = new HashSet<Guid>();
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == targetId)
                return true;
            if (!seen.Add(current))
                continue;
            foreach (var d in s.Tickets.ListDependencies(current))
                stack.Push(d.DependsOnTicketId);
        }
        return false;
    }

    private static void ChargeTicket(IDataSession s, Guid rootTicketId)
    {
        var budget = s.Tickets.GetBudget(rootTicketId) ?? throw HarnessException.NotFound("Бюджет поручения");
        if (budget.ExhaustedReason(s.Now) is { } why)
            throw HarnessException.Invalid(why + ". Попросите пользователя увеличить бюджет.");
        budget.UsedTickets++;
        s.Tickets.UpdateBudget(budget);
    }

    private static void RequireCreator(Ticket t, PartyKind by, Guid? byAgentId)
    {
        var ok = t.Origin == TicketOrigin.User ? by == PartyKind.User : by == PartyKind.Agent && byAgentId == t.CreatedByAgentId;
        if (!ok)
            throw HarnessException.Denied("Это решение принимает постановщик тикета.");
    }

    private static string AuthorName(PartyKind by) => by == PartyKind.User ? "user" : "agent";

    private static void Validate(NewTicket b)
    {
        if (string.IsNullOrWhiteSpace(b.Title))
            throw HarnessException.Invalid("У тикета должно быть название.");
        if (b.Title.Length > 300 || b.Description.Length > 20000 || b.AcceptanceCriteria.Length > 10000)
            throw HarnessException.Invalid("Тикет слишком большой: сократите описание.");
    }

    private static Ticket NewTicketRow(Guid id, Guid teamId, Guid? parentId, Guid rootId, TicketOrigin origin, Guid? creator,
        Guid assignee, NewTicket b, DateTime now, Guid? retryOf) => new()
    {
        Id = id, TeamId = teamId, ParentTicketId = parentId, RootTicketId = rootId, Origin = origin,
        CreatedByAgentId = creator, AssignedToAgentId = assignee, Title = b.Title.Trim(), Description = b.Description,
        AcceptanceCriteria = b.AcceptanceCriteria, Priority = b.Priority, Status = TicketStatus.Assigned,
        CreatedAt = now, UpdatedAt = now, CorrelationId = Guid.NewGuid(), Version = 1, AssignmentEpoch = 1, RetryOfTicketId = retryOf,
    };
}
