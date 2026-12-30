import { useEffect, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { Link } from 'react-router';
import { getApiJobsByIdFailuresOptions } from './generated/@tanstack/react-query.gen';
import { count } from './lib/units';
import { toPath } from './route';
import { Spinner } from './ui';

/** The most failures the server records for one job. */
const LISTED_AT_MOST = 100;

/** What a job did, in numbers, with the files it could not index listed on request. */
export function JobCounts({ jobId, done, skipped, failed, chunks, running, corpus }: {
  jobId: string;
  done: number;
  skipped: number;
  failed: number;
  chunks: number;
  running: boolean;
  /** The corpus's name, for the link to its failed files. Missing when the corpus is not in the list. */
  corpus?: string;
}) {
  const [open, setOpen] = useState(false);
  const failures = useQuery({
    ...getApiJobsByIdFailuresOptions({ path: { id: jobId } }),
    enabled: open && failed > 0,
    refetchInterval: running ? 4000 : false,
  });

  // The last files of a run can fail between two polls of a list that is already open.
  const { refetch } = failures;
  useEffect(() => {
    if (open && failed > 0) void refetch();
  }, [open, failed, refetch]);

  const rows = failures.data ?? [];
  const severalSets = new Set(rows.map((r) => r.chunkSet)).size > 1;

  return (
    <>
      <div className="dim mt-1.5 text-xs flex gap-3.5 flex-wrap items-center">
        <span>{done.toLocaleString()} indexed</span>
        <span title="Files that have not changed since the last run, and files that were not indexed because they are excluded, too large, empty, binary, unreadable or were removed during the run. A file is counted once for each chunk set.">
          {skipped.toLocaleString()} unchanged or skipped
        </span>
        {failed > 0 && (
          <button
            type="button"
            className="inline-flex cursor-pointer items-center gap-0.5 rounded border-0 bg-transparent p-0 text-xs text-[var(--danger-text)] underline"
            aria-expanded={open}
            onClick={() => setOpen(!open)}
          >
            {open ? <ChevronDown className="size-3.5" /> : <ChevronRight className="size-3.5" />}
            {failed.toLocaleString()} failed
          </button>
        )}
        <span>{count(chunks, 'chunk')}</span>
      </div>

      {open && failed > 0 && (
        <div className="mt-2 text-xs">
          {failures.isPending ? (
            <p className="dim m-0 flex items-center gap-2"><Spinner /> Loading…</p>
          ) : failures.data === undefined ? (
            <p className="m-0 text-[var(--danger-text)]">The list of files could not be loaded.</p>
          ) : rows.length === 0 ? (
            <p className="dim m-0">No list of files was kept for this run.</p>
          ) : (
            <ul className="m-0 max-h-64 list-none overflow-y-auto p-0">
              {/* Keyed by position: two sources can give equal rows, and the list only grows. */}
              {rows.map((r, i) => (
                <li key={i} className="border-t border-border py-1">
                  <span className="font-mono break-all">{r.path}</span>
                  {severalSets && <span className="dim"> (chunk set {r.chunkSet})</span>}
                  <div className="dim break-words">{r.reason}</div>
                </li>
              ))}
            </ul>
          )}
          {rows.length >= LISTED_AT_MOST && failed > rows.length && (
            <p className="dim m-0 mt-1">Only the first {LISTED_AT_MOST} failures are listed.</p>
          )}
          {corpus && (
            <p className="m-0 mt-1">
              <Link to={`${toPath({ view: 'corpora', corpus })}?status=failed`}>Show the files now failing in the default chunk set</Link>
            </p>
          )}
        </div>
      )}
    </>
  );
}
