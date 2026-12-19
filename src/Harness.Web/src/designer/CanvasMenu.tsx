import { useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Agent, Team } from '../types';
import { Modal } from '../ui/common';

export interface MenuState { agentId: string; x: number; y: number }

/** Context menu of a card: add, rename, duplicate settings, enable/disable, delete with an explicit choice. */
export function CanvasMenu({ state, team, onClose, onAddChild }: { state: MenuState; team: Team; onClose(): void; onAddChild(id: string): void }) {
  const app = useApp();
  const agent = team.agents.find((a) => a.id === state.agentId);
  const [dialog, setDialog] = useState<'rename' | 'delete' | null>(null);
  const [name, setName] = useState(agent?.name ?? '');
  if (!agent) return null;
  const isRoot = agent.parentId === null;
  const hasChildren = team.agents.some((a) => a.parentId === agent.id);

  const act = async (fn: () => Promise<unknown>) => {
    await app.run(fn);
    await app.refreshTeam();
    onClose();
  };

  if (dialog === 'rename')
    return (
      <Modal title="Переименовать" onClose={onClose}>
        <input className="field" value={name} onChange={(e) => setName(e.target.value)} autoFocus />
        <div className="row" style={{ marginTop: 10 }}>
          <button className="primary" disabled={!name.trim()} onClick={() => void act(() => update(agent, { name: name.trim() }))}>Сохранить</button>
          <button onClick={onClose}>Отмена</button>
        </div>
      </Modal>
    );

  if (dialog === 'delete')
    return (
      <Modal title={`Удалить ${agent.name}?`} onClose={onClose}>
        <p className="muted">Удаление логическое: история, назначения и сообщения сохраняются. Работа в затронутом поддереве должна быть завершена или отменена.</p>
        <div className="row">
          {hasChildren && <button className="danger" onClick={() => void act(() => call('agents.archive', { agentId: agent.id, mode: 'subtree' }))}>Удалить поддерево</button>}
          <button className="danger" onClick={() => void act(() => call('agents.archive', { agentId: agent.id, mode: 'reparentChildren' }))}>
            {hasChildren ? 'Удалить, переподчинить прямых детей' : 'Удалить'}
          </button>
          <button onClick={onClose}>Отмена</button>
        </div>
      </Modal>
    );

  return (
    <div className="modal-back" style={{ background: 'transparent' }} onMouseDown={onClose}>
      <div className="card" style={{ position: 'fixed', left: state.x, top: state.y, minWidth: 220 }} onMouseDown={(e) => e.stopPropagation()} role="menu">
        <MenuItem onClick={() => { onAddChild(agent.id); onClose(); }}>Добавить подчинённого</MenuItem>
        <MenuItem onClick={() => setDialog('rename')}>Переименовать</MenuItem>
        {!isRoot && <MenuItem onClick={() => void act(() => call('agents.duplicate', { agentId: agent.id }))}>Дублировать настройки</MenuItem>}
        <MenuItem onClick={() => void act(() => update(agent, { isEnabled: !agent.isEnabled }))}>{agent.isEnabled ? 'Отключить' : 'Включить'}</MenuItem>
        {!isRoot && <MenuItem onClick={() => setDialog('delete')}>Удалить...</MenuItem>}
      </div>
    </div>
  );
}

function MenuItem({ children, onClick }: { children: React.ReactNode; onClick(): void }) {
  return <div className="list-row" role="menuitem" tabIndex={0} onClick={onClick} onKeyDown={(e) => e.key === 'Enter' && onClick()}>{children}</div>;
}

export function update(agent: Agent, change: Partial<Agent>) {
  const a = { ...agent, ...change };
  return call('agents.update', {
    agent: {
      agentId: a.id, expectedConfigVersion: agent.configVersion, name: a.name, role: a.role, roleDescription: a.roleDescription,
      instructions: a.instructions, providerId: a.providerId, profileId: a.profileId, modelId: a.modelId, model: a.model,
      run: a.run, context: a.context, isEnabled: a.isEnabled,
    },
  });
}
