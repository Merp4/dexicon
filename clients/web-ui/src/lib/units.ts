import type { Corpus } from '../api';

/**
 * What a count is counting, singular or plural.
 *
 * A git-history source's units are commits, so a corpus made only of them reporting
 * "201 files" contradicts the source row directly beneath it. A corpus holding both
 * kinds is counting two different things at once and neither word is true of the total,
 * so it says "documents" — the word docs/04 already uses for the unit a chunk comes
 * from.
 *
 * A history source that also indexes stashes holds stashes and the untracked files they
 * held beside its commits, so it says "documents" as well.
 *
 * A curated corpus says "documents", the word the rest of its page uses.
 *
 * A corpus of folders is otherwise unchanged, which is almost all of them.
 *
 * It lives here rather than in `App.tsx` because `ChunkSets.tsx` needs it too, and
 * importing it from there would close a cycle.
 */
export function unitFor(sources: Corpus['sources'] | undefined, n: number): string {
  const kinds = new Set((sources ?? []).map((s) => s.kind));
  const stashes = (sources ?? []).some((s) => s.kind === 'githistory' && s.git?.includeStashes);
  const one = kinds.has('selection') ? 'document'
    : !kinds.has('githistory') ? 'file'
    : kinds.size === 1 && !stashes ? 'commit'
    : 'document';

  return n === 1 ? one : `${one}s`;
}

/** The same, for one source, where the kind is known exactly. */
export function unitOf(s: Corpus['sources'][number], n: number): string {
  return unitFor([s], n);
}

/**
 * A number and its noun, singular when the number is one: `1 chunk`, `2,940 chunks`.
 *
 * Written inline as `${n} chunks` in a dozen places, which printed "1 chunks" on a job
 * that wrote one and on every file that holds one.
 */
export function count(n: number, one: string, many = `${one}s`): string {
  return `${n.toLocaleString()} ${n === 1 ? one : many}`;
}
