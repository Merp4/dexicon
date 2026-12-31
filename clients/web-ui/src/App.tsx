import { useCallback, useEffect, useRef, useState } from 'react';
import { QueryClientProvider, useQuery, useQueryClient } from '@tanstack/react-query';
import { HashRouter, Link, Navigate, Outlet, Route, Routes, useLocation, useNavigate } from 'react-router';
import {
  getApiCorporaOptions,
  getApiCorporaQueryKey,
  getApiJobsQueryKey,
  getHealthzOptions,
} from './generated/@tanstack/react-query.gen';
import { createQueryClient, readAgain, signalWithTimeout, useLastError } from './query';
import {
  api,
  ApiError,
  getToken,
  isRunning,
  progressOf,
  setToken,
  subscribeToProgress,
  type Corpus,
  type Progress,
} from './api';
import { Badge, Button, Chip, ErrorBanner, Spinner, Tabs } from './ui';
import { Activity, Database, FileText, Key, LogOut, Search, Settings, ShieldCheck } from 'lucide-react';
import { cn } from 'cn';
import { parsePath, toPath, type View as RouteView } from './route';
import { DocumentsView } from './Documents';
import { ModelsView } from './ChunkSets';
import { ApprovalsView } from './Approvals';
import { useSearchStore } from './searchStore';
import { draftFromLog, type LoggedSearch } from './searchState';
import {
  OPEN_PARAMS,
  useCorporaFilterInAddress,
  useDocumentInAddress,
  useFileInAddress,
  useFileListingInAddress,
  useSearchAddress,
  useSearchesFilterInAddress,
  useTabInAddress,
} from './address';
import { SearchesView } from './Searches';
import { ErrorBoundary } from './ErrorBoundary';
import { useCorporaSort } from './corporaList';
import { SignInGate } from './SignInGate';
import { NO_CORPORA } from './lists';
import { HealthDots } from './HealthDots';
import { SearchView } from './SearchView';
import { CorpusDetail } from './CorpusDetail';
import { CorporaView } from './CorporaView';
import { JobsView } from './JobsView';
import { AccessView } from './AccessView';
import { DependenciesView, SettingsView } from './SettingsView';

// The list and the parsing live in route.ts, so the URL and the switch below cannot
// drift apart.
type View = RouteView;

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
                <DocumentsView corpora={corpora} corporaListed={corporaListed} onError={setError} onRefresh={refreshCorpora} openDocument={openDocument} />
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
