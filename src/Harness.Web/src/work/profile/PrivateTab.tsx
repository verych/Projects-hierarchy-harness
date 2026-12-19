import { useState } from 'react';
import { call } from '../../bridge';
import { useApp } from '../../state/AppState';
import { PlainText, dateTime } from '../../ui/common';

interface History { entries: { id: number; kind: string; ticketId: string | null; content: string; createdAt: string }[]; memory: string | null }
interface Ctx { systemPrompt: string; messages: { role: string; content: string }[]; estimatedTokens: number }

/** Private history and the exact logical model input: an explicit administrative request, never in the shared feed. */
export function PrivateTab({ agentId }: { agentId: string }) {
  const app = useApp();
  const [history, setHistory] = useState<History | null>(null);
  const [ctx, setCtx] = useState<Ctx | null>(null);
  return (
    <>
      <div className="small muted">Личные данные сотрудника видит только пользователь как администратор. Просмотр не меняет контекст модели.</div>
      <div className="row" style={{ margin: '6px 0' }}>
        <button onClick={() => void app.run(async () => setHistory(await call<History>('agents.privateHistory', { agentId })))}>Показать личную историю</button>
        <button onClick={() => void app.run(async () => setCtx(await call<Ctx>('agents.context', { agentId })))}>Показать вход модели</button>
      </div>
      {ctx && (
        <div className="card">
          <div className="small muted">Оценка размера: ~{ctx.estimatedTokens} токенов</div>
          <details><summary>Системный промпт</summary><PlainText className="mono" text={ctx.systemPrompt} /></details>
          {ctx.messages.map((m, i) => <div key={i} className="bubble"><div className="small muted">{m.role}</div><PlainText className="mono" text={m.content} /></div>)}
        </div>
      )}
      {history && (
        <>
          {history.memory && <div className="card"><div className="small muted">Личная память</div><PlainText text={history.memory} /></div>}
          {history.entries.map((e) => (
            <div key={e.id} className="card small">
              <div className="muted">#{e.id} {e.kind} {dateTime(e.createdAt)}</div>
              <PlainText className="mono" text={e.content} />
            </div>
          ))}
        </>
      )}
    </>
  );
}
