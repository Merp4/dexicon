import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import { contextBlock } from './hitContext';
import type { Corpus, SearchResult } from './api';

/** What a hit card shows beyond its text, and the block "Copy all as context" puts on the clipboard. */
const search = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: { search: (...a: unknown[]) => search(...a), fileText: vi.fn() },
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
  render(<SearchView corpora={corpora} onError={vi.fn()} />);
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

  it('shows no symbol row when the list is empty', async () => {
    await show([hit({ symbols: [] })]);

    expect(screen.queryByLabelText('Symbols')).not.toBeInTheDocument();
  });
});

describe('Copy all as context', () => {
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
    render(<SearchView corpora={corpora} onError={vi.fn()} />);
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
