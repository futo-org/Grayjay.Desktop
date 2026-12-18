import { Duration } from "luxon";
import { CastingDeviceInfo } from "../contexts/Casting";
import { Backend } from "./Backend";
import { SourceSelected } from "../components/contentDetails/VideoDetailView";


export abstract class CastingBackend {

    static async discoveredDevices(): Promise<CastingDeviceInfo[]> {
        return await Backend.GET("/casting/DiscoveredDevices") as CastingDeviceInfo[]
    }

    static async pinnedDevices(): Promise<CastingDeviceInfo[]> {
        return await Backend.GET("/casting/PinnedDevices") as CastingDeviceInfo[]
    }

    static async addPinnedDevice(deviceInfo: CastingDeviceInfo): Promise<void> {
        await Backend.POST("/casting/AddPinnedDevice", JSON.stringify(deviceInfo), "application/json");
    }

    static async removePinnedDevice(deviceInfo: CastingDeviceInfo): Promise<void> {
        await Backend.POST("/casting/RemovePinnedDevice", JSON.stringify(deviceInfo), "application/json");
    }

    static async connect(id: string): Promise<void> {
        await Backend.GET("/casting/Connect?id=" + encodeURIComponent(id));
    }

    static async enterPin(pin: string): Promise<void> {
        await Backend.POST("/casting/EnterPin", JSON.stringify({ secret: pin }), "application/json");
    }

    static async enterPassword(password: string): Promise<void> {
        await Backend.POST("/casting/EnterPassword", JSON.stringify({ secret: password }), "application/json");
    }

    static async activeDeviceSnapshot(): Promise<{ device?: CastingDeviceInfo; state: number; isPlaying: boolean; time: number; duration: number; volume: number; speed: number; }> {
        return await Backend.GET("/casting/ActiveDeviceSnapshot");
    }

    static async disconnect(): Promise<void> {
        await Backend.GET("/casting/Disconnect");
    }

    static async mediaSeek(time: Duration): Promise<void> {
        await Backend.GET("/casting/MediaSeek?time=" + encodeURIComponent(time.as('seconds')));
    }

    static async mediaStop(): Promise<void> {
        await Backend.GET("/casting/MediaStop");
    }
    
    static async mediaPause(): Promise<void> {
        await Backend.GET("/casting/MediaPause");
    }

    static async umpCastQualities(): Promise<{ selectedHeight: number, activeHeight: number, activeLabel?: string, options: { height: number, width: number, label: string, codecName: string }[] } | undefined> {
        return await Backend.GET("/casting/UmpCastQualities");
    }

    static async setUmpCastQuality(height: number): Promise<void> {
        await Backend.GET(`/casting/SetUmpCastQuality?height=${height}`);
    }

    static async changeSubtitle(subtitleIndex: number, subtitleIsLocal: boolean): Promise<boolean> {
        return await Backend.GET(`/casting/ChangeSubtitle?subtitleIndex=${subtitleIndex}&subtitleIsLocal=${subtitleIsLocal}`) as boolean;
    }

    static async mediaResume(): Promise<void> {
        await Backend.GET("/casting/MediaResume");
    }

    static async prepareNext(url: string): Promise<void> {
        await Backend.GET("/casting/PrepareNext?url=" + encodeURIComponent(url));
    }

    static async mediaLoad(obj: { streamType: string, resumePosition: Duration, duration: Duration, sourceSelected: SourceSelected, speed?: number, tag?: string, title?: string, videoQualityHeight?: number }, signal?: AbortSignal): Promise<void> {
        await Backend.GET(`/casting/MediaLoad?streamType=${encodeURIComponent(obj.streamType)}` +
            `&resumePosition=${encodeURIComponent(obj.resumePosition.as("seconds"))}` +
            `&duration=${encodeURIComponent(obj.duration.as("seconds"))}` +
            `&url=${encodeURIComponent(obj.sourceSelected.url)}` + 
            `&videoIndex=${encodeURIComponent(obj.sourceSelected.video)}` + 
            `&audioIndex=${encodeURIComponent(obj.sourceSelected.audio)}` + 
            `&subtitleIndex=${encodeURIComponent(obj.sourceSelected.subtitle)}` + 
            `&videoIsLocal=${encodeURIComponent(obj.sourceSelected.videoIsLocal)}` + 
            `&audioIsLocal=${encodeURIComponent(obj.sourceSelected.audioIsLocal)}` + 
            `&subtitleIsLocal=${encodeURIComponent(obj.sourceSelected.subtitleIsLocal)}` + 
            `&thumbnailUrl=${encodeURIComponent(obj.sourceSelected.thumbnailUrl)}` +
            `&videoQualityHeight=${encodeURIComponent(obj.videoQualityHeight && obj.videoQualityHeight > 0 ? obj.videoQualityHeight : -1)}` +
            (obj.speed ? `&speed=${encodeURIComponent(obj.speed!)}` : "") +
            (obj.tag ? `&tag=${encodeURIComponent(obj.tag!)}` : "") +
            (obj.title ? `&title=${encodeURIComponent(obj.title!)}` : ""), signal);
    }

    static async changeVolume(volume: number): Promise<void> {
        await Backend.GET("/casting/ChangeVolume?volume=" + encodeURIComponent(volume));
    }

    static async changeSpeed(speed: number): Promise<void> {
        await Backend.GET("/casting/ChangeSpeed?speed=" + encodeURIComponent(speed));
    }
}
