import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Background, Controls, MiniMap, ReactFlow, ReactFlowProvider, useNodesState, useReactFlow,
  type Edge, type Node, type Viewport,
} from '@xyflow/react';
import { call } from '../bridge';
import { useApp } from '../state/AppState';
import type { Agent, Team } from '../types';
import { AgentNode, type AgentNodeData } from './AgentNode';
import { autoLayout, hiddenByCollapse } from './treeRows';
import { CanvasMenu, type MenuState } from './CanvasMenu';

interface Props {
  team: Team;
  selectedId: string | null;
  collapsed: Set<string>;
  onSelect(id: string): void;
  onAddChild(parentId: string): void;
  onMove(agent: Agent, newParent: Agent): void;
}

const nodeTypes = { agent: AgentNode };

function CanvasInner({ team, selectedId, collapsed, onSelect, onAddChild, onMove }: Props) {
  const app = useApp();
  const flow = useReactFlow();
  const [menu, setMenu] = useState<MenuState | null>(null);
  const [dropTarget, setDropTarget] = useState<string | null>(null);
  const [viewport, setViewport] = useState<Viewport | null>(null);
  const hidden = useMemo(() => hiddenByCollapse(team.agents, collapsed), [team.agents, collapsed]);

  const build = useCallback((): Node[] => team.agents.filter((a) => !hidden.has(a.id)).map((a) => ({
    id: a.id, type: 'agent', position: { x: a.x, y: a.y },
    data: {
      agent: a, selected: a.id === selectedId, dropTarget: a.id === dropTarget,
      collapsedCount: collapsed.has(a.id) ? team.agents.filter((x) => x.parentId === a.id).length : 0,
      onAdd: onAddChild, onMenu: (id, x, y) => setMenu({ agentId: id, x, y }),
    } satisfies AgentNodeData,
  })), [team.agents, hidden, selectedId, dropTarget, collapsed, onAddChild]);

  const [nodes, setNodes, onNodesChange] = useNodesState(build());
  useEffect(() => setNodes(build()), [build, setNodes]);

  const edges = useMemo<Edge[]>(() => team.agents
    .filter((a) => a.parentId && !hidden.has(a.id))
    .map((a) => ({ id: `${a.parentId}-${a.id}`, source: a.parentId!, target: a.id, type: 'smoothstep', selectable: false })),
  [team.agents, hidden]);

  useEffect(() => {
    void call<string | null>('ui.get', { key: `canvas.${team.id}` }).then((v) => setViewport(v ? JSON.parse(v) : { x: 40, y: 40, zoom: 0.9 }));
  }, [team.id]);
  useEffect(() => { if (viewport) void flow.setViewport(viewport); }, [viewport, flow]);

  const saveLayout = (list: { agentId: string; x: number; y: number }[]) =>
    app.run(() => call('agents.setLayout', { positions: list }));

  const onDrag = (_: unknown, node: Node) => {
    const hit = flow.getIntersectingNodes(node).find((n) => n.id !== node.id);
    setDropTarget(hit?.id ?? null);
  };

  const onDragStop = (_: unknown, node: Node) => {
    const target = dropTarget;
    setDropTarget(null);
    const agent = team.agents.find((a) => a.id === node.id)!;
    if (target && target !== agent.parentId) {
      // Moving a card onto another card means "change manager"; the position itself is not saved.
      setNodes(build());
      onMove(agent, team.agents.find((a) => a.id === target)!);
      return;
    }
    void saveLayout([{ agentId: node.id, x: node.position.x, y: node.position.y }]);
  };

  const layout = async () => {
    await saveLayout(autoLayout(team.agents, team.rootAgentId));
    await app.refreshTeam();
    window.setTimeout(() => void flow.fitView({ padding: 0.2 }), 50);
  };

  return (
    <div style={{ position: 'relative', height: '100%' }}>
      <ReactFlow nodes={nodes} edges={edges} nodeTypes={nodeTypes} onNodesChange={onNodesChange}
        onNodeDrag={onDrag} onNodeDragStop={onDragStop} onNodeClick={(_, n) => onSelect(n.id)}
        onMoveEnd={(_, v) => void call('ui.set', { key: `canvas.${team.id}`, value: JSON.stringify(v) }).catch(() => undefined)}
        nodesConnectable={false} elementsSelectable minZoom={0.1} maxZoom={2} onlyRenderVisibleElements proOptions={{ hideAttribution: true }}>
        <Background />
        <Controls />
        <MiniMap pannable zoomable />
      </ReactFlow>
      <div style={{ position: 'absolute', top: 8, left: 8 }} className="row">
        <button onClick={() => void layout()}>Автокомпоновка</button>
        <button onClick={() => void flow.fitView({ padding: 0.2 })}>Показать всё</button>
      </div>
      {menu && <CanvasMenu state={menu} team={team} onClose={() => setMenu(null)} onAddChild={onAddChild} />}
    </div>
  );
}

export function TeamCanvas(props: Props) {
  return <ReactFlowProvider><CanvasInner {...props} /></ReactFlowProvider>;
}
