export class SourceFallbackRecovery {
    private revision = 0;
    private attempts = 0;
    private pending = false;

    reset(): void {
        this.revision++;
        this.attempts = 0;
        this.pending = false;
    }

    tryRecover<T>(load: () => Promise<T | null | undefined>, apply: (result: T) => void, failed: () => void): boolean {
        if (this.pending) return true;
        if (this.attempts >= 3) return false;
        this.attempts++;
        this.pending = true;
        const revision = this.revision;
        void (async () => {
            try {
                const result = await load();
                if (revision !== this.revision) return;
                if (result) apply(result);
                else failed();
            } catch (error) {
                console.warn("Failed to load plugin fallback source", error);
                if (revision === this.revision) failed();
            } finally {
                if (revision === this.revision) this.pending = false;
            }
        })();
        return true;
    }
}
