import { useMemo, useState } from 'react';
import type { Agent } from '../types';
import { ActivityText } from '../ui/common';
import { flattenTree } from './treeRows';

interface Props {
  agents: Agent[];
  rootId: string;
  selectedId: string | null;
  collapsed: Set<string>;
  onToggle(id: string): void;
  onSelect(id: string): void;
  showStatus?: boolean;
}

/** Collapsible text tree with search by name and role (spec 02: 100 nodes are found by search). */
export function TeamTree({ agents, rootId, selectedId, collapsed, onToggle, onSelect, showStatus }: Props) {
  const [search, setSearch] = useState('');
  const rows = useMemo(() => flattenTree(agents, rootId, collapsed, search), [agents, rootId, collapsed, search]);

  const onKey = (e: React.KeyboardEvent) => {
    const i = rows.findIndex((r) => r.agent.id === selectedId);
    if (e.key === 'ArrowDown' && i < rows.length - 1) onSelect(rows[i + 1].agent.id);
    if (e.key === 'ArrowUp' && i > 0) onSelect(rows[i - 1].agent.id);
    if ((e.key === 'ArrowLeft' || e.key === 'ArrowRight') && selectedId) onToggle(selectedId);
  };

  return (
    <div style={{ display: 'flex', flexDirection: 'column', height: '100%' }}>
      <div className="panel-head">
        <input className="field" placeholder="Поиск по имени или роли" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Поиск сотрудника" />
      </div>
      <div className="panel-body" tabIndex={0} onKeyDown={onKey} role="tree" aria-label="Дерево сотрудников">
        {rows.length === 0 && <div className="muted">Никого не найдено</div>}
        {rows.map(({ agent, depth, hasChildren }) => (
          <div key={agent.id} role="treeitem" aria-selected={agent.id === selectedId} title={`${agent.name} — ${agent.role}`}
            aria-expanded={hasChildren ? !collapsed.has(agent.id) : undefined}
            className={`tree-item ${agent.id === selectedId ? 'selected' : ''}`} style={{ paddingLeft: 4 + depth * 14 }}
            onClick={() => onSelect(agent.id)}>
            <span style={{ width: 14, flex: 'none', display: 'inline-block' }} onClick={(e) => { e.stopPropagation(); if (hasChildren) onToggle(agent.id); }}>
              {hasChildren ? (collapsed.has(agent.id) ? '▸' : '▾') : ''}
            </span>
            <span className="grow" style={{ minWidth: 0, display: 'flex', flexDirection: 'column' }}>
              <span style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{agent.name}</span>
              <span className="small muted" style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{agent.role}</span>
            </span>
            {showStatus && agent.status && <ActivityText activity={agent.status.activity} text={agent.status.activityText} />}
          </div>
        ))}
      </div>
    </div>
  );
}
