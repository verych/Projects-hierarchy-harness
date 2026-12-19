import { useCallback, useEffect, useRef, useState } from 'react';
import { call, onPush } from '../bridge';
import { useApp } from '../state/AppState';
import type { Message, Team, Ticket } from '../types';
import { dateTime, time } from '../ui/common';
import { Markdown } from '../ui/Markdown';

export interface Thread { ticket: Ticket; messages: Message[] }

/** User tasks of the team (root tickets) with their user-facing messages, reloaded on every team event. */
export function useThreads(teamId: string) {
  const [threads, setThreads] = useState<Thread[]>([]);
  const load = useCallback(() => void call<Thread[]>('chat.list', { teamId }).then(setThreads).catch(() => undefined), [teamId]);
  useEffect(() => {
    load();
    let timer = 0;
    const off = onPush((ev) => { if (ev.some((e) => e.teamId === teamId)) { window.clearTimeout(timer); timer = window.setTimeout(load, 300); } });
    return () => { off(); window.clearTimeout(timer); };
  }, [teamId, load]);
  return { threads, reload: load };
}

type TaskState = { label: string; cls: string; live: boolean };

const kinds: Record<string, string> = {
  Assignment: 'поручение', Question: 'вопрос вам', Answer: 'ответ', Progress: 'ход работы', Report: 'итог', ChangesRequested: 'на доработку',
  Accepted: 'принято', Failure: 'сбой', Handoff: 'передача', Cancelled: 'отменено', Info: 'сообщение',
};
const planPrefix = '[План] ';

/** The question the team is waiting on: the last question to the user after the user's last message. */
function openQuestion(t: Thread): Message | undefined {
  const lastUser = Math.max(0, ...t.messages.filter((m) => m.senderKind === 'User').map((m) => Date.parse(m.createdAt)));
  return [...t.messages].reverse().find((m) => m.recipientKind === 'User' && m.kind === 'Question' && Date.parse(m.createdAt) > lastUser);
}

/** What the task needs from the user right now, for the indicator in the list. */
export function taskState(t: Thread): TaskState {
  const asks = openQuestion(t) !== undefined;
  switch (t.ticket.status) {
    case 'Review': return { label: 'на проверке у вас', cls: 'task-review', live: false };
    case 'Done': return { label: 'готово', cls: 'task-done', live: false };
    case 'Cancelled': return { label: 'остановлена', cls: 'task-off', live: false };
    case 'Failed': return { label: 'провал', cls: 'task-fail', live: false };
    case 'Blocked': return { label: 'остановлена, нажмите "Продолжить"', cls: 'task-ask', live: false };
    default: return asks ? { label: 'ждёт вашего ответа', cls: 'task-ask', live: false } : { label: 'команда работает', cls: 'task-live', live: true };
  }
}

/** Old and current tasks, newest first; "Новая задача" opens an empty screen. */
export function TaskList({ threads, selected, onSelect }: { threads: Thread[]; selected: string | null; onSelect(id: string | null): void }) {
  return (
    <div className="task-list">
      <button className={`task-new ${selected === null ? 'active' : ''}`} onClick={() => onSelect(null)}>+ Новая задача</button>
      {[...threads].reverse().map((t) => {
        const s = taskState(t);
        return (
          <div key={t.ticket.id} className={`task-item ${selected === t.ticket.id ? 'selected' : ''}`} onClick={() => onSelect(t.ticket.id)} title={t.ticket.title}>
            <span className={`task-dot ${s.cls} ${s.live ? 'pulse' : ''}`} />
            <div className="grow">
              <div className="task-title">{t.ticket.title}</div>
              <div className="task-meta">{s.label} · {dateTime(t.ticket.createdAt)}</div>
            </div>
          </div>
        );
      })}
    </div>
  );
}

/** Empty screen of a new task: nothing but the input. */
export function NewTask({ team, onStarted }: { team: Team; onStarted(id: string): void }) {
  const app = useApp();
  const [text, setText] = useState('');
  const start = async () => {
    const value = text.trim();
    if (!value) return;
    const t = await app.run(() => call<Ticket>('tasks.start', { teamId: team.id, title: value.split('\n')[0].slice(0, 200), description: value }));
    if (t) { setText(''); onStarted(t.id); }
  };
  return (
    <div className="task-empty">
      <textarea rows={6} autoFocus placeholder="Опишите новую задачу для команды..." value={text} onChange={(e) => setText(e.target.value)}
        onKeyDown={(e) => { if (e.key === 'Enter' && e.ctrlKey) void start(); }} aria-label="Новая задача" />
      <div className="row"><span className="grow" /><button className="primary" disabled={!text.trim()} onClick={() => void start()} title="Ctrl+Enter">Поручить</button></div>
    </div>
  );
}

/** The conversation of one task with the root: large, readable, with the actions this task allows right now. */
export function TaskChat({ thread, reload }: { thread: Thread; reload(): void }) {
  const app = useApp();
  const [text, setText] = useState('');
  const [comment, setComment] = useState('');
  const logRef = useRef<HTMLDivElement>(null);
  const t = thread.ticket;
  const terminal = ['Done', 'Failed', 'Cancelled'].includes(t.status);
  const state = taskState(thread);
  const asked = terminal ? undefined : openQuestion(thread);
  const nameOf = (id: string | null) => app.team?.agents.find((a) => a.id === id)?.name ?? 'команда';
  const rootName = nameOf(app.team?.rootAgentId ?? null);
  useEffect(() => { logRef.current?.scrollTo(0, logRef.current.scrollHeight); }, [thread.messages.length, t.id]);
  // Stopped parts of this task (after a failure or a restart): the task does not move until someone continues them.
  const [stopped, setStopped] = useState<Ticket[]>([]);
  useEffect(() => {
    if (terminal) { setStopped([]); return; }
    void call<Ticket[]>('tickets.list', { teamId: t.teamId })
      .then((all) => setStopped(all.filter((x) => x.rootTicketId === t.id && x.status === 'Blocked'))).catch(() => undefined);
  }, [t.id, t.teamId, t.version, thread.messages.length, terminal, app.team?.version]);

  const reply = async () => {
    const value = text.trim();
    if (!value) return;
    if (await app.run(() => call('tasks.reply', { rootTicketId: t.id, text: value })) !== undefined) { setText(''); reload(); }
  };
  const act = (op: string, payload: object) => void app.run(() => call(op, payload)).then(reload);

  return (
    <div className="task-chat">
      <div className="task-head">
        <span className={`task-dot ${state.cls} ${state.live ? 'pulse' : ''}`} />
        <b className="grow">{t.title}</b>
        <span className="small">{state.label}</span>
        {!terminal && t.status !== 'Review' && (
          <button className="danger" onClick={() => {
            if (window.confirm('Остановить задачу целиком? Все подзадачи команды тоже будут отменены.'))
              act('tickets.action', { ticketId: t.id, action: 'Cancel', reason: 'Остановлено пользователем' });
          }}>Остановить задачу</button>
        )}
      </div>
      <div className="task-log" ref={logRef}>
        {thread.messages.map((m) => {
          const mine = m.senderKind === 'User';
          const who = mine ? 'вы' : m.senderKind === 'System' ? 'система' : nameOf(m.senderAgentId);
          const plan = m.kind === 'Progress' && m.body.startsWith(planPrefix);
          // The assignment carries the harness conditions for the agent; the user sees only what they wrote.
          const body = mine && m.kind === 'Assignment'
            ? t.description + (t.acceptanceCriteria.trim() ? `\n\nКритерии готовности: ${t.acceptanceCriteria}` : '')
            : plan ? m.body.slice(planPrefix.length) : m.body;
          return (
            <div key={m.id} className={`msg ${mine ? 'mine' : ''} ${m.senderKind === 'System' ? 'system' : ''} ${m === asked ? 'asked' : ''}`}>
              <div className="msg-head">{time(m.createdAt)} · {who} · {plan ? 'план работы' : kinds[m.kind] ?? m.kind}</div>
              {plan ? <details><summary className="small muted">показать план</summary><Markdown text={body} /></details> : <Markdown text={body} />}
            </div>
          );
        })}
      </div>
      {t.status === 'Review' && (
        <div className="row task-review-bar">
          <span className="small">Команда сдала итог. Принять или вернуть на доработку?</span>
          <input className="grow" placeholder="Комментарий / замечания" value={comment} onChange={(e) => setComment(e.target.value)} />
          <button className="primary" onClick={() => act('tasks.accept', { rootTicketId: t.id, comment })}>Принять</button>
          <button disabled={!comment.trim()} onClick={() => act('tasks.return', { rootTicketId: t.id, comments: comment })}>Вернуть</button>
        </div>
      )}
      {stopped.length > 0 && (
        <div className="task-waiting">
          {stopped.map((x) => (
            <div key={x.id} className="row">
              <span className="grow">Остановлено{x.id === t.id ? '' : ` у сотрудника ${nameOf(x.assignedToAgentId)}`}: {x.blockReason ?? 'без причины'}</span>
              <button className="primary" onClick={() => act('tickets.retry', { ticketId: x.id, acknowledgeUnknown: false })}>Продолжить</button>
            </div>
          ))}
        </div>
      )}
      {asked && <div className="task-waiting">{nameOf(asked.senderAgentId)} ждёт вашего ответа на вопрос выше. Напишите ответ ниже.</div>}
      {!terminal && (
        <div className="row task-input">
          <textarea rows={3} className="grow" placeholder={asked ? `Ваш ответ: ${nameOf(asked.senderAgentId)}...` : `Написать по этой задаче (получит ${rootName})...`} value={text} onChange={(e) => setText(e.target.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && e.ctrlKey) void reply(); }} aria-label="Ответ по задаче" />
          <button className="primary" disabled={!text.trim()} onClick={() => void reply()} title="Ctrl+Enter">Ответить</button>
        </div>
      )}
    </div>
  );
}
