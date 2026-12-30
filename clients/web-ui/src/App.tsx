import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { QueryClientProvider, useQuery, useQueryClient } from '@tanstack/react-query';
import { HashRouter, Link, Navigate, Outlet, Route, Routes, useLocation, useNavigate } from 'react-router';
import {
  getApiCorporaOptions, getApiCorporaQueryKey, getApiJobsOptions, getApiJobsQueryKey, getApiTokensOptions,
  getApiTokensQueryKey, getHealthzOptions,
} from './generated/@tanstack/react-query.gen';
import { createQueryClient, readAgain, signalWithTimeout, useLastError, useReportError } from './query';
import {
  api,
  ApiError,
  getToken,
  isRunning,
  progressOf,
  setToken,
  subscribeToProgress,
  type Corpus,
  type CoverageGap,
  type Health,
  type IndexedFile,
  type EmbeddingModelInfo,
  type IndexedFileText,
  type Job,
  type Progress,
  type TokenSummary,
  type CorpusReach,
} from './api';
import {
  Badge, Button, CardButton, Checkbox, Chip, CopyButton, Empty, ErrorBanner, Field, Input, Modal,
  MultiSelect, Notice, Segmented, Select, SelectItem, Spinner, Tabs, fileStatusLabel, formatBytes, localTime, relativeTime, stateTone,
} from './ui';
import {
  Activity, ArrowLeft, Check, Database, FileText, Key, LogOut, Plus, RefreshCw, RotateCcw,
  Search, Settings, ShieldCheck, SlidersHorizontal, Trash2, TriangleAlert,
} from 'lucide-react';
import { cn } from 'cn';
import { historyContent, sourceName } from './lib/sources';
import { distance, isStale, refLabel } from './lib/refs';
import { count, unitFor, unitOf } from './lib/units';
import { splitOnTerms } from './lib/terms';
import { sameModelName } from './lib/modelNames';
import { parsePath, toPath, type View as RouteView } from './route';
import { WorkspacePicker } from './WorkspacePicker';
import { AddSourceModal, CorpusDefaultsModal, EditHistorySourceModal, EditSourceModal } from './SourceDialogs';

import { DocumentsView } from './Documents';
import { ChunkSetsPanel, ModelsView } from './ChunkSets';
import { suggestedOverlap, usableChunkTokens } from './chunkLimits';
import { ApprovalsView } from './Approvals';
import { SearchFilterPanel } from './SearchFilters';
import { citationOf, contextBlock } from './hitContext';
import { slashFocusesSearch } from './shortcut';
import { useSearchStore, type SearchStore } from './searchStore';
import {
  ANY_SECTION, HISTORY_SECTIONS, canSearch, draftFromLog, droppedScope, droppedScopeNotice, knownScope, limitOptions, missingFromList, scopeHasHistory, scopeOptions, searchToParams,
  sourceSuggestions, toggleScope, toRequest,
  type LoggedSearch, type SearchDraft,
} from './searchState';
import { useHeld, NO_LISTING, type FileListing, type Held, type OpenFile } from './held';
import {
  OPEN_PARAMS, useCorporaFilterInAddress, useDocumentInAddress, useFileInAddress, useFileListingInAddress,
  useSearchAddress, useSearchesFilterInAddress, useTabInAddress,
} from './address';
import { SearchesView } from './Searches';
import { Appearance } from './Appearance';
import { ErrorBoundary } from './ErrorBoundary';
import { JobCounts } from './JobCounts';
import { ConfigDownload } from './ConfigDownload';
import { ConfigUpload } from './ConfigUpload';
import {
  CORPORA_SORTS, CORPUS_STATES, corporaListed, NO_CORPORA_FILTER, useCorporaSort, type CorporaFilter, type CorporaSort,
} from './corporaList';

// The list and the parsing live in route.ts, so the URL and the switch below cannot
// drift apart.
type View = RouteView;

// One instance of each, so a list that has not arrived is the same value on every draw.
const NO_CORPORA: Corpus[] = [];
const NO_TOKENS: TokenSummary[] = [];
// A button held back this way can still take the focus a closing dialog gives back, which a disabled one cannot.
const HELD = 'aria-disabled:cursor-default aria-disabled:opacity-50';
/** How long one health report is waited for. */
const HEALTH_TIMEOUT_MS = 30000;

/**
 * The UI exists to answer four questions and to do nothing else:
 *   1. What is indexed, and is it current?
 *   2. What is the indexer doing now, and did anything fail?
 *   3. Does search return what I expect?
 *   4. Who can see what?
 */
export default function App() {
  const [token, setTok] = useState<string | null>(getToken());

  /**
   * `failed` is the session a request was refused for, when a 401 is the reason. A request
   * sent before a new sign-in can come back 401 after it, for the old session; signing out
   * then would end the new one, so a refusal for a session no longer stored is ignored.
   * Without `failed` it is the Sign out button, which ends the session stored now.
   */
  const signOut = (failed?: string | null) => {
    const current = getToken();
    if (failed !== undefined && failed !== current) return;
    void api.signOut(current);
    setToken(null);
    setTok(null);
  };

  if (!token) return <SignInGate onToken={(t) => { setToken(t); setTok(t); }} />;
  return (
    // Changes are applied at once, not in a transition: text boxes show what the address holds, and the query cache
    // cannot be read in a transition.
    <HashRouter useTransitions={false}>
      <Session onSignOut={signOut} />
    </HashRouter>
  );
}

/** The signed-in app with its query cache, which is made on sign-in and dropped on sign-out. */
function Session({ onSignOut }: { onSignOut: (failed?: string | null) => void }) {
  const [queryClient] = useState(createQueryClient);
  return (
    <QueryClientProvider client={queryClient}>
      <Shell onSignOut={onSignOut} />
    </QueryClientProvider>
  );
}

/**
 * The password, exchanged for a session bearer.
 *
 * It used to take a pasted API token, which meant the first thing a new install asked of
 * someone was to grep a 60-character secret out of a container log. The key model stayed;
 * it is now for agents, and administration is this.
 */
function SignInGate({ onToken }: { onToken: (t: string) => void }) {
  const [value, setValue] = useState('');
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // Where the password is found. Closed until asked for, or until a password is refused.
  const [help, setHelp] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      // Anonymous, so the stale bearer of a previous session must not be sent with it.
      setToken(null);
      const session = await api.signIn(value);
      setToken(session.token);
      onToken(session.token);
    } catch (err) {
      setToken(null);
      setError(err);
      if (err instanceof ApiError && err.status === 401) setHelp(true);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="grid min-h-[100dvh] place-items-center p-4">
      <form onSubmit={submit} className="card p-6 w-[100%] max-w-[480px]">
        <h1 className="mt-0 mx-0 mb-1 text-xl">Dexicon</h1>
        <p className="dim mt-0 mx-0 mb-5 text-sm">
          Sign in to continue.
        </p>

        <Field
          label="Admin password"
        >
          <Input
            type="password"
            aria-describedby={help ? 'password-help' : undefined}
            autoComplete="current-password"
            autoFocus
            value={value}
            onChange={(e) => setValue(e.target.value)}
          />
        </Field>

        <button
          type="button"
          className="dim -mt-2 mb-3.5 min-h-[24px] text-xs underline underline-offset-2"
          aria-expanded={help}
          aria-controls="password-help"
          onClick={() => setHelp((shown) => !shown)}
        >
          Where do I find the password?
        </button>
        {/* Set as code, so the command reads as one thing to copy rather than as a sentence that happens to
            contain a pipe. */}
        <p id="password-help" hidden={!help} className="dim -mt-2 mb-3.5 text-xs">
          On a fresh install it is printed once in the container log, in quotes on the third line:{' '}
          <code className="mono">docker compose logs dexicon | grep -A 2 'admin password'</code>. Enter it without the
          quotes. Set <code className="mono">DEXICON_ADMIN_PASSWORD</code> in <code className="mono">.env</code> to pin
          your own.
        </p>

        {error != null && <div className="mb-3.5"><ErrorBanner error={error} /></div>}

        <Button variant="primary" type="submit" disabled={!value.trim() || busy} className="w-[100%] justify-center">
          {busy ? <Spinner /> : null} Continue
        </Button>
      </form>
    </div>
  );
}

function Shell({ onSignOut }: { onSignOut: (failed?: string | null) => void }) {
  // The screen, and the corpus open on it, as the address names them.
  const location = useLocation();
  // The key alone is the same for two addresses the router did not write, such as one typed by hand.
  const shownAddress = `${location.key} ${location.pathname}${location.search}`;
  const { pathname } = location;
  const navigate = useNavigate();
  const { view, corpus } = parsePath(pathname);
  const selected = corpus ?? null;
  const queryClient = useQueryClient();
  const corporaQuery = useQuery(getApiCorporaOptions());
  const corpora = corporaQuery.data ?? NO_CORPORA;
  // False until the first answer or failure, so a screen is not drawn from an empty list that only means "not loaded yet".
  const corporaLoaded = corporaQuery.isFetched;
  // True once a list has been read. A failed read leaves `corpora` empty, which means "unknown" and not "no corpora", so a
  // kept scope is not pruned against it.
  const corporaListed = corporaQuery.data !== undefined;
  // The search screen draws from this, so its query, filters and results outlive the screen (docs/08-ui.md, Search).
  const search = useSearchStore();
  const [live, setLive] = useState<Record<string, Progress>>({});
  const [connected, setConnected] = useState(true);
  // What a screen reported. A failed read of the corpus list is held apart, because the list serves several screens.
  const [error, setError] = useState<unknown>(null);
  // A failed Search again read, and the failure of the shared list that the person has dismissed.
  const [againError, setAgainError] = useState<unknown>(null);
  const [dismissedError, setDismissedError] = useState<unknown>(null);
  const corporaError = useLastError(corporaQuery);
  const listError = againError ?? (corporaError !== dismissedError ? corporaError : null);
  useEffect(() => { setAgainError(null); }, [corporaQuery.dataUpdatedAt]);
  // What the screens show of the address's parameters.
  const [corporaFilter, setCorporaFilter] = useCorporaFilterInAddress();
  const searchFile = useFileInAddress();
  const corpusFile = useFileInAddress(selected ?? undefined);
  const fileListing = useFileListingInAddress();
  const openDocument = useDocumentInAddress();
  const approvalsTab = useTabInAddress<'waiting' | 'decided'>(['waiting', 'decided']);
  const searchesFilter = useSearchesFilterInAddress();
  const [corporaSort, setCorporaSort] = useCorporaSort();

  const openView = useCallback((to: View) => navigate(toPath({ view: to })), [navigate]);
  const openCorpus = (name: string) => navigate(toPath({ view: 'corpora', corpus: name }));

  // The navigation returns to the search, and to the filtered Corpora list, that was last shown: both are in the address,
  // which a bare link would drop. Set while drawing, as React has it for state that follows other state.
  const [left, setLeft] = useState<Partial<Record<View, string>>>({});
  if (view === 'search' || (view === 'corpora' && !selected)) {
    const kept = new URLSearchParams(location.search);
    for (const name of OPEN_PARAMS) kept.delete(name);
    const query = kept.toString();
    const last = query === '' ? '' : `?${query}`;
    if ((left[view] ?? '') !== last) setLeft({ ...left, [view]: last });
  }
  const addressOf = (to: View) => toPath({ view: to }) + (left[to] ?? '');

  // A read still on its way is cancelled first, so an older answer cannot bring back a corpus that a newer one no
  // longer lists.
  const refreshCorpora = useCallback(
    () => readAgain(queryClient, getApiCorporaQueryKey()), [queryClient]);

  // Search again decides the scope from a list read at the click, so a corpus deleted elsewhere since the screen opened
  // is not searched. A failed read restores no scope and says so. Only the last click is acted on, and only while Search
  // history is still the screen.
  const againClick = useRef(0);
  // The screen now, read after the click's list read answers: a person who opened another screen meanwhile stays there.
  const viewNow = useRef(view);
  viewNow.current = view;
  const searchAgain = useCallback(async (row: LoggedSearch) => {
    const mine = ++againClick.current;
    // Its own read, not the shared one, which a job's refresh may cancel while this waits.
    let list: Corpus[] = [];
    let listed = true;
    const seen = queryClient.getQueryState(getApiCorporaQueryKey())?.dataUpdatedAt;
    try {
      list = await api.listCorpora();
      // Kept for the other screens unless a newer read has answered meanwhile.
      if (queryClient.getQueryState(getApiCorporaQueryKey())?.dataUpdatedAt === seen) {
        queryClient.setQueryData(getApiCorporaQueryKey(), list);
        setAgainError(null);
      }
    } catch (e) {
      listed = false;
      setAgainError(e);
    }
    if (mine !== againClick.current || viewNow.current !== 'searches') return;
    const { draft, scopeNotice } = draftFromLog(row, list, listed);
    search.searchAgain(draft, scopeNotice);
    openView('search');
  }, [search, queryClient, openView]);

  // An error belongs to the screen it happened on. A failed read of the corpus list stays until a read succeeds, and a
  // failed search is kept with the search.
  useEffect(() => { setError(null); }, [view, selected]);

  const healthOptions = getHealthzOptions();
  const healthQuery = useQuery({
    ...healthOptions,
    queryFn: async (context) => {
      // The session this poll is sent with, so a 401 names the one it was refused for.
      const sent = getToken();
      // No new poll starts while one is waiting, so a request that never answers is given up on.
      const signal = signalWithTimeout(context.signal, HEALTH_TIMEOUT_MS);
      try {
        return await healthOptions.queryFn!({ ...context, signal });
      } catch (e) {
        if (e instanceof ApiError && e.status === 401) onSignOut(sent);
        throw e;
      }
    },
    refetchInterval: 15000,
  });
  const health = healthQuery.data ?? null;
  // A failed poll is NOT an outage. /healthz can be slow while indexing saturates Ollama, and blanking the state
  // would paint both dots red during perfectly normal work. The last answer is kept and marked as stale.
  const healthStale = useLastError(healthQuery) !== null;
  // So a decision on the Approvals screen can refresh the count it moved without waiting for the next poll.
  const { refetch: refreshHealth } = healthQuery;

  // Search and Search history decide a scope against the corpus list: Search again checks the logged names and the kept
  // scope drops deleted corpora. A corpus deleted elsewhere (an MCP client, the API, another tab) reaches this list only by a
  // read, so opening either screen reads it again. The query above makes the first read.
  const viewSeen = useRef(view);
  useEffect(() => {
    if (viewSeen.current === view) return;
    viewSeen.current = view;
    if (view === 'search' || view === 'searches') void refreshCorpora();
  }, [view, refreshCorpora]);

  // Seed from the jobs listing, because the stream only carries what happens NEXT.
  // Opening the page during an index showed the corpus badge saying "indexing" with no
  // progress under it until the next event arrived, which during extraction of a large
  // PDF is tens of seconds of a page that looks stuck.
  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const jobs = await api.listJobs();
        if (cancelled) return;
        const running = jobs.filter((j) => j.state === 'running' || j.state === 'queued');
        if (running.length === 0) return;
        // Mapped into the shape the stream sends, so `live` holds one kind of thing.
        // Seeded as a JobSummary and updated as an IndexProgress, every reader had to
        // guess which it had, and the guesses were wrong in both directions.
        setLive((prev) => {
          const next = { ...prev };
          // Only where the stream has said nothing yet: an event is fresher than a poll.
          for (const j of running) next[j.corpusId] ??= progressOf(j);
          return next;
        });
      } catch {
        // The bar is a convenience. Failing to seed it is not worth an error banner.
      }
    })();
    return () => { cancelled = true; };
  }, []);

  const jobsHeard = useRef(new Set<string>());
  useEffect(
    () =>
      subscribeToProgress(
        (p) => {
          setLive((prev) => ({ ...prev, [p.corpusId]: p }));
          // The list carries the state badges, the counts and whether a set can be promoted, so it is read when a
          // job is first heard of and when it ends.
          const started = !jobsHeard.current.has(p.jobId);
          jobsHeard.current.add(p.jobId);
          if (started || !isRunning(p)) {
            void refreshCorpora();
            void readAgain(queryClient, getApiJobsQueryKey());
          }
        },
        () => setConnected(false),
        () => setConnected(true),
      ),
    [refreshCorpora, queryClient],
  );

  // The screens that read the corpus list wait for it. Approvals, Access (which loads its own) and the Settings tabs do not.
  const needsCorpora = view === 'search' || view === 'corpora' || view === 'documents' || view === 'jobs' || view === 'searches';
  const ready = corporaLoaded || !needsCorpora;
  const onRan = useSearchAddress(search, ready && view === 'search', corpora, corporaListed);

  // Present for an administrator and absent for a key, which cannot decide anything.
  const waiting = health?.pendingProposals ?? 0;

  // Two items stand for a section of screens, each with its own address: Activity holds Jobs and Search history, and
  // Settings holds General, Dependencies and Embedding models. `open` is where the item goes, `views` are the screens it is current for.
  const nav: { id: string; label: string; Icon: typeof Search; open: View; views: readonly View[] }[] = [
    { id: 'search', label: 'Search', Icon: Search, open: 'search', views: ['search'] },
    { id: 'corpora', label: 'Corpora', Icon: Database, open: 'corpora', views: ['corpora'] },
    { id: 'documents', label: 'Documents', Icon: FileText, open: 'documents', views: ['documents'] },
    { id: 'activity', label: 'Activity', Icon: Activity, open: 'jobs', views: ['jobs', 'searches'] },
    { id: 'approvals', label: 'Approvals', Icon: ShieldCheck, open: 'approvals', views: ['approvals'] },
    { id: 'access', label: 'Access', Icon: Key, open: 'access', views: ['access'] },
    { id: 'settings', label: 'Settings', Icon: Settings, open: 'settings', views: ['settings', 'dependencies', 'models'] },
  ];

  return (
    <div className="flex flex-col min-h-[100dvh]">
      {/* `relative`: below the sm breakpoint the health panel is positioned against the bar, not
          against its button, which is wherever the wrapping put it. */}
      <header
        className="relative flex flex-wrap items-center gap-x-3 gap-y-2 border-b border-border bg-card px-4 py-2.5"
      >
        {/* Its own width, never shrunk. As a shrinking flex-1 item the chips wrapped inside
            the bar into two ragged rows whenever the bar was narrower than about 1,016px,
            which a browser at half of a 1920 screen always is. Unshrunk, the bar wraps the
            nav, then the status group, onto rows of their own instead, in the order they
            are read and tabbed through: no `order`, so what is seen is what is announced.
            `max-w-full` leaves only a phone's width to wrap the chips themselves. */}
        <nav className="flex max-w-full shrink-0 flex-wrap gap-1">
          {nav.map((n) => (
            <Chip
              key={n.id}
              // A link, so that a screen can be opened in another tab or copied.
              asChild
              active={n.views.includes(view)}
              flat
              // Underlined like the tabs inside a section, in place of the fill that a chosen Chip has.
              // Narrower than other chips, so the bar stays on one row at 1,024px with a scrollbar.
              className={cn('px-2 has-[>svg]:px-2', n.views.includes(view)
                && 'rounded-b-none border-b-2 border-transparent border-b-[var(--accent)] bg-transparent dark:border-transparent dark:border-b-[var(--accent)] dark:bg-transparent')}
              // `false`, not undefined, on the others: it is a valid aria-current value that
              // screen readers treat as absent, and it keeps every item in the bar
              // declaring the same kind of thing. Leaving it off made Chip fall back to
              // toggle semantics and announce the six you are NOT on as buttons you had
              // not pressed.
              aria-current={n.views.includes(view) ? 'page' : false}
              // Said whole, because the label and the count are separate elements and a screen
              // reader would join them as "Approvals3".
              aria-label={n.id === 'approvals' && waiting > 0 ? `Approvals, ${waiting} waiting` : undefined}
            >
              <Link to={addressOf(n.open)}>
                <n.Icon />
                {n.label}
                {/* Only where something is waiting for the person at the screen: a count that
                    reads zero all week is noise, and a dot that never goes away is ignored. */}
                {n.id === 'approvals' && waiting > 0 && (
                  <Badge tone="warn" className="ml-0.5">{waiting}</Badge>
                )}
              </Link>
            </Chip>
          ))}
        </nav>

        <div className="ml-auto flex shrink-0 items-center gap-3">
          <HealthDots health={health} connected={connected} stale={healthStale} />
          {/* Wrapped: passed directly, the click event would arrive as `failed`. */}
          {/* The parameters leave the address with the session: left there, the next sign-in here would run the search in
              it. Earlier history entries keep theirs. A session that expires keeps its parameters, so signing in again
              returns to the same place. */}
          <Button onClick={() => { navigate(pathname, { replace: true }); onSignOut(); }}>
            <LogOut />
            Sign out
          </Button>
        </div>
      </header>

      <main className="mx-auto w-full max-w-[1180px] flex-1 p-4">
        {listError != null && (
          <div className="mb-4">
            <ErrorBanner
              error={listError}
              onDismiss={() => { setAgainError(null); setDismissedError(corporaError); }}
            />
          </div>
        )}
        {error != null && (
          <div className="mb-4">
            <ErrorBanner error={error} onDismiss={() => setError(null)} />
          </div>
        )}

        {!ready ? (
          <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
        ) : (
          // One route to a view. Which view an address names is `parsePath`'s to say, so an unknown one, which it reads
          // as Search, has no route of its own and is sent to Search.
          <ErrorBoundary resetKey={shownAddress}>
            <Routes>
              {/* While the list has not loaded the scope is empty (nothing can be selected and Search again leaves it open), so `corporaListed` changes only the hint of the empty screen. */}
              <Route caseSensitive path="search/*" element={(
                <SearchView corpora={corpora} corporaListed={corporaListed} store={search} openFile={searchFile} onRan={onRan} />
              )} />
              <Route caseSensitive path="corpora/*" element={selected ? (
                <CorpusDetail
                  // One instance to a name: no rows, dialog or loaded id carries from one corpus to another.
                  key={selected}
                  name={selected}
                  live={live}
                  onBack={() => navigate(addressOf('corpora'))}
                  openFile={corpusFile}
                  shownListing={fileListing}
                  // In place of the old address, which would answer Back with a corpus that is not there.
                  onRenamed={(to) => navigate({ pathname: toPath({ view: 'corpora', corpus: to }), search: location.search }, { replace: true })}
                  onRefresh={refreshCorpora}
                  onError={setError}
                />
              ) : (
                <CorporaView
                  corpora={corpora}
                  listed={corporaListed}
                  live={live}
                  onRefresh={refreshCorpora}
                  onOpen={openCorpus}
                  filter={corporaFilter}
                  onFilter={setCorporaFilter}
                  sort={corporaSort}
                  onSort={setCorporaSort}
                />
              )} />
              <Route caseSensitive path="documents/*" element={(
                <DocumentsView corpora={corpora} onError={setError} onRefresh={refreshCorpora} openDocument={openDocument} />
              )} />
              <Route element={(
                <>
                  <Tabs
                    label="Activity"
                    value={view}
                    onChange={openView}
                    tabs={[{ value: 'jobs', label: 'Jobs' }, { value: 'searches', label: 'Search history' }]}
                  />
                  <Outlet />
                </>
              )}>
                <Route caseSensitive path="jobs/*" element={<JobsView corpora={corpora} live={live} onError={setError} />} />
                <Route caseSensitive path="searches/*" element={(
                  <SearchesView
                    corpusNames={corpora.map((c) => c.name)}
                    onError={setError}
                    onSearchAgain={(row) => { void searchAgain(row); }}
                    shownFilter={searchesFilter}
                  />
                )} />
              </Route>
              <Route caseSensitive path="approvals/*" element={(
                <ApprovalsView
                  onError={setError}
                  onDecided={() => { void refreshCorpora(); void refreshHealth(); }}
                  shownTab={approvalsTab}
                />
              )} />
              <Route caseSensitive path="access/*" element={<AccessView onError={setError} />} />
              <Route element={(
                <>
                  <Tabs
                    label="Settings"
                    value={view}
                    onChange={openView}
                    tabs={[
                      { value: 'settings', label: 'General' },
                      { value: 'dependencies', label: 'Dependencies' },
                      { value: 'models', label: 'Embedding models' },
                    ]}
                  />
                  <Outlet />
                </>
              )}>
                <Route caseSensitive path="models/*" element={<ModelsView />} />
                <Route caseSensitive path="dependencies/*" element={<DependenciesView health={health} />} />
                <Route caseSensitive path="settings/*" element={<SettingsView />} />
              </Route>
              <Route path="*" element={<Navigate to={toPath({ view: 'search' })} replace />} />
            </Routes>
          </ErrorBoundary>
        )}
      </main>
      {/* The version is absent until the first health answer, and from a server older than the field. */}
      <footer className="dim px-4 py-3 text-center text-xs">
        Dexicon{health?.version ? ` v${health.version}` : ''}
      </footer>
    </div>
  );
}

export function HealthDots({ health, connected, stale }: { health: Health | null; connected: boolean; stale: boolean }) {
  const [open, setOpen] = useState(false);
  const wrapper = useRef<HTMLDivElement>(null);

  // Escape and a click elsewhere, which is what every other popover on the web does and
  // what the rest of this app's dialogs already do. Without them the panel could only be
  // dismissed by finding the button again, so it sat over the page while you worked.
  useEffect(() => {
    if (!open) return;

    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && setOpen(false);
    const onPointer = (e: PointerEvent) => {
      if (!wrapper.current?.contains(e.target as Node)) setOpen(false);
    };

    document.addEventListener('keydown', onKey);
    document.addEventListener('pointerdown', onPointer);
    return () => {
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('pointerdown', onPointer);
    };
  }, [open]);

  // A dev tool that hides whether its dependencies are healthy wastes an hour of
  // someone's day per incident. One that cries wolf wastes just as much, so an
  // unknown state is grey, never red.
  const dot = (ok: boolean | undefined) => ({
    width: 8,
    height: 8,
    borderRadius: '50%',
    background: ok === undefined ? 'var(--text-dim)' : ok ? 'var(--ok)' : 'var(--danger)',
    opacity: stale ? 0.55 : 1,
    display: 'inline-block',
  });

  const missing = health?.missingModels ?? [];
  // Guarded for the same reason: a container built before the field answers without it.
  const changed = health?.changedModels ?? [];
  const reframed = health?.changedFramings ?? [];
  const missingText = missing.length > 0
    ? `${missing.length} embedding model${missing.length === 1 ? '' : 's'} a chunk set needs ` +
      `${missing.length === 1 ? 'is' : 'are'} missing`
    : '';
  const changedText = changed.length > 0
    ? `${changed.length} chunk set${changed.length === 1 ? '' : 's'} embedded by a model that has changed`
    : '';
  const reframedText = reframed.length > 0
    ? `${reframed.length} chunk set${reframed.length === 1 ? '' : 's'} embedded with a document framing that has changed`
    : '';

  return (
    <div className="sm:relative" ref={wrapper}>
      <Button
        onClick={() => setOpen((v) => !v)}
        aria-expanded={open}
        title={missingText || changedText || reframedText
          ? [missingText, changedText, reframedText].filter(Boolean).join('; ')
          : 'Dependency health'}
      >
        <span style={dot(health?.qdrant.reachable)} /> qdrant
        {/* The configured provider names itself. Hardcoding "ollama" labelled the dot
            with the wrong backend on any deployment whose default is not Ollama. */}
        <span className="ml-1.5" style={dot(health?.ollama.reachable)} /> {health?.ollama.provider ?? 'embeddings'}
        {/* Both dots can be green while a set is unsearchable, so the fault needs a mark
            of its own out here. Behind the click it is a fault the screen knows about and
            does not mention. */}
        {(missing.length > 0 || changed.length > 0 || reframed.length > 0) && (
          <>
            <TriangleAlert aria-hidden className="ml-1 size-3.5 text-[var(--warn-text)]" />
            {missing.length > 0 && (
              <span className="sr-only">
                {missing.length} embedding model{missing.length === 1 ? '' : 's'} missing
              </span>
            )}
            {changed.length > 0 && <span className="sr-only">{changedText}</span>}
            {reframed.length > 0 && <span className="sr-only">{reframedText}</span>}
          </>
        )}
        {stale && <span className="dim ml-1.5 text-xs">· checking</span>}
        {!connected && <span className="dim ml-1.5 text-xs">· reconnecting</span>}
      </Button>

      {/* The same entrance the dialogs use. This is the one panel in the app that is
          hand-rolled rather than a shadcn primitive, and it was the only one that appeared
          with a hard cut. `origin-top-right` so it grows from the button it belongs to
          rather than from its own middle. Reduced motion collapses the duration, handled
          once in index.css.

          Its width is the viewport's below the sm breakpoint and 330px from there. As a fixed
          330px box anchored to the right of the button it sat 84px off the left edge of a
          375px screen, where the wrapped bar leaves the button, and no scrolling reaches the
          part left of the viewport. Below sm the wrapper is not positioned, so the panel takes
          the bar (the header is `relative`) for its containing block and spans it, inset by
          the bar's own padding and no wider than 28rem, from its left edge. */}
      {open && health && (
        <div className="card absolute top-full right-4 left-4 z-20 mt-1 max-w-md origin-top-left p-3 text-xs shadow-lg animate-in fade-in-0 zoom-in-95 duration-150 sm:top-10 sm:right-0 sm:left-auto sm:mt-0 sm:w-[330px] sm:origin-top-right">
          <p className="mt-0 mx-0 mb-2 font-semibold">Qdrant</p>
          <p className="dim mono m-0 break-all">{health.qdrant.endpoint}</p>
          <p className="mt-1 mx-0 mb-3">
            <Badge tone={health.qdrant.reachable ? 'ok' : 'danger'}>{health.qdrant.reachable ? 'reachable' : 'unreachable'}</Badge>
          </p>

          {/* The provider's own name, not "Ollama": the default provider is configurable
              and the response has carried `provider` all along. */}
          <p className="mt-0 mx-0 mb-2 font-semibold">
            Embeddings <span className="dim font-normal">· {health.ollama.provider}</span>
          </p>
          <p className="dim mono m-0 break-all">{health.ollama.endpoint}</p>
          {/* Reachability, said the same way Qdrant says it. This badge used to carry the
              model name instead, so the panel never plainly answered the one question it
              exists for, and colour-coded a model name by whether the backend was up. */}
          <p className="mt-1 mx-0 mb-0">
            <Badge tone={health.ollama.reachable ? 'ok' : 'danger'}>
              {health.ollama.reachable ? 'reachable' : 'unreachable'}
            </Badge>
          </p>
          {/* The default model and its dimensionality used to sit here as two badges,
              which read as "this is what Dexicon embeds with" — true of nothing, since
              every set pins its own. It is also already on screen at the one moment it
              applies, in the corpus form. What belongs in a health panel is the inverse:
              a set whose model the provider no longer has. That set still says `ready`
              and its vectors are still in Qdrant, but its queries cannot be embedded.

              `missing`, not `health.missingModels`: the field is newer than the container
              a dev loop may be running against, and reading `.length` off the undefined it
              returns took the whole page down the moment the panel was opened. See the
              same note on a source's globs below. */}
          {missing.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {missing.map((m) => (
                <Notice key={`${m.provider}/${m.model}`} tone="danger" className="text-xs">
                  <strong className="mono">{m.model}</strong> is gone from{' '}
                  <span className="mono">{m.provider}</span>, and{' '}
                  {m.sets.length === 1 ? 'a chunk set needs it' : `${m.sets.length} chunk sets need it`}:{' '}
                  <span className="mono">{m.sets.join(', ')}</span>. Searches of{' '}
                  {m.sets.length === 1 ? 'it' : 'them'} use keywords only until the model is
                  pulled again.
                </Notice>
              ))}
            </div>
          )}
          {/* A set that still answers, from two models. Nothing fails, which is why it needs saying:
              the model pulled under a name is not the one that embedded the set's files, so the
              files indexed since rank against the rest by a measure that means nothing. The fix is
              per set, the same as for a missing model. */}
          {changed.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {changed.map((c) => (
                <Notice key={c.set} tone="warn" className="text-xs">
                  <strong className="mono">{c.set}</strong> was built with an earlier version of{' '}
                  <span className="mono">{c.model}</span>. The current version returns different embeddings
                  (similarity {c.similarity.toFixed(3)}; 1 means identical). Files indexed since the change use
                  the current version, so results from this set may be less accurate. To fix this, run a full
                  reindex of its corpus.
                </Notice>
              ))}
            </div>
          )}
          {/* A set whose files were embedded under another document framing than its model's profile
              gives now. Saving a new or changed profile rebuilds the sets on it, so what reaches here is a framing that
              changed without a rebuild: a release adding a built-in entry. Queries use the current
              framing, and the stored vectors keep the old one. */}
          {reframed.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {reframed.map((c) => (
                <Notice key={c.set} tone="warn" className="text-xs">
                  <strong className="mono">{c.set}</strong> was last fully embedded with the document framing{' '}
                  <span className="mono">{c.recorded}</span> (the text added around each chunk before it is
                  embedded). The framing of <span className="mono">{c.model}</span> is now{' '}
                  <span className="mono">{c.current}</span>. Results from this set may
                  be less accurate until you run a full reindex of its corpus.
                </Notice>
              ))}
            </div>
          )}
          {health.ollama.error && (
            <p className="mt-2 mx-0 mb-0 text-[var(--danger-text)]">{health.ollama.error}</p>
          )}
          {!health.ollama.reachable && (
            <p className="dim mt-2 mx-0 mb-0">
              While the default model is unavailable, hybrid and semantic searches of its chunk sets use keywords
              only. Files that cannot be embedded are marked as failed, and the next refresh tries them again.
            </p>
          )}
          <p className="mt-3 mx-0 mb-0">
            <Link className="underline underline-offset-2" to={toPath({ view: 'dependencies' })} onClick={() => setOpen(false)}>Open Dependencies</Link>
          </p>
        </div>
      )}
    </div>
  );
}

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
 * Whether a file's NAME is a title rather than a path.
 *
 * By extension, because this decides how to set the name itself and the name is all there
 * is at that point. "A Made-Up Manual of Imaginary Machines - For Readers Who Have Not Yet
 * Invented Anything, 3rd Edition.epub" is a sentence; in 12px monospace with
 * break-all it wrapped as "3rd Editio / n.epub".
 */
const DOCUMENT_EXTENSIONS = /\.(pdf|epub|docx?|pptx?|md|markdown|txt|rtf)$/i;

function isDocumentName(path: string): boolean {
  return DOCUMENT_EXTENSIONS.test(path) && !path.includes('/');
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

/** What a corpus state means, for the two that need someone to act. */
const STATE_REASON: Record<string, string> = {
  unavailable: 'The last run could not index every source.',
  degraded: 'The last run did not index everything.',
};

/** The phase of a running job, in words. A finished job reports its state here instead, which is shown as it is. */
const PHASE_LABEL: Record<string, string> = {
  discover: 'Finding files',
  extract: 'Reading',
  embed: 'Embedding',
  upsert: 'Saving',
  reconcile: 'Finishing',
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
                        onClick={() => setViewing({
                          // The corpus by id, because a kept result outlives a rename. The set is in the name only:
                          // a hit from `docs:fine` opens that set's copy of the file.
                          corpus: h.corpusId + (h.corpusName?.match(/:.*$/)?.[0] ?? ''),
                          path: h.filePath,
                          line: h.startLine,
                          through: h.endLine,
                        })}
                      >
                        <FileText />
                        Open
                      </Button>
                    )}
                  </header>
                  {h.symbols && h.symbols.length > 0 && (
                    <ul aria-label="Symbols" className="mb-2 flex flex-wrap gap-1.5">
                      {h.symbols.map((symbol, n) => (
                        <li key={`${n}-${symbol}`}><Badge className="mono">{symbol}</Badge></li>
                      ))}
                    </ul>
                  )}
                  <Snippet content={h.content} language={h.language} query={result.query} />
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

// ── Corpora ─────────────────────────────────────────────────────────────────

/** The corpus states, in the order the State filter lists them, as the API sends them. */
export function CorporaView({
  corpora,
  listed = true,
  live,
  onRefresh,
  onOpen,
  filter,
  onFilter,
  sort,
  onSort,
}: {
  corpora: Corpus[];
  /** Whether the list has loaded. Until it has, an empty list says nothing about the corpora there are. */
  listed?: boolean;
  live: Record<string, Progress>;
  onRefresh: () => Promise<void>;
  onOpen: (name: string) => void;
  filter: CorporaFilter;
  onFilter: (next: CorporaFilter) => void;
  sort: CorporaSort;
  onSort: (next: CorporaSort) => void;
}) {
  const [creating, setCreating] = useState(false);
  const filterText = useRef<HTMLInputElement>(null);
  const { text, states } = filter;
  const byText = text.trim() !== '';
  const shown = corporaListed(corpora, filter, sort);
  const noMatch = byText && states.length > 0
    ? 'No corpus in the states you chose has that text in its name, description or source folders.'
    : byText ? 'No corpus has that text in its name, description or source folders.' : 'No corpus is in the states you chose.';

  return (
    <div className="grid gap-4">
      <div className="flex justify-between items-center">
        <h1 className="m-0 text-lg">Corpora</h1>
        <Button variant="primary" onClick={() => setCreating(true)}><Plus />New corpus</Button>
      </div>

      {corpora.length > 0 && (
        <div className="flex flex-wrap items-center gap-2">
          <Input
            ref={filterText}
            className="w-64"
            type="search"
            aria-label="Name, description or source folder contains"
            placeholder="Name, description or source"
            value={text}
            onChange={(e) => onFilter({ ...filter, text: e.target.value })}
          />
          <MultiSelect
            className="min-w-36"
            aria-label="State"
            noneLabel="Any state"
            summary={(n) => `${n} states`}
            options={CORPUS_STATES}
            labelOf={(s) => s[0].toUpperCase() + s.slice(1)}
            value={states}
            onToggle={(s, on) => onFilter({ ...filter, states: CORPUS_STATES.filter((x) => (x === s ? on : states.includes(x))) })}
            onClear={() => onFilter({ ...filter, states: [] })}
          />
          <span className="flex items-center gap-2">
            <span aria-hidden className="dim text-xs whitespace-nowrap">Sort by</span>
            <Select
              className="w-fit min-w-36"
              aria-label="Sort by"
              value={sort}
              onValueChange={(next) => onSort(next as CorporaSort)}
            >
              {Object.entries(CORPORA_SORTS).map(([value, label]) => <SelectItem key={value} value={value}>{label}</SelectItem>)}
            </Select>
          </span>
          {/* Always mounted: a live region inserted with its first content is often not announced. */}
          <span className="dim text-xs" aria-live="polite">
            {byText || states.length > 0 ? `${shown.length} of ${count(corpora.length, 'corpus', 'corpora')}` : ''}
          </span>
        </div>
      )}

      {!listed ? (
        <Empty title="The corpus list did not load" action={<Button onClick={() => void onRefresh()}><RefreshCw />Try again</Button>} />
      ) : corpora.length === 0 ? (
        <Empty
          title="No corpora yet"
          hint="A corpus is a named body of content: a repository, a folder of docs, a PDF library."
          action={<Button variant="primary" onClick={() => setCreating(true)}><Plus />Create the first one</Button>}
        />
      ) : shown.length === 0 ? (
        <Empty
          title="No corpus matches"
          hint={noMatch}
          // The button goes with this message, so the focus moves to the filter it cleared.
          action={<Button onClick={() => { onFilter(NO_CORPORA_FILTER); filterText.current?.focus(); }}>Clear the filters</Button>}
        />
      ) : (
        <div className="grid gap-3">
          {shown.map(({ corpus: c, folders }) => {
            const job = live[c.id];
            const running = isRunning(job);
            return (
              <CardButton key={c.id} onClick={() => onOpen(c.name)}>
                <div className="flex gap-2 items-center flex-wrap">
                  <strong>{c.name}</strong>
                  <Badge tone={stateTone(c.state)}>{c.state}</Badge>
                  <span className="flex-1" />
                  <span className="dim text-xs" title={localTime(c.lastIndexedUtc)}>{c.lastIndexedUtc ? `indexed ${relativeTime(c.lastIndexedUtc)}` : 'not indexed yet'}</span>
                </div>

                {c.description && <p className="dim mt-1.5 mx-0 mb-0 text-sm">{c.description}</p>}
                {/* Nothing else on the card holds the text that was typed. */}
                {folders.length > 0 && (
                  <p className="mt-1.5 mx-0 mb-0 text-xs wrap-anywhere">
                    Source folder: {folders[0]}{folders.length > 1 && ` and ${folders.length - 1} more`}
                  </p>
                )}

                <div className="dim mt-2 text-xs flex gap-3.5 flex-wrap">
                  <span>{c.fileCount.toLocaleString()} {unitFor(c.sources, c.fileCount)}</span>
                  <span>{count(c.chunkCount, 'chunk')}</span>
                  {/* Discovered by a sweep and not yet indexed. Separate from the file count,
                      which is what is searchable: a corpus added while another indexes used to
                      read as empty until its turn came round. */}
                  {c.pendingCount > 0 && (
                    <span title="found in the source folders, not indexed yet">
                      {c.pendingCount.toLocaleString()} awaiting indexing
                    </span>
                  )}
                  {c.skippedCount > 0 && <span>{c.skippedCount.toLocaleString()} skipped</span>}
                  {c.failedCount > 0 && <span className="text-[var(--danger-text)]">{c.failedCount.toLocaleString()} failed</span>}
                  {/* The default set is what this corpus answers to unqualified. */}
                  <span className="mono">
                    {c.chunkSets.find((s) => s.isDefault)?.embeddingModel ?? c.chunkSets[0]?.embeddingModel ?? '—'}
                  </span>
                  {c.chunkSets.length > 1 && <span>{c.chunkSets.length} chunk sets</span>}
                </div>

                {running && <ProgressBar job={job} sources={c.sources} />}
              </CardButton>
            );
          })}
        </div>
      )}

      {/* The filters are cleared, or they could hide the corpus just made. */}
      {creating && (
        <CreateCorpusModal
          onClose={() => setCreating(false)}
          onCreated={async () => { setCreating(false); onFilter(NO_CORPORA_FILTER); await onRefresh(); }}
        />
      )}
    </div>
  );
}

/**
 * @param sources The corpus's sources, so the caption counts what the job is counting.
 * A history job reading "0/201 files" beside a corpus that says "201 commits" is two
 * numbers about the same work disagreeing on what the work is.
 */
function ProgressBar({ job, sources }: {
  job: Progress;
  sources?: Corpus['sources'];
}) {
  const processed = job.filesDone + job.filesSkipped + job.filesFailed;
  const pct = job.filesTotal > 0 ? Math.min(100, (processed / job.filesTotal) * 100) : 0;
  const unit = unitFor(sources, job.filesTotal);
  // A finished run that re-indexed nothing. "37/37 documents · 0 chunks" read as 37
  // documents done. It says what the counters prove and no more: no file was indexed, not
  // that the index is unchanged, since a file newly excluded is counted as skipped after its
  // vectors are deleted, and one that vanished is removed without counting at all.
  // Succeeded only: a run that failed outright can have read nothing and failed no file.
  const noneIndexed = String(job.phase).toLowerCase() === 'succeeded'
    && job.filesDone === 0 && job.filesFailed === 0 && job.chunksWritten === 0;
  const phase = PHASE_LABEL[String(job.phase).toLowerCase()] ?? job.phase;
  const caption = noneIndexed
    ? `${phase} · no ${unit} re-indexed, ${job.filesTotal.toLocaleString()} checked (counted once per chunk set)`
    : `${phase} · ${processed.toLocaleString()}/${job.filesTotal.toLocaleString()}` +
      ` ${unit} · ${count(job.chunksWritten, 'chunk')}`;

  return (
    <div className="mt-2.5">
      {/* A bare pair of divs is a picture of a progress bar, not a progress bar: nothing
          announced it, so the only indication that an index was running was a coloured
          rectangle. The caption below carries the numbers, so it is the accessible name
          rather than a second thing to keep in step. */}
      <div
        role="progressbar"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.round(pct)}
        aria-valuetext={caption}
        className="h-[5px] overflow-hidden rounded-full bg-muted"
      >
        <div
          className="h-full bg-[var(--accent)] transition-[width] duration-300"
          // Live percentage: the one thing that cannot be a class without generating a
          // class per percent.
          style={{ width: `${pct}%` }}
        />
      </div>
      <div className="dim text-xs mt-1">
        {caption}
        {job.currentFile ? ` · ${job.currentFile}` : ''}
      </div>
    </div>
  );
}

/**
 * The longest description the two dialogs take. The same figure `configure_corpus` holds an agent to
 * (`ConfigureTools.DescriptionMax`); the admin API itself accepts longer.
 */
const DESCRIPTION_MAX = 500;

const DESCRIPTION_HINT =
  'An agent reads this to choose which corpus answers a question. Say what is in it and what it is good for.';

function CreateCorpusModal({ onClose, onCreated }: { onClose: () => void; onCreated: () => Promise<void> }) {
  const [name, setName] = useState('');
  const [error, setError] = useState<unknown>(null);
  const [description, setDescription] = useState('');
  const [path, setPath] = useState('');
  const [models, setModels] = useState<EmbeddingModelInfo[]>([]);
  const [model, setModel] = useState('');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    // The model belongs here, not only on the chunk set form. A corpus is born with a
    // set, and that set's model is the one thing about it that cannot be edited later,
    // because a different model is a different vector space. Leaving it out meant every
    // corpus made in this UI took the configured default, and changing it afterwards
    // meant building a second set and promoting it.
    api.listEmbeddingModels()
      .then((r) => {
        setModels(r.models);
        // The server's configured default, matched to what the provider actually lists
        // (`nomic-embed-text` there, `nomic-embed-text:latest` here).
        const configured = r.models.find((m) => sameModelName(m.name, r.configured));
        setModel(configured?.name ?? r.models[0]?.name ?? '');
      })
      .catch((e) => {
        // Said, rather than an empty picker that reads as a provider with no models. The
        // corpus can still be created, on the server's configured default.
        setModels([]);
        setError(e);
      });
  }, []);

  const chosen = models.find((m) => m.name === model);
  const measured = chosen?.measured ?? null;

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.createCorpus({
        name,
        description: description || undefined,
        workspacePath: path || undefined,
        embeddingModel: model || undefined,
        // Only when the model has been measured. Sending a guess would pin a size into
        // the one property of a chunk set nobody can edit afterwards.
        chunkSize: measured ? usableChunkTokens(measured.recommendedChunkTokens) : undefined,
        chunkOverlap: measured ? suggestedOverlap(usableChunkTokens(measured.recommendedChunkTokens)) : undefined,
      });
      await onCreated();
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  }

  return (
    <Modal title="New corpus" onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form onSubmit={submit}>
        <Field label="Name" hint="Agents pass this to search_index, so keep it short and memorable. No colons.">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="api-repo" autoFocus />
        </Field>
        <Field
          label="Description"
          hint={DESCRIPTION_HINT}
        >
          <Input
            maxLength={DESCRIPTION_MAX}
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            placeholder="Architecture and .NET books: design trade-offs, not API reference"
          />
        </Field>
        <Field
          label="Embedding model"
          hint={
            'You cannot change this after the corpus is created. To use another model later, add a chunk set. ' +
            (measured
              ? (measured.maxInputChars != null
                  ? `Measured input limit ${measured.maxInputChars.toLocaleString()} characters`
                  : 'Measured: no limit found up to the largest size tested') +
                `${measured.charsPerToken ? ` · ${measured.charsPerToken} chars/token` : ''}` +
                ` · chunks of ${usableChunkTokens(measured.recommendedChunkTokens).toLocaleString()} tokens`
              : 'Run Test limits under Settings, Embedding models, to measure a model.')
          }
        >
          {models.length > 0 ? (
            <Select value={model} onValueChange={setModel}>
              {models.map((m) => (
                <SelectItem key={m.name} value={m.name}>
                  {m.name} ({formatBytes(m.sizeBytes)})
                  {m.measured ? ` · ${usableChunkTokens(m.measured.recommendedChunkTokens).toLocaleString()} tokens` : ''}
                </SelectItem>
              ))}
            </Select>
          ) : (
            <Input value={model} onChange={(e) => setModel(e.target.value)} placeholder="embeddinggemma" />
          )}
        </Field>

        <Field
          label="Folder (optional)"
          hint="This folder becomes the corpus's first source and uses its default filters. You can add more folders, or a repository's commit history, on the corpus page."
        >
          {/* The root here means no source yet, which is what the request sends for it, so
              the picker is told nothing is chosen rather than that the root is. */}
          <WorkspacePicker value={path || null} onChange={setPath} emptyText="No folder chosen. You can add sources later, from the corpus page." disabled={busy} />
        </Field>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={!name.trim() || busy}>
            {busy ? <Spinner /> : null} Create
          </Button>
        </div>
      </form>
    </Modal>
  );
}

/**
 * Rows per page. What is fetched IS what is rendered: the two were different numbers
 * before, and neither was the one that actually truncated the list.
 */
const FilePageSize = 100;

const CHUNK_SETS_OPEN = 'dexicon.chunkSets.open';

export function CorpusDetail({
  name,
  live,
  onBack,
  onRenamed,
  onRefresh,
  onError,
  openFile,
  shownListing,
}: {
  name: string;
  /** The file open over the page, and what the file list is narrowed by, where the shell keeps them in the address. */
  openFile?: Held<OpenFile | null>;
  shownListing?: Held<FileListing>;
  live: Record<string, Progress>;
  /** The corpus has a new name, which is its address on this page. */
  onRenamed: (name: string) => void;
  onBack: () => void;
  onRefresh: () => Promise<void>;
  onError: (e: unknown) => void;
}) {
  const [corpus, setCorpus] = useState<Corpus | null>(null);
  // Null until the first answer, so a list on its way is not drawn as an empty one.
  const [files, setFiles] = useState<IndexedFile[] | null>(null);
  const [filesFailed, setFilesFailed] = useState(false);
  // What the query matched, which is what the paging arithmetic is over. Not the
  // corpus's file count: with a name filter those are different numbers.
  const [totalFiles, setTotalFiles] = useState(0);
  const [offset, setOffset] = useState(0);
  const [listing, setListing] = useHeld(shownListing, NO_LISTING);
  const { name: nameFilter, status: filter, sort } = listing;
  const setSort = (sort: string) => setListing({ ...listing, sort });
  const setFilter = (status: string) => setListing({ ...listing, status });
  const setNameFilter = (name: string) => setListing({ ...listing, name });

  // Debounced, because this now costs a round trip per change rather than a filter over
  // an array. 250ms is below the point a keystroke feels unacknowledged.
  const [nameQuery, setNameQuery] = useState(() => nameFilter.trim());
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [confirmFullReindex, setConfirmFullReindex] = useState(false);

  // Collapsed unless someone opened it last time, remembered per browser. The line it
  // collapses to already says which model search uses, which is what most visits want.
  const [chunkSetsOpen, setChunkSetsOpen] = useState(() => {
    try { return localStorage.getItem(CHUNK_SETS_OPEN) === '1'; } catch { return false; }
  });
  const chunkSets = useRef<HTMLDivElement>(null);
  const leavingForChunkSets = useRef(false);
  const showChunkSets = (open: boolean) => {
    setChunkSetsOpen(open);
    try { localStorage.setItem(CHUNK_SETS_OPEN, open ? '1' : '0'); } catch { /* blocked storage is fine */ }
  };
  const [removingSource, setRemovingSource] = useState<Corpus['sources'][number] | null>(null);
  // A null path is the form opened with nothing chosen; '' is the workspace root, which the
  // coverage notice passes for a gap there.
  const [addingSource, setAddingSource] = useState<{ path: string | null } | null>(null);
  const [viewing, setViewing] = useHeld<OpenFile | null>(openFile, null);
  const [gaps, setGaps] = useState<CoverageGap[]>([]);
  const [editingSource, setEditingSource] = useState<Corpus['sources'][number] | null>(null);
  const [editingDefaults, setEditingDefaults] = useState(false);
  const [editingDescription, setEditingDescription] = useState(false);
  const [renaming, setRenaming] = useState(false);

  // Which load is the latest. A filter, sort or page change starts a load while the last
  // may still be in flight, and an answer that arrives out of order must not overwrite the
  // newer one's rows, or clear them.
  const generation = useRef(0);

  // The id this page's name resolved to. Later reads ask by id: after a rename elsewhere the name in the address
  // may belong to another corpus, and the writes on this page use the id of whatever was last read.
  const held = useRef<string | null>(null);

  // A page that has been left says nothing more: a load still in flight must not put its error over the next one.
  useEffect(() => () => { generation.current += 1; }, []);

  const load = useCallback(async () => {
    // Each set when it answers. Once the page knows the corpus's id the reads run side by side; the first read
    // of a name asks for the corpus and then its files. The list is null until it answers, which is drawn as
    // loading: an empty one says "No files. Run a refresh to index this corpus."
    //
    // A reload keeps the rows it has until the next page answers, so a filter keystroke
    // does not blank the list. A listing that fails clears them: rows left from the last
    // good answer would read as the answer to this one.
    const mine = ++generation.current;
    const latest = () => generation.current === mine;

    setFilesFailed(false);
    // The first read is by name and the files follow by id, so both answer for one corpus.
    const known = held.current;
    const resolved = api.getCorpus(known ?? name).then((c) => {
      if (latest()) {
        held.current = c.id;
        setCorpus(c);
      }
      return c.id;
    });
    const corpusLoad = resolved.then(() => undefined);
    const idLoad = known ? Promise.resolve(known) : resolved;
    const filesLoad = idLoad.then((id) => api
      .listFiles(id, {
        status: filter || undefined,
        name: nameQuery || undefined,
        sort,
        limit: FilePageSize,
        offset,
      }))
      .then(
        (f) => {
          if (!latest()) return;
          setFiles(f.files);
          setTotalFiles(f.total);
          setFilesFailed(false);
        },
        (e: unknown) => {
          if (!latest()) return;
          setFiles(null);
          setTotalFiles(0);
          setFilesFailed(true);
          throw e;
        },
      );

    try {
      await Promise.all([corpusLoad, filesLoad]);
    } catch (e) {
      if (latest()) onError(e);
    }

    // Its own call, and a failure here does not reach onError: a coverage report that
    // cannot be fetched is a missing warning, not a broken page, and an older container
    // in the dev loop has no such endpoint at all. The page is worth more than the
    // notice.
    try {
      const gaps = (await api.coverage(await idLoad)).gaps ?? [];
      if (latest()) setGaps(gaps);
    } catch {
      if (latest()) setGaps([]);
    }
  }, [name, filter, nameQuery, sort, offset, onError]);

  useEffect(() => { void load(); }, [load]);

  // The typed value becomes the query after a pause. Every change that alters WHICH
  // rows match also returns to the first page: paging arithmetic over a different
  // result set lands somewhere arbitrary, and an empty page reads as no matches.
  //
  // The timer is only armed when the typed value differs from the one in force, so a
  // page the reader turned within the pause is not dragged back to the first. It used to
  // arm on mount and on any keystroke that left the query where it was, and 250ms later
  // reset the offset whether or not anything had changed: clicking Next in that window
  // put the reader back on page one, and the page did not say why.
  useEffect(() => {
    const next = nameFilter.trim();
    if (next === nameQuery) return;

    const t = setTimeout(() => {
      setNameQuery(next);
      setOffset(0);
    }, 250);
    return () => clearTimeout(t);
  }, [nameFilter, nameQuery]);

  useEffect(() => { setOffset(0); }, [filter, sort]);

  const job = corpus ? live[corpus.id] : undefined;

  // Both, because they answer at different speeds. The live job knows within a second of
  // a refresh starting; `corpus.state` survives a page load, when nothing is streaming
  // yet and the counts on screen are still a partial tally from a run already underway.
  const indexing = isRunning(job) || corpus?.state === 'indexing';

  // Reload when the run starts, unless the page already shows it, so the badges and Promote follow it. And reload
  // when the run ends, once. This waited for `phase` to go absent, and it never
  // does: the last event of a run carries the state name in that field, so the counts
  // sat at whatever they were before the run for as long as the page was open.
  //
  // Keyed on the job rather than fired on the condition, because the finished event then
  // STAYS in `live` — nothing clears it — and `load` changes identity whenever the
  // filter, the sort or the page does. Without the key, every one of those interactions
  // fetched the corpus twice for the rest of the session.
  const reloadedFor = useRef<string | null>(null);
  useEffect(() => {
    if (!job || job.phase === 'queued') return;
    const running = isRunning(job);
    const reached = `${job.jobId} ${running ? 'running' : 'ended'}`;
    if (reloadedFor.current === reached || (running && corpus?.state === 'indexing')) return;
    reloadedFor.current = reached;
    void load();
  }, [job, load, corpus?.state]);

  if (!corpus) return <Empty title="Loading…" />;

  // Every file the name filter searches. The list joins each file of the corpus's sources to the set's state, so
  // it includes files with no state yet; a source's `fileCount` counts those same files. `corpus.fileCount` is the
  // indexed ones only, and the "searched all" hint said 6 for a corpus of 13 whose other 7 had no text.
  const filesInCorpus = corpus.sources.reduce((n, s) => n + (s.fileCount ?? 0), 0);

  const problems = (files ?? []).filter((f) => f.status !== 'indexed');

  // The server decided both which rows match and their order, so this is the page and
  // nothing filters or slices it again. Doing either here is what limited a search to
  // the rows that happened to have been fetched.
  const shown = files ?? [];

  const pageFrom = totalFiles === 0 ? 0 : offset + 1;
  const pageTo = offset + shown.length;
  const morePages = pageTo < totalFiles;
  const settling = nameFilter.trim() !== nameQuery;

  return (
    <div className="grid gap-4">
      <div className="flex gap-2.5 items-center flex-wrap">
        <Button onClick={onBack}><ArrowLeft />Corpora</Button>
        <h1 className="m-0 text-lg">{corpus.name}</h1>
        <Button variant="ghost" className="px-2 py-0.5 text-xs" aria-label="Rename corpus" onClick={() => setRenaming(true)}>
          Rename
        </Button>
        <Badge tone={stateTone(corpus.state)}>{corpus.state}</Badge>
        <span className="flex-1" />
        <Button title="Index new and changed files, and remove deleted ones" onClick={async () => { try { await api.reindex(corpus.id); } catch (e) { onError(e); } }}><RefreshCw />Refresh</Button>
        {/* Asks first. Refresh is cheap and idempotent; this one re-embeds a corpus that
            may have taken hours, and it sat one click away from it with nothing between. */}
        <Button onClick={() => { leavingForChunkSets.current = false; setConfirmFullReindex(true); }}><RotateCcw />Full reindex</Button>
        <Button variant="danger" onClick={() => setConfirmDelete(true)}><Trash2 />Delete</Button>
      </div>

      {job?.phase && <div className="card p-3.5"><ProgressBar job={job} sources={corpus.sources} /></div>}

      {STATE_REASON[corpus.state.toLowerCase()] && (
        <Notice tone="warn">{STATE_REASON[corpus.state.toLowerCase()]} See the job under Activity, and any failed files below.</Notice>
      )}

      <CoverageNotice
        gaps={gaps}
        canAddSource
        onAddSource={(path) => setAddingSource({ path })}
      />

      <div className="card p-3.5 grid gap-2 text-sm">
        <Row label="Description">
          <span className="flex flex-wrap items-baseline gap-2">
            <span className={cn('min-w-0 [overflow-wrap:anywhere]', !corpus.description && 'dim')}>
              {corpus.description || 'None. Agents read the description to decide which corpus to search.'}
            </span>
            <Button
              className="px-2 py-0.5 text-xs"
              aria-label="Edit description"
              onClick={() => setEditingDescription(true)}
            >
              Edit
            </Button>
          </span>
        </Row>
        <Row label="Sources">
          {corpus.sources.length === 0 ? (
            <span className="dim">None. Add a source, or upload documents.</span>
          ) : (
            // Columns from sm up, so the counts, the settings and the buttons line up down
            // the list: with thirteen sources each row's buttons sat wherever its text
            // ended. Below sm each row wraps on its own.
            //
            // The name column is fit-content(40%), not max-content: a deep path widened the
            // page to 1178 px in a 700 px window and left the settings column 0 px wide.
            // minmax(0, max-content) stopped the overflow and still took all the space.
            <span
              className={cn(
                'grid gap-x-3 gap-y-1.5 sm:items-baseline',
                corpus.sources.length > 1
                  ? 'sm:grid-cols-[fit-content(40%)_max-content_minmax(0,1fr)_max-content]'
                  : 'sm:grid-cols-[fit-content(40%)_minmax(0,1fr)_max-content]',
              )}
            >
              {corpus.sources.map((s) => (
                <span key={s.id} className="flex flex-wrap items-baseline gap-2 sm:contents">
                  <span className="mono min-w-0 [overflow-wrap:anywhere]">{sourceName(s)}</span>
                  {/* What this source is actually doing. The filters were settable and
                      invisible, which is the worst of both.

                      `?.` is not paranoia about a field the contract marks required. The
                      dev loop is a supported workflow — Vite serving this UI against a
                      container built earlier — so the UI can genuinely be ahead of the
                      API, and it was: the first run of this screen against an older
                      server blanked the page on `undefined.length`. In the image they
                      always ship together; here they do not. */}
                  {/* What it brought in. A corpus with one source does not need this:
                      the corpus total IS the source total — but a corpus with ten does:
                      a folder contributing nothing is what a mistyped path, an over-eager
                      exclude glob and an index that stopped early all look like, and it
                      is invisible in a corpus-level count.

                      While the walk is running the count is a partial tally, so it must
                      not be read as a finding. A source added a moment ago sat at "no
                      files" in the warning colour, next to a corpus badge reading
                      "indexing", and there was no way to tell that from a mistyped path.
                      It says what it is instead, and stops claiming anything until the
                      run that would justify the claim has finished. */}
                  {corpus.sources.length > 1 && (
                    indexing ? (
                      <span className="dim text-xs">
                        {s.fileCount
                          ? `${s.fileCount.toLocaleString()} ${unitOf(s, s.fileCount)} so far`
                          : 'counting…'}
                      </span>
                    ) : (
                      <span className={s.fileCount ? 'dim text-xs' : 'text-xs text-[var(--warn-text)]'}>
                        {s.fileCount
                          ? `${s.fileCount.toLocaleString()} ${unitOf(s, s.fileCount)}`
                          : `no ${unitOf(s, 0)}`}
                      </span>
                    )
                  )}
                  {/* A history source ignores the size cap and .gitignore, and what it
                      counts is commits. Rendering the file settings against one said it
                      obeyed three things it does not read, and called its commits files. */}
                  {s.kind === 'githistory' ? (
                    <span className="dim min-w-0 text-xs [overflow-wrap:anywhere]">
                      <bdi className="mono">{refLabel(s.git?.ref ?? 'HEAD')}</bdi>
                      {(s.git?.ref ?? 'HEAD') === 'HEAD' && s.tracking?.branch && ` (${refLabel(s.tracking.branch)})`}
                      {/* How current the ref was at the last pass. Behind is the stall that
                          went unseen for three days, so it is said in the warning colour; a
                          branch that is merely ahead is local work and says nothing. */}
                      {s.tracking?.upstream && isStale(s.tracking.upstream) && (
                        <span className="text-[var(--warn-text)]"
                          title={s.tracking.lastFetchUtc ? localTime(s.tracking.lastFetchUtc) : undefined}>
                          {' · '}{distance(s.tracking.upstream)}
                          {s.tracking.lastFetchUtc && ` as of the fetch ${relativeTime(s.tracking.lastFetchUtc)}`}
                        </span>
                      )}
                      {s.tracking && !s.tracking.branch && s.tracking.lastFetchUtc && (
                        <span title={localTime(s.tracking.lastFetchUtc)}>{` · fetched ${relativeTime(s.tracking.lastFetchUtc)}`}</span>
                      )}
                      {' · '}{historyContent(s.git)}
                      {s.git?.includeStashes ? ' · with stashes' : ''}
                      {s.includeGlobs?.length ? ` · only ${s.includeGlobs.join(', ')}` : ''}
                      {/* Where the ref had got to when it was last read. The ref names what
                          to follow and says nothing about whether it moves: a source over a
                          local branch nobody pulled indexed the same commits for three days
                          with nothing here to say so. Age rather than a date, because age
                          is what makes a stuck one stand out.

                          The full sha and the exact time are in the title for a pointer and
                          in one sentence for a screen reader, which a title does not reliably
                          reach; the short form is hidden from it so it is not read twice. */}
                      {s.newestCommit && (
                        <span title={`${s.newestCommit.sha}\n${localTime(s.newestCommit.authoredUtc)}`}>
                          <span aria-hidden="true">
                            {' · newest '}
                            <span className="mono">{s.newestCommit.sha.slice(0, 7)}</span>
                            {', '}
                            <time dateTime={s.newestCommit.authoredUtc}>
                              {relativeTime(s.newestCommit.authoredUtc)}
                            </time>
                          </span>
                          <span className="sr-only">
                            {`, newest commit ${s.newestCommit.sha}, authored ${localTime(s.newestCommit.authoredUtc)}, ${relativeTime(s.newestCommit.authoredUtc)}`}
                          </span>
                        </span>
                      )}
                    </span>
                  ) : s.kind === 'upload' ? (
                    // Nothing is walked, so there is no .gitignore and no walk's size
                    // limit: the server caps each upload as it arrives. Its stored cap is
                    // int.MaxValue, which a row read out as "code and text ≤ 2.0 GB".
                    <span className="dim min-w-0 text-xs [overflow-wrap:anywhere]">attached on the Documents page</span>
                  ) : (
                    <span className="dim min-w-0 text-xs [overflow-wrap:anywhere]">
                      {s.useGitignore ? '.gitignore respected' : '.gitignore ignored'}
                      {/* Code and text only: PDFs and the other documents have the server's
                          own limit, so "≤ 64 MB" on a shelf of books said something false. */}
                      {' · '}code and text ≤ {formatBytes(s.maxFileBytes)}
                      {s.includeGlobs?.length ? ` · only ${s.includeGlobs.join(', ')}` : ''}
                      {s.excludeGlobs?.length ? ` · not ${s.excludeGlobs.join(', ')}` : ''}
                      {/* Which of those the source would keep if the corpus default moved.
                          Without it a reader reads every value as one they typed here, and
                          editing the corpus default looks like it did nothing. */}
                      {inheritsFromCorpus(s, corpus.defaults) && ' · some filters from the corpus'}
                    </span>
                  )}
                  {/* Adding a folder was one click; removing one meant deleting the whole
                      corpus and rebuilding it, losing its chunk sets, its history and every
                      other source with it. A path typed wrong is not worth that. */}
                  <span className="flex gap-0.5 self-center sm:justify-self-end">
                    {(s.kind === 'workspace' || s.kind === 'githistory') && (
                      <Button
                        variant="ghost"
                        size="icon-xs"
                        aria-label={`Edit source ${sourceName(s)}`}
                        title="Edit source"
                        onClick={() => setEditingSource(s)}
                      >
                        <SlidersHorizontal />
                      </Button>
                    )}
                    <Button
                      variant="ghost"
                      size="icon-xs"
                      aria-label={`Remove source ${sourceName(s)}`}
                      title="Remove source"
                      onClick={() => setRemovingSource(s)}
                    >
                      <Trash2 />
                    </Button>
                  </span>
                </span>
              ))}
            </span>
          )}
          {(
            <span className="mt-1.5 flex flex-wrap gap-2">
              <Button className="px-2 py-0.5 text-xs" onClick={() => setAddingSource({ path: null })}>
                <Plus />
                Add source
              </Button>
              {/* Set once here rather than repeated on every folder. Ten sources under one
                  parent used to carry ten copies of the same two globs. */}
              <Button className="px-2 py-0.5 text-xs" onClick={() => setEditingDefaults(true)}>
                <SlidersHorizontal />
                Default filters
              </Button>
            </span>
          )}
        </Row>
        <Row label="In searches">
          <span className="mono">{corpus.name}</span>
          <span className="dim">
            {' '}searches the default chunk set. For another set, use <span className="mono">{corpus.name}:</span> followed by the
            set's name.
          </span>
        </Row>
        <Row label="Contents">
          {corpus.fileCount.toLocaleString()} {unitFor(corpus.sources, corpus.fileCount)}
          {' · '}{count(corpus.chunkCount, 'chunk')}
          {corpus.skippedCount > 0 && ` · ${corpus.skippedCount} skipped`}
          {corpus.failedCount > 0 && ` · ${corpus.failedCount} failed`}
        </Row>
      </div>

      <div ref={chunkSets} className="card p-3.5 scroll-mt-4">
        <ChunkSetsPanel
          corpus={corpus}
          onChanged={async () => { await load(); await onRefresh(); }}
          open={chunkSetsOpen}
          onOpenChange={showChunkSets}
        />
      </div>

      <div>
        <div className="flex gap-2 mb-2.5 flex-wrap items-center">
          {/* One-of-N, like the search mode: a status filter is a lens on the same list,
              not five independent buttons. */}
          <Segmented
            label="File status"
            value={filter}
            onChange={setFilter}
            options={[
              { value: '', label: 'all' },
              { value: 'indexed', label: 'indexed' },
              { value: 'skipped', label: 'skipped' },
              { value: 'empty', label: fileStatusLabel('empty') },
              { value: 'failed', label: 'failed' },
            ]}
          />
          {/* Ninety-six books, alphabetical, each present twice as PDF and EPUB. Narrowing
              by status does not help when you know the title and want that one row. */}
          <Input
            type="search"
            value={nameFilter}
            onChange={(e) => setNameFilter(e.target.value)}
            placeholder="Filter by name…"
            aria-label={`Filter ${unitFor(corpus.sources, 0)} by name`}
            className="h-8 w-[220px] text-sm"
          />
          <Segmented
            label={`Sort ${unitFor(corpus.sources, 0)} by`}
            value={sort}
            onChange={setSort}
            options={[
              { value: 'path', label: 'name' },
              { value: 'size', label: 'size' },
              { value: 'chunks', label: 'chunks' },
              { value: 'status', label: 'status' },
            ]}
          />
          {problems.length > 0 && <span className="dim text-xs">{problems.length} on this page not indexed</span>}
        </div>

        {files === null ? (
          filesFailed
            ? <Empty title={`The ${unitFor(corpus.sources, 0)} could not be listed`} hint="The reason is shown above." />
            : <Empty title="Loading…" />
        ) : files.length === 0 && totalFiles === 0 && !nameQuery && !filter ? (
          <Empty
            title={`No ${unitFor(corpus.sources, 0)}`}
            hint={corpus.sources.length === 0
              ? 'This corpus has no sources. Add one above, or upload documents on the Documents page.'
              : 'Run a refresh to index this corpus.'}
          />
        ) : files.length === 0 && filter && !nameQuery ? (
          // A status tab on its own. That nothing has failed is the news, and "no file
          // matches that, clear the filter" read as a search that had gone wrong.
          <Empty title={filter === 'empty' ? `No ${unitFor(corpus.sources, 0)} without text` : `No ${filter} ${unitFor(corpus.sources, 0)}`} />
        ) : files.length === 0 ? (
          <Empty
            title={filter === 'empty'
              ? `No ${unitFor(corpus.sources, 1)} without text matches your filter`
              : `No ${filter ? `${filter} ` : ''}${unitFor(corpus.sources, 1)} matches your filter`}
            hint={`Searched all ${filesInCorpus.toLocaleString()} ${unitFor(corpus.sources, filesInCorpus)} in this corpus. Clear the filter to see them.`}
          />
        ) : (
          <div className="card overflow-hidden">
            {shown.map((f, i) => (
              <div
                key={f.id}
                className={cn(
                  'flex flex-wrap items-baseline gap-2.5 px-3 py-2 transition-colors hover:bg-muted',
                  i && 'border-t border-border',
                )}
              >
                {/* A path, not a title. Two sources of one corpus can hold the same file
                    name, so showing only the name is the screen telling you it knows
                    something it will not say. */}
                <button
                  type="button"
                  className={cn(
                    'min-w-[220px] flex-1 text-left underline-offset-2 hover:underline',
                    'focus-visible:ring-[3px] focus-visible:ring-ring/50 focus-visible:outline-none',
                    // break-all is right for a path, where any character is a fair place
                    // to wrap, and wrong for a title, where it breaks mid-word.
                    isDocumentName(f.relativePath) ? 'text-sm break-words' : 'mono text-xs break-all',
                  )}
                  onClick={() => setViewing({ corpus: name, path: f.relativePath })}
                >
                  {f.relativePath}
                </button>
                <Badge tone={stateTone(f.status)}>{fileStatusLabel(f.status)}</Badge>
                <span className="dim text-xs">{count(f.chunkCount, 'chunk')} · {formatBytes(f.sizeBytes)}</span>
                {/* This is where "why isn't my PDF searchable" gets answered. */}
                {f.statusDetail && <span className="dim text-xs w-[100%]">↳ {f.statusDetail}</span>}
              </div>
            ))}
          </div>
        )}

        {/* The list showed 100 of 190 and said nothing, and the guard against that could
            not fire: the API paged at 100, the list rendered at most 300 of what it held,
            and the notice wanted more than 300 FETCHED rows, which could not happen. The
            fix is not a better notice but a page you can leave — the server now decides
            which rows match and in what order, so every file is reachable. */}
        {totalFiles > 0 && (
          <div className="dim mt-2 flex items-center gap-2 text-xs">
            <span>
              {pageFrom.toLocaleString()}–{pageTo.toLocaleString()} of{' '}
              {totalFiles.toLocaleString()}
              {(nameQuery || filter) && ' matching'}
              {settling && ' · filtering…'}
            </span>
            <span className="flex-1" />
            <Button
              className="h-7 px-2"
              disabled={offset === 0}
              onClick={() => setOffset(Math.max(0, offset - FilePageSize))}
            >
              Previous
            </Button>
            <Button className="h-7 px-2" disabled={!morePages} onClick={() => setOffset(pageTo)}>
              Next
            </Button>
          </div>
        )}
      </div>



      {viewing && (
        <FileViewer
          corpus={corpus.id}
          path={viewing.path}
          aroundLine={viewing.line}
          throughLine={viewing.through}
          onClose={() => setViewing(null)}
        />
      )}

      {addingSource && (
        <AddSourceModal
          corpus={corpus}
          initialPath={addingSource.path}
          onClose={() => setAddingSource(null)}
          onAdded={async () => { setAddingSource(null); await onRefresh(); await load(); }}
        />
      )}

      {editingSource && (editingSource.kind === 'githistory' ? (
        <EditHistorySourceModal
          corpus={corpus}
          source={editingSource}
          onClose={() => setEditingSource(null)}
          onSaved={async () => { setEditingSource(null); await load(); }}
        />
      ) : (
        <EditSourceModal
          corpus={corpus}
          source={editingSource}
          onClose={() => setEditingSource(null)}
          onSaved={async () => { setEditingSource(null); await load(); }}
        />
      ))}

      {renaming && (
        <RenameModal
          key={corpus.id}
          title={`Rename ${corpus.name}`}
          current={corpus.name}
          warning={'Its content, chunk sets and key access stay as they are. Agents\' instructions, hook settings, '
            + 'saved commands and earlier configuration exports that use the old name will no longer find it. '
            + 'If you later give the old name to another corpus, they will use that corpus.'}
          save={(to) => api.renameCorpus(corpus.id, to)}
          onClose={() => setRenaming(false)}
          onSaved={async (to) => {
            setRenaming(false);
            onRenamed(to);
            await onRefresh();
          }}
        />
      )}

      {editingDescription && (
        <DescriptionModal
          key={corpus.id}
          corpus={corpus}
          onClose={() => setEditingDescription(false)}
          onSaved={async () => { setEditingDescription(false); await load(); await onRefresh(); }}
        />
      )}

      {editingDefaults && (
        <CorpusDefaultsModal
          key={corpus.id}
          corpus={corpus}
          onClose={() => setEditingDefaults(false)}
          onSaved={async () => { setEditingDefaults(false); await load(); }}
        />
      )}

      {removingSource && (
        <RemoveSourceModal
          corpus={corpus}
          source={removingSource}
          onClose={() => setRemovingSource(null)}
          onRemoved={async () => { setRemovingSource(null); await load(); }}
        />
      )}

      {confirmDelete && (
        <DeleteCorpusModal
          corpus={corpus}
          onClose={() => setConfirmDelete(false)}
          onDeleted={async () => { setConfirmDelete(false); await onRefresh(); onBack(); }}
        />
      )}

      {confirmFullReindex && (
        <FullReindexModal
          corpus={corpus}
          onClose={() => setConfirmFullReindex(false)}
          onShowChunkSets={() => {
            leavingForChunkSets.current = true;
            setConfirmFullReindex(false);
            showChunkSets(true);
            requestAnimationFrame(() => chunkSets.current?.scrollIntoView?.({ behavior: 'smooth', block: 'start' }));
          }}
          // Focus follows the page there, rather than returning to Full reindex while the
          // view has moved to the chunk sets.
          finalFocus={() =>
            leavingForChunkSets.current
              ? chunkSets.current?.querySelector<HTMLElement>('button[aria-expanded]') ?? null
              : null}
        />
      )}
    </div>
  );
}

/**
 * Files the corpus is not indexing and has no row for.
 *
 * A file outside every source root is not skipped and not failed: it is absent. It appears
 * in no count on this page, and a search for it returns other documents, which reads like a
 * ranking result. Nothing on the screen said the corpus had a hole in it.
 *
 * Reported only where two or more of the corpus's sources share a parent directory, so the
 * ordinary case stays silent — a corpus that indexes one folder is not missing everything
 * beside it. The server decides that; this draws what it returns.
 *
 * `warn`, not `danger`: nothing is broken, and a file may be sitting there deliberately.
 * The button carries the path so the fix does not depend on the reader retyping it.
 */
function CoverageNotice({
  gaps,
  canAddSource,
  onAddSource,
}: {
  gaps: CoverageGap[];
  canAddSource: boolean;
  onAddSource: (path: string) => void;
}) {
  if (gaps.length === 0) return null;

  return (
    <>
      {gaps.map((gap) => {
        // The empty string is the workspace root, and "files in  are not indexed" is how
        // that reads if it is passed through.
        const where = gap.directory === '' ? 'the workspace root' : gap.directory;
        const files = gap.files ?? [];

        return (
          <Notice key={gap.directory} tone="warn">
            <p className="m-0">
              <strong>{files.length.toLocaleString()}</strong>{' '}
              {files.length === 1 ? 'file' : 'files'} in <span className="mono">{where}</span>{' '}
              {files.length === 1 ? 'is' : 'are'} not in any source, although its subfolders
              are. Search cannot return {files.length === 1 ? 'it' : 'them'}.
            </p>

            {/* Five, then a count. The whole list belongs behind the Files tab; what this
                has to do is make the gap concrete enough to recognise. */}
            <ul className="mt-1.5 mb-0 grid gap-0.5 pl-4 text-xs">
              {files.slice(0, 5).map((f) => (
                <li key={f} className="mono break-all">{f}</li>
              ))}
              {files.length > 5 && (
                <li className="dim">and {(files.length - 5).toLocaleString()} more</li>
              )}
            </ul>

            {canAddSource && (
              <Button
                className="mt-2.5 px-2 py-0.5 text-xs"
                onClick={() => onAddSource(gap.directory)}
              >
                <Plus />
                Add a source on {where}
              </Button>
            )}
          </Notice>
        );
      })}
    </>
  );
}

/**
 * Whether this source takes a filter the CORPUS actually sets.
 *
 * Not "inherits anything": almost every source inherits something, because a source with
 * no globs is inheriting the absence of them, and saying so on every row is noise that
 * teaches a reader to skip the line. It is only worth a word when a corpus-level value is
 * really reaching this source.
 */
function inheritsFromCorpus(
  s: Corpus['sources'][number],
  d: Corpus['defaults'],
): boolean {
  if (!d) return false;
  return (d.useGitignore != null && s.ownUseGitignore == null)
    || (d.maxFileBytes != null && s.ownMaxFileBytes == null)
    || (d.includeGlobs != null && s.ownIncludeGlobs == null)
    || (d.excludeGlobs != null && s.ownExcludeGlobs == null);
}

/**
 * One indexed file, read back.
 *
 * Deliberately NOT the file on disk. This is what was indexed, which is what search is
 * actually searching, which is what to examine when a result is surprising, and the
 * only thing available for an uploaded PDF, which has no file. Where the index is missing
 * lines, the text says so inline rather than closing the gap without notice.
 */
function FileViewer({
  corpus,
  path,
  aroundLine,
  throughLine,
  onClose,
}: {
  corpus: string;
  path: string;
  aroundLine?: number;
  /**
   * The last line of the hit, marked with the first. Only the first was marked, and a hit
   * is often forty lines, so the viewer showed where the passage began and not where it
   * ended.
   */
  throughLine?: number;
  onClose: () => void;
}) {
  const [file, setFile] = useState<IndexedFileText | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [more, setMore] = useState(false);
  const highlight = useRef<HTMLSpanElement>(null);

  useEffect(() => {
    let current = true;
    (async () => {
      try {
        let read = await api.fileText(corpus, path);
        // Opened at a hit past the first window, read on until its last line is in, as a
        // reader pressing Read on would. The response is a window of 400,000 characters,
        // so a hit late in a book was neither marked nor scrolled to.
        //
        // While more follows, `endLine` is not a whole line here: a window that ends on a
        // newline counts the next line, whose text is in the next window, and one that ends
        // mid-line holds only the start of it. So the last complete line is one before.
        const want = throughLine ?? aroundLine;
        while (current && want !== undefined && read.nextOffset != null && read.endLine <= want) {
          const next = await api.fileText(corpus, path, read.nextOffset);
          read = { ...next, startLine: read.startLine, text: read.text + next.text };
        }
        if (current) setFile(read);
      } catch (e) {
        if (current) setError(e);
      }
    })();
    return () => { current = false; };
  }, [corpus, path, aroundLine, throughLine]);

  /**
   * Read on from where the last window stopped.
   *
   * A book is bigger than one response, and the viewer used to stop at 400,000 characters,
   * show a "truncated" badge and offer nothing further, which for a 700-page book meant
   * the first chapter or two and no way to reach the rest.
   */
  async function readOn() {
    if (!file?.nextOffset) return;
    setMore(true);
    setError(null);
    try {
      const next = await api.fileText(corpus, path, file.nextOffset);
      setFile({ ...next, startLine: file.startLine, text: file.text + next.text });
    } catch (e) {
      setError(e);
    } finally {
      setMore(false);
    }
  }

  useEffect(() => {
    // Opened from a search hit, so land on the hit rather than at the top of a long file.
    highlight.current?.scrollIntoView({ block: 'center' });
  }, [file]);

  const lines = file?.text.split('\n') ?? [];

  return (
    <Modal title={path} onClose={onClose} width={980}>
      {/* A load that failed is what the viewer has to show, so it stays until the dialog
          closes: dismissing it would bring back "Reading…" with nothing being read. */}
      <ErrorBanner error={error} onDismiss={file ? () => setError(null) : undefined} />
      {!file ? (
        // A load that failed says so above, rather than reading for ever.
        error == null && <p className="flex items-center gap-2"><Spinner /> Reading…</p>
      ) : (
        <>
          <div className="mb-2.5 flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
            <span className="mono">{file.corpus}:{file.chunkSet}</span>
            <span>lines {file.startLine}–{file.endLine}</span>
            {/* A gap means the index really is missing those lines. Saying so is the
                difference between reading a file and reading a plausible one. */}
            {file.gaps > 0 && (
              <Badge tone="warn">
                {file.gaps} line range{file.gaps === 1 ? '' : 's'} not indexed (marked in the text)
              </Badge>
            )}
            {/* How much of the file is on screen. The old badge said "truncated" and
                stopped there, which states a problem and offers no way out of it. */}
            {(file.totalChars ?? 0) > file.text.length && (
              <span>
                {Math.round((100 * file.text.length) / (file.totalChars ?? 1))}% of{' '}
                {(file.totalChars ?? 0).toLocaleString()} characters
              </span>
            )}
            <span className="flex-1" />
            {file.nextOffset != null && (
              <Button size="xs" disabled={more} onClick={readOn}>
                {more ? 'Reading…' : 'Show more'}
              </Button>
            )}
            <CopyButton text={file.text} label="Copy text" />
          </div>

          {/* Present when another source of the corpus holds a file at this path. The text
              below is one of them, and the list shows both. */}
          {file.warning && <Notice tone="warn" className="mb-2.5 text-xs">{file.warning}</Notice>}

          <pre className="mono m-0 max-h-[62vh] overflow-auto rounded-md bg-muted p-3 text-xs whitespace-pre">
            {lines.map((line, i) => {
              const n = file.startLine + i;
              const isHit = aroundLine !== undefined && n >= aroundLine && n <= Math.max(aroundLine, throughLine ?? aroundLine);
              return (
                <span
                  key={i}
                  // The first line of the hit, which is where the reader lands.
                  ref={n === aroundLine ? highlight : undefined}
                  className={cn('block', isHit && 'rounded-sm bg-[var(--accent-soft)]')}
                >
                  <span className="mr-3 inline-block w-10 shrink-0 text-right text-muted-foreground select-none">
                    {n}
                  </span>
                  {line}
                </span>
              );
            })}
          </pre>
        </>
      )}
    </Modal>
  );
}

function DescriptionModal({ corpus, onClose, onSaved }: {
  corpus: Corpus;
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  // Taken once, when the dialog opens. The page reloads the corpus under an open dialog when a job ends, and
  // comparing with the newer value would send the older text back over it on a Save with nothing typed.
  const [stored] = useState(corpus.description ?? '');
  const [description, setDescription] = useState(stored);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  // Only a description stored through the API can be over the limit: the input stops typing at it.
  const tooLong = description !== stored && description.length > DESCRIPTION_MAX;

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    // Nothing typed, nothing sent: the input drops line breaks from a stored value, and saving what it
    // shows would rewrite a description nobody edited.
    if (description === stored) {
      onClose();
      return;
    }
    setBusy(true);
    setError(null);
    try {
      // An empty string clears it. A field left out would leave it as it is.
      await api.updateCorpus(corpus.id, { description });
      await onSaved();
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  }

  return (
    <Modal title={`Description of ${corpus.name}`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form onSubmit={submit}>
        <Field label="Description" hint={DESCRIPTION_HINT}>
          <Input
            maxLength={DESCRIPTION_MAX}
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            autoFocus
          />
        </Field>
        {tooLong && (
          <Notice tone="warn" className="text-xs">
            At most {DESCRIPTION_MAX} characters; this one is {description.length}.
          </Notice>
        )}
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose} disabled={busy}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy || tooLong}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

/** A new name for a corpus or a key. */
function RenameModal({ title, current, warning, save, onClose, onSaved }: {
  title: string;
  current: string;
  warning?: string;
  save: (to: string) => Promise<unknown>;
  onClose: () => void;
  onSaved: (to: string) => Promise<void>;
}) {
  // Taken once: the list or page behind the dialog can reload while it is open.
  const [stored] = useState(current);
  const [name, setName] = useState(current);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const to = name.trim();

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!to || to === stored) return;
    setBusy(true);
    setError(null);
    try {
      await save(to);
      await onSaved(to);
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  }

  return (
    <Modal title={title} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form onSubmit={submit}>
        <Field label="New name">
          <Input value={name} maxLength={200} onChange={(e) => setName(e.target.value)} autoFocus />
        </Field>
        {warning && <Notice tone="warn" className="text-xs">{warning}</Notice>}
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose} disabled={busy}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy || !to || to === stored}>
            {busy ? <Spinner /> : null} Rename
          </Button>
        </div>
      </form>
    </Modal>
  );
}

function Row({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <div className="flex gap-3">
      <span className="dim w-[96px] shrink-0">{label}</span>
      {/* min-w-0, or a flex item keeps its content's width and a long path widens the page. */}
      <span className="min-w-0 flex-1">{children}</span>
    </div>
  );
}

function RemoveSourceModal({ corpus, source, onClose, onRemoved }: {
  corpus: Corpus;
  source: Corpus['sources'][number];
  onClose: () => void;
  onRemoved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const where = sourceName(source);
  // An upload source holds documents, not files in a folder.
  const unit = (n: number) => source.kind === 'upload' ? (n === 1 ? 'document' : 'documents') : unitOf(source, n);

  return (
    <Modal title={`Remove ${where}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      {/* No typed confirmation, unlike deleting a corpus: a folder is recoverable by adding
          it back, and the cost of getting it wrong is a reindex rather than an index that no
          longer exists. Uploaded documents are not: they are deleted unless another corpus
          holds them, and uploading them again is the way back. Say what it costs and take one
          click. */}
      <p className="mt-0 text-sm">
        {source.fileCount
          ? `Its ${source.fileCount.toLocaleString()} ${unit(source.fileCount)} ${source.fileCount === 1 ? 'leaves' : 'leave'} the index immediately, in every chunk set of ${corpus.name}.`
          : `It has no indexed ${unit(0)}, so nothing leaves the index.`}
        {source.kind === 'upload'
          // Its files are the corpus's attachments of uploaded documents, not files in a folder.
          ? ' The uploaded documents are deleted unless another corpus uses them. If you upload one again, this source is created again.'
          : ' The folder on disk is not changed. If you add it again, all of it is indexed again.'}
      </p>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button
          variant="danger"
          disabled={busy}
          onClick={async () => {
            setBusy(true);
            setError(null);
            try { await api.removeSource(corpus.id, source.id); await onRemoved(); }
            catch (e) {
              // Gone already, removed by another request. The list is read again, which is what the
              // person wanted to see.
              if (e instanceof ApiError && e.status === 404) { await onRemoved(); return; }
              setError(e);
              setBusy(false);
            }
          }}
        >
          <Trash2 />
          {busy ? 'Removing…' : 'Remove source'}
        </Button>
      </div>
    </Modal>
  );
}

function DeleteCorpusModal({ corpus, onClose, onDeleted }: { corpus: Corpus; onClose: () => void; onDeleted: () => Promise<void> }) {
  const [error, setError] = useState<unknown>(null);
  const [typed, setTyped] = useState('');

  // Every set's, because deleting the corpus deletes all of them. `corpus.chunkCount` is
  // the default set's alone, so a corpus cut two ways under-stated what this destroys.
  const sets = corpus.chunkSets;
  const chunks = sets.reduce((n, s) => n + s.chunkCount, 0);

  return (
    <Modal title={`Delete ${corpus.name}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        This deletes {count(chunks, 'chunk')}
        {sets.length > 1 && ` across its ${sets.length} chunk sets`} from the vector store and removes the corpus from
        the catalogue. Files on disk are not changed. To get the corpus back, you would have to index everything again.
        {corpus.sources.some((s) => s.kind === 'upload')
          && ' Uploaded documents that no other corpus holds are deleted; upload them again to restore them.'}
      </p>
      {/* Typing the name, because this destroys an index that may have taken an hour. */}
      <Field label={`Type "${corpus.name}" to confirm`}>
        <Input className="font-mono" value={typed} onChange={(e) => setTyped(e.target.value)} autoFocus />
      </Field>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button variant="danger"
          disabled={typed !== corpus.name}
          onClick={async () => {
            setError(null);
            try { await api.deleteCorpus(corpus.id); await onDeleted(); } catch (e) { setError(e); }
          }}
        >
          <Trash2 />
          Delete permanently
        </Button>
      </div>
    </Modal>
  );
}

/**
 * Revoking a key, asked first. It was one click on a red button with no question, and
 * nothing on this screen can undo it: the agent holding the key is locked out on its next
 * call and needs a new key.
 */
function RevokeTokenModal({ token, onClose, onRevoked }: {
  token: TokenSummary;
  onClose: () => void;
  onRevoked: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return (
    <Modal title={`Revoke ${token.name}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        {token.lastUsedUtc
          ? <span title={localTime(token.lastUsedUtc)}>{`It was last used ${relativeTime(token.lastUsedUtc)}. `}</span>
          : 'It has never been used. '}
        Anything using this key is refused on its next call. A revoked key cannot be restored: create a
        new key for the agent.
      </p>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button
          variant="danger"
          disabled={busy}
          onClick={async () => {
            setBusy(true);
            setError(null);
            try { await api.revokeToken(token.id); await onRevoked(); }
            catch (e) { setError(e); setBusy(false); }
          }}
        >
          {busy ? 'Revoking…' : 'Revoke key'}
        </Button>
      </div>
    </Modal>
  );
}

/**
 * What a full reindex is about to do, before it does it.
 *
 * It sat one click from Refresh with nothing between them, and the two are not
 * comparable: Refresh embeds what moved, this embeds everything. On the largest corpus
 * here that is 177,536 chunks against a normal refresh's none.
 *
 * Nothing is lost by running it, so there is no name to type — this asks about cost, not
 * about damage. What it does carry is the two routes people actually want when they reach
 * for it, because neither is this button: a different model needs a new chunk set, and new
 * or changed files need Refresh.
 */
function FullReindexModal({
  corpus,
  onClose,
  onShowChunkSets,
  finalFocus,
}: {
  corpus: Corpus;
  onClose: () => void;
  /** Close this and open the chunk sets, which is where a model change is made. */
  onShowChunkSets: () => void;
  /** Where focus goes when this closes; see Modal. */
  finalFocus: () => HTMLElement | null;
}) {
  const [error, setError] = useState<unknown>(null);
  const [queueing, setQueueing] = useState(false);

  // Every set, because the job names no chunk set and the indexer then runs each of them.
  // A corpus cut two ways costs both, which is not visible anywhere else on this screen.
  //
  // Chunks sum honestly: a chunk belongs to exactly one set. Files do NOT —
  // `corpus.fileCount` is the DEFAULT set's, by design, because that is what an
  // unqualified search reaches, and a file indexed in two sets is one file. So the total
  // here is chunks, and files are named per set, where the number means something.
  //
  // It is what the catalogue holds NOW, not a plan. A pending row has no chunks yet, a
  // failed one keeps the count it last had, and a file that changed will produce a
  // different number this time. The API has no planned figure to ask for, so the wording
  // says what this is — "it holds N chunks today" — rather than promising the work.
  const sets = corpus.chunkSets;
  const chunks = sets.reduce((n, s) => n + s.chunkCount, 0);

  // Failures are per (set, file) too, so the same file can appear in both. Counted, not
  // called files, once there is more than one set to conflate.
  const failed = sets.reduce((n, s) => n + s.failedCount, 0);

  // A git-history corpus counts commits and a mixed one counts documents. The rest of
  // this screen already says so; a hardcoded "files" here would contradict the row above
  // it.
  const unit = unitFor(corpus.sources, failed);

  const run = async (full: boolean) => {
    setQueueing(true);
    setError(null);
    try {
      await api.reindex(corpus.id, full);
      onClose();
    } catch (e) {
      setError(e);
      setQueueing(false);
    }
  };

  return (
    <Modal title={`Full reindex of ${corpus.name}?`} onClose={onClose} width={560} finalFocus={finalFocus}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        Every {unitFor(corpus.sources, 1)} is read again, even if it has not changed, and embedded again if its text
        can be read, in{' '}
        {sets.length === 1 ? 'this corpus’s chunk set' : <>each of this corpus’s {sets.length} chunk sets</>}.
        The corpus holds <strong>{chunks.toLocaleString()}</strong> {chunks === 1 ? 'chunk' : 'chunks'} today.
        Embedding takes most of the time.
      </p>

      <p className="text-sm">
        A {unitFor(corpus.sources, 1)} that is now excluded, too large, empty, encrypted or corrupt is not embedded, and is
        removed from search.
      </p>

      <p className="text-sm">
        You can keep searching while this runs. Each {unitFor(corpus.sources, 1)} is missing from search while it is
        being replaced. If embedding fails or the job is interrupted at that point, it stays missing until it is
        indexed again.
      </p>

      {/* The settings it will apply. They are set per chunk set and nowhere near this
          button, so a reindex was run to pick up a change without any way to see, here,
          what the change was. */}
      <div className="card p-3 grid gap-1.5 text-xs">
        <div className="dim">The reindex uses the current settings of each chunk set:</div>
        {sets.map((s) => (
          <div key={s.id} className="flex flex-wrap items-baseline gap-2">
            <span className="mono font-semibold">{corpus.name}:{s.name}</span>
            {s.isDefault && <Badge tone="accent">default</Badge>}
            <span className="mono dim">{s.embeddingModel}</span>
            <span className="dim">
              {s.chunkSize} / {s.chunkOverlap} overlap · {s.fileCount.toLocaleString()}{' '}
              {unitFor(corpus.sources, s.fileCount)} · {count(s.chunkCount, 'chunk')}
            </span>
          </div>
        ))}
        <div className="dim">To change these settings, open Chunk sets. Saving a change there indexes that set again, so you do not need a full reindex as well.</div>
      </div>

      {failed > 0 && (
        <Notice tone="warn">
          {sets.length === 1 ? (
            <>{failed.toLocaleString()} {unit} failed last time.</>
          ) : (
            // Per (set, file), so one that failed in both sets is counted twice. Calling
            // that a count of documents would overstate how much is wrong.
            <>{failed.toLocaleString()} failures across {sets.length} chunk sets.
              A {unitFor(corpus.sources, 1)} that failed in several sets is counted once for each.</>
          )}{' '}
          A full reindex retries them. Refresh retries failures that may be temporary, such as embedding
          errors and timeouts, but not files that cannot be read (encrypted or corrupt).
        </Notice>
      )}

      <Notice tone="accent">
        <strong>To switch to another embedding model, add a chunk set.</strong> A full reindex keeps the
        current model. The new set is built alongside this one and replaces it as the default when you
        promote it.{' '}
        <button type="button" className="underline underline-offset-2" onClick={onShowChunkSets}>
          Open Chunk sets
        </button>
        .
      </Notice>

      <div className="mt-4 flex flex-wrap justify-end gap-2">
        <Button onClick={onClose} autoFocus>Cancel</Button>
        <Button disabled={queueing} onClick={() => void run(false)}>
          <RefreshCw />
          Refresh instead
        </Button>
        <Button variant="danger" disabled={queueing} onClick={() => void run(true)}>
          {queueing ? <Spinner /> : <RotateCcw />}
          Reindex everything
        </Button>
      </div>
    </Modal>
  );
}

// ── Jobs ────────────────────────────────────────────────────────────────────

/**
 * A scheduled refresh that found nothing to do.
 *
 * DEXICON__INDEXING__REFRESHMINUTES runs one per corpus per interval, and on an unchanged
 * tree every one of them indexes nothing. Ten identical "0 indexed, 30 skipped, 0 chunks"
 * cards is the list telling you at length that nothing happened, and the run that did
 * something is below the fold.
 */
function isNoOp(j: Job): boolean {
  // A run with a file it could not index is not grouped with the quiet ones. It is in the list only with
  // routine refreshes shown, since the server counts it as having indexed nothing.
  return j.state === 'succeeded' && j.filesDone === 0 && j.chunksWritten === 0 && j.filesFailed === 0;
}

/** Consecutive no-ops collapse into one entry; anything that did something stays its own. */
function groupRuns(jobs: Job[]): ({ kind: 'job'; job: Job } | { kind: 'quiet'; jobs: Job[] })[] {
  const out: ({ kind: 'job'; job: Job } | { kind: 'quiet'; jobs: Job[] })[] = [];

  for (const job of jobs) {
    if (!isNoOp(job)) {
      out.push({ kind: 'job', job });
      continue;
    }
    const last = out[out.length - 1];
    if (last?.kind === 'quiet') last.jobs.push(job);
    else out.push({ kind: 'quiet', jobs: [job] });
  }

  // One on its own is not a run, and a summary of it would be longer than the card.
  return out.map((e) => (e.kind === 'quiet' && e.jobs.length === 1 ? { kind: 'job' as const, job: e.jobs[0] } : e));
}

export function JobsView({ corpora, live, onError }: { corpora: Corpus[]; live: Record<string, Progress>; onError: (e: unknown) => void }) {
  const names = useMemo(() => Object.fromEntries(corpora.map((c) => [c.id, c.name])), [corpora]);
  /** The chunk set a job is limited to, or undefined for a job over every set of its corpus. */
  const setOf = (job: Job) =>
    corpora.find((c) => c.id === job.corpusId)?.chunkSets?.find((s) => s.id === job.chunkSetId)?.name;
  // The job's own corpus, so its caption counts what that corpus counts.
  const sourcesOf = useMemo(
    () => Object.fromEntries(corpora.map((c) => [c.id, c.sources])), [corpora]);

  // Routine refreshes are dropped IN THE QUERY, not collapsed after the fact. The client
  // can only collapse what it fetched, and at one job per corpus per REFRESHMINUTES a
  // page of thirty is about an hour: on this instance 48 of the last 200 jobs did real
  // work and not one of them was in the most recent thirty, so the view was a summary of
  // nothing over the top of everything that mattered.
  const [routine, setRoutine] = useState(false);

  // Fast only while there is something to watch. The progress stream already pushes a running job's counters, which
  // is what `live` holds, so the poll is there to notice a run starting or finishing.
  const busyLive = Object.values(live).some(isRunning);
  const jobsQuery = useQuery({
    ...getApiJobsOptions({ query: routine ? { limit: 200 } : { limit: 30, activity: true } }),
    refetchInterval: (query) =>
      busyLive || (query.state.data ?? []).some((j) => j.state === 'running' || j.state === 'queued') ? 4000 : 30000,
  });
  // The last list that answered stays on screen while the other mode's loads, and when a read fails.
  const [shown, setShown] = useState(jobsQuery.data);
  if (jobsQuery.data && jobsQuery.data !== shown) setShown(jobsQuery.data);
  // A failed first load ends the wait, with the error above, and it stays ended while this visit tries the load again.
  const failed = jobsQuery.errorUpdateCount > 0 && jobsQuery.isFetchedAfterMount;
  const jobs = jobsQuery.data ?? shown ?? (failed ? [] : null);
  useReportError(jobsQuery, onError);

  // The heading stays whichever way this goes: every other view keeps its title over an
  // empty state, and a screen that loses its name is a screen you cannot tell you are on.
  // The toggle sits with the heading on both branches, because the empty state is the
  // one place you most need to know that a filter is on: "no jobs yet" under a hidden
  // filter is the view lying about an empty database.
  const heading = (
    <div className="flex justify-between items-center gap-3">
      <h1 className="m-0 text-lg">Jobs</h1>
      {/* The shared checkbox, as on every other screen. This was the one native one, drawn
          by the browser in its own colours beside a themed page. */}
      <label className="dim flex items-center gap-1.5 text-xs">
        <Checkbox
          checked={routine}
          onCheckedChange={(v) => setRoutine(v === true)}
          aria-label="Show scheduled refreshes that found nothing to do"
        />
        Show routine refreshes
      </label>
    </div>
  );

  if (jobs === null) {
    return (
      <div className="grid gap-4">
        {heading}
        <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
      </div>
    );
  }

  if (jobs.length === 0) {
    return (
      <div className="grid gap-4">
        {heading}
        <Empty
          title={routine ? 'No jobs yet' : 'Nothing has happened yet'}
          hint={
            routine
              ? 'Indexing runs appear here, newest first.'
              : 'Runs that indexed something, failed, or are still going appear here. '
                + 'Tick "Show routine refreshes" for the scheduled ones that found nothing to do.'
          }
        />
      </div>
    );
  }

  // gap-4 like every other list page. This one sat on gap-3, which put its heading
  // closer to the first card than the same heading is on Corpora or Documents.
  return (
    <div className="grid gap-4">
      {heading}
      {groupRuns(jobs).map((entry) => {
        if (entry.kind === 'quiet') {
          const newest = entry.jobs[0];
          const oldest = entry.jobs[entry.jobs.length - 1];
          const corpora = [...new Set(entry.jobs.map((j) => names[j.corpusId] ?? j.corpusId))];
          return (
            <div key={`quiet-${newest.id}`} className="card flex flex-wrap items-center gap-2.5 px-3.5 py-2.5">
              <span className="dim text-sm">
                {entry.jobs.length} scheduled {entry.jobs.length === 1 ? 'refresh' : 'refreshes'} found
                nothing to do
              </span>
              <Badge>{corpora.join(', ')}</Badge>
              <span className="flex-1" />
              <span className="dim text-xs"
                title={`${localTime(oldest.queuedUtc)} to ${localTime(newest.finishedUtc ?? newest.queuedUtc)}`}>
                {relativeTime(oldest.queuedUtc)} to {relativeTime(newest.finishedUtc ?? newest.queuedUtc)}
              </span>
            </div>
          );
        }

        const j = entry.job;
        // The live event where it is about THIS job, the poll otherwise. Matched on
        // jobId: the event has no `id`, so comparing one was false on every event and
        // a running job's counters never moved until the next poll.
        const event = live[j.corpusId]?.jobId === j.id ? live[j.corpusId] : undefined;
        // A run that finished while the stream was down leaves a mid-run event behind, older than the poll.
        const stale = j.state !== 'queued' && j.state !== 'running' && isRunning(event);
        const merged = event && !stale ? event : progressOf(j);
        return (
          <div key={j.id} className="card p-3.5">
            <div className="flex gap-2 items-center flex-wrap">
              <strong>{names[j.corpusId] ?? j.corpusId}</strong>
              {/* From the POLL, not the event: an IndexProgress has no state. The
                   effect below re-runs the moment `busy` goes false, so a run that has
                   just finished is re-read at once rather than at the idle interval. */}
              <Badge tone={stateTone(j.state)}>{j.state}</Badge>
              <Badge>{j.kind}</Badge>
              {setOf(j) && <span className="dim text-xs">chunk set {setOf(j)}</span>}
              <span className="flex-1" />
              {/* The date and time on hover: "3h ago" is counted from when the page last drew, so an old tab
                  still says it hours later. */}
              <span className="dim text-xs" title={localTime(j.finishedUtc ?? j.startedUtc ?? j.queuedUtc)}>
                {j.finishedUtc
                  ? `finished ${relativeTime(j.finishedUtc)}`
                  : j.startedUtc
                    ? `started ${relativeTime(j.startedUtc)}`
                    // A job waiting behind a long one says how long it has waited. "queued"
                    // alone cannot distinguish a fresh enqueue from one stuck for an hour.
                    : `queued ${relativeTime(j.queuedUtc)}`}
              </span>
            </div>

            {isRunning(merged) && (
              <ProgressBar job={merged} sources={sourcesOf[j.corpusId]} />
            )}

            <JobCounts
              jobId={j.id}
              done={merged.filesDone}
              skipped={merged.filesSkipped}
              failed={merged.filesFailed}
              chunks={merged.chunksWritten}
              running={isRunning(merged)}
              corpus={names[j.corpusId]}
            />

            {merged.error && (
              <p
                className={cn(
                  'mt-2 mb-0 text-xs',
                  // A job that is alive but achieving nothing is not a failed one, and
                  // colouring it red says it is.
                  j.state === 'degraded' ? 'text-[var(--warn-text)]' : 'text-[var(--danger-text)]',
                )}
              >
                {merged.error}
              </p>
            )}
          </div>
        );
      })}
    </div>
  );
}

// ── Access ──────────────────────────────────────────────────────────────────

export function AccessView({ onError }: { onError: (e: unknown) => void }) {
  const queryClient = useQueryClient();
  const tokensQuery = useQuery(getApiTokensOptions());
  // Needed to render a mapping as names rather than ids, and to offer the ticks.
  const corporaQuery = useQuery(getApiCorporaOptions());
  const tokens = tokensQuery.data ?? NO_TOKENS;
  const corpora = corporaQuery.data ?? NO_CORPORA;
  // Both, so a key is not drawn with an id where its corpus's name is about to arrive. A failed first load ends the
  // wait too, with the error above.
  // The corpus list only supplies names, so a retry of one that failed leaves the keys on screen.
  const loaded = (tokensQuery.data !== undefined || tokensQuery.isError)
    && (corporaQuery.data !== undefined || corporaQuery.errorUpdateCount > 0);
  // The scope and corpus dialogs copy a key's values and save them whole, so they open only from a list that has
  // been read since this screen was opened and is not being read again.
  const current = tokensQuery.isFetchedAfterMount && !tokensQuery.isFetching && !tokensQuery.isError;
  // The corpus dialog's ticks come from the corpus list.
  const canMap = current && corporaQuery.data !== undefined;
  // A failed corpus list is reported by the shell's banner.
  useReportError(tokensQuery, onError);
  const [creating, setCreating] = useState(false);
  const [mapping, setMapping] = useState<TokenSummary | null>(null);
  const [scoping, setScoping] = useState<TokenSummary | null>(null);
  const [revoking, setRevoking] = useState<TokenSummary | null>(null);
  const [renamingKey, setRenamingKey] = useState<TokenSummary | null>(null);
  const [issued, setIssued] = useState<Awaited<ReturnType<typeof api.createToken>> | null>(null);

  const load = useCallback(async () => {
    await Promise.all([
      readAgain(queryClient, getApiTokensQueryKey()),
      readAgain(queryClient, getApiCorporaQueryKey()),
    ]);
  }, [queryClient]);

  const nameOf = useCallback(
    (id: string) => corpora.find((c) => c.id === id)?.name ?? id,
    [corpora],
  );

  const active = tokens.filter((t) => !t.revokedUtc);
  const revoked = tokens.filter((t) => t.revokedUtc);

  return (
    <div className="grid gap-5">
      <h1 className="m-0 text-lg">Access</h1>

      <section>
        <div className="flex justify-between items-center mb-3">
          <h2 className="mt-0 mx-0 mb-0 text-base">API keys</h2>
          <Button variant="primary" onClick={() => setCreating(true)}><Plus />New key</Button>
        </div>

        {!loaded ? (
          <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
        ) : tokens.length === 0 ? (
          <Empty title="No keys" hint="A key is how an agent authenticates. Create one per agent, then choose what it can reach." />
        ) : (
          <>
            {active.length === 0 ? (
              <p className="dim m-0 text-sm">No active keys.</p>
            ) : (
              // One card per key, as Corpora and Activity list their items.
              <ul className="m-0 grid list-none gap-3 p-0" aria-label="Keys">
                {active.map((t) => (
                  <li key={t.id} className="card p-3.5">
                    <KeyHeading token={t} />
                    <div className="flex flex-wrap items-end gap-x-4 gap-y-2">
                      <div className="min-w-0 flex-1 basis-72"><KeyFacts token={t} nameOf={nameOf} /></div>
                      {/* The same four in the same order on every card, at the same place: bottom right. */}
                      <div className="ml-auto flex flex-wrap justify-end gap-2">
                        <Button size="xs" aria-label={`Rename the key ${t.name}`} onClick={() => setRenamingKey(t)}>
                          Rename
                        </Button>
                        <Button size="xs" className={HELD} aria-label={`Edit scopes of ${t.name}`} aria-disabled={!current || undefined}
                          onClick={() => { if (current) setScoping(t); }}>
                          Edit scopes
                        </Button>
                        <Button size="xs" className={HELD} aria-label={`Edit corpora of ${t.name}`} aria-disabled={!canMap || undefined}
                          onClick={() => { if (canMap) setMapping(t); }}>
                          Edit corpora
                        </Button>
                        {/* Outlined here and solid in the dialog that confirms it. */}
                        <Button size="xs" className={REVOKE} aria-label={`Revoke ${t.name}`} onClick={() => setRevoking(t)}>
                          Revoke
                        </Button>
                      </div>
                    </div>
                  </li>
                ))}
              </ul>
            )}

            {/* Kept for the record, out of the way of the keys that work. */}
            {revoked.length > 0 && (
              <details className="mt-3">
                <summary className="dim min-h-[24px] cursor-pointer text-xs">Revoked keys ({revoked.length})</summary>
                <ul className="m-0 mt-2 grid list-none gap-3 p-0" aria-label="Revoked keys">
                  {revoked.map((t) => (
                    <li key={t.id} className="card p-3.5">
                      <KeyHeading token={t} />
                      <KeyFacts token={t} nameOf={nameOf} />
                    </li>
                  ))}
                </ul>
              </details>
            )}
          </>
        )}
        <p className="dim text-xs mt-2">
          A key's secret is shown only once, when the key is created. Only a hash of it is stored, so it cannot be
          recovered. Changes to a key apply on the agent's next call, but tools from an added scope appear only
          after the agent's client reconnects.
        </p>
      </section>

      {renamingKey && (
        <RenameModal
          title={`Rename the key ${renamingKey.name}`}
          current={renamingKey.name}
          save={(to) => api.renameToken(renamingKey.id, to)}
          onClose={() => setRenamingKey(null)}
          onSaved={async () => { setRenamingKey(null); await load(); }}
        />
      )}

      {revoking && (
        <RevokeTokenModal
          token={revoking}
          onClose={() => setRevoking(null)}
          onRevoked={async () => { setRevoking(null); await load(); }}
        />
      )}

      {scoping && (
        <ScopesModal
          token={scoping}
          onClose={() => setScoping(null)}
          onSaved={async () => { setScoping(null); await load(); }}
        />
      )}

      {mapping && (
        <CorpusMappingModal
          token={mapping}
          corpora={corpora}
          onClose={() => setMapping(null)}
          onSaved={async () => { setMapping(null); await load(); }}
        />
      )}

      {creating && (
        <CreateTokenModal
          corpora={corpora}
          onClose={() => setCreating(false)}
          onCreated={async (t) => { setCreating(false); setIssued(t); await load(); }}
        />
      )}

      {issued && (
        <Modal title="Key created" onClose={() => setIssued(null)} width={680}>
          <Notice tone="warn" className="mb-3.5">
            <strong>Copy it now.</strong> It is shown only once. Only a hash is stored, so it cannot be recovered.
          </Notice>
          <pre className="mono overflow-x-auto rounded-md bg-muted p-3 text-xs break-all whitespace-pre-wrap">
            {issued.secret}
          </pre>
          <div className="flex gap-2 mb-4">
            <CopyButton text={issued.secret} label="Copy key" />
          </div>

          {/* The step between "installed" and "working". */}
          <p className="text-xs font-semibold mt-0 mx-0 mb-1.5">Connect an agent</p>
          <pre className="mono overflow-x-auto rounded-md bg-muted p-3 text-xs break-all whitespace-pre-wrap">
            {issued.mcpAddCommand}
          </pre>
          <CopyButton text={issued.mcpAddCommand} label="Copy command" />
        </Modal>
      )}
    </div>
  );
}

/** A red outline, with `dark:` twins because the outline variant sets its own dark border and fill. */
const REVOKE = 'border-[color-mix(in_oklab,var(--danger)_45%,transparent)] text-[var(--danger-text)] '
  + 'hover:bg-[color-mix(in_oklab,var(--danger)_12%,transparent)] hover:text-[var(--danger-text)] '
  + 'dark:border-[color-mix(in_oklab,var(--danger)_45%,transparent)] dark:hover:bg-[color-mix(in_oklab,var(--danger)_18%,transparent)]';

/** A key's name, with when it was last used at the right. */
function KeyHeading({ token }: { token: TokenSummary }) {
  return (
    <div className="flex flex-wrap items-center gap-2">
      <strong className={cn(token.revokedUtc && 'dim')}>{token.name}</strong>
      {!token.revokedUtc && token.expiresUtc && new Date(token.expiresUtc) < new Date() && <Badge tone="warn">expired</Badge>}
      <span className="flex-1" />
      <span className="dim text-xs" title={localTime(token.lastUsedUtc)}>
        {token.lastUsedUtc ? `used ${relativeTime(token.lastUsedUtc)}` : 'never used'}
      </span>
    </div>
  );
}

/** What a key can do and which corpora it reaches, in two aligned rows. */
function KeyFacts({ token, nameOf }: { token: TokenSummary; nameOf: (id: string) => string }) {
  return (
    <dl className="m-0 mt-1.5 grid grid-cols-[4rem_minmax(0,1fr)] items-baseline gap-x-2 gap-y-1 text-xs">
      <dt className="dim">Scopes</dt>
      <dd className="m-0 flex min-h-[24px] flex-wrap items-center gap-1.5">
        {scopesOf(token).map((s) => <Badge key={s}>{s}</Badge>)}
      </dd>
      {/* A key reaches every corpus, some, or none. None is what a key is left with when the corpus it was
          restricted to is removed, so it is shown as a warning, not as the absence of a restriction. */}
      <dt className="dim">Reaches</dt>
      <dd className="m-0 flex min-h-[24px] flex-wrap items-center gap-1.5">
        {token.allCorpora
          ? <Badge>every corpus</Badge>
          : token.corpusIds.length === 0
            ? <Badge tone="warn">no corpus</Badge>
            : token.corpusIds.map((id) => <Badge key={id}>{nameOf(id)}</Badge>)}
      </dd>
      {token.expiresUtc && !token.revokedUtc && (
        <>
          <dt className="dim">Expires</dt>
          <dd className="m-0 flex min-h-[24px] items-center">{localTime(token.expiresUtc)}</dd>
        </>
      )}
    </dl>
  );
}

/** A key's scopes, from the stored form the API sends: "search,ingest". */
function scopesOf(t: TokenSummary): string[] {
  return t.scopes.split(',').map((s) => s.trim()).filter(Boolean);
}

/** The scopes a key can hold, and what each lets its agent do. */
const KEY_SCOPES: { id: string; does: string }[] = [
  { id: 'search', does: 'search and read the corpora the key reaches' },
  {
    id: 'ingest',
    does: 'queue a reindex (index_refresh) and add or attach documents over the API. '
      + 'Detaching a document needs destroy, as does replacing one by sending different content under its name',
  },
  {
    id: 'configure',
    does: 'create corpora and add or change their folders and filters (list_folders, '
      + 'configure_corpus, configure_source). It cannot remove a corpus or a source. A narrower filter, limit or history setting does remove files or '
      + 'commits from the index, and you are not asked first',
  },
  {
    id: 'configure-with-approval',
    does: 'ask for the same changes as configure. Each one waits for your decision under Approvals, and nothing changes '
      + 'until you approve it. list_folders needs no approval, so the agent can see the names of the mounted folders',
  },
  {
    id: 'propose',
    does: 'request removal of a source, chunk set, document or corpus (propose_removal). '
      + 'Each request waits for your decision under Approvals. The key does not need configure for this',
  },
  {
    id: 'destroy',
    does: 'detach an uploaded document from a corpus over the API, or (with ingest) replace it by sending different '
      + 'content under its name; the old document is deleted when no other corpus holds it. '
      + 'You are not asked first. '
      + 'A key cannot remove sources, chunk sets or corpora. With propose, it can ask you to remove them. '
      + 'The key does not need ingest to detach a document',
  },
];

function ScopeField({ value, onChange }: { value: string[]; onChange: (scopes: string[]) => void }) {
  // A key holds one of the two configure scopes: picking one drops the other.
  const other: Record<string, string> = { configure: 'configure-with-approval', 'configure-with-approval': 'configure' };
  const toggle = (s: string) => onChange(value.includes(s)
    ? value.filter((x) => x !== s)
    : [...value.filter((x) => x !== other[s]), s]);

  return (
    <Field label="Scopes" hint="Administration needs the admin password and cannot be given to a key.">
      <div className="flex gap-1.5 flex-wrap">
        {KEY_SCOPES.map(({ id }) => (
          <Chip key={id} type="button" active={value.includes(id)} onClick={() => toggle(id)}>
            {value.includes(id) && <Check />}
            {id}
          </Chip>
        ))}
      </div>
      <ul className="text-xs text-muted-foreground m-0 pl-4">
        {KEY_SCOPES.map(({ id, does }) => <li key={id}><strong>{id}</strong>: {does}.</li>)}
      </ul>
      {/* What the corpus mapping cannot limit: a folder no corpus reads becomes readable
          once the agent adds it to one it reaches. */}
      {value.includes('configure') && (
        <Notice tone="warn">
          With configure, the agent can add any mounted folder to any corpus that it can reach, including one that it creates. Limiting the
          key to certain corpora does not limit which folders it can add. Any key with search that can reach that
          corpus can then search those folders, including this key if you also tick search.
        </Notice>
      )}
      {/* Detaching and replacing a document happen with no one deciding. */}
      {value.includes('destroy') && (
        <Notice tone="warn">
          With destroy, the agent can detach any document from the corpora it can reach, without asking you first. If
          the key also has ingest, it can replace a document in the same way. A document that no other corpus uses
          is then deleted. To restore it, upload the file again.
        </Notice>
      )}
    </Field>
  );
}

/**
 * What a key may do, replaced outright as the mapping is. The server drops its cached
 * principals, so a scope removed is refused on the agent's next call.
 */
function ScopesModal({ token, onClose, onSaved }: {
  token: TokenSummary;
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [scopes, setScopes] = useState<string[]>(() => scopesOf(token));
  const [busy, setBusy] = useState(false);

  return (
    <Modal title={`What ${token.name} can do`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          try { await api.setTokenScopes(token.id, scopes); await onSaved(); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <ScopeField value={scopes} onChange={setScopes} />
        <p className="dim text-xs mt-3 mb-0">
          {scopes.length === 0
            ? 'A key needs at least one scope. To stop a key working, revoke it.'
            : 'A removed scope is refused on the agent\'s next call. Tools from an added scope appear after the agent\'s client reconnects.'}
        </p>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={scopes.length === 0 || busy}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

/**
 * Which corpora a key reaches: every corpus, or only the ones ticked.
 *
 * The choice is its own control, and nothing ticked is not a way to say "every corpus". A key
 * restricted to nothing reaches nothing, which is what it is left with when the corpus it was
 * restricted to is removed.
 */
function CorpusReachField({ corpora, all, picked, onAll, onPicked }: {
  corpora: Corpus[];
  all: boolean;
  picked: string[];
  onAll: (all: boolean) => void;
  onPicked: (picked: string[]) => void;
}) {
  return (
    <>
      <Segmented
        label="Corpora this key reaches"
        value={all ? 'all' : 'some'}
        onChange={(v) => onAll(v === 'all')}
        options={[
          { value: 'all', label: 'Every corpus', title: 'Includes corpora created later' },
          { value: 'some', label: 'Only these', title: 'Only the corpora ticked below' },
        ]}
      />

      {all ? (
        <p className="dim text-xs mt-3 mb-0">Includes corpora created later.</p>
      ) : (
        <>
          {corpora.length === 0 ? (
            <p className="dim text-xs mt-3 mb-0">No corpora yet.</p>
          ) : (
            <div className="flex gap-1.5 flex-wrap mt-3">
              {corpora.map((c) => (
                <Chip
                  key={c.id}
                  type="button"
                  active={picked.includes(c.id)}
                  onClick={() => onPicked(
                    picked.includes(c.id) ? picked.filter((x) => x !== c.id) : [...picked, c.id])}
                >
                  {picked.includes(c.id) && <Check />}
                  {c.name}
                </Chip>
              ))}
            </div>
          )}
          <p className="dim text-xs mt-3 mb-0">
            {picked.length === 0
              ? 'Nothing is ticked, so this key reaches no corpus.'
              : `${picked.length} of ${corpora.length} corpora. Corpora created later are not included.`}
          </p>
        </>
      )}
    </>
  );
}

const reachOf = (all: boolean, picked: string[]): CorpusReach => all ? { all: true } : { all: false, corpusIds: picked };

/**
 * Which corpora a key may reach.
 *
 * Replaces the reach outright rather than patching it, because the whole set of ticks is
 * edited at once and a partial update would need a way to say "leave that one alone" that
 * is indistinguishable from "untick it".
 */
function CorpusMappingModal({ token, corpora, onClose, onSaved }: {
  token: TokenSummary;
  corpora: Corpus[];
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [all, setAll] = useState(token.allCorpora);
  const [picked, setPicked] = useState<string[]>(token.corpusIds);
  const [busy, setBusy] = useState(false);

  return (
    <Modal title={`What ${token.name} can reach`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          try { await api.setTokenCorpora(token.id, reachOf(all, picked)); await onSaved(); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <CorpusReachField corpora={corpora} all={all} picked={picked} onAll={setAll} onPicked={setPicked} />
        <p className="dim text-xs mt-1 mb-0">The agent sees the change on its next call.</p>

        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

function CreateTokenModal({ onClose, onCreated, corpora }: {
  onClose: () => void;
  onCreated: (t: Awaited<ReturnType<typeof api.createToken>>) => Promise<void>;
  corpora: Corpus[];
}) {
  const [error, setError] = useState<unknown>(null);
  const [name, setName] = useState('');
  const [scopes, setScopes] = useState<string[]>(['search']);
  const [all, setAll] = useState(true);
  const [picked, setPicked] = useState<string[]>([]);
  const [expiresInDays, setExpiresInDays] = useState('0');
  const [busy, setBusy] = useState(false);

  // Restricted to nothing is a state a key reaches when its corpus is removed. Issuing one that
  // way is a key that cannot do anything, so it is not offered.
  const reachesNothing = !all && picked.length === 0;

  return (
    <Modal title="New key" onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          // 0, the choice of no expiry, is left out of the request.
          try { await onCreated(await api.createToken(name, scopes, reachOf(all, picked), Number(expiresInDays) || undefined)); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <Field label="Name" hint="Which agent this is for. It appears in Search history and in the server log.">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="claude-code" autoFocus />
        </Field>
        <ScopeField value={scopes} onChange={setScopes} />
        <Field
          label="Corpora"
          hint="The corpora this key can reach. You can change this later without creating a new key."
        >
          {corpora.length === 0 ? (
            <p className="dim text-xs m-0">No corpora yet. The key will reach every corpus you create.</p>
          ) : (
            <CorpusReachField corpora={corpora} all={all} picked={picked} onAll={setAll} onPicked={setPicked} />
          )}
        </Field>
        <Field label="Expires" hint="The key stops working after this time. You cannot change it later.">
          <Select className="w-auto" value={expiresInDays} onValueChange={setExpiresInDays} aria-label="Expires">
            <SelectItem value="0">Never</SelectItem>
            <SelectItem value="7">In 7 days</SelectItem>
            <SelectItem value="30">In 30 days</SelectItem>
            <SelectItem value="90">In 90 days</SelectItem>
            <SelectItem value="365">In 1 year</SelectItem>
          </Select>
        </Field>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button
            variant="primary"
            type="submit"
            disabled={!name.trim() || scopes.length === 0 || reachesNothing || busy}
            title={reachesNothing ? 'Tick a corpus, or choose every corpus' : undefined}
          >
            {busy ? <Spinner /> : null} Create
          </Button>
        </div>
      </form>
    </Modal>
  );
}

// ── Settings ────────────────────────────────────────────────────────────────

/** Whether a service answers. Before the first health report there is nothing to say, which is not the same as no. */
function ReachableBadge({ reachable }: { reachable: boolean | undefined }) {
  if (reachable === undefined) return <Badge>not known yet</Badge>;
  return <Badge tone={reachable ? 'ok' : 'danger'}>{reachable ? 'reachable' : 'unreachable'}</Badge>;
}

/** The services Dexicon needs, whether each answers, and a check on demand. */
function DependenciesView({ health }: { health: Health | null }) {
  // The dots in the header are a 15-second poll and keep their last known value on a
  // failure, which is right for a status light and wrong for "is it working NOW". This
  // asks, once, and reports what came back, including how long it took, because a
  // dependency that answers in eight seconds is a different problem from one that does
  // not answer at all.
  const [checking, setChecking] = useState(false);
  const [checked, setChecked] = useState<{ health: Health; tookMs: number } | null>(null);
  const [checkError, setCheckError] = useState<unknown>(null);

  const checkConnectivity = async () => {
    setChecking(true);
    setCheckError(null);
    const started = performance.now();
    try {
      setChecked({ health: await api.health(), tookMs: Math.round(performance.now() - started) });
    } catch (e) {
      setCheckError(e);
      setChecked(null);
    } finally {
      setChecking(false);
    }
  };

  return (
    <div className="grid gap-5 max-w-[680px]">
      <h1 className="m-0 text-lg">Dependencies</h1>

      <section className="card p-3.5">
        {/* Read-only: endpoints come from the environment. Making them editable here
            would mean storing them, and an endpoint is not a user preference. */}
        <div className="grid gap-2 text-sm">
          <Row label="Qdrant"><span className="mono">{health?.qdrant.endpoint ?? '—'}</span> <ReachableBadge reachable={health?.qdrant.reachable} /></Row>
          <Row label="Embeddings">
            <span className="mono">{health?.ollama.endpoint ?? '—'}</span>{' '}
            <ReachableBadge reachable={health?.ollama.reachable} />{' '}
            {health?.ollama.provider && <Badge>{health.ollama.provider}</Badge>}
          </Row>
          {/* "Model" implied the deployment had one. It has a default for new corpora;
              every chunk set records the model it was built with and keeps it. */}
          <Row label="Default model">
            <span className="mono">{health?.ollama.model ?? '—'}</span>
            {health?.ollama.dimensions ? ` · ${health.ollama.dimensions}d` : ''}
          </Row>
          <Row label="Corpora">{health?.corpora ?? 0}</Row>
        </div>

        <div className="mt-3">
          {/* The label stays put while it runs. Swapping it for a bare spinner left an
              unlabelled square where the button had been, and a screen reader reading a
              button with no name. */}
          <Button disabled={checking} onClick={() => void checkConnectivity()}>
            {checking ? <Spinner /> : null}
            {checking ? 'Checking…' : 'Check connectivity'}
          </Button>

          <ErrorBanner error={checkError} onDismiss={() => setCheckError(null)} />

          {checked && (
            <div className="mt-2.5 text-sm grid gap-1">
              <Row label="Checked">
                {localTime(new Date().toISOString())} · {checked.tookMs} ms
              </Row>
              <Row label="Qdrant">
                <Badge tone={checked.health.qdrant.reachable ? 'ok' : 'danger'}>
                  {checked.health.qdrant.reachable ? 'answered' : 'no answer'}
                </Badge>
              </Row>
              <Row label="Embeddings">
                <Badge tone={checked.health.ollama.reachable ? 'ok' : 'danger'}>
                  {checked.health.ollama.reachable ? 'answered' : 'no answer'}
                </Badge>{' '}
                {checked.health.ollama.error && (
                  <span className="dim text-xs">{checked.health.ollama.error}</span>
                )}
              </Row>
              {!checked.health.ollama.reachable && (
                <p className="dim m-0 text-xs">
                  While the default model is unavailable, hybrid and semantic searches of its chunk sets use keywords
                  only, and the response says so. Files that cannot be embedded are marked as failed, and the next
                  refresh tries them again.
                </p>
              )}
            </div>
          )}
        </div>
        <p className="dim text-xs mt-3 mx-0 mb-0">
          These come from the environment (DEXICON__QDRANT__ENDPOINT, DEXICON__OLLAMA__ENDPOINT) and are shown read-only.
        </p>
      </section>
    </div>
  );
}

export function SettingsView() {
  return (
    <div className="grid gap-5 max-w-[680px]">
      <h1 className="m-0 text-lg">General</h1>

      <Appearance />

      <section className="card grid gap-5 p-3.5">
        <h2 className="m-0 text-base">Configuration</h2>
        <ConfigDownload />
        <ConfigUpload />
      </section>
    </div>
  );
}
