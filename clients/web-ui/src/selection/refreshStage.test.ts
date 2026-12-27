import { describe, expect, it } from 'vitest';
import type { Progress } from '../api';
import { refreshStage } from './refreshStage';

const at = (phase: string): Progress =>
  ({ jobId: 'j1', corpusId: 'c1', phase, filesTotal: 0, filesDone: 0, filesSkipped: 0, filesFailed: 0, chunksWritten: 0 });

describe('refreshStage', () => {
  it('changes when the rules have run, when the comparison is done and when the job ends', () => {
    const stages = ['discover', 'compare', 'extract', 'Succeeded'].map((phase) => refreshStage(at(phase)));
    expect(new Set(stages).size).toBe(4);
  });

  it('stays the same while files are indexed', () => {
    expect(new Set(['extract', 'embed', 'upsert', 'reconcile'].map((phase) => refreshStage(at(phase)))).size).toBe(1);
  });

  it('is empty before a job starts', () => {
    expect(refreshStage(undefined)).toBe('');
    expect(refreshStage(at('queued'))).toBe('');
  });
});
