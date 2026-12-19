import { useEffect, useState } from 'react';
import { call, isHosted } from './bridge';
import { AppStateProvider, useApp } from './state/AppState';
import { TopBar } from './TopBar';
import { DesignerView } from './designer/DesignerView';
import { WorkView } from './work/WorkView';
import { TicketsView } from './tickets/TicketsView';
import { SettingsView } from './settings/SettingsView';
import { RecoveryView } from './recovery/RecoveryView';
import { SchedulesView } from './schedules/SchedulesView';

interface Health { version: string; protocolVersion: number; writeFault: string | null }

function Shell() {
  const app = useApp();
  const [health, setHealth] = useState<Health | null>(null);

  const { run } = app;
  useEffect(() => {
    void run(async () => setHealth(await call<Health>('system.health')));
  }, [run]);

  return (
    <div className="app">
      <TopBar />
      {health?.writeFault && <div className="card err" role="alert">Запись в базу остановлена: {health.writeFault}</div>}
      {app.mode === 'designer' && <DesignerView />}
      {app.mode === 'work' && <WorkView />}
      {app.mode === 'tickets' && <TicketsView />}
      {app.mode === 'settings' && <SettingsView />}
      {app.mode === 'recovery' && <RecoveryView />}
      {app.mode === 'schedules' && <SchedulesView />}
      {app.error && (
        <div className="toast" role="alert" onClick={app.clearError}>
          {app.error} <span className="small">(нажмите, чтобы закрыть)</span>
        </div>
      )}
    </div>
  );
}

export function App() {
  if (!isHosted()) {
    return (
      <div style={{ padding: 32 }}>
        Интерфейс открыт вне приложения Hierarchy Harness. Запустите HierarchyHarness.exe.
      </div>
    );
  }
  return (
    <AppStateProvider>
      <Shell />
    </AppStateProvider>
  );
}
