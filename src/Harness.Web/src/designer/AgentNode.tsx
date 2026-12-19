import { Handle, Position, type NodeProps } from '@xyflow/react';
import type { Agent } from '../types';
import { ActivityText, AvailabilityText } from '../ui/common';

export interface AgentNodeData extends Record<string, unknown> {
  agent: Agent;
  selected: boolean;
  dropTarget: boolean;
  collapsedCount: number;
  onAdd(id: string): void;
  onMenu(id: string, x: number, y: number): void;
}

/** Card: name, role, provider/model label, activity and availability as text, open tickets, "+" for a direct report. */
export function AgentNode({ data }: NodeProps) {
  const { agent, selected, dropTarget, collapsedCount, onAdd, onMenu } = data as AgentNodeData;
  const s = agent.status;
  return (
    <div className={`agent-node ${selected ? 'selected' : ''} ${dropTarget ? 'drop-target' : ''}`} style={{ position: 'relative' }}
      onContextMenu={(e) => { e.preventDefault(); onMenu(agent.id, e.clientX, e.clientY); }}>
      <Handle type="target" position={Position.Top} isConnectable={false} />
      <div className="name">{agent.name}</div>
      <div className="muted">{agent.role || 'без роли'}</div>
      <div className="small">{agent.providerId === 'test' ? 'тест' : agent.providerId} / {agent.modelId || 'модель не выбрана'}</div>
      <div className="row small" style={{ marginTop: 3 }}>
        {s && <ActivityText activity={s.activity} text={s.activityText} />}
        {s && s.availability !== 'Available' && agent.providerId !== 'test' && <AvailabilityText value={s.availability} reason={s.availabilityReason} />}
        <span className="muted">тикетов: {s?.openTickets ?? 0}</span>
        {collapsedCount > 0 && <span className="muted">свёрнуто: {collapsedCount}</span>}
      </div>
      {s?.stopReason && <div className="small warn" title={s.stopReason}>⚠ {s.stopReason.slice(0, 60)}</div>}
      <button className="add nodrag" title="Добавить прямого подчинённого" onClick={(e) => { e.stopPropagation(); onAdd(agent.id); }}>+</button>
      <Handle type="source" position={Position.Bottom} isConnectable={false} />
    </div>
  );
}
