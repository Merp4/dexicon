import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { StrictMode, useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import { SearchesView } from './Searches';
import { useSearchStore } from './searchStore';
import { canSearchAgain, draftFromLog } from './searchState';
import type { Corpus, SearchLogItem, SearchLogPage, SearchResult } from './api';

/**
 * Searching again from the log: the row's text, scope and mode go into the form, every other filter is at its default,
 * and the search runs once.
 */
const search = vi.fn();
const listSearches = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    search: (...a: unknown[]) => search(...a),
    listSearches: (...a: unknown[]) => listSearches(...a),
    fileText: vi.fn(),
  },
}));

const corpora = [
  { id: 'c1', name: 'docs', chunkSets: [{ name: 'default', isDefault: true }] },
  { id: 'c2', name: 'notes', chunkSets: [{ name: 'default', isDefault: true }, { name: 'fine', isDefault: false }] },
  { id: 'c3', name: 'books', chunkSets: [{ name: 'default', isDefault: true }] },
] as unknown as Corpus[];

function row(over: Partial<SearchLogItem> = {}): SearchLogItem {
  return {
    id: 1, atUtc: '2026-11-20T09:00:00Z', keyName: 'agent', surface: 'Mcp', corpora: 'docs,books',
    mode: 'semantic', query: 'how are keys stored', queryChars: 19, hits: 3, topScore: 0.8, tookMs: 4,
    degraded: false, noted: false, ...over,
  };
}

const answered = {
  query: 'how are keys stored', mode: 'Semantic', degraded: false, degradedReason: null,
  scope: [], hits: [], tookMs: 1, note: null,
} as unknown as SearchResult;

describe('the form a log row stands for', () => {
  it('takes the text, the scope and the mode', () => {
    const draft = draftFromLog(row(), corpora);
    expect(draft).toMatchObject({ query: 'how are keys stored', mode: 'semantic', scope: ['docs', 'books'] });
  });

  it('leaves the scope open when the row names every corpus, which is what no scope resolves to', () => {
    expect(draftFromLog(row({ corpora: 'docs,notes,books' }), corpora).scope).toEqual([]);
  });

  it('keeps a chunk set other than the default', () => {
    expect(draftFromLog(row({ corpora: 'notes:fine' }), corpora).scope).toEqual(['notes:fine']);
  });

  it('drops a corpus that no longer exists, and leaves the scope open when none is left', () => {
    expect(draftFromLog(row({ corpora: 'docs,gone' }), corpora).scope).toEqual(['docs']);
    expect(draftFromLog(row({ corpora: 'gone' }), corpora).scope).toEqual([]);
  });

  it('leaves the scope open when the log cut the list', () => {
    expect(draftFromLog(row({ corpora: 'docs,notes,…' }), corpora).scope).toEqual([]);
  });

  it('uses the default mode for a degraded search, whose logged mode is the one it fell back to', () => {
    expect(draftFromLog(row({ mode: 'keyword', degraded: true }), corpora).mode).toBe('hybrid');
  });

  it('sets no filter the log does not record', () => {
    const draft = draftFromLog(row(), corpora);
    expect(draft).toMatchObject({
      pathPrefix: '', source: '', language: '', symbol: '', phrase: '', maxChars: '', distinctTitles: null, section: ':any',
    });
  });

  it('allows the action only for whole stored text', () => {
    expect(canSearchAgain({ query: 'abc', queryChars: 3 })).toBe(true);
    expect(canSearchAgain({ query: 'abc', queryChars: 400 })).toBe(false);
    expect(canSearchAgain({ query: null, queryChars: 3 })).toBe(false);
    expect(canSearchAgain({ query: '  ', queryChars: 2 })).toBe(false);
  });
});

/** The shell's part: both screens, one store, and the hand-over a row makes. */
function Shell() {
  const store = useSearchStore();
  const [view, setView] = useState<'search' | 'searches'>('searches');

  return (
    <>
      <button onClick={() => setView('search')}>To search</button>
      <button onClick={() => setView('searches')}>To history</button>
      {view === 'searches' && (
        <SearchesView
          onError={vi.fn()}
          onSearchAgain={(r) => { store.searchAgain(draftFromLog(r, corpora)); setView('search'); }}
        />
      )}
      {view === 'search' && <SearchView corpora={corpora} onError={vi.fn()} store={store} />}
    </>
  );
}

beforeEach(() => {
  vi.clearAllMocks();
  search.mockResolvedValue(answered);
  const page: SearchLogPage = {
    items: [row()], nextBefore: null, matching: 1, oldestUtc: '2026-11-19T09:00:00Z',
    settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
  };
  listSearches.mockResolvedValue(page);
});

describe('searching again', () => {
  it('opens Search with the row and runs it once', async () => {
    const user = userEvent.setup();
    render(<Shell />);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('how are keys stored');
    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
    expect(search).toHaveBeenCalledWith({
      query: 'how are keys stored', mode: 'semantic', limit: 10, corpus: ['docs', 'books'],
    });
  });

  it('does not run again when the screen is left and opened by hand', async () => {
    const user = userEvent.setup();
    render(<Shell />);
    await user.click(await screen.findByRole('button', { name: /^Search again/ }));
    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));

    await user.click(screen.getByRole('button', { name: 'To history' }));
    await user.click(screen.getByRole('button', { name: 'To search' }));

    expect(search).toHaveBeenCalledTimes(1);
  });

  it('runs it once under StrictMode, which repeats an effect when a screen opens in development', async () => {
    const user = userEvent.setup();
    render(<StrictMode><Shell /></StrictMode>);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    await vi.waitFor(() => expect(search).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).toHaveBeenCalledTimes(1);
  });
});
