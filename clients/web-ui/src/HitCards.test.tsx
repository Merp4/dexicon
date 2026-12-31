import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './SearchView';
import { citationOf, contextBlock } from './hitContext';
import type { Corpus, SearchResult } from './api';

/** What a hit card shows beyond its text, and the block "Copy all as context" puts on the clipboard. */
const search = vi.fn();
const fileText = vi.fn();
const similar = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    search: (...a: unknown[]) => search(...a),
    fileText: (...a: unknown[]) => fileText(...a),
    similar: (...a: unknown[]) => similar(...a),
  },
}));

const corpora = [{ id: 'c1', name: 'docs' }] as Corpus[];

type Hit = SearchResult['hits'][number];

function hit(over: Partial<Hit> = {}): Hit {
  return {
    corpusId: 'c1', corpusName: 'docs', filePath: 'src/Auth/TokenService.cs', startLine: 120, endLine: 168,
    content: 'public async Task RefreshAsync() { }', score: 0.8, location: 'src/Auth/TokenService.cs:120-168',
    language: 'csharp', symbols: [], ...over,
  } as unknown as Hit;
}

function answer(hits: Hit[]): SearchResult {
  return {
    query: 'refresh', mode: 'Hybrid', degraded: false, degradedReason: null,
    scope: [{ id: 'c1', name: 'docs', state: 'Ready' }], hits, tookMs: 5, note: null,
  } as unknown as SearchResult;
}

async function show(hits: Hit[]) {
  search.mockResolvedValue(answer(hits));
  const user = userEvent.setup();
  render(<SearchView corpora={corpora} />);
  await user.type(screen.getByPlaceholderText(/Ask a question/), 'refresh');
  await user.click(screen.getByRole('button', { name: 'Search' }));
  await screen.findAllByRole('article');
  return user;
}

beforeEach(() => vi.clearAllMocks());

describe('a hit card', () => {
  it('shows the chunk index, including the first chunk of a file', async () => {
    await show([hit({ chunkIndex: 0 }), hit({ chunkIndex: 7, startLine: 300, endLine: 340, location: 'src/Auth/TokenService.cs:300-340' })]);

    const [first, second] = screen.getAllByRole('article');
    expect(within(first).getByText('chunk 0')).toBeInTheDocument();
    expect(within(second).getByText('chunk 7')).toBeInTheDocument();
  });

  it('opens the file from the chunk set the hit is named for', async () => {
    fileText.mockReturnValue(new Promise(() => {}));
    const user = await show([hit({ corpusName: 'docs:fine' })]);

    await user.click(screen.getByRole('button', { name: 'Open' }));

    expect(fileText).toHaveBeenCalledWith('c1:fine', 'src/Auth/TokenService.cs');
  });

  it('shows nothing about the chunk when the hit carries no index', async () => {
    await show([hit()]);

    expect(screen.queryByText(/^chunk \d/)).not.toBeInTheDocument();
  });

  it('lists the symbols a hit carries', async () => {
    await show([hit({ symbols: ['TokenService', 'RefreshAsync'] })]);

    const card = screen.getByRole('article');
    expect(within(card).getByText('TokenService')).toBeInTheDocument();
    expect(within(card).getByText('RefreshAsync')).toBeInTheDocument();
  });

  it('lists the other files that hold the text of a hit, and opens one', async () => {
    fileText.mockReturnValue(new Promise(() => {}));
    const place = (filePath: string, sourceRoot: string) => ({
      corpusId: 'c1', corpusName: 'docs', sourceId: 's', sourceRoot, filePath, location: `${filePath}:1-4`, startLine: 1, endLine: 4,
    });
    const user = await show([hit({
      sourceRoot: 'repos/api',
      sameTextAt: [place('a/copy.cs', 'repos/api'), place('copy.cs', 'repos/old'), place('b/copy.cs', 'repos/api'), place('c/copy.cs', 'repos/api')],
    })]);

    const copies = screen.getByRole('list', { name: 'Same text also in' });
    expect(within(copies).getAllByRole('button').map((b) => b.textContent)).toEqual(['a/copy.cs', 'repos/old/copy.cs', 'b/copy.cs']);

    await user.click(screen.getByRole('button', { name: '1 more' }));
    expect(within(copies).getAllByRole('button')).toHaveLength(4);

    await user.click(within(copies).getByRole('button', { name: 'a/copy.cs' }));
    expect(fileText).toHaveBeenCalledWith('c1', 'a/copy.cs');
  });

  it('labels a copy at the workspace root or in another corpus', async () => {
    const copy = { corpusId: 'c1', corpusName: 'docs', sourceId: 's', sourceRoot: '', filePath: 'a.md', location: 'a.md:1', startLine: 1, endLine: 1 };
    await show([hit({ sourceRoot: 'repos/api', sameTextAt: [copy, { ...copy, corpusId: 'c2', corpusName: 'old', sourceRoot: 'repos/api' }] })]);

    const copies = screen.getByRole('list', { name: 'Same text also in' });
    expect(within(copies).getAllByRole('button').map((b) => b.textContent)).toEqual(['/a.md', '[old] a.md']);
  });

  it('says nothing about copies for a hit that has none', async () => {
    await show([hit({ sameTextAt: null })]);

    expect(screen.queryByText('Same text also in')).not.toBeInTheDocument();
  });

  it('shows no symbol row when the list is empty', async () => {
    await show([hit({ symbols: [] })]);

    expect(screen.queryByLabelText('Symbols')).not.toBeInTheDocument();
  });
});

describe('Copy all as context', () => {
  it('names the other files that have a passage', () => {
    const block = contextBlock([hit({
      content: 'x = 1',
      sameTextAt: [{ corpusId: 'c1', filePath: 'a.cs', location: 'a.cs:1', startLine: 1, endLine: 1 }],
    })]);

    expect(block).toContain('\n\nSame text also in: a.cs:1\n\n```');
  });

  it('labels a copy at the workspace root or in another corpus', () => {
    const copy = { corpusId: 'c2', corpusName: 'old', sourceRoot: '', filePath: 'a.cs', location: 'a.cs:1', startLine: 1, endLine: 1 };

    expect(contextBlock([hit({ sourceRoot: 'repos/api', sameTextAt: [copy] })])).toContain('Same text also in: [old] /a.cs:1\n');
  });

  it('puts every shown hit on the clipboard as one Markdown block and says it did', async () => {
    const user = await show([
      hit({ section: null }),
      hit({ filePath: 'docs/guide.md', location: 'docs/guide.md:1-9', language: 'markdown', section: 'Setup', content: 'Install it.' }),
    ]);

    await user.click(screen.getByRole('button', { name: 'Copy all as context' }));

    expect(await screen.findByRole('button', { name: 'Copied' })).toBeInTheDocument();
    const copied = await navigator.clipboard.readText();
    expect(copied).toContain('src/Auth/TokenService.cs:120-168');
    expect(copied).toContain('public async Task RefreshAsync() { }');
    expect(copied).toContain('docs/guide.md:1-9');
    expect(copied).toContain('Setup');
    expect(copied).toContain('Install it.');
  });

  it('is offered only when there are hits', async () => {
    search.mockResolvedValue(answer([]));
    const user = userEvent.setup();
    render(<SearchView corpora={corpora} />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'refresh');
    await user.click(screen.getByRole('button', { name: 'Search' }));

    await screen.findByText('Nothing matched');
    expect(screen.queryByRole('button', { name: 'Copy all as context' })).not.toBeInTheDocument();
  });
});

describe('the context block', () => {
  it('fences each hit with the language, under its citation', () => {
    expect(contextBlock([hit({ content: 'x = 1' })])).toBe(
      '### src/Auth/TokenService.cs:120-168\n\n```csharp\nx = 1\n```\n',
    );
  });

  it('names the section after the citation', () => {
    expect(contextBlock([hit({ section: 'Setup', location: 'a.md:1-2', language: 'markdown', content: 'y' })]))
      .toContain('### a.md:1-2 (Setup)\n');
  });

  it('uses a fence longer than any run of backticks in the text, so the text cannot end it early', () => {
    const block = contextBlock([hit({ content: 'a\n```\nb\n````\nc' })]);

    expect(block).toContain('`````csharp\na\n```\nb\n````\nc\n`````\n');
  });

  it('falls back to the file and lines when a hit has no location', () => {
    expect(contextBlock([hit({ location: undefined })])).toContain('### src/Auth/TokenService.cs:120-168');
  });

  it('leaves an unsafe language name out of the info string', () => {
    expect(contextBlock([hit({ language: 'c`s harp' })])).toContain('\n```\n');
  });

  it('separates hits with a blank line', () => {
    const block = contextBlock([hit({ content: 'one' }), hit({ content: 'two' })]);

    expect(block.split('### ')).toHaveLength(3);
    expect(block).toContain('```\n\n### ');
  });
});

describe('the citation of a hit without a location', () => {
  const base = { filePath: 'src/a.cs', startLine: 5, endLine: 9 };

  it.each([
    ['the lines, when they differ', { ...base }, 'src/a.cs:5-9'],
    ['one number, when the first and last line are the same', { ...base, endLine: 5 }, 'src/a.cs:5'],
    ['the file, when it has no lines', { filePath: 'src/a.cs', startLine: null, endLine: null }, 'src/a.cs'],
    ['the page of a document, by its kind', { filePath: 'books/x.pdf', startLine: 1, endLine: 1, page: 12 }, 'books/x.pdf#page=12'],
    ['the chapter of an epub', { filePath: 'books/X.EPUB', startLine: 1, endLine: 1, page: 3 }, 'books/X.EPUB#chapter=3'],
    ['the slide of a presentation', { filePath: 'talks/y.pptx', startLine: 1, endLine: 1, page: 7 }, 'talks/y.pptx#slide=7'],
    ['the slide of a legacy presentation', { filePath: 'talks/old.ppt', startLine: 1, endLine: 1, page: 2 }, 'talks/old.ppt#slide=2'],
    ['the chapter of an epub on a Windows path', { filePath: 'C:\\x\\a.epub', startLine: 1, endLine: 1, page: 4 }, 'C:\\x\\a.epub#chapter=4'],
    ['page 0', { filePath: 'books/x.pdf', startLine: 1, endLine: 1, page: 0 }, 'books/x.pdf#page=0'],
  ])('is %s', (_name, over, expected) => {
    expect(citationOf({ location: undefined, ...over } as unknown as Parameters<typeof citationOf>[0])).toBe(expected);
  });

  it('is the location when the server gives one', () => {
    expect(citationOf({ ...base, location: 'src/a.cs:5-9' } as unknown as Parameters<typeof citationOf>[0])).toBe('src/a.cs:5-9');
  });
});

describe('More like this', () => {
  const passage = () => hit({ chunkIndex: 3, sourceId: 's1' });

  const closest = () => ({
    passage: passage(),
    hits: [hit({ filePath: 'docs/tokens.md', location: 'docs/tokens.md:4-9', startLine: 4, endLine: 9, chunkIndex: 1, score: 0.87, content: 'Tokens are renewed early.' })],
    scope: [{ id: 'c1', name: 'docs', state: 'Ready' }], tookMs: 3, note: null,
  });

  it('asks for the passages closest to the hit, in the corpora searched, and lists them with their similarity', async () => {
    similar.mockResolvedValue(closest());
    const user = await show([passage()]);

    await user.click(screen.getByRole('button', { name: 'More like this' }));

    const list = await screen.findByRole('region', { name: 'More like this' });
    expect(await within(list).findByText('docs/tokens.md:4-9')).toBeInTheDocument();
    expect(within(list).getByText('similarity 0.87')).toBeInTheDocument();
    expect(similar).toHaveBeenCalledWith(expect.objectContaining({
      corpus: 'c1', sourceId: 's1', filePath: 'src/Auth/TokenService.cs', chunkIndex: 3, searchCorpora: ['c1'],
    }));
  });

  it('opens a listed passage at its lines', async () => {
    similar.mockResolvedValue(closest());
    fileText.mockReturnValue(new Promise(() => {}));
    const user = await show([passage()]);
    await user.click(screen.getByRole('button', { name: 'More like this' }));

    await user.click(await screen.findByRole('button', { name: 'Open docs/tokens.md:4-9' }));

    expect(fileText).toHaveBeenCalledWith('c1', 'docs/tokens.md');
  });

  it('closes on a second press', async () => {
    similar.mockResolvedValue(closest());
    const user = await show([passage()]);
    const button = screen.getByRole('button', { name: 'More like this' });
    await user.click(button);
    await screen.findByRole('region', { name: 'More like this' });

    await user.click(button);

    expect(screen.queryByRole('region', { name: 'More like this' })).not.toBeInTheDocument();
    expect(button).toHaveAttribute('aria-expanded', 'false');
  });

  it('shows the server message when the passage cannot be found', async () => {
    similar.mockRejectedValue(new Error('That passage is no longer in the index. Search again.'));
    const user = await show([passage()]);

    await user.click(screen.getByRole('button', { name: 'More like this' }));

    expect(await screen.findByText(/no longer in the index/)).toBeInTheDocument();
  });

  it('closes when its error is dismissed', async () => {
    similar.mockRejectedValue(new Error('That passage is no longer in the index. Search again.'));
    const user = await show([passage()]);
    await user.click(screen.getByRole('button', { name: 'More like this' }));
    await screen.findByText(/no longer in the index/);

    await user.click(screen.getByRole('button', { name: /dismiss/i }));

    expect(screen.queryByRole('region', { name: 'More like this' })).not.toBeInTheDocument();
  });

  it('names the chunk set of a hit that came from one', async () => {
    similar.mockResolvedValue(closest());
    const user = await show([hit({ chunkIndex: 3, corpusName: 'docs:fine' })]);

    await user.click(screen.getByRole('button', { name: 'More like this' }));

    expect(similar).toHaveBeenCalledWith(expect.objectContaining({ corpus: 'c1:fine' }));
  });

  it('is not offered for a hit that names no chunk', async () => {
    await show([hit()]);

    expect(screen.queryByRole('button', { name: 'More like this' })).not.toBeInTheDocument();
  });
});
