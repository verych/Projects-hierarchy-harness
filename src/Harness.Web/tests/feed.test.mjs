import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';

// Run the actual TypeScript controller without another test dependency.
const source = await readFile(new URL('../src/state/FeedReader.ts', import.meta.url), 'utf8');
const { outputText } = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ES2022 } });
const { FeedReader } = await import(`data:text/javascript;base64,${Buffer.from(outputText).toString('base64')}`);
const event = sequence => ({ id: String(sequence), sequence });
const page = (numbers, maxSequence = numbers.at(-1) ?? 0) => ({ events: numbers.map(event), maxSequence });
const deferred = () => { let resolve; const promise = new Promise(r => { resolve = r; }); return { promise, resolve }; };

test('an initially empty feed recovers a missed first push', async () => {
  const calls = [];
  const feed = new FeedReader(async q => { calls.push(q); return calls.length === 1 ? page([]) : page([1]); }, () => {});
  await feed.refresh();
  await feed.refresh();
  assert.deepEqual(calls[1], { afterSequence: '0' });
  assert.deepEqual(feed.events.map(e => e.sequence), [1]);
});

test('push during catch-up does not skip the middle of a multi-page gap', async () => {
  const pending = deferred();
  const calls = [];
  const feed = new FeedReader(async q => {
    calls.push(q);
    if (calls.length === 1) return page([1]);
    if (calls.length === 2) return pending.promise;
    return page([202, 203]);
  }, () => {});
  await feed.refresh();
  const refresh = feed.refresh();
  await feed.refresh();
  pending.resolve(page(Array.from({ length: 200 }, (_, i) => i + 2), 203));
  await refresh;
  assert.deepEqual(calls[2], { afterSequence: '201' });
  assert.equal(feed.events.length, 203);
});

test('push during initial load is caught up after the snapshot', async () => {
  const pending = deferred();
  let calls = 0;
  const feed = new FeedReader(async () => ++calls === 1 ? pending.promise : page([2]), () => {});
  const initial = feed.refresh();
  await feed.refresh();
  pending.resolve(page([1]));
  await initial;
  assert.deepEqual(feed.events.map(e => e.sequence), [1, 2]);
});

test('old filter results cannot update a disposed feed', async () => {
  const pending = deferred();
  let updates = 0;
  const feed = new FeedReader(() => pending.promise, () => updates++);
  const refresh = feed.refresh();
  feed.dispose();
  pending.resolve(page([1]));
  await refresh;
  assert.equal(updates, 0);
});

test('evicted history can be reloaded and deduplication stays bounded', async () => {
  const feed = new FeedReader(async q => q.beforeSequence ? page([1, 2]) : q.afterSequence ? page([4, 5]) : page([1, 2, 3]), () => {}, 3);
  await feed.refresh();
  await feed.refresh();
  assert.equal(feed.hasOlder, true);
  assert.deepEqual(feed.events.map(e => e.sequence), [3, 4, 5]);
  await feed.loadOlder();
  assert.deepEqual(feed.events.map(e => e.sequence), [1, 2, 3]);
});

test('failed page does not advance the cursor and can be retried', async () => {
  let calls = 0;
  const feed = new FeedReader(async q => {
    if (++calls === 1) return page([1]);
    assert.equal(q.afterSequence, '1');
    if (calls === 2) throw new Error('disconnected');
    return page([2]);
  }, () => {});
  await feed.refresh();
  await assert.rejects(feed.refresh());
  await feed.refresh();
  assert.deepEqual(feed.events.map(e => e.sequence), [1, 2]);
});
