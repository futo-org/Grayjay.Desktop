import type { Resource } from 'solid-js';

// Only the first load shows placeholders for an unknown result. A reload keeps an empty shelf hidden until there are Shorts.
export function isShelfVisible(pager$: Resource<{ data: unknown[] } | undefined>): boolean {
  return pager$.state === 'pending' || !!pager$.latest?.data.length;
}
