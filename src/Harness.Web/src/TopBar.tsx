import { useEffect, useState } from 'react';
import { call, onPush } from './bridge';
import { useApp } from './state/AppState';
import { AvailabilityText, Modal } from './ui/common';
import type { Availability, Mode } from './types';

interface ProviderState { providerKey: string; availability: Availability; reason: string; checkedAt: string }

const modes: [Mode, string][] = [
  ['designer', 'Конструктор'], ['work', 'Работа'], ['tickets', 'Тикеты'], ['schedules', 'Расписания'], ['recovery', 'Восстановление'], ['settings', 'Настройки'],
];

const providerNames: Record<string, string> = { codex: 'GPT', claude: 'Claude', api: 'API', test: 'Тест' };

export function TopBar() {
  const app = useApp();
  const [availability, setAvailability] = useState<ProviderState[]>([]);
  const [newName, setNewName] = useState('');
  const [pending, setPending] = useState<{ mode?: Mode; teamId?: string } | null>(null);

  useEffect(() => {
    const load = () => call<{ availability: ProviderState[] }>('providers.list').then((r) => setAvailability(r.availability)).catch(() => undefined);
    void load();
    return onPush((events) => { if (events.some((e) => e.severity !== 'Info' || e.type === 'AgentRecovered')) void load(); });
  }, []);

  const createTeam = async () => {
    if (!newName.trim()) return;
    const t = await app.run(() => call<{ id: string }>('teams.create', { name: newName.trim() }));
    if (t) {
      setNewName('');
      await app.refreshTeams();
      app.selectTeam(t.id);
    }
  };

  // Unsaved inspector changes are never lost silently, including section and team switches.
  const guarded = (next: { mode?: Mode; teamId?: string }) => {
    if (!app.dirty) return true;
    setPending(next);
    return false;
  };

  const byProvider = (p: string) => availability.filter((a) => a.providerKey.startsWith(p + ':'));
  const team = app.team;

  return (
    <div className="topbar">
      <span className="title">Hierarchy Harness</span>
      <label className="small" style={{ margin: 0 }}>Команда</label>
      <select value={team?.id ?? ''} onChange={(e) => { if (guarded({ teamId: e.target.value })) app.selectTeam(e.target.value); }} aria-label="Команда">
        {app.teams.length === 0 && <option value="">(нет команд)</option>}
        {app.teams.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
      </select>
      <input placeholder="Новая команда" value={newName} onChange={(e) => setNewName(e.target.value)}
        onKeyDown={(e) => e.key === 'Enter' && void createTeam()} style={{ width: 140 }} />
      <button onClick={() => void createTeam()} disabled={!newName.trim()}>Создать</button>
      <span style={{ width: 12 }} />
      {modes.map(([m, label]) => (
        <button key={m} className={app.mode === m ? 'active' : ''} onClick={() => { if (guarded({ mode: m })) app.setMode(m); }}>{label}</button>
      ))}
      <span className="grow" />
      {/* One unbreakable line: a working connection is just a check mark, a problem keeps its words. */}
      <span className="connections">
        <span className="small muted" title="VPN не проверяется: показана доступность конкретных подключений">Подключения:</span>
        {['codex', 'claude', 'api'].map((p) => {
          const states = byProvider(p);
          const worst = states.find((s) => s.availability !== 'Available') ?? states[0];
          const ok = worst?.availability === 'Available';
          return (
            <span key={p} className="small" title={worst ? `${worst.reason} (${new Date(worst.checkedAt).toLocaleString()})` : 'не проверялось'}>
              {providerNames[p]} {ok ? <span className="status-text ok">✓</span> : <AvailabilityText value={worst?.availability ?? 'Unknown'} reason={worst?.reason} />}
            </span>
          );
        })}
      </span>
      {pending && <Modal title="Есть несохранённые изменения" onClose={() => setPending(null)}>
        <p className="small">Карточка сотрудника изменена и не сохранена. Перейти без сохранения?</p>
        <div className="row">
          <button onClick={() => setPending(null)}>Остаться и сохранить</button>
          <button className="danger" onClick={() => { app.setDirty(false); if (pending.teamId) app.selectTeam(pending.teamId); if (pending.mode) app.setMode(pending.mode); setPending(null); }}>
            Сбросить и перейти</button>
        </div>
      </Modal>}
    </div>
  );
}
