import { Accessor, createSignal, onCleanup, Setter } from "solid-js";
import { Pager } from "./Pager";

export interface DerivedPagerOptions<T> {
    sources: Pager<any>[];
    // Computes the items from what the sources have loaded.
    getItems: () => T[];
    hasMore: () => boolean;
    // Loads more into the sources.
    loadMore: () => Promise<unknown>;
}

// Shows the items of other pagers differently, and follows their changes until the owner is cleaned up.
export class DerivedPager<T> extends Pager<T> {
    readonly length$: Accessor<number>;
    private readonly setLength: Setter<number>;

    constructor(private readonly options: DerivedPagerOptions<T>) {
        super();
        const [length$, setLength] = createSignal(0);
        this.length$ = length$;
        this.setLength = setLength;

        const tag = {};
        const update = () => this.update();
        for (const source of options.sources) {
            source.addedItemsEvent.register(update, tag);
            source.modifiedItemsEvent.register(update, tag);
            source.removedItemsEvent.register(update, tag);
        }
        onCleanup(() => {
            for (const source of options.sources) {
                source.addedItemsEvent.unregister(tag);
                source.modifiedItemsEvent.unregister(tag);
                source.removedItemsEvent.unregister(tag);
            }
        });
        this.update();
    }

    private update() {
        const items = this.options.getItems();
        this.hasMore = this.options.hasMore();
        const filtered = this.filter ? items.filter(this.filter) : items.slice();
        replaceItems(this.data, items, (a, b) => this.modified(a, b), (a, b) => this.added(a, b), (a, b) => this.removed(a, b));
        replaceItems(this.dataFiltered, filtered, (a, b) => this.modifiedFiltered(a, b), (a, b) => this.addedFiltered(a, b), (a, b) => this.removedFiltered(a, b));
        this.setLength(this.data.length);
    }

    fetchLoad(): Promise<PagerResult<T>> {
        throw new Error("Derived pagers load with their sources.");
    }
    protected fetchNextPage(): Promise<PagerResult<T>> {
        throw new Error("Derived pagers load with their sources.");
    }

    override async nextPage(): Promise<PagerResult<T>> {
        const lengthBefore = this.data.length;
        const filteredLengthBefore = this.dataFiltered.length;
        try {
            await this.options.loadMore();
        } finally {
            this.update();
        }
        if (this.dataFiltered.length <= filteredLengthBefore)
            this.noFiltered();
        return { results: this.data.slice(lengthBefore), hasMore: this.hasMore };
    }
}

type RangeCallback = (startIndex: number, endIndex: number) => void;

// Like updateDataArray, but only reports what changed, because every page of a source updates all items.
function replaceItems<T>(items: T[], newItems: T[], modified: RangeCallback, added: RangeCallback, removed: RangeCallback) {
    const oldLength = items.length;
    const commonLength = Math.min(oldLength, newItems.length);
    let start = 0;
    while (start < commonLength && items[start] === newItems[start])
        start++;

    items.length = start;
    for (let i = start; i < newItems.length; i++)
        items.push(newItems[i]);

    if (start < commonLength)
        modified(start, commonLength - 1);
    if (newItems.length > oldLength)
        added(oldLength, newItems.length - 1);
    else if (newItems.length < oldLength)
        removed(newItems.length, oldLength - 1);
}
