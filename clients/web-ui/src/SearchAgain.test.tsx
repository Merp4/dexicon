import { act, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { StrictMode, useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './SearchView';
import { SearchesView } from './Searches';
import { useSearchStore } from './searchStore';
import { canSearchAgain, draftFromLog, filterLabels, limitOptions, toRequest } from './searchState';
import { api } from './api';
import type { Corpus, SearchLogItem, SearchLogPage, SearchResult } from './api';
import { pickScope, scopeControl } from './test/scope';
import { renderWithQuery } from './test/query';

/**
 * Searching again from the log: the row's text, scope, mode, limit and filters go into the form,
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

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getApiSearches: async (o: { query: unknown }) => ({ data: await api.listSearches(o.query as never) }),
  getApiTokens: async () => ({ data: await api.listTokens() }),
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
    degraded: false, noted: false, filters: null, ...over,
  };
}

const answered = {
  query: 'how are keys stored', mode: 'Semantic', degraded: false, degradedReason: null,
  scope: [], hits: [], tookMs: 1, note: null,
} as unknown as SearchResult;

describe('the form a log row stands for', () => {
  it('takes the text, the scope and the mode', () => {
    const { draft, scopeNotice } = draftFromLog(row(), corpora);
    expect(draft).toMatchObject({ query: 'how are keys stored', mode: 'semantic', scope: ['docs', 'books'] });
    expect(scopeNotice).toBeNull();
  });

  it('leaves the scope open when the row names every corpus, which is what no scope resolves to', () => {
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs,notes,books' }), corpora);
    expect(draft.scope).toEqual([]);
    expect(scopeNotice).toBeNull();
  });

  it('keeps a chunk set other than the default', () => {
    expect(draftFromLog(row({ corpora: 'notes:fine' }), corpora).draft.scope).toEqual(['notes:fine']);
    // The set was promoted since: its corpus is what searches it now.
    expect(draftFromLog(row({ corpora: 'notes:default' }), corpora)).toMatchObject({ draft: { scope: ['notes'] }, scopeNotice: null });
    // A search of two sets that are one now would answer a narrower question, so it waits.
    expect(draftFromLog(row({ corpora: 'docs,notes,notes:default,books' }), corpora).draft.scope).toHaveLength(3);
    const both = draftFromLog(row({ corpora: 'docs,notes,notes:default' }), corpora);
    expect(both.draft.scope).toEqual(['docs', 'notes']);
    expect(both.scopeNotice).toBe('Search again did not run. The original search used a corpus and one of its other chunk sets. That chunk set is now the default of the corpus, so the scope lists it once. To search the old default set as well, tick it in Corpus scope if it still exists. The scope is set to docs, notes; check it, then press Search.');
  });

  it('keeps the entries that are listed and says which are not, so the search is not run for the person', () => {
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs,gone' }), corpora);
    expect(draft.scope).toEqual(['docs']);
    expect(scopeNotice).toBe('Search again did not run. The original search used gone, and no corpus or chunk set has that name now. The scope is set to docs; check it, then press Search.');

    const none = draftFromLog(row({ corpora: 'gone' }), corpora);
    expect(none.draft.scope).toEqual([]);
    expect(none.scopeNotice).toContain('The scope is set to All corpora');
  });

  it('says the log cut the list, and keeps the entries before the cut', () => {
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs,notes,…' }), corpora);
    expect(draft.scope).toEqual(['docs', 'notes']);
    expect(scopeNotice).toBe("Search again did not run. The search log holds only part of the original search's corpus list. The scope is set to docs, notes; check it, then press Search.");
  });

  it('says so when the cut leaves nothing that is listed', () => {
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'a-name-cut-in-the-mid…' }), corpora);
    expect(draft.scope).toEqual([]);
    expect(scopeNotice).toContain('The scope is set to All corpora');
  });

  it('is cut only by a trailing ",…", so a "…" inside a name is part of the name', () => {
    const list = [{ id: 'c9', name: 'what…', chunkSets: [{ name: 'default', isDefault: true }] }, ...corpora] as unknown as Corpus[];
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'what…,docs' }), list);
    expect(draft.scope).toEqual(['what…', 'docs']);
    expect(scopeNotice).toBeNull();
  });

  describe('a listed name that is the start of another', () => {
    const list = ['docs', 'docs2', 'notes'].map((name, i) => (
      { id: `c${i}`, name, chunkSets: [{ name: 'default', isDefault: true }] }
    )) as unknown as Corpus[];

    it('reads the longer name as itself', () => {
      const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs2' }), list);
      expect(draft.scope).toEqual(['docs2']);
      expect(scopeNotice).toBeNull();
    });

    it('reads both names when both are logged', () => {
      const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs,docs2' }), list);
      expect(draft.scope).toEqual(['docs', 'docs2']);
      expect(scopeNotice).toBeNull();
    });

    it('does not take a listed name from the start of an unlisted one', () => {
      const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs3' }), list);
      expect(draft.scope).toEqual([]);
      expect(scopeNotice).toBe('Search again did not run. The original search used docs3, and no corpus or chunk set has that name now. The scope is set to All corpora; check it, then press Search.');
    });
  });

  it('reads a name that holds a comma as one name, longest first', () => {
    const list = [
      { id: 'c1', name: 'a', chunkSets: [{ name: 'default', isDefault: true }] },
      { id: 'c2', name: 'a,b', chunkSets: [{ name: 'default', isDefault: true }] },
      { id: 'c3', name: 'c', chunkSets: [{ name: 'default', isDefault: true }] },
      { id: 'c4', name: 'd', chunkSets: [{ name: 'default', isDefault: true }] },
    ] as unknown as Corpus[];
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'a,b,c' }), list);
    expect(draft.scope).toEqual(['a,b', 'c']);
    expect(scopeNotice).toBeNull();
  });

  it('treats a name that ends in ",…" as a name when the whole list reads as listed names', () => {
    const list = [
      { id: 'c1', name: 'docs', chunkSets: [{ name: 'default', isDefault: true }] },
      { id: 'c2', name: 'x,…', chunkSets: [{ name: 'default', isDefault: true }] },
      { id: 'c3', name: 'y', chunkSets: [{ name: 'default', isDefault: true }] },
    ] as unknown as Corpus[];
    const { draft, scopeNotice } = draftFromLog(row({ corpora: 'docs,x,…' }), list);
    expect(draft.scope).toEqual(['docs', 'x,…']);
    expect(scopeNotice).toBeNull();
  });

  it('leaves the scope open and says so when the corpus list did not load', () => {
    const { draft, scopeNotice } = draftFromLog(row(), [], false);
    expect(draft.scope).toEqual([]);
    expect(scopeNotice).toContain('did not load');
  });

  it('uses the default mode for a degraded search, whose logged mode is the one it fell back to', () => {
    expect(draftFromLog(row({ mode: 'keyword', degraded: true }), corpora).draft.mode).toBe('hybrid');
  });

  it('sets no filter for a row from before the log recorded them', () => {
    const { draft } = draftFromLog(row(), corpora);
    expect(draft).toMatchObject({
      pathPrefix: '', source: '', language: '', symbol: '', phrase: '', maxChars: '', distinctTitles: null, section: ':any',
    });
  });

  it('restores the limit and the filters', () => {
    const { draft, scopeNotice } = draftFromLog(row({ filters: {
      limit: 7, pathPrefix: 'src/Auth', source: 'manuals', language: 'csharp', symbol: 'Bar', phrase: 'exact words',
      distinctTitles: false, cut: false,
    } }), corpora);
    expect(draft).toMatchObject({
      limit: 7, pathPrefix: 'src/Auth', source: 'manuals', language: 'csharp', symbol: 'Bar', phrase: 'exact words',
      distinctTitles: false, section: ':any',
    });
    expect(scopeNotice).toBeNull();
  });

  it('restores a commit section when the scope has a commit history, and otherwise waits and says why', () => {
    const history = [
      ...corpora, { id: 'h', name: 'log', chunkSets: [{ name: 'default', isDefault: true }], sources: [{ kind: 'githistory' }] },
    ] as unknown as Corpus[];
    const filters = { limit: 10, section: 'diff', distinctTitles: true, cut: false };
    expect(draftFromLog(row({ corpora: 'log', filters }), history)).toMatchObject({ draft: { section: 'diff' }, scopeNotice: null });

    const elsewhere = draftFromLog(row({ corpora: 'docs', filters }), history);
    // Held for when a corpus with a history is ticked, and not sent until then.
    expect(elsewhere.draft.section).toBe('diff');
    expect(toRequest(elsewhere.draft, history)).not.toHaveProperty('section');
    expect(toRequest({ ...elsewhere.draft, scope: ['log'] }, history)).toMatchObject({ section: 'diff' });
    expect(elsewhere.scopeNotice).toContain('the section "diff", which applies only when the scope has a commit history');

    const heading = draftFromLog(row({ corpora: 'log', filters: { ...filters, section: 'Upgrading' } }), history);
    expect(heading.draft.section).toBe(':any');
    expect(heading.scopeNotice).toContain('the section "Upgrading", which this form cannot set');
  });

  it('offers a logged limit beside the usual ones', () => {
    expect(limitOptions(10)).toEqual([5, 10, 20, 50]);
    expect(limitOptions(7)).toEqual([5, 7, 10, 20, 50]);
  });

  it('lists only the filters that were set', () => {
    expect(filterLabels(undefined)).toEqual(['filters not recorded']);
    expect(filterLabels({ limit: 5, distinctTitles: true, cut: false })).toEqual([]);
    expect(filterLabels({ limit: 5, pathPrefix: 'src', section: 'diff', distinctTitles: false, cut: true }))
      .toEqual(['path: src', 'section: diff', 'every copy of a document', 'some filter text was shortened']);
  });

  it('allows the action only for whole stored text', () => {
    expect(canSearchAgain({ query: 'abc', queryChars: 3, filters: { limit: 5, distinctTitles: true, cut: true } })).toBe(false);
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
          onSearchAgain={(r) => {
            const { draft, scopeNotice } = draftFromLog(r, corpora);
            store.searchAgain(draft, scopeNotice);
            setView('search');
          }}
        />
      )}
      {view === 'search' && <SearchView corpora={corpora} store={store} />}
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
    renderWithQuery(<Shell />);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('how are keys stored');
    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
    expect(search).toHaveBeenCalledWith({
      query: 'how are keys stored', mode: 'semantic', limit: 10, corpus: ['docs', 'books'],
    });
  });

  it('shows the filters under the query and searches with them', async () => {
    listed({ filters: { limit: 7, pathPrefix: 'src/Auth', distinctTitles: true, cut: false } });
    const user = userEvent.setup();
    renderWithQuery(<Shell />);
    expect(await screen.findByText('path: src/Auth')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Search again/ }));

    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
    expect(search).toHaveBeenCalledWith({
      query: 'how are keys stored', mode: 'semantic', limit: 7, corpus: ['docs', 'books'], pathPrefix: 'src/Auth',
    });
    expect(screen.getByRole('combobox', { name: 'Result limit' })).toHaveTextContent('7 results');
  });

  it('does not run again when the screen is left and opened by hand', async () => {
    const user = userEvent.setup();
    renderWithQuery(<Shell />);
    await user.click(await screen.findByRole('button', { name: /^Search again/ }));
    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));

    await user.click(screen.getByRole('button', { name: 'To history' }));
    await user.click(screen.getByRole('button', { name: 'To search' }));

    expect(search).toHaveBeenCalledTimes(1);
  });

  it('runs it once under StrictMode, which repeats an effect when a screen opens in development', async () => {
    const user = userEvent.setup();
    renderWithQuery(<StrictMode><Shell /></StrictMode>);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    await vi.waitFor(() => expect(search).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).toHaveBeenCalledTimes(1);
  });

  /** The history lists this row instead of the usual one. */
  function listed(over: Partial<SearchLogItem>) {
    listSearches.mockResolvedValue({
      items: [row(over)], nextBefore: null, matching: 1, oldestUtc: '2026-11-19T09:00:00Z',
      settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
    } satisfies SearchLogPage);
  }

  it('does not run a scope the log cut, and says what is missing', async () => {
    listed({ corpora: 'docs,notes,…' });
    const user = userEvent.setup();
    renderWithQuery(<Shell />);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('how are keys stored');
    expect(screen.getByRole('status')).toHaveTextContent('The search log holds only part of');
    expect(scopeControl()).toHaveTextContent('2 corpora');
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('does not run a scope that names a corpus no longer listed, and names it', async () => {
    listed({ corpora: 'docs,gone' });
    const user = userEvent.setup();
    renderWithQuery(<Shell />);

    await user.click(await screen.findByRole('button', { name: /^Search again/ }));

    expect(await screen.findByRole('status')).toHaveTextContent('used gone, and no corpus or chunk set has that name now');
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('searches with the entries that matched once the person presses Search, and drops the notice', async () => {
    listed({ corpora: 'docs,gone' });
    const user = userEvent.setup();
    renderWithQuery(<Shell />);
    await user.click(await screen.findByRole('button', { name: /^Search again/ }));
    await screen.findByRole('status');

    await user.click(screen.getByRole('button', { name: 'Search' }));

    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
    expect(search.mock.calls[0][0]).toMatchObject({ corpus: ['docs'] });
    expect(screen.queryByText(/has that name now/)).not.toBeInTheDocument();
  });

  it('drops the notice when the person changes the scope', async () => {
    listed({ corpora: 'docs,gone' });
    const user = userEvent.setup();
    renderWithQuery(<Shell />);
    await user.click(await screen.findByRole('button', { name: /^Search again/ }));
    await screen.findByRole('status');

    await pickScope(user, 'books');

    expect(screen.queryByText(/has that name now/)).not.toBeInTheDocument();
  });

  describe('while an earlier search is still running', () => {
    /** An answer that is held until the test releases it. */
    function held() {
      let release!: (r: SearchResult) => void;
      const promise = new Promise<SearchResult>((resolve) => { release = resolve; });
      return { promise, release };
    }

    function found(path: string): SearchResult {
      return {
        ...answered,
        hits: [{
          corpusId: 'c1', corpusName: 'docs', filePath: path, startLine: 1, endLine: 2, content: `text of ${path}`, score: 0.5,
          location: `${path}:1-2`, symbols: [],
        }],
      } as unknown as SearchResult;
    }

    it('drops its answer and its busy state when Search again replaces the form with one that is not run', async () => {
      listSearches.mockResolvedValue({
        items: [row(), row({ id: 2, corpora: 'docs,gone', query: 'second question', queryChars: 15 })],
        nextBefore: null, matching: 2, oldestUtc: '2026-11-19T09:00:00Z',
        settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
      } satisfies SearchLogPage);
      const first = held();
      search.mockReturnValueOnce(first.promise);
      const user = userEvent.setup();
      renderWithQuery(<Shell />);

      await user.click(await screen.findByRole('button', { name: 'Search again: how are keys stored' }));
      await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
      await user.click(screen.getByRole('button', { name: 'To history' }));
      await user.click(await screen.findByRole('button', { name: 'Search again: second question' }));

      expect(await screen.findByRole('status')).toHaveTextContent('used gone, and no corpus or chunk set has that name now');
      expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();

      await act(async () => { first.release(found('first.md')); });

      expect(screen.queryByText('first.md:1-2')).not.toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();
      expect(search).toHaveBeenCalledTimes(1);
    });

    it('stays busy when an earlier search answers before the latest one', async () => {
      const first = held();
      const second = held();
      search.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
      const user = userEvent.setup();
      renderWithQuery(<Shell />);
      await user.click(await screen.findByRole('button', { name: 'To search' }));

      await user.type(screen.getByPlaceholderText(/Ask a question/), 'question{Enter}');
      await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1));
      await user.type(screen.getByPlaceholderText(/Ask a question/), '{Enter}');
      await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(2));
      expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled();

      await act(async () => { first.release(found('first.md')); });

      expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled();
      expect(screen.queryByText('first.md:1-2')).not.toBeInTheDocument();

      await act(async () => { second.release(found('second.md')); });

      expect(await screen.findByText('second.md:1-2')).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();
      expect(screen.queryByText('first.md:1-2')).not.toBeInTheDocument();
    });
  });
});
