import { useEffect, useState } from 'react';
import { call } from '../../bridge';
import { useApp } from '../../state/AppState';

type Mode = 'Inherit' | 'System' | 'Direct' | 'CustomHttpProxy';
interface Settings { mode: Mode; proxyUrl: string | null; noProxy: string | null }
interface NetworkView {
  settings: Settings; hasCredential: boolean;
  effective: { mode: Mode; source: string; proxy: string | null; noProxy: string | null };
}
interface Step { name: string; ok: boolean; detail: string; milliseconds: number }
interface Check { ok: boolean; code: string; route: string; steps: Step[]; login: { ok: boolean; message: string } | null }

const modes: [Mode, string][] = [
  ['Inherit', 'По умолчанию (профиль подключения, затем приложение)'],
  ['System', 'Системные настройки'],
  ['Direct', 'Напрямую'],
  ['CustomHttpProxy', 'Свой HTTP/HTTPS-прокси'],
];
const codes: Record<string, string> = {
  Ok: 'подключение работает', ProxyUnavailable: 'прокси недоступен', ProxyAuthenticationRequired: 'прокси требует логин (407)',
  ProxyTunnelFailed: 'прокси не открыл туннель', ProxyTlsError: 'ошибка TLS через прокси', DnsFailure: 'имя сервера не найдено',
  ProviderUnavailable: 'сервер провайдера недоступен', NetworkUnknown: 'причина не определена',
};

/**
 * Network route of one employee (spec 11 section E7). Applies to the next run only. "Напрямую" removes our
 * proxy settings, it does not promise a route around a system VPN; the proxy is not a firewall or sandbox.
 */
export function NetworkTab({ agentId }: { agentId: string }) {
  const app = useApp();
  const [view, setView] = useState<NetworkView | null>(null);
  const [draft, setDraft] = useState<Settings | null>(null);
  const [credential, setCredential] = useState('');
  const [check, setCheck] = useState<Check | null>(null);
  const [busy, setBusy] = useState(false);
  const load = () => void call<NetworkView>('network.get', { agentId }).then((v) => { setView(v); setDraft(v.settings); }).catch(() => setView(null));
  useEffect(load, [agentId]);
  if (!view || !draft) return <div className="muted">Загрузка...</div>;

  const save = async () => {
    const ok = await app.run(() => call('network.save', {
      agentId, mode: draft.mode, proxyUrl: draft.proxyUrl, noProxy: draft.noProxy, credential: credential || null,
    }));
    if (ok) { setCredential(''); load(); }
  };
  const test = async () => {
    setBusy(true);
    try {
      const r = await app.run(() => call<Check>('network.check', { agentId }));
      if (r) setCheck(r);
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <label>Режим подключения модели</label>
      <select className="field" value={draft.mode} onChange={(e) => setDraft({ ...draft, mode: e.target.value as Mode })}>
        {modes.map(([m, t]) => <option key={m} value={m}>{t}</option>)}
      </select>
      {draft.mode === 'CustomHttpProxy' && (
        <>
          <label>Адрес прокси (HTTP-порт, не SOCKS)</label>
          <input className="field" value={draft.proxyUrl ?? ''} placeholder="http://127.0.0.1:10809" onChange={(e) => setDraft({ ...draft, proxyUrl: e.target.value })} />
          <label>Без прокси для (NO_PROXY)</label>
          <input className="field" value={draft.noProxy ?? ''} placeholder="localhost,127.0.0.1,::1" onChange={(e) => setDraft({ ...draft, noProxy: e.target.value })} />
          <label>Логин и пароль прокси (login:password, хранится зашифрованным)</label>
          <input className="field" type="password" value={credential} placeholder={view.hasCredential ? 'сохранены' : 'не нужны'} onChange={(e) => setCredential(e.target.value)} />
        </>
      )}
      {draft.mode === 'Direct' && <div className="small muted">Прокси приложения не используется. Системный VPN/TUN всё равно может перехватывать трафик.</div>}
      <div className="row" style={{ marginTop: 8 }}>
        <button className="primary" onClick={() => void save()}>Сохранить</button>
        <button disabled={busy} onClick={() => void test()}>{busy ? 'Проверка...' : 'Проверить подключение'}</button>
      </div>
      <div className="small muted">Сейчас: {view.effective.mode}{view.effective.proxy ? ` через ${view.effective.proxy}` : ''} (задано: {view.effective.source}).
        Изменение применится к следующему запуску, текущий использует свой снимок.</div>
      {check && (
        <div className="card small">
          <div className={check.ok ? 'ok' : 'err'}>{check.ok ? '✓' : '×'} {codes[check.code] ?? check.code}: {check.route}</div>
          {check.steps.map((s) => <div key={s.name} className={s.ok ? '' : 'err'}>{s.ok ? '✓' : '×'} {s.name}: {s.detail} ({s.milliseconds} мс)</div>)}
          {check.login && <div className={check.login.ok ? '' : 'warn'}>{check.login.ok ? '✓' : '!'} Вход CLI: {check.login.message}</div>}
        </div>
      )}
      <div className="small muted">Прокси меняет только маршрут к модели. Это не сетевой фильтр и не песочница: права на файлы и инструменты от него не зависят.</div>
    </>
  );
}
