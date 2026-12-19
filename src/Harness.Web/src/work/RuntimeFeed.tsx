import { useCallback, useEffect, useRef, useState } from 'react';
import { call } from '../bridge';
import { useFeed, type FeedFilter } from '../state/useFeed';
import { useApp } from '../state/AppState';
import type { Detail, EventDto } from '../types';
import { Modal, time } from '../ui/common';
import { VirtualList } from '../ui/VirtualList';

const presets: [string, Partial<FeedFilter>][] = [
  ['Вся работа', { onlyErrors: false, types: '' }],
  ['Ошибки', { onlyErrors: true, types: '' }],
  ['Ждут решения', { onlyErrors: false, types: 'FailureRecorded,AgentRateLimited,NetworkUnavailable,ProviderAuthFailed,BudgetExhausted,ApprovalRequested' }],
  ['Сейчас работают', { onlyErrors: false, types: 'RunStarted,AgentWorking,ToolStarted' }],
];

interface Props { teamId: string; agentId?: string | null; ticketId?: string | null; storageKey: string }

/** Administrative timeline: read-only projection of committed events, never given to any model. */
export function RuntimeFeed({ teamId, agentId, ticketId, storageKey }: Props) {
  const app = useApp();
  const [filter, setFilter] = useState<FeedFilter>({ teamId, agentId, ticketId, detail: 'Brief', onlyErrors: false, search: '', types: '' });
  const [follow, setFollow] = useState(true);
  const [details, setDetails] = useState<EventDto | null>(null);
  const loadedFilters = useRef(false);

  useEffect(() => {
    void call<string | null>('ui.get', { key: `feed.${storageKey}` }).then((v) => {
      if (v) setFilter((f) => ({ ...f, ...JSON.parse(v), teamId, agentId, ticketId }));
      loadedFilters.current = true;
    });
  }, [storageKey, teamId, agentId, ticketId]);

  useEffect(() => {
    if (!loadedFilters.current) return;
    const { detail, onlyErrors, search, types } = filter;
    void call('ui.set', { key: `feed.${storageKey}`, value: JSON.stringify({ detail, onlyErrors, search, types }) }).catch(() => undefined);
  }, [filter, storageKey]);

  const { events, hasOlder, loadOlder } = useFeed({ ...filter, teamId, agentId, ticketId });
  const [unseen, setUnseen] = useState(0);
  const lastSequence = useRef(0);
  useEffect(() => {
    const fresh = events.filter(e => e.sequence > lastSequence.current);
    if (!follow && lastSequence.current > 0 && fresh.length > 0) setUnseen(n => n + fresh.length);
    if (follow) setUnseen(0);
    lastSequence.current = Math.max(lastSequence.current, ...events.map(e => e.sequence));
  }, [events, follow]);

  const nearTop = useCallback(() => { if (hasOlder) void loadOlder(); }, [hasOlder, loadOlder]);
  const name = (id: string | null) => app.team?.agents.find((a) => a.id === id)?.name ?? '';

  return (
    <div style={{ display: 'flex', flexDirection: 'column', height: '100%', position: 'relative' }}>
      <div className="panel-head" style={{ flexWrap: 'wrap', fontWeight: 400 }}>
        {presets.map(([label, p]) => <button key={label} onClick={() => setFilter({ ...filter, ...p })}>{label}</button>)}
        <select value={filter.detail} onChange={(e) => setFilter({ ...filter, detail: e.target.value as Detail })} aria-label="Детализация">
          <option value="Brief">Кратко</option><option value="Detailed">Подробно</option><option value="Diagnostic">Диагностика</option>
        </select>
        <input placeholder="Поиск" value={filter.search} onChange={(e) => setFilter({ ...filter, search: e.target.value })} style={{ width: 140 }} />
        <span className="small muted">{events.length} в памяти</span>
      </div>
      <div style={{ flex: 1, minHeight: 0 }}>
        <VirtualList items={events} rowHeight={24} keyOf={(e) => e.id} follow={follow} onFollowChange={setFollow} onNearTop={nearTop}
          render={(e) => (
            <div className={`feed-row ${e.byUser ? 'user' : ''}`} onClick={() => setDetails(e)} title={e.summary}>
              <span className="time">{time(e.timestampUtc)}</span>
              <span className={`type ${e.severity === 'Error' ? 'err' : e.severity === 'Warning' ? 'warn' : ''}`}>{e.type}</span>
              <span className="muted" style={{ width: 110, flex: 'none', overflow: 'hidden' }}>{name(e.agentId)}</span>
              <span className="summary">{e.summary}</span>
            </div>
          )} />
      </div>
      {unseen > 0 && <button className="primary new-events" onClick={() => setFollow(true)}>{unseen} новых событий</button>}
      {details && (
        <Modal title={`${details.type} #${details.sequence}`} onClose={() => setDetails(null)}>
          <div className="small muted">{new Date(details.timestampUtc).toLocaleString()} {details.byUser ? '(действие пользователя)' : ''}</div>
          <div className="pre" style={{ margin: '8px 0' }}>{details.summary}</div>
          <div className="mono pre card">{pretty(details.safeDetailsJson)}</div>
          <div className="small mono">correlation: {details.correlationId}</div>
          <div className="row" style={{ marginTop: 8 }}>
            <button onClick={() => void navigator.clipboard.writeText(`${details.summary}\ncorrelation=${details.correlationId}`)}>Копировать</button>
            {details.agentId && <button onClick={() => { app.select({ agentId: details.agentId }); setDetails(null); }}>К сотруднику</button>}
            {details.ticketId && <button onClick={() => { app.select({ ticketId: details.ticketId }); app.setMode('tickets'); setDetails(null); }}>К тикету</button>}
          </div>
        </Modal>
      )}
    </div>
  );
}

function pretty(json: string) {
  try { return JSON.stringify(JSON.parse(json), null, 2); } catch { return json; }
}
