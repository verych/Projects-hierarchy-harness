import type { TabProps } from '../AgentInspector';
import type { ModelSettings } from '../../types';

const providers: [string, string][] = [['claude', 'Claude Code'], ['codex', 'Codex'], ['api', 'API (OpenAI-совместимый)'], ['test', 'Тестовый (сценарий)']];

/** Only values confirmed by the adapter capabilities are offered; "Default" sends no override at all. */
export function ModelTab({ draft, set, caps }: TabProps) {
  const c = caps?.capabilities ?? null;
  const model = c?.models.find((m) => m.id.toLowerCase() === draft.modelId.toLowerCase()) ?? null;
  const setModel = (change: Partial<ModelSettings>) => set({ model: { ...draft.model, ...change } });
  const custom = !model && draft.modelId !== '';

  return (
    <>
      <label>Провайдер</label>
      <select className="field" value={draft.providerId}
        onChange={(e) => set({ providerId: e.target.value, profileId: null, modelId: '', model: defaults() })}>
        {providers.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
      </select>
      {draft.providerId !== 'test' && (
        <>
          <label>Профиль подключения</label>
          <select className="field" value={draft.profileId ?? ''} onChange={(e) => set({ profileId: e.target.value || null })}>
            <option value="">{caps?.profiles.length === 1 ? 'единственный профиль' : 'не выбран'}</option>
            {caps?.profiles.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
          {caps && caps.profiles.length === 0 && <div className="small warn">Нет профиля: создайте его в "Настройки".</div>}
        </>
      )}
      {c?.admissionBlocker && <div className="card small err">Адаптер не допущен к запуску: {c.admissionBlocker}</div>}
      {!c && <div className="small muted">Возможности не проверены: доступны только значения Default. Проверьте подключение.</div>}

      <label>Модель</label>
      <select className="field" value={custom ? '__custom' : draft.modelId}
        onChange={(e) => set({ modelId: e.target.value === '__custom' ? draft.modelId || 'model-id' : e.target.value, model: defaults() })}>
        <option value="">не выбрана</option>
        {c?.models.map((m) => <option key={m.id} value={m.id}>{m.displayName || m.id}</option>)}
        {c?.allowsCustomModel && <option value="__custom">другая (ввести id)</option>}
      </select>
      {custom && (
        <>
          <input className="field" value={draft.modelId} onChange={(e) => set({ modelId: e.target.value })} />
          <div className="small muted">Модель вне проверенного списка: параметры только Default, поддержка проверится при сохранении.</div>
        </>
      )}

      <Choice label="Reasoning effort" values={model?.reasoningEfforts ?? []} value={draft.model.reasoningEffort}
        onChange={(v) => setModel({ reasoningEffort: v })} />
      <Choice label="Thinking" values={model?.thinkingModes ?? []} value={draft.model.thinking} onChange={(v) => setModel({ thinking: v })} />
      {model?.supportsTemperature ? (
        <NumberOrDefault label="Temperature (0..2)" step={0.1} value={draft.model.temperature} onChange={(v) => setModel({ temperature: v })} />
      ) : <div className="small muted">Temperature: не поддерживается этим адаптером/моделью.</div>}
      {model?.supportsMaxOutputTokens ? (
        <NumberOrDefault label="Max output tokens" step={100} value={draft.model.maxOutputTokens} onChange={(v) => setModel({ maxOutputTokens: v === null ? null : Math.round(v) })} />
      ) : <div className="small muted">Max output: не поддерживается этим адаптером/моделью.</div>}
      {c && <div className="small muted" style={{ marginTop: 8 }}>{c.notes} {c.fromVerifiedMatrix ? '(проверенная матрица адаптера)' : ''} {c.toolVersion ? `версия ${c.toolVersion}` : ''}</div>}
      <div className="small muted" style={{ marginTop: 6 }}>Смена модели не стирает логическую историю сотрудника; несовместимая модель начнёт новую сессию.</div>
    </>
  );
}

function defaults(): ModelSettings {
  return { reasoningEffort: null, thinking: null, maxOutputTokens: null, temperature: null };
}

function Choice({ label, values, value, onChange }: { label: string; values: string[]; value: string | null; onChange(v: string | null): void }) {
  if (values.length === 0) return <div className="small muted" style={{ marginTop: 6 }}>{label}: не поддерживается выбранной моделью.</div>;
  return (
    <>
      <label>{label}</label>
      <select className="field" value={value ?? ''} onChange={(e) => onChange(e.target.value || null)}>
        <option value="">Default</option>
        {values.map((v) => <option key={v} value={v}>{v}</option>)}
      </select>
    </>
  );
}

function NumberOrDefault({ label, value, step, onChange }: { label: string; value: number | null; step: number; onChange(v: number | null): void }) {
  return (
    <>
      <label>{label}</label>
      <div className="row">
        <input type="number" step={step} value={value ?? ''} placeholder="Default" onChange={(e) => onChange(e.target.value === '' ? null : Number(e.target.value))} />
        <button onClick={() => onChange(null)}>Default</button>
      </div>
    </>
  );
}
