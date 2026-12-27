import type { IPlatformContent } from './backend/models/content/IPlatformContent';
import type { IPlatformVideo } from './backend/models/content/IPlatformVideo';

// Same order as the options in GrayjaySettings.ShortsSettings.
export const ShortsLayout = { Separate: 0, Mixed: 1 };
export const ShortEnd = { Loop: 0, PlayNext: 1, Stop: 2 };

export const SHORTS_PAGE_LAYOUT = { minimumItemsPerRow: 2, maximumItemsPerRow: 6 };

export function isShort(item: IPlatformContent): boolean {
  return !!(item as IPlatformVideo).metadata?.isShort;
}
