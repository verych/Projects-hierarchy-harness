import { useEffect, useState } from 'react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Profile } from '../types';
import { Modal } from '../ui/common';

/** Saving a profile is the explicit approval of that endpoint/executable. The secret is write-only. */
export function ProviderForm({ profile, onClose }: { profile: Profile | null; onClose(): void }) {
  const app = useApp();
  const [providerId, setProviderId] = useState(profile?.providerId ?? 'claude');
  const [name, setName] = useState(profile?.name ?? '');
  const [settings, setSettings] = useState<Record<string, string>>(profile?.settings ?? {});
  const [secret, setSecret] = useState('');
  const [maxConcurrency, setMax] = useState(profile?.maxConcurrency ?? 1);
  const [detected, setDetected] = useState<string[]>([]);

  useEffect(() => {
    if (providerId === 'claude') void call<string[]>('providers.detectClaude').then(setDetected).catch(() => undefined);
  }, [providerId]);

  const field = (key: string, label: string, placeholder = '') => (
    <>
      <label>{label}</label>
      <input className="field" value={settings[key] ?? ''} placeholder={placeholder} onChange={(e) => setSettings({ ...settings, [key]: e.target.value })} />
    </>
  );
  const save = async () => {
    const clean = Object.fromEntries(Object.entries(settings).filter(([, v]) => v.trim() !== ''));
    const r = await app.run(() => call('providers.save', {
      id: profile?.id ?? null, providerId, name: name.trim(), settings: clean, maxConcurrency, secret: secret || null,
    }));
    if (r) onClose();
  };

  return (
    <Modal title={profile ? 'Профиль подключения' : 'Новый профиль'} onClose={onClose}>
      <label>Провайдер</label>
      <select className="field" value={providerId} disabled={!!profile} onChange={(e) => setProviderId(e.target.value)}>
        <option value="claude">Claude Code CLI</option><option value="codex">Codex CLI</option><option value="api">API (OpenAI-совместимый: LiteLLM, vLLM, Ollama...)</option>
      </select>
      <label>Название</label>
      <input className="field" value={name} onChange={(e) => setName(e.target.value)} />
      {providerId === 'claude' && (
        <>
          {field('executable', 'Путь к claude.exe (пусто = найти автоматически)')}
          {detected.length > 0 && <div className="small muted">Найдено: {detected.map((d) => <div key={d} className="mono"><a href="#" onClick={(e) => { e.preventDefault(); setSettings({ ...settings, executable: d }); }}>{d}</a></div>)}</div>}
          {field('proxy', 'HTTPS-прокси для CLI (если нужен)', 'http://127.0.0.1:2080')}
          <label>Сеть профиля</label>
          <select className="field" value={settings.networkMode ?? ''} onChange={(e) => setSettings({ ...settings, networkMode: e.target.value })}>
            <option value="">по прокси выше (если задан), иначе как в приложении</option>
            <option value="Direct">напрямую</option><option value="System">системные настройки</option>
            <option value="CustomHttpProxy">через прокси выше</option>
          </select>
          <label>Инструменты харнеса</label>
          <select className="field" value={settings.toolTransport ?? 'json'} onChange={(e) => setSettings({ ...settings, toolTransport: e.target.value })}>
            <option value="json">командами в ответе (запасной режим)</option>
            <option value="mcp">через мост MCP внутри хода</option>
          </select>
          <div className="small muted">Мост MCP включается только после «Проверить ограничения» для этой версии CLI, иначе работают команды в ответе.</div>
          <div className="small muted">Используется вход самого Claude Code (claude auth login). API-ключ не передаётся.</div>
        </>
      )}
      {providerId === 'codex' && (
        <>
          {field('executable', 'Путь к codex.exe (пусто = найти автоматически)')}
          {field('proxy', 'HTTPS-прокси для CLI (если нужен)', 'http://127.0.0.1:2080')}
          <label>Сеть профиля</label>
          <select className="field" value={settings.networkMode ?? ''} onChange={(e) => setSettings({ ...settings, networkMode: e.target.value })}>
            <option value="">по прокси выше (если задан), иначе как в приложении</option>
            <option value="Direct">напрямую</option><option value="System">системные настройки</option>
            <option value="CustomHttpProxy">через прокси выше</option>
          </select>
          <label>Инструменты харнеса</label>
          <select className="field" value={settings.toolTransport ?? 'mcp'} onChange={(e) => setSettings({ ...settings, toolTransport: e.target.value })}>
            <option value="mcp">через мост MCP внутри хода</option>
            <option value="json">командами в ответе</option>
          </select>
          <label>Песочница самого Codex для его команд</label>
          <select className="field" value={settings.codexSandbox ?? 'danger-full-access'} onChange={(e) => setSettings({ ...settings, codexSandbox: e.target.value })}>
            <option value="danger-full-access">без ограничений (danger-full-access)</option>
            <option value="workspace-write">запись только в рабочую папку (workspace-write)</option>
            <option value="read-only">только чтение (read-only)</option>
          </select>
          <label className="row">
            <input type="checkbox" checked={settings.webSearch !== 'off'} onChange={(e) => setSettings({ ...settings, webSearch: e.target.checked ? '' : 'off' })} />
            Веб-поиск Codex (поиск в интернете через ChatGPT)
          </label>
          <label className="row">
            <input type="checkbox" checked={settings.isolation === 'off'} onChange={(e) => setSettings({ ...settings, isolation: e.target.checked ? 'off' : '' })} />
            Без изоляции: запускать Codex с его собственными инструментами
          </label>
          <div className="small warn">Codex 0.155 не даёт отключить свои shell, apply_patch и подагентов. Без этой отметки адаптер не запускается.
            С ней Codex работает с правами пользователя Windows этого приложения: права папок харнеса ограничивают только инструменты харнеса,
            а действия самого Codex видны в журнале запуска.</div>
          <div className="small muted">Используется вход самого Codex (codex login, подписка ChatGPT). API-ключ не передаётся.</div>
        </>
      )}
      {providerId === 'api' && (
        <>
          {field('baseUrl', 'Адрес сервера', 'http://127.0.0.1:11434/v1')}
          {field('model', 'Модель', 'qwen3:8b')}
          {field('structuredMode', 'Structured output (json_schema или json_object)', 'json_schema')}
          {field('contextTokens', 'Контекст модели, токенов', '32000')}
          {field('connectTimeoutSeconds', 'Таймаут первого ответа, с (1-600)', '180')}
          <label>Инструменты харнеса</label>
          <select className="field" value={settings.toolTransport ?? 'json'} onChange={(e) => setSettings({ ...settings, toolTransport: e.target.value })}>
            <option value="json">командами в ответе</option>
            <option value="http">вызовами функций (tool calling), если сервер их поддерживает</option>
          </select>
          <label>API-ключ (если нужен; хранится зашифрованным, не показывается)</label>
          <input className="field" type="password" value={secret} placeholder={profile?.hasSecret ? 'сохранён' : ''} onChange={(e) => setSecret(e.target.value)} />
        </>
      )}
      <label>Одновременных запусков на этот профиль</label>
      <input type="number" min={1} max={32} value={maxConcurrency} onChange={(e) => setMax(Number(e.target.value))} />
      <div className="row" style={{ marginTop: 12 }}>
        <button className="primary" disabled={!name.trim()} onClick={() => void save()}>Сохранить</button>
        <button onClick={onClose}>Отмена</button>
      </div>
    </Modal>
  );
}
