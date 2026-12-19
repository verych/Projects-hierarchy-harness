import { useEffect, useMemo, useState } from 'react';
import { call, onPush } from '../bridge';
import { useApp } from '../state/AppState';
import type { Ticket, TicketStatus } from '../types';
import { Splitter, TicketStatusText, useWidth } from '../ui/common';
import { TicketInspector } from './TicketInspector';

/** Full ticket tree of the team (only the user sees all of it), with status filter and search. */
export function TicketsView() {
  const app = useApp();
  const team = app.team;
  const [tickets, setTickets] = useState<Ticket[]>([]);
  const [status, setStatus] = useState<TicketStatus | ''>('');
  const [search, setSearch] = useState('');
  const [right, dragRight] = useWidth(480, 300, 900);
  const teamId = team?.id;

  useEffect(() => {
    if (!teamId) return;
    const load = () => void call<Ticket[]>('tickets.list', { teamId }).then(setTickets).catch(() => undefined);
    load();
    let timer = 0;
    const off = onPush((ev) => { if (ev.some((e) => e.ticketId)) { window.clearTimeout(timer); timer = window.setTimeout(load, 400); } });
    return () => { off(); window.clearTimeout(timer); };
  }, [teamId]);

  const rows = useMemo(() => {
    const byParent = new Map<string | null, Ticket[]>();
    for (const t of tickets) byParent.set(t.parentTicketId, [...(byParent.get(t.parentTicketId) ?? []), t]);
    const out: { t: Ticket; depth: number }[] = [];
    const stack = [...(byParent.get(null) ?? [])].reverse().map((t) => ({ t, depth: 0 }));
    while (stack.length) {
      const cur = stack.pop()!;
      out.push(cur);
      for (const c of [...(byParent.get(cur.t.id) ?? [])].reverse()) stack.push({ t: c, depth: cur.depth + 1 });
    }
    const q = search.toLowerCase();
    return out.filter(({ t }) => (!status || t.status === status) && (!q || t.title.toLowerCase().includes(q)));
  }, [tickets, status, search]);

  if (!team) return null;
  const name = (id: string | null) => team.agents.find((a) => a.id === id)?.name ?? (id ? '(удалён)' : 'пользователь');
  const selected = app.selection.ticketId;

  return (
    <div className="panels">
      <div className="panel center">
        <div className="panel-head" style={{ fontWeight: 400 }}>
          <input placeholder="Поиск" value={search} onChange={(e) => setSearch(e.target.value)} />
          <select value={status} onChange={(e) => setStatus(e.target.value as TicketStatus | '')}>
            <option value="">все статусы</option>
            {['Assigned', 'InProgress', 'Blocked', 'Review', 'Done', 'Failed', 'Cancelled'].map((s) => <option key={s}>{s}</option>)}
          </select>
          <span className="small muted">{rows.length} тикетов</span>
        </div>
        <div className="panel-body">
          {rows.map(({ t, depth }) => (
            <div key={t.id} className={`list-row row ${t.id === selected ? 'selected' : ''}`} style={{ paddingLeft: 6 + depth * 16 }}
              onClick={() => app.select({ ticketId: t.id })}>
              <span className="grow">{t.title}</span>
              <span className="small muted">{name(t.createdByAgentId)} -&gt; {name(t.assignedToAgentId)}</span>
              {t.pendingAction && <span className="small warn">{t.pendingAction}...</span>}
              <TicketStatusText status={t.status} />
            </div>
          ))}
        </div>
      </div>
      <Splitter onDrag={(dx) => dragRight(-dx)} />
      <div className="panel" style={{ width: right }}>
        {selected ? <TicketInspector ticketId={selected} /> : <div className="panel-body muted">Выберите тикет.</div>}
      </div>
    </div>
  );
}
