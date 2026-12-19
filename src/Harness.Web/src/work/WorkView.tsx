import { useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import { Splitter, Tabs, useWidth } from '../ui/common';
import { TeamTree } from '../designer/TeamTree';
import { RuntimeFeed } from './RuntimeFeed';
import { AgentProfile } from './AgentProfile';
import { TicketInspector } from '../tickets/TicketInspector';
import { ApprovalsBanner } from './ApprovalsBanner';
import { WorkspacesPanel } from './WorkspacesPanel';
import { NewTask, TaskChat, TaskList, type Thread, useThreads } from './Tasks';

type Side = 'team' | 'feed' | 'details';

const finished = ['Done', 'Failed', 'Cancelled'];

/** Without an explicit choice: the newest unfinished task, otherwise an empty new task. */
const autoTask = (threads: Thread[]) => [...threads].reverse().find((t) => !finished.includes(t.ticket.status))?.ticket.id ?? null;

/**
 * Tasks on the left, the conversation of the chosen task in the middle (the main part of the screen), and a narrow
 * side column with the live team tree, the event feed and the details of an employee or a ticket.
 */
export function WorkView() {
  const app = useApp();
  const team = app.team;
  const [left, dragLeft] = useWidth(270, 200, 480, 'work.tasks.width');
  const [right, dragRight] = useWidth(380, 280, 900, 'work.side.width');
  const [collapsed, setCollapsed] = useState<Set<string>>(new Set());
  const [side, setSide] = useState<Side>('team');
  const [picked, setPicked] = useState<Record<string, string | null>>({});
  const { threads, reload } = useThreads(team?.id ?? '');

  if (!team) return <div className="panel-body muted">Нет команды.</div>;
  const agentId = app.selection.agentId;
  const ticketId = app.selection.ticketId;
  const taskId = team.id in picked ? picked[team.id] : autoTask(threads);
  const chosen = taskId ? threads.find((t) => t.ticket.id === taskId) : undefined;
  const choose = (id: string | null) => setPicked((p) => ({ ...p, [team.id]: id }));
  const toggle = (id: string) => setCollapsed((c) => { const n = new Set(c); if (n.has(id)) n.delete(id); else n.add(id); return n; });

  return (
    <div style={{ display: 'flex', flexDirection: 'column', flex: 1, minHeight: 0 }}>
      <ApprovalsBanner />
      <WorkspacesPanel teamId={team.id} />
      <div className="panels">
        <div className="panel" style={{ width: left }}>
          <TaskList threads={threads} selected={chosen ? chosen.ticket.id : null} onSelect={choose} />
        </div>
        <Splitter onDrag={dragLeft} />
        <div className="panel center">
          {chosen ? <TaskChat key={chosen.ticket.id} thread={chosen} reload={reload} />
            : <NewTask key={team.id} team={team} onStarted={(id) => { reload(); choose(id); }} />}
        </div>
        <Splitter onDrag={(dx) => dragRight(-dx)} />
        <div className="panel side" style={{ width: right }}>
          <Tabs<Side> value={side} onChange={setSide} tabs={[['team', 'Команда'], ['feed', 'Лента событий'], ['details', 'Подробности']]} />
          {side === 'team' && (
            <>
              <div style={{ flex: 1, minHeight: 0, overflow: 'auto' }}>
                <TeamTree agents={team.agents} rootId={team.rootAgentId} selectedId={agentId} collapsed={collapsed} onToggle={toggle} showStatus
                  onSelect={(id) => { app.select({ agentId: id, ticketId: undefined }); setSide('details'); }} />
              </div>
              <div className="panel-head row" style={{ borderTop: '1px solid var(--border)' }}>
                <button onClick={() => void app.run(() => call('runtime.pause', { scope: 'Team', scopeId: team.id }))}>Пауза команды</button>
                <button onClick={() => void app.run(() => call('runtime.resume', { scope: 'Team', scopeId: team.id }))}>Продолжить</button>
              </div>
            </>
          )}
          {side === 'feed' && (
            <div style={{ flex: 1, minHeight: 0 }}>
              {chosen ? <RuntimeFeed key={`t${chosen.ticket.id}`} teamId={team.id} ticketId={chosen.ticket.id} storageKey="task" />
                : <RuntimeFeed key="team" teamId={team.id} storageKey={`team.${team.id}`} />}
            </div>
          )}
          {side === 'details' && (ticketId ? <TicketInspector ticketId={ticketId} />
            : agentId ? <AgentProfile agentId={agentId} taskId={chosen?.ticket.id} onOpenTicket={(id) => app.select({ ticketId: id })} />
              : <div className="panel-body muted">Выберите сотрудника во вкладке "Команда".</div>)}
        </div>
      </div>
    </div>
  );
}
