using System.Text;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Context;

/// <summary>Logical input of one model call, exactly what is shown in the admin "context" view.</summary>
public sealed record BuiltContext
{
    public string SystemPrompt { get; init; } = "";
    public IReadOnlyList<ProviderMessage> Messages { get; init; } = [];
    /// <summary>History entries after the given LastSentEntryId of the provider session.</summary>
    public IReadOnlyList<ProviderMessage> NewMessages { get; init; } = [];
    public long LastEntryId { get; init; }
    public int EstimatedTokens { get; init; }
    /// <summary>No exact tokenizer: the size is a conservative estimate.</summary>
    public bool IsEstimate { get; init; } = true;
    public long? SummaryCoversToEntryId { get; init; }
    /// <summary>Entries older than the kept tail, candidates for personal compaction.</summary>
    public IReadOnlyList<AgentHistoryEntry> CompactionCandidates { get; init; } = [];
}

/// <summary>
/// Builds the model input from the trusted AgentId only: its snapshot settings, its direct manager and
/// direct reports descriptions, its own memory, summary and personal history. Never the runtime log,
/// never other agents' instructions, memory or sessions, never the deep tree.
/// </summary>
public static class ContextBuilder
{
    private const int MaxHistoryEntries = 2000;

    /// <summary>Entries longer than this are shortened when even compaction did not make the context fit (squeeze).</summary>
    public const int SqueezeEntryChars = 4000;

    public static BuiltContext Build(IDataSession s, Guid agentId, AgentSnapshot cfg, long lastSentEntryId, string? toolPrompt = null,
        AgentCards? cards = null, bool squeeze = false, Guid? currentTicketId = null)
    {
        var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
        var summary = s.History.GetLatestSummary(agentId);
        var after = summary?.CoversToEntryId ?? 0;
        var entries = s.History.List(agentId, after, MaxHistoryEntries);
        var currentTicket = currentTicketId is { } current ? s.Tickets.Get(current) : null;
        if (currentTicket is not null && s.Tickets.Get(currentTicket.RootTicketId) is { } root)
        {
            // Each user task is worked on with its own history only: other tasks are noise that the model mixes in.
            entries = OfTask(s, entries, root);
            if (summary is not null && !SummaryOfTask(summary, root))
                summary = null;
        }
        if (squeeze)
            entries = entries.Select((e, i) => i >= entries.Count - 2 || e.Content.Length <= SqueezeEntryChars ? e : Squeezed(e)).ToList();

        var system = SystemPrompt(s, agent, cfg, cards) + Environment.NewLine + (toolPrompt ?? Tools.ToolPrompt.None);
        var messages = new List<ProviderMessage>();
        if (summary is not null)
            messages.Add(new ProviderMessage("user", $"[Сводка твоей предыдущей истории, версия {summary.Version}. Лимиты, возможности сотрудников, " +
                "запреты и договорённости из неё могли устареть: действуют только текущие условия харнеса и текущий тикет]\n" + summary.Content));
        messages.AddRange(entries.Select(ToMessage));
        var fresh = entries.Where(e => e.Id > lastSentEntryId).Select(ToMessage).ToList();
        // The last word of every turn: which task this turn is for. All commands of the turn land in that ticket.
        if (currentTicket is not null)
        {
            var anchor = new ProviderMessage("user", $"[Текущий ход: задача «{Short(currentTicket.Title)}» (TicketId {currentTicket.Id}). " +
                "Все команды этого хода относятся только к ней; записи по другим задачам здесь не обрабатывай.]");
            messages.Add(anchor);
            fresh.Add(anchor);
        }

        var keep = Math.Max(2, cfg.Context.KeepRecentEntries);
        return new BuiltContext
        {
            SystemPrompt = system,
            Messages = messages,
            NewMessages = fresh,
            LastEntryId = entries.Count > 0 ? entries[^1].Id : after,
            EstimatedTokens = Estimate(system) + messages.Sum(m => Estimate(m.Content) + 4),
            SummaryCoversToEntryId = summary?.CoversToEntryId,
            CompactionCandidates = entries.Count > keep ? entries.Take(entries.Count - keep).ToList() : [],
        };
    }

    /// <summary>
    /// Keeps the head and the tail of a huge old entry (a report, an article, tool output) with a note where the full
    /// text lives. Only the model input changes: the stored history stays complete.
    /// </summary>
    private static AgentHistoryEntry Squeezed(AgentHistoryEntry e) => e with
    {
        Content = e.Content[..1500] + $"\n...[запись сокращена харнесом для контекста: {e.Content.Length} символов; полный текст в тикете (ReadTicket) или артефакте (ReadArtifact)]...\n"
            + e.Content[^500..],
    };

    /// <summary>
    /// Personal history spans all tasks of the employee; a turn sees only the entries of its own user task. Entries
    /// without a ticket count when they were written while the task was open.
    /// </summary>
    private static List<AgentHistoryEntry> OfTask(IDataSession s, IReadOnlyList<AgentHistoryEntry> entries, Ticket root)
    {
        var roots = new Dictionary<Guid, Guid?>();
        Guid? RootOf(Guid ticketId)
        {
            if (!roots.TryGetValue(ticketId, out var id))
                roots[ticketId] = id = s.Tickets.Get(ticketId)?.RootTicketId;
            return id;
        }
        return entries.Where(e => e.TicketId is { } tid ? RootOf(tid) == root.Id : e.CreatedAt >= root.CreatedAt).ToList();
    }

    /// <summary>A summary made before the task started describes other tasks only.</summary>
    public static bool SummaryOfTask(AgentSummary summary, Ticket root) => summary.CreatedAt >= root.CreatedAt;

    private static string Short(string s) => s.Length <= 80 ? s : s[..80] + "...";

    /// <summary>Conservative estimate: about 3 characters per token for mixed Russian/English text.</summary>
    public static int Estimate(string text) => text.Length / 3 + 1;

    public static ProviderMessage ToMessage(AgentHistoryEntry e) => e.Kind switch
    {
        HistoryKind.ModelOutput => new ProviderMessage("assistant", e.Content),
        HistoryKind.CommandResult => new ProviderMessage("user", "[Результаты твоих команд]\n" + e.Content),
        HistoryKind.Summary => new ProviderMessage("user", "[Сводка]\n" + e.Content),
        HistoryKind.Note => new ProviderMessage("user", "[Твоя заметка]\n" + e.Content),
        _ => new ProviderMessage("user", e.Content),
    };

    private static string SystemPrompt(IDataSession s, Agent agent, AgentSnapshot cfg, AgentCards? cards)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Ты сотрудник \"{cfg.Name}\", должность: {cfg.Role}.");
        if (!string.IsNullOrWhiteSpace(cfg.RoleDescription))
            sb.AppendLine($"Твоя специализация: {cfg.RoleDescription}");
        if (cards is not null)
            sb.AppendLine("Твои возможности (по данным харнеса): " + cards.Card(s, agent) + ".");

        sb.AppendLine().AppendLine("ТВОЁ МЕСТО В ИЕРАРХИЧЕСКОЙ КОМАНДЕ:");
        var parent = agent.ParentId is { } pid ? s.Teams.GetAgent(pid) : null;
        sb.AppendLine(parent is null
            ? "Твой руководитель - пользователь (заказчик). Ты корневой сотрудник команды: вопросы по задаче задаёшь заказчику."
            : $"Твой непосредственный руководитель: {parent.Name} ({parent.Role}). {parent.RoleDescription} Свои вопросы задаёшь только ему.");

        var reports = s.Teams.ListAgents(agent.TeamId, false).Where(a => a.ParentId == agent.Id).ToList();
        if (reports.Count == 0)
            sb.AppendLine("Прямых подчинённых у тебя нет: работу выполняешь сам.");
        else
        {
            sb.AppendLine("Твои прямые подчинённые (только им можно поручать работу; на их вопросы отвечаешь ты сам, больше про них никто не знает):");
            foreach (var r in reports)
                sb.AppendLine($"- {r.Name} ({r.Role}), agentId={r.Id}{(r.IsEnabled ? "" : " [отключён]")}: {r.RoleDescription}"
                    + (cards is null ? "" : $" Возможности: {cards.Card(s, r)}" + (cards.TeamBelow(s, r) is { Length: > 0 } below ? "; " + below : "") + "."));
        }

        if (s.History.GetMemory(agent.Id) is { Content.Length: > 0 } memory)
            sb.AppendLine().AppendLine("Твоя личная память:").AppendLine(memory.Content);
        sb.AppendLine().Append(AgentProtocol.Rules);
        // The user's own instructions come last, after the general rules: they are the most specific, and long ones were lost
        // when they stood before the protocol. On the form of the result they win over the protocol's defaults.
        if (!string.IsNullOrWhiteSpace(cfg.Instructions))
            sb.AppendLine().AppendLine()
                .AppendLine("ТВОИ ЛИЧНЫЕ ИНСТРУКЦИИ (от пользователя; о виде и формате результата они главнее правил протокола выше):")
                .AppendLine(cfg.Instructions);
        return sb.ToString();
    }
}
