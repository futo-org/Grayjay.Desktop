import { Backend } from "./Backend";
import { IPlatformContent } from "./models/content/IPlatformContent";
import { Pager } from "./models/pagers/Pager";

export abstract class ShortsBackend {
    static async shortsLoad(): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/shorts/ShortsLoad") as PagerResult<IPlatformContent>;
    }
    static async shortsNextPage(): Promise<PagerResult<IPlatformContent>> {
        return await Backend.GET("/shorts/ShortsNextPage") as PagerResult<IPlatformContent>;
    }
    static async shortsPager(): Promise<Pager<IPlatformContent>> {
        return Pager.fromMethods<IPlatformContent>(this.shortsLoad, this.shortsNextPage);
    }
}
