import { Component, For, Show, createMemo } from 'solid-js';
import styles from './index.module.css';
import { ToastDescriptor } from '../OverlayRoot';
import StateGlobal from '../../state/StateGlobal';
import { proxyImage } from '../../utility';
import iconQueue from '../../assets/icons/icon_add_to_queue.svg';

export interface OverlayToastsProps {
};

const getToastDuration = (descriptor: ToastDescriptor) =>
    descriptor.durationMs ?? (descriptor.long ? 3000 : 1500);

const OverlayToasts: Component<OverlayToastsProps> = () => {
    const queueToasts$ = createMemo(() => StateGlobal.toasts$().filter(x => x.descriptor.variant === "queue-added" || x.descriptor.variant === "queue-exists"));
    const defaultToasts$ = createMemo(() => StateGlobal.toasts$().filter(x => x.descriptor.variant !== "queue-added" && x.descriptor.variant !== "queue-exists"));

    return (
      <>
        <div class={styles.defaultContainer}>
          <For each={defaultToasts$()}>{(item) =>
            <div class={styles.toast} classList={{[styles.expired]: !!item.expired$(), [styles.showing]: !item.expired$()}}>
              <div class={styles.toastTitle}>
                {item.descriptor.title}
              </div>
              <div class={styles.toastText}>
                {item.descriptor.text}
              </div>
            </div>
          }</For>
        </div>
        <div class={styles.queueContainer}>
          <For each={queueToasts$()}>{(item) =>
            <div
              class={styles.queueToast}
              classList={{
                [styles.expired]: !!item.expired$(),
                [styles.showing]: !item.expired$(),
                [styles.existing]: item.descriptor.variant === "queue-exists"
              }}
              onClick={() => StateGlobal.dismissToast(item.descriptor.id)}>
              <Show when={item.descriptor.thumbnailUrl} fallback={
                <div class={styles.queueThumbFallback}>
                  <img class={styles.queueIcon} src={iconQueue} alt="" />
                </div>
              }>
                <img class={styles.queueThumb} src={proxyImage(item.descriptor.thumbnailUrl)} alt="" />
              </Show>
              <div class={styles.queueBody}>
                <div class={styles.queueEyebrowRow}>
                  <img class={styles.queueIcon} src={iconQueue} alt="" />
                  <span>{item.descriptor.title ?? "Added to queue"}</span>
                </div>
                <div class={styles.queueTitle}>{item.descriptor.text}</div>
                <Show when={item.descriptor.meta}>
                  <div class={styles.queueMeta}>{item.descriptor.meta}</div>
                </Show>
              </div>
              <Show when={(item.descriptor.actions?.length ?? 0) > 0}>
                <div class={styles.queueActions}>
                  <For each={item.descriptor.actions}>{(action) =>
                    <button class={styles.queueActionButton} onClick={(ev) => {
                      ev.stopPropagation();
                      action.onClick();
                      StateGlobal.dismissToast(item.descriptor.id);
                    }}>{action.label}</button>
                  }</For>
                </div>
              </Show>
              <div class={styles.queueProgress} style={{"animation-duration": `${getToastDuration(item.descriptor)}ms`}} />
            </div>
          }</For>
        </div>
      </>
    );
};

export default OverlayToasts;
