import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { focusManager } from '@tanstack/react-query';
import { toHash } from './route';
import { api, ApiError, getToken, setToken, type Health } from './api';

/**
 * Which session a sign-out ends.
 *
 * The health poll signs the page out on a 401. A poll sent with one session can come back
 * after a new sign-in has stored another, and signing out on it ended the new one: the
 * page cleared it and asked the server to revoke it. Seen live when a sign-in ran while
 * the page was still signing itself out after a restart.
 */
const health = vi.fn();
const signOut = vi.fn();
const getCorpus = vi.fn();
/** Sends one event as the progress stream would. */
let progress: (p: unknown) => void = () => {};

const signIn = vi.fn();
/** The signal the last health report was asked for with. */
let healthSignal: AbortSignal | undefined;
vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    health: (...a: unknown[]) => health(...a),
    signOut: (...a: unknown[]) => signOut(...a),
    signIn: (...a: unknown[]) => signIn(...a),
    listCorpora: vi.fn().mockResolvedValue([]),
    listJobs: vi.fn().mockResolvedValue([]),
    // A corpus page that never finishes loading, unless a test says otherwise.
    getCorpus: (...a: unknown[]) => getCorpus(...a),
    listFiles: () => new Promise(() => {}),
  },
  subscribeToProgress: (onEvent: (p: unknown) => void) => { progress = onEvent; return () => {}; },
}));

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getHealthz: async (o: { signal?: AbortSignal }) => {
    healthSignal = o.signal;
    return { data: await api.health() };
  },
  getApiCorpora: async () => ({ data: await api.listCorpora() }),
  getApiJobs: async (o: { query: { limit: number; activity?: boolean } }) => ({ data: await api.listJobs(o.query.limit, o.query.activity) }),
  getApiTokens: async () => ({ data: await api.listTokens() }),
  getApiProposals: async (o: { query: { decided: boolean } }) => ({ data: await api.listProposals(o.query.decided) }),
  getApiConfigRequests: async (o: { query: { decided: boolean } }) => ({ data: await api.listConfigRequests(o.query.decided) }),
}));

// The two screens that are not under test here, replaced by a line each so the section tabs can be told from them.
vi.mock('./ChunkSets', () => ({ ChunkSetsPanel: () => null, ModelsView: () => <p>Models screen</p> }));
vi.mock('./Searches', () => ({ SearchesView: () => <p>Search history screen</p> }));

const healthy = {
  status: 'ok',
  qdrant: { endpoint: 'http://qdrant', reachable: true },
  ollama: { endpoint: 'http://ollama', reachable: true, provider: 'ollama', model: 'm', dimensions: 768, error: null },
  corpora: 0,
  activeJob: null,
  missingModels: [],
  changedModels: [],
  changedFramings: [],
} as unknown as Health;

beforeEach(() => {
  window.location.hash = '';
  vi.clearAllMocks();
  signOut.mockResolvedValue(undefined);
  getCorpus.mockReturnValue(new Promise(() => {}));
  setToken('dxs_a');
});

afterEach(() => setToken(null));

/**
 * The Approvals link carries how many requests are waiting, for the administrator who can decide
 * them. The count rides on the health poll the page already makes, and a count of nothing is not
 * shown: a badge that reads zero all week is noise.
 */
describe('the Approvals link', () => {
  it('shows how many requests are waiting', async () => {
    health.mockResolvedValue({ ...healthy, pendingProposals: 3 });
    render(<App />);

    const link = await screen.findByRole('button', { name: /^Approvals/ });
    await waitFor(() => expect(link).toHaveAccessibleName('Approvals, 3 waiting'));
    expect(within(link).getByText('3')).toBeInTheDocument();
  });

  it('shows no count when nothing is waiting, and none for a key', async () => {
    for (const pendingProposals of [0, null, undefined]) {
      health.mockResolvedValue({ ...healthy, pendingProposals });
      const { unmount } = render(<App />);

      const link = await screen.findByRole('button', { name: /^Approvals/ });
      await waitFor(() => expect(health).toHaveBeenCalled());
      expect(link).toHaveAccessibleName('Approvals');
      unmount();
    }
  });
});

describe('signing out', () => {
  it('ignores a 401 for a session that is no longer the stored one', async () => {
    let refuse!: (e: unknown) => void;
    health.mockReturnValueOnce(new Promise((_, reject) => { refuse = reject; }));
    render(<App />);
    await waitFor(() => expect(health).toHaveBeenCalled());

    // A new sign-in stored another session while that poll was out.
    setToken('dxs_b');
    refuse(new ApiError(401, 'Unauthorized'));
    await new Promise((r) => setTimeout(r, 20));

    expect(signOut).not.toHaveBeenCalled();
    expect(getToken()).toBe('dxs_b');
    expect(screen.getByRole('button', { name: /sign out/i })).toBeInTheDocument();
  });

  it('signs out on a 401 for the stored session, and ends that session', async () => {
    health.mockRejectedValue(new ApiError(401, 'Unauthorized'));
    render(<App />);

    expect(await screen.findByLabelText('Admin password')).toBeInTheDocument();
    expect(signOut).toHaveBeenCalledWith('dxs_a');
    expect(getToken()).toBeNull();
  });

  it('ends the stored session from the Sign out button', async () => {
    health.mockResolvedValue(healthy);
    render(<App />);

    await userEvent.click(await screen.findByRole('button', { name: /sign out/i }));

    expect(signOut).toHaveBeenCalledWith('dxs_a');
    expect(await screen.findByLabelText('Admin password')).toBeInTheDocument();
    expect(getToken()).toBeNull();
  });
});

describe('the sign-in page', () => {
  const help = () => screen.getByRole('button', { name: 'Where do I find the password?' });

  it('keeps the password help closed until it is asked for', async () => {
    setToken(null);
    render(<App />);

    expect(screen.getByText(/printed once in the container log/)).not.toBeVisible();
    await userEvent.click(help());

    expect(screen.getByText(/printed once in the container log/)).toBeVisible();
    expect(help()).toHaveAttribute('aria-expanded', 'true');
  });

  it.each([
    [401, 'Incorrect password', 'true'],
    [429, 'Too many attempts', 'false'],
  ])('after a %i answer (%s) has the help open: %s', async (status, title, expanded) => {
    setToken(null);
    signIn.mockRejectedValue(new ApiError(status, title));
    render(<App />);

    await userEvent.type(screen.getByLabelText('Admin password'), 'not it');
    await userEvent.click(screen.getByRole('button', { name: 'Continue' }));

    expect(await screen.findByText(title)).toBeInTheDocument();
    expect(help()).toHaveAttribute('aria-expanded', expanded);
    const description = screen.getByLabelText('Admin password').getAttribute('aria-describedby');
    expect(description).toBe(expanded === 'true' ? 'password-help' : null);
  });
});

/**
 * Activity and Settings each stand for a section of screens. The addresses stay as they were (#/jobs, #/searches,
 * #/models, #/settings), so a link made before the regrouping still opens the screen it named.
 */
describe('the navigation', () => {
  const nav = () => screen.getByRole('navigation');

  it('lists Activity and Settings, and not the screens inside them', async () => {
    health.mockResolvedValue(healthy);
    render(<App />);

    await within(nav()).findByRole('button', { name: 'Activity' });
    const names = within(nav()).getAllByRole('button').map((b) => b.textContent);
    expect(names).toEqual(['Search', 'Corpora', 'Documents', 'Activity', 'Approvals', 'Access', 'Settings']);
  });

  it('opens Jobs from Activity, moves to Search history by its tab, and keeps Activity current on both', async () => {
    health.mockResolvedValue(healthy);
    const user = userEvent.setup();
    render(<App />);

    await user.click(await within(nav()).findByRole('button', { name: 'Activity' }));

    expect(window.location.hash).toBe('#/jobs');
    expect(within(nav()).getByRole('button', { name: 'Activity' })).toHaveAttribute('aria-current', 'page');
    expect(screen.getByRole('tab', { name: 'Jobs' })).toHaveAttribute('aria-selected', 'true');

    await user.click(screen.getByRole('tab', { name: 'Search history' }));

    expect(window.location.hash).toBe('#/searches');
    expect(screen.getByText('Search history screen')).toBeInTheDocument();
    expect(within(nav()).getByRole('button', { name: 'Activity' })).toHaveAttribute('aria-current', 'page');
    expect(screen.getByRole('tab', { name: 'Search history' })).toHaveAttribute('aria-selected', 'true');
  });

  it('opens General from Settings, moves to the other tabs, and keeps Settings current on each', async () => {
    health.mockResolvedValue(healthy);
    const user = userEvent.setup();
    render(<App />);

    await user.click(await within(nav()).findByRole('button', { name: 'Settings' }));

    expect(window.location.hash).toBe('#/settings');
    expect(screen.getByRole('tab', { name: 'General' })).toHaveAttribute('aria-selected', 'true');

    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('General');

    await user.click(screen.getByRole('tab', { name: 'Dependencies' }));

    expect(window.location.hash).toBe('#/dependencies');
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('Dependencies');
    expect(screen.getByRole('button', { name: 'Check connectivity' })).toBeInTheDocument();
    expect(within(nav()).getByRole('button', { name: 'Settings' })).toHaveAttribute('aria-current', 'page');

    await user.click(screen.getByRole('tab', { name: 'Embedding models' }));

    expect(window.location.hash).toBe('#/models');
    expect(screen.getByText('Models screen')).toBeInTheDocument();
    expect(within(nav()).getByRole('button', { name: 'Settings' })).toHaveAttribute('aria-current', 'page');
  });

  it.each([
    ['#/jobs', 'Activity', 'Jobs'],
    ['#/searches', 'Activity', 'Search history'],
    ['#/models', 'Settings', 'Embedding models'],
    ['#/settings', 'Settings', 'General'],
  ])('opens %s on a link made before the regrouping', async (hash, section, tab) => {
    health.mockResolvedValue(healthy);
    window.location.hash = hash;
    render(<App />);

    expect(await screen.findByRole('tab', { name: tab })).toHaveAttribute('aria-selected', 'true');
    expect(within(nav()).getByRole('button', { name: section })).toHaveAttribute('aria-current', 'page');
  });

  it('leaves a corpus page for Activity by its chip', async () => {
    health.mockResolvedValue(healthy);
    window.location.hash = '#/corpora/books';
    const user = userEvent.setup();
    render(<App />);

    await user.click(await within(nav()).findByRole('button', { name: 'Activity' }));

    expect(window.location.hash).toBe('#/jobs');
  });

  it('keeps the Corpora list filters across opening a corpus and coming back', async () => {
    health.mockResolvedValue(healthy);
    const corpus = (name: string) => ({
      id: name, name, state: 'ready', description: null, lastIndexedUtc: null, fileCount: 0, chunkCount: 0,
      pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
    });
    // Restored at the end: clearAllMocks keeps an implementation, and the other tests expect an empty list.
    vi.mocked(api.listCorpora).mockResolvedValue([corpus('books'), corpus('docs')] as never);
    try {
      window.location.hash = '#/corpora';
      const user = userEvent.setup();
      render(<App />);

      await user.type(await screen.findByRole('searchbox', { name: 'Name, description or source folder contains' }), 'boo');
      await user.click(screen.getByText('books'));
      await user.click(within(nav()).getByRole('button', { name: 'Corpora' }));

      expect(await screen.findByRole('searchbox', { name: 'Name, description or source folder contains' })).toHaveValue('boo');
      expect(screen.queryByText('docs')).not.toBeInTheDocument();
      expect(screen.getByText('1 of 2 corpora')).toBeInTheDocument();
    } finally {
      vi.mocked(api.listCorpora).mockResolvedValue([]);
    }
  });

  it('keeps the Corpora sort across opening a corpus when the browser blocks storage', async () => {
    health.mockResolvedValue(healthy);
    const corpus = (name: string, chunkCount: number) => ({
      id: name, name, state: 'ready', description: null, lastIndexedUtc: null, fileCount: 0, chunkCount,
      pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
    });
    vi.mocked(api.listCorpora).mockResolvedValue([corpus('books', 1), corpus('docs', 2)] as never);
    const blocked = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked'); });
    try {
      window.location.hash = '#/corpora';
      const user = userEvent.setup();
      render(<App />);
      const names = () => screen.getAllByText(/^(books|docs)$/).map((e) => e.textContent);

      await user.click(await screen.findByRole('combobox', { name: 'Sort by' }));
      await user.click(await screen.findByRole('option', { name: 'Most chunks' }));
      expect(names()).toEqual(['docs', 'books']);
      expect(blocked).toHaveBeenCalledWith('dexicon.corporaSort', 'chunks');

      await user.click(screen.getByText('books'));
      await user.click(within(nav()).getByRole('button', { name: 'Corpora' }));
      expect(await screen.findByRole('combobox', { name: 'Sort by' })).toHaveTextContent('Most chunks');
      expect(names()).toEqual(['docs', 'books']);
    } finally {
      blocked.mockRestore();
      vi.mocked(api.listCorpora).mockResolvedValue([]);
    }
  });

  it('opens Dependencies from the link in the health panel, and closes the panel', async () => {
    health.mockResolvedValue(healthy);
    const user = userEvent.setup();
    render(<App />);

    await user.click(await screen.findByRole('button', { name: /qdrant/ }));
    await user.click(await screen.findByRole('link', { name: 'Open Dependencies' }));

    expect(await screen.findByRole('tab', { name: 'Dependencies' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.queryByRole('link', { name: 'Open Dependencies' })).not.toBeInTheDocument();
  });

  it('names the application and the running version in the footer', async () => {
    health.mockResolvedValue({ ...healthy, version: '1.2.3' });
    render(<App />);

    await waitFor(() => expect(screen.getByRole('contentinfo')).toHaveTextContent(/^Dexicon v1\.2\.3$/));
    expect(within(screen.getByRole('banner')).queryByText('Dexicon')).not.toBeInTheDocument();
  });

  it('shows no version from a server that does not send one', async () => {
    health.mockResolvedValue(healthy);
    render(<App />);

    // The health panel is drawn before the report arrives, so this waits for what only the report puts there.
    await userEvent.click(await screen.findByRole('button', { name: /qdrant/ }));
    expect(await screen.findByText('http://qdrant')).toBeInTheDocument();
    expect(screen.getByRole('contentinfo')).toHaveTextContent(/^Dexicon$/);
  });

  it('shows no tabs on a screen that is not part of a section', async () => {
    health.mockResolvedValue(healthy);
    window.location.hash = '#/access';
    render(<App />);

    await within(nav()).findByRole('button', { name: 'Access' });
    expect(screen.queryByRole('tablist')).not.toBeInTheDocument();
  });
});

describe('before the corpus list has arrived', () => {
  it('says it is loading, and not that there are no corpora', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReturnValueOnce(new Promise(() => {}));
    render(<App />);

    expect(await screen.findByText('Loading…')).toBeInTheDocument();
    expect(screen.queryByText(/No corpora yet/)).not.toBeInTheDocument();
  });

  it('draws the screen once the list has arrived', async () => {
    health.mockResolvedValue(healthy);
    render(<App />);

    expect(await screen.findByText(/No corpora yet/)).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();
  });

  it('draws the screen when the list could not be read, with the error', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockRejectedValueOnce(new Error('refused'));
    render(<App />);

    expect(await screen.findByText(/refused/)).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();
  });
});

describe('the corpus list during a job', () => {
  it('is read when a job is first heard of and when it ends, and not on the events between', async () => {
    health.mockResolvedValue(healthy);
    render(<App />);
    await waitFor(() => expect(api.listCorpora).toHaveBeenCalledTimes(1));
    const event = (phase: string) => act(async () => { progress({ jobId: 'j1', corpusId: 'c1', phase }); });

    await event('discover');
    expect(api.listCorpora).toHaveBeenCalledTimes(2);
    await event('embed');
    expect(api.listCorpora).toHaveBeenCalledTimes(2);
    await event('Succeeded');
    expect(api.listCorpora).toHaveBeenCalledTimes(3);
  });

  it('keeps loading when a job starts during the first read, until the read that replaced it answers', async () => {
    health.mockResolvedValue(healthy);
    window.location.hash = '#/corpora';
    let first!: (list: never[]) => void;
    let second!: (list: never[]) => void;
    vi.mocked(api.listCorpora)
      .mockReturnValueOnce(new Promise((resolve) => { first = resolve; }))
      .mockReturnValueOnce(new Promise((resolve) => { second = resolve; }));
    render(<App />);
    await act(async () => { progress({ jobId: 'j1', corpusId: 'c1', phase: 'discover' }); });

    await act(async () => { first([]); });
    expect(screen.getByText('Loading…')).toBeInTheDocument();
    expect(screen.queryByText(/did not load/)).not.toBeInTheDocument();

    await act(async () => { second([]); });
    // The query cache tells the screen on a later task, so this waits rather than looking at once.
    expect(await screen.findByText(/No corpora yet/)).toBeInTheDocument();
  });
});

describe('which screens wait for the corpus list', () => {
  it.each(['#/search', '#/corpora', '#/corpora/books', '#/documents', '#/jobs', '#/searches'])('%s waits for it', async (hash) => {
    health.mockResolvedValue(healthy);
    window.location.hash = hash;
    vi.mocked(api.listCorpora).mockReturnValueOnce(new Promise(() => {}));
    render(<App />);

    expect(await screen.findByText('Loading…')).toBeInTheDocument();
    // Nothing but the line: no screen, no tabs, whichever screen the address names.
    expect(screen.getByRole('main').textContent?.trim()).toBe('Loading…');
  });

  it.each(['#/settings', '#/dependencies', '#/models'])('%s does not', async (hash) => {
    health.mockResolvedValue(healthy);
    window.location.hash = hash;
    vi.mocked(api.listCorpora).mockReturnValue(new Promise(() => {}));
    render(<App />);

    expect(await screen.findByRole('tablist', { name: 'Settings' })).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();
  });
});

/** The corpus page keeps a loaded id, rows and dialogs, none of which belongs to the next corpus in the address. */
describe('going from one corpus page to another', () => {
  it('shows nothing of the first while the second loads, and reads it by name', async () => {
    // An earlier test may leave a one-off answer queued, which clearing the calls does not remove.
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([]);
    health.mockResolvedValue(healthy);
    getCorpus.mockImplementation((name: string) => (name === 'docs'
      ? Promise.resolve({
        id: 'c1', name: 'docs', state: 'ready', sources: [], chunkSets: [],
        fileCount: 0, chunkCount: 0, skippedCount: 0, failedCount: 0,
      })
      : new Promise(() => {})));
    window.location.hash = toHash({ view: 'corpora', corpus: 'docs' });
    render(<App />);
    await screen.findByRole('button', { name: 'Rename corpus' });

    window.location.hash = toHash({ view: 'corpora', corpus: 'handbook' });

    await waitFor(() => expect(getCorpus).toHaveBeenLastCalledWith('handbook'));
    expect(screen.queryByRole('button', { name: 'Rename corpus' })).not.toBeInTheDocument();
  });

  it('does not show the error of a page that has been left', async () => {
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([]);
    health.mockResolvedValue(healthy);
    let fail: (reason: Error) => void = () => {};
    getCorpus.mockImplementation((name: string) => new Promise((_, reject) => { if (name === 'docs') fail = reject; }));
    window.location.hash = toHash({ view: 'corpora', corpus: 'docs' });
    render(<App />);
    await waitFor(() => expect(getCorpus).toHaveBeenLastCalledWith('docs'));

    window.location.hash = toHash({ view: 'corpora', corpus: 'handbook' });
    await waitFor(() => expect(getCorpus).toHaveBeenLastCalledWith('handbook'));
    await act(async () => { fail(new Error('the first corpus could not be read')); });

    expect(screen.queryByText(/the first corpus could not be read/)).not.toBeInTheDocument();
  });
});

/** The query cache belongs to one sign-in: what one session read is never drawn for the next. */
describe('the query cache', () => {
  it('starts empty for a new sign-in', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([{
      id: 'c1', name: 'private-notes', state: 'ready', description: null, lastIndexedUtc: null, fileCount: 0, chunkCount: 0,
      pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
    }] as never);
    signIn.mockResolvedValue({ token: 'dxs_b' });
    window.location.hash = '#/corpora';
    render(<App />);
    expect(await screen.findByText('private-notes')).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: /sign out/i }));
    // The next session's read never answers, so anything listed now came from the last one.
    vi.mocked(api.listCorpora).mockReturnValue(new Promise(() => {}));
    await userEvent.type(await screen.findByLabelText('Admin password'), 'x');
    await userEvent.click(screen.getByRole('button', { name: 'Continue' }));

    expect(await screen.findByText('Loading…')).toBeInTheDocument();
    expect(screen.queryByText('private-notes')).not.toBeInTheDocument();
  });

  it('keeps the banner of a list that failed while the list is tried again', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReset().mockRejectedValue(new Error('the corpus list could not be read'));
    window.location.hash = '#/corpora';
    render(<App />);
    expect(await screen.findByText(/the corpus list could not be read/)).toBeInTheDocument();

    const before = vi.mocked(api.listCorpora).mock.calls.length;
    vi.mocked(api.listCorpora).mockReturnValue(new Promise(() => {}));
    await act(async () => { focusManager.setFocused(false); focusManager.setFocused(true); });
    await waitFor(() => expect(vi.mocked(api.listCorpora).mock.calls.length).toBeGreaterThan(before));
    await act(async () => { await new Promise((r) => setTimeout(r, 20)); });

    expect(screen.getByText(/the corpus list could not be read/)).toBeInTheDocument();
    focusManager.setFocused(undefined);
  });

  it('gives up on a health report that never answers, so that the next poll can ask', async () => {
    const limit = new AbortController();
    const timeout = vi.spyOn(AbortSignal, 'timeout').mockReturnValue(limit.signal);
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([]);
    health.mockReturnValue(new Promise(() => {}));
    render(<App />);
    await waitFor(() => expect(healthSignal).toBeDefined());

    expect(timeout).toHaveBeenCalledWith(30000);
    expect(healthSignal!.aborted).toBe(false);
    limit.abort();
    expect(healthSignal!.aborted).toBe(true);
    timeout.mockRestore();
  });

  it('keeps a dismissed banner closed', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReset().mockRejectedValue(new Error('the corpus list could not be read'));
    window.location.hash = '#/corpora';
    render(<App />);
    expect(await screen.findByText(/the corpus list could not be read/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: /dismiss/i }));

    expect(screen.queryByText(/the corpus list could not be read/)).not.toBeInTheDocument();
  });

  it('asks for the job list again when a job starts before the first list has answered', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([]);
    // The Jobs screen asks for 30. The shell's own read of the running jobs passes no limit.
    const asked = () => vi.mocked(api.listJobs).mock.calls.filter(([limit]) => limit === 30).length;
    vi.mocked(api.listJobs).mockImplementation((limit) => (limit === 30 ? new Promise(() => {}) : Promise.resolve([])));
    window.location.hash = '#/jobs';
    render(<App />);
    await waitFor(() => expect(asked()).toBe(1));

    await act(async () => { progress({ jobId: 'j9', corpusId: 'c1', phase: 'discover' }); });

    await waitFor(() => expect(asked()).toBe(2));
    vi.mocked(api.listJobs).mockReset().mockResolvedValue([]);
  });

  it('reads the job list again when a job starts and when it ends', async () => {
    health.mockResolvedValue(healthy);
    vi.mocked(api.listCorpora).mockReset().mockResolvedValue([]);
    window.location.hash = '#/jobs';
    render(<App />);
    expect(await screen.findByText('Nothing has happened yet')).toBeInTheDocument();
    const reads = () => vi.mocked(api.listJobs).mock.calls.length;
    const before = reads();

    await act(async () => { progress({ jobId: 'j9', corpusId: 'c1', phase: 'discover' }); });
    await waitFor(() => expect(reads()).toBe(before + 1));
    await act(async () => { progress({ jobId: 'j9', corpusId: 'c1', phase: 'Succeeded' }); });
    await waitFor(() => expect(reads()).toBe(before + 2));
  });
});
