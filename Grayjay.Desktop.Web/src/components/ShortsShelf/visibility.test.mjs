import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createResource, createRoot } from 'solid-js';
import { isShelfVisible } from './visibility.ts';

function createPager() {
  let finish;
  const [pager$, { refetch }] = createRoot(() => createResource(() => new Promise(resolve => finish = resolve)));
  const load = async (data) => {
    finish({ data });
    await new Promise(resolve => setTimeout(resolve));
  };
  return { pager$, refetch, load };
}

test('an empty shelf stays hidden while reloading', async () => {
  const { pager$, refetch, load } = createPager();
  assert.equal(isShelfVisible(pager$), true, 'first load shows placeholders');
  await load([]);
  assert.equal(isShelfVisible(pager$), false);

  refetch();
  assert.equal(pager$.loading, true);
  assert.equal(isShelfVisible(pager$), false, 'reloading');
  await load(['short']);
  assert.equal(isShelfVisible(pager$), true, 'Shorts were found');
});

test('a shelf with Shorts stays visible while reloading', async () => {
  const { pager$, refetch, load } = createPager();
  await load(['short']);

  refetch();
  assert.equal(pager$.loading, true);
  assert.equal(isShelfVisible(pager$), true, 'reloading');
  await load([]);
  assert.equal(isShelfVisible(pager$), false, 'no Shorts left');
});
