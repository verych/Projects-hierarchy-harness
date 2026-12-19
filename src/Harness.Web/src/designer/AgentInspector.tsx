import { useEffect, useMemo, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Agent, Capabilities, Team } from '../types';
import { Tabs } from '../ui/common';
import { update } from './CanvasMenu';
import { RoleTab } from './inspector/RoleTab';
import { ModelTab } from './inspector/ModelTab';
import { ToolsTab } from './inspector/ToolsTab';
import { ContextTab } from './inspector/ContextTab';
import { RunTab } from './inspector/RunTab';
import { NetworkTab } from './inspector/NetworkTab';

type Tab = 'role' | 'model' | 'tools' | 'network' | 'context' | 'run';

export interface CapsInfo { capabilities: Capabilities | null; profile: { id: string; name: string; isConfirmed: boolean } | null; profiles: { id: string; name: string }[] }

export interface TabProps { draft: Agent; set(change: Partial<Agent>): void; caps: CapsInfo | null }

/** Per-AgentId settings card. Saving bumps ConfigVersion; the change applies to the next run. */
export function AgentInspector({ agent, team, onDirty }: { agent: Agent; team: Team; onDirty(dirty: boolean): void }) {
  const app = useApp();
  const [tab, setTab] = useState<Tab>('role');
  const [draft, setDraft] = useState<Agent>(agent);
  const [caps, setCaps] = useState<CapsInfo | null>(null);
  const [check, setCheck] = useState<string | null>(null);
  const dirty = useMemo(() => JSON.stringify(strip(draft)) !== JSON.stringify(strip(agent)), [draft, agent]);

  useEffect(() => onDirty(dirty), [dirty, onDirty]);
  useEffect(() => () => onDirty(false), [onDirty]);
  useEffect(() => {
    void call<CapsInfo>('agents.capabilities', { providerId: draft.providerId, profileId: draft.profileId }).then(setCaps).catch(() => setCaps(null));
  }, [draft.providerId, draft.profileId]);

  const set = (change: Partial<Agent>) => setDraft((d) => ({ ...d, ...change }));
  const save = async () => {
    const ok = await app.run(() => update(agent, draft));
    if (ok !== undefined) await app.refreshTeam();
  };
  const testConnection = async () => {
    const profileId = caps?.profile?.id;
    if (!profileId || draft.providerId === 'test') return setCheck('Тестовый провайдер: проверка не требуется, это не реальная модель.');
    setCheck('Проверка...');
    const r = await app.run(() => call<{ ok: boolean; message: string }>('providers.check', { profileId }));
    setCheck(r ? `${r.ok ? 'OK' : 'Ошибка'}: ${r.message}` : 'Проверка не выполнена');
  };

  const parent = team.agents.find((a) => a.id === agent.parentId);
  const props: TabProps = { draft, set, caps };
  return (
    <div style={{ display: 'flex', flexDirection: 'column', height: '100%' }}>
      <div className="panel-head">
        <span className="grow">{agent.name}<span className="small muted"> v{agent.configVersion}</span></span>
        {dirty && <span className="small warn">не сохранено</span>}
      </div>
      <div className="small muted" style={{ padding: '4px 10px' }}>Руководитель: {parent ? parent.name : 'пользователь (корень)'}</div>
      <Tabs<Tab> value={tab} onChange={setTab} tabs={[['role', 'Роль'], ['model', 'Модель'], ['tools', 'Инструменты'], ['network', 'Сеть'], ['context', 'Контекст'], ['run', 'Запуск']]} />
      <div className="panel-body">
        {tab === 'role' && <RoleTab {...props} />}
        {tab === 'model' && <ModelTab {...props} />}
        {tab === 'tools' && <ToolsTab agentId={agent.id} />}
        {tab === 'network' && <NetworkTab agentId={agent.id} />}
        {tab === 'context' && <ContextTab {...props} />}
        {tab === 'run' && <RunTab {...props} />}
      </div>
      <div className="panel-head" style={{ borderTop: '1px solid var(--border)', borderBottom: 'none' }}>
        <button onClick={() => void testConnection()}>Проверить подключение</button>
        <span className="grow" />
        <button disabled={!dirty} onClick={() => setDraft(agent)}>Сбросить</button>
        <button className="primary" disabled={!dirty} onClick={() => void save()}>Сохранить</button>
      </div>
      {check && <div className="small pre" style={{ padding: '4px 10px' }}>{check}</div>}
    </div>
  );
}

function strip(a: Agent) {
  const { status: _status, x: _x, y: _y, ...rest } = a;
  return rest;
}
