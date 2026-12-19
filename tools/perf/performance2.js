// Part 2 of the 09 §19 methodology on the review stand (100 agents, 56k+ events): tree search, first feed page,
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
  const result = {};

  // 1. Search in the tree of 100.
  button('Конструктор').click();
  await until(() => items().length >= 100);
  const input = document.querySelector('input[aria-label="Поиск сотрудника"]');
  const names = [...items()].map(e => e.querySelector('.grow > span')?.textContent).filter(Boolean);
  const search = [];
  for (let i = 0; i < 35; i++) {
    setValue(input, '', 'input');
    await until(() => items().length >= 100);
    const name = names[(i * 7 + 3) % names.length];
    const start = performance.now();
    setValue(input, name, 'input');
    await until(() => items().length > 0 && items().length < 100 && [...items()].some(e => e.textContent.includes(name)));
    if (i >= 5) search.push(performance.now() - start);
  }
  setValue(input, '', 'input');
  result.searchSamples = search.length; result.searchP95Ms = quantile(search);

  // 2. First page of the feed when the work view is opened.
  const first = [];
  for (let i = 0; i < 35; i++) {
    button('Конструктор').click();
    await until(() => !document.querySelector('.feed-row'));
    const start = performance.now();
    button('Работа').click();
    await until(() => document.querySelectorAll('.feed-row').length > 0);
    if (i >= 5) first.push(performance.now() - start);
  }
  result.firstPageSamples = first.length; result.firstPageP95Ms = quantile(first);
  try {
    await reviewCall('runtime.events', { teamId: team.id, detail: 'Diagnostic', limit: 1000 });
    result.pageOver200 = 'accepted';
  } catch (e) {
    result.pageOver200 = 'rejected';
  }
  result.pageOf200Got = (await reviewCall('runtime.events', { teamId: team.id, detail: 'Diagnostic', limit: 200 })).events.length;

  // 3. Scroll the whole history up to the oldest seeded event; DOM and heap must stay bounded.
  const container = document.querySelector('.feed-row').closest('div[tabindex="0"]');
  const heapStart = performance.memory ? performance.memory.usedJSHeapSize : null;
  let maxRows = 0, steps = 0, reached = false;
  const scrollStart = performance.now();
  while (performance.now() - scrollStart < 240000) {
    container.scrollTop = 0;
    container.dispatchEvent(new Event('scroll'));
    await delay(30);
    steps++;
    const rows = document.querySelectorAll('.feed-row');
    maxRows = Math.max(maxRows, rows.length);
    if ([...rows].some(r => r.textContent.includes('Review seed 00000'))) { reached = true; break; }
  }
  const heapEnd = performance.memory ? performance.memory.usedJSHeapSize : null;
  Object.assign(result, {
    scrollReachedOldest: reached, scrollSteps: steps, scrollMs: performance.now() - scrollStart, maxDomRows: maxRows,
    heapStartMb: heapStart && heapStart / 1048576, heapEndMb: heapEnd && heapEnd / 1048576,
    listItemsAfterScroll: Math.round(container.scrollHeight / 24),
  });

  return result;
})()
