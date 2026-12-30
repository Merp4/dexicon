import { useState } from 'react';
import type { Corpus } from './api';

/** What the Corpora list is filtered by: the text to look for, and the states to keep (none means any). */
export interface CorporaFilter { text: string; states: string[] }
/** The states a corpus can be in, which are the ones the list filters by. */
export const CORPUS_STATES = ['ready', 'indexing', 'degraded', 'unavailable'];
export const NO_CORPORA_FILTER: CorporaFilter = { text: '', states: [] };

/** The orders of the Corpora list, as the Sort by menu shows them. */
export const CORPORA_SORTS = {
  name: 'Name',
  indexed: 'Recently indexed',
  added: 'Recently added',
  files: 'Most files',
  chunks: 'Most chunks',
  sources: 'Most sources',
  sets: 'Most chunk sets',
  failed: 'Most failed files',
} as const;
export type CorporaSort = keyof typeof CORPORA_SORTS;

const SORT_KEY = 'dexicon.corporaSort';

/** The sort chosen last time in this browser, or by name when there is none or it is not a sort any more. */
export function savedCorporaSort(): CorporaSort {
  try {
    const saved = localStorage.getItem(SORT_KEY);
    return saved !== null && Object.hasOwn(CORPORA_SORTS, saved) ? (saved as CorporaSort) : 'name';
  } catch {
    return 'name';
  }
}

/** The sort of the Corpora list, and the function that changes it and saves it for the next visit. */
export function useCorporaSort(): [CorporaSort, (sort: CorporaSort) => void] {
  const [sort, setSort] = useState(savedCorporaSort);
  return [sort, (next) => {
    setSort(next);
    try { localStorage.setItem(SORT_KEY, next); } catch { /* blocked storage is fine */ }
  }];
}

/** A date as a number, with no date before every other. */
const time = (utc: string | null | undefined) => (utc ? Date.parse(utc) : 0);

/** The figures a sort compares, the largest first. The second one decides between corpora with the same first. */
const FIGURES: Record<Exclude<CorporaSort, 'name'>, (c: Corpus) => number[]> = {
  indexed: (c) => [time(c.lastIndexedUtc)],
  added: (c) => [time(c.createdUtc)],
  files: (c) => [c.fileCount],
  chunks: (c) => [c.chunkCount],
  sources: (c) => [c.sources.length],
  sets: (c) => [c.chunkSets.length],
  failed: (c) => [c.failedCount, c.skippedCount],
};

function compare(sort: CorporaSort, a: Corpus, b: Corpus): number {
  if (sort !== 'name') {
    const [left, right] = [FIGURES[sort](a), FIGURES[sort](b)];
    for (let i = 0; i < left.length; i++) if (left[i] !== right[i]) return right[i] - left[i];
  }
  return a.name.localeCompare(b.name);
}

/** The source folders of a corpus that contain the text, ignoring case. Files and history sources can read one folder. */
function foldersWith(c: Corpus, needle: string): string[] {
  return [...new Set(c.sources.map((s) => s.rootPath).filter((p): p is string => !!p && p.toLowerCase().includes(needle)))];
}

/** How well a corpus matches the text: 0 is best, and null is no match. */
function rank(c: Corpus, needle: string): number | null {
  const name = c.name.toLowerCase();
  if (name.startsWith(needle)) return 0;
  if (name.includes(needle)) return 1;
  if ((c.description ?? '').toLowerCase().includes(needle)) return 2;
  return foldersWith(c, needle).length > 0 ? 3 : null;
}

/** A corpus in the list. `folders` are the source folders it was found by, when its name and description do not match. */
export interface ListedCorpus { corpus: Corpus; folders: string[] }

/**
 * The corpora that match the filter, in the order to show them. The text is looked for in names, descriptions and source
 * folders, ignoring case and padding. Names that start with it come first, then other names, descriptions and folders, and
 * `sort` orders the corpora within each of those groups. `GET /api/corpora` returns every corpus the caller can read,
 * unpaged, so filtering and sorting here miss none of them.
 */
export function corporaListed(corpora: Corpus[], { text, states }: CorporaFilter, sort: CorporaSort): ListedCorpus[] {
  const needle = text.trim().toLowerCase();
  return corpora
    .filter((c) => states.length === 0 || states.includes(String(c.state).toLowerCase()))
    .flatMap((corpus) => {
      const found = needle === '' ? 0 : rank(corpus, needle);
      return found === null ? [] : [{ corpus, found, folders: found === 3 ? foldersWith(corpus, needle) : [] }];
    })
    .sort((a, b) => a.found - b.found || compare(sort, a.corpus, b.corpus))
    .map(({ corpus, folders }) => ({ corpus, folders }));
}
