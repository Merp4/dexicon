import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { api, setToken, type Health, type SearchLogPage, type SearchResult } from './api';
import { pickScope } from './test/scope';

/**
 * The shell's half of keeping the search screen: the store it hands to the screen, and the hand-over from a history row.
 * These render the signed-in app, so deleting either wire fails here.
 */
const health = vi.fn();
const search = vi.fn();
const listSearches = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    health: (...a: unknown[]) => health(...a),
    signOut: vi.fn(),
    listCorpora: vi.fn().mockResolvedValue([
      { id: 'c1', name: 'docs', sources: [], chunkSets: [] },
      { id: 'c2', name: 'books', sources: [], chunkSets: [] },
    ]),
    listJobs: vi.fn().mockResolvedValue([]),
    search: (...a: unknown[]) => search(...a),
    listSearches: (...a: unknown[]) => listSearches(...a),
    fileText: vi.fn(),
  },
  subscribeToProgress: () => () => {},
}));

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getHealthz: async () => ({ data: await api.health() }),
  getApiCorpora: async () => ({ data: await api.listCorpora() }),
  getApiSearches: async (o: { query: unknown }) => ({ data: await api.listSearches(o.query as never) }),
  getApiTokens: async () => ({ data: await api.listTokens() }),
  getApiJobs: async () => ({ data: [] }),
}));

const healthy = {
  status: 'ok',
  qdrant: { endpoint: 'http://qdrant', reachable: true },
  ollama: { endpoint: 'http://ollama', reachable: true, provider: 'ollama', model: 'm', dimensions: 768, error: null },
  corpora: 1, activeJob: null, missingModels: [], changedModels: [], changedFramings: [],
} as unknown as Health;

function answer(query: string): SearchResult {
  return {
    query, mode: 'Hybrid', degraded: false, degradedReason: null,
    scope: [{ id: 'c1', name: 'docs', state: 'Ready' }],
    hits: [{
      corpusId: 'c1', corpusName: 'docs', filePath: 'a.md', startLine: 1, endLine: 2, content: 'passage', score: 0.5,
      location: 'a.md:1-2', symbols: [],
    }],
    tookMs: 2, note: null,
  } as unknown as SearchResult;
}

beforeEach(() => {
  window.location.hash = '';
  vi.clearAllMocks();
  // A queued answer a failed test did not use would otherwise reach the next test.
  vi.mocked(api.listCorpora).mockReset().mockResolvedValue([
    { id: 'c1', name: 'docs', sources: [], chunkSets: [] },
    { id: 'c2', name: 'books', sources: [], chunkSets: [] },
  ] as never);
  health.mockResolvedValue(healthy);
  search.mockImplementation(async (body: { query: string }) => answer(body.query));
  const page: SearchLogPage = {
    items: [{
      id: 1, atUtc: '2026-11-20T09:00:00Z', keyName: 'agent', surface: 'Mcp', corpora: 'docs', mode: 'keyword',
      query: 'from the log', queryChars: 12, hits: 1, topScore: 0.5, tookMs: 3, degraded: false, noted: false, filters: null,
    }],
    nextBefore: null, matching: 1, oldestUtc: '2026-11-19T09:00:00Z',
    settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
  };
  listSearches.mockResolvedValue(page);
  setToken('dxs_a');
});

afterEach(() => setToken(null));

describe('the search screen inside the app', () => {
  it('shows the last query and answer after another screen was open, without searching again', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.type(await screen.findByPlaceholderText(/Ask a question/), 'kept query{Enter}');
    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();

    const nav = () => within(screen.getByRole('navigation'));
    await user.click(nav().getByRole('link', { name: 'Activity' }));
    await waitFor(() => expect(screen.queryByPlaceholderText(/Ask a question/)).not.toBeInTheDocument());
    await user.click(nav().getByRole('link', { name: 'Search' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('kept query');
    expect(screen.getByText('a.md:1-2')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
  });

  it('drops the error of a failed search when the next one starts', async () => {
    search.mockRejectedValueOnce(new Error('first search failed'));
    const user = userEvent.setup();
    render(<App />);
    await user.type(await screen.findByPlaceholderText(/Ask a question/), 'query{Enter}');
    expect(await screen.findByText(/first search failed/)).toBeInTheDocument();

    await user.type(screen.getByPlaceholderText(/Ask a question/), '{Enter}');

    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();
    expect(screen.queryByText(/first search failed/)).not.toBeInTheDocument();
  });

  it('keeps the error of a failed search with the search, and off the other screens', async () => {
    search.mockRejectedValueOnce(new Error('first search failed'));
    const user = userEvent.setup();
    render(<App />);
    await user.type(await screen.findByPlaceholderText(/Ask a question/), 'query{Enter}');
    expect(await screen.findByText(/first search failed/)).toBeInTheDocument();

    await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Activity' }));

    expect(await screen.findByRole('heading', { name: 'Jobs' })).toBeInTheDocument();
    expect(screen.queryByText(/first search failed/)).not.toBeInTheDocument();

    await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Search' }));
    expect(await screen.findByText(/first search failed/)).toBeInTheDocument();
  });

  it('drops the error of one screen when another is opened', async () => {
    listSearches.mockRejectedValue(new Error('history failed'));
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));
    expect(await screen.findByText(/history failed/)).toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: 'Jobs' }));

    expect(await screen.findByRole('heading', { name: 'Jobs' })).toBeInTheDocument();
    expect(screen.queryByText(/history failed/)).not.toBeInTheDocument();
  });

  it('keeps the error of a failed corpus list across screens and a search, until a read succeeds', async () => {
    vi.mocked(api.listCorpora).mockRejectedValueOnce(new Error('list failed'));
    const user = userEvent.setup();
    render(<App />);
    expect(await screen.findByText(/list failed/)).toBeInTheDocument();
    // Found, not read at once: a bare address is redirected to Search, which draws the screen on a later task.
    await user.type(await screen.findByPlaceholderText(/Ask a question/), 'query{Enter}');
    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();
    expect(screen.getByText(/list failed/)).toBeInTheDocument();
    const nav = within(screen.getByRole('navigation'));

    await user.click(nav.getByRole('link', { name: 'Corpora' }));
    expect(await screen.findByRole('heading', { name: 'Corpora' })).toBeInTheDocument();
    expect(screen.getByText(/list failed/)).toBeInTheDocument();

    // Search reads the list on opening, and this read succeeds.
    await user.click(nav.getByRole('link', { name: 'Search' }));
    await waitFor(() => expect(screen.queryByText(/list failed/)).not.toBeInTheDocument());
  });

  it('says on Corpora that the list did not load, and reads it again on request', async () => {
    vi.mocked(api.listCorpora).mockRejectedValueOnce(new Error('list failed')).mockResolvedValue([]);
    const user = userEvent.setup();
    render(<App />);
    expect(await screen.findByText(/list failed/)).toBeInTheDocument();
    expect(screen.queryByText(/No corpora yet/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Dismiss error' }));
    await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Corpora' }));

    expect(await screen.findByText('The corpus list did not load')).toBeInTheDocument();
    expect(screen.queryByText('No corpora yet')).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(await screen.findByText('No corpora yet')).toBeInTheDocument();
  });

  it('does not report a page of older searches that fails after Search history is closed', async () => {
    const page = await listSearches();
    let fail: (e: Error) => void = () => {};
    listSearches.mockReset()
      .mockResolvedValueOnce({ ...page, nextBefore: 1 })
      .mockReturnValueOnce(new Promise((_, reject) => { fail = reject; }));
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));
    await user.click(await screen.findByRole('button', { name: 'Older searches' }));
    expect(listSearches).toHaveBeenCalledTimes(2);

    await user.click(screen.getByRole('tab', { name: 'Jobs' }));
    fail(new Error('older failed'));
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(screen.queryByText(/older failed/)).not.toBeInTheDocument();
  });

  it('runs a history row from Search again in the screen it opens', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('from the log');
    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
    expect(search).toHaveBeenCalledWith({ query: 'from the log', mode: 'keyword', limit: 10, corpus: ['docs'] });
    // The search that ran is in the address, and writing it there did not run it again.
    expect(window.location.hash).toBe('#/search?q=from+the+log&mode=keyword&corpus=docs');
  });

  it('does not run a history row when the corpus list did not load, and says so', async () => {
    // The load at sign-in, the read on opening Search history and the read at the click all fail.
    const failed = new Error('listing failed');
    vi.mocked(api.listCorpora).mockRejectedValueOnce(failed).mockRejectedValueOnce(failed).mockRejectedValueOnce(failed);
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('from the log');
    expect(screen.getByText(/did not load, so the corpora of the original search could not be restored/)).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('decides Search again from a list read at the click, while the read on opening Search history is still out', async () => {
    const both = [{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }, { id: 'c2', name: 'books', sources: [], chunkSets: [] }];
    vi.mocked(api.listCorpora)
      .mockResolvedValueOnce(both as never)
      .mockImplementationOnce(() => new Promise(() => {}))
      .mockResolvedValueOnce([both[1]] as never);
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByText('Search again did not run. The original search used docs, and no corpus or chunk set has that name now. The scope is set to All corpora; check it, then press Search.')).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('does not run a history row when the list read at the click fails, and says so', async () => {
    vi.mocked(api.listCorpora)
      .mockResolvedValueOnce([{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }] as never)
      .mockResolvedValueOnce([{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }] as never)
      .mockRejectedValueOnce(new Error('listing failed'));
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByText(/did not load, so the corpora of the original search could not be restored/)).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('stays on the screen the person opened while the list read of Search again was out', async () => {
    let answerClick: (v: unknown) => void = () => {};
    vi.mocked(api.listCorpora)
      .mockResolvedValueOnce([{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }] as never)
      .mockResolvedValueOnce([{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }] as never)
      .mockImplementationOnce(() => new Promise((resolve) => { answerClick = resolve; }) as never);
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));
    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));
    await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Jobs' }));
    await waitFor(() => expect(window.location.hash).toBe('#/jobs'));

    answerClick([{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }]);
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(window.location.hash).toBe('#/jobs');
    expect(search).not.toHaveBeenCalled();
  });

  it('keeps the newer corpus list when an older read answers after it', async () => {
    const both = [{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }, { id: 'c2', name: 'books', sources: [], chunkSets: [] }];
    let answerFirst: (v: unknown) => void = () => {};
    vi.mocked(api.listCorpora)
      .mockImplementationOnce(() => new Promise((resolve) => { answerFirst = resolve; }) as never)
      .mockResolvedValueOnce([both[1]] as never)
      .mockImplementationOnce(() => new Promise(() => {}));
    const user = userEvent.setup();
    render(<App />);
    const nav = () => within(screen.getByRole('navigation'));
    // The load at sign-in is still out when Search history opens and its read answers.
    window.location.hash = '#/searches';
    await screen.findByRole('button', { name: 'Search again: from the log' });
    expect(api.listCorpora).toHaveBeenCalledTimes(2);
    answerFirst(both);
    await new Promise((resolve) => setTimeout(resolve, 50));

    await user.click(nav().getByRole('link', { name: 'Search' }));
    await user.click(await screen.findByRole('button', { name: /^Corpus scope:/ }));

    expect(await screen.findByRole('menuitemcheckbox', { name: 'books' })).toBeInTheDocument();
    expect(screen.queryByRole('menuitemcheckbox', { name: 'docs' })).not.toBeInTheDocument();
  });

  it('drops a kept scope entry for a corpus deleted while another screen was open', async () => {
    const both = [{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }, { id: 'c2', name: 'books', sources: [], chunkSets: [] }];
    vi.mocked(api.listCorpora).mockResolvedValueOnce(both as never).mockResolvedValueOnce([both[1]] as never);
    const user = userEvent.setup();
    render(<App />);
    await screen.findByRole('button', { name: /^Corpus scope:/ });
    await pickScope(user, 'docs');

    const nav = () => within(screen.getByRole('navigation'));
    await user.click(nav().getByRole('link', { name: 'Activity' }));
    await user.click(nav().getByRole('link', { name: 'Search' }));

    expect(await screen.findByText('docs was removed from the scope: no corpus or chunk set has that name now. The scope is now All corpora.')).toBeInTheDocument();
    expect(api.listCorpora).toHaveBeenCalledTimes(2);
  });

  it('focuses the query box on a slash from another control of the app', async () => {
    const user = userEvent.setup();
    render(<App />);
    const box = await screen.findByPlaceholderText(/Ask a question/);
    within(screen.getByRole('navigation')).getByRole('link', { name: 'Activity' }).focus();
    expect(box).not.toHaveFocus();

    await user.keyboard('/');

    expect(box).toHaveFocus();
  });
});
