import { useCallback, useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Agent } from '../types';
import { Modal, Splitter, useWidth } from '../ui/common';
import { TeamTree } from './TeamTree';
import { TeamCanvas } from './TeamCanvas';
import { AgentInspector } from './AgentInspector';
import { TeamFoldersPanel } from './TeamFoldersPanel';
import { AgentListView } from './AgentListView';

/** Three panels: tree with search, canvas (or list), inspector. Unsaved inspector changes are never lost silently. */
export function DesignerView() {
  const app = useApp();
  const team = app.team;
  const [left, dragLeft] = useWidth(260, 160, 700, 'width.left');
  const [right, dragRight] = useWidth(380, 260, 800, 'width.right');
  const [collapsed, setCollapsed] = useState<Set<string>>(new Set());
  const [listView, setListView] = useState(false);
  const dirty = app.dirty;
  const [pendingSelect, setPendingSelect] = useState<string | null>(null);
  const [adding, setAdding] = useState<string | null>(null);
  const [move, setMove] = useState<{ agent: Agent; parent: Agent; problem: string | null } | null>(null);

  const teamId = team?.id;
  useEffect(() => {
    if (!teamId) return;
    void call<string | null>('ui.get', { key: `collapsed.${teamId}` }).then((v) => setCollapsed(new Set(v ? JSON.parse(v) : [])));
  }, [teamId]);

  const toggle = useCallback((id: string) => setCollapsed((c) => {
    const next = new Set(c);
    if (next.has(id)) next.delete(id); else next.add(id);
    if (team) void call('ui.set', { key: `collapsed.${team.id}`, value: JSON.stringify([...next]) });
    return next;
  }), [team]);

  const select = useCallback((id: string) => {
    if (dirty && id !== app.selection.agentId) setPendingSelect(id);
    else app.select({ agentId: id });
  }, [dirty, app]);

  const askMove = useCallback(async (agent: Agent, parent: Agent) => {
    const r = await app.run(() => call<{ problem: string | null }>('agents.checkMove', { agentId: agent.id, newParentId: parent.id }));
    if (r) setMove({ agent, parent, problem: r.problem });
  }, [app]);

  if (!team) return <div className="panel-body muted">Создайте команду кнопкой "Создать" вверху. Новая команда начинается с одного корневого сотрудника.</div>;
  const selected = team.agents.find((a) => a.id === app.selection.agentId) ?? null;

  return (
    <div className="panels">
      <div className="panel" style={{ width: left }}>
        <TeamTree agents={team.agents} rootId={team.rootAgentId} selectedId={selected?.id ?? null} collapsed={collapsed} onToggle={toggle} onSelect={select} />
      </div>
      <Splitter onDrag={dragLeft} />
      <div className="panel center">
        <div className="panel-head">
          <span className="grow">{team.name}: {team.agents.length} сотр.</span>
          <button onClick={() => setAdding(selected?.id ?? team.rootAgentId)}>Добавить сотрудника</button>
          <button className={listView ? 'active' : ''} onClick={() => setListView(!listView)}>Списком</button>
          <button className={!selected ? 'active' : ''} title="Рабочие папки всей команды" onClick={() => app.select({ agentId: undefined })}>Папки команды</button>
        </div>
        <div style={{ flex: 1, minHeight: 0 }}>
          {listView
            ? <AgentListView team={team} selectedId={selected?.id ?? null} onSelect={select} />
            : <TeamCanvas team={team} selectedId={selected?.id ?? null} collapsed={collapsed} onSelect={select} onAddChild={setAdding} onMove={(a, p) => void askMove(a, p)} />}
        </div>
      </div>
      <Splitter onDrag={(dx) => dragRight(-dx)} />
      <div className="panel" style={{ width: right }}>
        {selected ? <AgentInspector key={selected.id + selected.configVersion} agent={selected} team={team} onDirty={app.setDirty} />
          : <TeamFoldersPanel key={team.id} team={team} />}
      </div>

      {pendingSelect && (
        <Modal title="Несохранённые изменения" onClose={() => setPendingSelect(null)}>
          <p>В карточке сотрудника есть несохранённые изменения.</p>
          <div className="row">
            <button onClick={() => { app.setDirty(false); app.select({ agentId: pendingSelect }); setPendingSelect(null); }}>Сбросить и перейти</button>
            <button className="primary" onClick={() => setPendingSelect(null)}>Остаться и сохранить</button>
          </div>
        </Modal>
      )}
      {adding && <AddAgentDialog parentId={adding} onClose={() => setAdding(null)} />}
      {move && (
        <Modal title="Переподчинение" onClose={() => setMove(null)}>
          {move.problem
            ? <p className="err">Нельзя: {move.problem}</p>
            : <p>Переподчинить <b>{move.agent.name}</b> руководителю <b>{move.parent.name}</b>? Новые сообщения пойдут по новому ребру, старая переписка останется в архиве.</p>}
          <div className="row">
            {!move.problem && <button className="primary" onClick={async () => {
              await app.run(() => call('agents.move', { agentId: move.agent.id, newParentId: move.parent.id }));
              setMove(null);
              await app.refreshTeam();
            }}>Переподчинить</button>}
            <button onClick={() => setMove(null)}>{move.problem ? 'Понятно' : 'Отмена'}</button>
          </div>
        </Modal>
      )}
    </div>
  );
}

function AddAgentDialog({ parentId, onClose }: { parentId: string; onClose(): void }) {
  const app = useApp();
  const [name, setName] = useState('');
  const [role, setRole] = useState('');
  const parent = app.team?.agents.find((a) => a.id === parentId);
  const add = async () => {
    const a = await app.run(() => call<Agent>('agents.add', { parentId, name: name.trim(), role: role.trim() }));
    if (a) {
      await app.refreshTeam();
      app.select({ agentId: a.id });
      onClose();
    }
  };
  return (
    <Modal title={`Новый подчинённый для ${parent?.name ?? ''}`} onClose={onClose}>
      <label>Имя</label>
      <input className="field" value={name} onChange={(e) => setName(e.target.value)} autoFocus />
      <label>Должность (свободный текст)</label>
      <input className="field" value={role} onChange={(e) => setRole(e.target.value)} onKeyDown={(e) => e.key === 'Enter' && name.trim() && void add()} />
      <div className="row" style={{ marginTop: 10 }}>
        <button className="primary" disabled={!name.trim()} onClick={() => void add()}>Добавить</button>
        <button onClick={onClose}>Отмена</button>
      </div>
    </Modal>
  );
}
