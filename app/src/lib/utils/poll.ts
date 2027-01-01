/** Calls `poll` every `every` ms while the tab is visible, and at once when it becomes visible. Returns a stop function, for onMount. */
export function pollWhileVisible(poll: () => void, every: number): () => void {
    let timer: ReturnType<typeof setInterval> | null = null;
    const start = () => { timer ??= setInterval(poll, every); };
    const stop = () => { if (timer !== null) { clearInterval(timer); timer = null; } };
    const onVisibility = () => {
        if (document.hidden) {
            stop();
        } else {
            poll();
            start();
        }
    };

    if (!document.hidden) start();
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
        stop();
        document.removeEventListener("visibilitychange", onVisibility);
    };
}
