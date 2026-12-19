import { useState } from 'react';
import { useApp } from '../state/AppState';
import { ActivityText, AvailabilityText, Tabs, dateTime } from '../ui/common';
import { DialogTab } from './profile/DialogTab';
import { TicketsTab } from './profile/TicketsTab';
import { SessionsTab } from './profile/SessionsTab';
import { PrivateTab } from './profile/PrivateTab';
import { FailurePanel } from './FailurePanel';

type Tab = 'dialog' | 'tickets' | 'tools' | 'sessions' | 'private';

/** Execution profile of one AgentId. The administrator may read everything; no other agent can. */
export function AgentProfile({ agentId, taskId, onOpenTicket }: { agentId: string; taskId?: string | null; onOpenTicket(id: string): void }) {
  const app = useApp();
  const [tab, setTab] = useState<Tab>('dialog');
  const agent = app.team?.agents.find((a) => a.id === agentId);
  if (!agent) return <div className="panel-body muted">Сотрудник не найден (возможно, удалён).</div>;
  const parent = app.team?.agents.find((a) => a.id === agent.parentId);
  const s = agent.status;

  return (
    <div style={{ display: 'flex', flexDirection: 'column', height: '100%' }}>
      <div className="panel-head">{agent.name}<span className="small muted">{agent.role}</span></div>
      <div className="panel-body" style={{ flex: 'none' }}>
        <div className="row small">
          {s && <ActivityText activity={s.activity} text={s.activityText} />}
          {s && <AvailabilityText value={s.availability} reason={s.availabilityReason} />}
          <span className="muted">{agent.providerId} / {agent.modelId} {agent.model.reasoningEffort ? `effort ${agent.model.reasoningEffort}` : ''}</span>
        </div>
        <div className="small muted">Руководитель: {parent?.name ?? 'пользователь'}. Последняя активность: {dateTime(s?.lastActivityAt) || 'нет'}</div>
        {s?.availability !== 'Available' && s?.availabilityReason && <div className="small muted">Доступность: {s.availabilityReason}</div>}
        {s?.stopReason && <div className="small warn">Причина остановки: {s.stopReason}</div>}
        {s?.potentiallyActive && <div className="small err">Остановка процесса не подтверждена: запуск потенциально активен.</div>}
        <FailurePanel agentId={agentId} onOpenTicket={onOpenTicket} />
      </div>
      <Tabs<Tab> value={tab} onChange={setTab}
        tabs={[['dialog', 'С начальником'], ['tickets', 'Тикеты'], ['tools', 'Инструменты'], ['sessions', 'Сессии'], ['private', 'Личный лог']]} />
      <div className="panel-body">
        {tab === 'dialog' && <DialogTab agentId={agentId} isRoot={!agent.parentId} taskId={taskId} onOpenTicket={onOpenTicket} />}
        {tab === 'tickets' && <TicketsTab agentId={agentId} taskId={taskId} onOpenTicket={onOpenTicket} />}
        {tab === 'tools' && <SessionsTab agentId={agentId} part="tools" />}
        {tab === 'sessions' && <SessionsTab agentId={agentId} part="sessions" />}
        {tab === 'private' && <PrivateTab agentId={agentId} />}
      </div>
    </div>
  );
}
