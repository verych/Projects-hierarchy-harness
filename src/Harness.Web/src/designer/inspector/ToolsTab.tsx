import { useEffect, useState } from 'react';
import { call } from '../../bridge';
import { useApp } from '../../state/AppState';
import { dateTime } from '../../ui/common';

export type Access = 'Deny' | 'Ask' | 'Allow';
type Mode = 'BrokerOnly' | 'BrokerPlusSandbox' | 'NoTools';
interface FolderRule { path: string; read: Access; write: Access; delete: Access }
interface GitRules { read: boolean; stage: Access; commit: Access }
interface Policy {
  agentId: string; folders: FolderRule[]; git: GitRules; shellProfiles: string[]; mode: Mode;
  maxBackupBytesPerRun: number; maxToolOutputBytes: number; version: number;
}
interface ToolCheck { name: string; passed: boolean; detail: string }
interface Evidence {
  transport: string; status: 'Verified' | 'Unverified' | 'Unsupported'; cliVersion: string | null; osBuild: string;
  observedTools: string[]; checks: ToolCheck[]; checkedAt: string;
}
interface Admitted { mode: Mode; transport: string; tools: string[]; blocker: string | null; explanation: string }
interface ModeReport { requested: Mode; admitted: Admitted; providerId: string; cliVersion: string | null; evidence: Evidence[] }
interface ShellStatus {
  profiles: { id: string; description: string; executable: string; admitted: boolean }[] | null;
  evidence: Evidence[] | null;
  packageCache: string | null;
  packageCacheShared: boolean;
}

const accessText: [Access, string][] = [['Deny', 'запрещено'], ['Ask', 'спрашивать'], ['Allow', 'разрешено']];
const modes: [Mode, string, string][] = [
  ['BrokerOnly', 'Только через Broker', 'Встроенные инструменты CLI выключены, каждое действие проверяет ядро.'],
  ['BrokerPlusSandbox', 'Broker + песочница ОС', 'Только с проверенной песочницей. Сейчас ни один адаптер её не прошёл.'],
  ['NoTools', 'Без инструментов', 'Только ответы текстом, без файлов, Git и команд.'],
];
const statusText = { Verified: '✓ проверено', Unverified: '! не подтверждено', Unsupported: '× не поддерживается' } as const;

export function AccessSelect({ value, onChange, label }: { value: Access; onChange(v: Access): void; label: string }) {
  return (
    <label className="row" style={{ margin: 0 }}>{label}
      <select value={value} onChange={(e) => onChange(e.target.value as Access)}>
        {accessText.map(([v, t]) => <option key={v} value={v}>{t}</option>)}
      </select>
    </label>
  );
}

/**
 * Rights of one employee (spec 13 section 18). Deny by default. The actual mode comes from the last
 * check of this CLI version; nothing is called protected without a passed check.
 */
export function ToolsTab({ agentId }: { agentId: string }) {
  const app = useApp();
  const [policy, setPolicy] = useState<Policy | null>(null);
  const [saved, setSaved] = useState('');
  const [report, setReport] = useState<ModeReport | null>(null);
  const [checking, setChecking] = useState(false);
  const [shell, setShell] = useState<ShellStatus | null>(null);
  const [shellChecking, setShellChecking] = useState(false);
  const [sharing, setSharing] = useState(false);

  const loadStatus = () => void call<ModeReport>('tools.modeStatus', { agentId }).then(setReport).catch(() => setReport(null));
  useEffect(() => {
    void call<Policy>('policies.get', { agentId }).then((p) => { setPolicy(p); setSaved(JSON.stringify(p)); }).catch(() => setPolicy(null));
    loadStatus();
    void call<ShellStatus>('shell.status').then(setShell).catch(() => setShell(null));
  }, [agentId]);
  if (!policy) return <div className="muted">Загрузка прав...</div>;
  const dirty = JSON.stringify(policy) !== saved;

  const pick = async () => {
    const path = await app.run(() => call<string | null>('system.pickFolder'));
    if (path) setPolicy({ ...policy, folders: [...policy.folders, { path, read: 'Allow', write: 'Deny', delete: 'Deny' }] });
  };
  const setFolder = (i: number, change: Partial<FolderRule>) =>
    setPolicy({ ...policy, folders: policy.folders.map((f, j) => (j === i ? { ...f, ...change } : f)) });
  const save = async () => {
    const p = await app.run(() => call<Policy>('policies.save', {
      agentId, folders: policy.folders, git: policy.git, shellProfiles: policy.shellProfiles, mode: policy.mode,
      maxBackupBytesPerRun: policy.maxBackupBytesPerRun, maxToolOutputBytes: policy.maxToolOutputBytes, expectedVersion: policy.version,
    }));
    if (p) { setPolicy(p); setSaved(JSON.stringify(p)); loadStatus(); }
  };
  const check = async () => {
    setChecking(true);
    try {
      const r = await app.run(() => call<ModeReport>('tools.checkMode', { agentId }));
      if (r) setReport(r);
    } finally {
      setChecking(false);
    }
  };

  return (
    <>
      <div className="small muted">По умолчанию доступа нет. Права отдельные для каждого сотрудника и проверяются ядром перед каждым действием.</div>

      <label>Режим исполнения</label>
      {modes.map(([m, title, hint]) => (
        <label key={m} className="row" style={{ color: 'var(--text)', margin: 0, alignItems: 'flex-start' }}>
          <input type="radio" checked={policy.mode === m} onChange={() => setPolicy({ ...policy, mode: m })} />
          <span>{title}<div className="small muted">{hint}</div></span>
        </label>
      ))}

      <label>Фактический режим</label>
      {report ? (
        <div className="card small">
          {report.admitted.blocker
            ? <div className="err">× Запуск заблокирован: {report.admitted.blocker}</div>
            : <div>{report.admitted.mode}, транспорт {report.admitted.transport || 'нет'}. {report.admitted.explanation}</div>}
          {report.admitted.tools.some((t) => t.includes('_')) && (
            <div className="muted mono">{report.admitted.tools.filter((t) => t.includes('_')).join(', ')}</div>
          )}
          {report.evidence.length === 0 && <div className="warn">Ограничения этого подключения ещё не проверялись.</div>}
          {report.evidence.map((e) => (
            <details key={e.transport + e.checkedAt}>
              <summary className={e.status === 'Verified' ? 'ok' : 'warn'}>
                {e.transport}: {statusText[e.status]}, CLI {e.cliVersion ?? '?'}, {dateTime(e.checkedAt)}
              </summary>
              {e.checks.map((c) => <div key={c.name} className={c.passed ? '' : 'err'}>{c.passed ? '✓' : '×'} {c.name}: {c.detail}</div>)}
              <div className="muted">Windows {e.osBuild}</div>
            </details>
          ))}
          <button disabled={checking} onClick={() => void check()}>{checking ? 'Проверка...' : 'Проверить ограничения'}</button>
        </div>
      ) : <div className="small muted">Нет данных о режиме.</div>}

      <label>Разрешённые каталоги</label>
      {policy.folders.length === 0 && <div className="small muted">нет</div>}
      {policy.folders.map((f, i) => (
        <div key={f.path + i} className="card small">
          <div className="mono pre">{f.path}</div>
          <div className="row" style={{ flexWrap: 'wrap' }}>
            <AccessSelect label="чтение" value={f.read} onChange={(v) => setFolder(i, { read: v })} />
            <AccessSelect label="запись" value={f.write} onChange={(v) => setFolder(i, { write: v })} />
            <AccessSelect label="удаление" value={f.delete} onChange={(v) => setFolder(i, { delete: v })} />
            <button className="danger" onClick={() => setPolicy({ ...policy, folders: policy.folders.filter((_, j) => j !== i) })}>убрать</button>
          </div>
        </div>
      ))}
      <button onClick={() => void pick()}>Добавить каталог...</button>
      <div className="small muted">Более узкий каталог внутри разрешённого может ограничить права. Данные приложения и личные каталоги агентов недоступны всегда.</div>

      <label>Git</label>
      <div className="row" style={{ flexWrap: 'wrap' }}>
        <label className="row" style={{ margin: 0 }}>
          <input type="checkbox" checked={policy.git.read} onChange={(e) => setPolicy({ ...policy, git: { ...policy.git, read: e.target.checked } })} /> статус, diff, история
        </label>
        <AccessSelect label="stage" value={policy.git.stage} onChange={(v) => setPolicy({ ...policy, git: { ...policy.git, stage: v } })} />
        <AccessSelect label="commit" value={policy.git.commit} onChange={(v) => setPolicy({ ...policy, git: { ...policy.git, commit: v } })} />
      </div>
      <div className="small muted">reset, clean, push, rebase и force недоступны в этой версии независимо от настроек.</div>

      <label>Команды (shell)</label>
      <div className="small muted">Только проверенные профили (dotnet build, dotnet test) в песочнице AppContainer: без сети и без доступа к файлам вне рабочей папки. Произвольный терминал не выдаётся.</div>
      {(shell?.profiles ?? []).map((sp) => (
        <label key={sp.id} className="row" style={{ margin: 0, color: sp.admitted ? 'var(--text)' : undefined }}>
          <input type="checkbox" disabled={!sp.admitted} checked={policy.shellProfiles.includes(sp.id)}
            onChange={(e) => setPolicy({ ...policy, shellProfiles: e.target.checked ? [...policy.shellProfiles, sp.id] : policy.shellProfiles.filter((x) => x !== sp.id) })} />
          {sp.id}: {sp.description} {sp.admitted ? <span className="ok">✓ песочница проверена</span> : <span className="warn">! не допущен</span>}
        </label>
      ))}
      {(shell?.evidence ?? []).map((e) => (
        <details key={e.transport}>
          <summary className={e.status === 'Verified' ? 'ok small' : 'warn small'}>{e.transport}: {statusText[e.status]}, {dateTime(e.checkedAt)}</summary>
          {e.checks.map((c) => <div key={c.name} className={`small ${c.passed ? '' : 'err'}`}>{c.passed ? '✓' : '×'} {c.name}: {c.detail}</div>)}
        </details>
      ))}
      <button disabled={shellChecking} onClick={() => void (async () => {
        setShellChecking(true);
        try {
          await app.run(() => call('shell.verify'));
          setShell(await call<ShellStatus>('shell.status'));
        } finally {
          setShellChecking(false);
        }
      })()}>{shellChecking ? 'Проверка песочницы...' : 'Проверить песочницу команд'}</button>
      {shell?.packageCache && (
        <div className="small muted">
          Сети в песочнице нет, пакеты NuGet берутся только из кэша {shell.packageCache}
          {shell.packageCacheShared ? ' (выдан только на чтение).' : ' (не выдан: соберутся только проекты без пакетов).'}
          {' '}После изменения проверьте песочницу заново.
          <button disabled={sharing} onClick={() => void (async () => {
            setSharing(true);
            try {
              await app.run(() => call('shell.sharePackageCache', { share: !shell.packageCacheShared }));
              setShell(await call<ShellStatus>('shell.status'));
            } finally {
              setSharing(false);
            }
          })()}>{sharing ? 'Меняю права на кэш...' : shell.packageCacheShared ? 'Забрать кэш NuGet' : 'Дать песочнице читать кэш NuGet'}</button>
        </div>
      )}

      <label>Квоты</label>
      <div className="row" style={{ flexWrap: 'wrap' }}>
        <label className="row" style={{ margin: 0 }}>резервные копии на запуск, МБ
          <input type="number" min={1} value={Math.round(policy.maxBackupBytesPerRun / 1048576)}
            onChange={(e) => setPolicy({ ...policy, maxBackupBytesPerRun: Math.max(1, Number(e.target.value)) * 1048576 })} />
        </label>
        <label className="row" style={{ margin: 0 }}>ответ инструмента, КБ
          <input type="number" min={4} max={4096} value={Math.round(policy.maxToolOutputBytes / 1024)}
            onChange={(e) => setPolicy({ ...policy, maxToolOutputBytes: Math.min(4096, Math.max(4, Number(e.target.value))) * 1024 })} />
        </label>
      </div>

      <div className="row" style={{ marginTop: 8 }}>
        <button className="primary" disabled={!dirty} onClick={() => void save()}>Сохранить права</button>
      </div>
    </>
  );
}
