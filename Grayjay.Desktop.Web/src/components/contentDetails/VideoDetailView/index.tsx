import { Accessor, Component, For, Match, Show, Switch, batch, catchError, createEffect, createMemo, createResource, createSignal, on, onCleanup, onMount, untrack } from "solid-js";
import styles from './index.module.css';

import ic_minimize from '../../../assets/icons/icon24_chevron_down.svg';
import add from '../../../assets/icons/icon24_add.svg';
import ic_sync from '../../../assets/icons/ic_sync.svg';
import ic_volume from '../../../assets/icons/ic_volume.svg';
import ic_mute from '../../../assets/icons/ic_mute.svg';
import ic_fullscreen from '../../../assets/icons/icon_32_fullscreen.svg';
import ic_cast from '../../../assets/icons/icon_32_cast.svg';
import error from '../../../assets/icons/icon_error.svg';
import iconDownload from '../../../assets/icons/icon24_download.svg';
import iconComment from '../../../assets/icons/icon24_comment.svg';
import iconLink from '../../../assets/icons/icon_link.svg';
import iconCreator from '../../../assets/icons/icon_nav_creators.svg';
import share from '../../../assets/icons/icon24_Share.svg';
import ic_chevron_down from '../../../assets/icons/icon_chrevron_down.svg';
import ic_close from '../../../assets/icons/icon24_close.svg';
import store from '../../../assets/icons/icon24_store.svg';
import more from '../../../assets/icons/icon_button_more.svg';
import donate from '../../../assets/icons/icon24_donate.svg';
import VideoPlayerView, { PlaybackErrorKind, VideoPlayerViewHandle } from "../../player/VideoPlayerView";
import { VideoMode, VideoState, useVideo } from "../../../contexts/VideoProvider";
import ScrollContainer from "../../containers/ScrollContainer";
import VirtualFlexibleArrayList from "../../containers/VirtualFlexibleArrayList";
import StickyShrinkOnScrollContainer from "../../containers/StickyShrinkOnScrollContainer";
import PillButton from "../../buttons/PillButton";
import IconButton from "../../buttons/IconButton";
import CustomButton from "../../buttons/CustomButton";
import CommentView from "../../CommentView";
import { createResourceDefault, getBestThumbnail, preventDragDrop, proxyImage, sanitzeHtml, toHumanNowDiffString, toHumanNowDiffStringMinDay, toHumanNumber, formatAudioSourceName, getDefaultPlaybackSpeed, formatDuration, getPrimaryAudioLanguage, getPreferOriginalAudio } from "../../../utility";
import { DetailsBackend } from "../../../backend/DetailsBackend";
import { IPlatformVideoDetails } from "../../../backend/models/contentDetails/IPlatformVideoDetails";
import { useNavigate, useSearchParams } from "@solidjs/router";
import SubscribeButton from "../../buttons/SubscribeButton";
import SettingsMenu, { Menu, MenuItem, IMenuItemGroup, IMenuItemOption, MenuItemButton, IMenuFilter } from "../../menus/Overlays/SettingsMenu";
import ExceptionModel from "../../../backend/exceptions/ExceptionModel";
import UIOverlay from "../../../state/UIOverlay";
import Loader from "../../basics/loaders/Loader";
import Anchor, { AnchorStyle } from "../../../utility/Anchor";
import DragArea from "../../basics/DragArea";
import ResizeHandle from "../../basics/ResizeHandle";
import { IVideoLocal } from "../../../backend/models/downloads/IVideoLocal";
import { DateTime, Duration } from "luxon";
import { decode } from "html-entities";
import NavigationBar from "../../topbars/NavigationBar";
import PlaybackQueue from "../../PlaybackQueue";
import { WatchLaterBackend } from "../../../backend/WatchLaterBackend";
import { Event0 } from "../../../utility/Event";
import ToggleButtonGroup from "../../ToggleButtonGroup";
import { Pager } from "../../../backend/models/pagers/Pager";
import { RefItem } from "../../../backend/models/RefItem";
import { ISerializedComment } from "../../../backend/models/comments/ISerializedComment";
import icon_back from '../../../assets/icons/icon24_back.svg';
import icon_close from '../../../assets/icons/icon24_close.svg';
import pinned_fill from '../../../assets/icons/pinned-fill.svg';
import pinned from '../../../assets/icons/pinned.svg';
import loop_inactive from '../../../assets/icons/icon_loop_inactive.svg';
import loop_active from '../../../assets/icons/icon_loop_active.svg';
import ic_play_next from '../../../assets/icons/icon_play_next.svg';
import { RatingTypes } from "../../../backend/models/IRating";
import RatingView from "../../RatingView";
import SearchBar from "../../topbars/SearchBar";
import { ContentType } from "../../../backend/models/ContentType";
import DOMPurify from 'dompurify';
import { LocalBackend } from "../../../backend/LocalBackend";
import { ILiveChatWindowDescriptor } from "../../../backend/models/comments/ILiveChatWindowDescriptor";
import LiveChatRemoteWindow from "../../LiveChatRemoteWindow";
import { HistoryBackend } from "../../../backend/HistoryBackend";
import StateGlobal from "../../../state/StateGlobal";
import { SettingsBackend } from "../../../backend/SettingsBackend";
import { ShortEnd } from "../../../shorts";
import StateSync from "../../../state/StateSync";
import { SyncDevice } from "../../../backend/models/sync/SyncDevice";
import { SyncBackend } from "../../../backend/SyncBackend";
import FlexibleArrayList from "../../containers/FlexibleArrayList";
import { IPlatformContent } from "../../../backend/models/content/IPlatformContent";
import VideoThumbnailView from "../../content/VideoThumbnailView";
import { IPlatformVideo } from "../../../backend/models/content/IPlatformVideo";
import HorizontalScrollContainer from "../../containers/HorizontalScrollContainer";
import HorizontalFlexibleArrayList from "../../containers/HorizontalFlexibleArrayList";
import SideBar from "../../menus/SideBar";
import LiveChatWindow from "../../LiveChatWindow";
import { focusScope } from '../../../focusScope'; void focusScope;
import { focusable } from '../../../focusable'; void focusable;
import LiveChatState, { LiveRaidEvent } from "../../../state/StateLiveChat"
import { useFocus } from "../../../FocusProvider";
import ControllerOverlay from "../../ControllerOverlay";
import { useCasting } from "../../../contexts/Casting";
import { SearchBackend } from "../../../backend/SearchBackend";
import history from '../../../assets/icons/icon_nav_history.svg';
import { UmpFormatInfo } from "../../player/UmpPlayer/UmpPlayer";
import { DashAudioTrack, DashTrackSelection, DashVideoRepresentation, formatAudioTrackName, primarySubtag } from "../../player/VideoPlayerView/dashTracks";
import { CastingBackend } from "../../../backend/CastingBackend";

const SCOPE_ID = "video-detail-view";

export interface SourceSelected {
    url: string;
    video: number;
    videoIsLocal: boolean;
    audio: number;
    audioIsLocal: boolean;
    subtitle: number;
    subtitleIsLocal: boolean;
    videoSourceUrl?: string;
    thumbnailUrl: string;
    isLive: boolean;
    shouldResume?: boolean;
    playWhenReady?: boolean;
    time?: Duration;
}

export interface VideoDetailsProps {
};

const VideoDetailView: Component<VideoDetailsProps> = (props) => {
    let scrollContainerRef: HTMLDivElement | undefined;
    let horizontalScrollRecommendContainerRef: HTMLDivElement | undefined;
    let descriptionContainerRef: HTMLDivElement | undefined;
    let containerRef: HTMLDivElement | undefined;
    let videoContainer: HTMLDivElement | undefined;
    let videoPlayer: HTMLDivElement | undefined;
    let isScrubbing = false;
    let position: Duration | undefined = undefined;
    let errorCounter: number = 0;
    let licenseConflictReloaded = false;
    let attestationReloaded = false;
    let freshClientForUrl: string | undefined;
    let preserveUmpSelection = false;
    const video = useVideo();
    const focus = useFocus()!;
    const casting = useCasting()!;

    const exitFullscreen = () => {
        if (video?.state() === VideoState.Fullscreen)
            video?.actions?.setState(VideoState.Maximized);
    };

    const [videoLocal$, setVideoLocal] = createSignal<IVideoLocal | undefined>();
    const currentVideo$ = createMemo(() => {
        const queue = video?.queue();
        const index = video?.index();
        if (!queue || index === undefined) {
            return undefined;
        }

        if (index < 0 || index >= queue.length) {
            return undefined;
        }

        return queue[index];
    });
    const currentVideoUrl$ = createMemo(() => {
        return currentVideo$()?.backendUrl ?? currentVideo$()?.url;
    });
    const requestedUrls = new WeakMap<IPlatformVideoDetails, string>();
    const [videoLoaded$, videoLoadedResource] = createResourceDefault(() => currentVideoUrl$(), async (url) => {
        if (!url || !url.length) {
            console.info("set video", {url});
            return undefined;
        }

        const freshClient = freshClientForUrl === url;
        if (freshClient) freshClientForUrl = undefined;
        const preloaded = freshClient ? undefined : video?.actions.takePreloadedVideoLoad(url);
        try {
            return await UIOverlay.catchDialogExceptions(async ()=>{
                const result = preloaded ?? await DetailsBackend.videoLoad(url, undefined, freshClient, !!video?.shorts());
                if (result.superseded) {
                    // A newer load or a close owns the view now.
                    return undefined;
                }
                setVideoLocal(result?.local);
                if (result?.video) requestedUrls.set(result.video, url);
                console.info("set video", { url, video: result?.video, local: result?.local });
                return result?.video;
            }, ()=>{
                video?.actions?.closeVideo();
            }, ()=>{
                videoLoadedResource.refetch();
            });
        }
        catch (error: any) {
            throw error;
        }
    });

    createEffect(on(() => video?.reopenCount(), () => {
        if (!untrack(() => video?.startTime())) {
            // Source URLs can change on reload (UMP), so resume like reloadMedia does.
            video?.actions.setStartTime(position);
        }
        videoLoadedResource.refetch();
    }, { defer: true }));

    const [shortsCommentsVisible$, setShortsCommentsVisible] = createSignal(false);
    const [commentsPager$] = createResource<Pager<RefItem<ISerializedComment>>>(() => video?.shorts() && !shortsCommentsVisible$() ? undefined : videoLoaded$(), async (videoLoaded: any) => (!videoLoaded) ? undefined : await DetailsBackend.commentsPager());
    const [videoChapters$, videoChaptersResource] = createResourceDefault(()=> videoLoaded$()?.url, async (url)=>{
        const result = (!url) ? undefined : (await DetailsBackend.getVideoChapters(url));
        console.log("Video chapters:", result);
        return result;
    });
    const liveChatWindowEnabled$ = createMemo(() => StateGlobal.settings$()?.object?.playback?.useLiveChatWindow as boolean | undefined);
    const [liveChatWindow$] = createResource<ILiveChatWindowDescriptor | undefined>(() => liveChatWindowEnabled$() === true ? videoLoaded$() : undefined, async (video: any) => {
        if (!video?.isLive) return undefined;
        try {
            return await DetailsBackend.liveChatWindow();
        } catch {
            return undefined;
        }
    });
    const [recomPager$] = createResource<Pager<IPlatformContent>>(() => video?.shorts() ? undefined : videoLoaded$(), async (videoLoaded: any) => {
        if(!videoLoaded)
            return undefined;
        const result =  await DetailsBackend.recommendationsPager(videoLoaded.url);
        console.log("Recommendation Results:", result);
        return result;
    });


    const [videoSource$, setVideoSource] = createSignal<SourceSelected>();
    const [fallbackSources$, setFallbackSources] = createSignal<IPlatformVideoDetails["video"]>();
    createEffect(on(videoLoaded$, () => setFallbackSources(undefined)));
    const [videoQuality$, setVideoQuality] = createSignal<number>(-1);
    const [playerQuality$, setPlayerQuality] = createSignal<number>(-1);
    const [umpVideoFormats$, setUmpVideoFormats] = createSignal<UmpFormatInfo[]>([]);
    const [umpAudioFormats$, setUmpAudioFormats] = createSignal<UmpFormatInfo[]>([]);
    const [umpVideoKey$, setUmpVideoKey] = createSignal<string>();
    const [umpAudioKey$, setUmpAudioKey] = createSignal<string>();
    const [umpActiveVideo$, setUmpActiveVideo] = createSignal<UmpFormatInfo>();
    const [umpActiveAudio$, setUmpActiveAudio] = createSignal<UmpFormatInfo>();
    const isCastingUmp$ = createMemo(() => !!casting.activeDevice.device() && !videoSource$()?.videoIsLocal
        && videoSources$()[videoSource$()?.video ?? -1]?.container == "application/vnd.yt-ump");
    const [umpCastQualities$, { refetch: refetchUmpCastQualities }] = createResource(isCastingUmp$, async (isCasting) => {
        if (!isCasting) return undefined;
        try {
            return await CastingBackend.umpCastQualities();
        } catch {
            return undefined;
        }
    });
    const selectUmpCastQuality = async (height: number) => {
        try {
            await CastingBackend.setUmpCastQuality(height);
        } catch (e) {
            console.error("Failed to change cast quality", e);
        }
        refetchUmpCastQualities();
    };
    // The tracks and selection the player resolved for the current Period, kept apart from the user's choices below.
    const [dashTracks$, setDashTracks] = createSignal<DashTrackSelection>({ representations: [], audioTracks: [] });
    const [dashVideoRepresentationId$, setDashVideoRepresentationId] = createSignal<string>();
    const [dashAudioTrackKey$, setDashAudioTrackKey] = createSignal<string>();
    const [dashActiveRepresentationId$, setDashActiveRepresentationId] = createSignal<string>();
    const [preferredAudioLanguage$, setPreferredAudioLanguage] = createSignal<string | null>(null);
    const [preferOriginalAudio$, setPreferOriginalAudio] = createSignal<boolean>(true);
    const isCasting$ = createMemo(() => !!casting.activeDevice.device());
    const formatDashRepresentationName = (representation?: DashVideoRepresentation) => {
        if (!representation) {
            return "";
        }
        const sharesHeight = dashTracks$().representations.filter(x => x.height == representation.height).length > 1;
        return sharesHeight ? `${representation.height}p ${Math.round(representation.bandwidth / 1000)} kbps` : `${representation.height}p`;
    };
    const formatDashAudioTrackName = (track?: DashAudioTrack) => track ? formatAudioTrackName(track) : "";
    const isPreferredAudioLanguage = (language: string) => primarySubtag(language) == primarySubtag(preferredAudioLanguage$() ?? navigator.language);
    // A memo, so a subtitle or audio change that keeps the same video source does not clear the track menus.
    const videoSourceKey$ = createMemo(() => `${videoSource$()?.url}|${videoSource$()?.video}|${videoSource$()?.videoIsLocal}`);
    createEffect(on(videoSourceKey$, () => {
        setUmpVideoFormats([]);
        setUmpAudioFormats([]);
        if (!preserveUmpSelection) {
            setUmpVideoKey(undefined);
            setUmpAudioKey(undefined);
        } else if (videoSource$()?.url) preserveUmpSelection = false;
        setUmpActiveVideo(undefined);
        setUmpActiveAudio(undefined);
        setDashTracks({ representations: [], audioTracks: [] });
        setDashVideoRepresentationId(undefined);
        setDashAudioTrackKey(undefined);
        setDashActiveRepresentationId(undefined);
    }, { defer: true }));

    // Read for every opened video, so a changed Primary Language applies without remounting this view.
    createEffect(on(currentVideoUrl$, async () => {
        try {
            const [primaryAudioLanguage, preferOriginalAudio] = await Promise.all([getPrimaryAudioLanguage(), getPreferOriginalAudio()]);
            batch(() => {
                setPreferredAudioLanguage(primaryAudioLanguage);
                setPreferOriginalAudio(preferOriginalAudio);
            });
        } catch (e) {
            console.warn("Failed to read the audio language settings", e);
        }
    }));

    createEffect(on(currentVideoUrl$, (url) => {
        console.info("Reset error counter because video source changed", { url, errorCounter });
        errorCounter = 0;
        licenseConflictReloaded = false;
        attestationReloaded = false;
        freshClientForUrl = undefined;
        preserveUmpSelection = false;
        setUmpVideoKey(undefined);
        setUmpAudioKey(undefined);
        // A reload resumes at this position, so it must not carry over from the previous video.
        position = undefined;
    }));

    const [videoSourceQualities$] = createResource<any | undefined>(()=> videoSource$()?.video && !videoSource$()?.videoIsLocal, async () => {
        if((videoSource$()?.video ?? -1) < 0 && videoSource$()?.video != -999) {
            setVideoQuality(-1);
            return undefined;
        }
        else {
            var result = await DetailsBackend.sourceVideoQualities(videoSource$()?.video ?? 0);
            setVideoQuality(-1);
            return result;
        }
    });

    const COMMENT_SECTION_POLYCENTRIC = 0;
    const COMMENT_SECTION_PLATFORM = 1;
    const [activeCommentSection$, setActiveCommentSection] = createSignal(COMMENT_SECTION_PLATFORM);

    const localVideoSources$ = createMemo(() => {
        return videoLocal$()?.videoSources as any[] ?? [];
    });
    const localAudioSources$ = createMemo(() => {
        return videoLocal$()?.audioSources as any[] ?? [];
    });
    const localSubtitleSources$ = createMemo(() => {
        return videoLocal$()?.subtitleSources as any[] ?? [];
    });
    const videoSources$ = createMemo(() => {
        return (fallbackSources$() ?? videoLoaded$()?.video)?.videoSources as any[] ?? [];
    });
    const audioSources$ = createMemo(() => {
        return (fallbackSources$() ?? videoLoaded$()?.video)?.audioSources as any[] ?? [];
    });
    const SUBTITLE_LANGUAGE_KEY = "subtitleLanguage";
    const getPreferredSubtitleLanguage = (): string | undefined => {
        try {
            return localStorage.getItem(SUBTITLE_LANGUAGE_KEY) || undefined;
        } catch {
            return undefined;
        }
    };
    const setPreferredSubtitleLanguage = (language?: string) => {
        if (!language)
            return;
        try {
            localStorage.setItem(SUBTITLE_LANGUAGE_KEY, language);
        } catch { }
    };
    const selectBestSubtitleIndex = (sources: any[], preferredLanguage?: string): number => {
        const normalize = (tag: string) => tag.trim().replace(/_/g, "-").toLowerCase();
        const primary = (tag: string) => tag.split("-")[0];
        const hasRegion = (tag: string) => tag.split("-").slice(1).some(x => /^([a-z]{2}|\d{3})$/.test(x));
        const bestFor = (language: string) => {
            const pref = normalize(language);
            const prefPrimary = primary(pref);
            let best = -1;
            let bestKey: [number, number, string] | undefined;
            sources.forEach((source, index) => {
                if (!source?.language)
                    return;
                const tag = normalize(source.language);
                const score = tag === pref ? 0 : primary(tag) === prefPrimary ? (hasRegion(tag) ? 2 : 1) : 3;
                if (score >= 3)
                    return;
                const key: [number, number, string] = [score, (source.name ?? "").length, tag];
                if (!bestKey || key[0] < bestKey[0] || (key[0] === bestKey[0] && (key[1] < bestKey[1] || (key[1] === bestKey[1] && key[2] < bestKey[2])))) {
                    bestKey = key;
                    best = index;
                }
            });
            return best;
        };
        for (const language of [preferredLanguage, navigator.language, "en"]) {
            if (!language)
                continue;
            const index = bestFor(language);
            if (index >= 0)
                return index;
        }
        return sources.length > 0 ? 0 : -1;
    };

    const subtitleSources$ = createMemo(() => {
        const subs = videoLoaded$()?.subtitles;
        console.info("subtitle sources", subs);
        return subs as any[] ?? [];
    });
    const [fullDescriptionVisible$, setFullDescriptionVisible] = createSignal<boolean>(false);
    const [repliesVisible$, setRepliesVisible] = createSignal<boolean>(false);
    const [repliesPager$, setRepliesPager] = createSignal<Pager<RefItem<ISerializedComment>>>();
    const [repliesParents$, setRepliesParents] = createSignal<ISerializedComment[]>();
    const hideReplies = () => {
        batch(() => {
            setRepliesVisible(false);
            setRepliesPager(undefined);
            setRepliesParents(undefined);
        })
    };
    createEffect(on(currentVideoUrl$, hideReplies, { defer: true }));
    createEffect(on(() => video?.shorts(), () => setShortsCommentsVisible(false), { defer: true }));

    const showReplies = async (parent: RefItem<ISerializedComment> | undefined) => {
        if (!parent) {
            return;
        }
        if (parent.object.replyCount <= 0) {
            return;
        }
        console.log("show replies for", parent);

        batch(() => {
            setRepliesParents([ parent.object ]);
            setRepliesVisible(true);
        });

        setRepliesPager(await DetailsBackend.repliesPager(parent.refID ?? ""));
    };

    let repliesOverlayScrollContainerRef: HTMLDivElement | undefined;
    let shortsCommentsScrollContainerRef: HTMLDivElement | undefined;

    const previousVideoIndex = () => {
        const index = video?.index();
        const queue = video?.queue();
        const repeat = video?.repeat() && !video?.shorts();

        console.info("previous video index", { currentIndex: index, queue, repeat });

        if (index === undefined || !queue || queue.length === 0) {
            return undefined;
        }

        if (index - 1 < 0) {
            if (repeat) {
                return queue.length - 1;
            } else {
                return undefined;
            }
        } else {
            return index - 1;
        }
    };

    const nextVideoIndex = () => {
        const index = video?.index();
        const queue = video?.queue();
        const repeat = video?.repeat() && !video?.shorts();

        console.info("next video index", {currentIndex: index, queue, repeat});

        if (index === undefined || !queue || queue.length === 0) {
            return undefined;
        }

        if (index + 1 >= queue.length) {
            if (repeat) {
                return 0;
            } else {
                return undefined;
            }
        } else {
            return index + 1;
        }
    };

    const navigateShorts = (direction: 1 | -1) => {
        if (repliesVisible$()) {
            return;
        }

        const index = direction > 0 ? nextVideoIndex() : previousVideoIndex();
        if (index !== undefined) {
            video?.actions.setIndex(index);
        }
    };

    const shortEnd$ = () => StateGlobal.settings$()?.object?.shorts?.whenShortEnds ?? ShortEnd.Loop;
    const shortEndText$ = () => "When a Short Ends: " + ["Loop", "Play next", "Stop"][shortEnd$()];
    const shortEndIcon$ = () => [loop_active, ic_play_next, loop_inactive][shortEnd$()];
    const changeShortEnd = () => {
        const settings = StateGlobal.settings$()?.object;
        if (settings?.shorts) {
            settings.shorts.whenShortEnds = (shortEnd$() + 1) % 3;
            void SettingsBackend.settingsSave(settings);
        }
    };

    let shortsSlidesRef: HTMLDivElement | undefined;
    let shortsPoster: HTMLImageElement | undefined;
    // There is one player, so the old Short slides out as a still while the thumbnail of the new one slides in.
    createEffect(on(currentVideoUrl$, (url, _, previousIndex?: number) => {
        const index = untrack(() => video?.shorts() ? video.index() : undefined);
        if (!shortsSlidesRef || !url || index === undefined) {
            shortsSlidesRef?.replaceChildren();
            return undefined;
        }

        let outgoing: HTMLElement | undefined;
        const videoElement = shortsSlidesRef.parentElement?.querySelector("video");
        if (previousIndex !== undefined) {
            if (shortsPoster?.isConnected) {
                outgoing = shortsPoster;
            } else if (videoElement?.videoWidth) {
                const still = document.createElement("canvas");
                still.width = videoElement.videoWidth;
                still.height = videoElement.videoHeight;
                still.getContext("2d")?.drawImage(videoElement, 0, 0);
                outgoing = still;
            }
        }

        shortsPoster = document.createElement("img");
        shortsPoster.referrerPolicy = "no-referrer";
        const thumbnailUrl = getBestThumbnail(untrack(currentVideo$)?.thumbnails)?.url;
        if (thumbnailUrl) {
            shortsPoster.src = thumbnailUrl;
        }
        shortsSlidesRef.replaceChildren(...(outgoing ? [outgoing] : []), shortsPoster);

        if (previousIndex !== undefined && previousIndex !== index) {
            const from = index > previousIndex ? "100%" : "-100%";
            const to = index > previousIndex ? "-100%" : "100%";
            const timing: KeyframeAnimationOptions = { duration: 350, easing: "cubic-bezier(0.2, 0, 0, 1)", fill: "both" };
            outgoing?.animate({ translate: ["0 0", `0 ${to}`] }, timing);
            shortsPoster.animate({ translate: [`0 ${from}`, "0 0"] }, timing);
        }
        return index;
    }));
    const hideShortsPoster = async () => {
        const poster = shortsPoster;
        if (!poster?.isConnected || !videoLoadedIsValid$()) {
            return;
        }
        await Promise.allSettled(poster.getAnimations().map(animation => animation.finished));
        if (poster === shortsPoster) {
            shortsSlidesRef?.replaceChildren();
        }
    };

    let lastShortsWheel = 0;
    const handleShortsWheel = (ev: WheelEvent) => {
        if (!isShortsView$() || showSettings$()) {
            return;
        }

        ev.preventDefault();
        ev.stopPropagation();
        // One scroll changes one Short, however long it is. The pause covers moving the finger back up the wheel.
        const isNewGesture = ev.timeStamp - lastShortsWheel > 400;
        lastShortsWheel = ev.timeStamp;
        if (ev.deltaY !== 0 && isNewGesture) {
            navigateShorts(ev.deltaY > 0 ? 1 : -1);
        }
    };

    const handleEnded = async () => {
        const currentIndex = video?.index();
        if (currentIndex === undefined) {
            return;
        }

        if (video?.shorts()) {
            if (shortEnd$() === ShortEnd.Loop) {
                eventRestart.invoke();
            } else if (shortEnd$() === ShortEnd.PlayNext) {
                navigateShorts(1);
            }
            return;
        }

        const currentVideo = videoLoaded$();
        const nextIndex = nextVideoIndex();
        if (nextIndex !== undefined) {
            if (nextIndex === currentIndex) {
                eventRestart.invoke();
            } else {
                video?.actions?.setIndex(nextIndex);
            }
        }

        if (currentVideo) {
            await WatchLaterBackend.remove(currentVideo.url);
            await video?.actions?.refetchWatchLater();
        }
    };

    const handleError = (error: string, fatal: boolean, kind: PlaybackErrorKind, reloadable?: boolean) => {
        console.info("Error occurred", { fatal, error, kind, reloadable });

        if (!fatal) {
            return;
        }

        // The load releases the old video's play token first, so its player can fail after the user moved on.
        if (DetailsBackend.isNewestVideoLoadPending()) {
            console.info("Ignoring a playback error while another video loads", { error, kind });
            return;
        }
        const erroredSource = videoSource$();

        errorCounter++;
        console.info("Error counter", { errorCounter });

        const reloadMedia = () => {
            if (kind === "ump-attestation") {
                freshClientForUrl = currentVideoUrl$();
                preserveUmpSelection = true;
            }
            const resumePosition = kind === "ump-attestation" ? videoPlayerViewHandle$()?.getPosition() ?? position : position;
            video?.actions.setStartTime(resumePosition);
            videoLoadedResource.mutate(undefined);
            videoLoadedResource.refetch();
        };

        if (kind === "ump-attestation") {
            if (!attestationReloaded) {
                attestationReloaded = true;
                reloadMedia();
                return;
            }
        } else if (reloadable && kind === "drm-license") {
            // Once per video: errorCounter resets when the unencrypted lead plays, so a lasting 409 would loop.
            if (!licenseConflictReloaded) {
                licenseConflictReloaded = true;
                console.info("License URL is stale, reloading automatically", { error });
                reloadMedia();
                return;
            }
        } else if (reloadable && errorCounter < 2) {
            console.info("UMP stream expired, reloading automatically", { error });
            reloadMedia();
            return;
        }

        const nvi = nextVideoIndex();
        const isDrmError = kind === "drm-license" || kind === "drm" || kind === "drm-unsupported";
        const stopAndAsk = kind === "dash-decode" || kind === "network" || nvi === undefined || isDrmError || kind === "ump-attestation";
        if (stopAndAsk) {
            console.error("Playback error: " + error, { errorCounter, kind });
            exitFullscreen();
            if (kind === "drm-unsupported") {
                // The desktop app gets the CDM later through its updater; a browser without EME never will.
                const isDesktopApp = !!window.customElements?.get('justcef-view');
                const exception = new ExceptionModel({
                    type: "DrmUnavailable",
                    title: "DRM playback not available",
                    message: isDesktopApp
                        ? "This source requires Widevine DRM, which is not installed or still downloading. Try again in a moment."
                        : "This browser cannot play protected content. Enable DRM/EME in the browser settings or use a browser with Widevine.",
                    code: "",
                    canRetry: isDesktopApp
                });
                setTimeout(() => {
                    if (videoSource$() !== erroredSource) {
                        return;
                    }
                    UIOverlay.overlayError(exception, isDesktopApp ? { retry: () => reloadMedia() } : undefined);
                }, 0);
                return;
            }
            let message = "An error occurred while playing the video, do you want to reload?";
            if (kind === "drm-license") {
                message = "The license server refused playback. Reload to try again?";
            } else if (kind === "drm") {
                message = "DRM playback failed. Reload to try again?";
            } else if (kind === "network") {
                message = "The connection was lost, do you want to reload?";
            }
            setTimeout(() => {
                if (videoSource$() !== erroredSource) {
                    return;
                }
                UIOverlay.overlayConfirm(
                    { yes: () => reloadMedia() },
                    message
                );
            }, 0);
        } else {
            if (errorCounter < 2) {
                const waitTime_ms = Math.max((errorCounter - 1) * 1000, 0);
                console.info("Attempting automatic error recovery since in playlist: " + error, { errorCounter, waitTime_ms });
    
                if (waitTime_ms > 0) {
                    setTimeout(() => {
                        reloadMedia();
                    }, waitTime_ms);
                } else {
                    reloadMedia();
                }
            } else {
                video?.actions?.setIndex(nvi);
            }
        }
    };

    createEffect(async () => {
        if (videoSource$()?.shouldResume !== true) {
            const playbackSpeed = await getDefaultPlaybackSpeed();
            console.log("video changed, resetting playback speed", playbackSpeed);
            setPlaybackSpeed(playbackSpeed);
        }
    });

    // An open by URL releases this video's play token when its load begins, so only a new load may play it again.
    let releasedVideo: IPlatformVideoDetails | undefined;
    createEffect(on(() => video?.urlOpenCount(), () => {
        releasedVideo = videoLoaded$();
        if (videoSource$()) {
            video?.actions.setStartTime(position);
            setVideoSource();
        }
    }, { defer: true }));

    createEffect(async () => {
        const videoObj = videoLoaded$();
        if (!videoLoadedIsValid$()) {
            setVideoSource();
            return;
        }
        if (videoLoaded$.loading) {
            // Retained details are stale while a reload of the same video is pending.
            return;
        }

        console.info("set source", { videoObj });
        if (!videoObj || !videoObj.video)
            return;

        const isStale = () => videoLoaded$() !== videoObj || !videoLoadedIsValid$() || videoObj === releasedVideo;
        let tryFetchSourceAuto = async ()=>{
            await UIOverlay.catchDialogExceptions(async ()=>{
                    if (isStale()) return;
                    let sourceAuto;
                    try {
                        sourceAuto = await DetailsBackend.sourceAuto(videoObj.url);
                    } catch (error) {
                        if (isStale()) return;
                        throw error;
                    }
                    if (isStale()) return;
                    console.info("source auto", sourceAuto);
                    setVideoSource({
                        url: videoObj?.url,
                        video: sourceAuto.videoIndex,
                        audio: sourceAuto.audioIndex,
                        subtitle: sourceAuto.subtitleIndex,
                        videoIsLocal: sourceAuto.videoIsLocal,
                        audioIsLocal: sourceAuto.audioIsLocal,
                        subtitleIsLocal: sourceAuto.subtitleIsLocal,
                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                        isLive: videoObj.isLive,
                        time: video ? untrack(video.startTime) : undefined
                    } as SourceSelected);
                },
                ()=> video?.actions?.closeVideo(),
                ()=> {
                    tryFetchSourceAuto();
                });
        };
        tryFetchSourceAuto();

        /*
        const targetPixelCount = 1280 * 720;
        const targetBitrate = 99999999;
        const hasAudio = !!(videoObj?.video?.audioSources)

        const videosWithCodec = videoObj.video.videoSources.filter((x: any) => !hasAudio || x.container === "video/mp4");
        const audioWithCondec = (videoObj?.video?.audioSources ?? []).filter((x: any) => x.container == "audio/mp4");
        const sourceVideo = videosWithCodec.sort((a: any, b: any) => (Math.abs(targetPixelCount - a.height * a.width)))[0];
        const sourceAudio = audioWithCondec.sort((a: any, b: any) => (Math.abs(a.bitrate - targetBitrate)))?.find((z: any)=>true);
        
        setVideoSource$({
            url: videoObj?.url,
            video: videoObj?.video.videoSources.indexOf(sourceVideo),
            audio: (sourceAudio) ? videoObj?.video.audioSources.indexOf(sourceAudio) : -1,
        } as SourceSelected);*/

    });
    let lastProgressUrl: string = "";
    let lastProgressPosition = 0;
    function handleVideoProgress(progress: number, startsAtBeginning: boolean) {
        if (isScrubbing) {
            return;
        }
        
        const currentUrl = url$();
        if(currentUrl) {
            let delta = 0;
            if(lastProgressUrl == currentUrl) {
                delta = progress - lastProgressPosition;
                if(delta > 3000 || delta < 0)
                    delta = 0; //scrub
            }
            lastProgressUrl = currentUrl;
            lastProgressPosition = progress;
            DetailsBackend.watchProgress(currentUrl, progress, startsAtBeginning);
        }
    }

    const handlePositionChanged = (p: Duration) => {
        // The player reports 0 when its source is cleared; a reload must still resume where the video was.
        if (!videoSource$()) {
            return;
        }
        position = p;
    };
    
    const [currentPlayerHeight$, setCurrentPlayerHeight] = createSignal<number>();
    const [minimizedHeight, setMinimizedHeight] = createSignal(500);
    const [minimizedPosition, setMinimizedPosition] = createSignal({ x: 0, y: 0 });
    const [isDragging, setIsDragging] = createSignal(false);
    const [dimensions, setDimensions] = createSignal({ width: window.innerWidth, height: window.innerHeight });
    const [videoDimensions, setVideoDimensions] = createSignal({ width: 1920, height: 1080 });
    const desiredMaximizedHeight = createMemo(() => {
        const vd = videoDimensions();
        const desiredMaximumHeight = dimensions().width / vd.width * vd.height;
        return desiredMaximumHeight;
    });
    const [playbackSpeed$, setPlaybackSpeed] = createSignal(1);

    const repositionMinimize = () => {
        const vd = videoDimensions();
        const aspectRatio = vd.width / vd.height;
        let minimizedWidth, minimizedHeight;
    
        if (window.innerWidth < window.innerHeight) {
            minimizedWidth = 0.4 * window.innerWidth;
            minimizedHeight = minimizedWidth / aspectRatio;
        } else {
            minimizedHeight = 0.25 * window.innerHeight;
            minimizedWidth = minimizedHeight * aspectRatio;
        }

        const maxHeight = 500;
        if (minimizedHeight > maxHeight) {
            minimizedHeight = maxHeight;
            minimizedWidth = minimizedHeight * aspectRatio;
        }
        
        setMinimizedPosition({
            x: window.innerWidth - minimizedWidth,
            y: window.innerHeight - minimizedHeight
        });
        setMinimizedHeight(minimizedHeight);

        console.log("repositionMinimize", {minimizedWidth, minimizedHeight, windowInnerWidth: window.innerWidth, windowOuterWidth: window.outerWidth, aspectRatio});
    };

    createEffect((prev) => {
        const updated = video?.state();
        if (updated === VideoState.Minimized && prev !== updated) {
            hideReplies();
            repositionMinimize();
        }
    });

    const toggleMinimize = () => {
        video?.actions.setState(isMinimized() ? VideoState.Maximized : VideoState.Minimized);
    };

    const minimize = () => {
        video?.actions.setState(VideoState.Minimized);
    };

    const maximize = () => {
        video?.actions.setState(VideoState.Maximized);
    };

    const onMinimize = (e: MouseEvent) => {
        toggleMinimize();
        e.stopPropagation();
    };

    const close = () => {
        batch(() => {
            video?.actions.closeVideo();
        });
    }

    function onClose(e: MouseEvent) {
        close();
        e.stopPropagation();
    };

    const handleVideoDimensions = (width: number, height: number) => {
        setVideoDimensions({ width: width, height: height });
    };

    const handleIsPlayingChanged = (isPlaying: boolean) => {
        if (isPlaying) {
            console.info("Error counter reset because video is playing", errorCounter);
            errorCounter = 0;
        }
    };

    const handleResize = () => {
        if (!scrollContainerRef) {
            return;
        }

        const dim = { width: scrollContainerRef.clientWidth, height: scrollContainerRef.clientHeight };
        setDimensions(dim);
    };

    const isMinimized = createMemo(() => {
        const res = video?.state() === VideoState.Minimized;
        console.log("isMinimized", res);
        return res;
    });

    const isShortsView$ = createMemo(() => !!video?.shorts() && !isMinimized());
    const isShortsWindowed$ = () => isShortsView$() && video?.state() !== VideoState.Fullscreen;
    const desiredMode$ = createMemo(() => video?.shorts() ? VideoMode.Theatre : (video?.desiredMode() ?? VideoMode.Theatre));

    const shouldShowQueue = createMemo(() => {
        const queueLength = video?.queue()?.length;
        return queueLength !== undefined && queueLength > 1 ? true : false;
    });

    const videoLoadedIsValid$ = createMemo(() => {
        const loaded = videoLoaded$();
        return (loaded ? requestedUrls.get(loaded) : undefined) === currentVideoUrl$();
    });
    const recommendationsVisible$ = createMemo(() => videoLoadedIsValid$() && recomPager$.state == "ready" && recomPager$()?.data && recomPager$()?.data.length);   
    const hasLiveChat$ = createMemo(() => {
        return videoLoaded$()?.isLive === true || videoLoaded$()?.isVOD === true;
    });
    const hasRemoteLiveChat$ = createMemo(() => {
        const descriptor = liveChatWindow$();
        const liveChatViewAvailable = !!window.customElements?.get('justcef-view');
        return liveChatWindowEnabled$() === true && liveChatViewAvailable && videoLoaded$()?.isLive === true && !liveChatWindow$.loading && videoLoadedIsValid$() && !!descriptor?.url && /^https?:\/\//i.test(descriptor.url) && !descriptor.error;
    });
    const shouldShowNativeChat$ = createMemo(() => {
        const liveChatWindowEnabled = liveChatWindowEnabled$();
        if (liveChatWindowEnabled === false) {
            return true;
        }
        // Fall back to native chat when the plugin provides no usable chat window or the view is unavailable. (eg: headless mode)
        return liveChatWindowEnabled === true && !liveChatWindow$.loading && !hasRemoteLiveChat$();
    });
    const shouldHideSideBar = createMemo(() => {
        //TODO: Expand these conditions
        const sideBarVisible = shouldShowQueue() || hasLiveChat$() || recommendationsVisible$();
        return !sideBarVisible || dimensions().width < 1350;
    });

    const mode = createMemo(() => isMinimized() ? VideoMode.Theatre : desiredMode$());
    const eventMoved = new Event0();
    const eventRestart = new Event0();
    const maximumColumnWidth = createMemo(() => {
        return shouldHideSideBar() ? 1260 : 1800;
    })
    const standardDimensions = createMemo(() => {
        const d = dimensions();
        //TODO: Reduce number of events?
        //if (mode() === MODE_STANDARD && d.width > maximumColumnWidth())
            eventMoved.invoke();

        const width = (shouldHideSideBar() ? 1.0 : 0.7) * Math.min(maximumColumnWidth(), d.width) - 80;
        const height = Math.min(0.6 * d.height, width / videoDimensions().width * videoDimensions().height);
        return { width, height };
    });

    // The player has no height yet when the view takes focus, so the sidebar would get it and swallow back presses.
    const isPlayerReady$ = createMemo(() => (video?.state() === VideoState.Maximized || video?.state() === VideoState.Fullscreen) && dimensions().height > 0);
    createEffect(() => {
        if (isPlayerReady$()) {
            requestAnimationFrame(() => videoPlayer?.focus({ preventScroll: true }));
        }
    });

    const theatrePinned = createMemo(() => video?.theatrePinned() && !focus.isControllerMode());
    const SHORTS_MARGIN = 16;
    const SHORTS_GAP = 24;
    const SHORTS_MIN_SIDE_WIDTH = 240;
    const shortsPlayerWidth$ = createMemo(() => {
        const d = dimensions();
        return Math.max(240, Math.min((d.height - 2 * SHORTS_MARGIN) * 9 / 16, d.width - 2 * (SHORTS_MARGIN + SHORTS_GAP + SHORTS_MIN_SIDE_WIDTH)));
    });
    const minimumMaximumHeight = createMemo(() => {
        if (isShortsView$()) {
            return { minimum: dimensions().height, maximum: dimensions().height };
        }

        var newMinimumMaximum;
        if (mode() === VideoMode.Theatre) {
            const isMaximized = video?.state() === VideoState.Maximized;
            const minHeight = minimizedHeight();
            const maxHeight = Math.min(dimensions().height * 0.8, desiredMaximizedHeight());
    
            if (theatrePinned()) {
                newMinimumMaximum = isMaximized
                    ? { minimum: Math.max(200, dimensions().height * 0.35), maximum: maxHeight }
                    : { minimum: minHeight, maximum: minHeight };
            } else {
                newMinimumMaximum = {
                    minimum: isMaximized ? maxHeight : minHeight,
                    maximum: isMaximized ? maxHeight : minHeight
                };
            }
        } else {
            const standardHeight = standardDimensions().height;
            newMinimumMaximum = { minimum: standardHeight, maximum: standardHeight };
        }

        if (newMinimumMaximum.maximum < newMinimumMaximum.minimum) {
            newMinimumMaximum.maximum = newMinimumMaximum.minimum;
        }

        return newMinimumMaximum;
    });    

    const minimizedWidth = createMemo(() => {
        const d = videoDimensions();
        return d.width / d.height * minimizedHeight();
    });

    const resizeObserver = new ResizeObserver(entries => {
        handleResize();
    });

    const handleWindowResize = () => {
        repositionMinimize();
    };

    onMount(() => {
        LiveChatState.ensureLiveChatWebsocket();
        resizeObserver.observe(scrollContainerRef!);
        window.addEventListener('resize', handleWindowResize);
        setDimensions({ width: scrollContainerRef!.clientWidth, height: scrollContainerRef!.clientHeight });
    });

    onCleanup(() => {
        console.log("Cleaning up VideoDetailView")
        resizeObserver.unobserve(scrollContainerRef!);
        window.removeEventListener('resize', handleWindowResize);
        video?.actions.closeVideo();
        resizeObserver.disconnect();
    });

    const name$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.name ?? currentVideo$()?.name) : currentVideo$()?.name);
    const viewCount$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.viewCount ?? currentVideo$()?.viewCount) : currentVideo$()?.viewCount);
    const dateTime$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.dateTime ?? currentVideo$()?.dateTime) : currentVideo$()?.dateTime);
    const url$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.url ?? currentVideo$()?.url) : currentVideo$()?.url);
    const shareUrl$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.shareUrl ?? videoLoaded$()?.url ?? currentVideo$()?.shareUrl ?? currentVideo$()?.url ?? "") : (currentVideo$()?.shareUrl ?? currentVideo$()?.url));
    const author$ = createMemo(() => videoLoadedIsValid$() ? (videoLoaded$()?.author ?? currentVideo$()?.author) : currentVideo$()?.author);

    const navigate = useNavigate();
    function onClickAuthor() {
        const author = author$();
        if (author?.url) {
            navigate("/web/channel?url=" + encodeURIComponent(author.url), { state: { author } });
            minimize();
        }
    }
    const authorCursor$ = () => author$()?.url ? undefined : "default";

    let isLoading = false;
    async function onScrollEnd() {
        if (!isLoading && commentsPager$()?.hasMore) {
            isLoading = true;
            console.log("Fetching next page");
            await commentsPager$()?.nextPage();
            isLoading = false;
        }
    }
    let isLoadingRecom = true;
    async function onScrollEndRecommendations() {
        return;
        if (isLoading || !recomPager$()?.hasMore) {
            return;
        }
        
        isLoadingRecom = true;
        console.log("Fetching next page recom");
        await recomPager$()?.nextPage();
        isLoadingRecom = false;
    }

    let areRepliesLoading = false;
    async function onRepliesScrollEnd() {
        const repliesPager = repliesPager$();
        if (!areRepliesLoading && repliesPager && repliesPager.hasMore) {
            areRepliesLoading = true;
            console.log("Fetching next replies page");
            await repliesPager.nextPage();
            areRepliesLoading = false;
        }
    }

    const [showSettings$, setShowSettings] = createSignal<boolean>(false);
    const [anchor$, setAnchor] = createSignal<Anchor>();
    let lastHideSettingsTime = (new Date()).getTime();
    function onShowSettings() {
        console.log("hideDiff", ((new Date()).getTime() - lastHideSettingsTime))
        if(((new Date()).getTime() - lastHideSettingsTime) > 500) {
            if (isCastingUmp$())
                refetchUmpCastQualities();
            setShowSettings(true);
        }
    }
    function onHideSettings() {
        if(showSettings$()) {
            setShowSettings(false);
            lastHideSettingsTime = (new Date()).getTime();
        }
    }
    function setVideoPlayerContainerRef(el: HTMLDivElement) {
        videoPlayer = el;
        // In fullscreen, wheel events over the player don't reach the listener on the element around it.
        el.addEventListener("wheel", handleShortsWheel);
        el.addEventListener("loadeddata", hideShortsPoster, true);
        setAnchor(new Anchor(el, showSettings$, AnchorStyle.BottomRight));
    }

    createEffect(on(() => video?.state(), (state, prev) => {
        if (showSettings$() && prev === VideoState.Fullscreen && state !== VideoState.Fullscreen) {
            setShowSettings(false);
        }
    }, { defer: true }));

    function handleFullscreenChange(isFullscreen: boolean) {
        if (video?.state() !== VideoState.Closed && video?.state() !== VideoState.Minimized) {
            if (isFullscreen) {
                video?.actions.setState(VideoState.Fullscreen);
            } else {
                video?.actions.setState(VideoState.Maximized);
            }
        }
    }

    const handleDrag = (dx: number, dy: number) => {
        setMinimizedPosition(prev => ({ x: prev.x + dx, y: prev.y + dy }));
    };

    const handleResizeHandleDrag = (dx: number, dy: number) => {
        const aspectRatio = videoDimensions().width / videoDimensions().height;
        const currentWidth = minimizedHeight() * aspectRatio;
        const intendedWidthChange = currentWidth + dx - currentWidth;
        const heightAdjustmentForDx = intendedWidthChange / aspectRatio;
        const totalHeightAdjustment = dy + heightAdjustmentForDx;
        setMinimizedHeight(minimizedHeight() + totalHeightAdjustment);
    };

    const handleIsDraggingChanged = (isDragging: boolean) => {
        console.log("isDragging", isDragging);
        setIsDragging(isDragging);
    };

    function getAutoQualityLabel() {
        return ((playerQuality$() && playerQuality$() >= 0 && videoSourceQualities$().length > playerQuality$()) ? 
                            "Auto (" + videoSourceQualities$()[playerQuality$()].width + "x" + videoSourceQualities$()[playerQuality$()].height +")" : "Auto");
    }

    const availableVideoLanguages$ = createMemo(()=>{
        var sources = videoSources$();
        if(!sources) {
            console.log("No sources?")
            return [];
        }
        var original = sources.find(x=>x.original)
        var originalLanguage = original?.language;
        var english = sources.find(x=>x.language == "en");
        var languages = sources.map(x=>x.language);


        const unique = [];
        if(!!originalLanguage)
            unique.push(originalLanguage);
        if(!!english && unique.indexOf("en") < 0)
            unique.push("en");
        for(let language of languages) {
            if(unique.indexOf(language) < 0)
                unique.push(language);
        }
        console.log("Found languages", unique);
        return unique;
    });
    const [selectedVideoLanguage$, setSelectedVideoLanguage] = createSignal<string | undefined>(undefined);

    const [videoPlayerViewHandle$, setVideoPlayerViewHandle] = createSignal<VideoPlayerViewHandle>();
    const settingsDialogMenu$ = createMemo(() => {
        let initialSelected = undefined;
        let prevSelected = untrack(selectedVideoLanguage$);
        if(prevSelected) {
            initialSelected = prevSelected;
        }
        else {
            initialSelected = videoSources$()?.find(x=>x.original)?.language ?? videoSources$()?.find(x=>x.language?.toLowerCase() == "en")?.language ?? null;
            if(!!initialSelected)
                setSelectedVideoLanguage(initialSelected);
        }
        return {
            title: "Playback settings",
            items: [
                ... focus.lastInputSource() !== "pointer" && video?.shorts() ? [
                    new MenuItemButton("Comments", iconComment, undefined, () => setShortsCommentsVisible(true)),
                    new MenuItemButton("Open channel", iconCreator, undefined, () => onClickAuthor(), !author$()?.url),
                    new MenuItemButton("Copy link", iconLink, undefined, () => copyShareUrl())
                ] : [],
                ... focus.lastInputSource() !== "pointer" ? [ 
                    video?.shorts() ? new MenuItemButton(shortEndText$(), shortEndIcon$(), undefined, changeShortEnd) : new MenuItemButton(
                        video?.repeat() ? "Disable Repeat" : "Enable Repeat",
                        video?.repeat() ? loop_active : loop_inactive,
                        undefined,
                        () => video?.actions?.setRepeat(!video?.repeat())
                    ),
                    new MenuItemButton(
                        (video?.volume() ?? 0) > 0 ? "Mute" : "Unmute",
                        (video?.volume() ?? 0) > 0 ? ic_volume : ic_mute,
                        undefined,
                        () => videoPlayerViewHandle$()?.toggleMute?.()
                    ),
                    new MenuItemButton(
                        video?.state() === VideoState.Fullscreen ? "Exit Fullscreen" : "Enter Fullscreen",
                        ic_fullscreen,
                        undefined,
                        () => videoPlayerViewHandle$()?.toggleFullscreen?.()
                    ),
                    ... video?.state() !== VideoState.Fullscreen ? [ new MenuItemButton(
                        "Cast",
                        ic_cast,
                        undefined,
                        () => openCasting()
                    ) ] : [],
                    ... focus.isControllerMode() && resumePosition$() && resumePosition$()!.as('milliseconds') > 0 ? [ new MenuItemButton(
                        "Resume at " + formatDuration(resumePosition$()!),
                        history,
                        undefined,
                        () => videoPlayerViewHandle$()?.seek(resumePosition$()!)
                    ) ] : []
                ] : [],
                /*
                {
                    key: "Playback speed",
                    value: "1x",
                    type: "group"
                } as MenuItem,
                (localVideoSources$() && localVideoSources$().length > 0 && videoSource$()) ? {
                    type: "seperator"
                } as MenuItem : undefined,*/
                (localVideoSources$() && localVideoSources$().length > 0 && videoSource$()) ? {
                    key: "Offline Video",
                    value: (videoSource$() && videoSource$()?.videoIsLocal) ? localVideoSources$()[videoSource$()!.video]?.name : undefined,
                    type: "group",
                    subMenu: {
                        title: "Video sources",
                        items: localVideoSources$().map(x => {
                            return {
                                name: x.name,
                                value: x,
                                type: "option",
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: localVideoSources$().indexOf(x),
                                        videoIsLocal: true,
                                        audio: originalSource!.audio,
                                        audioIsLocal: originalSource!.audioIsLocal,
                                        subtitle: originalSource?.subtitle,
                                        subtitleIsLocal: originalSource?.subtitleIsLocal,
                                        isLocal: true,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: videoSource$()?.videoIsLocal && localVideoSources$().indexOf(x) == videoSource$()?.video
                            } as IMenuItemOption
                        })
                    }
                } as IMenuItemGroup : undefined,
                (localAudioSources$() && localAudioSources$().length > 0 && audioSources$()) ? {
                    key: "Offline Audio",
                    value: (videoSource$() && videoSource$()?.audioIsLocal) ? localAudioSources$()[videoSource$()!.audio]?.name : undefined,
                    type: "group",
                    subMenu: {
                        title: "Audio sources",
                        items: localAudioSources$().map(x => {
                            return {
                                name: x.name,
                                value: x,
                                type: "option",
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: originalSource?.video,
                                        videoIsLocal: originalSource?.videoIsLocal,
                                        audio: localAudioSources$().indexOf(x),
                                        audioIsLocal: true,
                                        subtitle: originalSource?.subtitle,
                                        subtitleIsLocal: originalSource?.subtitleIsLocal,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: videoSource$()?.audioIsLocal && localAudioSources$().indexOf(x) == videoSource$()?.audio
                            } as IMenuItemOption
                        })
                    }
                } as MenuItem : undefined,
                (localSubtitleSources$() && localSubtitleSources$().length > 0 && subtitleSources$()) ? {
                    key: "Offline Subtitle",
                    value: (videoSource$() && videoSource$()?.subtitleIsLocal && videoSource$()!.subtitle >= 0) ? localSubtitleSources$()[videoSource$()!.subtitle]?.name : "None",
                    type: "group",
                    subMenu: {
                        title: "Subtitle sources",
                        items: [
                            {
                                name: "None",
                                value: -1,
                                type: "option",
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: originalSource?.video,
                                        videoIsLocal: originalSource?.videoIsLocal,
                                        audio: originalSource?.audio,
                                        audioIsLocal: originalSource?.audioIsLocal,
                                        subtitle: -1,
                                        subtitleIsLocal: false,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: videoSource$()?.audio == -1
                            } as IMenuItemOption,
                            ... localSubtitleSources$().map(x => {
                                return {
                                    name: x.name,
                                    value: x,
                                    type: "option",
                                    onSelected: (val: any) => {
                                        const videoObj = videoLoaded$();
                                        const originalSource = videoSource$();
                                        setVideoSource({
                                            url: videoObj?.url,
                                            video: originalSource?.video,
                                            videoIsLocal: originalSource?.videoIsLocal,
                                            audio: originalSource?.audio,
                                            audioIsLocal: originalSource?.audioIsLocal,
                                            subtitle: localSubtitleSources$().indexOf(x),
                                            subtitleIsLocal: true,
                                            thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                            isLive: videoObj?.isLive ?? false,
                                            shouldResume: true
                                        } as SourceSelected);
                                    },
                                    isSelected: videoSource$()?.subtitleIsLocal && localSubtitleSources$().indexOf(x) == videoSource$()?.subtitle
                                } as IMenuItemOption
                            })
                        ]
                    }
                } as MenuItem : undefined,
                {
                    type: "seperator"
                } as MenuItem,
                (videoSources$() && videoSources$().length > 0 && videoSource$()) ? {
                    key: "Video Sources (" + (videoSources$().length) + ")",
                    value: (videoSource$() && !videoSource$()?.videoIsLocal) ? videoSources$()[videoSource$()!.video]?.name : undefined,
                    type: "group",
                    subMenu: {
                        title: "Video sources",
                        items:  [
                            ((availableVideoLanguages$().length > 1) ? {
                                name: "Language",
                                value: initialSelected,
                                type: "filter-horizontal",
                                options: availableVideoLanguages$(),
                                onSelected: (val: any) => {
                                    if(!val)
                                        setSelectedVideoLanguage(undefined);
                                    else
                                        setSelectedVideoLanguage(val);
                                },
                                isSelected: false
                            } as IMenuFilter : null)
                        ].filter<any>(x=>!!x).concat(videoSources$().map(x => {
                            return {
                                name: x.name,
                                value: x,
                                type: "option",
                                visible: createMemo(()=>selectedVideoLanguage$() == undefined || selectedVideoLanguage$() == x.language),
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: videoSources$().indexOf(x),
                                        videoIsLocal: false,
                                        audio: originalSource?.audio,
                                        audioIsLocal: originalSource?.audioIsLocal,
                                        subtitle: originalSource?.subtitle,
                                        subtitleIsLocal: originalSource?.subtitleIsLocal,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: !videoSource$()?.videoIsLocal && videoSources$().indexOf(x) == videoSource$()?.video
                            } as IMenuItemOption
                        }))
                    }
                } as IMenuItemGroup : undefined,
                (videoSourceQualities$() && videoSourceQualities$().length > 0) ? {
                    key: "Video Quality (" + (videoSourceQualities$().length) + ")",
                    value: (videoQuality$() == -1) ? "Auto" : 
                        ((videoQuality$()) ? (videoSourceQualities$()[videoQuality$()].width + "x" + videoSourceQualities$()[videoQuality$()].height) : undefined),
                    type: "group",
                    subMenu: {
                        title: "Stream qualities",
                        items: [{
                            name: "Auto",
                            value: "Auto",
                            type: "option",
                            onSelected: (val: any) => {
                                setVideoQuality(-1);
                            },
                            isSelected: videoQuality$() == -1
                        } as IMenuItemOption].concat( 
                        (videoSourceQualities$().map((x: any) => {
                            const index = videoSourceQualities$().indexOf(x);
                            return {
                                name: x.name,
                                value: x.width + "x" + x.height,
                                type: "option",
                                onSelected: (val: any) => {
                                    setVideoQuality(index);
                                },
                                isSelected: videoQuality$() == index
                            } as IMenuItemOption
                        })))
                    }
                } : undefined,
                (isCastingUmp$() && (umpCastQualities$()?.options?.length ?? 0) > 0) ? {
                    key: "Cast Quality (" + umpCastQualities$()!.options.length + ")",
                    value: umpCastQualities$()!.selectedHeight > 0
                        ? `${umpCastQualities$()!.selectedHeight}p`
                        : (umpCastQualities$()!.activeLabel ? `Auto (${umpCastQualities$()!.activeLabel})` : "Auto"),
                    type: "group",
                    subMenu: {
                        title: "Cast qualities",
                        items: [{
                            name: "Auto",
                            value: "Auto",
                            type: "option",
                            onSelected: () => selectUmpCastQuality(-1),
                            isSelected: umpCastQualities$()!.selectedHeight <= 0
                        } as IMenuItemOption].concat(umpCastQualities$()!.options.map((x: { height: number, width: number, label: string, codecName: string }) => ({
                            name: `${x.label} ${x.codecName}`.trim(),
                            value: x.width + "x" + x.height,
                            type: "option",
                            onSelected: () => selectUmpCastQuality(x.height),
                            isSelected: umpCastQualities$()!.selectedHeight == x.height
                        } as IMenuItemOption)))
                    }
                } as IMenuItemGroup : undefined,
                (!isCastingUmp$() && umpVideoFormats$().length > 0) ? {
                    key: "Video Quality (" + umpVideoFormats$().length + ")",
                    value: umpVideoKey$()
                        ? (umpVideoFormats$().find(x => x.key == umpVideoKey$())?.label ?? "")
                        : (umpActiveVideo$() ? `Auto (${umpActiveVideo$()!.label})` : "Auto"),
                    type: "group",
                    subMenu: {
                        title: "Stream qualities",
                        items: [{
                            name: "Auto",
                            value: "Auto",
                            type: "option",
                            onSelected: () => setUmpVideoKey(undefined),
                            isSelected: !umpVideoKey$()
                        } as IMenuItemOption].concat(umpVideoFormats$().map(x => ({
                            name: `${x.label} ${x.codecName}`.trim(),
                            value: x.width + "x" + x.height,
                            type: "option",
                            onSelected: () => setUmpVideoKey(x.key),
                            isSelected: umpVideoKey$() == x.key
                        } as IMenuItemOption)))
                    }
                } as IMenuItemGroup : undefined,
                (!isCastingUmp$() && umpAudioFormats$().length > 0) ? {
                    key: "Audio Tracks (" + umpAudioFormats$().length + ")",
                    value: umpAudioKey$()
                        ? (umpAudioFormats$().find(x => x.key == umpAudioKey$())?.label ?? "")
                        : (umpActiveAudio$() ? `Auto (${umpActiveAudio$()!.label})` : "Auto"),
                    type: "group",
                    subMenu: {
                        title: "Audio tracks",
                        items: [{
                            name: "Auto",
                            value: "Auto",
                            type: "option",
                            onSelected: () => setUmpAudioKey(undefined),
                            isSelected: !umpAudioKey$()
                        } as IMenuItemOption].concat([...umpAudioFormats$()].sort((a, b) =>
                            Number(b.original) - Number(a.original)
                            || (a.languageName ?? a.language ?? "").localeCompare(b.languageName ?? b.language ?? "")
                            || Number(a.isDrc) - Number(b.isDrc)
                            || b.bitrate - a.bitrate
                        ).map(x => ({
                            name: `${x.label} ${x.codecName}`.trim(),
                            value: x.key,
                            type: "option",
                            onSelected: () => setUmpAudioKey(x.key),
                            isSelected: umpAudioKey$() == x.key
                        } as IMenuItemOption)))
                    }
                } as IMenuItemGroup : undefined,
                (!isCasting$() && dashTracks$().representations.length > 1) ? {
                    key: "Video Quality (" + dashTracks$().representations.length + ")",
                    value: dashTracks$().representationId
                        ? formatDashRepresentationName(dashTracks$().representations.find(x => x.id == dashTracks$().representationId))
                        : (dashActiveRepresentationId$() ? `Auto (${formatDashRepresentationName(dashTracks$().representations.find(x => x.id == dashActiveRepresentationId$()))})` : "Auto"),
                    type: "group",
                    subMenu: {
                        title: "Stream qualities",
                        items: [{
                            name: "Auto",
                            value: "Auto",
                            type: "option",
                            onSelected: () => setDashVideoRepresentationId(undefined),
                            isSelected: !dashTracks$().representationId
                        } as IMenuItemOption].concat([...dashTracks$().representations].sort((a, b) => b.height - a.height || b.bandwidth - a.bandwidth).map(x => ({
                            name: formatDashRepresentationName(x),
                            value: x.width + "x" + x.height,
                            type: "option",
                            onSelected: () => setDashVideoRepresentationId(x.id),
                            isSelected: dashTracks$().representationId == x.id
                        } as IMenuItemOption)))
                    }
                } as IMenuItemGroup : undefined,
                (!isCasting$() && dashTracks$().audioTracks.length > 1) ? {
                    key: "Audio Tracks (" + dashTracks$().audioTracks.length + ")",
                    value: formatDashAudioTrackName(dashTracks$().audioTracks.find(x => x.key == dashTracks$().audioTrackKey)),
                    type: "group",
                    subMenu: {
                        title: "Audio tracks",
                        items: [...dashTracks$().audioTracks].sort((a, b) =>
                            Number(isPreferredAudioLanguage(b.language)) - Number(isPreferredAudioLanguage(a.language))
                            || formatAudioTrackName(a).localeCompare(formatAudioTrackName(b))
                            || Number(a.isVariant) - Number(b.isVariant)
                            || b.maxBandwidth - a.maxBandwidth
                        ).map(x => ({
                            name: formatAudioTrackName(x),
                            value: x.key,
                            type: "option",
                            onSelected: () => setDashAudioTrackKey(x.key),
                            isSelected: dashTracks$().audioTrackKey == x.key
                        } as IMenuItemOption))
                    }
                } as IMenuItemGroup : undefined,
                (audioSources$() && audioSources$().length > 0 && videoSource$()) ? {
                    key: "Audio Sources (" + (audioSources$().length) + ")",
                    value: (videoSource$() && !videoSource$()?.audioIsLocal) ? audioSources$()[videoSource$()!.audio]?.name : undefined,
                    type: "group",
                    subMenu: {
                        title: "Audio sources",
                        items: audioSources$().map(x => {
                            return {
                                name: formatAudioSourceName(x),
                                value: x,
                                type: "option",
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: originalSource?.video,
                                        videoIsLocal: originalSource?.videoIsLocal,
                                        audio: audioSources$().indexOf(x),
                                        audioIsLocal: false,
                                        subtitle: originalSource?.subtitle,
                                        subtitleIsLocal: originalSource?.subtitleIsLocal,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: !videoSource$()?.audioIsLocal && audioSources$().indexOf(x) == videoSource$()?.audio
                            } as IMenuItemOption
                        })
                    }
                } as MenuItem : undefined,
                (subtitleSources$() && subtitleSources$().length > 0 && videoSource$()) ? {
                    key: "Subtitle Sources (" + (subtitleSources$().length) + ")",
                    value: (videoSource$() && !videoSource$()?.subtitleIsLocal && videoSource$()!.subtitle >= 0) ? subtitleSources$()[videoSource$()!.subtitle]?.name : "None",
                    type: "group",
                    subMenu: {
                        title: "Subtitle sources",
                        items: [
                            {
                                name: "None",
                                value: -1,
                                type: "option",
                                onSelected: (val: any) => {
                                    const videoObj = videoLoaded$();
                                    const originalSource = videoSource$();
                                    setVideoSource({
                                        url: videoObj?.url,
                                        video: originalSource?.video,
                                        videoIsLocal: originalSource?.videoIsLocal,
                                        audio: originalSource?.audio,
                                        audioIsLocal: originalSource?.audioIsLocal,
                                        subtitle: -1,
                                        subtitleIsLocal: false,
                                        thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                        isLive: videoObj?.isLive ?? false,
                                        shouldResume: true
                                    } as SourceSelected);
                                },
                                isSelected: videoSource$()?.subtitle == -1
                            } as IMenuItemOption,
                            ... subtitleSources$().map(x => {
                                return {
                                    name: x.name,
                                    value: x,
                                    type: "option",
                                    onSelected: (val: any) => {
                                        const videoObj = videoLoaded$();
                                        const originalSource = videoSource$();
                                        setPreferredSubtitleLanguage(x?.language);
                                        setVideoSource({
                                            url: videoObj?.url,
                                            video: originalSource?.video,
                                            videoIsLocal: originalSource?.videoIsLocal,
                                            audio: originalSource?.audio,
                                            audioIsLocal: originalSource?.audioIsLocal,
                                            subtitle: videoObj?.subtitles.indexOf(x),
                                            subtitleIsLocal: false,
                                            thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                            isLive: videoObj?.isLive ?? false,
                                            shouldResume: true
                                        } as SourceSelected);
                                    },
                                    isSelected: !videoSource$()?.subtitleIsLocal && subtitleSources$().indexOf(x) == videoSource$()?.subtitle
                                } as IMenuItemOption
                            })
                        ]
                    }
                } as MenuItem : undefined,
                {
                    key: "Playback Speed",
                    value: `${playbackSpeed$().toFixed(2)}x`,
                    type: "group",
                    subMenu: {
                        title: "Playback Speed",
                        items: [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.25].map(s => {
                            return {
                                name: `${s.toFixed(2)}x`,
                                value: s,
                                type: "option",
                                onSelected: () => {
                                    setPlaybackSpeed(s);
                                },
                                isSelected: playbackSpeed$() == s
                            } as IMenuItemOption;
                        })
                    }
                } as MenuItem
            ]
        } as Menu;
    });

    const mat = 0.15; //minimize animation time
    /*const transition = createMemo(() => {
        const dragging = isDragging();
        return dragging
            ? undefined
            : `width ${mat}s ease, height ${mat}s ease, top ${mat}s ease, left ${mat}s ease`;
    });*/

    const metadata$ = createMemo(() => {
        const tokens = [];

        const viewCount = viewCount$();
        if (viewCount && viewCount > 0) {
            tokens.push(toHumanNumber(viewCount) + " views");
        }

        const date = toHumanNowDiffString(dateTime$());
        if (date) {
            tokens.push(date);
            //tokens.push(toHumanNowDiffStringMinDay(date));
        }

        if (tokens.length < 1) {
            return undefined;
        }

        return tokens.join(" • ")
    });

    async function download() {
        UIOverlay.overlayDownload(url$());
    }

    const handleDescriptionClick = (ev: MouseEvent) => {
        setFullDescriptionVisible(!fullDescriptionVisible$());
        if (!fullDescriptionVisible$()) {
            descriptionContainerRef?.scrollIntoView();
        }
        ev.stopImmediatePropagation();
        ev.preventDefault();
    };

    const handleDescriptionLinkClick = async (ev: MouseEvent) => {
        ev.preventDefault();
        const url = (ev.target as HTMLLinkElement)?.href;
        if (!url) {
          return;
        }
    
        console.log(`Open URL: ${url}`);
        // TODO: Check if should be opened within the app
        await LocalBackend.open(url);
      };
    
    const handleTimestampClick = (timestamp: string) => {
        console.log(`Timestamp clicked: ${timestamp}`);
        // TODO: Implement your timestamp handling logic here

        const source = videoSource$();
        if (!source) {
            return;
        }

        let time_s: number;
        const tokens = timestamp.split(':').map(v => Number.parseFloat(v.trim()));
        if (tokens.length === 1) {
            time_s = tokens[0];
        } else if (tokens.length === 2) {
            time_s = tokens[0] * 60 + tokens[1];
        } else if (tokens.length === 3) {
            time_s = tokens[0] * 60 * 60 + tokens[1] * 60 + tokens[2];
        } else {
            return;
        }

        setVideoSource({
            ... source,
            time: Duration.fromMillis(1000 * time_s)
        });
    };

    const description = createMemo(() => {
        return sanitzeHtml(videoLoadedIsValid$() ? (videoLoaded$()?.description ?? "") : "") ?? "";
    });

    const handleContainerClick = (event: MouseEvent) => {
        const target = event.target as HTMLElement;
        if (target.tagName === 'A') {
            const href = target.getAttribute('href');
            if (href === '#') {
                event.preventDefault();
                const timestamp = target.getAttribute('data-timestamp');
                if (timestamp) {
                    handleTimestampClick(timestamp);
                }
            } else {
                handleDescriptionLinkClick(event);
            }
        }
    };

    function verifyToggle() {
        return true;
    }

    const isThumbnailValid$ = createMemo(() => author$()?.thumbnail && author$()?.thumbnail.length);
    const [resumePosition$] = createResourceDefault(createMemo(() => {
        return { 
            url: url$(),
            videoLoadedIsValid: videoLoadedIsValid$() 
        };
    }), async (obj) => {
        const url = obj.url;
        return obj.videoLoadedIsValid && url && !video?.shorts() ? Duration.fromMillis(await HistoryBackend.getHistoricalPosition(url) * 1000) : undefined;
    });

    function sendToDevice(dev: SyncDevice) {
        const url = url$() ?? videoLoaded$()?.url;
        console.log("Send to device", {publicKey: dev.publicKey, url, lastProgressPosition});
        if(url)
            SyncBackend.sendToDevice(dev.publicKey, url, lastProgressPosition / 1000);
    }

    const [sideBarHidden$, setSideBarHidden] = createSignal(true);
    const [sideBarAutoHidden$, setSideBarAutoHidden] = createSignal(false);
    let showSideBarTimeout: NodeJS.Timeout | undefined = undefined;
    let hideSideBarTimeout: NodeJS.Timeout | undefined = undefined;
    const clearShowSideBarTimeout = () => {
        clearTimeout(showSideBarTimeout);
        showSideBarTimeout = undefined;
    };
    const clearHideSideBarTimeout = () => {
        clearTimeout(hideSideBarTimeout);
        hideSideBarTimeout = undefined;
    };
    const resetHideSideBarTimeout = () => {
        clearHideSideBarTimeout();
        hideSideBarTimeout = setTimeout(() => {
            setSideBarHidden(true);
            clearShowSideBarTimeout();
            setSideBarAutoHidden(true);
        }, 3000);
    };
    const handleSideBarMove = () => {
        if (!sideBarHidden$()) {
            resetHideSideBarTimeout();
        }

        if (showSideBarTimeout) {
            return;
        }

        showSideBarTimeout = setTimeout(() => {
            batch(() => {
                setSideBarHidden(false);
                clearShowSideBarTimeout();
                resetHideSideBarTimeout();
            });
        }, 350);
    };
    const handleSideBarMouseLeave = () => {
        batch(() => {
            setSideBarHidden(true);
            clearShowSideBarTimeout();
            clearHideSideBarTimeout();
            setSideBarAutoHidden(false);
        });
    };

    const videoState = video?.state;
    if (videoState) {
        createEffect(on(videoState, () => {
            setSideBarHidden(true);
        }));
    }

    const renderRecommendation = (item: Accessor<IPlatformVideo>) => {
        const bestThumbnail = createMemo(() => {
            const v = item();
            return (v && (v?.thumbnails?.sources?.length ?? 0) > 0) ? v!.thumbnails.sources[Math.max(0, v!.thumbnails.sources.length - 1)] : null;
        });

        return (
            <div style={{
                "margin-bottom": "8px",
                "margin-right": "12px",
                "display": "flex",
                "flex-direction": "row",
                "width": "calc(100% - 12px)",
                "align-items": "center",
                "overflow": "hidden",
                "gap": "8px",
                "border-radius": "8px"
            }} onClick={()=>{video?.actions.openVideo(item())}} use:focusable={{
                onPress: () => video?.actions.openVideo(item())
            }}>
                <img src={bestThumbnail()?.url} style="border-radius: 3px; height: 112px; width: 200px; cursor: pointer;" referrerPolicy='no-referrer' />
                <div style="display: flex; flex-direction: column; flex-grow: 1; overflow: hidden; cursor: pointer; margin-left: 10px;">
                    <div class={styles.recommendationItemTitle}>{item()?.name}</div>
                    <div class={styles.recommendationItemAuthor} style="margin-top: 6px">{item()?.author?.name}</div>
                    <div class={styles.recommendationItemAuthor} style="margin-top: 6px"><Show when={(item()?.viewCount ?? 0) > 0}>{toHumanNumber(item()?.viewCount)} views • </Show>{toHumanNowDiffString(item()?.dateTime)}</div>
                </div>
            </div>
        );
    };

    const handleExecuteRaid = (raid: LiveRaidEvent) => {
        video?.actions.openVideoByUrl(raid.targetUrl);
    };

    const scrollContainerWidth = createMemo(() => {
        if (video?.state() === VideoState.Maximized) {
            if (desiredMode$() === VideoMode.Standard) {
                return "calc(100vw - 48px)";
            } else {
                return "100vw";
            }
        }

        return undefined;
    });

    createEffect(() => {
        const s = video?.state();
        const shouldTrap = s === VideoState.Maximized || s === VideoState.Fullscreen;
        focus.setScopeMode(SCOPE_ID, shouldTrap ? "trap" : "off");
    });

    const showSendToDeviceOverlay = () => {
        UIOverlay.overlaySelectOnlineSyncDevice("Send to Device", "Select a device to send the video to.", (dev) => sendToDevice(dev));
    };

    function openCasting() {
        try {
            casting?.actions?.open?.();
        } catch (e) {
            console.warn("Casting picker open failed:", e);
        }
    }

    const copyShareUrl = async () => {
        await navigator.clipboard.writeText(shareUrl$() ?? "");
        UIOverlay.toast("Link copied to clipboard");
    };

    const renderShortsComments = () => (
        <div class={styles.shortsComments} use:focusScope={{
            id: "video-detail-view-shorts-comments",
            // Keys and controllers can't reach the comments from the player, as its directions change the video.
            initialMode: focus.lastInputSource() === "pointer" ? 'on' : 'trap'
        }}>
            <div class={styles.shortsCommentsHeader}>
                Comments
                <IconButton icon={ic_close} variant="ghost" iconInset="6px" onClick={() => setShortsCommentsVisible(false)} focusableOpts={{
                    onPress: () => setShortsCommentsVisible(false),
                    onBack: () => (setShortsCommentsVisible(false), true)
                }} />
            </div>
            <Show when={videoLoadedIsValid$() && commentsPager$.state === "ready" && commentsPager$()} keyed fallback={
                <div class={styles.shortsCommentsMessage}><Loader /></div>
            }>
                {(pager) => (
                    <Show when={pager.data.length > 0} fallback={
                        <div class={styles.shortsCommentsMessage}>
                            {pager.error ? (pager.error.title ?? pager.error.message ?? pager.error) : "No comments"}
                        </div>
                    }>
                        <ScrollContainer ref={shortsCommentsScrollContainerRef}>
                            <FlexibleArrayList outerContainerRef={shortsCommentsScrollContainerRef}
                                onEnd={onScrollEnd}
                                addedItems={pager.addedItemsEvent}
                                modifiedItems={pager.modifiedItemsEvent}
                                removedItems={pager.removedItemsEvent}
                                items={pager.data}
                                builder={(_, item) => (
                                    <CommentView
                                        style={{ "padding": "12px 16px" }}
                                        editable={false}
                                        comment={item()?.object}
                                        onClick={(ev) => handleContainerClick(ev)}
                                        onRepliesClicked={() => showReplies(item())}
                                        focusableOpts={item() ? {
                                            onPress: () => showReplies(item()),
                                            onBack: () => (setShortsCommentsVisible(false), true)
                                        } : undefined} />
                                )} />
                        </ScrollContainer>
                    </Show>
                )}
            </Show>
        </div>
    );

    const renderShortsPanel = () => (
        <div class={styles.shortsPanel} onWheel={(ev) => {
            if (shortsCommentsVisible$()) {
                ev.stopPropagation();
            }
        }}>
            <Show when={shortsCommentsVisible$()}>
                {renderShortsComments()}
            </Show>
            <div class={styles.shortsAuthor}>
                <Show when={isThumbnailValid$()}>
                    <img src={author$()?.thumbnail} style={{ cursor: authorCursor$() }} alt="author" onClick={onClickAuthor} referrerPolicy='no-referrer' />
                </Show>
                <div class={styles.shortsAuthorName} style={{ cursor: authorCursor$() }} onClick={onClickAuthor}>{author$()?.name}</div>
                <Show when={author$()?.url}>
                    <SubscribeButton small={true} author={author$()?.url} style={{ "width": "110px", "flex-shrink": 0 }} />
                </Show>
            </div>
            <div class={styles.shortsTitle}>{name$()}</div>
            <div class={styles.metadata}>{metadata$()}</div>
            <Show when={videoLoadedIsValid$()}>
                <RatingView rating={videoLoaded$()?.rating} />
            </Show>
            <div class={styles.shortsButtons}>
                <PillButton icon={iconComment} text="Comments" onClick={() => setShortsCommentsVisible(!shortsCommentsVisible$())} />
                <PillButton icon={iconLink} text="Copy link" onClick={copyShareUrl} />
            </div>
        </div>
    );

    const renderShortsNavigation = () => (
        <div class={styles.shortsNavigation}>
            <IconButton icon={ic_minimize} alt="previous" width="56px" height="56px" iconInset="14px" style={{ transform: "rotate(180deg)", opacity: video?.index() === 0 ? 0.3 : undefined }} onClick={() => navigateShorts(-1)} />
            <IconButton icon={ic_minimize} alt="next" width="56px" height="56px" iconInset="14px" style={{ opacity: (video?.index() ?? 0) + 1 >= (video?.queue()?.length ?? 0) ? 0.3 : undefined }} onClick={() => navigateShorts(1)} />
        </div>
    );

    return (
        <div ref={containerRef} class={styles.container} style={{
            "top": isMinimized() ? `${minimizedPosition().y}px` : "0px",
            "left": isMinimized() ? `${minimizedPosition().x}px` : "0px",
            "height": isMinimized() ? `${minimizedHeight()}px` : undefined,
            "width": isMinimized() ? `${minimizedWidth()}px` : undefined,
            //"transition": transition(),
            "display": video?.state() === VideoState.Maximized || video?.state() === VideoState.Minimized || video?.state() === VideoState.Fullscreen ? "flex" : "none",
            "flex-direction": "row"
        }} classList={{ [styles.minimized]: isMinimized() }} use:focusScope={{
            id: SCOPE_ID,
            initialMode: 'off',
            // The player registers for focus, not the element around it.
            defaultFocus: () => videoPlayer,
            onBack: () => {
                if (!isShortsView$() || video?.state() !== VideoState.Maximized || !shortsCommentsVisible$()) {
                    return false;
                }
                setShortsCommentsVisible(false);
                return true;
            }
        }}>
            <Show when={video?.state() === VideoState.Maximized && desiredMode$() === VideoMode.Standard}>
                <SideBar alwaysMinimized={true} onNavigate={() => minimize()}></SideBar>
            </Show>
            <ScrollContainer ref={scrollContainerRef} scrollToTopButton={true} scrollStyle={{ 
                "overflow-y": isMinimized() || isShortsView$() ? "hidden" : "scroll", 
                width: scrollContainerWidth()
            }}>
                <Show when={video?.state() !== VideoState.Minimized && mode() !== VideoMode.Theatre}>
                    <div style="display: flex; flex-direction: row; justify-content: center; align-items: center">
                        <div style={{
                            "width": "calc(100% - 80px)",
                            "display": "flex",
                            "flex-direction": "row",
                            "margin-left": "40px",
                            "margin-right": "40px",
                            "max-width": `${maximumColumnWidth() - 80}px`,
                            "margin-top": "16px",
                            "margin-bottom": "16px",
                            "align-items": "center"
                        }}>
                            <IconButton
                                icon={ic_chevron_down}
                                variant="ghost"
                                shape="rounded"
                                width="40px"
                                height="40px"
                                iconInset="12px"
                                style={{ "flex-shrink": 0 }}
                                onClick={() => minimize()} />
                            <Show when={false /*Search from video=>search seems fundamentally broken*/}>
                                <SearchBar onSearch={async (q, c) => {
                                    if (await SearchBackend.isContentDetailsUrl(q)) {
                                        video?.actions.openVideoByUrl(q);
                                    } else {
                                        navigate("/web/search?q=" + encodeURIComponent(q) + "&type=" + c);
                                        minimize(); 
                                    }
                                }} style={{ "flex-grow": 1, "max-width": "700px", "margin-left": "24px" }} defaultSearchType={ContentType.MEDIA} />
                            </Show>
                            <div style="flex-grow: 1"></div>
                            <IconButton
                                icon={ic_close}
                                variant="ghost"
                                shape="rounded"
                                width="40px"
                                height="40px"
                                iconInset="12px"
                                style={{ "flex-shrink": 0 }}
                                onClick={() => close()} />
                        </div>
                    </div>
                </Show>
                <StickyShrinkOnScrollContainer outerContainerRef={scrollContainerRef}
                    minimumHeight={minimumMaximumHeight().minimum}
                    maximumHeight={minimumMaximumHeight().maximum}
                    heightChanged={(newHeight) => setCurrentPlayerHeight(newHeight)}
                    sticky={mode() === VideoMode.Theatre && theatrePinned() || isMinimized()}>
                    <div style="height: 100%;" classList={{ [styles.shortsLayout]: isShortsView$() }} ref={videoContainer} onWheel={handleShortsWheel}>
                        <VideoPlayerView ref={setVideoPlayerContainerRef}
                            video={videoLoaded$()}
                            chapters={!isMinimized() && videoLoadedIsValid$() && videoChapters$.state === "ready" ? videoChapters$() : undefined}
                            eventMoved={eventMoved}
                            eventRestart={eventRestart}
                            resumePosition={resumePosition$()}
                            onProgress={handleVideoProgress}
                            onPositionChanged={handlePositionChanged}
                            onVideoDimensionsChanged={handleVideoDimensions} 
                            onToggleSubtitles={() => {
                                const subtitleSources = subtitleSources$();
                                const videoObj = videoLoaded$();
                                const originalSource = videoSource$();
                                if (!subtitleSources || subtitleSources.length < 1 || !videoObj || !originalSource) {
                                    return;
                                }

                                let subtitleIndexToSet = -1;
                                if (originalSource.subtitle === -1) {
                                    subtitleIndexToSet = selectBestSubtitleIndex(subtitleSources, getPreferredSubtitleLanguage());
                                    setPreferredSubtitleLanguage(subtitleSources[subtitleIndexToSet]?.language);
                                }
                                                                      
                                setVideoSource({
                                    url: videoObj.url,
                                    video: originalSource.video,
                                    videoIsLocal: originalSource.videoIsLocal,
                                    audio: originalSource.audio,
                                    audioIsLocal: originalSource.audioIsLocal,
                                    subtitle: subtitleIndexToSet,
                                    subtitleIsLocal: false,
                                    thumbnailUrl: getBestThumbnail(videoObj?.thumbnails)?.url,
                                    isLive: videoObj?.isLive ?? false,
                                    shouldResume: true
                                } as SourceSelected);
                            }}
                            onIsPlayingChanged={handleIsPlayingChanged}
                            source={videoSource$()}
                            onReady={setVideoPlayerViewHandle}
                            sourceQuality={videoQuality$()}
                            onPlayerQualityChanged={(number)=>{setPlayerQuality(number)}}
                            umpVideoKey={umpVideoKey$()}
                            umpAudioKey={umpAudioKey$()}
                            onUmpInitialVideoFormat={(format) => setUmpVideoKey(format.key)}
                            onUmpFormats={(video, audio) => { setUmpVideoFormats(video); setUmpAudioFormats(audio); }}
                            onUmpActiveFormat={(role, format) => role == "video" ? setUmpActiveVideo(format) : setUmpActiveAudio(format)}
                            dashVideoRepresentationId={dashVideoRepresentationId$()}
                            dashAudioTrackKey={dashAudioTrackKey$()}
                            preferredAudioLanguage={preferredAudioLanguage$()}
                            preferOriginalAudio={preferOriginalAudio$()}
                            onDashTracks={(tracks) => setDashTracks(tracks)}
                            onDashActiveRepresentation={(representationId) => setDashActiveRepresentationId(representationId)}
                            onSettingsDialog={(ev) => onShowSettings()} 
                            lockOverlay={showSettings$()} 
                            volume={video?.volume()}
                            playbackSpeed={playbackSpeed$()}
                            onVolumeChanged={(volume) => video?.actions?.setVolume?.(volume)}
                            onFullscreenChange={handleFullscreenChange}
                            onEnded={handleEnded}
                            onError={handleError}
                            onFallbackSource={(sources, source) => batch(() => {
                                setDashAudioTrackKey(undefined);
                                setUmpAudioKey(undefined);
                                setFallbackSources(sources);
                                setVideoSource(source);
                            })}
                            onPreviousVideo={() => {
                                const currentIndex = video?.index();
                                if (currentIndex === undefined) {
                                    return;
                                }

                                const nextIndex = previousVideoIndex();
                                if (nextIndex !== undefined) {
                                    if (nextIndex === currentIndex) {
                                        eventRestart.invoke();
                                    } else {
                                        video?.actions?.setIndex(nextIndex);
                                    }
                                }
                            }}
                            onNextVideo={(() => {
                                const currentIndex = video?.index();
                                if (currentIndex === undefined) {
                                    return;
                                }

                                const nextIndex = nextVideoIndex();
                                if (nextIndex !== undefined) {
                                    if (nextIndex === currentIndex) {
                                        eventRestart.invoke();
                                    } else {
                                        video?.actions?.setIndex(nextIndex);
                                    }
                                }
                            })}
                            onVerticalNavigation={isShortsView$() ? navigateShorts : undefined}
                            onIncreasePlaybackSpeed={() => setPlaybackSpeed(Math.min(2.25, playbackSpeed$() + 0.25))}
                            onDecreasePlaybackSpeed={() => setPlaybackSpeed(Math.max(0.25, playbackSpeed$() - 0.25))}
                            onOpenSearch={() => {
                                if (video?.state() === VideoState.Maximized || video?.state() === VideoState.Fullscreen) {
                                    minimize();
                                    const el = document.getElementById("main-search");
                                    requestAnimationFrame(() => el?.focus());
                                }
                            }}
                            onSetScrubbing={(scrubbing) => {
                                isScrubbing = scrubbing;
                            }}
                            onVerifyToggle={verifyToggle}
                            buttons={
                                <>
                                    <Show when={!isMinimized() && !video?.shorts() && mode() === VideoMode.Theatre && focus.lastInputSource() === "pointer"}>
                                        <img src={video?.theatrePinned() ? pinned_fill : pinned} class={styles.pinned} alt="pin theatre" onClick={() => video?.actions?.setTheatrePinned(!video?.theatrePinned())} onDblClick={(e) => e.stopPropagation()} />
                                    </Show>
                                    <Show when={!shouldShowQueue() && !video?.shorts()}>
                                        <img src={video?.repeat() ? loop_active : loop_inactive} class={styles.loop} alt="loop" onClick={() => video?.actions?.setRepeat(!video?.repeat())} onDblClick={(e) => e.stopPropagation()} />
                                    </Show>
                                </>
                            }
                            handleTheatre={video?.shorts() ? undefined : () => {
                                if (mode() === VideoMode.Standard) {
                                    video?.actions?.setDesiredMode(VideoMode.Theatre);
                                } else {
                                    video?.actions?.setDesiredMode(VideoMode.Standard);
                                }
                            }}
                            handleEscape={() => {
                                /*if (video?.state() === VideoState.Maximized) {
                                    minimize();
                                } else if (video?.state() === VideoState.Minimized) {
                                    close();
                                }*/
                            }}
                            handleMinimize={() => {
                                if (video?.state() === VideoState.Minimized) {
                                    maximize();
                                } else {
                                    minimize();
                                }
                            }}
                            leftButtonContainerStyle={isMinimized() ? {
                                "width": "calc(100% - 48px)"
                            } : isShortsWindowed$() ? {
                                "width": "calc(100% - 156px)"
                            } : {}}
                            rightButtonContainerStyle={{
                                "display": (isMinimized() ? "none" : undefined),
                                "width": isShortsWindowed$() ? "96px" : undefined
                            }}
                            compactControls={isShortsWindowed$()}
                            hideCutOffTime={isMinimized() && !!video?.shorts()}
                            style={{
                                ... (mode() === VideoMode.Standard) ? {
                                    width: standardDimensions().width + "px",
                                    height: standardDimensions().height + "px",
                                    "margin-left": dimensions().width > maximumColumnWidth() ? `${(dimensions().width - maximumColumnWidth()) / 2 + 40}px` : "40px",
                                    "margin-right": "40px",
                                    "border-radius": "10px",
                                    "overflow": "hidden"
                                } : {},
                                ... isShortsView$() && video?.state() !== VideoState.Fullscreen ? {
                                    width: shortsPlayerWidth$() + "px",
                                    "grid-column": 2,
                                    "grid-row": 1,
                                    "border-radius": "10px",
                                    "overflow": "hidden"
                                } : {},
                                //transition: "width 0.15s ease, height 0.15s ease, margin-left 0.15s ease, margin-right 0.15s ease, border-radius 0.15s ease"
                            }}
                            videoOverlay={<div ref={shortsSlidesRef} class={styles.shortsSlides} style={{ display: isCasting$() ? "none" : undefined }}></div>}
                            loaderUI={
                                <>
                                    <img src={ic_minimize} class={styles.minimize} alt="minimize" onClick={onMinimize} style={{ transform: isMinimized() ? "rotate(-180deg)" : undefined }} />
                                    <img src={ic_close} class={styles.close} alt="close" onClick={onClose} />
                                </>
                            }
                            fullscreen={video?.state() === VideoState.Fullscreen}
                            focusable={true}
                            onOptions={() => {
                                setShowSettings(true);
                            }}
                        >
                            <img src={ic_minimize} class={styles.minimize} alt="minimize" onClick={onMinimize} style={{ transform: isMinimized() ? "rotate(-180deg)" : undefined }} onDblClick={(e) => e.stopPropagation()} />
                            <img src={ic_close} class={styles.close} alt="close" onClick={onClose} onDblClick={(e) => e.stopPropagation()} />
                            <Show when={isShortsView$()}>
                                <img src={shortEndIcon$()} class={styles.shortsLoop} alt={shortEndText$()} title={shortEndText$()} onClick={(e) => {
                                    changeShortEnd();
                                    e.stopPropagation();
                                }} onDblClick={(e) => e.stopPropagation()} />
                            </Show>
                            <Show when={isMinimized()}>
                                <DragArea class={styles.draggable} onDrag={handleDrag} onIsDraggingChanged={handleIsDraggingChanged} />
                                <ResizeHandle class={styles.resizable} onResize={handleResizeHandleDrag} onIsResizingChanged={handleIsDraggingChanged} />
                            </Show>
                            <Show when={!isMinimized()}>
                                <SettingsMenu
                                    style={{ position: "absolute", right: "60px", bottom: "125px", "max-height": "calc(100% - 200px)" }}
                                    menu={settingsDialogMenu$()}
                                    show={showSettings$() ?? false}
                                    onHide={onHideSettings} />
                            </Show>
                        </VideoPlayerView>
                        <Show when={isShortsView$()}>
                            <Show when={currentVideo$()} fallback={
                                <div class={styles.shortsPanel}>Loading Shorts...</div>
                            }>
                                {renderShortsNavigation()}
                                {renderShortsPanel()}
                            </Show>
                        </Show>
                    </div>
                </StickyShrinkOnScrollContainer>
                <Show when={!video?.shorts()}><div style={{
                    "padding-bottom": "10px",
                    display: "flex",
                    "justify-content": "center"
                }}>
                    <div class={styles.containerContainer} style={{
                        "max-width": `${maximumColumnWidth()}px`
                    }}>
                        <div class={styles.containerLeft} style={{ width: shouldHideSideBar() ? "100%" : undefined }}>
                            <div class={styles.headerContainer}>
                                <div class={styles.containerTitle}>
                                    <div class={styles.title} ondragstart={(ev)=>preventDragDrop(ev)}>{name$()}</div>
                                    <div class={styles.metadata}>{metadata$()}</div>
                                </div>
                                <div class={styles.buttonList}>
                                    <div style="margin: 7px;;">
                                        <RatingView rating={videoLoaded$()?.rating} />
                                    </div>
                                    <Show when={(StateSync.devicesOnline$()?.length ?? 0) > 0}>
                                        <PillButton icon={ic_sync} text="Send To Device" onClick={showSendToDeviceOverlay} focusableOpts={{
                                            onPress: showSendToDeviceOverlay
                                        }} />
                                    </Show>
                                    <PillButton icon={share} text="Share" onClick={() => { UIOverlay.overlayShare(shareUrl$()) }} focusableOpts={{
                                        onPress: () => UIOverlay.overlayShare(shareUrl$())
                                    }} />
                                    <Show when={!videoLoaded$.loading && !(videoLoaded$()?.isLive === true)}>
                                        <PillButton icon={iconDownload} text="Download" onClick={() => { download() }} focusableOpts={{
                                            onPress: download
                                        }} />
                                    </Show>
                                    <PillButton icon={add} text="Add to" onClick={() => { UIOverlay.overlayAddToPlaylist(videoLoaded$()!, ()=>{}) }} focusableOpts={{
                                        onPress: () => UIOverlay.overlayAddToPlaylist(videoLoaded$()!, ()=>{})
                                    }} />
                                </div>
                            </div>
                            <div class={styles.authorContainer}>
                                <Show when={isThumbnailValid$()}>
                                    <img src={author$()?.thumbnail} class={styles.author} style={{ cursor: authorCursor$() }} alt="author" onClick={onClickAuthor} referrerPolicy='no-referrer' />
                                </Show>
                                <div class={styles.authorDescription} style={{
                                    "margin-left": isThumbnailValid$() ? undefined : "40px"
                                }}>
                                    <div class={styles.authorName} style={{ cursor: authorCursor$() }} onClick={onClickAuthor} use:focusable={{
                                        onPress: onClickAuthor
                                    }}>{author$()?.name}</div>
                                    <div style="flex-grow:1;"></div>
                                    <Show when={(author$()?.subscribers ?? 0) > 0}>
                                        <div class={styles.authorMetadata} style={{ cursor: authorCursor$() }} onClick={onClickAuthor}>{toHumanNumber(author$()?.subscribers)} subscribers</div>
                                        <div style="flex-grow:1;"></div>
                                    </Show>
                                </div>

                                <SubscribeButton author={author$()?.url} style={{"margin-top": "29px"}} focusable={true} />

                                <div style="flex-grow: 1;">
                                </div>

                                <div class={styles.authorRightButtonsContainer}>
                                    <Show when={false}>
                                        <CustomButton
                                            text="Support"
                                            icon={donate}
                                            background="linear-gradient(331deg, rgba(219, 139, 19, 0.04) 3.28%, rgba(251, 198, 119, 0.04) 91.95%);"
                                            border="1px solid var(--Linear, #DB8B13)"
                                            style={{
                                                color: "#FBC677"
                                            }} />
                                        <CustomButton
                                            text="Visit Store"
                                            icon={store}
                                            background="linear-gradient(331deg, rgba(219, 139, 19, 0.04) 3.28%, rgba(251, 198, 119, 0.04) 91.95%);"
                                            border="1px solid var(--9-ae-151, #9AE151)"
                                            style={{
                                                color: "#9AE151"
                                            }} />
                                    </Show>
                                </div>
                            </div>
                            <div class={styles.descriptionContainer} ref={descriptionContainerRef}>
                                <div class={styles.description} style={{
                                    "max-height": fullDescriptionVisible$() ? undefined : "200px"
                                }} innerHTML={description()} onClick={(ev) => handleContainerClick(ev)} ondragstart={(ev)=>preventDragDrop(ev)} />
                                <div class={styles.showMoreShowLessFade} style={{
                                    "display": fullDescriptionVisible$() ? "none" : "block"
                                }}>
                                </div>
                                <div class={styles.showMoreShowLess} onClick={(ev) => handleDescriptionClick(ev)} use:focusable={{
                                    onPress: () => {
                                        setFullDescriptionVisible(!fullDescriptionVisible$());
                                        if (!fullDescriptionVisible$()) {
                                            descriptionContainerRef?.scrollIntoView();
                                        }
                                    }
                                }}>
                                    Show {fullDescriptionVisible$() ? "less" : "more"}
                                </div>
                            </div>

                            <Show when={shouldHideSideBar() && shouldShowQueue()}>
                                <PlaybackQueue index={video?.index() ?? 0}
                                    scrollContainerStyle={{
                                        "max-height": "300px"
                                    }}
                                    videos={video?.queue() ?? []}
                                    repeat={video?.repeat()}
                                    shuffle={video?.shuffle()}
                                    style={{
                                        "margin-right": "40px",
                                        "margin-left": "40px",
                                        "margin-top": "28px"
                                    }} onVideoClick={(v) => {
                                        const index = video?.queue()?.findIndex(x => x === v);
                                        if (index !== undefined) {
                                            video?.actions?.setIndex(index);
                                        }
                                    }} onShuffleClick={() => {
                                        video?.actions?.setShuffle(!video?.shuffle());
                                    }} onRepeatClick={() => {
                                        video?.actions?.setRepeat(!video?.repeat());
                                    }} onSwap={(index1, index2) => video?.actions.swapInQueue(index1, index2)} onVideoRemoved={(index) => {
                                        video?.actions.removeFromQueue(index);
                                    }} />
                            </Show>

                            <Show when={shouldHideSideBar() && videoLoadedIsValid$() && hasLiveChat$() && shouldShowNativeChat$()}>
                                <LiveChatWindow onExecuteRaid={handleExecuteRaid} viewCount={videoLoaded$()?.viewCount ?? 0} style={{
                                    'margin-top': '30px',
                                    "width": "calc(100% - 80px)",
                                    "margin-right": "40px",
                                    "margin-left": "40px"
                                }} />
                            </Show>

                                <Show when={shouldHideSideBar() && hasRemoteLiveChat$()}>
                                    <Show when={liveChatWindow$()?.error}>
                                        <div class={styles.liveChatError}>
                                            {liveChatWindow$()?.error}
                                        </div>
                                    </Show>
                                    <Show when={!liveChatWindow$()?.error && liveChatWindow$()?.url}>
                                        <LiveChatRemoteWindow descriptor={liveChatWindow$()!} style={{
                                            'margin-top': '30px',
                                            "width": "calc(100% - 80px)",
                                            "margin-right": "40px",
                                            "margin-left": "40px"
                                        }} />
                                    </Show>
                                </Show>

                            <Show when={shouldHideSideBar() && recommendationsVisible$()}>
                                <div style={{
                                    "width": "calc(100% - 80px)",
                                    "margin-right": "40px",
                                    "margin-left": "40px",
                                    "margin-top": "28px"
                                }} class={styles.recommendations}>
                                    <HorizontalScrollContainer ref={horizontalScrollRecommendContainerRef} subtle={true}>
                                        <HorizontalFlexibleArrayList outerContainerRef={horizontalScrollRecommendContainerRef}
                                            onEnd={onScrollEndRecommendations}
                                            addedItems={recomPager$()?.addedItemsEvent}
                                            modifiedItems={recomPager$()?.modifiedItemsEvent}
                                            removedItems={recomPager$()?.removedItemsEvent}
                                            items={recomPager$()?.data}
                                            builder={(_, item) => {
                                                return (
                                                    <VideoThumbnailView 
                                                        style={{"margin-bottom": "10px", "width": "236px", "box-sizing": "border-box", "padding-right": "16px" }}
                                                        imageStyle={{"height": "124px", "width": "220px"}}
                                                        video={item()}
                                                        onClick={()=>{video?.actions.openVideo(item())}}
                                                        focusableOpts={item() ? {
                                                            onPress: () => video?.actions.openVideo(item())
                                                        } : undefined}
                                                    />
                                                );
                                            }} />
                                    </HorizontalScrollContainer>
                                </div>
                            </Show>

                            <Switch>
                                <Match when={!videoLoadedIsValid$() || commentsPager$.state !== "ready"}>
                                    <div style="width: 100%; height: 100px; margin: 30px; display: grid; justify-items: center;">
                                        <Loader />
                                    </div>
                                </Match>
                                <Match when={videoLoadedIsValid$() && commentsPager$.state == "ready" && !videoSource$()?.isLive}>
                                    <>
                                        <Show when={commentsPager$() && (commentsPager$().data?.length ?? 0) > 0}>
                                            <div class={styles.commentHeader}>
                                                <div class={styles.commentHeaderTitle}>Comments</div>
                                                <Show when={false}>
                                                    <ToggleButtonGroup items={[ "Polycentric", "Platform" ]} 
                                                        defaultSelectedItem={activeCommentSection$() === COMMENT_SECTION_POLYCENTRIC ? "Polycentric" : "Platform" } 
                                                        onItemChanged={(i) => setActiveCommentSection(i === "Polycentric" ? COMMENT_SECTION_POLYCENTRIC : COMMENT_SECTION_PLATFORM)} 
                                                        style={{ "margin-left": "24px" }} />
                                                </Show>
                                            </div>
                                        </Show>
                                        <Show when={activeCommentSection$() === COMMENT_SECTION_POLYCENTRIC}>
                                            <div class={styles.addComment}>
                                                Add a comment
                                            </div>
                                        </Show>
                                        <Show when={!commentsPager$()?.error}>
                                            <FlexibleArrayList outerContainerRef={scrollContainerRef}
                                                onEnd={onScrollEnd}
                                                addedItems={commentsPager$()?.addedItemsEvent}
                                                modifiedItems={commentsPager$()?.modifiedItemsEvent}
                                                removedItems={commentsPager$()?.removedItemsEvent}
                                                items={commentsPager$()?.data}
                                                builder={(_, item) => {
                                                    const onRepliesClicked = () => showReplies(item());

                                                    return (
                                                        <CommentView
                                                            style={{
                                                                "padding-left": "40px",
                                                                "padding-right": "40px",
                                                                "padding-top": "16px",
                                                                "padding-bottom": "16px"
                                                            }}
                                                            editable={activeCommentSection$() === COMMENT_SECTION_POLYCENTRIC}
                                                            comment={item()?.object}
                                                            onClick={(ev) => handleContainerClick(ev)}
                                                            onRepliesClicked={onRepliesClicked}
                                                            focusableOpts={item() ? {
                                                                onPress: () => onRepliesClicked()
                                                            } : undefined} />
                                                    );
                                                }}
                                                /*overscan={10}*/ />
                                        </Show>
                                        <Show when={commentsPager$()?.error}>
                                            <div style="margin: 40px; text-align: center; color: #AA5555;">
                                                {(typeof commentsPager$()?.error == 'string') ? commentsPager$()?.error : commentsPager$()?.error.title}
                                            </div>
                                        </Show>
                                    </>
                                </Match>
                            </Switch>
                        </div>
                        <Show when={!shouldHideSideBar()}>
                            <div class={styles.containerRight} style={{
                                ... (mode() === VideoMode.Standard) ? {
                                    "margin-top": `-${standardDimensions().height}px`
                                } : {},
                                ... (mode() === VideoMode.Theatre) ? {
                                    "margin-top": "28px"
                                } : {}
                            }}>
                                <Show when={shouldShowQueue()}>
                                    <PlaybackQueue index={video?.index() ?? 0}
                                        videos={video?.queue() ?? []}
                                        repeat={video?.repeat()}
                                        shuffle={video?.shuffle()}
                                        style={{
                                            "margin-right": "40px",
                                            "width": "calc(100% - 40px)"
                                        }} onVideoClick={(v) => {
                                            const index = video?.queue()?.findIndex(x => x === v);
                                            if (index !== undefined) {
                                                video?.actions?.setIndex(index);
                                            }
                                        }} onShuffleClick={() => {
                                            video?.actions?.setShuffle(!video?.shuffle());
                                        }} onRepeatClick={() => {
                                            video?.actions?.setRepeat(!video?.repeat());
                                        }} onSwap={(index1, index2) => video?.actions.swapInQueue(index1, index2)} onVideoRemoved={(index) => {
                                            video?.actions.removeFromQueue(index);
                                        }} />
                                </Show>

                                <Show when={videoLoadedIsValid$() && hasLiveChat$() && shouldShowNativeChat$()}>
                                    <LiveChatWindow onExecuteRaid={handleExecuteRaid} viewCount={videoLoaded$()?.viewCount ?? 0} style={{
                                        'height': '640px',
                                        "margin-right": "40px",
                                        "width": "calc(100% - 40px)"
                                    }} />
                                </Show>
                                
                                <Show when={hasRemoteLiveChat$()}>
                                    <Show when={liveChatWindow$()?.error}>
                                        <div class={styles.liveChatError}>
                                            {liveChatWindow$()?.error}
                                        </div>
                                    </Show>
                                    <Show when={!liveChatWindow$()?.error && liveChatWindow$()?.url}>
                                        <LiveChatRemoteWindow descriptor={liveChatWindow$()!} style={{
                                            'height': '640px',
                                            "margin-right": "40px",
                                            "width": "calc(100% - 40px)"
                                        }} />
                                    </Show>
                                </Show>

                                <Show when={videoLoadedIsValid$() && recommendationsVisible$()}>
                                    <div style={{
                                        "margin-right": "20px",
                                        "width": "calc(100% - 20px)"
                                    }}>
                                        <FlexibleArrayList style={{
                                            display: "flex",
                                            gap: "8px",
                                            "flex-direction": "column"
                                        }}
                                            outerContainerRef={scrollContainerRef}
                                            onEnd={onScrollEndRecommendations}
                                            addedItems={recomPager$()?.addedItemsEvent}
                                            modifiedItems={recomPager$()?.modifiedItemsEvent}
                                            removedItems={recomPager$()?.removedItemsEvent}
                                            items={recomPager$()?.data}
                                            builder={(_, item) => renderRecommendation(item)} />
                                    </div>
                                </Show>
                            </div>
                        </Show>
                    </div>
                </div></Show>
            </ScrollContainer>
            <Show when={repliesVisible$()}>
                <div style={{
                    "position": "absolute",
                    "left": 0,
                    "bottom": 0,
                    "width": "100vw",
                    "height": "100vh",
                    "display": "flex",
                    "background-color": "rgba(15, 15, 15, 0.86)",
                    "justify-content": "center",
                    "align-items": "center",
                    "z-index": mode() === VideoMode.Theatre ? 2 : undefined
                }} onClick={() => hideReplies()}>
                    <Show when={repliesPager$()} fallback={<Loader></Loader>}>
                        <div style="border-radius: 12px; border: 1px solid #2E2E2E; background: #141414; box-shadow: 0px 63px 80px 0px rgba(0, 0, 0, 0.31), 0px 40.833px 46.852px 0px rgba(0, 0, 0, 0.24), 0px 24.267px 25.481px 0px rgba(0, 0, 0, 0.19), 0px 12.6px 13px 0px rgba(0, 0, 0, 0.16), 0px 5.133px 6.519px 0px rgba(0, 0, 0, 0.12), 0px 1.167px 3.148px 0px rgba(0, 0, 0, 0.07); display: flex; flex-direction: column; width: 80vw; max-width: 700px; max-height: 80vh; overflow: hidden;" onClick={(e) => {
                            e.stopPropagation();
                            e.preventDefault();
                        }}  use:focusScope={{
                            id: "video-detail-view-replies-overlay",
                            initialMode: 'trap'
                        }}>
                            <div style="display: flex; flex-direction: row; width: calc(100% - 40px); margin-top: 20px; margin-left: 20px; margin-right: 20px; margin-bottom: 20px;">
                                <IconButton icon={icon_back} onClick={(e) => {
                                    hideReplies();
                                    e.stopPropagation();
                                    e.preventDefault();
                                }} />
                                <div style="flex-grow: 1"></div>
                                <div onClick={(e) => {
                                    hideReplies();
                                    e.stopPropagation();
                                    e.preventDefault();
                                }} style="width: 32px; height: 32px; border-radius: 50%; background: #2E2E2E; display: flex; align-items: center; justify-content: center; cursor: pointer;">
                                    <img src={icon_close} style="width: 19px; height: 19px;" />
                                </div>
                            </div>
                            <ScrollContainer ref={repliesOverlayScrollContainerRef} scrollToTopButton={true}>
                                <For each={repliesParents$()}>
                                    {(item, i) => {
                                        return (<CommentView editable={activeCommentSection$() === COMMENT_SECTION_POLYCENTRIC}
                                            comment={item}
                                            onClick={(ev) => handleContainerClick(ev)}
                                            style={{
                                                "background-color": "#2E2E2E",
                                                "border-radius": "8px",
                                                "overflow": "hidden",
                                                "padding-left": "12px",
                                                "padding-right": "12px",
                                                "padding-top": "12px",
                                                "padding-bottom": "12px",
                                                "margin-left": "20px",
                                                "margin-right": "20px",
                                                "width": "calc(100% - 40px)"
                                            }} />);
                                    }}
                                </For>
                                <FlexibleArrayList outerContainerRef={repliesOverlayScrollContainerRef}
                                    addedItems={repliesPager$()?.addedItemsEvent}
                                    modifiedItems={repliesPager$()?.modifiedItemsEvent}
                                    removedItems={repliesPager$()?.removedItemsEvent}
                                    onEnd={onRepliesScrollEnd}
                                    items={repliesPager$()!.data}
                                    builder={(_, item) => {
                                        const onRepliesClicked = () => { 
                                            const parent = item();
                                            if (!parent) {
                                                return;
                                            }

                                            const parents = repliesParents$() ?? [];
                                            batch(async () => {
                                                setRepliesParents([ ... parents, parent?.object ]);
                                                setRepliesPager(await DetailsBackend.repliesPager(parent.refID ?? ""));
                                            });
                                        };

                                        return (
                                            <CommentView
                                                style={{
                                                    "margin-left": "20px",
                                                    "margin-right": "20px",
                                                    "padding-top": "32px",
                                                    "width": "calc(100% - 40px)"
                                                }}
                                                editable={activeCommentSection$() === COMMENT_SECTION_POLYCENTRIC}
                                                comment={item()?.object}
                                                onClick={(ev) => handleContainerClick(ev)}
                                                onRepliesClicked={onRepliesClicked}
                                                focusableOpts={item() ? {
                                                    onPress: onRepliesClicked,
                                                    onBack: () => (hideReplies(), true)
                                                } : undefined} />
                                        );
                                    }}
                                    /*overscan={10}*/ />
                                <div style="height: 20px"></div>
                            </ScrollContainer>
                        </div>
                    </Show>
                </div>
            </Show>
            <Show when={video?.state() === VideoState.Maximized && desiredMode$() === VideoMode.Theatre}>
                <div style={{ "position": "absolute", "left": "0px", "top": "0px", "z-index": 2, "width": sideBarHidden$() ? "10px" : undefined, "cursor": sideBarAutoHidden$() && sideBarHidden$() ? "none" : undefined }} onMouseMove={handleSideBarMove} onMouseLeave={handleSideBarMouseLeave}>
                    <SideBar alwaysMinimized={true} onNavigate={() => minimize()} style={{ "transition": "transform 0.3s ease-in-out" }} classList={{ [styles.sideBarHidden]: sideBarHidden$() }} onMoreOpened={() => setSideBarHidden(true)}></SideBar>
                </div>
            </Show>
            <Show when={video?.state() === VideoState.Maximized}>
                <div style={{"position": "absolute", "bottom": "8px", "right": repliesPager$() ? "12px" : "20px", "z-index": mode() === VideoMode.Theatre ? 2 : undefined}}>
                    <ControllerOverlay />
                </div>
            </Show>
        </div>
    );
};

export default VideoDetailView;
