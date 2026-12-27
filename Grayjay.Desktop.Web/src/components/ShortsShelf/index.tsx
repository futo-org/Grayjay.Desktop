import { Component } from 'solid-js';

import styles from './index.module.css';
import iconShorts from '../../assets/icons/icon_nav_shorts.svg';
import ContentGrid from '../containers/ContentGrid';
import { Pager } from '../../backend/models/pagers/Pager';
import { IPlatformContent } from '../../backend/models/content/IPlatformContent';
import { IPlatformVideo } from '../../backend/models/content/IPlatformVideo';

interface ShortsShelfProps {
  pager: Pager<IPlatformContent> | undefined;
  outerContainerRef: HTMLDivElement | undefined;
  // Opens the Short with the ones related to it when not set.
  onShortClick?: (short: IPlatformVideo) => void;
}

const SHELF_LAYOUT = { minimumItemsPerRow: 3, maximumItemsPerRow: 5, maximumRows: 1 };

const ShortsShelf: Component<ShortsShelfProps> = (props) => {
  return (
    <div class={styles.shelf}>
      <div class={styles.header}>
        <div class={styles.title}>
          <img src={iconShorts} alt="" />
          Shorts
        </div>
      </div>
      <ContentGrid pager={props.pager} outerContainerRef={props.outerContainerRef} openChannelButton={true} shortsLayout={SHELF_LAYOUT}
        onVideoClick={props.onShortClick} />
    </div>
  );
};

export default ShortsShelf;
