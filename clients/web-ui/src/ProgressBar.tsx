import { type Corpus, type Progress } from './api';
import { count, unitFor } from './lib/units';

/** The phase of a running job, in words. A finished job reports its state here instead, which is shown as it is. */
const PHASE_LABEL: Record<string, string> = {
  discover: 'Finding files',
  extract: 'Reading',
  embed: 'Embedding',
  upsert: 'Saving',
  reconcile: 'Finishing',
};

/**
 * @param sources The corpus's sources, so the caption counts what the job is counting.
 * A history job reading "0/201 files" beside a corpus that says "201 commits" is two
 * numbers about the same work disagreeing on what the work is.
 */
export function ProgressBar({ job, sources }: {
  job: Progress;
  sources?: Corpus['sources'];
}) {
  const processed = job.filesDone + job.filesSkipped + job.filesFailed;
  const pct = job.filesTotal > 0 ? Math.min(100, (processed / job.filesTotal) * 100) : 0;
  const unit = unitFor(sources, job.filesTotal);
  // While a source is being listed its files are not in the total yet, so a percentage would read 100%
  // between sources.
  const listing = String(job.phase).toLowerCase() === 'discover';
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
    : listing
      ? processed === 0 ? `${phase}` : `${phase} · ${processed.toLocaleString()} ${unitFor(sources, processed)} done so far`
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
        aria-valuenow={listing ? undefined : Math.round(pct)}
        aria-valuetext={caption}
        className="h-[5px] overflow-hidden rounded-full bg-muted forced-colors:outline forced-colors:outline-1 forced-colors:outline-[CanvasText]"
      >
        <div
          className={`h-full bg-[var(--accent)] forced-colors:bg-[Highlight] forced-colors:forced-color-adjust-none ${listing ? 'w-1/3 animate-pulse' : 'transition-[width] duration-300'}`}
          // Live percentage: the one thing that cannot be a class without generating a
          // class per percent.
          style={listing ? undefined : { width: `${pct}%` }}
        />
      </div>
      <div className="dim text-xs mt-1">
        {caption}
        {job.currentFile ? ` · ${job.currentFile}` : ''}
      </div>
    </div>
  );
}
