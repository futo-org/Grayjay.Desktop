const RETRY_DELAYS_MS = [500, 2000, 5000];
const UPDATE_INTERVAL_MS = 250;

export interface ConnectionRetry {
    run: () => void;
    whenStalled?: boolean;
}

export interface ConnectionRecoveryPlayer {
    shouldPlay: () => boolean;
    isStalled: () => boolean;
    onWaiting: (isWaiting: boolean) => void;
    onExpired: (error: string) => void;
}

export class ConnectionRecovery {
    limitMs = 5 * 60_000;
    private timer?: ReturnType<typeof setInterval>;
    private error = "";
    private retry?: ConnectionRetry;
    private retries = 0;
    private retryAt = 0;
    private retrying = false;
    private stalledSince?: number;

    constructor(private readonly player: ConnectionRecoveryPlayer) { }

    get active(): boolean {
        return this.timer !== undefined;
    }

    lost(error: string, retry?: ConnectionRetry): void {
        this.error = error;
        this.retry = retry;
        this.retrying = false;
        this.retryAt = performance.now() + RETRY_DELAYS_MS[Math.min(this.retries++, RETRY_DELAYS_MS.length - 1)];
        this.timer ??= setInterval(() => this.update(), UPDATE_INTERVAL_MS);
        this.update();
    }

    private update(): void {
        if (!this.active) return;
        const now = performance.now();
        const shouldPlay = this.player.shouldPlay();
        const isStalled = this.player.isStalled();
        const isWaiting = shouldPlay && isStalled;
        this.stalledSince = isWaiting ? this.stalledSince ?? now : undefined;
        this.player.onWaiting(isWaiting);
        if (this.stalledSince !== undefined && now - this.stalledSince >= this.limitMs) {
            this.player.onExpired(this.error);
            return;
        }
        if (this.retry && !this.retrying && shouldPlay && now >= this.retryAt && (isStalled || !this.retry.whenStalled)) {
            this.retrying = true;
            this.retry.run();
        }
    }

    reset(): void {
        clearInterval(this.timer);
        this.timer = undefined;
        this.retry = undefined;
        this.retries = 0;
        this.retrying = false;
        this.stalledSince = undefined;
        this.player.onWaiting(false);
    }
}
