import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { ApiError, api, setToken, type Health, type SearchLogPage, type SearchResult } from './api';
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
const renameCorpus = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    health: (...a: unknown[]) => health(...a),
    signIn: (...a: unknown[]) => signIn(...a),
    signOut: vi.fn(),
    listCorpora: vi.fn(),
    listJobs: vi.fn().mockResolvedValue([]),
    renameCorpus: (...a: unknown[]) => renameCorpus(...a),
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
    expect(screen.getByText(/did not run/).textContent).toContain('Press Search to search all corpora');
    expect(screen.queryByText(/was removed from the scope/)).not.toBeInTheDocument();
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

  it.each([
    ['corpus=docs&corpus=gone', 'Press Search to search the rest of the scope without that limit'],
    ['corpus=gone', 'Press Search to search all corpora without that limit'],
  ])('names the section as well as the missing corpus: %s', async (scope, next) => {
    window.location.hash = `#/search?q=x&${scope}&section=diff`;
    render(<App />);

    const notice = await screen.findByText(/did not run/);

    expect(notice.textContent).toContain('named gone');
    expect(notice.textContent).toContain('the section "diff"');
    expect(notice.textContent).toContain(next);
    expect(search).not.toHaveBeenCalled();
  });

  it.each(['diff', 'footnotes'])('does not run without the section %s when the corpus list did not load', async (section) => {
    vi.mocked(api.listCorpora).mockRejectedValue(new Error('no list'));
    window.location.hash = `#/search?q=x&section=${section}`;
    render(<App />);

    expect(await screen.findByText(new RegExp(`did not run. It is limited to the section "${section}"`))).toBeInTheDocument();
    expect(search).not.toHaveBeenCalled();
  });

  it('says so when a section the form cannot set is added to the search on screen', async () => {
    window.location.hash = '#/search?q=x';
    render(<App />);
    await screen.findByText('x.md:1-2');

    await act(async () => { window.location.hash = '#/search?q=x&section=footnotes'; await new Promise((r) => setTimeout(r, 30)); });

    expect(screen.getByText(/which this form cannot set/)).toBeInTheDocument();
    expect(screen.queryByText('x.md:1-2')).not.toBeInTheDocument();
    expect(asked()).toEqual(['x']);
  });

  it('also names a corpus removed after the notice about the link appeared', async () => {
    const user = userEvent.setup();
    window.location.hash = '#/search?q=x&corpus=docs&section=footnotes';
    render(<App />);
    await screen.findByText(/did not run/);

    vi.mocked(api.listCorpora).mockResolvedValue([corpus('c2', 'books')] as never);
    await user.click(nav().getByRole('link', { name: 'Activity' }));
    await user.click(nav().getByRole('link', { name: 'Search' }));

    expect(await screen.findByText(/docs was removed from the scope/)).toBeInTheDocument();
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

  it('is added once by Search again in Search history, so Back returns to the history', async () => {
    listSearches.mockResolvedValue({
      items: [{
        id: 1, atUtc: '2026-11-20T09:00:00Z', keyName: 'agent', surface: 'Mcp', corpora: 'docs', mode: 'keyword',
        query: 'from the log', queryChars: 12, hits: 1, topScore: 0.5, tookMs: 3, degraded: false, noted: false, filters: null,
      }],
      nextBefore: null, matching: 1, oldestUtc: '2026-11-19T09:00:00Z',
      settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
    } as SearchLogPage);
    window.location.hash = '#/searches';
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'Search again: from the log' }));
    await screen.findByText('from the log.md:1-2');

    await back();

    expect(window.location.hash).toBe('#/searches');
  });

  it('stays in the address of a session that expired, so signing in again runs it', async () => {
    health.mockRejectedValue(new ApiError(401, 'Unauthorized'));
    window.location.hash = '#/search?q=mine';
    render(<App />);

    expect(await screen.findByLabelText('Admin password')).toBeInTheDocument();
    expect(window.location.hash).toBe('#/search?q=mine');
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

  it('is closed in place when the link opened it, without a new history entry', async () => {
    window.location.hash = '#/search?q=x&file=a.md&in=c1';
    const user = userEvent.setup();
    render(<App />);
    const dialog = await screen.findByRole('dialog');
    const entries = window.history.length;

    await user.click(within(dialog).getByRole('button', { name: /close/i }));

    await waitFor(() => expect(window.location.hash).toBe('#/search?q=x'));
    expect(window.history.length).toBe(entries);
  });

  it.each([
    ['search', '#/search?q=x&file=a.md&in=c1&line=2', [false, true]],
    ['search', '#/search?q=x&file=a.md&in=c1&line=1&to=2', [true, true]],
    ['corpus page', '#/corpora/docs?file=a.md&line=1&to=2', [true, true]],
  ])('marks the lines it names over a %s: %s', async (_, hash, marked) => {
    window.location.hash = hash;
    render(<App />);
    const dialog = await screen.findByRole('dialog');

    const lines = [await within(dialog).findByText('first line'), within(dialog).getByText('second line')];

    expect(lines.map((l) => l.closest('pre > span')!.className.includes('accent-soft'))).toEqual(marked);
  });

  it('is not reopened by the header link of the screen it was over', async () => {
    window.location.hash = '#/search?q=x&file=a.md&in=c1';
    const user = userEvent.setup();
    render(<App />);
    await screen.findByRole('dialog');

    await act(async () => { window.location.hash = '#/jobs'; await new Promise((r) => setTimeout(r, 30)); });
    await user.click(nav().getByRole('link', { name: 'Search' }));

    expect(window.location.hash).toBe('#/search?q=x');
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

  it('keeps one history entry while the Corpora list is filtered, which the Back button of a corpus returns to', async () => {
    window.location.hash = '#/corpora';
    const user = userEvent.setup();
    render(<App />);
    const filter = await screen.findByRole('searchbox', { name: 'Name, description or source folder contains' });
    const entries = window.history.length;

    await user.type(filter, 'oo');
    await user.click(screen.getByRole('button', { name: /any state/i }));
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'Ready' }));
    await user.keyboard('{Escape}');

    expect(window.location.hash).toBe('#/corpora?contains=oo&state=ready');
    expect(window.history.length).toBe(entries);
    await user.click(screen.getByText('books'));
    await user.click(await screen.findByRole('button', { name: 'Corpora' }));
    expect(window.location.hash).toBe('#/corpora?contains=oo&state=ready');
  });

  it('keeps the cursor where it is while a filter held in the address is edited', async () => {
    window.location.hash = '#/corpora?contains=nts';
    const user = userEvent.setup();
    render(<App />);
    const filter = await screen.findByRole('searchbox', { name: 'Name, description or source folder contains' });

    await user.type(filter, 'no-', { initialSelectionStart: 0, initialSelectionEnd: 0 });

    expect(filter).toHaveValue('no-nts');
  });

  it('writes the file list filters of a corpus page, without new history entries', async () => {
    window.location.hash = '#/corpora/docs';
    const user = userEvent.setup();
    render(<App />);
    const name = await screen.findByRole('searchbox', { name: /by name/i });
    const entries = window.history.length;

    await user.type(name, 'read');
    await user.click(screen.getByRole('radio', { name: 'failed' }));
    await user.click(screen.getByRole('radio', { name: 'size' }));

    expect(window.location.hash).toBe('#/corpora/docs?name=read&status=failed&sort=size');
    expect(window.history.length).toBe(entries);
  });

  it('keeps the file list filters when the corpus is renamed, in the same history entry', async () => {
    renameCorpus.mockResolvedValue({});
    window.location.hash = '#/corpora/docs?name=read';
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'Rename corpus' }));
    const dialog = screen.getByRole('dialog');
    const entries = window.history.length;
    await user.clear(within(dialog).getByRole('textbox'));
    await user.type(within(dialog).getByRole('textbox'), 'renamed');
    await user.click(within(dialog).getByRole('button', { name: 'Rename' }));

    await waitFor(() => expect(window.location.hash).toBe('#/corpora/renamed?name=read'));
    expect(window.history.length).toBe(entries);
  });

  it('writes the Approvals tab, without a new history entry', async () => {
    window.location.hash = '#/approvals';
    const user = userEvent.setup();
    render(<App />);
    const decided = await screen.findByRole('radio', { name: 'Decided' });
    const entries = window.history.length;

    await user.click(decided);

    expect(window.location.hash).toBe('#/approvals?tab=decided');
    expect(window.history.length).toBe(entries);
  });

  it('writes the filters of Search history, without new history entries', async () => {
    window.location.hash = '#/searches';
    const user = userEvent.setup();
    render(<App />);
    const nothing = await screen.findByRole('radio', { name: 'No results' });
    const entries = window.history.length;

    await user.click(nothing);
    await user.click(screen.getByRole('button', { name: /any interface/i }));
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'MCP tool' }));
    await user.keyboard('{Escape}');
    await user.type(screen.getByLabelText('Key name'), 'agent');
    await user.type(screen.getByLabelText('Corpus name'), 'docs');
    await user.click(screen.getByRole('button', { name: 'Filter' }));

    expect(window.location.hash).toBe('#/searches?show=nothing&surface=mcp&key=agent&corpus=docs');
    expect(window.history.length).toBe(entries);
  });

  it('fills the Search history boxes again when the address changes under them', async () => {
    window.location.hash = '#/searches?surface=mcp&key=one&corpus=docs';
    render(<App />);
    await waitFor(() => expect(listSearches).toHaveBeenCalledWith({ limit: 50, surface: ['mcp'], key: 'one', corpus: 'docs' }));

    await act(async () => { window.location.hash = '#/searches?key=two'; await new Promise((r) => setTimeout(r, 30)); });

    expect(screen.getByLabelText('Key name')).toHaveValue('two');
    expect(screen.getByLabelText('Corpus name')).toHaveValue('');
  });

  it('writes the document whose text is opened, and closing it goes back', async () => {
    window.location.hash = '#/documents';
    const user = userEvent.setup();
    render(<App />);
    await user.click(await screen.findByRole('button', { name: 'View extracted text' }));
    expect(window.location.hash).toBe('#/documents?doc=abc123');

    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /close/i }));

    await waitFor(() => expect(window.location.hash).toBe('#/documents'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('closes a document that a link opened, without a new history entry', async () => {
    window.location.hash = '#/documents?doc=abc123';
    const user = userEvent.setup();
    render(<App />);
    const dialog = await screen.findByRole('dialog');
    const entries = window.history.length;

    await user.click(within(dialog).getByRole('button', { name: /close/i }));

    await waitFor(() => expect(window.location.hash).toBe('#/documents'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(window.history.length).toBe(entries);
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
