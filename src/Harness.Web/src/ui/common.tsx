import { useEffect, useRef, useState, type ReactNode } from 'react';
import { call } from '../bridge';
import type { Activity, Availability, RunStatus, TicketStatus } from '../types';

// Small shared UI pieces. Status is always text plus a sign, never colour alone.

const activitySign: Record<Activity, string> = {
  Idle: '○', Running: '●', WaitingForParent: '◔', WaitingForChildren: '◑', Paused: '‖', Disabled: '×',
};

export function ActivityText({ activity, text }: { activity: Activity; text: string }) {
  const cls = activity === 'Running' ? 'ok' : activity === 'Disabled' ? 'muted' : '';
  return <span className={`status-text ${cls}`} title={activity}>{activitySign[activity]} {text}</span>;
}

export function AvailabilityText({ value, reason }: { value: Availability; reason?: string }) {
  const map: Record<Availability, [string, string]> = {
    Available: ['ok', 'доступен'], RateLimited: ['warn', 'лимит'], NetworkUnavailable: ['err', 'нет сети'],
    AuthRequired: ['err', 'нужен вход'], Unknown: ['muted', 'неизвестно'],
  };
  const [cls, text] = map[value];
  return <span className={`status-text ${cls}`} title={reason}>{value === 'Available' ? '✓' : '!'} {text}</span>;
}

export function TicketStatusText({ status }: { status: TicketStatus }) {
  const cls = status === 'Done' ? 'ok' : status === 'Blocked' || status === 'Failed' ? 'err' : status === 'Review' ? 'warn' : '';
  const ru: Record<TicketStatus, string> = {
    New: 'новый', Assigned: 'назначен', InProgress: 'в работе', Blocked: 'заблокирован', Review: 'на проверке',
    Done: 'выполнен', Failed: 'провален', Cancelled: 'отменён',
  };
  return <span className={`status-text ${cls}`}>{ru[status]}</span>;
}

export function RunStatusText({ status }: { status: RunStatus }) {
  const cls = status === 'Running' ? 'ok' : status === 'Failed' || status === 'Interrupted' ? 'err' : status === 'RetryPending' ? 'warn' : '';
  return <span className={`status-text ${cls}`}>{status}</span>;
}

/** Tool statuses of spec 13 section 17; OutcomeUnknown is never shown as success or failure. */
export const toolStates: Record<string, [string, string]> = {
  Pending: ['muted', 'принят'], WaitingApproval: ['warn', 'ждёт решения'], Running: ['', 'выполняется'], Completed: ['ok', 'выполнен'],
  Denied: ['err', 'запрещён'], Failed: ['err', 'ошибка'], Cancelled: ['muted', 'отменён'], OutcomeUnknown: ['warn', 'исход неизвестен'],
};

export function ToolStateText({ state }: { state: string }) {
  const [cls, text] = toolStates[state] ?? ['muted', state];
  return <span className={`status-text ${cls}`}>{text}</span>;
}

export function Tabs<T extends string>({ tabs, value, onChange }: { tabs: [T, string][]; value: T; onChange(v: T): void }) {
  return (
    <div className="tabs" role="tablist">
      {tabs.map(([id, label]) => (
        <button key={id} role="tab" aria-selected={value === id} className={value === id ? 'active' : ''} onClick={() => onChange(id)}>{label}</button>
      ))}
    </div>
  );
}

export function Modal({ title, children, onClose }: { title: string; children: ReactNode; onClose(): void }) {
  useEffect(() => {
    const h = (e: KeyboardEvent) => e.key === 'Escape' && onClose();
    window.addEventListener('keydown', h);
    return () => window.removeEventListener('keydown', h);
  }, [onClose]);
  return (
    <div className="modal-back" onMouseDown={onClose}>
      <div className="modal" role="dialog" aria-label={title} onMouseDown={(e) => e.stopPropagation()}>
        <h3 style={{ marginTop: 0 }}>{title}</h3>
        {children}
      </div>
    </div>
  );
}

/** Plain text block: agent output, tool output and filenames are untrusted and never parsed as HTML. */
export function PlainText({ text, className = '' }: { text: string | null | undefined; className?: string }) {
  return <div className={`pre ${className}`}>{text ?? ''}</div>;
}

export function Splitter({ onDrag }: { onDrag(dx: number): void }) {
  const last = useRef<number | null>(null);
  useEffect(() => {
    const move = (e: MouseEvent) => {
      if (last.current === null) return;
      onDrag(e.clientX - last.current);
      last.current = e.clientX;
    };
    const up = () => { last.current = null; };
    window.addEventListener('mousemove', move);
    window.addEventListener('mouseup', up);
    return () => { window.removeEventListener('mousemove', move); window.removeEventListener('mouseup', up); };
  }, [onDrag]);
  return <div className="splitter" role="separator" onMouseDown={(e) => { last.current = e.clientX; }} />;
}

/** Panel width with optional persistence in the host ui store; dragging stays local, saving is debounced. */
export function useWidth(initial: number, min = 160, max = 700, uiKey?: string) {
  const [w, setW] = useState(initial);
  // Several mousemove deltas can arrive before React re-renders; each must build on the previous one.
  const current = useRef(initial);
  const timer = useRef<number | null>(null);
  useEffect(() => {
    if (!uiKey) return;
    let alive = true;
    void call<string | null>('ui.get', { key: uiKey }).then((v) => {
      const n = v ? Number.parseInt(v, 10) : 0;
      if (alive && Number.isFinite(n) && n >= min && n <= max) { current.current = n; setW(n); }
    }).catch(() => undefined);
    return () => { alive = false; };
  }, [uiKey]);
  const apply = (dx: number) => {
    const next = Math.max(min, Math.min(max, current.current + dx));
    current.current = next;
    setW(next);
    if (!uiKey) return;
    if (timer.current !== null) window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => {
      void call('ui.set', { key: uiKey, value: String(next) }).catch(() => undefined);
    }, 400);
  };
  return [w, apply] as const;
}

export const time = (iso: string | null | undefined) => iso ? new Date(iso).toLocaleTimeString() : '';
export const dateTime = (iso: string | null | undefined) => iso ? new Date(iso).toLocaleString() : '';
