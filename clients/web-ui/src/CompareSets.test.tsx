import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ChunkSet, Corpus, SearchHit, SearchResult } from './api';
import { CompareSetsModal, documentOf, movement, rankedAgainst } from './CompareSets';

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
  it('matches a document by its title, whichever passage and format answered', () => {
    const ranked = rankedAgainst([hit('shelf/Book.pdf', 5), hit('run.ps1')], [hit('run.sh'), hit('shelf/book.epub', 90)]);

    expect(ranked.map((d) => [d.hit.filePath, d.rank, d.otherRank])).toEqual([['shelf/Book.pdf', 1, 2], ['run.ps1', 2, null]]);
  });

  it('takes the source root for the source, as the server does', () => {
    const [ranked] = rankedAgainst(
      [{ ...hit('a.md'), sourceId: 's1', sourceRoot: 'docs' }],
      [{ ...hit('a.md'), sourceId: 's2', sourceRoot: 'docs' }],
    );

    expect(ranked.otherRank).toBe(1);
  });

  it.each([
    ['a/guide.PDF', 'a/guide.htm', true],
    ['a/guide.docx', 'b/guide.docx', false],
    ['Button.tsx', 'Button.css', false],
    ['a\\b.pptx', 'a/b.html', true],
    ['a/.pdf', 'a/.epub', false],
  ])('holds %s and %s to the title rule of the server', (one, other, same) => {
    expect(documentOf(hit(one)) === documentOf(hit(other))).toBe(same);
  });

  it.each([
    ['books', 'ai/Handbook.pdf', 'books/ai', 'Handbook.pdf'],
    ['', 'books/Handbook.pdf', 'books', 'Handbook.pdf'],
    ['books', 'ai/Handbook.pdf', 'books\\ai', 'Handbook.pdf'],
    ['Books', 'AI/Handbook.pdf', 'books/ai', 'handbook.pdf'],
  ])('takes a file under %j and under an overlapping source for one document', (outerRoot, outerPath, innerRoot, innerPath) => {
    const [ranked] = rankedAgainst(
      [{ ...hit(outerPath), sourceId: 's1', sourceRoot: outerRoot }],
      [{ ...hit(innerPath), sourceId: 's2', sourceRoot: innerRoot }],
    );

    expect(ranked.otherRank).toBe(1);
  });

  it('keeps files of the same path in two sources apart', () => {
    const [ranked] = rankedAgainst([{ ...hit('a.md'), sourceId: 's1' }], [{ ...hit('a.md'), sourceId: 's2' }]);

    expect(ranked.otherRank).toBeNull();
  });

  it('finds a file the other set names only as having the same text', () => {
    const named = { ...hit('a.md'), sameTextAt: [{ corpusId: 'c1', filePath: 'b/a.md', location: 'b/a.md:1', startLine: 1, endLine: 1 }] };

    expect(rankedAgainst([hit('b/a.md')], [hit('x.md'), named])[0].otherRank).toBe(2);
    expect(rankedAgainst([named], [hit('x.md'), hit('b/a.md')])[0].otherRank).toBe(2);
    // A result of its own wins over being named on another.
    expect(rankedAgainst([hit('b/a.md')], [named, hit('b/a.md')])[0].otherRank).toBe(2);
  });

  it('does not let a result stand in the other list through a copy that is a result of its own', () => {
    const own = hit('b.md');
    const header = { ...hit('a.md'), sameTextAt: [{ corpusId: 'c1', filePath: 'b.md', location: 'b.md:1', startLine: 1, endLine: 1 }] };

    expect(rankedAgainst([header, own], [own]).map((d) => d.otherRank)).toEqual([null, 1]);
  });

  it('names the movement from the other set to this one', () => {
    const at = (rank: number, otherRank: number | null) => movement({ hit: hit('a.md'), rank, otherRank }).text;

    expect([at(1, 4), at(4, 1), at(2, 2), at(3, null)]).toEqual(['up from 4', 'down from 1', 'same', 'only here']);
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
    expect(before[0]).toHaveTextContent('a.md:1-2 only here');
    expect(before[1]).not.toHaveTextContent('only here');
    expect(after[0]).toHaveTextContent('b.md:1-2 up from 2');
    expect(after[1]).toHaveTextContent('c.md:1-2 only here');
    expect(screen.getByRole('status')).toHaveTextContent('1 document in both lists. docs:default returned 2 and docs:titled returned 2, out of 10 requested from each.');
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

  it('shows the warnings of an answer on the set they are about', async () => {
    search
      .mockResolvedValueOnce(answer([hit('a.md')], { note: 'Files failed to embed.' }))
      .mockResolvedValueOnce(answer([], { degraded: true, degradedReason: 'Ollama is unreachable.' }));
    const user = userEvent.setup();
    open();

    await ask(user);

    const current = within(await screen.findByRole('region', { name: 'docs:default' }));
    const candidate = within(screen.getByRole('region', { name: 'docs:titled' }));
    expect(current.getByText('Files failed to embed.')).toBeInTheDocument();
    expect(current.queryByText('Ollama is unreachable.')).not.toBeInTheDocument();
    expect(candidate.getByText('Ollama is unreachable.')).toBeInTheDocument();
    expect(candidate.getByText('No results.')).toBeInTheDocument();
  });

  it('says before a search which set has files still to index', () => {
    render(
      <CompareSetsModal
        corpus={corpus}
        current={set('default', { pendingCount: 1 })}
        candidate={set('titled', { pendingCount: 3 })}
        onClose={vi.fn()}
      />,
    );

    expect(screen.getByText(/1 file still to index in default/)).toBeInTheDocument();
    expect(screen.getByText(/3 files still to index in titled/)).toBeInTheDocument();
  });

  it('counts the pending files of a git history as commits', () => {
    const history = { ...corpus, sources: [{ kind: 'githistory' }] } as unknown as Corpus;
    render(<CompareSetsModal corpus={history} current={set('default')} candidate={set('titled', { pendingCount: 3 })} onClose={vi.fn()} />);

    expect(screen.getByText(/3 commits still to index in titled/)).toBeInTheDocument();
  });

  it('keeps an answer under the name it was asked for when the default set changes', async () => {
    search.mockResolvedValue(answer([hit('a.md')]));
    const user = userEvent.setup();
    const { rerender } = open();
    // In the page before there is anything to announce.
    expect(screen.getByRole('status')).toBeEmptyDOMElement();
    await ask(user);
    expect(await screen.findByRole('region', { name: 'docs:default' })).toBeInTheDocument();

    rerender(<CompareSetsModal corpus={corpus} current={set('fine')} candidate={set('titled')} onClose={vi.fn()} />);

    expect(screen.getByRole('region', { name: 'docs:default' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'docs:fine' })).not.toBeInTheDocument();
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
