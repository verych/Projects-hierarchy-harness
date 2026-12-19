import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Limits, Profile } from '../types';
import { ProviderForm } from './ProviderForm';

/** Connection profiles (explicitly saved by the user), execution limits and diagnostics export. */
export function SettingsView() {
  const app = useApp();
  const [profiles, setProfiles] = useState<Profile[]>([]);
  const [editing, setEditing] = useState<Profile | 'new' | null>(null);
  const [limits, setLimits] = useState<Limits | null>(null);
  const [exported, setExported] = useState<string | null>(null);
  const [checks, setChecks] = useState<Record<string, string>>({});

  const load = () => {
    void call<{ profiles: Profile[] }>('providers.list').then((r) => setProfiles(r.profiles)).catch(() => undefined);
    void call<Limits>('settings.limits').then(setLimits).catch(() => undefined);
  };
  useEffect(load, []);

  const num = (k: keyof Limits) => (
    <div><label>{labels[k]}</label><input type="number" value={limits?.[k] ?? 0} onChange={(e) => limits && setLimits({ ...limits, [k]: Number(e.target.value) })} /></div>
  );

  return (
    <div className="panel-body" style={{ maxWidth: 980 }}>
      <h3>Подключения провайдеров</h3>
      <p className="small muted">Платный API не включается автоматически. Для Claude используется вход самого Claude Code; для API - выбранный OpenAI-совместимый сервер.</p>
      {profiles.map((p) => (
        <div key={p.id} className="card row">
          <span className="grow"><b>{p.name}</b> <span className="muted small">{p.providerId}</span>
            {p.capabilities?.admissionBlocker && <div className="small err">не допущен: {p.capabilities.admissionBlocker}</div>}
            {checks[p.id] && <div className="small pre">{checks[p.id]}</div>}
            {p.capabilities && !p.capabilities.admissionBlocker && <div className="small muted">проверено: {p.capabilities.toolVersion ?? ''} {new Date(p.capabilities.checkedAt).getFullYear() > 1970 ? new Date(p.capabilities.checkedAt).toLocaleString() : ''}</div>}
          </span>
          {p.providerId !== 'test' && <button onClick={() => setEditing(p)}>Изменить</button>}
          {p.providerId !== 'test' && <button onClick={async () => {
            const r = await app.run(() => call<{ ok: boolean; message: string }>('providers.check', { profileId: p.id }));
            if (r) setChecks({ ...checks, [p.id]: `${r.ok ? 'OK' : 'Ошибка'}: ${r.message}` });
            load();
          }}>Проверить</button>}
        </div>
      ))}
      <button onClick={() => setEditing('new')}>Добавить профиль</button>
      {editing && <ProviderForm profile={editing === 'new' ? null : editing} onClose={() => { setEditing(null); load(); }} />}

      <h3>Лимиты исполнения</h3>
      {limits && (
        <div className="row" style={{ alignItems: 'flex-end' }}>
          {num('globalConcurrency')}{num('defaultMaxRuns')}{num('defaultMaxTickets')}{num('defaultMaxRetries')}{num('defaultDeadlineMinutes')}{num('maxRetryBackoffSeconds')}
          <button className="primary" onClick={() => void app.run(() => call('settings.saveLimits', { limits }))}>Сохранить лимиты</button>
        </div>
      )}
      <p className="small muted">Бюджет поручения общий для всего дерева делегирования: запуски, подзадачи, повторы и срок не обнуляются у потомков.</p>

      <h3>Диагностика</h3>
      <div className="row">
        <button onClick={async () => {
          const r = await app.run(() => call<{ path: string }>('diagnostics.export', { teamId: app.team?.id ?? null, includePrivate: false }));
          if (r) setExported(r.path);
        }}>Экспорт диагностики (без личных переписок)</button>
        {exported && <><span className="small mono">{exported}</span><button onClick={() => void app.run(() => call('system.revealExport', { path: exported }))}>Показать файл</button></>}
      </div>
    </div>
  );
}

const labels: Record<keyof Limits, string> = {
  globalConcurrency: 'Параллельных запусков', defaultMaxRuns: 'Запусков на поручение', defaultMaxTickets: 'Подзадач на поручение',
  defaultMaxRetries: 'Повторов на поручение', defaultDeadlineMinutes: 'Срок поручения, мин', maxRetryBackoffSeconds: 'Макс. пауза повтора, с',
};
