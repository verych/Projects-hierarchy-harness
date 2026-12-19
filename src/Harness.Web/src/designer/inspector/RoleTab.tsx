import type { TabProps } from '../AgentInspector';

export function RoleTab({ draft, set }: TabProps) {
  return (
    <>
      <label>Имя</label>
      <input className="field" value={draft.name} onChange={(e) => set({ name: e.target.value })} />
      <label>Должность</label>
      <input className="field" value={draft.role} onChange={(e) => set({ role: e.target.value })} />
      <label>Краткая специализация (видит непосредственный руководитель)</label>
      <textarea rows={3} value={draft.roleDescription} onChange={(e) => set({ roleDescription: e.target.value })} />
      <label>Личные инструкции (видит только этот сотрудник)</label>
      <textarea rows={10} value={draft.instructions} onChange={(e) => set({ instructions: e.target.value })} />
      <label className="row" style={{ color: 'var(--text)' }}>
        <input type="checkbox" checked={draft.isEnabled} onChange={(e) => set({ isEnabled: e.target.checked })} /> Включён
      </label>
    </>
  );
}
