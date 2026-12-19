import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import { Modal, dateTime } from '../ui/common';

interface Backup { id: string; originalPath: string; version: string; bytes: number; state: string; createdAt: string; retainUntil: string; agentId: string | null }
interface Preview { backup: Backup; currentVersion: string; expectedVersion: string | null; changedSince: boolean }

const short = (v: string | null) => (v === 'absent' ? 'файла нет' : v ? v.slice(7, 19) : '?');

/**
 * Point backups of changed files (spec 13 section 18): one exact version per file, restore preview with a
 * warning when the file changed since the operation; overwriting newer changes needs a second confirmation.
 */
export function BackupsPanel() {
  const app = useApp();
  const [items, setItems] = useState<Backup[]>([]);
  const [preview, setPreview] = useState<Preview | null>(null);
  const load = () => void call<Backup[]>('backups.list', { limit: 100 }).then(setItems).catch(() => undefined);
  useEffect(load, []);

  const open = async (b: Backup) => {
    const p = await app.run(() => call<Preview>('backups.preview', { backupId: b.id }));
    if (p) setPreview(p);
  };
  const restore = async (overwriteChanges: boolean) => {
    if (!preview) return;
    const r = await app.run(() => call('backups.restore', { backupId: preview.backup.id, overwriteChanges }));
    if (r) { setPreview(null); load(); }
  };

  return (
    <>
      <h3>Резервные копии файлов ({items.length})</h3>
      <p className="small muted">Копии только затронутых файлов, снятые перед изменением, переносом и удалением. Это не снимок проекта.</p>
      {items.map((b) => (
        <div key={b.id} className="small row">
          <span className="mono grow truncated" title={b.originalPath}>{b.originalPath}</span>
          <span>{b.bytes} байт · {b.state} · {dateTime(b.createdAt)}</span>
          {(b.state === 'Active' || b.state === 'Restored') && <button onClick={() => void open(b)}>Восстановить...</button>}
        </div>
      ))}
      {preview && (
        <Modal title="Восстановление файла" onClose={() => setPreview(null)}>
          <div className="mono small">{preview.backup.originalPath}</div>
          <div className="small">Версия копии: {short(preview.backup.version)}, сейчас: {short(preview.currentVersion)}</div>
          {preview.changedSince
            ? <div className="warn">Файл изменился после операции агента. Восстановление перезапишет эти изменения; их текущее состояние сначала будет сохранено в отдельную копию.</div>
            : <div className="small muted">После операции файл не менялся.</div>}
          <div className="row">
            {!preview.changedSince && <button className="primary" onClick={() => void restore(false)}>Восстановить эту версию</button>}
            {preview.changedSince && <button className="danger" onClick={() => void restore(true)}>Перезаписать новые изменения и восстановить</button>}
            <button onClick={() => setPreview(null)}>Отмена</button>
          </div>
        </Modal>
      )}
    </>
  );
}
