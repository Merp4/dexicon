import type { Corpus, SearchApiRequest } from './api';

/**
 * What the search form holds, apart from the screen that draws it.
 *
 * Every field except `query`, `mode`, `limit` and `scope` is optional on the API, and the request carries one only when the
 * person set it: an unset field is the server's default, and a request that names the default itself would stop following
 * the server when the default changes.
 */

export type SearchMode = 'hybrid' | 'semantic' | 'keyword';

/** No section filter. A select item cannot have an empty value, so "any" is a value that no section is named. */
export const ANY_SECTION = ':any';

/** The most characters per hit the server accepts; it clamps a larger number to this. */
export const MAX_CHARS_PER_HIT = 100_000;

export interface SearchDraft {
  query: string;
  mode: SearchMode;
  /** Corpus names, or `corpus:set` for a chunk set other than the default. Empty is every corpus. */
  scope: string[];
  limit: number;
  section: string;
  pathPrefix: string;
  source: string;
  language: string;
  symbol: string;
  phrase: string;
  /** Null is the server's default, which is on. Only a choice of off is stored. */
  distinctTitles: boolean | null;
  /** What the number field holds. Empty is the server's default. */
  maxChars: string;
}

export const emptyDraft: SearchDraft = {
  query: '',
  mode: 'hybrid',
  scope: [],
  limit: 10,
  section: ANY_SECTION,
  pathPrefix: '',
  source: '',
  language: '',
  symbol: '',
  phrase: '',
  distinctTitles: null,
  maxChars: '',
};

/** The corpus a scope entry names: `docs:fine` is the set `fine` of `docs`. A corpus name has no colon. */
export function corpusOf(entry: string): string {
  const colon = entry.indexOf(':');
  return colon < 0 ? entry : entry.slice(0, colon);
}

export interface ScopeOption {
  value: string;
  corpus: string;
}

/** Each corpus, then each of its chunk sets other than the default, in the order the corpora are listed. */
export function scopeOptions(corpora: Corpus[]): ScopeOption[] {
  return corpora.flatMap((c) => [
    { value: c.name, corpus: c.name },
    ...(c.chunkSets ?? [])
      .filter((s) => !s.isDefault)
      .map((s) => ({ value: `${c.name}:${s.name}`, corpus: c.name })),
  ]);
}

/**
 * The scope entries that still name something. A corpus deleted since the scope was chosen would make the server refuse
 * the search, and the entry is not on the screen to take back.
 */
export function knownScope(scope: string[], corpora: Corpus[]): string[] {
  const known = new Set(scopeOptions(corpora).map((o) => o.value));
  return scope.filter((s) => known.has(s));
}

/** The text of a field with its spaces removed, or null for a field that holds only spaces. */
function text(value: string): string | null {
  const trimmed = value.trim();
  return trimmed === '' ? null : trimmed;
}

/** Characters per hit as the number field holds it. Empty, or not a number, is no choice; 0 is the choice of whole chunks. */
export function charsPerHit(value: string): number | null {
  if (value.trim() === '') return null;
  const n = Number(value);
  if (!Number.isFinite(n)) return null;
  return Math.min(MAX_CHARS_PER_HIT, Math.max(0, Math.trunc(n)));
}

/** Whether the form holds enough to search: a query, or a phrase, which the server searches for on its own. */
export function canSearch(draft: SearchDraft): boolean {
  return draft.query.trim() !== '' || text(draft.phrase) !== null;
}

/**
 * The filters held in the Filters disclosure that are set, for the count it shows while collapsed. The mode, the limit and
 * the commit section sit on the form's first row and are always in view.
 */
export function activeFilterCount(draft: SearchDraft, corpora: Corpus[]): number {
  return [draft.pathPrefix, draft.source, draft.language, draft.symbol, draft.phrase].filter((v) => text(v) !== null).length
    + (draft.distinctTitles === null ? 0 : 1)
    + (charsPerHit(draft.maxChars) === null ? 0 : 1)
    + (knownScope(draft.scope, corpora).length > 1 ? 1 : 0);
}

/** Whether a corpus in scope has a commit history, the one kind of document with sections to choose between. */
export function scopeHasHistory(draft: SearchDraft, corpora: Corpus[]): boolean {
  const scope = knownScope(draft.scope, corpora).map(corpusOf);
  const inScope = scope.length ? corpora.filter((c) => scope.includes(c.name)) : corpora;
  return inScope.some((c) => c.sources?.some((s) => s.kind === 'githistory'));
}

/** The body of a search request: the fields the person set, and none that they did not. */
export function toRequest(draft: SearchDraft, corpora: Corpus[]): SearchApiRequest {
  const scope = knownScope(draft.scope, corpora);
  const request: SearchApiRequest = { query: draft.query, mode: draft.mode, limit: draft.limit };

  if (scope.length) request.corpus = scope;

  // Sent only while the filter is on screen, so a section chosen for one corpus does not follow the search to another.
  if (scopeHasHistory(draft, corpora) && draft.section !== ANY_SECTION) request.section = draft.section;

  const pathPrefix = text(draft.pathPrefix);
  if (pathPrefix !== null) request.pathPrefix = pathPrefix;
  const source = text(draft.source);
  if (source !== null) request.source = source;
  const language = text(draft.language);
  if (language !== null) request.language = language;
  const symbol = text(draft.symbol);
  if (symbol !== null) request.symbol = symbol;
  const phrase = text(draft.phrase);
  if (phrase !== null) request.phrase = phrase;

  if (draft.distinctTitles !== null) request.distinctTitles = draft.distinctTitles;
  const chars = charsPerHit(draft.maxChars);
  if (chars !== null) request.maxCharsPerHit = chars;

  return request;
}

/** The scope after one entry is ticked or cleared, listed in the order the corpora are, so the same choice sends the same request. */
export function toggleScope(scope: string[], value: string, on: boolean, corpora: Corpus[]): string[] {
  const next = new Set(knownScope(scope, corpora));
  if (on) next.add(value); else next.delete(value);
  return scopeOptions(corpora).map((o) => o.value).filter((v) => next.has(v));
}

/** The part of a search log row that "Search again" reads. */
export interface LoggedSearch {
  query: string | null;
  queryChars: number;
  /** The qualified names of the scope the search resolved to, joined by commas; the log cuts a long list and ends it with "…". */
  corpora: string;
  mode: string;
  degraded: boolean;
}

/** Whether the log kept all of the query's text. A cut query would run as a different question, so it gets no action. */
export function canSearchAgain(row: Pick<LoggedSearch, 'query' | 'queryChars'>): boolean {
  return row.query != null && row.query.trim() !== '' && row.query.length >= row.queryChars;
}

/**
 * The form a log row stands for. The log records the text, the scope that resolved and the mode that ran, and no other
 * filter, so every other field is at its default and is not carried over from what the form held before.
 * A scope that was cut, or that names no corpus that still exists, runs against every corpus. A degraded search logs the
 * mode it fell back to, which is not the one that was asked for, so the default mode applies.
 */
export function draftFromLog(row: LoggedSearch, corpora: Corpus[]): SearchDraft {
  const known = new Set(scopeOptions(corpora).map((o) => o.value));
  const logged = row.corpora.includes('…') ? [] : row.corpora.split(',').map((n) => n.trim()).filter((n) => known.has(n));
  // Every corpus at its default chunk set is what a search with no scope resolves to, so it is left unnamed.
  const everyCorpus = corpora.length > 0 && corpora.every((c) => logged.includes(c.name)) && logged.length === corpora.length;
  const mode = !row.degraded && (row.mode === 'hybrid' || row.mode === 'semantic' || row.mode === 'keyword')
    ? row.mode
    : emptyDraft.mode;
  return { ...emptyDraft, query: row.query ?? '', mode, scope: everyCorpus ? [] : inScopeOrder(logged, corpora) };
}

function inScopeOrder(entries: string[], corpora: Corpus[]): string[] {
  const order = scopeOptions(corpora).map((o) => o.value);
  return [...entries].sort((a, b) => order.indexOf(a) - order.indexOf(b));
}
