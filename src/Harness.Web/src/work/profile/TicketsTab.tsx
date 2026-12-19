import { useApp } from '../../state/AppState';
import { useEffect, useState } from 'react';
import { call } from '../../bridge';
import type { Ticket } from '../../types';
import { TicketStatusText } from '../../ui/common';

/**
 * Active, finished and blocked assignments of this agent, plus tickets it gave to its reports. With an open task only
 * the tickets of that task are shown by default: tickets of other tasks are noise there.
 */
export function TicketsTab({ agentId, taskId, onOpenTicket }: { agentId: string; taskId?: string | null; onOpenTicket(id: string): void }) {
  const app = useApp();
  const [tickets, setTickets] = useState<Ticket[]>([]);
  const teamId = app.team?.id;
  useEffect(() => { if (teamId) void call<Ticket[]>('tickets.list', { teamId }).then(setTickets).catch(() => undefined); }, [teamId, app.team?.version]);
  const [all, setAll] = useState(false);
  const scoped = taskId && !all ? tickets.filter((t) => t.rootTicketId === taskId) : tickets;
  const mine = scoped.filter((t) => t.assignedToAgentId === agentId);
  const given = scoped.filter((t) => t.createdByAgentId === agentId);
  const group = (title: string, list: Ticket[]) => (
    <>
      <div className="small muted" style={{ marginTop: 8 }}>{title} ({list.length})</div>
      {list.map((t) => (
        <div key={t.id} className="list-row row" onClick={() => onOpenTicket(t.id)}>
          <span className="grow">{t.title}</span><TicketStatusText status={t.status} />
        </div>
      ))}
    </>
  );
  return (
    <>
      {taskId && (
        <label className="row small" style={{ marginTop: 0 }}>
          <input type="checkbox" checked={all} onChange={(e) => setAll(e.target.checked)} /> все задачи, не только открытая
        </label>
      )}
      {group('Активные', mine.filter((t) => !['Done', 'Failed', 'Cancelled', 'Blocked'].includes(t.status)))}
      {group('Заблокированные', mine.filter((t) => t.status === 'Blocked'))}
      {group('Завершённые', mine.filter((t) => ['Done', 'Failed', 'Cancelled'].includes(t.status)))}
      {group('Поручено подчинённым', given)}
    </>
  );
}
