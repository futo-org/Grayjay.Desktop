import { Component, Show, createEffect, createMemo, createSignal, onCleanup } from "solid-js";
import { DetailsBackend } from "../../../backend/DetailsBackend";
import { SeekThumbnailLoader, SeekThumbnailPreview } from "./SeekThumbnailLoader";
import styles from "./index.module.css";

const SeekThumbnailView: Component<{
    url?: string;
    formatTime: (positionMs: number) => string;
    positionMs?: number;
    left: number;
}> = (props) => {
    const loader = new SeekThumbnailLoader(position => DetailsBackend.getSeekThumbnail(props.url!, position));
    const [preview, setPreview] = createSignal<SeekThumbnailPreview>();
    const [loadedUrl, setLoadedUrl] = createSignal<string>();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let revision = 0;
    const scale = createMemo(() => {
        const frame = preview()?.frame;
        return frame ? Math.min(160 / frame.w, 90 / frame.h) : 1;
    });

    createEffect(() => {
        if (props.positionMs === undefined) {
            revision++;
            setPreview(undefined);
            clearTimeout(timer);
            timer = undefined;
            return;
        }
        if (timer !== undefined || !props.url) return;
        timer = setTimeout(async () => {
            timer = undefined;
            const position = props.positionMs;
            if (position === undefined) return;
            const request = ++revision;
            const result = await loader.getThumbnail(position);
            if (request === revision) setPreview(result);
        }, 60);
    });
    onCleanup(() => {
        revision++;
        clearTimeout(timer);
    });

    return <><Show when={preview()}>{thumbnail =>
        <div class={styles.preview} style={{
            left: `${props.left}px`,
            visibility: loadedUrl() === thumbnail().url ? "visible" : "hidden",
            width: `${thumbnail().frame ? thumbnail().frame!.w * scale() : 160}px`,
            height: `${thumbnail().frame ? thumbnail().frame!.h * scale() : 90}px`
        }}>
            <img src={thumbnail().url} alt="" onLoad={() => setLoadedUrl(thumbnail().url)}
                onError={() => setLoadedUrl(undefined)} style={thumbnail().frame ? {
                    position: "absolute",
                    left: `${-thumbnail().frame!.x * scale()}px`,
                    top: `${-thumbnail().frame!.y * scale()}px`,
                    transform: `scale(${scale()})`,
                    "transform-origin": "top left",
                    "max-width": "none"
                } : { width: "100%", height: "100%", "object-fit": "contain" }} />
        </div>
    }</Show>
    <Show when={props.positionMs !== undefined}>
        <div class={styles.time} style={{ left: `${props.left}px` }}>{props.formatTime(props.positionMs!)}</div>
    </Show></>;
};

export default SeekThumbnailView;
