<!-- A read-only value with a copy button, for text the user pastes somewhere else verbatim. -->
<script lang="ts">
    import { Check, Copy } from "@lucide/svelte";
    import { copyText } from "../utils/clipboard";

    let { label, value, hint = "" }: { label: string; value: string; hint?: string } = $props();

    let copied = $state(false);
</script>

<div class="space-y-1">
    <span class="label-text">{label}</span>
    <div class="flex w-full gap-2">
        {#if value.includes("\n")}
            <!-- An input would show a script on one line, where a comment swallows what follows it. -->
            <textarea class="textarea min-w-0 flex-1 font-mono text-xs" readonly {value} rows={Math.min(value.split("\n").length, 12)} wrap="off"
                aria-label={label} onfocus={e => e.currentTarget.select()}></textarea>
        {:else}
            <input class="input min-w-0 flex-1 font-mono text-xs" readonly {value} aria-label={label} onfocus={e => e.currentTarget.select()} />
        {/if}
        <button type="button" class="btn-icon preset-tonal" onclick={() => copyText(value, c => copied = c)} aria-label="Copy {label}">
            {#if copied}<Check class="size-4" />{:else}<Copy class="size-4" />{/if}
        </button>
    </div>
    {#if hint}<p class="text-xs text-surface-600-400">{hint}</p>{/if}
</div>
