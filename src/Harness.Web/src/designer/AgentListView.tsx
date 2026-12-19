import { useMemo, useState } from 'react';
import type { Team } from '../types';
import { ActivityText } from '../ui/common';

/** List view for big teams: sortable table, filter by name/role, click opens the inspector. */
export function AgentListView({ team, selectedId, onSelect }: { team: Team; selectedId: string | null; onSelect(id: string): void }) {
  const [filter, setFilter] = useState('');
  const byId = useMemo(() => new Map(team.agents.map((a) => [a.id, a])), [team.agents]);
  const rows = team.agents.filter((a) => (a.name + ' ' + a.role).toLowerCase().includes(filter.toLowerCase()));
  return (
    <div className="panel-body">
      <input className="field" placeholder="Фильтр" value={filter} onChange={(e) => setFilter(e.target.value)} />
      <table className="grid" style={{ marginTop: 6 }}>
        <thead><tr><th>Имя</th><th>Должность</th><th>Руководитель</th><th>Провайдер / модель</th><th>Состояние</th><th>Тикеты</th></tr></thead>
        <tbody>
          {rows.map((a) => (
            <tr key={a.id} className={`list-row ${a.id === selectedId ? 'selected' : ''}`} onClick={() => onSelect(a.id)}>
              <td>{a.name}</td>
              <td>{a.role}</td>
              <td>{a.parentId ? byId.get(a.parentId)?.name : 'пользователь'}</td>
              <td>{a.providerId} / {a.modelId}</td>
              <td>{a.status && <ActivityText activity={a.status.activity} text={a.status.activityText} />}</td>
              <td>{a.status?.openTickets ?? 0}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
