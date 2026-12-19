import { useCallback, useEffect, useState } from 'react';
import { call, onPush } from '../bridge';
import { useApp } from '../state/AppState';
import { Modal } from '../ui/common';
import { LeaseChanges } from './LeaseChanges';

interface Workspace { id: string; name: string; repositoryPath: string; baseCommit: string; useWorktrees: boolean; inPlace: boolean; worktreeRoot: string | null }
interface Lease { id: string; agentId: string; ticketId: string; state: string; path: string; branch: string | null }
interface LeaseView { lease: Lease; dirtyState: string }
interface Entry { workspace: Workspace; leases: LeaseView[] }
interface Run { id: string; agentId: string; ticketId: string; agentName: string }

/** Projects show one shared writer or independent assignment worktrees. */
export function WorkspacesPanel({ teamId }: { teamId: string }) {
  const app = useApp();
  const [open, setOpen] = useState(false);
  const [items, setItems] = useState<Entry[]>([]);
  const [runs, setRuns] = useState<Run[]>([]);
  const [name, setName] = useState('');
  const [path, setPath] = useState('');
  const [worktreeRoot, setWorktreeRoot] = useState('');
  const [mode, setMode] = useState<'inPlace' | 'shared' | 'worktree'>('inPlace');
  const useWorktrees = mode === 'worktree';
  const [runId, setRunId] = useState('');

  const load = useCallback(async () => {
    const [nextItems, nextRuns] = await Promise.all([
      call<Entry[]>('workspaces.list', { teamId }),
      call<Run[]>('workspaces.runs', { teamId }),
    ]);
    setItems(nextItems);
    setRuns(nextRuns);
  }, [teamId]);
  useEffect(() => {
    if (!open) return;
    void load().catch(() => undefined);
    return onPush((events) => {
      if (events.some((event) => ['WorkspaceChanged', 'RunStatusChanged'].includes(event.type)))
        void load().catch(() => undefined);
    });
  }, [open, load]);

  const pick = async () => {
    const selected = await app.run(() => call<string | null>('system.pickFolder'));
    if (selected) { setPath(selected); if (!name) setName(selected.split(/[\\/]/).filter(Boolean).at(-1) ?? 'Проект'); }
  };
  const pickWorktreeRoot = async () => {
    const selected = await app.run(() => call<string | null>('system.pickFolder'));
    if (selected) setWorktreeRoot(selected);
  };
  const create = async () => {
    const op = mode === 'worktree' ? 'workspaces.createWorktreeProject' : mode === 'shared' ? 'workspaces.createShared' : 'workspaces.createInPlace';
    const created = await app.run(() => call<Workspace>(op, { teamId, name, repositoryPath: path, ...(useWorktrees ? { worktreeRoot } : {}) }));
    if (created) { setName(''); setPath(''); setWorktreeRoot(''); await app.run(load); }
  };
  const acquire = async (workspace: Workspace) => {
    if (!runId) return;
    const lease = await app.run(() => call<Lease>(workspace.useWorktrees ? 'workspaces.acquireWorktree' : 'workspaces.acquireWriter',
      { workspaceId: workspace.id, runId }));
    if (lease) await app.run(load);
  };
  const release = async (leaseId: string) => {
    const done = await app.run(() => call<boolean>('workspaces.releaseWriter', { leaseId }));
    if (done) await app.run(load);
  };
  const integrate = async (leaseId: string) => {
    const applied = await app.run(() => call<string[]>('workspaces.integrate', { leaseId }));
    if (applied) await app.run(load);
  };
  const finishRelease = async (leaseId: string, discard: boolean) => {
    const done = await app.run(() => call<boolean>('workspaces.finishRelease', { leaseId, discardChanges: discard }));
    if (done) await app.run(load);
  };
  const agentName = (id: string) => app.team?.agents.find((a) => a.id === id)?.name ?? id;
  return <>
    <div className="row card"><span className="grow">Проекты и владение записью</span><button onClick={() => setOpen(true)}>Открыть</button></div>
    {open && <Modal title="Git-проекты" onClose={() => setOpen(false)}>
      <div className="small muted">«На месте»: несколько сотрудников пишут прямо в папку проекта, каждое изменение идёт с версией файла, чужая правка даёт конфликт, а не перезапись. Общий каталог допускает одного писателя; worktree создаётся отдельно для каждого назначения. Чтение определяется правами сотрудника. Worktree и общая инфраструктура .git не обеспечивают приватность.</div>
      <div className="card">
        <strong>Добавить проект</strong>
        <div className="row"><input aria-label="Название проекта" placeholder="Название" value={name} onChange={(e) => setName(e.target.value)} />
          <button onClick={() => void pick()}>Выбрать папку</button></div>
        <div className="small mono">{path || 'Выберите корень Git-репозитория с commit'}</div>
        <div className="row">
          <label><input type="radio" name="workspace-mode" checked={mode === 'inPlace'} onChange={() => setMode('inPlace')} /> На месте</label>
          <label><input type="radio" name="workspace-mode" checked={mode === 'shared'} onChange={() => setMode('shared')} /> Один писатель</label>
          <label><input type="radio" name="workspace-mode" checked={mode === 'worktree'} onChange={() => setMode('worktree')} /> Отдельные worktree</label>
        </div>
        {useWorktrees && <><button onClick={() => void pickWorktreeRoot()}>Выбрать каталог для worktree</button>
          <div className="small mono">{worktreeRoot || 'Выберите существующий каталог вне репозитория'}</div>
          <div className="small muted">У исполнителей должно быть право записи в этот каталог. Git worktree использует общую .git инфраструктуру.</div></>}
        <button className="primary" disabled={!name.trim() || !path || useWorktrees && !worktreeRoot} onClick={() => void create()}>Добавить проект</button>
      </div>
      <div className="row"><span className="grow">Текущие запуски</span><button onClick={() => void app.run(load)}>Обновить</button></div>
      <select aria-label="Исполнитель записи" value={runId} onChange={(e) => setRunId(e.target.value)}>
        <option value="">Выберите текущий запуск</option>
        {runs.map((run) => <option key={run.id} value={run.id}>{run.agentName} · тикет {run.ticketId.slice(0, 8)}</option>)}
      </select>
      {items.map(({ workspace, leases }) => <div key={workspace.id} className="card">
        <strong>{workspace.name}</strong>
        <div className="small mono">{workspace.repositoryPath}</div>
        {workspace.useWorktrees && <div className="small mono">Worktree: {workspace.worktreeRoot}</div>}
        {workspace.inPlace && <div className="small muted">Режим «на месте»: владелец записи не нужен, конфликты по версии файла.</div>}
        <div className="small muted">Исходный commit: {workspace.baseCommit.slice(0, 12)}</div>
        {leases.length === 0 && !workspace.inPlace && <div className="small muted">Владельца записи нет</div>}
        {leases.map(({ lease, dirtyState }) => <div key={lease.id} className="card">
          <div>{agentName(lease.agentId)} · тикет {lease.ticketId.slice(0, 8)} · {lease.state} · {dirtyState}</div>
          <div className="small mono">{lease.path}</div>
          {lease.branch && <div className="small mono">{lease.branch}</div>}
          <LeaseChanges leaseId={lease.id} />
          {lease.state === 'Active' && <button onClick={() => void release(lease.id)}>{lease.branch ? 'Пометить к проверке после остановки' : 'Освободить после остановки'}</button>}
          {lease.branch && (lease.state === 'Releasing' || lease.state === 'Active') && <>
            <button onClick={() => void integrate(lease.id)}>Интегрировать в исходный репозиторий</button>
            <FinishRelease dirty={dirtyState === 'Dirty'} onFinish={(discard) => void finishRelease(lease.id, discard)} />
          </>}
        </div>)}
        {!workspace.inPlace && (workspace.useWorktrees || leases.length === 0) && <button disabled={!runId} onClick={() => void acquire(workspace)}>
          {workspace.useWorktrees ? 'Создать worktree для запуска' : 'Назначить запись'}</button>}
      </div>)}
    </Modal>}
  </>;
}

/** Final removal of a worktree; a dirty tree needs an explicit acknowledgement that changes are kept elsewhere. */
function FinishRelease({ dirty, onFinish }: { dirty: boolean; onFinish(discard: boolean): void }) {
  const [discard, setDiscard] = useState(false);
  return <div className="row">
    <button onClick={() => onFinish(dirty && discard)} disabled={dirty && !discard}>Удалить worktree</button>
    {dirty && <label className="small"><input type="checkbox" checked={discard} onChange={(e) => setDiscard(e.target.checked)} /> изменения сохранены или не нужны</label>}
  </div>;
}
