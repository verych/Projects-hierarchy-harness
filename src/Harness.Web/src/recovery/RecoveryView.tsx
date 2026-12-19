import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Run, Ticket } from '../types';
import { PlainText, RunStatusText, dateTime } from '../ui/common';
import { BackupsPanel } from './BackupsPanel';

interface RecoveryState {
  runs: Run[];
  interrupted: Run[];
  blocked: Ticket[];
  unknownTools: { id: string; tool: string; safeArgsJson: string; ticketId: string; createdAt: string; resultSummary: string | null }[];
  potentiallyActive: Run[];
  pauses: { id: string; kind: string; scopeId: string; createdAt: string }[];
  writeFault: string | null;
  workspaces: { leaseId: string; workspace: string; agentName: string; ticketId: string; path: string; state: string; dirtyState: string }[];
}

/** After a restart: what was interrupted, what has an unknown outcome and what may be continued. Nothing restarts by itself. */
export function RecoveryView() {
  const app = useApp();
  const [st, setSt] = useState<RecoveryState | null>(null);
  const load = () => void call<RecoveryState>('recovery.state').then(setSt).catch(() => undefined);
  useEffect(load, []);
  if (!st) return <div className="panel-body muted">Загрузка...</div>;
  const act = async (fn: () => Promise<unknown>) => { await app.run(fn); load(); };

  return (
    <div className="panel-body" style={{ maxWidth: 1000 }}>
      {st.writeFault && <div className="card err">Запись в базу остановлена: {st.writeFault}</div>}
      <h3>Заблокированные задачи ({st.blocked.length})</h3>
      {st.blocked.map((t) => {
        const unknown = st.unknownTools.filter((u) => u.ticketId === t.id);
        return (
          <div key={t.id} className="card">
            <div className="row"><b className="grow">{t.title}</b><span className="small warn">{t.blockReason}</span></div>
            {unknown.length > 0 && <div className="small err">Действий с неизвестным исходом: {unknown.length}. Проверьте файлы перед повтором: {unknown.map((u) => u.tool).join(', ')}</div>}
            <div className="row" style={{ marginTop: 4 }}>
              <button onClick={() => void act(() => call('tickets.retry', { ticketId: t.id, acknowledgeUnknown: false }))}>Продолжить</button>
              {unknown.length > 0 && <button className="danger" onClick={() => void act(() => call('tickets.retry', { ticketId: t.id, acknowledgeUnknown: true }))}>Я проверил, продолжить</button>}
              <button onClick={() => void act(() => call('tickets.action', { ticketId: t.id, action: 'Cancel', reason: 'Отменено при восстановлении' }))}>Отменить</button>
            </div>
          </div>
        );
      })}
      <h3>Действия с неизвестным исходом ({st.unknownTools.length})</h3>
      <p className="small muted">Сверка сравнивает записанный до действия план с тем, что сейчас на диске. Повтора не бывает.</p>
      {st.unknownTools.map((u) => (
        <div key={u.id} className="card small">
          <div className="row"><b>{u.tool}</b><span className="grow muted">{dateTime(u.createdAt)}</span>
            <button onClick={() => void act(() => call('tools.reconcile', { invocationId: u.id }))}>Сверить</button></div>
          <PlainText className="mono" text={u.safeArgsJson} />
          {u.resultSummary && <div className="warn">{u.resultSummary}</div>}
        </div>
      ))}
      <h3>Прерванные запуски ({st.interrupted.length})</h3>
      <p className="small muted">Прерваны перезапуском приложения. Продолжение создаёт новый запуск того же назначения; внешние действия заново не повторяются.</p>
      {st.interrupted.map((r) => (
        <div key={r.id} className="card row"><RunStatusText status={r.status} />
          <span className="grow small">тикет {r.ticketId.slice(0, 8)} · попытка {r.assignmentEpoch} · {r.error ?? 'без сообщения'}</span>
          <button onClick={() => void act(() => call('tickets.retry', { ticketId: r.ticketId, acknowledgeUnknown: false }))}>Продолжить</button>
        </div>
      ))}
      <h3>Потенциально активные процессы ({st.potentiallyActive.length})</h3>
      <p className="small muted">Остановка не подтверждена: новый исполнитель не пишет, пока вы не убедитесь, что процесса нет.</p>
      {st.potentiallyActive.map((r) => (
        <div key={r.id} className="card row"><RunStatusText status={r.status} /><span className="grow small">{r.error}</span>
          <button onClick={() => void act(() => call('runtime.confirmStopped', { runId: r.id }))}>Процесса нет, подтверждаю</button></div>
      ))}
      <h3>Рабочие каталоги проектов ({st.workspaces.length})</h3>
      {st.workspaces.length === 0 && <p className="small muted">Активных владений нет.</p>}
      {st.workspaces.map((w) => (
        <div key={w.leaseId} className="small row">{w.workspace} · {w.agentName} · {w.state} · Git: {w.dirtyState}
          <span className="grow mono truncated">{w.path}</span></div>
      ))}
      <p className="small muted">Управление worktree и интеграция результатов - в разделе "Проекты и владение записью".</p>
      <BackupsPanel />
      <h3>Незавершённые запуски ({st.runs.length})</h3>
      {st.runs.map((r) => <div key={r.id} className="small row"><RunStatusText status={r.status} /> {r.waitReason ?? ''} {dateTime(r.createdAt)}</div>)}
      <h3>Действующие паузы ({st.pauses.length})</h3>
      {st.pauses.map((p) => (
        <div key={p.id} className="small row">{p.kind} {p.scopeId} с {dateTime(p.createdAt)}
          <button onClick={() => void act(() => call('runtime.resume', { scope: p.kind, scopeId: p.scopeId }))}>Снять паузу</button></div>
      ))}
    </div>
  );
}
