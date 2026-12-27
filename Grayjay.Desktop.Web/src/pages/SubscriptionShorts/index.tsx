import { Show, type Component } from 'solid-js';
import { useSearchParams } from '@solidjs/router';

import styles from './index.module.css';
import iconRefresh from '../../assets/icons/icon_reload_temp.svg';
import iconShorts from '../../assets/icons/icon_nav_shorts.svg';
import { SubscriptionsBackend } from '../../backend/SubscriptionsBackend';
import { PlaceholderPager } from '../../backend/models/pagers/PlaceholderPager';
import EmptyContentView from '../../components/EmptyContentView';
import IconButton from '../../components/buttons/IconButton';
import ContentGrid from '../../components/containers/ContentGrid';
import ScrollContainer from '../../components/containers/ScrollContainer';
import NavigationBar from '../../components/topbars/NavigationBar';
import { useVideo } from '../../contexts/VideoProvider';
import { SHORTS_PAGE_LAYOUT } from '../../shorts';
import { createResourceDefault } from '../../utility';

const SubscriptionShortsPage: Component = () => {
  const video = useVideo();
  const [params] = useSearchParams<{ group?: string, channel?: string }>();

  let doUpdate = false;
  const [pager$, pagerResource] = createResourceDefault(() => ({ group: params.group, channel: params.channel }), async (source) => {
    const shouldUpdate = doUpdate;
    doUpdate = false;
    return await SubscriptionsBackend.subscriptionShortsPager(source.group, source.channel, shouldUpdate);
  });
  function reload() {
    doUpdate = true;
    pagerResource.refetch();
  }

  const placeholderPager = new PlaceholderPager(18);
  void placeholderPager.load();

  let scrollContainerRef: HTMLDivElement | undefined;

  return (
    <div class={styles.container}>
      <NavigationBar childrenAfter={
        <IconButton
          icon={iconRefresh}
          variant="none"
          shape="circle"
          width="30px"
          height="30px"
          iconInset="0px"
          style={{ "margin-left": "24px" }}
          onClick={reload}
          focusableOpts={{
            onPress: reload,
            groupId: 'nav-bar',
            groupIndices: [1],
            groupType: 'horizontal',
          }}
        />
      } />
      <ScrollContainer ref={scrollContainerRef}>
        <div class={styles.title}>Shorts</div>
        <Show when={!pager$.loading} fallback={
          <ContentGrid pager={placeholderPager} outerContainerRef={scrollContainerRef} shortsLayout={SHORTS_PAGE_LAYOUT} />
        }>
          <Show when={pager$()?.data.length} fallback={
            <EmptyContentView icon={iconShorts} title="No Shorts available" description="Your subscriptions have no Shorts, or their sources don't support them here." actions={[]} />
          }>
            <ContentGrid pager={pager$()} outerContainerRef={scrollContainerRef} openChannelButton={true} shortsLayout={SHORTS_PAGE_LAYOUT}
              onVideoClick={(short) => video?.actions.openShorts(pager$()!, short)} />
          </Show>
        </Show>
      </ScrollContainer>
    </div>
  );
};

export default SubscriptionShortsPage;
