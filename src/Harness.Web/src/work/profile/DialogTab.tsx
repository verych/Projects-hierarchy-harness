import { useEffect, useState } from 'react';
import { call, onPush } from '../../bridge';
import type { Message, Ticket } from '../../types';
import { PlainText, TicketStatusText, dateTime } from '../../ui/common';

interface Thread { ticket: Ticket; current: boolean; messages: Message[] }

/**
 * Only the edge between this agent and its direct manager (or the user for the root). With an open task only that
 * task is shown, as the agent itself sees only it; other tasks are an archive behind a checkbox.
 */
export function DialogTab({ agentId, isRoot, taskId, onOpenTicket }: { agentId: string; isRoot: boolean; taskId?: string | null; onOpenTicket(id: string): void }) {
  const [all, setAll] = useState<Thread[]>([]);
  const [everything, setEverything] = useState(false);
  useEffect(() => {
    const load = () => void call<Thread[]>('agents.dialog', { agentId }).then(setAll).catch(() => undefined);
    load();
    let timer = 0;
    const off = onPush((ev) => { if (ev.some((e) => e.agentId === agentId)) { window.clearTimeout(timer); timer = window.setTimeout(load, 300); } });
    return () => { off(); window.clearTimeout(timer); };
  }, [agentId]);

  const threads = taskId && !everything ? all.filter((t) => t.ticket.rootTicketId === taskId) : all;
  return (
    <>
      <div className="small muted">{isRoot ? 'Переписка корня с пользователем' : 'Переписка с непосредственным руководителем'}</div>
      {taskId && (
        <label className="row small" style={{ marginTop: 4 }}>
          <input type="checkbox" checked={everything} onChange={(e) => setEverything(e.target.checked)} /> все задачи, не только открытая
        </label>
      )}
      {threads.length === 0 && <div className="muted">{taskId && !everything ? 'По этой задаче поручений сотруднику пока не было.' : 'Поручений пока не было.'}</div>}
      {threads.map(({ ticket, current, messages }) => (
        <div key={ticket.id} className="card" style={{ opacity: current ? 1 : 0.7 }}>
          <div className="row">
            <a href="#" onClick={(e) => { e.preventDefault(); onOpenTicket(ticket.id); }}>{ticket.title}</a>
            <TicketStatusText status={ticket.status} />
            {!current && <span className="small muted">архив: задача передана другому исполнителю</span>}
          </div>
          {messages.map((m) => {
            const mine = m.senderAgentId === agentId;
            return (
              <div key={m.id} className={`bubble ${mine ? '' : 'user'}`} style={mine ? { marginRight: '20%' } : {}}>
                <div className="small muted">{mine ? 'сотрудник' : m.senderKind === 'System' ? 'система' : m.senderKind === 'User' ? 'пользователь' : 'руководитель'} · {m.kind} · {dateTime(m.createdAt)}</div>
                <PlainText text={m.body} />
              </div>
            );
          })}
        </div>
      ))}
    </>
  );
}
