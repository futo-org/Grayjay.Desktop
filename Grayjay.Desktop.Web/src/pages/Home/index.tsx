import { createMemo, createRenderEffect, createResource, type Component, Show, onMount } from 'solid-js';

import styles from './index.module.css';
import { HomeBackend } from '../../backend/HomeBackend';
import ContentGrid from '../../components/containers/ContentGrid';
import NavigationBar from '../../components/topbars/NavigationBar';
import ScrollContainer from '../../components/containers/ScrollContainer';
import StateGlobal from '../../state/StateGlobal';
import { DateTime } from 'luxon';
import IconButton from '../../components/buttons/IconButton';

import iconRefresh from "../../assets/icons/icon_reload_temp.svg"
import iconHome from "../../assets/icons/icon_nav_home.svg"
import iconSources from "../../assets/icons/ic_circles.svg"
import { useNavigate } from '@solidjs/router';
import EmptyContentView from '../../components/EmptyContentView';
import { focusable } from '../../focusable'; void focusable;
import LiveChatWindow from '../../components/LiveChatWindow';
import UIOverlay from '../../state/UIOverlay';
import ShortsShelf from '../../components/ShortsShelf';
import { DerivedPager } from '../../backend/models/pagers/DerivedPager';
import { IPlatformContent } from '../../backend/models/content/IPlatformContent';
import { isShort, ShortsLayout } from '../../shorts';

const HomePage: Component = () => {
  const homePager = StateGlobal.home$;

  const nav = useNavigate();
  
  //createResource(async () => await HomeBackend.homePagerLazy());
  createRenderEffect(() => {
    const lastHomeMillis = Math.abs(StateGlobal.lastHomeTime$()?.diffNow().toMillis() ?? 0);
    if(lastHomeMillis > 2 * 60 * 1000)
      StateGlobal.reloadHome();
  });
  console.log("Home page with resource: ", homePager());
  console.log("Home page with resource state: ", homePager.state);
  
  const isMixed$ = createMemo(() => StateGlobal.settings$()?.object?.shorts?.homeLayout === ShortsLayout.Mixed);
  const gridPager$ = createMemo(() => {
    const pager = homePager();
    const isMixed = isMixed$();
    pager?.setFilter(item => isMixed || !isShort(item));
    return pager;
  });
  const shortsPager$ = createMemo(() => {
    const pager = homePager();
    return pager && !isMixed$() ? new DerivedPager<IPlatformContent>({
      sources: [pager],
      getItems: () => pager.data.filter(isShort),
      hasMore: () => pager.hasMore,
      loadMore: async () => pager.hasMore && await pager.nextPage()
    }) : undefined;
  });

  let scrollContainerRef: HTMLDivElement | undefined;
  return (
    <div class={styles.container}>
        <NavigationBar isRoot={true} childrenAfter={
          <IconButton
            icon={iconRefresh}
            variant="none"
            shape="circle"
            width="30px"
            height="30px"
            iconInset="0px"
            style={{ "margin-left": "24px" }}
            onClick={() => {
              StateGlobal.reloadHome();
            }}
            focusableOpts={{
              groupId: 'nav-bar',
              groupIndices: [1],
              groupType: 'horizontal',
              onPress: () => StateGlobal.reloadHome(),
            }}
          />
        } />
        <Show when={homePager.state == 'ready'}>
          <Show when={homePager() && homePager()!.data.length > 0}>
            <ScrollContainer ref={scrollContainerRef}>
              <Show when={shortsPager$()?.length$()}>
                <ShortsShelf pager={shortsPager$()} outerContainerRef={scrollContainerRef} />
              </Show>
              <ContentGrid pager={gridPager$()} outerContainerRef={scrollContainerRef} openChannelButton={true} />
            </ScrollContainer>
          </Show>
          <Show when={homePager() && homePager()!.data.length == 0}>
            <EmptyContentView icon={iconHome} title='No home results' description='Install, configure, or enable more sources' actions={[
              {
                icon: iconSources,
                title: "Go to Sources",
                action: ()=>nav("/web/sources")
              }
            ]} />
          </Show>
        </Show>
    </div>
  );
};

export default HomePage;
