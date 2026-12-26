import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import { RefreshCw, Search } from 'lucide-react';
import { api, type SearchLogItem, type SearchLogPage } from './api';
import {
  Badge, Button, Empty, Notice, MultiSelect, Segmented, Spinner, localTime, relativeTime,
} from './ui';
import { count } from './lib/units';
import { SuggestInput } from './SuggestInput';
import { canSearchAgain, filterLabels } from './searchState';

/**
 * The searches that ran, newest first: which key, through which interface, what was asked and the result. A search
 * refused before it ran (an unknown corpus) is not listed. The text is what callers sent, and the context hook sends each
 * prompt it handles, so the screen states the retention period and whether the text is stored.
 */

export type Which = 'all' | 'nothing';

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
}: {
  /** The corpora there are, which the corpus filter suggests. The log also holds names since removed. */
  corpusNames?: string[];
  onError: (e: unknown) => void;
  /** Opens Search with a row's query and runs it. A row without its whole text has no such action. */
  onSearchAgain?: (row: SearchLogItem) => void;
}) {
  const [which, setWhich] = useState<Which>('all');
  const [surfaces, setSurfaces] = useState<string[]>([]);

  // The two text filters are applied when the form is submitted, not on each keystroke: each change is a
  // query over the whole log.
  const [keyDraft, setKeyDraft] = useState('');
  const [corpusDraft, setCorpusDraft] = useState('');
  const [text, setText] = useState({ key: '', corpus: '' });
  const [keyNames, setKeyNames] = useState<string[]>([]);

  // Suggestions for the key filter. The filter takes any text, so a list that cannot be read leaves it as it was.
  useEffect(() => {
    let left = false;
    void (async () => {
      try {
        const keys = await api.listTokens();
        if (!left) setKeyNames([...new Set(keys.map((k) => k.name))].sort());
      } catch {
        // No suggestions.
      }
    })();
    return () => { left = true; };
  }, []);

  const [first, setFirst] = useState<SearchLogPage | null>(null);
  const [more, setMore] = useState<SearchLogItem[]>([]);
  const [next, setNext] = useState<number | null>(null);
  const [loadingMore, setLoadingMore] = useState(false);
  const [reload, setReload] = useState(0);

  // Which answer the screen is waiting for. A page of older searches that arrives after the filters changed was asked
  // under the old ones, and is dropped.
  const generation = useRef(0);

  const filters = useCallback(() => queryFor(which, surfaces, text), [which, surfaces, text]);

  useEffect(() => {
    let cancelled = false;
    generation.current += 1;
    setFirst(null);
    setMore([]);
    api.listSearches(filters())
      .then((page) => {
        if (cancelled) return;
        setFirst(page);
        setNext(page.nextBefore ?? null);
      })
      .catch((e) => { if (!cancelled) onError(e); });
    // Closing the screen drops a page of older searches still on its way, as a changed filter does.
    return () => { cancelled = true; generation.current += 1; };
  }, [filters, reload, onError]);

  async function loadMore() {
    if (next == null) return;
    setLoadingMore(true);
    const asked = generation.current;
    try {
      const page = await api.listSearches({ ...filters(), before: next });
      if (asked !== generation.current) return;
      setMore((rows) => [...rows, ...page.items]);
      setNext(page.nextBefore ?? null);
    } catch (e) {
      if (asked === generation.current) onError(e);
    } finally {
      setLoadingMore(false);
    }
  }

  function applyText(e: FormEvent) {
    e.preventDefault();
    setText({ key: keyDraft.trim(), corpus: corpusDraft.trim() });
  }

  const rows = first ? [...first.items, ...more] : null;
  const settings = first?.settings;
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
        <Button onClick={() => setReload((n) => n + 1)}>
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
          onToggle={(s, on) => setSurfaces((now) => SURFACES.filter((x) => (x === s ? on : now.includes(x))))}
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

      {rows === null && (
        <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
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

      {rows !== null && rows.length > 0 && first && (
        <>
          <p className="m-0 text-sm text-muted-foreground" aria-live="polite">
            {count(first.matching, 'search', 'searches')} {filtered ? (first.matching === 1 ? 'matches' : 'match') : 'recorded'}.
            {first.oldestUtc && <> The oldest was <time title={localTime(first.oldestUtc)}>{relativeTime(first.oldestUtc)}</time>.</>}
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
                      title={r.mode === 'hybrid' ? 'Score of the top result. Hybrid scores cannot be compared between searches' : 'Score of the top result'}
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
          {next != null && (
            <div className="flex justify-center">
              <Button disabled={loadingMore} onClick={() => void loadMore()}>
                {loadingMore ? 'Loading…' : 'Older searches'}
              </Button>
            </div>
          )}
        </>
      )}
    </div>
  );
}
