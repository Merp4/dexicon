import { useCallback, useEffect, useRef, useState } from 'react';
import { api, isRunning, isUnknownCorpus, type Corpus, type CoverageGap, type IndexedFile, type Progress } from './api';
import {
  Badge,
  Button,
  Empty,
  Input,
  Notice,
  Segmented,
  fileStatusLabel,
  formatBytes,
  localTime,
  relativeTime,
  stateTone,
} from './ui';
import { ArrowLeft, Plus, RefreshCw, RotateCcw, SlidersHorizontal, Trash2 } from 'lucide-react';
import { cn } from 'cn';
import { historyContent, sourceName } from './lib/sources';
import { distance, isStale, refLabel } from './lib/refs';
import { count, unitFor, unitOf } from './lib/units';
import { AddSourceModal, CorpusDefaultsModal, EditHistorySourceModal, EditSourceModal } from './SourceDialogs';
import { ChunkSetsPanel } from './ChunkSets';
import { useHeld, NO_LISTING, type FileListing, type Held, type OpenFile } from './held';
import { ProgressBar } from './ProgressBar';
import { Row } from './Row';
import { FileViewer } from './FileViewer';
import { RenameModal } from './RenameModal';
import { DescriptionModal, RemoveSourceModal, DeleteCorpusModal, FullReindexModal } from './CorpusModals';

/**
 * Whether a file's NAME is a title rather than a path.
 *
 * By extension, because this decides how to set the name itself and the name is all there
 * is at that point. "A Made-Up Manual of Imaginary Machines - For Readers Who Have Not Yet
 * Invented Anything, 3rd Edition.epub" is a sentence; in 12px monospace with
 * break-all it wrapped as "3rd Editio / n.epub".
 */
const DOCUMENT_EXTENSIONS = /\.(pdf|epub|docx?|pptx?|md|markdown|txt|rtf|ipynb)$/i;

function isDocumentName(path: string): boolean {
  return DOCUMENT_EXTENSIONS.test(path) && !path.includes('/');
}

/** What a corpus state means, for the two that need someone to act. */
const STATE_REASON: Record<string, string> = {
  unavailable: 'The last run could not read everything in its sources.',
  degraded: 'The last run did not index everything.',
};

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
  // Why there is no corpus to draw: the server has none of that name, or the read failed. Null otherwise.
  const [problem, setProblem] = useState<'missing' | 'failed' | null>(null);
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
    const resolved = api.getCorpus(known ?? name).then(
      (c) => {
        if (latest()) {
          held.current = c.id;
          setCorpus(c);
          setProblem(null);
        }
        return c.id;
      },
      (e: unknown) => {
        if (latest()) {
          // The id this page held is gone, and a corpus may since have been created under the name.
          if (known && isUnknownCorpus(e)) {
            held.current = null;
            void load();
          } else setProblem(isUnknownCorpus(e) ? 'missing' : 'failed');
        }
        throw e;
      },
    );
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
      // The page itself says that a corpus is missing, so no banner repeats it. Only the corpus read decides that.
      const missing = await corpusLoad.then(() => false, isUnknownCorpus);
      if (latest() && !missing) onError(e);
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

  if (problem === 'missing') {
    return (
      <Empty
        title={`There is no corpus named '${name}'`}
        hint="It may have been deleted or renamed, or your key may not be able to read it."
        action={<Button onClick={onBack}>Back to Corpora</Button>}
      />
    );
  }

  if (!corpus) {
    if (problem === null) return <Empty title="Loading…" />;
    return (
      <Empty
        title="This corpus could not be loaded"
        hint="Check that Dexicon is running, then try again."
        action={<Button onClick={() => { onError(null); setProblem(null); void load(); }}>Try again</Button>}
      />
    );
  }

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
