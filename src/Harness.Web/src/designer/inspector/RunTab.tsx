import type { TabProps } from '../AgentInspector';

export function RunTab({ draft, set }: TabProps) {
  const r = draft.run;
  const setR = (change: Partial<typeof r>) => set({ run: { ...r, ...change } });
  return (
    <>
      <label>Максимум ходов за попытку (1..200)</label>
      <input type="number" min={1} max={200} value={r.maxTurns} onChange={(e) => setR({ maxTurns: Number(e.target.value) })} />
      <label>Допустимая тишина провайдера, секунд (5..7200)</label>
      <input type="number" min={5} max={7200} value={r.stepTimeoutSeconds} onChange={(e) => setR({ stepTimeoutSeconds: Number(e.target.value) })} />
      <label>Автоповторы временных сбоев (0..20)</label>
      <input type="number" min={0} max={20} value={r.maxRetries} onChange={(e) => setR({ maxRetries: Number(e.target.value) })} />
      <div className="small muted" style={{ marginTop: 8 }}>
        Время работы не ограничено: ход идёт, пока от модели приходят ответ или действия. Сбоем считается только тишина дольше указанной.
        Повторы ограничены ещё и общим бюджетом поручения. Ошибки авторизации и действия с неизвестным исходом автоматически не повторяются.
      </div>
    </>
  );
}
