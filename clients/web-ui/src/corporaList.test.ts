import { beforeEach, describe, expect, it } from 'vitest';
import type { Corpus } from './api';
import { CORPORA_SORTS, corporaListed, NO_CORPORA_FILTER, savedCorporaSort, saveCorporaSort, type CorporaSort } from './corporaList';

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
  const a = corpus('a', { chunkSets: [{}, {}] as Corpus['chunkSets'], skippedCount: 50 });
  const b = corpus('b', { fileCount: 5, lastIndexedUtc: '2026-03-01T00:00:00Z', failedCount: 1 });
  const c = corpus('c', { chunkCount: 5, createdUtc: '2026-02-01T00:00:00Z', failedCount: 1, skippedCount: 2, sources: sources('x') });

  it.each<[CorporaSort, string[]]>([
    ['name', ['a', 'b', 'c']],
    ['indexed', ['b', 'a', 'c']],
    ['added', ['c', 'a', 'b']],
    ['files', ['b', 'a', 'c']],
    ['chunks', ['c', 'a', 'b']],
    ['sources', ['c', 'a', 'b']],
    ['sets', ['a', 'b', 'c']],
    ['failed', ['c', 'b', 'a']],
  ])('%s', (sort, order) => {
    expect(corporaListed([c, b, a], NO_CORPORA_FILTER, sort).map((l) => l.corpus.name)).toEqual(order);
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
    saveCorporaSort('failed');
    expect(savedCorporaSort()).toBe('failed');
  });
});
