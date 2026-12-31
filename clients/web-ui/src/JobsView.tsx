import { useMemo, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { getApiCorporaQueryKey, getApiJobsOptions } from './generated/@tanstack/react-query.gen';
import { readAgain, useReportError } from './query';
import { isRunning, progressOf, type Corpus, type Job, type Progress } from './api';
import { Badge, Button, Checkbox, Empty, Spinner, localTime, relativeTime, stateTone } from './ui';
import { cn } from 'cn';
import { JobCounts } from './JobCounts';
import { ProgressBar } from './ProgressBar';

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
  // A run with a file it could not index is not grouped with the quiet ones. Without routine refreshes the server
  // lists such a run only when it is the corpus's newest job.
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
  const queryClient = useQueryClient();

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
  // A failed first load ends the wait, and this visit keeps saying so while it tries the load again.
  const failed = jobsQuery.errorUpdateCount > 0 && jobsQuery.isFetchedAfterMount;
  // An empty list is an answer about its own mode only, so it is not held over for the other one.
  const jobs = jobsQuery.data ?? (shown?.length ? shown : null);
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
        {failed ? (
          <Empty
            title="The jobs could not be loaded"
            hint="Check that Dexicon is running, then try again."
            action={(
              <Button
                disabled={jobsQuery.isFetching}
                onClick={() => {
                  onError(null);
                  void jobsQuery.refetch();
                  // The names come from the corpus list, which may have failed with this one.
                  if (corpora.length === 0) void readAgain(queryClient, getApiCorporaQueryKey());
                }}
              >
                Try again
              </Button>
            )}
          />
        ) : (
          <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
        )}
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
