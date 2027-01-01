<!-- API Usage and API Share, under the application's name. Arrives with every page (ADR 0006), then polls
     api/api-usage once a minute while the tab is visible; the server decides when Salesforce is worth asking. -->
<script lang="ts">
    import { Info, TriangleAlert } from "@lucide/svelte";
    import { Progress, Tooltip } from "@skeletonlabs/skeleton-svelte";
    import { onMount, untrack } from "svelte";
    import { getJson } from "../api/client";
    import type { ApiUsageLevel, ApiUsageView } from "../types/views";
    import { ago } from "../utils/run";

    let { initial }: { initial: ApiUsageView } = $props();

    const PollEvery = 60_000;

    let usage = $state<ApiUsageView | null>(untrack(() => initial));
    let now = $state(Date.now());

    const levelMeta = {
        normal: { bar: "bg-primary-500", text: "", warning: null },
        warning: { bar: "bg-warning-500", text: "text-warning-700-300", warning: "The org is close to its limit." },
        error: { bar: "bg-error-500", text: "text-error-700-300", warning: "The org is at or near its limit. Salesforce may refuse requests." }
    } satisfies Record<ApiUsageLevel, unknown>;

    const count = (n: number | null) => n === null ? "–" : n.toLocaleString();

    const since = $derived(
        usage?.shareSince ? ` since ${usage.shareSinceStart ? "it started " : ""}${ago(usage.shareSince, now)}` : "");

    async function poll() {
        const result = await getJson<ApiUsageView | null>("/api/api-usage");
        now = Date.now();
        if (result.ok) usage = result.value;
    }

    onMount(() => {
        let timer: ReturnType<typeof setInterval> | null = null;
        const start = () => { timer ??= setInterval(poll, PollEvery); };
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
    });
</script>

{#if usage}
    {@const level = levelMeta[usage.level]}
    <section class="space-y-1 px-2 pb-6 text-xs text-surface-600-400" aria-label="Salesforce API usage">
        <div class="flex items-center justify-between gap-1">
            <p>Salesforce API calls, last 24 h</p>
            <Tooltip positioning={{ placement: "right-start" }} openDelay={200}>
                <Tooltip.Trigger class="shrink-0 rounded-full" aria-label="About these numbers">
                    <Info class="size-3.5" />
                </Tooltip.Trigger>
                <Tooltip.Positioner class="z-50">
                    <Tooltip.Content class="card max-w-72 space-y-2 border border-surface-200-800 bg-surface-50-950 p-4 text-sm shadow-xl">
                        {#if level.warning}<p class={["font-semibold", level.text]}>{level.warning}</p>{/if}
                        {#if usage.left !== null}
                            <p><strong>{count(usage.left)}</strong> calls left for the whole org.</p>
                        {:else}
                            <p>Salesforce hasn't told StarPush the org's usage yet.</p>
                        {/if}
                        <p>StarPush made <strong>{count(usage.share)}</strong>{since}:</p>
                        <ul class="list-inside list-disc">
                            <li>Writeback: {count(usage.shareWriteback)}</li>
                            <li>Setup and checks: {count(usage.shareSetupAndChecks)}</li>
                        </ul>
                        <p class="text-xs text-surface-600-400">
                            The total includes every integration in the org, not only StarPush.
                        </p>
                    </Tooltip.Content>
                </Tooltip.Positioner>
            </Tooltip>
        </div>
        <p class={["flex items-center gap-1 text-sm font-semibold tabular-nums", level.text || "text-surface-950-50"]}>
            {#if level.warning}<TriangleAlert class="size-3.5 shrink-0" aria-label={level.warning} />{/if}
            {count(usage.used)} / {count(usage.limit)}
        </p>
        {#if usage.percent !== null}
            <Progress value={usage.percent} aria-label="Share of the org's API limit used">
                <Progress.Track class="h-1 w-full overflow-hidden rounded-full bg-surface-200-800">
                    <Progress.Range class={["h-full", level.bar]} />
                </Progress.Track>
            </Progress>
        {/if}
        <p>{count(usage.share)} by StarPush{since}</p>
        {#if usage.updatedAt}
            <p class={usage.stale ? "text-warning-700-300" : ""}>Updated {ago(usage.updatedAt, now)}</p>
        {/if}
    </section>
{/if}
