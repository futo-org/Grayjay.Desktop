import type { ISeekThumbnail, ISeekThumbnailFrame, ISeekThumbnailResult } from "../../../backend/models/contentDetails/ISeekThumbnail";

export interface SeekThumbnailPreview {
    url: string;
    frame?: ISeekThumbnailFrame;
}

export class SeekThumbnailLoader {
    private resolutionMs = 1;
    private loaded?: ISeekThumbnail;
    private loadedPosition?: number;
    private lastAttempt?: number;
    private pending?: Promise<void>;
    private revision = 0;
    private disabled = false;

    constructor(private readonly fetchThumbnail: (positionMs: number) => Promise<ISeekThumbnailResult | null | undefined>) {}

    async getThumbnail(positionMs: number): Promise<SeekThumbnailPreview | undefined> {
        const revision = ++this.revision;
        if (!Number.isFinite(positionMs)) return;
        while (!this.disabled && revision === this.revision) {
            const position = Math.floor(Math.max(0, positionMs) / this.resolutionMs) * this.resolutionMs;
            if (this.loaded?.url) {
                const frame = this.loaded.frames?.find(frame =>
                    position >= frame.time && position - frame.time < this.resolutionMs &&
                    frame.x >= 0 && frame.y >= 0 && frame.w > 0 && frame.h > 0);
                if (frame || (!this.loaded.frames && position === this.loadedPosition))
                    return { url: this.loaded.url, frame };
            }
            if (this.lastAttempt === position) return;
            if (!this.pending)
                this.pending = this.load(position).finally(() => { this.pending = undefined; });
            await this.pending;
        }
    }

    private async load(positionMs: number): Promise<void> {
        try {
            const result = await this.fetchThumbnail(positionMs);
            if (!result || !Number.isFinite(result.resolutionMs) || result.resolutionMs <= 0) {
                this.disabled = true;
                return;
            }
            this.resolutionMs = result.resolutionMs;
            this.loaded = result.thumbnail;
            this.loadedPosition = Math.floor(positionMs / this.resolutionMs) * this.resolutionMs;
        } catch (error) {
            console.warn("Failed to get seek thumbnail", error);
        }
        this.lastAttempt = Math.floor(positionMs / this.resolutionMs) * this.resolutionMs;
    }
}
