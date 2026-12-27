import { Backend } from "./Backend";
import { IPlatformContent } from "./models/content/IPlatformContent";
import { IPlatformVideo } from "./models/content/IPlatformVideo";
import { Pager } from "./models/pagers/Pager";

export abstract class ShortsBackend {
    static async shortsLoad(url?: string): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/shorts/ShortsLoad" + (url ? "?url=" + encodeURIComponent(url) : "")) as PagerResult<IPlatformContent>;
    }
    static async shortsNextPage(pagerId: string): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/shorts/ShortsNextPage?pagerId=" + encodeURIComponent(pagerId)) as PagerResult<IPlatformContent>;
    }
    static async shortsPager(): Promise<Pager<IPlatformContent>> {
        let pagerId = "";
        return Pager.fromMethods<IPlatformContent>(async () => {
            const result = await this.shortsLoad();
            pagerId = result.pagerID ?? "";
            return result;
        }, () => this.shortsNextPage(pagerId));
    }
    // Starts with only the given Short, so it can play while the ones related to it load.
    static async relatedShortsPager(short: IPlatformVideo): Promise<Pager<IPlatformContent>> {
        let pagerId: string | undefined;
        return Pager.fromMethods<IPlatformContent>(
            async () => ({ results: [short], hasMore: true } as PagerResult<IPlatformContent>),
            async () => {
                if (pagerId !== undefined) {
                    return await this.shortsNextPage(pagerId);
                }
                const result = await this.shortsLoad(short.url);
                pagerId = result.pagerID ?? "";
                return result;
            });
    }
}
