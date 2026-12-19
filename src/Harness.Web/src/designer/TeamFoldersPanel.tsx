import { useEffect, useRef, useState } from 'react';
import { call } from '../bridge';
import type { Team } from '../types';
import { type Access, AccessSelect } from './inspector/ToolsTab';

interface TeamFolder { path: string; purpose: string; read: Access; write: Access; delete: Access }

type SaveState = { kind: 'idle' | 'saving' | 'saved' } | { kind: 'error'; text: string };

/**
 * Working folders of the whole team (specs, code, examples...): written into every employee's rights, given to
 * employees added later, and their purposes are told to the agents in capability cards and ticket conditions.
 * Every change is saved at once, so nothing is lost when the user switches away.
 */
export function TeamFoldersPanel({ team }: { team: Team }) {
  const [folders, setFolders] = useState<TeamFolder[] | null>(null);
  const [state, setState] = useState<SaveState>({ kind: 'idle' });
  const saved = useRef<TeamFolder[]>([]);

  useEffect(() => {
    void call<TeamFolder[]>('teams.folders.get', { teamId: team.id }).then((f) => { saved.current = f; setFolders(f); });
  }, [team.id]);
  if (!folders) return <div className="panel-body muted">Загрузка...</div>;

  const save = async (next: TeamFolder[]) => {
    setFolders(next);
    setState({ kind: 'saving' });
    try {
      const result = await call<TeamFolder[]>('teams.folders.save', { teamId: team.id, folders: next });
      saved.current = result;
      setState({ kind: 'saved' });
    } catch (e) {
      // The rejected change is shown with its reason and the last saved list comes back.
      setFolders(saved.current);
      setState({ kind: 'error', text: e instanceof Error ? e.message : String(e) });
    }
  };
  const change = (i: number, patch: Partial<TeamFolder>) => folders.map((f, n) => n === i ? { ...f, ...patch } : f);
  const add = async () => {
    const path = await call<string | null>('system.pickFolder').catch(() => null);
    if (path) await save([...folders, { path, purpose: '', read: 'Allow', write: 'Deny', delete: 'Deny' }]);
  };

  return (
    <div className="panel-body">
      <b>Рабочие папки команды</b>
      <div className="small muted" style={{ margin: '4px 0 8px' }}>
        Папки выдаются всем сотрудникам команды, в том числе добавленным позже. Назначение папки агенты видят в своих карточках
        и в условиях каждого тикета: так они знают, где спецификации, где код и где примеры. Изменения сохраняются сразу.
      </div>
      {folders.length === 0 && <div className="small muted">Папок пока нет.</div>}
      {folders.map((f, i) => (
        <div key={f.path} className="card">
          <div className="row"><span className="mono grow">{f.path}</span>
            <button onClick={() => void save(folders.filter((_, n) => n !== i))}>Убрать</button></div>
          <label>Назначение (что лежит в папке и что с ней делать)</label>
          <input className="field" value={f.purpose} placeholder="например: спецификации, только читать"
            onChange={(e) => setFolders(change(i, { purpose: e.target.value }))}
            onBlur={() => { if (f.purpose !== saved.current.find((x) => x.path === f.path)?.purpose) void save(folders); }} />
          <div className="row" style={{ marginTop: 4 }}>
            <AccessSelect label="чтение" value={f.read} onChange={(v) => void save(change(i, { read: v }))} />
            <AccessSelect label="запись" value={f.write} onChange={(v) => void save(change(i, { write: v }))} />
            <AccessSelect label="удаление" value={f.delete} onChange={(v) => void save(change(i, { delete: v }))} />
          </div>
        </div>
      ))}
      <div className="row" style={{ marginTop: 8 }}>
        <button onClick={() => void add()}>Добавить папку</button>
        <button className="primary" disabled={state.kind === 'saving'} onClick={() => void save(folders)}>Сохранить</button>
        {state.kind === 'saving' && <span className="small muted">Сохраняю...</span>}
        {state.kind === 'saved' && <span className="small ok">Сохранено, права команды обновлены</span>}
      </div>
      {state.kind === 'error' && <div className="small err" style={{ marginTop: 6 }}>Не сохранено: {state.text}</div>}
    </div>
  );
}
