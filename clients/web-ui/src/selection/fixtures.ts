import { vi } from 'vitest';
import type { Corpus, SelectionDocument, SelectionDocumentPage, SelectionView } from '../api';

/** Data for the tests of a curated corpus. */

export const corpus = { id: 'c9', name: 'topic', sources: [] } as unknown as Corpus;
export const manuals = { id: 'c1', name: 'manuals', sources: [{ kind: 'workspace' }] } as unknown as Corpus;

export function view(over: Partial<SelectionView> = {}): SelectionView {
  return {
    inputs: ['manuals'],
    criteria: 'Release notes',
    rules: [
      { verdict: 'Include', paths: ['notes/**'] },
      { verdict: 'Exclude', titleContains: ['draft'] },
    ],
    counts: { include: 2, exclude: 1, review: 0, needsPerson: 0, undecided: 0 },
    changed: 0,
    toAdd: 0,
    toRemove: 0,
    byRule: [2, 1],
    noRule: 0,
    suggested: 0,
    compared: false,
    ...over,
  };
}

/** `readFrom` has a path of its own, so that opening the row's path instead would fail a test. */
export function doc(path: string, over: Partial<SelectionDocument> = {}): SelectionDocument {
  return {
    path,
    title: path,
    inputs: ['manuals'],
    sizeBytes: 10,
    verdict: 'Include',
    method: 'rule',
    actorName: null,
    reason: null,
    decidedUtc: '2026-01-01T00:00:00Z',
    rule: 1,
    matchesNoRule: false,
    changed: false,
    indexStatus: 'Indexed',
    readFrom: { corpus: 'manuals', path: `original/${path}` },
    ...over,
  };
}

export const page = (documents: SelectionDocument[], total = documents.length): SelectionDocumentPage => ({ total, documents });

export const panelProps = () => ({
  corpus,
  corpora: [manuals, corpus],
  run: '',
  onRefresh: vi.fn(),
  onSaved: vi.fn(),
  onError: vi.fn(),
});
