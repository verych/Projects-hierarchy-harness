using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Tools;

/// <summary>All tool transports resolve identity from storage, never from a model's DTO.</summary>
public static class ToolRunAccess
{
    public static RunContext RequireRunning(IDataSession session, Guid runId)
    {
        var run = session.Runs.Get(runId) ?? throw HarnessException.Denied("Запуск инструмента не найден.");
        var agent = session.Teams.GetAgent(run.AgentId) ?? throw HarnessException.Denied("Сотрудник не найден.");
        var context = CommandProcessor.RequireCurrent(session, new RunContext(run, agent));
        if (run.PotentiallyActive || session.Runs.GetExecutionOwner(agent.Id) != run.Id)
            throw HarnessException.Denied("Запуск не владеет исполнением сотрудника.");
        if (session.Tickets.Get(run.TicketId)!.Status is TicketStatus.Review or TicketStatus.Blocked)
            throw HarnessException.Denied("Тикет ожидает проверки или заблокирован: инструменты недоступны.");
        if (session.Tools.HasUnknownInvocations(runId))
            throw new HarnessException("OutcomeUnknown", "Есть инструмент с неизвестным исходом. Требуется сверка, новые действия запрещены.");
        return context;
    }

    public static void RequireTool(PermissionPolicy policy, string operation)
    {
        if (!ToolCatalog.IsGranted(policy, operation))
            throw HarnessException.Denied($"Инструмент {operation} не разрешён сотруднику.");
    }
}
