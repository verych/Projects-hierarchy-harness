import { useEffect, useState } from 'react';
import { call } from '../../bridge';
import { useApp } from '../../state/AppState';
import type { Failure, Run } from '../../types';
import { RunStatusText, ToolStateText, dateTime } from '../../ui/common';

interface RunsView {
  runs: Run[];
  sessions: { id: string; providerId: string; modelKey: string; state: string; createdAt: string; updatedAt: string }[];
  summaries: { version: number; coversFromEntryId: number; coversToEntryId: number; isEstimate: boolean; createdAt: string }[];
  tools: { id: string; tool: string; safeArgsJson: string; state: string; resultSummary: string | null; resultTruncated: boolean; createdAt: string }[];
  failures: Failure[];
}

export function SessionsTab({ agentId, part }: { agentId: string; part: 'tools' | 'sessions' }) {
  const app = useApp();
  const [view, setView] = useState<RunsView | null>(null);
  useEffect(() => { void call<RunsView>('agents.runs', { agentId }).then(setView).catch(() => undefined); }, [agentId, app.team?.version, app.team?.agents]);
  if (!view) return <div className="muted">Загрузка...</div>;

  if (part === 'tools')
    return view.tools.length === 0 ? <div className="muted">Инструменты не вызывались.</div> : (
      <table className="grid">
        <thead><tr><th>Время</th><th>Инструмент</th><th>Аргументы</th><th>Исход</th></tr></thead>
        <tbody>{view.tools.map((t) => (
          <tr key={t.id}>
            <td>{dateTime(t.createdAt)}</td><td>{t.tool}</td><td className="mono pre">{t.safeArgsJson}</td>
            <td><ToolStateText state={t.state} />{t.resultTruncated ? ' (вывод обрезан)' : ''}<div className="pre">{t.resultSummary}</div></td>
          </tr>))}
        </tbody>
      </table>
    );

  return (
    <>
      <div className="small muted">Запуски</div>
      <table className="grid">
        <thead><tr><th>Создан</th><th>Статус</th><th>Модель</th><th>Ходы</th><th>Причина</th></tr></thead>
        <tbody>{view.runs.map((r) => (
          <tr key={r.id} title={r.id}>
            <td>{dateTime(r.createdAt)}</td><td><RunStatusText status={r.status} />{r.potentiallyActive ? ' потенциально активен' : ''}</td>
            <td>{r.providerId}/{r.modelId} v{r.configVersion}</td><td>{r.turns}</td>
            <td className="pre">{r.waitReason ?? r.error ?? ''}{r.nextAttemptAt ? ` повтор ${dateTime(r.nextAttemptAt)}` : ''}</td>
          </tr>))}
        </tbody>
      </table>
      <div className="small muted" style={{ marginTop: 8 }}>Сессии провайдера (только этого сотрудника)</div>
      {view.sessions.map((s) => <div key={s.id} className="small">{s.providerId} / {s.modelKey}: {s.state}, обновлена {dateTime(s.updatedAt)}</div>)}
      <div className="small muted" style={{ marginTop: 8 }}>Сжатия контекста</div>
      {view.summaries.length === 0 && <div className="small">не было</div>}
      {view.summaries.map((s) => <div key={s.version} className="small">v{s.version}: записи #{s.coversFromEntryId}..#{s.coversToEntryId}{s.isEstimate ? ' (по оценке размера)' : ''}, {dateTime(s.createdAt)}</div>)}
    </>
  );
}
