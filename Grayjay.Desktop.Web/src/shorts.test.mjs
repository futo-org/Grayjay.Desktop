import assert from 'node:assert/strict';
import { test } from 'node:test';
import { getTime, mergeShorts, needsMoreShorts } from './shorts.ts';

const items = (...times) => times.map(dateTime => ({ dateTime }));
const times = (merged) => merged.map(x => x.dateTime);

test('Shorts go between the videos by date', () => {
  assert.deepEqual(times(mergeShorts(items(90, 50, 30), items(100, 60, 40), true)), [100, 90, 60, 50, 40, 30]);
});

test('Shorts older than the loaded videos wait until there are no more videos', () => {
  assert.deepEqual(times(mergeShorts(items(90), items(100, 60), true)), [100, 90]);
  assert.deepEqual(times(mergeShorts(items(90), items(100, 60), false)), [100, 90, 60]);
  assert.deepEqual(times(mergeShorts([], items(100, 60), false)), [100, 60]);
});

test('placeholders and out of order videos keep their place', () => {
  assert.deepEqual(times(mergeShorts(items(undefined, undefined), items(100), true)), [undefined, undefined]);
  assert.deepEqual(times(mergeShorts(items(50, undefined, 90, 20), items(60, 40), true)), [60, 50, undefined, 90, 40, 20]);
});

test('dates can be seconds or text', () => {
  assert.equal(getTime({ dateTime: 1766275200 }), Date.UTC(2025, 11, 21));
  assert.equal(getTime({ dateTime: '2025-12-21T00:00:00Z' }), Date.UTC(2025, 11, 21));
  for (const dateTime of [undefined, null, 0, '', '0001-01-01T00:00:00Z']) {
    assert.equal(getTime({ dateTime }), undefined, JSON.stringify(dateTime));
  }
});

test('Shorts are loaded as far back as the videos', () => {
  assert.equal(needsMoreShorts(items(90, 30), items(100, 60)), true);
  assert.equal(needsMoreShorts(items(90, 60), items(100, 30)), false);
  assert.equal(needsMoreShorts(items(undefined), items(100)), false);
  assert.equal(needsMoreShorts(items(90), []), false);
});
