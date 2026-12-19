import type { TabProps } from '../AgentInspector';

export function ContextTab({ draft, set, caps }: TabProps) {
  const c = draft.context;
  const model = caps?.capabilities?.models.find((m) => m.id === draft.modelId);
  const setC = (change: Partial<typeof c>) => set({ context: { ...c, ...change } });
  return (
    <>
      <div className="small muted">История, память и сводки принадлежат только этому сотруднику. Сжатие выполняется отдельно для него.</div>
      <label>Лимит контекста, токенов (пусто = по модели: {model?.contextTokens ?? 'неизвестно'})</label>
      <input type="number" value={c.contextLimitTokens ?? ''} placeholder="по модели"
        onChange={(e) => setC({ contextLimitTokens: e.target.value === '' ? null : Number(e.target.value) })} />
      <label>Резерв под ответ, токенов</label>
      <input type="number" value={c.reserveForResponseTokens} onChange={(e) => setC({ reserveForResponseTokens: Number(e.target.value) })} />
      <label className="row" style={{ color: 'var(--text)' }}>
        <input type="checkbox" checked={c.compressionEnabled} onChange={(e) => setC({ compressionEnabled: e.target.checked })} /> Сжимать старую историю, когда она не помещается
      </label>
      <label>Сколько последних записей сохранять дословно</label>
      <input type="number" value={c.keepRecentEntries} min={2} onChange={(e) => setC({ keepRecentEntries: Number(e.target.value) })} />
      <div className="small muted" style={{ marginTop: 8 }}>Размер считается консервативной оценкой (около 3 символов на токен), без точного токенайзера.</div>
    </>
  );
}
