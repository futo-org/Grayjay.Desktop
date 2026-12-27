import { Component, Show } from 'solid-js';

import styles from './index.module.css';
import iconShorts from '../../assets/icons/icon_nav_shorts.svg';
import Button from '../buttons/Button';
import ContentGrid from '../containers/ContentGrid';
import { Pager } from '../../backend/models/pagers/Pager';
import { PlaceholderPager } from '../../backend/models/pagers/PlaceholderPager';
import { IPlatformContent } from '../../backend/models/content/IPlatformContent';
import { IPlatformVideo } from '../../backend/models/content/IPlatformVideo';

interface ShortsShelfProps {
  pager: Pager<IPlatformContent> | undefined;
  isLoading?: boolean;
  outerContainerRef: HTMLDivElement | undefined;
  onViewAll?: () => void;
  // Opens the Short with the ones related to it when not set.
  onShortClick?: (short: IPlatformVideo) => void;
}

const SHELF_LAYOUT = { minimumItemsPerRow: 3, maximumItemsPerRow: 5, maximumRows: 1 };

const ShortsShelf: Component<ShortsShelfProps> = (props) => {
  const placeholderPager = new PlaceholderPager(SHELF_LAYOUT.maximumItemsPerRow);
  void placeholderPager.load();

  return (
    <div class={styles.shelf}>
      <div class={styles.header}>
        <div class={styles.title}>
          <img src={iconShorts} alt="" />
          Shorts
        </div>
        <Show when={props.onViewAll}>
          <Button text="View all" small={true} style={{ "padding-top": "10px", "padding-bottom": "10px" }} onClick={() => props.onViewAll?.()} focusableOpts={{
            onPress: () => props.onViewAll?.(),
            groupEscapeTo: {
              left: ['sidebar'],
              up: ['filters']
            },
            groupId: 'shorts-shelf',
            groupType: 'horizontal',
            groupIndices: [0]
          }} />
        </Show>
      </div>
      <Show when={!props.isLoading} fallback={
        <ContentGrid pager={placeholderPager} outerContainerRef={props.outerContainerRef} shortsLayout={SHELF_LAYOUT} />
      }>
        <ContentGrid pager={props.pager} outerContainerRef={props.outerContainerRef} openChannelButton={true} shortsLayout={SHELF_LAYOUT}
          onVideoClick={props.onShortClick} />
      </Show>
    </div>
  );
};

export default ShortsShelf;
