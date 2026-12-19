// Creates the team "review-deep": a chain of 300 employees below the root (for performance3.js). Run with probe.py.
(async () => {
  const deep = await reviewCall('teams.create', { name: 'review-deep' });
  let parent = (await reviewCall('teams.get', { teamId: deep.id })).agents[0].id;
  const start = performance.now();
  for (let i = 1; i <= 300; i++)
    parent = (await reviewCall('agents.add', { parentId: parent, name: `deep-${i}`, role: 'level ' + i })).id;
  return { teamId: deep.id, createMs: performance.now() - start };
})()
