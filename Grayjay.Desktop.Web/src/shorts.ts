import type { IPlatformContent } from './backend/models/content/IPlatformContent';
import type { IPlatformVideo } from './backend/models/content/IPlatformVideo';

// Same order as the options in GrayjaySettings.ShortsSettings.
export const ShortsLayout = { Separate: 0, Mixed: 1 };
export const ShortEnd = { Loop: 0, PlayNext: 1, Stop: 2 };

export const SHORTS_PAGE_LAYOUT = { minimumItemsPerRow: 2, maximumItemsPerRow: 6 };

export function isShort(item: IPlatformContent): boolean {
  return !!(item as IPlatformVideo).metadata?.isShort;
}

// Undefined for items without a date, like placeholders.
export function getTime(item: { dateTime?: any }): number | undefined {
  const value = item.dateTime;
  const time = isNaN(value) ? Date.parse(value) : Number(value) * 1000;
  return time > 0 ? time : undefined;
}

// Puts the Shorts between the videos by date. Both are newest first, and the order of the videos doesn't change.
// Shorts older than all videos are left out while there are more videos to load, because those can go before them.
export function mergeShorts<T extends { dateTime?: any }>(videos: T[], shorts: T[], hasMoreVideos: boolean): T[] {
  const result: T[] = [];
  let next = 0;
  for (const video of videos) {
    const time = getTime(video);
    while (time !== undefined && next < shorts.length && (getTime(shorts[next]) ?? 0) > time) {
      result.push(shorts[next++]);
    }
    result.push(video);
  }
  return hasMoreVideos ? result : result.concat(shorts.slice(next));
}

// If loading more Shorts can put some between the videos that are already there.
export function needsMoreShorts(videos: { dateTime?: any }[], shorts: { dateTime?: any }[]): boolean {
  const oldestVideo = videos.findLast(x => getTime(x) !== undefined);
  const oldestShort = shorts.at(-1);
  return !!oldestVideo && !!oldestShort && (getTime(oldestShort) ?? 0) > getTime(oldestVideo)!;
}
