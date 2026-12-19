import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import { PlainText, toolStates } from '../ui/common';

interface FileChange { status: string; path: string }
interface ToolResult { id: string; tool: string; state: string; summary: string | null; truncated: boolean }
interface Changes {
  leaseId: string; gitPath: string; baseCommit: string | null;
  files: FileChange[]; filesTruncated: boolean;
  diff: string | null; diffTruncated: boolean; diffError: string | null;
  tools: ToolResult[];
}

const fileHint = (status: string) => status[0] === 'A' ? 'новый' : status[0] === 'D' ? 'удалён'
  : status[0] === 'R' ? 'переименован' : status[0] === '?' ? 'новый' : 'изменён';

const toolState = toolStates;

/** Read-only change report of one lease: bounded Git status, diff against the base commit and tool results. */
export function LeaseChanges({ leaseId }: { leaseId: string }) {
  const app = useApp();
  const [changes, setChanges] = useState<Changes | null>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => setChanges(null), [leaseId]);
  const load = async () => {
    setBusy(true);
    const result = await app.run(() => call<Changes>('workspaces.changes', { leaseId }));
    setBusy(false);
    if (result) setChanges(result);
  };
  return <div className="card">
    <div className="row"><span className="grow">Изменения против исходного commit</span>
      <button onClick={() => void load()} disabled={busy}>Показать</button></div>
    {changes && <>
      <div className="small muted">Git: {changes.gitPath} · база {changes.baseCommit?.slice(0, 12) ?? 'HEAD'}</div>
      {changes.files.length === 0 && !changes.diffError && <div className="small muted">Файлов с изменениями нет</div>}
      {changes.files.map((f) => <div key={f.path} className="small mono">{f.status} {f.path} · {fileHint(f.status)}</div>)}
      {changes.filesTruncated && <div className="small warn">Показаны не все файлы: список обрезан.</div>}
      {changes.diffError && <div className="small warn">Diff недоступен: {changes.diffError}</div>}
      {changes.diff !== null && changes.diff.length > 0 && <PlainText text={changes.diff} className="pre mono" />}
      {changes.diffTruncated && <div className="small warn">Вывод diff обрезан; полный текст остался в каталоге проекта.</div>}
      {changes.tools.length > 0 && <div>
        <div className="small muted">Результаты инструментов назначения</div>
        {changes.tools.map((t) => {
          const [cls, label] = toolState[t.state] ?? ['', t.state];
          return <div key={t.id} className="small">
            <span className={`status-text ${cls}`}>{t.tool} · {label}</span>
            {t.summary && <span className="muted"> · {t.summary}</span>}
            {t.truncated && <span className="warn"> · вывод обрезан</span>}
          </div>;
        })}
      </div>}
    </>}
  </div>;
}
