import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { BridgeError, call, onPush } from '../bridge';
import type { Mode, Team, TeamSummary } from '../types';

export interface Selection { agentId: string | null; ticketId: string | null }

interface AppStateValue {
  teams: TeamSummary[];
  team: Team | null;
  mode: Mode;
  selection: Selection;
  error: string | null;
  dirty: boolean;
  setMode(mode: Mode): void;
  selectTeam(id: string): void;
  select(sel: Partial<Selection>): void;
  setDirty(v: boolean): void;
  refreshTeams(): Promise<void>;
  refreshTeam(): Promise<void>;
  run<T>(action: () => Promise<T>): Promise<T | undefined>;
  clearError(): void;
}

const Ctx = createContext<AppStateValue | null>(null);

export const useApp = () => {
  const v = useContext(Ctx);
  if (!v) throw new Error('AppState missing');
  return v;
};

interface Persisted { teamId?: string; mode?: Mode; agentId?: string | null; ticketId?: string | null }

export function AppStateProvider({ children }: { children: ReactNode }) {
  const [teams, setTeams] = useState<TeamSummary[]>([]);
  const [team, setTeam] = useState<Team | null>(null);
  const [teamId, setTeamId] = useState<string | null>(null);
  const [mode, setModeState] = useState<Mode>('designer');
  const [selection, setSelection] = useState<Selection>({ agentId: null, ticketId: null });
  const [error, setError] = useState<string | null>(null);
  const [dirty, setDirty] = useState(false);
  const loaded = useRef(false);

  const run = useCallback(async <T,>(action: () => Promise<T>) => {
    try {
      return await action();
    } catch (e) {
      setError(e instanceof BridgeError ? e.message : String(e));
      return undefined;
    }
  }, []);

  const refreshTeams = useCallback(async () => {
    const list = await run(() => call<TeamSummary[]>('teams.list'));
    if (list) setTeams(list);
  }, [run]);

  const refreshTeam = useCallback(async () => {
    if (!teamId) return setTeam(null);
    const t = await run(() => call<Team>('teams.get', { teamId }));
    if (t) setTeam(t);
  }, [teamId, run]);

  // Restore the last team, mode and selection after restart.
  useEffect(() => {
    (async () => {
      const list = (await run(() => call<TeamSummary[]>('teams.list'))) ?? [];
      setTeams(list);
      const raw = await run(() => call<string | null>('ui.get', { key: 'main' }));
      const saved: Persisted = raw ? JSON.parse(raw) : {};
      const id = list.find((t) => t.id === saved.teamId)?.id ?? list[0]?.id ?? null;
      setTeamId(id);
      if (saved.mode) setModeState(saved.mode);
      setSelection({ agentId: saved.agentId ?? null, ticketId: saved.ticketId ?? null });
      loaded.current = true;
    })();
  }, [run]);

  useEffect(() => { void refreshTeam(); }, [refreshTeam]);

  useEffect(() => {
    if (!loaded.current) return;
    const value: Persisted = { teamId: teamId ?? undefined, mode, agentId: selection.agentId, ticketId: selection.ticketId };
    void call('ui.set', { key: 'main', value: JSON.stringify(value) }).catch(() => undefined);
  }, [teamId, mode, selection]);

  // Card statuses follow committed events; bursts are coalesced.
  useEffect(() => {
    let timer = 0;
    return onPush((events) => {
      if (!events.some((e) => !teamId || e.teamId === teamId || e.teamId === null)) return;
      window.clearTimeout(timer);
      timer = window.setTimeout(() => void refreshTeam(), 300);
    });
  }, [teamId, refreshTeam]);

  const value = useMemo<AppStateValue>(() => ({
    teams, team, mode, selection, error, dirty,
    setMode: setModeState,
    selectTeam: (id) => { setTeamId(id); setSelection({ agentId: null, ticketId: null }); },
    select: (sel) => setSelection((s) => ({ ...s, ...sel })),
    setDirty: setDirty,
    refreshTeams, refreshTeam, run,
    clearError: () => setError(null),
  }), [teams, team, mode, selection, error, dirty, refreshTeams, refreshTeam, run]);

  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}
