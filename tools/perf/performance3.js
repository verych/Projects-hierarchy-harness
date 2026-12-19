// Part 3 (deep tree, after a page reload) of the 09 §19 methodology on the review stand (100 agents, 56k+ events): tree search, first feed page,
// page size, scrolling the whole history with DOM/heap bounds, and a deep tree. Run with probe.py.
(async () => {
  const delay = ms => new Promise(r => setTimeout(r, ms));
  const frame = () => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
  const until = async (check, timeout = 10000) => { const end = performance.now() + timeout; while (!check()) { if (performance.now() > end) throw new Error('UI timeout'); await delay(5); } await frame(); };
  const button = label => [...document.querySelectorAll('button')].find(b => b.textContent === label);
  const quantile = s => [...s].sort((a, b) => a - b)[Math.ceil(s.length * .95) - 1];
  const items = () => document.querySelectorAll('[role=treeitem]');
  const setValue = (el, v, event) => { Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), 'value').set.call(el, v); el.dispatchEvent(new Event(event, { bubbles: true })); };
  const teams = await reviewCall('teams.list');
  const team = teams[0];
  const deep = teams.find(t => t.name === 'review-deep');
  const result = {};
  const select = document.querySelector('select[aria-label="Команда"]');
  const openStart = performance.now();
  setValue(select, deep.id, 'change');
  button('Конструктор').click();
  await until(() => items().length >= 301, 30000);
  result.deepTreeItems = items().length; result.deepOpenMs = performance.now() - openStart;
  const deepInput = document.querySelector('input[aria-label="Поиск сотрудника"]');
  const deepSearchStart = performance.now();
  setValue(deepInput, 'deep-300', 'input');
  await until(() => [...items()].some(e => e.textContent.includes('deep-300')));
  result.deepSearchMs = performance.now() - deepSearchStart;
  const node = [...items()].find(e => e.textContent.includes('deep-300'));
  const selectStart = performance.now();
  node.click();
  await until(() => [...document.querySelectorAll('input.field')].some(e => e.value === 'deep-300'));
  result.deepSelectMs = performance.now() - selectStart;
  setValue(deepInput, '', 'input');
  setValue(select, team.id, 'change');
  return result;
})()
