import { useEffect, useRef, useState } from 'react';
import { api, type Corpus, type SearchHit, type SimilarResult, type TextLocation } from './api';
import {
  Badge,
  Button,
  CopyButton,
  Empty,
  ErrorBanner,
  Input,
  MultiSelect,
  Notice,
  Segmented,
  Select,
  SelectItem,
  Spinner,
} from './ui';
import { FileText, Layers, Search } from 'lucide-react';
import { cn } from 'cn';
import { splitOnTerms } from './lib/terms';
import { SearchFilterPanel } from './SearchFilters';
import { citationOf, contextBlock, copyLabel } from './hitContext';
import { slashFocusesSearch } from './shortcut';
import { useSearchStore, type SearchStore } from './searchStore';
import {
  ANY_SECTION,
  HISTORY_SECTIONS,
  canSearch,
  droppedScope,
  droppedScopeNotice,
  knownScope,
  limitOptions,
  missingFromList,
  scopeHasHistory,
  scopeOptions,
  searchToParams,
  sourceSuggestions,
  toggleScope,
  toRequest,
  type SearchDraft,
} from './searchState';
import { useHeld, type Held, type OpenFile } from './held';
import { FileViewer } from './FileViewer';

// ── Snippets ────────────────────────────────────────────────────────────────

/**
 * Languages whose chunks are code, and are therefore worth the monospace.
 *
 * Everything else is prose, which monospace actively harms: this corpus is ~15,000 chunks
 * of book, and a page of a book on system design set in 12px monospace is
 * slower to read than the same page anywhere else. A path or an identifier keeps it,
 * because column alignment and character distinction are the point there.
 */
const CODE_LANGUAGES = new Set([
  'csharp', 'typescript', 'javascript', 'tsx', 'jsx', 'python', 'go', 'rust', 'java',
  'cpp', 'c', 'sql', 'json', 'yaml', 'yml', 'xml', 'html', 'css', 'scss', 'shell',
  'bash', 'powershell', 'ruby', 'php', 'kotlin', 'swift', 'scala', 'toml', 'ini',
  'dockerfile', 'makefile', 'diff',
]);

function isProse(language?: string | null): boolean {
  return !language || !CODE_LANGUAGES.has(language.toLowerCase());
}

/**
 * A search hit's passage.
 *
 * Marks the query's terms, because the alternative is handing someone 1,500 characters and
 * letting them find the reason themselves. The mark is amber rather than the accent, which
 * already means "default" and "in use" elsewhere in this UI.
 */
function Snippet({ content, language, query }: { content: string; language?: string | null; query: string }) {
  const prose = isProse(language);
  const parts = splitOnTerms(content, query);

  return (
    <pre
      className={cn(
        'm-0 max-h-[340px] overflow-x-auto rounded-md bg-muted px-3 py-2.5 break-words whitespace-pre-wrap',
        // font-sans explicitly: <pre> is monospace in the UA stylesheet, so setting only
        // the size and the leading left the book pages in 14px monospace.
        prose ? 'font-sans text-sm leading-relaxed' : 'mono text-xs',
      )}
    >
      {parts.map((part, i) =>
        i % 2 === 1
          ? <mark key={i} className="rounded-[2px] bg-[var(--mark-bg)] px-[0.1em] text-[var(--mark-text)]">{part}</mark>
          : part,
      )}
    </pre>
  );
}

/** Shown while a search runs. See the comment at its use. */
function SearchSkeleton({ count = 3 }: { count?: number }) {
  return (
    <div className="grid gap-3" aria-hidden>
      {Array.from({ length: count }, (_, i) => (
        <div key={i} className="card p-3.5">
          <div className="mb-2 h-4 w-1/2 animate-pulse rounded bg-muted" />
          <div className="grid gap-1.5 rounded-md bg-muted px-3 py-2.5">
            <div className="h-3 w-full animate-pulse rounded bg-[var(--border)]" />
            <div className="h-3 w-[92%] animate-pulse rounded bg-[var(--border)]" />
            <div className="h-3 w-[78%] animate-pulse rounded bg-[var(--border)]" />
          </div>
        </div>
      ))}
    </div>
  );
}

// ── Search ──────────────────────────────────────────────────────────────────

/** The commit sections as the picker names them. Each leaves out every other document, files included. */
const SECTION_LABEL: Record<string, string> = {
  message: 'Commit messages only',
  stat: 'Commit stats only',
  diff: 'Commit diffs only',
};

/**
 * What a score means, by the mode that ran rather than the one asked for, since a degraded
 * search answers in keyword. Hybrid said "reciprocal rank fusion, k=2" after the server
 * moved to DBSF (D-06), which told anyone comparing two scores that the gap meant nothing.
 */
const SCORING: Record<string, string> = {
  hybrid: 'The meaning score and the keyword score are put on the same scale and added together (DBSF). Only compare scores from the same search',
  semantic: 'How close the chunk is in meaning to the query (cosine similarity)',
  keyword: 'How well the words match. Rare words count for more (IDF)',
};

/**
 * A corpus as a request names it: by id, because a kept result outlives a rename. The chunk set is in the name only, as
 * `docs:fine`, so it is taken from there.
 */
function corpusRef(id: string, name?: string | null): string {
  return id + (name?.match(/:.*$/)?.[0] ?? '');
}

/** Where to open the viewer: a hit, or a copy of one. */
type Place = Pick<SearchHit, 'corpusId' | 'corpusName' | 'filePath' | 'startLine' | 'endLine'>;

export function SearchView({
  corpora,
  corporaListed = true,
  store,
  openFile,
  onRan,
}: {
  corpora: Corpus[];
  /** The file open over the screen, where the shell keeps it in the address. */
  openFile?: Held<OpenFile | null>;
  /** Called with the parameters that name each search run, and whether they take the place of the entry there. */
  onRan?: (ran: string, replace: boolean) => void;
  /** Whether `corpora` was read from the server. A scope is checked against the list only when it was. */
  corporaListed?: boolean;
  /** The shell's store, which keeps the form and the results across screens. A screen without one keeps its own. */
  store?: SearchStore;
}) {
  const own = useSearchStore();
  const { state, setState, begin, isLatest } = store ?? own;
  const { draft, result, error, explain, filtersOpen, busy, scopeNotice, pendingRun } = state;
  const [viewing, setViewing] = useHeld<OpenFile | null>(openFile, null);
  // The hit whose "More like this" list is open. By the object, so that a new search closes it.
  const [likened, setLikened] = useState<SearchHit | null>(null);

  const openPlace = (place: Place) => setViewing({
    corpus: corpusRef(place.corpusId, place.corpusName),
    path: place.filePath,
    line: place.startLine,
    through: place.endLine,
  });
  const inputRef = useRef<HTMLInputElement>(null);

  const { query, mode, limit, section } = draft;
  // A change of scope is the person checking it, which ends the notice about what Search again could not restore.
  const patch = (changes: Partial<SearchDraft>) => setState((s) => ({
    ...s,
    draft: { ...s.draft, ...changes },
    scopeNotice: 'scope' in changes ? null : s.scopeNotice,
  }));

  // A scope entry whose corpus has gone is dropped from what is shown and sent, and the screen says so.
  const scope = knownScope(draft.scope, corpora, corporaListed);
  const dropped = droppedScope(draft.scope, corpora, corporaListed);
  const hasHistory = scopeHasHistory(draft, corpora, corporaListed);

  // Another screen asks for the form to be run by setting `pendingRun`. The request is cleared as it is taken, and the ref
  // keeps the repeat that StrictMode makes of an effect in development from running it twice before that clear is drawn.
  const taken = useRef(false);
  useEffect(() => {
    if (!pendingRun) {
      taken.current = false;
      return;
    }
    if (taken.current) return;
    taken.current = true;
    setState((s) => ({ ...s, pendingRun: false }));
    void run(undefined, true);
  }, [pendingRun]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (slashFocusesSearch(e)) {
        e.preventDefault();
        inputRef.current?.focus();
      }
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, []);

  async function run(e?: React.FormEvent, replace = false) {
    e?.preventDefault();
    // Enter submits while a search is running, and a search can finish after the screen was left and come back to. An
    // answer is kept only if no later search has started, so the screen shows the answer to what was asked last. Starting
    // one before the check below also ends the wait for an earlier one: its answer would land under a form that was not run.
    const mine = begin();
    if (!canSearch(draft)) {
      setState((s) => ({ ...s, busy: false }));
      return;
    }
    // The address names what was sent: a section chosen for a scope with no commit history is left out of both.
    const ran = searchToParams({ ...draft, scope, section: hasHistory ? draft.section : ANY_SECTION }).toString();
    setState((s) => ({ ...s, busy: true, error: null, scopeNotice: null, ran }));
    onRan?.(ran, replace);
    try {
      const answer = await api.search(toRequest(draft, corpora, corporaListed));
      if (isLatest(mine)) setState((s) => ({ ...s, result: answer }));
    } catch (err) {
      if (isLatest(mine)) setState((s) => ({ ...s, error: err }));
    } finally {
      if (isLatest(mine)) setState((s) => ({ ...s, busy: false }));
    }
  }

  return (
    <div className="grid gap-4">
      {/* Every other view names itself in an h1; this was the one screen with no heading
          at all, so the headings outline skipped it and a screen reader arrived somewhere
          unnamed. Not shown, because a "Search" title sitting on top of a search box that
          already says what it is would be furniture. */}
      <h1 className="sr-only">Search</h1>

      <form onSubmit={run} className="card p-4 grid gap-3">
        <Input
          ref={inputRef}
          className="h-11 text-base"
          placeholder="Ask a question, or paste a code fragment…   (press / to focus)"
          value={query}
          onChange={(e) => patch({ query: e.target.value })}
          // Explicit rather than trusting the form's implicit submission. The box asks a
          // question, so Enter has to answer it; preventDefault keeps this the only
          // submit even where the browser would also have done it.
          onKeyDown={(e) => {
            if (e.key !== 'Enter') return;
            e.preventDefault();
            void run();
          }}
        />

        <div className="flex gap-3 flex-wrap items-center">
          <Segmented
            label="Search mode"
            value={mode}
            onChange={(m) => patch({ mode: m })}
            options={[
              { value: 'hybrid', label: 'hybrid', title: 'Search by meaning and by words' },
              { value: 'semantic', label: 'semantic', title: 'Search by meaning only' },
              { value: 'keyword', label: 'keyword', title: 'Search for the words in the query. This also works when embeddings are unavailable. To find words in a fixed order, use Exact phrase under Filters' },
            ]}
          />

          <MultiSelect
            className="min-w-[170px]"
            aria-label="Corpus scope"
            noneLabel="All corpora"
            summary={(n) => `${n} corpora`}
            options={scopeOptions(corpora).map((o) => o.value)}
            value={scope}
            onToggle={(o, on) => patch({ scope: toggleScope(draft.scope, o, on, corpora, corporaListed) })}
            onClear={() => patch({ scope: [] })}
            footer="A name such as docs:fine means the chunk set “fine” of the corpus “docs”. A name without a colon uses the default set."
          />

          {hasHistory && (
            <Select
              className="w-auto"
              value={section}
              onValueChange={(v) => patch({ section: v })}
              aria-label="Commit section"
            >
              <SelectItem value={ANY_SECTION}>Any section</SelectItem>
              {HISTORY_SECTIONS.map((name) => (
                <SelectItem key={name} value={name}>{SECTION_LABEL[name]}</SelectItem>
              ))}
            </Select>
          )}

          <Select
            className="w-auto"
            value={String(limit)}
            onValueChange={(v) => patch({ limit: Number(v) })}
            aria-label="Result limit"
          >
            {limitOptions(limit).map((n) => (
              <SelectItem key={n} value={String(n)}>{n} results</SelectItem>
            ))}
          </Select>

          {/* size="default" is h-9, matching the Input, the Segmented control and both
              Selects on this row. Button defaults to the app's compact h-8, which left
              the one control that commits the search sitting 4px shorter than everything
              beside it. */}
          <Button variant="primary" size="default" type="submit" disabled={busy || !canSearch(draft)}>
            {busy ? <Spinner /> : <Search />}
            Search
          </Button>
        </div>

        <SearchFilterPanel
          draft={draft}
          onChange={patch}
          open={filtersOpen}
          onOpenChange={(open) => setState((st) => ({ ...st, filtersOpen: open }))}
          scope={scope}
          sources={sourceSuggestions(scope, corpora)}
        />
      </form>

      <ErrorBanner error={error} onDismiss={() => setState((s) => ({ ...s, error: null }))} />
      {scopeNotice && <Notice tone="warn">{scopeNotice}</Notice>}
      {/* The notice about a link that did not run already names what is missing. */}
      {dropped.length > 0 && !scopeNotice?.includes(missingFromList(dropped)) && (
        <Notice tone="warn">{droppedScopeNotice(dropped, scope.length)}</Notice>
      )}

      {result?.degraded && (
        <Notice tone="warn">
          <strong>Degraded:</strong> {result.degradedReason}
        </Notice>
      )}
      {/* An incomplete result is a warning, not a footnote. This was drawn in the accent
          blue, which is the colour the app uses for "default" and "in use", so the one
          line saying the index was still building looked like a label on it. */}
      {result?.note && <Notice tone="warn">{result.note}</Notice>}

      {/* A search over 15,000 chunks measured 5.4 s on this machine, and the only sign it
          was running was a spinner inside the button. At that length a spinner reads as a
          hung page; cards in the shape of the answer read as work in progress. The previous
          result is hidden rather than left underneath, because a header reading "10 results
          · 5028 ms" over passages from the last query is a stale answer to the new one. */}
      {busy && <SearchSkeleton />}

      {result && !busy && (
        <>
          <div className="flex items-center gap-2.5 text-sm flex-wrap">
            <span className="dim">
              {result.hits.length} result{result.hits.length === 1 ? '' : 's'} · {result.tookMs} ms
            </span>
            <Button onClick={() => setState((st) => ({ ...st, explain: !st.explain }))} className="py-0.5 px-2 text-xs">
              {explain ? 'Hide search details' : 'Search details'}
            </Button>
            {/* The hits as they are shown, and not a second search: the clipboard holds what is on the screen. */}
            {result.hits.length > 0 && <CopyButton text={contextBlock(result.hits)} label="Copy all as context" />}
          </div>

          {/* How to tell "the index is bad" from "the scope was wrong": the single
              most useful thing this screen can show. */}
          {explain && (
            <div className="card p-3 text-xs grid gap-1">
              <div><span className="dim">corpora searched:</span> {result.scope.map((s) => s.name).join(', ') || '(none)'}</div>
              <div><span className="dim">search mode:</span> {result.mode}{result.degraded ? ' (used because embeddings are unavailable)' : ''}</div>
              <div><span className="dim">scores:</span> {SCORING[result.mode.toLowerCase()] ?? result.mode}</div>
            </div>
          )}

          {result.hits.length === 0 ? (
            <Empty
              title="Nothing matched"
              hint="Check the scope and the filters first. If they are right, the corpus may still be indexing: see Jobs, under Activity."
            />
          ) : (
            <div className="grid gap-3">
              {result.hits.map((h, i) => (
                // `min-w-0`: a grid item's default `min-width: auto` will not let the
                // track be narrower than the item's own min-content, and this header's
                // min-content is a whole book title plus an unshrinkable section label.
                // The citation did truncate — after widening the track past the viewport,
                // which put a horizontal scrollbar under the entire page and pushed the
                // search box and the results count off the right-hand edge with it.
                <article key={`${h.corpusId}-${h.filePath}-${h.startLine}-${i}`} className="card min-w-0 p-3.5">
                  {/* The citation truncates; the actions do not move.
                      A book's filename is long — "An Invented Handbook - A Companion for
                      Readers, Reviewers, and Anyone Else Who Opens a Book to Its Index.epub"
                      — and wrapping it pushed Copy path and Open onto a second line, so
                      the controls sat in a different place on every result. The full text
                      is still on the element and in Copy path, which is how anyone
                      actually takes a citation. */}
                  {/* `flex-wrap` is inert where there is room, so the row still reads as
                      one line on a desktop. At phone width there is not room, and without
                      it Copy path and Open sat 80px past the right edge of the page. */}
                  <header className="flex flex-wrap gap-2.5 items-center mb-2">
                    {/* The fragment and the section label are the same fact. `book.pdf#page=198`
                        beside a `Page 198` badge spent two slots of one glance on one number, so
                        the fragment is dropped from the DISPLAY when a section is shown. The full
                        citation stays on the title attribute and in Copy path, which is what
                        anyone actually takes away. */}
                    <code
                      className="mono truncate text-sm font-semibold"
                      title={citationOf(h)}
                    >
                      {h.section ? citationOf(h).split('#')[0] : citationOf(h)}
                    </code>
                    {h.section && <span className="dim shrink-0 text-xs">· {h.section}</span>}
                    {/* Zero is the first chunk of a file, so the check is for a value and not for a truthy one. */}
                    {h.chunkIndex != null && <span className="dim shrink-0 text-xs">{`chunk ${h.chunkIndex}`}</span>}
                    <span className="flex-1" />
                    {h.language && <Badge>{h.language}</Badge>}
                    {result.scope.length > 1 && h.corpusName && <Badge tone="accent">{h.corpusName}</Badge>}
                    {/* The number Search details describes. A gap between two hits of one search
                        says something; the same figure from another search does not. */}
                    {h.score != null && (
                      <span
                        className="mono dim text-xs"
                        title={`Score. ${SCORING[result.mode.toLowerCase()] ?? result.mode}`}
                      >
                        {h.score.toFixed(3)}
                      </span>
                    )}
                    <CopyButton text={citationOf(h)} label="Copy path" />
                    {/* A snippet is forty lines out of a file. Reading on from it used to
                        mean leaving for an editor, which for an uploaded PDF is nowhere. */}
                    {h.corpusName && (
                      <Button
                        className="px-2 py-0.5 text-xs"
                        onClick={() => openPlace(h)}
                      >
                        <FileText />
                        Open
                      </Button>
                    )}
                  </header>
                  {h.sameTextAt && h.sameTextAt.length > 0 && (
                    <SameText places={h.sameTextAt} beside={h} onOpen={openPlace} />
                  )}
                  {h.symbols && h.symbols.length > 0 && (
                    <ul aria-label="Symbols" className="mb-2 flex flex-wrap gap-1.5">
                      {h.symbols.map((symbol, n) => (
                        <li key={`${n}-${symbol}`}><Badge className="mono">{symbol}</Badge></li>
                      ))}
                    </ul>
                  )}
                  <Snippet content={h.content} language={h.language} query={result.query} />
                  {h.corpusName && h.chunkIndex != null && (
                    <>
                      <Button
                        className="mt-2 px-2 py-0.5 text-xs"
                        aria-expanded={likened === h}
                        title="Show the passages of other files that are closest in meaning to this one"
                        onClick={() => setLikened(likened === h ? null : h)}
                      >
                        <Layers />
                        More like this
                      </Button>
                      {likened === h && (
                        <MoreLikeThis
                          hit={h}
                          corpora={result.scope.map((s) => corpusRef(s.id, s.name))}
                          onOpen={openPlace}
                          onClose={() => setLikened(null)}
                        />
                      )}
                    </>
                  )}
                </article>
              ))}
            </div>
          )}
        </>
      )}

      {viewing && (
        <FileViewer
          corpus={viewing.corpus}
          path={viewing.path}
          aroundLine={viewing.line}
          throughLine={viewing.through}
          onClose={() => setViewing(null)}
        />
      )}

      {!result && !busy && (
        <Empty
          title="Search your indexed content"
          hint={corporaListed && corpora.length === 0 ? 'No corpora yet. Create one under Corpora first.' : 'Hybrid search uses both the meaning and the exact words of your query. Keyword search also works when embeddings are unavailable.'}
        />
      )}
    </div>
  );
}

/** The passages closest to a hit, from the corpora its search looked in. Asked for when the list is opened. */
function MoreLikeThis({ hit, corpora, onOpen, onClose }: {
  hit: SearchHit;
  corpora: string[];
  onOpen: (place: Place) => void;
  onClose: () => void;
}) {
  const [found, setFound] = useState<SimilarResult | null>(null);
  const [error, setError] = useState<unknown>(null);

  useEffect(() => {
    let current = true;
    api.similar({
      corpus: corpusRef(hit.corpusId, hit.corpusName),
      sourceId: hit.sourceId,
      filePath: hit.filePath,
      chunkIndex: hit.chunkIndex,
      searchCorpora: corpora,
      maxCharsPerHit: 600,
    }).then(
      (answer) => { if (current) setFound(answer); },
      (err) => { if (current) setError(err); },
    );
    return () => { current = false; };
    // Once, for the hit the list was opened on.
  }, []);

  return (
    <section aria-label="More like this" className="mt-2 grid gap-2 border-l-2 border-border pl-3">
      {/* Dismissing the error closes the list: it was asked for once, so there is nothing left to show in it. */}
      <ErrorBanner error={error} onDismiss={onClose} />
      {!found && !error && <p className="dim flex items-center gap-2 text-xs"><Spinner /> Looking for similar passages</p>}
      {found?.note && <Notice tone="warn">{found.note}</Notice>}
      {/* The hit's own card lists its copies when the search collapsed them, so this is for a search that did not. */}
      {!hit.sameTextAt?.length && found?.passage.sameTextAt && found.passage.sameTextAt.length > 0 && (
        <SameText places={found.passage.sameTextAt} beside={hit} onOpen={onOpen} />
      )}
      {found && found.hits.length === 0 && (
        <p className="dim text-xs">No other file in the corpora searched has a passage to show.</p>
      )}
      {found?.hits.map((like) => (
        <div key={`${like.corpusId}-${like.sourceId}-${like.filePath}`} className="min-w-0">
          <div className="mb-1 flex flex-wrap items-center gap-2">
            <code className="mono min-w-0 truncate text-xs font-semibold" title={citationOf(like)}>
              {copyLabel(like, hit, citationOf(like))}
            </code>
            {like.section && <span className="dim shrink-0 text-xs">· {like.section}</span>}
            <span className="flex-1" />
            {like.score != null && (
              <span className="mono dim text-xs" title="Cosine similarity to the passage above. 1 is identical">
                {`similarity ${like.score.toFixed(2)}`}
              </span>
            )}
            <Button className="px-2 py-0.5 text-xs" aria-label={`Open ${citationOf(like)}`} onClick={() => onOpen(like)}>
              <FileText />
              Open
            </Button>
          </div>
          <Snippet content={like.content} language={like.language} query="" />
        </div>
      ))}
    </section>
  );
}

/** How many of a hit's copies are listed before the rest are behind a button. */
const COPIES_SHOWN = 3;

/**
 * The other files that hold a hit's text. Each opens in the viewer. A file from a different source folder or corpus than
 * the hit's is labelled with it, so that two files at one path can be told apart.
 */
function SameText({ places, beside, onOpen }: {
  places: TextLocation[];
  beside: SearchHit;
  onOpen: (place: TextLocation) => void;
}) {
  const [all, setAll] = useState(false);
  const shown = all ? places : places.slice(0, COPIES_SHOWN);
  return (
    <div className="mb-2 flex flex-wrap items-center gap-1.5 text-xs">
      <span className="dim">Same text also in</span>
      <ul aria-label="Same text also in" className="contents">
        {shown.map((place) => (
          <li key={`${place.corpusId}-${place.sourceId}-${place.filePath}`} className="min-w-0">
            <Button className="mono max-w-full truncate px-2 py-0.5 text-xs" title={place.location} onClick={() => onOpen(place)}>
              {copyLabel(place, beside, place.filePath)}
            </Button>
          </li>
        ))}
      </ul>
      {places.length > shown.length && (
        <Button className="px-2 py-0.5 text-xs" onClick={() => setAll(true)}>{`${places.length - shown.length} more`}</Button>
      )}
    </div>
  );
}
