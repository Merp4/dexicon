import { isRunning, type Progress } from '../api';

/**
 * Changes when a job may have changed what the panel shows: when it starts, when the rules have run, when the documents
 * have been compared with the description, and when it ends. The phases after that alternate for every file.
 */
export function refreshStage(job: Progress | undefined): string {
  if (!job || job.phase === 'queued') return '';
  if (!isRunning(job)) return `${job.jobId} ended`;
  return `${job.jobId} ${job.phase === 'discover' || job.phase === 'compare' ? job.phase : 'indexing'}`;
}
