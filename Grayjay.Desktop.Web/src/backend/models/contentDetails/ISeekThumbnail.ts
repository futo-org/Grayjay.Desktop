export interface ISeekThumbnailFrame {
    time: number;
    x: number;
    y: number;
    w: number;
    h: number;
}

export interface ISeekThumbnail {
    url?: string;
    frames?: ISeekThumbnailFrame[];
}

export interface ISeekThumbnailResult {
    resolutionMs: number;
    thumbnail?: ISeekThumbnail;
}
