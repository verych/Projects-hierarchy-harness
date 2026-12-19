import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import { Modal, dateTime } from '../ui/common';

type Kind = 'CronTask' | 'IntervalTask' | 'ResourceWatch';
interface Item {
  id: string; name: string; kind: Kind; state: string; targetAgentId: string; targetName: string | null; ticketId: string | null;
  cronExpression: string | null; intervalSeconds: number | null; timeZoneId: string; nextDueUtc: string | null; lastScheduledForUtc: string | null;
  expiresAtUtc: string | null; checksDone: number; createdByUser: boolean; watchStateJson: string | null; payloadJson: string;
  missedRunPolicy: string; overlapPolicy: string; notify: string | null;
}
interface Run { id: string; scheduledForUtc: string; startedAtUtc: string | null; status: string; ticketId: string | null; errorCode: string | null; safeDetailsJson: string | null }
interface Preview { utc: string; local: string }

const kinds: [Kind, string][] = [['CronTask', 'По расписанию (cron)'], ['IntervalTask', 'Каждые N минут'], ['ResourceWatch', 'Ждать доступности ресурса']];
const templates = [
  { label: 'Каждое утро в 07:00', kind: 'CronTask' as Kind, cron: '0 7 * * *', missed: 'RunLatestWithinGrace' },
  { label: 'По будням в 09:00', kind: 'CronTask' as Kind, cron: '0 9 * * MON-FRI', missed: 'RunLatestWithinGrace' },
  { label: 'Каждые 3 минуты до доступности', kind: 'ResourceWatch' as Kind, cron: '*/3 * * * *', missed: 'Skip' },
];

/**
 * Schedules of the current team (spec 11 D12). They run only while the application is open and the PC is
 * awake; missed slots follow the chosen policy after start. Watches check without any LLM.
 */
export function SchedulesView() {
  const app = useApp();
  const [items, setItems] = useState<Item[]>([]);
  const [hosts, setHosts] = useState('');
  const [history, setHistory] = useState<{ item: Item; runs: Run[] } | null>(null);
  const [creating, setCreating] = useState(false);
  const teamId = app.team?.id;
  const load = () => { if (teamId) void call<Item[]>('schedules.list', { teamId }).then(setItems).catch(() => undefined); };
  useEffect(load, [teamId]);
  useEffect(() => { void call<{ hosts: string[] }>('schedules.allowedHosts').then((r) => setHosts(r.hosts.join(', '))).catch(() => undefined); }, []);
  if (!app.team) return <div className="panel-body muted">Выберите команду.</div>;
  const act = async (fn: () => Promise<unknown>) => { await app.run(fn); load(); };

  return (
    <div className="panel-body" style={{ maxWidth: 1100 }}>
      <div className="card warn small">Расписания и проверки работают, только пока приложение открыто и компьютер не спит.
        Пропущенные срабатывания обрабатываются по выбранной политике после запуска.</div>
      <div className="row"><h3 className="grow">Расписания команды</h3><button className="primary" onClick={() => setCreating(true)}>Новое расписание</button></div>
      {items.length === 0 && <div className="muted">Расписаний нет.</div>}
      {items.map((x) => {
        const watch = x.watchStateJson ? JSON.parse(x.watchStateJson) as { observed: string; lastCheckedAtUtc: string | null; consecutiveSuccesses: number } : null;
        return (
          <div key={x.id} className="card small">
            <div className="row">
              <b className="grow">{x.name}</b>
              <span>{x.state}</span>
            </div>
            <div>{kinds.find((k) => k[0] === x.kind)?.[1]} · {x.cronExpression ?? `каждые ${(x.intervalSeconds ?? 0) / 60} мин`} · {x.timeZoneId} · для {x.targetName}
              {x.createdByUser ? '' : ' · создано сотрудником'}</div>
            <div className="muted">Следующее: {dateTime(x.nextDueUtc) || 'нет'}{x.expiresAtUtc ? ` · до ${dateTime(x.expiresAtUtc)}` : ''} · пропуски: {x.missedRunPolicy} · пересечения: {x.overlapPolicy}</div>
            {watch && <div>Ресурс: {watch.observed}, проверок {x.checksDone}, успехов подряд {watch.consecutiveSuccesses}, последняя {dateTime(watch.lastCheckedAtUtc)}. Уведомление: {x.notify}</div>}
            <div className="row">
              {x.state === 'Active' && <button onClick={() => void act(() => call('schedules.setState', { scheduleId: x.id, state: 'Paused' }))}>Пауза</button>}
              {x.state === 'Paused' && <button onClick={() => void act(() => call('schedules.setState', { scheduleId: x.id, state: 'Active' }))}>Возобновить</button>}
              {x.state === 'Active' && <button onClick={() => void act(() => call('schedules.runNow', { scheduleId: x.id }))}>Выполнить сейчас</button>}
              <button onClick={() => void call<Run[]>('schedules.history', { scheduleId: x.id }).then((runs) => setHistory({ item: x, runs }))}>История</button>
              {(x.state === 'Active' || x.state === 'Paused') && <button className="danger" onClick={() => void act(() => call('schedules.setState', { scheduleId: x.id, state: 'Cancelled' }))}>Отменить</button>}
            </div>
          </div>
        );
      })}
      <h3>Адреса, которые сотрудники могут проверять</h3>
      <div className="small muted">Через запятую: example.org, *.local, 192.168.1.10:8080. Расписания пользователя могут проверять свой адрес без списка.</div>
      <div className="row">
        <input className="field grow" value={hosts} onChange={(e) => setHosts(e.target.value)} />
        <button onClick={() => void act(() => call('schedules.allowedHosts', { value: hosts }))}>Сохранить</button>
      </div>
      {history && (
        <Modal title={`История: ${history.item.name}`} onClose={() => setHistory(null)}>
          {history.runs.length === 0 && <div className="muted">Срабатываний ещё не было.</div>}
          {history.runs.map((r) => (
            <div key={r.id} className="small row">
              <span>{dateTime(r.scheduledForUtc)}</span><span>{r.status}</span><span className="muted grow">{r.errorCode ?? ''} {r.safeDetailsJson ?? ''}</span>
            </div>
          ))}
        </Modal>
      )}
      {creating && <CreateSchedule teamAgents={app.team.agents} onClose={() => { setCreating(false); load(); }} />}
    </div>
  );
}

function CreateSchedule({ teamAgents, onClose }: { teamAgents: { id: string; name: string }[]; onClose(): void }) {
  const app = useApp();
  const [kind, setKind] = useState<Kind>('CronTask');
  const [name, setName] = useState('');
  const [target, setTarget] = useState(teamAgents[0]?.id ?? '');
  const [ticketId, setTicketId] = useState('');
  const [cron, setCron] = useState('0 7 * * *');
  const [interval, setInterval] = useState(3);
  const [useCron, setUseCron] = useState(true);
  const [zone, setZone] = useState('');
  const [instruction, setInstruction] = useState('');
  const [url, setUrl] = useState('https://');
  const [missed, setMissed] = useState('RunLatestWithinGrace');
  const [overlap, setOverlap] = useState('QueueOne');
  const [ttl, setTtl] = useState(0);
  const [preview, setPreview] = useState<Preview[]>([]);

  useEffect(() => { void call<{ localZone: string }>('schedules.allowedHosts').then((r) => setZone(r.localZone)).catch(() => undefined); }, []);
  useEffect(() => {
    if (!zone) return;
    const t = window.setTimeout(() => void call<Preview[]>('schedules.preview', useCron ? { cron, timeZoneId: zone } : { intervalSeconds: interval * 60, timeZoneId: zone })
      .then(setPreview).catch(() => setPreview([])), 300);
    return () => window.clearTimeout(t);
  }, [cron, interval, useCron, zone]);

  const save = async () => {
    const payload = kind === 'ResourceWatch'
      ? { type: 'http', method: 'GET', url, expectedStatus: '2xx', timeoutSeconds: 10, successThreshold: 1, failureThreshold: 1, stopOnSuccess: true, notifyInitialAvailable: true }
      : { instruction };
    const r = await app.run(() => call('schedules.create', {
      targetAgentId: target, ticketId: ticketId || null, name, kind: kind === 'IntervalTask' || !useCron ? (kind === 'ResourceWatch' ? kind : 'IntervalTask') : kind,
      cron: useCron ? cron : null, intervalSeconds: useCron ? 0 : interval * 60, timeZoneId: zone, payload,
      missedRunPolicy: kind === 'ResourceWatch' ? 'Skip' : missed, overlapPolicy: kind === 'ResourceWatch' ? 'Skip' : overlap, ttlHours: ttl,
    }));
    if (r) onClose();
  };

  return (
    <Modal title="Новое расписание" onClose={onClose}>
      <div className="row" style={{ flexWrap: 'wrap' }}>{templates.map((t) => (
        <button key={t.label} onClick={() => { setKind(t.kind); setCron(t.cron); setUseCron(true); setMissed(t.missed); setName(t.label); }}>{t.label}</button>))}
      </div>
      <label>Название</label><input className="field" value={name} onChange={(e) => setName(e.target.value)} />
      <label>Тип</label>
      <select className="field" value={kind} onChange={(e) => setKind(e.target.value as Kind)}>{kinds.map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select>
      <label>Сотрудник</label>
      <select className="field" value={target} onChange={(e) => setTarget(e.target.value)}>{teamAgents.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select>
      <label>Тикет (для не корневого сотрудника и для наблюдения)</label>
      <input className="field mono" value={ticketId} placeholder="идентификатор открытого тикета" onChange={(e) => setTicketId(e.target.value)} />
      <label className="row" style={{ margin: 0 }}><input type="checkbox" checked={useCron} onChange={(e) => setUseCron(e.target.checked)} /> cron</label>
      {useCron ? <input className="field mono" value={cron} onChange={(e) => setCron(e.target.value)} />
        : <label className="row">каждые <input type="number" min={1} value={interval} onChange={(e) => setInterval(Number(e.target.value))} /> мин</label>}
      <label>Часовой пояс</label><input className="field" value={zone} onChange={(e) => setZone(e.target.value)} />
      <div className="small muted">Ближайшие срабатывания: {preview.map((p) => p.local).join('; ') || 'нет'}</div>
      {kind === 'ResourceWatch'
        ? <><label>Адрес (GET, ожидается 2xx)</label><input className="field" value={url} onChange={(e) => setUrl(e.target.value)} />
            <div className="small muted">Проверка идёт без модели. Когда ресурс станет доступен, руководитель сотрудника получит системное сообщение.</div></>
        : <><label>Поручение</label><textarea className="field" rows={4} value={instruction} onChange={(e) => setInstruction(e.target.value)} />
            <label>Пропущенные срабатывания</label>
            <select className="field" value={missed} onChange={(e) => setMissed(e.target.value)}>
              <option value="Skip">не догонять</option><option value="RunLatestWithinGrace">выполнить последнее, если опоздание до 4 часов</option>
              <option value="RunOnceImmediately">выполнить одно после запуска</option>
            </select>
            <label>Если предыдущее ещё идёт</label>
            <select className="field" value={overlap} onChange={(e) => setOverlap(e.target.value)}>
              <option value="Skip">пропустить</option><option value="QueueOne">поставить одно в очередь</option>
            </select></>}
      <label>Срок действия, часов (0 - без срока)</label><input type="number" min={0} value={ttl} onChange={(e) => setTtl(Number(e.target.value))} />
      <div className="row" style={{ marginTop: 8 }}>
        <button className="primary" disabled={!name.trim()} onClick={() => void save()}>Создать</button>
        <button onClick={onClose}>Отмена</button>
      </div>
    </Modal>
  );
}
