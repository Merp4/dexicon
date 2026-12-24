import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { api, setToken, type Health, type SearchLogPage, type SearchResult } from './api';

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
  health.mockResolvedValue(healthy);
  search.mockImplementation(async (body: { query: string }) => answer(body.query));
  const page: SearchLogPage = {
    items: [{
      id: 1, atUtc: '2026-11-20T09:00:00Z', keyName: 'agent', surface: 'Mcp', corpora: 'docs', mode: 'keyword',
      query: 'from the log', queryChars: 12, hits: 1, topScore: 0.5, tookMs: 3, degraded: false, noted: false,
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
    await user.click(nav().getByRole('button', { name: 'Activity' }));
    await waitFor(() => expect(screen.queryByPlaceholderText(/Ask a question/)).not.toBeInTheDocument());
    await user.click(nav().getByRole('button', { name: 'Search' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('kept query');
    expect(screen.getByText('a.md:1-2')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
  });

  it('runs a history row from Search again in the screen it opens', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('from the log');
    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
    expect(search).toHaveBeenCalledWith({ query: 'from the log', mode: 'keyword', limit: 10, corpus: ['docs'] });
    expect(window.location.hash).toBe('#/search');
  });

  it('does not run a history row when the corpus list did not load, and says so', async () => {
    // The load at sign-in and the read on opening Search history both fail.
    vi.mocked(api.listCorpora).mockRejectedValueOnce(new Error('listing failed')).mockRejectedValueOnce(new Error('listing failed'));
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByPlaceholderText(/Ask a question/)).toHaveValue('from the log');
    expect(screen.getByText(/did not load, so the scope of the original search could not be restored/)).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('reads the corpus list again on opening Search history, so a row naming a corpus deleted since is not run', async () => {
    const both = [{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }, { id: 'c2', name: 'books', sources: [], chunkSets: [] }];
    vi.mocked(api.listCorpora).mockResolvedValueOnce(both as never).mockResolvedValueOnce([both[1]] as never);
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'Activity' }));
    await user.click(await screen.findByRole('tab', { name: 'Search history' }));
    await waitFor(() => expect(api.listCorpora).toHaveBeenCalledTimes(2));

    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));

    expect(await screen.findByText('docs is not in the corpus list. The scope is every corpus. Check the scope, then search.')).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(search).not.toHaveBeenCalled();
  });

  it('drops a kept scope entry for a corpus deleted while another screen was open', async () => {
    const both = [{ id: 'c1', name: 'docs', sources: [], chunkSets: [] }, { id: 'c2', name: 'books', sources: [], chunkSets: [] }];
    vi.mocked(api.listCorpora).mockResolvedValueOnce(both as never).mockResolvedValueOnce([both[1]] as never);
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: /^Filters/ }));
    await user.click(await screen.findByRole('checkbox', { name: 'docs' }));

    const nav = () => within(screen.getByRole('navigation'));
    await user.click(nav().getByRole('button', { name: 'Activity' }));
    await user.click(nav().getByRole('button', { name: 'Search' }));

    expect(await screen.findByText('docs is no longer in the corpus list and was left out of the scope. The search covers every corpus.')).toBeInTheDocument();
    expect(api.listCorpora).toHaveBeenCalledTimes(2);
  });

  it('focuses the query box on a slash from another control of the app', async () => {
    const user = userEvent.setup();
    render(<App />);
    const box = await screen.findByPlaceholderText(/Ask a question/);
    within(screen.getByRole('navigation')).getByRole('button', { name: 'Activity' }).focus();
    expect(box).not.toHaveFocus();

    await user.keyboard('/');

    expect(box).toHaveFocus();
  });
});
