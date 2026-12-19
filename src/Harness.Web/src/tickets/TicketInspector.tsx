import { useEffect, useState } from 'react';
import { call, onPush } from '../bridge';
import { useApp } from '../state/AppState';
import type { TicketDetails } from '../types';
import { PlainText, RunStatusText, TicketStatusText, dateTime } from '../ui/common';
import { Markdown } from '../ui/Markdown';
import { ReassignDialog } from '../work/FailurePanel';

/** Ticket card: creator, assignee, brief, criteria, sub-tickets, messages, runs, failures, reassignments, artifacts. */
export function TicketInspector({ ticketId }: { ticketId: string }) {
  const app = useApp();
  const [d, setD] = useState<TicketDetails | null>(null);
  const [reassign, setReassign] = useState(false);

  useEffect(() => {
    const load = () => void call<TicketDetails>('tickets.get', { ticketId }).then(setD).catch(() => setD(null));
    load();
    let timer = 0;
    const off = onPush((ev) => { if (ev.some((e) => e.ticketId === ticketId)) { window.clearTimeout(timer); timer = window.setTimeout(load, 300); } });
    return () => { off(); window.clearTimeout(timer); };
  }, [ticketId]);

  if (!d) return <div className="panel-body muted">Загрузка...</div>;
  const t = d.ticket;
  const name = (id: string | null) => app.team?.agents.find((a) => a.id === id)?.name ?? (id ? '(удалён)' : 'пользователь');
  const terminal = ['Done', 'Failed', 'Cancelled'].includes(t.status);
  const act = (op: string, payload: object) => void app.run(() => call(op, payload));
  const candidates = app.team?.agents.filter((a) => a.parentId === t.createdByAgentId && a.id !== t.assignedToAgentId && a.isEnabled) ?? [];

  return (
    <div className="panel-body">
      <div className="row"><b className="grow">{t.title}</b><TicketStatusText status={t.status} /></div>
      <div className="small muted">
        {name(t.createdByAgentId)} -&gt; {name(t.assignedToAgentId)} · версия {t.version} · назначение #{t.assignmentEpoch} · {dateTime(t.createdAt)}
      </div>
      {t.blockReason && <div className="small warn">Причина блокировки: {t.blockReason}</div>}
      {t.pendingAction && <div className="small warn">Выполняется: {t.pendingAction} (ждёт подтверждённой остановки работы)</div>}
      <div className="row" style={{ margin: '6px 0' }}>
        <button onClick={() => { app.select({ agentId: t.assignedToAgentId }); app.setMode('work'); }}>К исполнителю</button>
        {!terminal && <button onClick={() => act('runtime.pause', { scope: 'Ticket', scopeId: t.id })}>Пауза</button>}
        {!terminal && <button onClick={() => act('runtime.resume', { scope: 'Ticket', scopeId: t.id })}>Продолжить</button>}
        {(t.status === 'Blocked' || terminal) && <button onClick={() => act('tickets.retry', { ticketId: t.id, acknowledgeUnknown: false })}>Повтор</button>}
        {!terminal && t.origin === 'Agent' && <button disabled={candidates.length === 0} onClick={() => setReassign(true)}>Переназначить</button>}
        {!terminal && <button className="danger" onClick={() => act('tickets.action', { ticketId: t.id, action: 'Cancel', reason: 'Отменено пользователем' })}>Отменить</button>}
      </div>
      <div className="card"><div className="small muted">Описание</div><PlainText text={t.description} />
        <div className="small muted" style={{ marginTop: 6 }}>Критерии готовности</div><PlainText text={t.acceptanceCriteria || 'не заданы'} /></div>
      {t.resultText && <div className="card"><div className="small muted">Официальный результат</div><Markdown text={t.resultText} /></div>}
      {d.budget && t.origin === 'User' && (
        <div className="small muted">Бюджет: запусков {d.budget.usedRuns}/{d.budget.maxRuns}, подзадач {d.budget.usedTickets}/{d.budget.maxTickets},
          повторов {d.budget.usedRetries}/{d.budget.maxRetries}, срок {dateTime(d.budget.deadline)}
          <button style={{ marginLeft: 6 }} onClick={() => act('tickets.raiseBudget', { rootTicketId: t.id, extraRuns: 20, extraTickets: 10, extraRetries: 3, extraMinutes: 60 })}>Увеличить</button>
        </div>
      )}
      {d.children.length > 0 && <Section title={`Подзадачи (${d.children.length})`}>
        {d.children.map((c) => <div key={c.id} className="list-row row" onClick={() => app.select({ ticketId: c.id })}><span className="grow">{c.title}</span><TicketStatusText status={c.status} /></div>)}
      </Section>}
      {d.dependencies.length > 0 && <Section title="Зависимости">
        {d.dependencies.map((dep) => <div key={dep.dependsOnTicketId} className="small row">
          ждёт
          <button onClick={() => app.select({ ticketId: dep.dependsOnTicketId })}>тикет {dep.dependsOnTicketId.slice(0, 8)}</button>
          {dep.isRequired ? ' · обязательная' : ' · необязательная'}
        </div>)}
      </Section>}
      <Section title={`Сообщения (${d.messages.length})`}>
        {d.messages.map((m) => (
          <div key={m.id} className="bubble"><div className="small muted">#{m.assignmentEpoch} {m.senderKind === 'Agent' ? name(m.senderAgentId) : m.senderKind} -&gt; {m.recipientKind === 'Agent' ? name(m.recipientAgentId) : m.recipientKind} · {m.kind} · {dateTime(m.createdAt)}</div><Markdown text={m.body} /></div>
        ))}
      </Section>
      <Section title={`Запуски (${d.runs.length})`}>
        {d.runs.map((r) => <div key={r.id} className="small row"><RunStatusText status={r.status} /> {name(r.agentId)} {r.modelId} ходов {r.turns} {r.error ?? r.waitReason ?? ''}</div>)}
      </Section>
      {d.failures.length > 0 && <Section title="Сбои">{d.failures.map((f) => <div key={f.id} className="small"><b>{f.kind}</b> {dateTime(f.occurredAt)}: <span className="mono">{f.evidence}</span></div>)}</Section>}
      {d.assignments.length > 1 && <Section title="Назначения">{d.assignments.map((a) => <div key={a.assignmentEpoch} className="small">#{a.assignmentEpoch}: {name(a.oldAgentId)} -&gt; {name(a.newAgentId)} ({a.reason}, {a.initiator})</div>)}</Section>}
      {d.artifacts.length > 0 && <Section title="Артефакты">{d.artifacts.map((a) => <details key={a.id}><summary>{a.name} v{a.version} ({name(a.ownerAgentId)})</summary><PlainText className="mono" text={a.preview} /></details>)}</Section>}
      {reassign && <ReassignDialog ticket={t} candidates={candidates} onClose={() => setReassign(false)} />}
    </div>
  );
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return <details open style={{ marginTop: 8 }}><summary className="small muted">{title}</summary>{children}</details>;
}
