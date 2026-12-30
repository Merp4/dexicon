import type { Corpus, SearchApiRequest, SearchLogFilters } from './api';

/**
 * What the search form holds, apart from the screen that draws it.
 *
 * Only `query` is required on the API. The form always sends `query`, `mode` and `limit`, and every other field only when
 * the person set it: an unset field is the server's default, and a request that names the default itself would stop
 * following the server when the default changes.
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
  /** Language names separated by commas, as the request takes them. */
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

/**
 * The parameters that name a search in the address. A field at its default is left out, so the address of a plain search
 * holds the query alone, and a default that the server changes is not pinned by an old link.
 */
export function searchToParams(draft: SearchDraft): URLSearchParams {
  const params = new URLSearchParams();
  const set = (name: string, value: string) => { if (value.trim() !== '') params.set(name, value); };
  set('q', draft.query);
  set('phrase', draft.phrase);
  if (draft.mode !== emptyDraft.mode) params.set('mode', draft.mode);
  for (const entry of draft.scope) params.append('corpus', entry);
  if (draft.limit !== emptyDraft.limit) params.set('limit', String(draft.limit));
  if (draft.section !== ANY_SECTION) params.set('section', draft.section);
  set('path', draft.pathPrefix);
  set('source', draft.source);
  set('language', draft.language);
  set('symbol', draft.symbol);
  if (draft.distinctTitles === false) params.set('copies', 'all');
  set('chars', draft.maxChars);
  return params;
}

/**
 * The form an address stands for, or null when it has neither a query nor a phrase. An unknown mode, limit or section is
 * left at the form's default, and `linkNotice` stops the search of a link whose section was left out.
 */
export function searchFromParams(params: URLSearchParams): SearchDraft | null {
  const query = params.get('q') ?? '';
  const phrase = params.get('phrase') ?? '';
  if (query.trim() === '' && phrase.trim() === '') return null;

  const mode = params.get('mode');
  const limit = Number(params.get('limit'));
  const section = params.get('section') ?? '';
  return {
    query,
    phrase,
    mode: mode === 'semantic' || mode === 'keyword' ? mode : emptyDraft.mode,
    scope: [...new Set(params.getAll('corpus'))].filter(Boolean),
    limit: Number.isInteger(limit) && limit > 0 ? limit : emptyDraft.limit,
    section: HISTORY_SECTIONS.includes(section) ? section : ANY_SECTION,
    pathPrefix: params.get('path') ?? '',
    source: params.get('source') ?? '',
    language: params.get('language') ?? '',
    symbol: params.get('symbol') ?? '',
    distinctTitles: params.get('copies') === 'all' ? false : null,
    maxChars: params.get('chars') ?? '',
  };
}

/** The part of a link's notice that names the corpora it could not find. */
export function missingFromList(dropped: string[]): string {
  return `The corpus list has no corpus or chunk set named ${dropped.join(', ')}.`;
}

/**
 * Why the search of a link is not run, or null when it can be. Running it without a corpus or a section that it names
 * would search more than the link says. `section` is the address's own text, which may name one the form cannot hold.
 */
export function linkNotice(section: string | null, draft: SearchDraft, corpora: Corpus[], listed = true): string | null {
  const problems: string[] = [];
  // Without the list no name can be checked; the server refuses a corpus it does not have.
  const dropped = droppedScope(draft.scope, corpora, listed);
  if (dropped.length > 0) problems.push(`${missingFromList(dropped)} If it was added a moment ago, reload the page.`);
  let unlimited = false;
  if (section) {
    const why = !HISTORY_SECTIONS.includes(section) ? 'which this form cannot set'
      : !listed ? 'which cannot be applied because the corpus list did not load'
      : !scopeHasHistory(draft, corpora) ? 'which applies only when the scope has a commit history'
      : null;
    if (why) {
      problems.push(`It is limited to the section "${section}", ${why}.`);
      unlimited = true;
    }
  }
  if (problems.length === 0) return null;
  const all = dropped.length > 0 && dropped.length === draft.scope.length;
  const what = dropped.length === 0 ? '' : all ? ' all corpora' : ' the rest of the scope';
  return `The search in this link did not run. ${problems.join(' ')} `
    + `Press Search to search${what}${unlimited ? ' without that limit' : ''}, or ${all ? 'choose a' : 'change'} Corpus scope first.`;
}

/** The languages a draft or a logged search names, each once. */
export function languagesOf(value: string): string[] {
  return [...new Set(value.split(',').map((name) => name.trim()).filter(Boolean))];
}

/**
 * The folders that the corpora in scope read, once each, with the corpora that read them. A source at the workspace root has
 * an empty path, and `/` is the filter that selects it without the other sources in folders below. Uploads have no folder and are left out.
 */
export function sourceSuggestions(scope: string[], corpora: Corpus[]): { value: string; label?: string; note: string }[] {
  const inScope = scope.map(corpusOf);
  const readBy = new Map<string, string[]>();
  for (const c of corpora) {
    if (inScope.length && !inScope.includes(c.name)) continue;
    for (const s of c.sources ?? []) {
      if (typeof s.rootPath !== 'string') continue;
      const folder = s.rootPath === '' ? '/' : s.rootPath;
      const names = readBy.get(folder) ?? [];
      readBy.set(folder, names.includes(c.name) ? names : [...names, c.name]);
    }
  }
  return [...readBy].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)).map(([value, names]) => ({
    value,
    ...(value === '/' && { label: '/ (source at the workspace root)' }),
    note: names.join(', '),
  }));
}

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
 * Every text that names a listed corpus or chunk set, with the scope value it stands for. `docs:fine` stands for `docs`
 * while `fine` is the default set of `docs`: the options leave a default set out, and a promotion can make a set that a
 * kept or logged scope names the default.
 */
function scopeNames(corpora: Corpus[]): Map<string, string> {
  const names = new Map(scopeOptions(corpora).map((o) => [o.value, o.value]));
  for (const c of corpora) {
    for (const s of c.chunkSets ?? []) if (s.isDefault) names.set(`${c.name}:${s.name}`, c.name);
  }
  return names;
}

/** The scope values that `entries` stand for, each once. An entry that names nothing listed is left out. */
function valuesOf(entries: string[], names: Map<string, string>): string[] {
  return [...new Set(entries.flatMap((e) => names.get(e) ?? []))];
}

/**
 * The scope entries that still name something, as the options name them. A corpus deleted since the scope was chosen would make the server refuse
 * the search, and the entry is not on the screen to take back.
 *
 * `listed` is whether the corpus list loaded. A list that failed to load is empty, which would drop every entry and leave
 * a search with no scope, which searches every corpus. Nothing is dropped then, and the server refuses a name it does not
 * know.
 */
export function knownScope(scope: string[], corpora: Corpus[], listed = true): string[] {
  if (!listed) return scope;
  return valuesOf(scope, scopeNames(corpora));
}

/** The scope entries that `knownScope` drops, in the order they were chosen. */
export function droppedScope(scope: string[], corpora: Corpus[], listed = true): string[] {
  if (!listed) return [];
  const names = scopeNames(corpora);
  return scope.filter((s) => !names.has(s));
}

/** What the Search screen says when scope entries were dropped and the scope that is left is empty or smaller. */
export function droppedScopeNotice(dropped: string[], remaining: number): string {
  const one = dropped.length === 1;
  return `${dropped.join(', ')} ${one ? 'was' : 'were'} removed from the scope: no corpus or chunk set has ${one ? 'that name' : 'those names'} now.`
    + (remaining === 0 ? ' The scope is now All corpora.' : '');
}

/** The text of a field with its spaces removed, or null for a field that holds only spaces. */
function text(value: string): string | null {
  const trimmed = value.trim();
  return trimmed === '' ? null : trimmed;
}

export const CHARS_PER_HIT_PROBLEM = 'Use a whole number from 0 to 100,000';

/**
 * Characters per hit as the number field holds it: a whole number from 0 to 100,000, where 0 is the choice of whole
 * chunks. Empty is no choice. Any other text is invalid: a sign, a decimal point or an exponent would otherwise read as
 * 0 (whole chunks, the largest answer) or as no choice.
 */
function parseCharsPerHit(value: string): { chars: number | null; valid: boolean } {
  const trimmed = value.trim();
  if (trimmed === '') return { chars: null, valid: true };
  if (!/^\d+$/.test(trimmed)) return { chars: null, valid: false };
  const n = Number(trimmed);
  return n <= MAX_CHARS_PER_HIT ? { chars: n, valid: true } : { chars: null, valid: false };
}

/** The number of characters per hit the field holds, or null when it is empty or invalid. */
export function charsPerHit(value: string): number | null {
  return parseCharsPerHit(value).chars;
}

/** What is wrong with the field, or null when it is empty or holds a whole number from 0 to 100,000. */
export function charsPerHitProblem(value: string): string | null {
  return parseCharsPerHit(value).valid ? null : CHARS_PER_HIT_PROBLEM;
}

/** Whether the form holds enough to search: a query, or a phrase, which the server searches for on its own, and no invalid field. */
export function canSearch(draft: SearchDraft): boolean {
  return (draft.query.trim() !== '' || text(draft.phrase) !== null) && charsPerHitProblem(draft.maxChars) === null;
}

/**
 * The filters held in the Filters disclosure that are set, for the count it shows while collapsed. The mode, the corpus scope,
 * the limit and the commit section sit on the form's first row and are always in view.
 */
export function activeFilterCount(draft: SearchDraft): number {
  return [draft.pathPrefix, draft.source, draft.language, draft.symbol, draft.phrase].filter((v) => text(v) !== null).length
    + (draft.distinctTitles === null ? 0 : 1)
    + (charsPerHit(draft.maxChars) === null ? 0 : 1);
}

/** Whether a corpus in scope has a commit history, the one kind of document with sections to choose between. */
export function scopeHasHistory(draft: SearchDraft, corpora: Corpus[], listed = true): boolean {
  const scope = knownScope(draft.scope, corpora, listed).map(corpusOf);
  const inScope = scope.length ? corpora.filter((c) => scope.includes(c.name)) : corpora;
  return inScope.some((c) => c.sources?.some((s) => s.kind === 'githistory'));
}

/** The body of a search request: the fields the person set, and none that they did not. */
export function toRequest(draft: SearchDraft, corpora: Corpus[], listed = true): SearchApiRequest {
  const scope = knownScope(draft.scope, corpora, listed);
  const request: SearchApiRequest = { query: draft.query, mode: draft.mode, limit: draft.limit };

  if (scope.length) request.corpus = scope;

  // Sent only while the filter is on screen, so a section chosen for one corpus does not follow the search to another.
  if (scopeHasHistory(draft, corpora, listed) && draft.section !== ANY_SECTION) request.section = draft.section;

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
export function toggleScope(scope: string[], value: string, on: boolean, corpora: Corpus[], listed = true): string[] {
  const next = new Set(knownScope(scope, corpora, listed));
  if (on) next.add(value); else next.delete(value);
  // Without a list there is no order to put them in, and no option to filter them by.
  if (!listed) return [...next];
  return scopeOptions(corpora).map((o) => o.value).filter((v) => next.has(v));
}

/** The part of a search log row that "Search again" reads. */
export interface LoggedSearch {
  query?: string | null;
  queryChars: number;
  /** The qualified names of the scope the search resolved to, joined by commas; the log cuts a long list and ends it with ",…". */
  corpora: string;
  mode: string;
  degraded: boolean;
  /** Absent on a row written before the log recorded filters. */
  filters?: SearchLogFilters | null;
}

/** Whether the log kept all of the query's and the filters' text. A cut text would run as a different search, so it gets no action. */
export function canSearchAgain(row: Pick<LoggedSearch, 'query' | 'queryChars' | 'filters'>): boolean {
  return row.query != null && row.query.trim() !== '' && row.query.length >= row.queryChars && !row.filters?.cut;
}

/**
 * The sections of a git-history document, as the `section` filter of a search takes them: the message with the commit's
 * sha, author and date, the files it touched, and the patch.
 */
export const HISTORY_SECTIONS = ['message', 'stat', 'diff'];

/** The result limits the form offers, with the one it holds when a logged search asked for another. */
export function limitOptions(current: number): number[] {
  return [...new Set([5, 10, 20, 50, current])].sort((a, b) => a - b);
}

/**
 * The filters of a logged search as they are listed under its text, without the ones that were not set. A row from before
 * the log recorded filters says so, since its search may have had some.
 */
export function filterLabels(filters: SearchLogFilters | null | undefined): string[] {
  if (!filters) return ['filters not recorded'];
  const named: [string, string | null | undefined][] = [
    ['path', filters.pathPrefix], ['source', filters.source], ['file type', filters.language],
    ['symbol', filters.symbol], ['section', filters.section], ['phrase', filters.phrase],
  ];
  return [
    ...named.filter(([, value]) => value).map(([name, value]) => `${name}: ${value}`),
    ...(filters.distinctTitles === false ? ['every copy of a document'] : []),
    ...(filters.cut ? ['some filter text was shortened'] : []),
  ];
}

/** What the log recorded of a scope, split into the entries that name a listed corpus and the text that does not. */
interface LoggedScope {
  matched: string[];
  /** Text between commas that names no listed corpus or chunk set. */
  unmatched: string[];
  /** The list ends in ",…", which is how the log marks names it left out. */
  cut: boolean;
}

/**
 * Splits the log's comma-joined scope into the scope values that are listed. A name may hold a comma, so at each boundary
 * the longest listed value that ends at a comma or at the end of the text is taken; text that matches none runs to the
 * next comma and is reported as it was written.
 */
function readLoggedScope(logged: string, known: string[]): LoggedScope {
  const longestFirst = [...known].sort((a, b) => b.length - a.length);

  function split(list: string): { matched: string[]; unmatched: string[] } {
    const matched: string[] = [];
    const unmatched: string[] = [];
    if (list === '') return { matched, unmatched };
    let at = 0;
    while (at <= list.length) {
      const value = longestFirst.find((v) => list.startsWith(v, at) && (at + v.length === list.length || list[at + v.length] === ','));
      if (value !== undefined) {
        matched.push(value);
        at += value.length + 1;
        continue;
      }
      const comma = list.indexOf(',', at);
      const end = comma < 0 ? list.length : comma;
      unmatched.push(list.slice(at, end));
      at = end + 1;
    }
    return { matched, unmatched };
  }

  const whole = split(logged);
  // A corpus name may itself end in ",…", so the list is cut only when it does not read as listed names as it stands.
  if (!logged.endsWith(',…') || whole.unmatched.length === 0) return { ...whole, cut: false };
  return { ...split(logged.slice(0, -2)), cut: true };
}

/** A form made from a log row, and what the person has to check about its scope before searching. */
export interface LoggedDraft {
  draft: SearchDraft;
  /** Set when the scope does not stand for all of the original: the search then waits for the person to run it. */
  scopeNotice: string | null;
}

/**
 * The form a log row stands for: the text, the scope that resolved, the mode that ran, the limit and the filters. The
 * characters per hit are not logged, and neither are the filters of a row from before they were recorded; those fields are
 * at their defaults and are not carried over from what the form held before. A commit section is held
 * and is sent once the scope has a commit history. Until then it is a problem that stops the search, as a missing scope
 * entry is, and so is any other section, which the form cannot hold.
 * The scope is the logged entries that name a listed corpus or chunk set. A scope the log cut, or that names an entry no
 * longer listed, is not the original, and a search with fewer entries (or none, which is every corpus) would answer a wider
 * question, so `scopeNotice` says what is missing and the search is not started for the person. A degraded search logs the
 * mode it fell back to, which is not the one that was asked for, so the default mode applies.
 *
 * `listed` is whether the corpus list loaded; when it did not, no entry can be matched and the scope is left open with a notice.
 */
export function draftFromLog(row: LoggedSearch, corpora: Corpus[], listed = true): LoggedDraft {
  const names = scopeNames(corpora);
  const read = readLoggedScope(row.corpora, [...names.keys()]);
  const logged = valuesOf(read.matched, names);
  const merged = read.matched.length > logged.length;
  // Every corpus at its default chunk set is what a search with no scope resolves to, so it is left unnamed.
  const everyCorpus = !merged && corpora.length > 0 && corpora.every((c) => logged.includes(c.name)) && logged.length === corpora.length;
  const mode = !row.degraded && (row.mode === 'hybrid' || row.mode === 'semantic' || row.mode === 'keyword')
    ? row.mode
    : emptyDraft.mode;
  const scope = listed && !everyCorpus ? inScopeOrder(logged, corpora) : [];

  const problems: string[] = [];
  if (!listed) problems.push('The corpus list did not load, so the corpora of the original search could not be restored.');
  else {
    if (merged) problems.push('The original search used a corpus and one of its other chunk sets. That chunk set is now the default of the corpus, so the scope lists it once. To search the old default set as well, tick it in Corpus scope if it still exists.');
    if (read.cut) problems.push('The search log holds only part of the original search\'s corpus list.');
    if (read.unmatched.length > 0) {
      const one = read.unmatched.length === 1;
      problems.push(`The original search used ${read.unmatched.join(', ')}, and no corpus or chunk set has ${one ? 'that name' : 'those names'} now.`);
    }
  }
  const filters = row.filters;
  const section = filters?.section ?? null;
  const restored: SearchDraft = {
    ...emptyDraft,
    query: row.query ?? '',
    mode,
    scope,
    limit: filters?.limit ?? emptyDraft.limit,
    pathPrefix: filters?.pathPrefix ?? '',
    source: filters?.source ?? '',
    language: filters?.language ?? '',
    symbol: filters?.symbol ?? '',
    phrase: filters?.phrase ?? '',
    distinctTitles: filters?.distinctTitles === false ? false : null,
  };
  if (section !== null) {
    // Kept without a history in scope as well: toRequest leaves it out then, and it applies once one is ticked.
    const offered = HISTORY_SECTIONS.includes(section);
    if (offered) restored.section = section;
    if (!offered || !scopeHasHistory(restored, corpora, listed)) {
      problems.push(`The original search was limited to the section "${section}", which ${offered ? 'applies only when the scope has a commit history' : 'this form cannot set'}.`);
    }
  }

  const scopeNotice = problems.length === 0
    ? null
    : `Search again did not run. ${problems.join(' ')} The scope is set to ${scope.length === 0 ? 'All corpora' : scope.join(', ')}; check it, then press Search.`;

  return { draft: restored, scopeNotice };
}

function inScopeOrder(entries: string[], corpora: Corpus[]): string[] {
  const order = scopeOptions(corpora).map((o) => o.value);
  return [...entries].sort((a, b) => order.indexOf(a) - order.indexOf(b));
}
