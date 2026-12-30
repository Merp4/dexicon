import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { api, setToken, type Health, type SearchLogPage, type SearchResult } from './api';
import { pickScope } from './test/scope';

/**
 * What a link restores. Each test opens the app at an address, or checks the address the app wrote for what is on the screen.
 */
const health = vi.fn();
const search = vi.fn();
const listSearches = vi.fn();
const fileText = vi.fn();
const signIn = vi.fn();
const listProposals = vi.fn();
const listDocuments = vi.fn();
const documentText = vi.fn();
const getCorpus = vi.fn();
const listFiles = vi.fn();
const createCorpus = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    health: (...a: unknown[]) => health(...a),
    signIn: (...a: unknown[]) => signIn(...a),
    signOut: vi.fn(),
    listCorpora: vi.fn(),
    listJobs: vi.fn().mockResolvedValue([]),
    search: (...a: unknown[]) => search(...a),
    listSearches: (...a: unknown[]) => listSearches(...a),
    fileText: (...a: unknown[]) => fileText(...a),
    listProposals: (...a: unknown[]) => listProposals(...a),
    listConfigRequests: vi.fn().mockResolvedValue([]),
    listDocuments: (...a: unknown[]) => listDocuments(...a),
    documentText: (...a: unknown[]) => documentText(...a),
    getCorpus: (...a: unknown[]) => getCorpus(...a),
    listFiles: (...a: unknown[]) => listFiles(...a),
    createCorpus: (...a: unknown[]) => createCorpus(...a),
    browse: vi.fn().mockResolvedValue({ path: '', entries: [], parent: null }),
    listEmbeddingModels: vi.fn().mockResolvedValue([]),
    coverage: vi.fn().mockResolvedValue({ gaps: [] }),
    listTokens: vi.fn().mockResolvedValue([]),
  },
  subscribeToProgress: () => () => {},
}));

vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getHealthz: async () => ({ data: await api.health() }),
  getApiCorpora: async () => ({ data: await api.listCorpora() }),
  getApiSearches: async (o: { query: unknown }) => ({ data: await api.listSearches(o.query as never) }),
  getApiTokens: async () => ({ data: await api.listTokens() }),
  getApiJobs: async () => ({ data: [] }),
  getApiProposals: async (o: { query: { decided: boolean } }) => ({ data: await api.listProposals(o.query.decided) }),
  getApiConfigRequests: async (o: { query: { decided: boolean } }) => ({ data: await api.listConfigRequests(o.query.decided) }),
}));

const healthy = {
  status: 'ok',
  qdrant: { endpoint: 'http://qdrant', reachable: true },
  ollama: { endpoint: 'http://ollama', reachable: true, provider: 'ollama', model: 'm', dimensions: 768, error: null },
  corpora: 2, activeJob: null, missingModels: [], changedModels: [], changedFramings: [],
} as unknown as Health;

const corpus = (id: string, name: string) => ({
  id, name, state: 'ready', description: null, lastIndexedUtc: null, fileCount: 0, chunkCount: 0,
  pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
});

function answer(query: string): SearchResult {
  return {
    query, mode: 'Hybrid', degraded: false, degradedReason: null,
    scope: [{ id: 'c1', name: 'docs', state: 'Ready' }],
    hits: [{
      corpusId: 'c1', corpusName: 'docs', filePath: 'a.md', startLine: 1, endLine: 2, content: `passage for ${query}`,
      score: 0.5, location: `${query}.md:1-2`, symbols: [],
    }],
    tookMs: 2, note: null,
  } as unknown as SearchResult;
}

const box = () => screen.findByPlaceholderText(/Ask a question/);
const nav = () => within(screen.getByRole('navigation'));
const asked = () => search.mock.calls.map(([body]) => (body as { query: string }).query);
/** Back, as the browser does it: the address changes on a later task. */
const back = () => act(async () => { window.history.back(); await new Promise((r) => setTimeout(r, 30)); });

beforeEach(() => {
  window.location.hash = '';
  vi.clearAllMocks();
  vi.mocked(api.listCorpora).mockReset().mockResolvedValue([corpus('c1', 'docs'), corpus('c2', 'books')] as never);
  health.mockResolvedValue(healthy);
  search.mockImplementation(async (body: { query: string }) => answer(body.query));
  listSearches.mockResolvedValue({
    items: [], nextBefore: null, matching: 0, oldestUtc: null,
    settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
  } as SearchLogPage);
  fileText.mockResolvedValue({
    corpus: 'docs', chunkSet: 'default', path: 'a.md', startLine: 1, endLine: 2, gaps: 0, truncated: false,
    text: 'first line\nsecond line', offset: 0, totalChars: 22, nextOffset: null,
  });
  listProposals.mockResolvedValue([]);
  listDocuments.mockResolvedValue([{
    sha256: 'abc123', title: 'Moby-Dick', originalFileName: 'moby.epub', mediaType: 'application/epub+zip',
    sizeBytes: 10, extractedChars: 10, extractor: 'epub', emptyReason: null, attachments: [],
  }]);
  documentText.mockResolvedValue({ extractedUtc: '2026-11-19T09:00:00Z', extractor: 'epub', extractedChars: 16, emptyReason: null, preview: 'Call me Ishmael.' });
  getCorpus.mockResolvedValue(corpus('c1', 'docs'));
  listFiles.mockResolvedValue({ files: [], total: 0, chunkSet: 'default' });
  setToken('dxs_a');
});

afterEach(() => setToken(null));

describe('a search link', () => {
  it('fills the form and runs the search it names, once', async () => {
    window.location.hash = '#/search?q=from+a+link&mode=keyword&corpus=docs&limit=5&path=src&copies=all';
    render(<App />);

    expect(await screen.findByText('from a link.md:1-2')).toBeInTheDocument();
    expect(await box()).toHaveValue('from a link');
    expect(search).toHaveBeenCalledTimes(1);
    expect(search).toHaveBeenCalledWith({
      query: 'from a link', mode: 'keyword', limit: 5, corpus: ['docs'], pathPrefix: 'src', distinctTitles: false,
    });
  });

  it('does not run when it names a corpus that is not there, and says so', async () => {
    window.location.hash = '#/search?q=secrets&corpus=gone';
    render(<App />);

    expect(await screen.findByText(/The search in this link did not run. The corpus list has no corpus or chunk set named gone/))
      .toBeInTheDocument();
    expect(await box()).toHaveValue('secrets');
    expect(search).not.toHaveBeenCalled();
  });

  it.each([
    ['diff', 'which applies only when the scope has a commit history'],
    ['footnotes', 'which this form cannot set'],
  ])('does not run without the section %s that it names', async (section, reason) => {
    window.location.hash = `#/search?q=x&section=${section}`;
    render(<App />);

    expect(await screen.findByText(new RegExp(`did not run. It is limited to the section "${section}", ${reason}`)))
      .toBeInTheDocument();
    expect(search).not.toHaveBeenCalled();
  });

  it('is written without a section that the search did not send', async () => {
    vi.mocked(api.listCorpora).mockResolvedValue([
      { ...corpus('c1', 'docs'), sources: [] },
      { ...corpus('c2', 'log'), sources: [{ kind: 'githistory', rootPath: '' }] },
    ] as never);
    window.location.hash = '#/search?q=x&corpus=log&section=diff';
    const user = userEvent.setup();
    render(<App />);
    await screen.findByText('x.md:1-2');

    await pickScope(user, 'log');
    await pickScope(user, 'docs');
    await user.type(await box(), '{Enter}');

    await waitFor(() => expect(search).toHaveBeenCalledTimes(2));
    expect(search.mock.calls[1][0]).not.toHaveProperty('section');
    expect(window.location.hash).toBe('#/search?q=x&corpus=docs');
  });

  it('keeps a file open when the search it ran is rewritten in the address', async () => {
    vi.mocked(api.listCorpora).mockResolvedValue([
      { ...corpus('c1', 'docs'), chunkSets: [{ name: 'fine', isDefault: true }] },
    ] as never);
    window.location.hash = '#/search?q=x&corpus=docs%3Afine&file=a.md&in=c1';
    render(<App />);

    await waitFor(() => expect(window.location.hash).toBe('#/search?q=x&corpus=docs&file=a.md&in=c1'));
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
  });

  it('runs after signing in, when it was opened signed out', async () => {
    setToken(null);
    signIn.mockResolvedValue({ token: 'dxs_b' });
    window.location.hash = '#/search?q=sent+to+me';
    const user = userEvent.setup();
    render(<App />);
    await user.type(screen.getByLabelText('Admin password'), 'pw');
    await user.click(screen.getByRole('button', { name: 'Continue' }));

    expect(await screen.findByText('sent to me.md:1-2')).toBeInTheDocument();
    expect(asked()).toEqual(['sent to me']);
  });

  it('is dropped by signing out, so the next sign-in does not run it', async () => {
    signIn.mockResolvedValue({ token: 'dxs_b' });
    window.location.hash = '#/search?q=mine';
    const user = userEvent.setup();
    render(<App />);
    await screen.findByText('mine.md:1-2');

    await user.click(screen.getByRole('button', { name: /sign out/i }));
    expect(window.location.hash).toBe('#/search');
    await user.type(await screen.findByLabelText('Admin password'), 'pw');
    await user.click(screen.getByRole('button', { name: 'Continue' }));

    expect(await box()).toHaveValue('');
    expect(asked()).toEqual(['mine']);
  });

  it('is written for each search run, so Back returns to the one before', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.type(await box(), 'first{Enter}');
    await screen.findByText('first.md:1-2');
    await user.clear(await box());
    await user.type(await box(), 'second{Enter}');
    await screen.findByText('second.md:1-2');
    expect(window.location.hash).toBe('#/search?q=second');

    await back();

    expect(window.location.hash).toBe('#/search?q=first');
    expect(await screen.findByText('first.md:1-2')).toBeInTheDocument();
    expect(await box()).toHaveValue('first');
    expect(asked()).toEqual(['first', 'second', 'first']);
  });

  it('is what the navigation returns to, without running the search again', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.type(await box(), 'kept{Enter}');
    await screen.findByText('kept.md:1-2');

    await user.click(nav().getByRole('link', { name: 'Corpora' }));
    await user.click(nav().getByRole('link', { name: 'Search' }));

    expect(window.location.hash).toBe('#/search?q=kept');
    expect(screen.getByText('kept.md:1-2')).toBeInTheDocument();
    expect(asked()).toEqual(['kept']);
  });
});

describe('a file link', () => {
  it('opens the file over the search, and closing it leaves the search', async () => {
    window.location.hash = '#/search?q=x&file=a.md&in=c1&line=1';
    const user = userEvent.setup();
    render(<App />);

    expect(await screen.findByRole('dialog')).toBeInTheDocument();
    await waitFor(() => expect(fileText).toHaveBeenCalledWith('c1', 'a.md'));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: /close/i }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(window.location.hash).toBe('#/search?q=x');
    expect(asked()).toEqual(['x']);
  });

  it('is written when a result is opened, and Back closes the file', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.type(await box(), 'open me{Enter}');
    await user.click(await screen.findByRole('button', { name: 'Open' }));
    expect(window.location.hash).toBe('#/search?q=open+me&file=a.md&in=c1&line=1&to=2');

    await back();

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(window.location.hash).toBe('#/search?q=open+me');
    expect(asked()).toEqual(['open me']);
  });

  it('leaves no entry behind when it is closed, so Back goes to the search before', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.type(await box(), 'earlier{Enter}');
    await screen.findByText('earlier.md:1-2');
    await user.clear(await box());
    await user.type(await box(), 'later{Enter}');
    await user.click(await screen.findByRole('button', { name: 'Open' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /close/i }));
    await waitFor(() => expect(window.location.hash).toBe('#/search?q=later'));

    await back();

    expect(window.location.hash).toBe('#/search?q=earlier');
  });

  it('opens the file on a corpus page', async () => {
    window.location.hash = '#/corpora/docs?file=notes%2Fb.md&line=4';
    render(<App />);

    expect(await screen.findByRole('dialog')).toBeInTheDocument();
    await waitFor(() => expect(fileText).toHaveBeenCalledWith('c1', 'notes/b.md'));
  });
});

describe('a link to what a screen shows', () => {
  it('restores the filters of the Corpora list, which the navigation returns to', async () => {
    window.location.hash = '#/corpora?contains=boo';
    const user = userEvent.setup();
    render(<App />);
    const filter = await screen.findByRole('searchbox', { name: 'Name, description or source folder contains' });

    expect(filter).toHaveValue('boo');
    expect(screen.queryByText('docs')).not.toBeInTheDocument();
    await user.type(filter, 'k');
    expect(window.location.hash).toBe('#/corpora?contains=book');

    await user.click(nav().getByRole('link', { name: 'Activity' }));
    await user.click(nav().getByRole('link', { name: 'Corpora' }));

    expect(window.location.hash).toBe('#/corpora?contains=book');
  });

  it('ignores a state that no corpus can be in', async () => {
    window.location.hash = '#/corpora?state=&state=nonsense';
    render(<App />);

    expect(await screen.findByText('docs')).toBeInTheDocument();
    expect(screen.getByText('books')).toBeInTheDocument();
  });

  it('stays on the screen the person went to when a corpus is created after they left the list', async () => {
    let created!: (value: unknown) => void;
    createCorpus.mockReturnValue(new Promise((resolve) => { created = resolve; }));
    const user = userEvent.setup();
    window.location.hash = '#/search';
    render(<App />);
    await user.click((await screen.findAllByRole('link', { name: 'Corpora' }))[0]);
    await user.click(await screen.findByRole('button', { name: /new corpus/i }));
    await user.type(within(screen.getByRole('dialog')).getByRole('textbox', { name: /name/i }), 'fresh');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: /create/i }));

    await back();
    expect(window.location.hash).toBe('#/search');
    await act(async () => { created(corpus('c3', 'fresh')); });

    expect(window.location.hash).toBe('#/search');
  });

  it('restores the file list of a corpus page', async () => {
    window.location.hash = '#/corpora/docs?name=read&status=failed&sort=size';
    render(<App />);

    await waitFor(() => expect(listFiles).toHaveBeenCalledWith('c1', expect.objectContaining({
      name: 'read', status: 'failed', sort: 'size',
    })));
    expect(listFiles.mock.calls.every(([, o]) => (o as { name?: string }).name === 'read')).toBe(true);
  });

  it('opens Approvals on the tab it names', async () => {
    window.location.hash = '#/approvals?tab=decided';
    render(<App />);

    await waitFor(() => expect(listProposals).toHaveBeenCalledWith(true));
    expect(listProposals).not.toHaveBeenCalledWith(false);
  });

  it('restores the filters of Search history', async () => {
    window.location.hash = '#/searches?show=nothing&key=agent';
    render(<App />);

    await waitFor(() => expect(listSearches).toHaveBeenCalledWith({ limit: 50, noResults: true, key: 'agent' }));
  });

  it('opens the text of the document it names', async () => {
    window.location.hash = '#/documents?doc=abc123';
    render(<App />);

    expect(await screen.findByRole('dialog')).toBeInTheDocument();
    expect(await screen.findByText(/Call me Ishmael/)).toBeInTheDocument();
  });

  it('does not call a document missing when the list could not be read', async () => {
    listDocuments.mockRejectedValue(new Error('the list failed'));
    window.location.hash = '#/documents?doc=abc123';
    render(<App />);

    expect(await screen.findByText(/the list failed/)).toBeInTheDocument();
    expect(screen.queryByText(/No document matches this link/)).not.toBeInTheDocument();
  });

  it('says so when the document is not there', async () => {
    window.location.hash = '#/documents?doc=missing';
    render(<App />);

    expect(await screen.findByText(/No document matches this link/)).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});
