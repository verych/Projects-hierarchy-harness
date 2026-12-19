// Typed client of the host bridge: Request {protocolVersion, requestId, operation, payload} ->
// Response {requestId, result?, error?}, plus one push channel with committed runtime events.
import type { EventDto } from './types';

export const PROTOCOL_VERSION = 1;
const TIMEOUT_MS = 120_000;

export class BridgeError extends Error {
  constructor(public code: string, message: string, public correlationId: string) {
    super(message);
  }
}

interface WebView {
  postMessage(message: string): void;
  addEventListener(type: 'message', listener: (e: { data: string }) => void): void;
}

type Pending = { resolve: (v: unknown) => void; reject: (e: unknown) => void; timer: number };

const pending = new Map<string, Pending>();
const pushListeners = new Set<(events: EventDto[]) => void>();
let counter = 0;

function webview(): WebView | null {
  const w = window as unknown as { chrome?: { webview?: WebView } };
  return w.chrome?.webview ?? null;
}

export const isHosted = () => webview() !== null;

let listening = false;
function ensureListener() {
  const wv = webview();
  if (!wv || listening) return;
  listening = true;
  wv.addEventListener('message', (e) => {
    let msg: { kind?: string; requestId?: string; result?: unknown; error?: { code: string; message: string; correlationId: string }; events?: EventDto[] };
    try {
      msg = JSON.parse(e.data);
    } catch {
      return;
    }
    if (msg.kind === 'push' && Array.isArray(msg.events)) {
      pushListeners.forEach((l) => l(msg.events!));
      return;
    }
    const p = msg.requestId ? pending.get(msg.requestId) : undefined;
    if (!p) return;
    pending.delete(msg.requestId!);
    window.clearTimeout(p.timer);
    if (msg.error) p.reject(new BridgeError(msg.error.code, msg.error.message, msg.error.correlationId));
    else p.resolve(msg.result);
  });
}

export function call<T>(operation: string, payload: object = {}): Promise<T> {
  const wv = webview();
  if (!wv) return Promise.reject(new BridgeError('NoHost', 'Интерфейс открыт вне приложения: связь с host недоступна.', ''));
  ensureListener();
  const requestId = `r${Date.now().toString(36)}-${++counter}`;
  return new Promise<T>((resolve, reject) => {
    const timer = window.setTimeout(() => {
      pending.delete(requestId);
      reject(new BridgeError('Timeout', `Нет ответа на ${operation}`, ''));
    }, TIMEOUT_MS);
    pending.set(requestId, { resolve: resolve as (v: unknown) => void, reject, timer });
    wv.postMessage(JSON.stringify({ protocolVersion: PROTOCOL_VERSION, requestId, operation, payload }));
  });
}

export function onPush(listener: (events: EventDto[]) => void): () => void {
  ensureListener();
  pushListeners.add(listener);
  return () => pushListeners.delete(listener);
}
