import { useEffect, useState } from 'react';
import { call, onPush } from '../bridge';
import { useApp } from '../state/AppState';
import { Modal, PlainText, dateTime } from '../ui/common';

interface Approval {
  id: string; agentId: string; ticketId: string; tool: string; description: string; preview: string; createdAt: string; expiresAt: string;
  agentName: string | null; parentName: string; ticketTitle: string | null; target: string | null; arguments: string | null; backup: boolean;
}

/**
 * Pending approvals of concrete operations (spec 13 section 15): who asks, under whom, for which task, the
 * exact object, diff or manifest and whether a backup is taken. One decision covers exactly one call.
 */
export function ApprovalsBanner() {
  const app = useApp();
  const [items, setItems] = useState<Approval[]>([]);
  const [open, setOpen] = useState<Approval | null>(null);

  useEffect(() => {
    const load = () => void call<Approval[]>('approvals.list').then(setItems).catch(() => undefined);
    load();
    const stopPush = onPush((ev) => { if (ev.some((e) => e.type === 'ApprovalRequested' || e.type === 'ApprovalResolved')) load(); });
    const timer = window.setInterval(load, 30_000); // expire stale requests while the view is open
    return () => { stopPush(); window.clearInterval(timer); };
  }, []);

  if (items.length === 0) return null;
  const decide = async (a: Approval, approve: boolean) => {
    await app.run(() => call('approvals.decide', { approvalId: a.id, approve }));
    setOpen(null);
    setItems((list) => list.filter((x) => x.id !== a.id));
  };

  return (
    <div className="card warn row" role="alert">
      <span className="grow">Ждут подтверждения: {items.length}</span>
      {items.slice(0, 3).map((a) => <button key={a.id} onClick={() => setOpen(a)}>{a.agentName ?? '?'}: {a.tool}</button>)}
      {open && (
        <Modal title={`Подтверждение: ${open.tool}`} onClose={() => setOpen(null)}>
          <div><b>{open.agentName}</b> (руководитель: {open.parentName}), задача «{open.ticketTitle ?? open.ticketId}»</div>
          <div>{open.description}</div>
          {open.target && <div className="mono small">{open.target}</div>}
          <div className={`small ${open.backup ? '' : 'muted'}`}>
            {open.backup ? 'Перед изменением будет создана резервная копия затронутого файла.' : 'Резервная копия не требуется (новый объект или чтение).'}
          </div>
          <div className="small muted">
            Запрошено {dateTime(open.createdAt)}, действует до {dateTime(open.expiresAt)}. Разрешение одноразовое: изменённые аргументы,
            другой запуск или новая версия файла потребуют нового решения. Без решения операция не выполнится.
          </div>
          <PlainText className="mono card" text={open.preview} />
          {open.arguments && <details><summary className="small">Аргументы</summary><PlainText className="mono small" text={open.arguments} /></details>}
          <div className="row">
            <button className="primary" onClick={() => void decide(open, true)}>Разрешить один раз</button>
            <button className="danger" onClick={() => void decide(open, false)}>Запретить</button>
          </div>
        </Modal>
      )}
    </div>
  );
}
