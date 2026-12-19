import type { Agent } from '../types';

export interface TreeRow { agent: Agent; depth: number; hasChildren: boolean }

/** Iterative depth-first flattening: no recursion depth limit for very deep trees. */
export function flattenTree(agents: Agent[], rootId: string, collapsed: Set<string>, search: string): TreeRow[] {
  const children = new Map<string, Agent[]>();
  for (const a of agents) {
    if (!a.parentId) continue;
    const list = children.get(a.parentId) ?? [];
    list.push(a);
    children.set(a.parentId, list);
  }
  const root = agents.find((a) => a.id === rootId);
  if (!root) return [];
  const q = search.trim().toLowerCase();
  const visible = q ? matchingWithAncestors(agents, q) : null;
  const rows: TreeRow[] = [];
  const stack: { agent: Agent; depth: number }[] = [{ agent: root, depth: 0 }];
  while (stack.length > 0) {
    const { agent, depth } = stack.pop()!;
    const kids = children.get(agent.id) ?? [];
    if (!visible || visible.has(agent.id)) rows.push({ agent, depth, hasChildren: kids.length > 0 });
    if (collapsed.has(agent.id) && !q) continue;
    for (let i = kids.length - 1; i >= 0; i--) stack.push({ agent: kids[i], depth: depth + 1 });
  }
  return rows;
}

function matchingWithAncestors(agents: Agent[], q: string): Set<string> {
  const byId = new Map(agents.map((a) => [a.id, a]));
  const result = new Set<string>();
  for (const a of agents) {
    if (!(a.name.toLowerCase().includes(q) || a.role.toLowerCase().includes(q))) continue;
    let cur: Agent | undefined = a;
    let guard = 0;
    while (cur && !result.has(cur.id) && guard++ < 100_000) {
      result.add(cur.id);
      cur = cur.parentId ? byId.get(cur.parentId) : undefined;
    }
  }
  return result;
}

/** Descendants of collapsed nodes are hidden on the canvas as well. */
export function hiddenByCollapse(agents: Agent[], collapsed: Set<string>): Set<string> {
  const byParent = new Map<string, string[]>();
  for (const a of agents) if (a.parentId) byParent.set(a.parentId, [...(byParent.get(a.parentId) ?? []), a.id]);
  const hidden = new Set<string>();
  const stack = [...collapsed].flatMap((id) => byParent.get(id) ?? []);
  while (stack.length > 0) {
    const id = stack.pop()!;
    if (hidden.has(id)) continue;
    hidden.add(id);
    stack.push(...(byParent.get(id) ?? []));
  }
  return hidden;
}

/** Simple tidy layout: leaves get consecutive columns, parents are centred over their children. */
export function autoLayout(agents: Agent[], rootId: string): { agentId: string; x: number; y: number }[] {
  const children = new Map<string, string[]>();
  for (const a of agents) if (a.parentId) children.set(a.parentId, [...(children.get(a.parentId) ?? []), a.id]);
  const pos = new Map<string, { x: number; y: number }>();
  let column = 0;
  // Post-order without recursion.
  const stack: { id: string; depth: number; visited: boolean }[] = [{ id: rootId, depth: 0, visited: false }];
  while (stack.length > 0) {
    const top = stack.pop()!;
    const kids = children.get(top.id) ?? [];
    if (!top.visited && kids.length > 0) {
      stack.push({ ...top, visited: true });
      for (let i = kids.length - 1; i >= 0; i--) stack.push({ id: kids[i], depth: top.depth + 1, visited: false });
      continue;
    }
    const x = kids.length === 0 ? column++ * 220 : (pos.get(kids[0])!.x + pos.get(kids[kids.length - 1])!.x) / 2;
    pos.set(top.id, { x, y: top.depth * 140 });
  }
  return [...pos.entries()].map(([agentId, p]) => ({ agentId, ...p }));
}
