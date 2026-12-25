import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ChunkSet, Corpus, SearchHit, SearchResult } from './api';
import { CompareSetsModal, movement, rankedAgainst } from './CompareSets';

const search = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: { search: (...args: unknown[]) => search(...args) },
}));

const hit = (filePath: string, startLine = 1): SearchHit =>
  ({ corpusId: 'c1', filePath, startLine, endLine: startLine + 1, content: `text of ${filePath}:${startLine}` }) as SearchHit;

const answer = (hits: SearchHit[], over: Partial<SearchResult> = {}): SearchResult =>
  ({ query: 'q', mode: 'Hybrid', scope: [], hits, ...over }) as SearchResult;

const corpus = { id: 'c1', name: 'docs', sources: [], chunkSets: [] } as unknown as Corpus;
const set = (name: string, over: Partial<ChunkSet> = {}) => ({ id: name, name, pendingCount: 0, chunkCount: 5, ...over }) as ChunkSet;

const open = (candidate = set('titled')) =>
  render(<CompareSetsModal corpus={corpus} current={set('default')} candidate={candidate} onClose={vi.fn()} />);

const ask = async (user: ReturnType<typeof userEvent.setup>, text = 'how is a file chunked') => {
  await user.clear(screen.getByRole('textbox', { name: 'Query' }));
  await user.type(screen.getByRole('textbox', { name: 'Query' }), `${text}{Enter}`);
};

beforeEach(() => { search.mockReset(); });

describe('ranking one set against another', () => {
  it('ranks files and not passages, each at its best passage', () => {
    const ranked = rankedAgainst([hit('a.md', 5), hit('a.md', 90), hit('b.md')], [hit('b.md', 30), hit('b.md', 60), hit('a.md')]);

    expect(ranked.map((f) => [f.hit.filePath, f.hit.startLine, f.rank, f.otherRank])).toEqual([['a.md', 5, 1, 2], ['b.md', 1, 2, 1]]);
  });

  it('keeps files of the same path in two sources apart', () => {
    const [ranked] = rankedAgainst([{ ...hit('a.md'), sourceId: 's1' }], [{ ...hit('a.md'), sourceId: 's2' }]);

    expect(ranked.otherRank).toBeNull();
  });

  it('names the movement from the other set to this one', () => {
    const at = (rank: number, otherRank: number | null) => movement({ hit: hit('a.md'), rank, otherRank }).text;

    expect([at(1, 4), at(4, 1), at(2, 2), at(3, null)]).toEqual(['up from 4', 'down from 1', 'same', 'new']);
  });
});

describe('the comparison dialog', () => {
  it('searches both sets by name with one query and shows how each file moved', async () => {
    search.mockImplementation(async (body: { corpus: string[] }) =>
      answer(body.corpus[0] === 'docs:default' ? [hit('a.md'), hit('b.md')] : [hit('b.md'), hit('c.md')]));
    const user = userEvent.setup();
    open();

    await ask(user);

    const before = within(await screen.findByRole('region', { name: 'docs:default' })).getAllByRole('listitem');
    const after = within(screen.getByRole('region', { name: 'docs:titled' })).getAllByRole('listitem');
    expect(before[0]).toHaveTextContent('a.md:1-2 not in titled');
    expect(before[1]).not.toHaveTextContent('not in');
    expect(after[0]).toHaveTextContent('b.md:1-2 up from 2');
    expect(after[1]).toHaveTextContent('c.md:1-2 new');
    expect(screen.getByRole('status')).toHaveTextContent('1 of 2 files from titled are also in the results from default.');
    expect(search.mock.calls.map(([body]) => body)).toEqual([
      { query: 'how is a file chunked', mode: 'hybrid', limit: 10, corpus: ['docs:default'] },
      { query: 'how is a file chunked', mode: 'hybrid', limit: 10, corpus: ['docs:titled'] },
    ]);
  });

  it('shows a failed search in the dialog, with no half comparison', async () => {
    search.mockResolvedValueOnce(answer([hit('a.md')])).mockRejectedValueOnce(new Error('set is gone'));
    const user = userEvent.setup();
    open();

    await ask(user);

    expect(await screen.findByRole('alert')).toHaveTextContent('set is gone');
    expect(screen.queryByRole('region')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Compare' })).toBeEnabled();
  });

  it('says when a set answered without its embeddings, and when it is still indexing', async () => {
    search.mockResolvedValueOnce(answer([])).mockResolvedValueOnce(answer([], { degraded: true, degradedReason: 'Ollama is unreachable.' }));
    const user = userEvent.setup();
    open(set('titled', { pendingCount: 3 }));

    expect(screen.getByText(/titled is still indexing/)).toBeInTheDocument();
    await ask(user);

    expect(await screen.findByText('Ollama is unreachable.')).toBeInTheDocument();
    expect(screen.getByText('Neither set returned a result.')).toBeInTheDocument();
  });

  it('runs one comparison at a time', async () => {
    const waiting: ((r: SearchResult) => void)[] = [];
    search.mockImplementation(() => new Promise((resolve) => { waiting.push(resolve); }));
    const user = userEvent.setup();
    open();

    await ask(user, 'first');
    await ask(user, 'second');
    expect(search).toHaveBeenCalledTimes(2);

    waiting.forEach((resolve) => resolve(answer([hit('a.md')])));
    expect(await screen.findAllByText('a.md:1-2')).toHaveLength(2);
  });
});
