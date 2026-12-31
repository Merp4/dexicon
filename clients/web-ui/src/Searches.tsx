import { useEffect, useState, type FormEvent } from 'react';
import { useInfiniteQuery, useQuery, useQueryClient, type QueryFunction } from '@tanstack/react-query';
import { RefreshCw, Search } from 'lucide-react';
import type { SearchLogItem, SearchLogPage } from './api';
import {
  getApiSearchesInfiniteOptions, getApiSearchesInfiniteQueryKey, getApiTokensOptions,
} from './generated/@tanstack/react-query.gen';
import {
  Badge, Button, Empty, Notice, MultiSelect, Segmented, Spinner, localTime, relativeTime,
} from './ui';
import { count } from './lib/units';
import { SuggestInput } from './SuggestInput';
import { canSearchAgain, filterLabels } from './searchState';
import { useHeld, type Held } from './held';

/**
 * The searches that ran, newest first: which key, through which interface, what was asked and the result. A search
 * refused before it ran (an unknown corpus) is not listed. The text is what callers sent, and the context hook sends each
 * prompt it handles, so the screen states the retention period and whether the text is stored.
 */

export type Which = 'all' | 'nothing';

/** What the list is narrowed by. The two text filters are the ones applied, not the ones still being typed. */
export interface SearchesFilter {
  which: Which;
  surfaces: string[];
  key: string;
  corpus: string;
}

export const NO_SEARCHES_FILTER: SearchesFilter = { which: 'all', surfaces: [], key: '', corpus: '' };

const SURFACES = ['mcp', 'api', 'context', 'other'];

const SURFACE_LABEL: Record<string, string> = {
  Mcp: 'MCP tool',
  Api: 'Web UI or REST API',
  Context: 'Context API',
  Other: 'Unknown',
};

const PAGE = 50;

/** What a request for a page carries: only the filters that are set, so an unset one asks for no narrowing. */
export function queryFor(which: Which, surfaces: string[], text: { key: string; corpus: string }) {
  return {
    limit: PAGE,
    ...(which === 'nothing' ? { noResults: true } : {}),
    ...(surfaces.length > 0 ? { surface: surfaces } : {}),
    ...(text.key ? { key: text.key } : {}),
    ...(text.corpus ? { corpus: text.corpus } : {}),
  };
}

/** The text the server kept, or what it kept instead when it kept none. */
export function whatWasAsked(item: Pick<SearchLogItem, 'query' | 'queryChars'>): string {
  if (item.query == null) return `Text not stored (${count(item.queryChars, 'character')})`;
  return item.query.length < item.queryChars ? `${item.query}…` : item.query;
}

/** The most characters of a query that an action's accessible name repeats. */
const NAME_QUERY_CHARS = 80;

/** The start of a query for an accessible name, at most 80 characters and never cutting a character in two. */
export function shortened(query: string): string {
  const characters = Array.from(query);
  return characters.length <= NAME_QUERY_CHARS ? query : `${characters.slice(0, NAME_QUERY_CHARS).join('')}…`;
}

/** Scores are in the units of the mode that ran, so a figure is shown and never compared across rows. */
export function score(item: Pick<SearchLogItem, 'topScore'>): string {
  return item.topScore == null ? '' : item.topScore.toFixed(3);
}

export function SearchesView({
  onError,
  onSearchAgain,
  corpusNames = [],
  shownFilter,
}: {
  /** The filters to show, where the shell keeps them in the address. */
  shownFilter?: Held<SearchesFilter>;
  /** The corpora there are, which the corpus filter suggests. The log also holds names since removed. */
  corpusNames?: string[];
  onError: (e: unknown) => void;
  /** Opens Search with a row's query and runs it. A row without its whole text has no such action. */
  onSearchAgain?: (row: SearchLogItem) => void;
}) {
  const [filter, setFilter] = useHeld(shownFilter, NO_SEARCHES_FILTER);
  const { which } = filter;
  const surfaces = SURFACES.filter((s) => filter.surfaces.includes(s));
  const setWhich = (which: Which) => setFilter({ ...filter, which });
  const setSurfaces = (surfaces: string[]) => setFilter({ ...filter, surfaces });

  // The two text filters are applied when the form is submitted, not on each keystroke: each change is a
  // query over the whole log.
  const [keyDraft, setKeyDraft] = useState(filter.key);
  const [corpusDraft, setCorpusDraft] = useState(filter.corpus);
  const text = { key: filter.key, corpus: filter.corpus };
  // The boxes follow the filters applied when those change from outside them, as on Back.
  useEffect(() => { setKeyDraft(filter.key); setCorpusDraft(filter.corpus); }, [filter.key, filter.corpus]);

  // Suggestions for the key filter. The filter takes any text, so a list that cannot be read leaves it as it was.
  const keyNames = useQuery({
    ...getApiTokensOptions(),
    select: (keys) => [...new Set(keys.map((k) => k.name))].sort(),
  }).data ?? [];

  const queryClient = useQueryClient();
  const options = { query: queryFor(which, surfaces, text) };
  // Each set of filters has its own cached pages, so a page asked for under the old filters is not added to the new list.
  // The generated infinite options lose the page type, so the key and function are typed here.
  const { queryKey, queryFn } = getApiSearchesInfiniteOptions(options);
  type PageParam = number | Pick<(typeof queryKey)[0], 'body' | 'headers' | 'path' | 'query'>;
  const log = useInfiniteQuery({
    queryKey,
    queryFn: queryFn as QueryFunction<SearchLogPage, typeof queryKey, PageParam>,
    // An empty object asks for the newest page; a number is the `before` of an older one.
    initialPageParam: {} as PageParam,
    getNextPageParam: (page: SearchLogPage) => page.nextBefore ?? undefined,
    // Dropped on leaving the screen, so coming back reads the newest page and not the pages loaded before.
    gcTime: 0,
    // A refetch reads every loaded page again, so it waits for Refresh.
    refetchOnWindowFocus: false,
  });
  useEffect(() => { if (log.error) onError(log.error); }, [log.error, onError]);
  const reload = () => queryClient.resetQueries({ queryKey: getApiSearchesInfiniteQueryKey(options), exact: true });

  function applyText(e: FormEvent) {
    e.preventDefault();
    setFilter({ ...filter, key: keyDraft.trim(), corpus: corpusDraft.trim() });
  }

  const rows = log.data ? log.data.pages.flatMap((page) => page.items) : null;
  const newest = log.data?.pages[0];
  const settings = newest?.settings;
  const filtered = which !== 'all' || surfaces.length > 0 || text.key !== '' || text.corpus !== '';

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="m-0 text-lg">Search history</h1>
          <p className="m-0 mt-1 max-w-[70ch] text-sm text-muted-foreground">
            Recent searches, newest first. Choose No results to see only the searches that found nothing.
          </p>
        </div>
        <Button onClick={() => void reload()}>
          <RefreshCw />
          Refresh
        </Button>
      </div>

      {settings && !settings.enabled && (
        <Notice tone="warn">
          The search log is switched off (<code>DEXICON__SEARCHLOG__ENABLED</code>), so new searches are not recorded.
          Existing entries are still deleted when they pass the retention period, and are kept indefinitely if it is 0 days or less.
        </Notice>
      )}
      {settings?.enabled && (
        <Notice tone="neutral">
          {settings.retentionDays <= 0 ? 'Kept indefinitely.' : `Kept for ${count(settings.retentionDays, 'day')}.`}{' '}
          {settings.storesQueryText
            ? 'Query and filter text is stored, including each prompt the context hook sends, and is included in backups of the catalogue.'
            : 'Query and filter text is not stored, only the length of the query.'}
          {settings.dropped > 0 && <> {count(settings.dropped, 'search', 'searches')} could not be recorded since the server started.</>}
        </Notice>
      )}

      <div className="flex flex-wrap items-end gap-3">
        <Segmented<Which>
          label="Which searches"
          value={which}
          onChange={setWhich}
          options={[
            { value: 'all', label: 'All' },
            { value: 'nothing', label: 'No results' },
          ]}
        />
        <MultiSelect
          className="min-w-40"
          aria-label="Interface"
          noneLabel="Any interface"
          summary={(n) => `${n} interfaces`}
          options={SURFACES}
          labelOf={(s) => SURFACE_LABEL[s[0].toUpperCase() + s.slice(1)] ?? s}
          value={surfaces}
          onToggle={(s, on) => setSurfaces(SURFACES.filter((x) => (x === s ? on : surfaces.includes(x))))}
          onClear={() => setSurfaces([])}
        />
        <form className="flex flex-wrap items-center gap-2" onSubmit={applyText}>
          <SuggestInput
            aria-label="Key name"
            placeholder="Key contains"
            className="w-40"
            text={keyDraft}
            onText={setKeyDraft}
            options={keyNames.map((value) => ({ value }))}
            onPick={setKeyDraft}
          />
          <SuggestInput
            aria-label="Corpus name"
            placeholder="Corpus contains"
            className="w-44"
            text={corpusDraft}
            onText={setCorpusDraft}
            options={corpusNames.map((value) => ({ value }))}
            onPick={setCorpusDraft}
          />
          <Button type="submit">Filter</Button>
        </form>
      </div>

      {rows === null && (log.errorUpdateCount > 0
        ? (
          <Empty
            title="The searches could not be loaded"
            hint="Check that Dexicon is running, then try again."
            action={(
              <Button disabled={log.isFetching} onClick={() => { onError(null); void log.refetch(); }}>Try again</Button>
            )}
          />
        )
        : <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
      )}

      {rows !== null && rows.length === 0 && (
        filtered
          ? <Empty title="No searches match" hint="Remove a filter to see more." />
          : <Empty
              title="No searches recorded"
              hint={settings?.enabled === false
                ? 'The search log is switched off.'
                : 'Searches from the Search screen, agents and the context hook appear here.'}
            />
      )}

      {rows !== null && rows.length > 0 && newest && (
        <>
          <p className="m-0 text-sm text-muted-foreground" aria-live="polite">
            {count(newest.matching, 'search', 'searches')} {filtered ? (newest.matching === 1 ? 'matches' : 'match') : 'recorded'}.
            {newest.oldestUtc && <> The oldest was <time title={localTime(newest.oldestUtc)}>{relativeTime(newest.oldestUtc)}</time>.</>}
          </p>
          <div className="overflow-x-auto rounded-lg border border-border bg-card">
            {/* Below 1024px each search is a block with the question first, since the nine columns need 900px. The roles are
                written out because a browser drops a table's own once its parts are not displayed as a table. */}
            <table role="table" className="w-full border-collapse text-left text-sm max-lg:block lg:min-w-[900px]">
              <thead role="rowgroup" className="max-lg:sr-only">
                <tr role="row" className="border-b border-border text-xs uppercase tracking-wide text-muted-foreground">
                  <th scope="col" role="columnheader" className="px-3 py-2 font-medium">When</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 font-medium">Key</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 font-medium">Interface</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 font-medium">Corpora</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 font-medium">Asked</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 text-right font-medium">Hits</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 text-right font-medium">Top score</th>
                  <th scope="col" role="columnheader" className="px-3 py-2 text-right font-medium">Took</th>
                  {onSearchAgain && <th scope="col" role="columnheader" className="px-3 py-2"><span className="sr-only">Actions</span></th>}
                </tr>
              </thead>
              <tbody role="rowgroup" className="max-lg:block">
                {rows.map((r) => (
                  <tr
                    key={r.id}
                    role="row"
                    className="border-b border-border align-top last:border-b-0 max-lg:flex max-lg:flex-wrap max-lg:items-center max-lg:gap-x-3 max-lg:gap-y-1 max-lg:px-3 max-lg:py-2.5"
                  >
                    <td role="cell" className="whitespace-nowrap px-3 py-2 max-lg:p-0 max-lg:text-muted-foreground">
                      <time title={localTime(r.atUtc)}>{relativeTime(r.atUtc)}</time>
                    </td>
                    <td role="cell" className="px-3 py-2 max-lg:p-0">{r.keyName}</td>
                    <td role="cell" className="px-3 py-2 max-lg:p-0">
                      <Badge tone={r.surface === 'Other' ? 'warn' : 'neutral'}>{SURFACE_LABEL[r.surface] ?? r.surface}</Badge>
                    </td>
                    <td role="cell" className="px-3 py-2 [overflow-wrap:anywhere] max-lg:p-0">{r.corpora}</td>
                    <td role="cell" className="px-3 py-2 [overflow-wrap:anywhere] max-lg:order-first max-lg:basis-full max-lg:p-0 lg:max-w-[34ch]">
                      <span className={r.query == null ? 'text-muted-foreground' : undefined}>{whatWasAsked(r)}</span>
                      {filterLabels(r.filters).length > 0 && (
                        <span className="mt-0.5 flex flex-wrap gap-x-3 text-xs text-muted-foreground">
                          {/* Text a caller typed: isolated, so one value cannot reorder or run into the next. */}
                          {filterLabels(r.filters).map((label) => <bdi key={label}>{label}</bdi>)}
                        </span>
                      )}
                    </td>
                    <td role="cell" className="px-3 py-2 text-right max-lg:p-0">
                      <span aria-hidden className="text-muted-foreground lg:hidden">Hits </span>
                      {r.hits === 0 ? <Badge tone="warn">none</Badge> : r.hits}
                    </td>
                    <td
                      role="cell"
                      className={`px-3 py-2 text-right tabular-nums max-lg:p-0 ${r.topScore == null ? 'max-lg:sr-only' : ''}`}
                      title="Score of the top result. Do not compare it with the score of another search."
                    >
                      <span aria-hidden className="text-muted-foreground lg:hidden">Top score </span>
                      {score(r)}
                    </td>
                    <td role="cell" className="whitespace-nowrap px-3 py-2 text-right tabular-nums max-lg:p-0">
                      {r.tookMs} ms
                      {r.degraded && <Badge tone="warn" className="ml-1.5">keyword only</Badge>}
                    </td>
                    {onSearchAgain && (
                      <td role="cell" className="whitespace-nowrap px-3 py-2 text-right max-lg:ml-auto max-lg:p-0">
                        {canSearchAgain(r) && (
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            title="Search again: run this query, scope, mode and filters on the current index"
                            onClick={() => onSearchAgain(r)}
                            aria-label={`Search again: ${shortened(r.query ?? '')}`}
                          >
                            <Search />
                          </Button>
                        )}
                      </td>
                    )}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {log.hasNextPage && (
            <div className="flex justify-center">
              <Button disabled={log.isFetchingNextPage} onClick={() => void log.fetchNextPage()}>
                {log.isFetchingNextPage ? 'Loading…' : 'Older searches'}
              </Button>
            </div>
          )}
        </>
      )}
    </div>
  );
}
