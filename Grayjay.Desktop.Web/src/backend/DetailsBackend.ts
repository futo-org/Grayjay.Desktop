import { Backend } from "./Backend";
import { RefItem } from "./models/RefItem";
import { ILiveChatWindowDescriptor } from "./models/comments/ILiveChatWindowDescriptor";
import { ISerializedComment } from "./models/comments/ISerializedComment";
import { IPlatformContent } from "./models/content/IPlatformContent";
import { IPlatformPostDetails } from "./models/content/IPlatformPostDetails";
import { IChapter } from "./models/contentDetails/IChapter";
import { IPlatformVideoDetails } from "./models/contentDetails/IPlatformVideoDetails";
import { ISeekThumbnailResult } from "./models/contentDetails/ISeekThumbnail";
import { IVideoDownload } from "./models/downloads/IVideoDownload";
import { IVideoLocal } from "./models/downloads/IVideoLocal";
import { Pager } from "./models/pagers/Pager";


// The backend applies only the newest load or close per window.
// Ids only grow within a page: every page load gets a new WindowID and so a new backend state.
let lastVideoRequestId = 0;
const pendingVideoRequestIds = new Set<number>();

export abstract class DetailsBackend {

    static async postLoad(url: string): Promise<IPostLoadResult> {
        return await Backend.GET("/details/PostLoad?url=" + encodeURIComponent(url));
    }
    static async postCurrent(): Promise<IPostLoadResult> {
        return await Backend.GET("/details/PostCurrent");
    }

    static nextVideoRequestId(): number {
        return ++lastVideoRequestId;
    }
    static async videoLoad(url: string, requestId: number = DetailsBackend.nextVideoRequestId(), freshClient = false, saveHistory = true): Promise<IVideoLoadResult> {
        pendingVideoRequestIds.add(requestId);
        try {
            const result: IVideoLoadResult = await Backend.GET("/details/VideoLoad?url=" + encodeURIComponent(url) + "&requestId=" + requestId + "&freshClient=" + freshClient + "&saveHistory=" + saveHistory);
            // A load or close sent after this one owns the view, even when its response arrives first.
            return DetailsBackend.isNewestVideoRequest(requestId) ? { ...result, requestId } : { ...result, requestId, superseded: true };
        } finally {
            pendingVideoRequestIds.delete(requestId);
        }
    }
    static async videoClose(): Promise<void> {
        await Backend.GET("/details/VideoClose?requestId=" + (++lastVideoRequestId));
    }
    static isNewestVideoRequest(requestId: number): boolean {
        return requestId === lastVideoRequestId;
    }
    static isNewestVideoLoadPending(): boolean {
        return pendingVideoRequestIds.has(lastVideoRequestId);
    }
    static async videoCurrent(): Promise<PagerResult<IPlatformVideoDetails>> {
        return await Backend.GET("/details/VideoCurrent");
    }

    static async commentsLoad(): Promise<PagerResult<RefItem<ISerializedComment>>> {
        return await Backend.GET("/details/CommentsLoad");
    }
    static async commentsNextPage(): Promise<PagerResult<RefItem<ISerializedComment>>> {
        return await Backend.GET("/details/CommentsNextPage");
    }
    static async commentsPager(): Promise<Pager<RefItem<ISerializedComment>>> {
        return Pager.fromMethods<RefItem<ISerializedComment>>(this.commentsLoad, this.commentsNextPage);
    }
    static async liveChatWindow(): Promise<ILiveChatWindowDescriptor | undefined> {
        return await Backend.GET("/details/GetLiveChatWindow");
    }
    static async configureLiveChatView(viewId: number, descriptor: ILiveChatWindowDescriptor): Promise<void> {
        await Backend.POST("/details/ConfigureLiveChatView?viewId=" + viewId, JSON.stringify(descriptor), "application/json");
    }
    static async loadLiveChat(): Promise<void> {
        return await Backend.GET("/details/LoadLiveChat");
    }
    static async getVideoChapters(url: string): Promise<IChapter[]> {
        return await Backend.GET("/details/getVideoChapters?url=" + encodeURIComponent(url));
    }
    static async getSeekThumbnail(url: string, positionMs: number): Promise<ISeekThumbnailResult | undefined> {
        return await Backend.GET(`/details/GetSeekThumbnail?url=${encodeURIComponent(url)}&positionMs=${positionMs}`);
    }

    static async repliesLoad(commentId: string, replyId?: string): Promise<PagerResult<RefItem<ISerializedComment>>> {
        return await Backend.GET("/details/RepliesLoad?commentId=" + commentId + "&replyId=" + replyId);
    }
    static async repliesNextPage(commentId: string): Promise<PagerResult<RefItem<ISerializedComment>>> {
        return await Backend.GET("/details/RepliesNextPage?replyId=" + commentId);
    }
    static async repliesPager(commentId: string, replyId?: string): Promise<Pager<RefItem<ISerializedComment>>> {
        return Pager.fromMethods<RefItem<ISerializedComment>>(()=>this.repliesLoad(commentId, replyId), ()=>this.repliesNextPage(commentId));
    }

    static async recommendationsPager(url: string): Promise<Pager<IPlatformContent>> {
        return Pager.fromMethods<IPlatformContent>(()=>this.recommendationsLoad(url), ()=>this.recommendationsNextPage(url));
    }
    static async recommendationsLoad(url: string): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/details/RecommendationsLoad?url=" + encodeURIComponent(url));
    }
    static async recommendationsNextPage(url: string): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/details/RecommendationsNextPage?url=" + encodeURIComponent(url));
    }

    static async download(url: string, videoIndex: number, audioIndex: number): Promise<IVideoDownload> {
        return await Backend.GET("/details/Download?url=" + encodeURIComponent(url) + "&videoIndex=" + videoIndex + "&audioIndex=" + audioIndex);
    }

    static async sourceAuto(url: string): Promise<ISourceDirectDescriptor> {
        return await Backend.GET(`/details/SourceAuto?url=${encodeURIComponent(url)}`) as ISourceDirectDescriptor;
    }
    static async sourceFallback(url: string, videoIndex: number, audioIndex: number, videoIsLocal: boolean, audioIsLocal: boolean): Promise<ISourceFallbackResult | undefined> {
        return await Backend.GET(`/details/SourceFallback?url=${encodeURIComponent(url)}&videoIndex=${videoIndex}&audioIndex=${audioIndex}&videoIsLocal=${videoIsLocal}&audioIsLocal=${audioIsLocal}`);
    }
    static async sourceProxy(url: string, videoIndex: number, videoIsLocal: boolean, audioIndex: number, audioIsLocal: boolean, subtitleIndex: number, subtitleIsLocal: boolean, tag: string): Promise<ISourceDirectDescriptor> {
        return await Backend.GET(`/details/SourceProxy?url=${encodeURIComponent(url)}&videoIndex=${videoIndex}&audioIndex=${audioIndex}&subtitleIndex=${subtitleIndex}&videoIsLocal=${videoIsLocal}&audioIsLocal=${audioIsLocal}&subtitleIsLocal=${subtitleIsLocal}&tag=${encodeURIComponent(tag)}`) as ISourceDirectDescriptor;
    }
    static async sourceVideoQualities(videoIndex: number): Promise<any> {
        return await Backend.GET(`/details/VideoQualities?videoIndex=` + videoIndex) as any;
    }

    static async hasLiveEnded(url: string): Promise<boolean> {
        return await Backend.GET(`/details/HasLiveEnded?url=${encodeURIComponent(url)}`);
    }
    static async watchProgress(url: string, progress: number, startsAtBeginning = false) {
        return await Backend.GET(`/details/WatchProgress?url=${encodeURIComponent(url)}&position=${Math.floor(progress)}&startsAtBeginning=${startsAtBeginning}`);
    }
}

export interface IVideoLoadResult {
    video: IPlatformVideoDetails,
    local: IVideoLocal,
    superseded?: boolean,
    // Set by DetailsBackend.videoLoad, not by the backend.
    requestId?: number
}
export interface IPostLoadResult {
    post: IPlatformPostDetails
}

export interface ISourceDrm {
    keySystem: string;
    licenseUrl: string;
    serviceCertificate?: string;
    certificateUrl?: string;
    subtitleUrl?: string;
}

export interface ISourceDirectDescriptor {
    url: string;
    type: string;
    videoIndex?: number;
    audioIndex?: number;
    subtitleIndex?: number;
    videoIsLocal?: boolean;
    audioIsLocal?: boolean;
    subtitleIsLocal?: boolean;
    drm?: ISourceDrm;
    hasFallbackSource?: boolean;
}

export interface ISourceFallbackResult {
    sources: IPlatformVideoDetails["video"];
    videoIndex: number;
    audioIndex: number;
}
