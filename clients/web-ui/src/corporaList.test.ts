import { beforeEach, describe, expect, it } from 'vitest';
import type { Corpus } from './api';
import { CORPORA_SORTS, corporaListed, NO_CORPORA_FILTER, savedCorporaSort, type CorporaSort } from './corporaList';

const corpus = (name: string, over: Partial<Corpus> = {}) => ({
  id: name, name, state: 'ready', description: null, createdUtc: '2026-01-01T00:00:00Z', lastIndexedUtc: null,
  fileCount: 0, chunkCount: 0, pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [], ...over,
}) as unknown as Corpus;
const sources = (...paths: (string | null)[]) => paths.map((rootPath) => ({ id: String(rootPath), rootPath })) as unknown as Corpus['sources'];
const listed = (corpora: Corpus[], text: string, sort: CorporaSort = 'name', states: string[] = []) =>
  corporaListed(corpora, { text, states }, sort).map((l) => l.corpus.name);

describe('the order of the matches', () => {
  const corpora = [
    corpus('alpha', { sources: sources(null, '', 'repos/search') }),
    corpus('books', { description: 'Library to SEARCH', chunkCount: 1 }),
    corpus('code', { description: 'Research notes', chunkCount: 9 }),
    corpus('research', { description: 'search' }),
    corpus('searchlog'),
    corpus('zebra', { description: 'nothing', sources: sources(null, '') }),
  ];

  it('is names that start with the text, other names, descriptions, then source folders', () => {
    expect(listed(corpora, ' Search ')).toEqual(['searchlog', 'research', 'books', 'code', 'alpha']);
  });

  it('follows the chosen sort within each of those', () => {
    expect(listed(corpora, 'search', 'chunks')).toEqual(['searchlog', 'research', 'code', 'books', 'alpha']);
  });

  it('names the folders only where nothing else matches', () => {
    const found = corporaListed([...corpora, corpus('search2', { sources: sources('repos/search') })], { text: 'search', states: [] }, 'name');
    expect(found.filter((l) => l.folders.length).map((l) => [l.corpus.name, l.folders])).toEqual([['alpha', ['repos/search']]]);
  });

  it('is limited to the chosen states', () => {
    expect(listed([corpus('a'), corpus('b', { state: 'Degraded' })], '', 'name', ['degraded'])).toEqual(['b']);
  });
});

describe('each sort', () => {
  // Four corpora with a different order for every figure, so that a sort reading the wrong one fails.
  const figures = (name: string, [indexed, added, files, chunks, sets, count, failed]: number[], skipped: number) => corpus(name, {
    lastIndexedUtc: indexed ? `2026-03-0${indexed}T00:00:00Z` : null, createdUtc: `2026-02-0${added}T00:00:00Z`,
    fileCount: files, chunkCount: chunks, chunkSets: Array(sets).fill({}) as Corpus['chunkSets'],
    sources: sources(...Array<null>(count).fill(null)), failedCount: failed, skippedCount: skipped,
  });
  const a = figures('a', [0, 1, 5, 1, 1, 3, 1], 0);
  const b = figures('b', [1, 3, 1, 1, 2, 1, 1], 7);
  const c = figures('c', [3, 2, 3, 2, 3, 1, 0], 9);
  const d = figures('d', [2, 4, 4, 3, 1, 2, 2], 0);

  it.each<[CorporaSort, string]>([
    ['name', 'abcd'],
    ['indexed', 'cdba'],
    ['added', 'dbca'],
    ['files', 'adcb'],
    ['chunks', 'dcab'],
    ['sources', 'adbc'],
    ['sets', 'cbad'],
    ['failed', 'dbac'],
  ])('%s', (sort, order) => {
    expect(corporaListed([c, d, b, a], NO_CORPORA_FILTER, sort).map((l) => l.corpus.name).join('')).toBe(order);
  });

  it('has a case above', () => expect(Object.keys(CORPORA_SORTS)).toHaveLength(8));

  it('leaves the list it was given in its own order', () => {
    const given = [c, b, a];
    corporaListed(given, NO_CORPORA_FILTER, 'name');
    expect(given).toEqual([c, b, a]);
  });
});

describe('the saved sort', () => {
  beforeEach(() => localStorage.clear());

  it('is by name until one is chosen, and when the saved value is not a sort', () => {
    expect(savedCorporaSort()).toBe('name');
    localStorage.setItem('dexicon.corporaSort', 'toString');
    expect(savedCorporaSort()).toBe('name');
    localStorage.setItem('dexicon.corporaSort', 'failed');
    expect(savedCorporaSort()).toBe('failed');
  });
});
