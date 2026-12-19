import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Failure, Ticket } from '../types';
import { Modal, dateTime } from '../ui/common';

const kindRu: Record<string, string> = {
  RateLimited: 'лимит провайдера', NetworkUnavailable: 'сеть недоступна', AuthRequired: 'требуется авторизация', ProcessCrashed: 'процесс CLI упал',
  ExecutionTimeout: 'нет прогресса (таймаут)', ToolFailure: 'ошибка инструмента', ProviderError: 'ошибка провайдера', UnknownFailure: 'причина неизвестна',
};

/** Classification, real evidence, retry-after only when known, affected ticket and allowed actions. */
export function FailurePanel({ agentId, onOpenTicket }: { agentId: string; onOpenTicket(id: string): void }) {
  const app = useApp();
  const [failure, setFailure] = useState<Failure | null>(null);
  const [ticket, setTicket] = useState<Ticket | null>(null);
  const [reassign, setReassign] = useState(false);

  useEffect(() => {
    void call<{ failures: Failure[] }>('agents.runs', { agentId }).then(async (v) => {
      const f = v.failures[0] ?? null;
      setFailure(f);
      setTicket(f?.ticketId ? (await call<{ ticket: Ticket }>('tickets.get', { ticketId: f.ticketId })).ticket : null);
    }).catch(() => undefined);
  }, [agentId, app.team]);

  if (!failure || !ticket || ticket.status !== 'Blocked') return null;
  const creator = app.team?.agents.find((a) => a.id === ticket.createdByAgentId);
  const candidates = app.team?.agents.filter((a) => a.parentId === creator?.id && a.id !== ticket.assignedToAgentId && a.isEnabled) ?? [];
  const act = async (fn: () => Promise<unknown>) => { await app.run(fn); await app.refreshTeam(); };

  return (
    <div className="card" style={{ borderColor: 'var(--err)' }}>
      <div className="err">Сбой: {kindRu[failure.kind] ?? failure.kind}</div>
      <div className="small">Задача: <a href="#" onClick={(e) => { e.preventDefault(); onOpenTicket(ticket.id); }}>{ticket.title}</a> ({ticket.blockReason})</div>
      <div className="small mono pre">{failure.evidence}</div>
      <div className="small muted">
        {dateTime(failure.occurredAt)}. {failure.retryAfter ? `Провайдер сообщил время повтора: ${dateTime(failure.retryAfter)}.` : 'Время восстановления провайдер не сообщил.'}
        {' '}Последний прогресс: {dateTime(failure.lastProgressAt) || 'неизвестно'}.
      </div>
      <div className="small muted">Руководитель {creator ? creator.name : '(пользователь)'} уведомлён служебным сообщением.</div>
      <div className="row" style={{ marginTop: 6 }}>
        <button onClick={() => void act(() => call('tickets.retry', { ticketId: ticket.id, acknowledgeUnknown: false }))}>Повторить</button>
        <button title="Задача остаётся заблокированной до решения">Ожидать</button>
        {ticket.origin === 'Agent' && <button disabled={candidates.length === 0} onClick={() => setReassign(true)}>Переназначить</button>}
        <button className="danger" onClick={() => void act(() => call('tickets.action', { ticketId: ticket.id, action: 'Cancel', reason: 'Отменено пользователем после сбоя' }))}>Отменить</button>
      </div>
      {reassign && <ReassignDialog ticket={ticket} candidates={candidates} onClose={() => setReassign(false)} />}
    </div>
  );
}

export function ReassignDialog({ ticket, candidates, onClose }: { ticket: Ticket; candidates: { id: string; name: string; role: string }[]; onClose(): void }) {
  const app = useApp();
  const [to, setTo] = useState(candidates[0]?.id ?? '');
  const [reason, setReason] = useState('');
  return (
    <Modal title="Переназначить задачу" onClose={onClose}>
      <p className="small muted">Только прямым подчинённым постановщика. Новый исполнитель получит бриф, критерии и подтверждённые результаты, но не личную историю прежнего.</p>
      <select className="field" value={to} onChange={(e) => setTo(e.target.value)}>
        {candidates.map((c) => <option key={c.id} value={c.id}>{c.name} ({c.role})</option>)}
      </select>
      <label>Причина</label>
      <input className="field" value={reason} onChange={(e) => setReason(e.target.value)} />
      <div className="row" style={{ marginTop: 10 }}>
        <button className="primary" disabled={!to || !reason.trim()} onClick={async () => {
          await app.run(() => call('tickets.action', { ticketId: ticket.id, action: 'Reassign', newAgentId: to, reason }));
          onClose();
        }}>Переназначить</button>
        <button onClick={onClose}>Отмена</button>
      </div>
    </Modal>
  );
}
