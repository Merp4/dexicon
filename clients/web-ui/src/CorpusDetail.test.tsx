import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { CorpusDetail } from './CorpusDetail';
import { ApiError, type Corpus, type GitRefListing, type GitRefsResponse } from './api';
import { renderWithQuery as render } from './test/query';

/**
 * A corpus and the places it takes content from.
 *
 * docs/08 has described a per-source `.gitignore` toggle, include/exclude globs and a size
 * cap since the beginning. The API has accepted all of it since the beginning. The UI
 * never called `addSource` at all, so a corpus was stuck with the single source it was
 * created with, and the filters could be set over the API and then never seen again,
 * because the summary did not return them either.
 */
const getCorpus = vi.fn();
const listFiles = vi.fn();
const addSource = vi.fn();
const browse = vi.fn();
const removeSource = vi.fn();
const coverage = vi.fn();
const updateSource = vi.fn();
const updateCorpus = vi.fn();
const renameCorpus = vi.fn();
const deleteCorpus = vi.fn();
const reindex = vi.fn();
const repositoryRefs = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    getCorpus: (...a: unknown[]) => getCorpus(...a),
    listFiles: (...a: unknown[]) => listFiles(...a),
    addSource: (...a: unknown[]) => addSource(...a),
    browse: (...a: unknown[]) => browse(...a),
    removeSource: (...a: unknown[]) => removeSource(...a),
    coverage: (...a: unknown[]) => coverage(...a),
    updateSource: (...a: unknown[]) => updateSource(...a),
    updateCorpus: (...a: unknown[]) => updateCorpus(...a),
    renameCorpus: (...a: unknown[]) => renameCorpus(...a),
    reindex: (...a: unknown[]) => reindex(...a),
    repositoryRefs: (...a: unknown[]) => repositoryRefs(...a),
    deleteCorpus: (...a: unknown[]) => deleteCorpus(...a),
  },
}));

const threeDaysAgo = () => new Date(Date.now() - 3 * 86_400_000).toISOString();

type User = ReturnType<typeof userEvent.setup>;

/** Picks a ref from the branch list, the way a person does. */
async function pickBranch(user: User, dialog: HTMLElement, option: RegExp) {
  await user.click(await within(dialog).findByRole('radio', { name: 'A branch' }));
  await user.click(within(dialog).getByRole('combobox', { name: 'Branch' }));
  await user.click(await screen.findByRole('option', { name: option }));
}

/** Types a ref, for a tag, a commit, or anything the list does not offer. */
async function typeRef(user: User, dialog: HTMLElement, text: string) {
  await user.click(await within(dialog).findByRole('radio', { name: 'Other ref' }));
  const ref = within(dialog).getByLabelText('Ref');
  await user.clear(ref);
  await user.type(ref, text);
}

/**
 * A repository as the server lists one: the checkout on main, 52 behind origin/main, a
 * branch the ref rule refuses, and a prefetched copy of origin/main at a different commit.
 */
function refs(over: Partial<GitRefListing> = {}): GitRefsResponse {
  const at = threeDaysAgo();
  return {
    path: 'api-repo',
    isRepository: true,
    listing: {
      head: { branch: 'refs/heads/main', sha: 'a'.repeat(40) },
      local: {
        truncated: false,
        refs: [
          {
            name: 'refs/heads/main', shortName: 'main', sha: 'a'.repeat(40), committedUtc: at,
            upstream: { name: 'refs/remotes/origin/main', shortName: 'origin/main', ahead: 0, behind: 52, gone: false },
          },
          {
            name: 'refs/heads/feat+x', shortName: 'feat+x', sha: 'b'.repeat(40), committedUtc: at,
            refusal: "'refs/heads/feat+x' is not a usable ref. Give a branch, a tag or a commit hash.",
          },
        ],
      },
      remoteTracking: {
        truncated: false,
        refs: [{ name: 'refs/remotes/origin/main', shortName: 'origin/main', sha: 'c'.repeat(40), committedUtc: at }],
      },
      prefetched: {
        truncated: false,
        refs: [{
          name: 'refs/prefetch/remotes/origin/main', shortName: 'prefetch/remotes/origin/main', sha: 'd'.repeat(40),
          committedUtc: at, mirrors: 'refs/remotes/origin/main', sameAsMirrored: false,
        }],
      },
      lastFetchUtc: at,
      ...over,
    },
  };
}

/**
 * The listing as the server answers for a ref: resolved against the fixture's refs and
 * `tags` in git's order, `refs/`, then tags, then branches, then remotes. The server's
 * own resolution is tested against real repositories in GitRefsTests.
 */
function refsFor(ref: string | undefined, tags: string[] = []): GitRefsResponse {
  const response = refs();
  if (ref === undefined) return response;

  const l = response.listing!;
  const names = [...l.local.refs, ...l.remoteTracking.refs, ...l.prefetched.refs].map((r) => r.name).concat(tags);
  const candidates = ref === 'HEAD' ? []
    : ref.startsWith('refs/') ? [ref]
    : [`refs/${ref}`, `refs/tags/${ref}`, `refs/heads/${ref}`, `refs/remotes/${ref}`];

  const [name = null, ...shadowed] = candidates.filter((c) => names.includes(c));
  return { ...response, listing: { ...l, followed: { ref, name, shadowed } } };
}

function source(over: Partial<Corpus['sources'][number]> = {}): Corpus['sources'][number] {
  return {
    id: 's1',
    kind: 'workspace',
    rootPath: 'api-repo',
    useGitignore: true,
    maxFileBytes: 2 * 1024 * 1024,
    includeGlobs: [],
    excludeGlobs: [],
    fileCount: 12,
    ...over,
  };
}

function chunkSet(over: Partial<Corpus['chunkSets'][number]> = {}): Corpus['chunkSets'][number] {
  return {
    id: 'cs1',
    name: 'default',
    description: null,
    embeddingProvider: 'ollama',
    embeddingModel: 'nomic-embed-text',
    embeddingDimensions: 768,
    collectionName: 'dexicon_768',
    chunkSize: 768,
    chunkOverlap: 100,
    boundaryMode: 'paragraph',
    customBoundaryPattern: null,
    unitAware: true,
    sentenceAware: true,
    headingContext: true,
    titleContext: true,
    isDefault: true,
    state: 'ready',
    fileCount: 12,
    chunkCount: 114,
    pendingCount: 0,
    failedCount: 0,
    createdUtc: new Date().toISOString(),
    lastIndexedUtc: new Date().toISOString(),
    ...over,
  } as Corpus['chunkSets'][number];
}

function corpus(over: Partial<Corpus> = {}): Corpus {
  return {
    id: 'c1',
    name: 'docs',
    description: null,
    state: 'ready',
    createdUtc: new Date().toISOString(),
    lastIndexedUtc: new Date().toISOString(),
    sourceCount: 1,
    fileCount: 12,
    chunkCount: 114,
    skippedCount: 0,
    pendingCount: 0,
    failedCount: 0,
    sources: [source()],
    chunkSets: [],
    ...over,
  };
}

const props = {
  name: 'docs',
  live: {},
  onBack: vi.fn(),
  onRenamed: vi.fn(),
  onRefresh: async () => {},
  onError: vi.fn(),
};

beforeEach(() => {
  vi.clearAllMocks();
  getCorpus.mockResolvedValue(corpus());
  listFiles.mockResolvedValue({ files: [] });
  coverage.mockResolvedValue({ gaps: [] });
  updateSource.mockResolvedValue({});
  updateCorpus.mockResolvedValue({});
  repositoryRefs.mockImplementation(async (_path: string, ref?: string) => refsFor(ref));
  browse.mockResolvedValue({
    entries: [
      { name: 'api-repo', relativePath: 'api-repo', isDirectory: true, childCount: 4 },
      { name: 'notes', relativePath: 'notes', isDirectory: true, childCount: 2 },
      { name: 'README.md', relativePath: 'README.md', isDirectory: false, childCount: null },
    ],
  });
});

describe('the sources a corpus reads', () => {
  it('says what each source is actually doing, not just where it is', async () => {
    // Settable and invisible is the worst of both: the globs went into the database and
    // nothing could read them back out.
    getCorpus.mockResolvedValue(
      corpus({
        sources: [source({ includeGlobs: ['src/**'], excludeGlobs: ['**/vendor/**'] })],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('api-repo')).toBeInTheDocument();
    expect(screen.getByText(/\.gitignore respected/)).toBeInTheDocument();
    // The limit is for code and text; documents have the server's own.
    expect(screen.getByText(/code and text ≤ 2\.0 MB/)).toBeInTheDocument();
    expect(screen.getByText(/only src\/\*\*/)).toBeInTheDocument();
    expect(screen.getByText(/not \*\*\/vendor\/\*\*/)).toBeInTheDocument();
  });

  it('says so when .gitignore is being ignored', async () => {
    // The difference between indexing a repo and indexing its node_modules.
    getCorpus.mockResolvedValue(corpus({ sources: [source({ useGitignore: false })] }));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/\.gitignore ignored/)).toBeInTheDocument();
  });

  it('survives a server that does not send the globs at all', async () => {
    // The dev loop runs this UI against whatever container is up, which can be older than
    // the code. The first run of this screen against one blanked the page on
    // `undefined.length`: a whole screen lost to a field that had not shipped yet.
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          { id: 's1', kind: 'workspace', rootPath: 'api-repo', useGitignore: true, maxFileBytes: 1024 },
        ] as unknown as Corpus['sources'],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('api-repo')).toBeInTheDocument();
    expect(screen.getByText(/\.gitignore respected/)).toBeInTheDocument();
  });

  /**
   * A history source ignores the size cap and .gitignore, and what it counts is commits.
   * Rendering the file settings against one said it obeyed three things it does not
   * read, and called its commits files.
   */
  it('describes a history source by what it actually does', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          // Not the corpus's own total, which is rendered elsewhere on the page.
          source({ id: 's1', kind: 'workspace', rootPath: 'api-repo', fileCount: 37 }),
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 201,
            git: { ref: 'main', includeMessage: true, includeStat: true, includeDiff: true, maxDiffBytes: 65536, includeMerges: false },
          }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/201 commits/)).toBeInTheDocument();
    expect(screen.getByText(/37 files/)).toBeInTheDocument();
    expect(screen.getByText(/message, stat and diff/)).toHaveTextContent(/^main · message, stat and diff/);

    // One .gitignore line, for the workspace source, and none for the history one.
    expect(screen.getAllByText(/\.gitignore respected/)).toHaveLength(1);
  });

  /**
   * A source that also indexes stashes holds stashes and untracked files beside its commits. Found walking the
   * running app: the row said what a commit holds and nothing of the stashes, so the setting was invisible once saved.
   */
  it('says when a history source also indexes stashes, and counts its documents as documents', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 12,
            git: { ref: 'main', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, includeStashes: true },
          }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/message and stat/)).toHaveTextContent(/^main · message and stat · with stashes/);
    expect(screen.getByText(/12 documents/, { selector: 'span, div' })).toBeInTheDocument();
  });

  /**
   * Uploads are not walked. Their source stores int.MaxValue as its cap, and on the file
   * settings' line it read "upload · .gitignore ignored · code and text ≤ 2.0 GB", when the
   * server caps each upload as it arrives.
   */
  it('describes uploaded documents by what they are, not by the file settings', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({ id: 's1', rootPath: 'api-repo', fileCount: 12 }),
          source({ id: 's2', kind: 'upload', rootPath: null, useGitignore: false, maxFileBytes: 2_147_483_647, fileCount: 3 }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('uploaded documents')).toBeInTheDocument();
    expect(screen.getByText('attached on the Documents page')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Remove source uploaded documents' })).toBeInTheDocument();
    expect(screen.queryByText(/2\.0 GB/)).not.toBeInTheDocument();
    expect(screen.getAllByText(/\.gitignore/)).toHaveLength(1);
  });

  /**
   * The ref names what to follow and says nothing about whether it moves. A source over a
   * local branch nobody pulled indexed the same commits for three days, and every count
   * on this screen was correct.
   */
  it('says how old the newest commit of a history source is', async () => {
    const threeDaysAgo = new Date(Date.now() - 3 * 86_400_000 - 60_000).toISOString();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false },
            newestCommit: { sha: '9d2ef0633a530462b4091ad8226d1b02faadea84', authoredUtc: threeDaysAgo },
          }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    // What a sighted reader sees at a glance, hidden from a screen reader so the
    // sentence below is not read after it.
    const shown = await screen.findByText(/newest/, { selector: '[aria-hidden="true"]' });
    expect(shown).toHaveTextContent('newest 9d2ef06, 3d ago');
    expect(shown.querySelector('time')).toHaveAttribute('dateTime', threeDaysAgo);

    // The whole sha and the exact time, for comparing with git: in the title for a
    // pointer, and in text a screen reader reads, since a title is not reliably read.
    const spoken = screen.getByText(/newest commit/, { selector: '.sr-only' });
    expect(spoken).toHaveTextContent('newest commit 9d2ef0633a530462b4091ad8226d1b02faadea84');
    expect(spoken).toHaveTextContent('3d ago');
    expect(shown.parentElement).toHaveAttribute('title', expect.stringContaining('9d2ef0633a530462b4091ad8226d1b02faadea84'));
  });

  it('says nothing about a newest commit before one was found', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            kind: 'githistory', rootPath: 'api-repo', fileCount: 0,
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false },
            newestCommit: null,
          }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/message and stat/)).toBeInTheDocument();
    expect(screen.queryByText(/newest/)).not.toBeInTheDocument();
  });

  /**
   * A source at the workspace root has an empty path. It rendered with no name at all,
   * and its buttons were labelled "Remove source " with nothing after it.
   */
  it('names a source at the workspace root', async () => {
    getCorpus.mockResolvedValue(corpus({ sources: [source({ rootPath: '' })] }));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('workspace root')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Remove source workspace root' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Edit source workspace root' })).toBeInTheDocument();
  });

  /**
   * What each commit holds, from all three settings. It was read off the diff alone, so
   * a source with the message turned off still said "message and stat".
   */
  it('says what each commit holds from all three settings', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 201,
            git: { ref: 'main', includeMessage: false, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false },
          }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/stat only/)).toHaveTextContent(/main · stat only/);
    expect(screen.queryByText(/message and stat/)).not.toBeInTheDocument();
  });

  /**
   * The corpus total counts both kinds, so neither "files" nor "commits" is true of it.
   * Saying "files" contradicted the source row directly beneath it.
   */
  it('counts a mixed corpus in documents and a history-only one in commits', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        fileCount: 238,
        sources: [
          source({ id: 's1', kind: 'workspace' }),
          source({ id: 's2', kind: 'githistory' }),
        ],
      }),
    );

    // The number and the unit are separate JSX children, so this reads the rendered
    // text rather than one node: a matcher that only sees one node would report a
    // failure that is about the markup and not about the label.
    const says = (text: string) => (_: string, el: Element | null) =>
      (el?.textContent ?? '').replace(/\s+/g, ' ').includes(text);

    const { unmount } = render(<CorpusDetail {...props} />);
    expect(await screen.findAllByText(says('238 documents'))).not.toHaveLength(0);
    unmount();

    getCorpus.mockResolvedValue(
      corpus({ fileCount: 201, sources: [source({ id: 's2', kind: 'githistory' })] }),
    );

    render(<CorpusDetail {...props} />);
    expect(await screen.findAllByText(says('201 commits'))).not.toHaveLength(0);
  });

  it('tells a corpus with no sources what to do about it', async () => {
    getCorpus.mockResolvedValue(corpus({ sources: [] }));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/None. Add a source, or upload documents./)).toBeInTheDocument();
  });
});

describe('adding a source', () => {
  async function openAddSource() {
    const user = userEvent.setup();
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /add source/i }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('offers only folders that are really mounted', async () => {
    // A path you can type is a path you can get wrong; a file is not a source.
    const { dialog } = await openAddSource();

    await within(dialog).findByRole('button', { name: /api-repo/ });
    expect(within(dialog).getByRole('button', { name: /notes/ })).toBeInTheDocument();
    expect(within(dialog).queryByRole('button', { name: /README/ })).not.toBeInTheDocument();
  });

  it('can reach a folder that is not at the top level', async () => {
    // The whole reason this stopped being a flat list: `GET /api/workspaces` has always
    // taken a path and the UI never passed one, so a corpus could only ever be pointed at
    // a top-level directory. A shelf of books at books/manuals/Architecture was unreachable.
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    browse.mockResolvedValueOnce({
      entries: [{ name: 'manuals', relativePath: 'notes/manuals', isDirectory: true, childCount: 10 }],
    });
    await user.click(await within(dialog).findByRole('button', { name: /notes/ }));

    await waitFor(() => expect(browse).toHaveBeenLastCalledWith('notes'));
    await user.click(await within(dialog).findByRole('button', { name: /manuals/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ workspacePath: 'notes/manuals' });
  });

  it('will not submit without a folder', async () => {
    const { dialog } = await openAddSource();

    expect(within(dialog).getByRole('button', { name: /^Add source$/ })).toBeDisabled();
  });

  /**
   * The root is a choice like any other, made with its breadcrumb. A file source there
   * takes everything no deeper source claims, so the form says so and the button names it.
   */
  it('can choose the workspace root, and says what a file source there takes', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(within(dialog).getByRole('button', { name: 'workspace root' }));

    expect(within(dialog).getByText(/Indexing everything in the workspace root/)).toBeInTheDocument();
    expect(within(dialog).getByText(/indexes everything in the workspace/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: /^Add the workspace root$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ workspacePath: '' });
  });

  it('does not warn about a history source at the root, which is the repository only', async () => {
    const { user, dialog } = await openAddSource();

    await user.click(within(dialog).getByRole('button', { name: 'workspace root' }));
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    expect(within(dialog).queryByText(/indexes everything in the workspace/)).not.toBeInTheDocument();
    // Nor that it indexes everything beneath the folder, which is what a file source does.
    expect(within(dialog).queryByText(/Indexing everything/)).not.toBeInTheDocument();
    expect(within(dialog).getByText(/Reading the commit history of the repository at the workspace root/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /^Add source$/ })).toBeEnabled();
  });

  it('warns before indexing the same folder twice', async () => {
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));

    expect(within(dialog).getByText(/already indexes that folder/i)).toBeInTheDocument();
  });

  /**
   * Indexing a repository's files and its history is deliberately two sources over one
   * root. Warning on the path alone told the reader that the thing the feature exists
   * for was a mistake.
   */
  it('does not call the history source a duplicate of the file source', async () => {
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    expect(within(dialog).getByText(/already indexes that folder/i)).toBeInTheDocument();

    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    expect(within(dialog).queryByText(/already indexes that folder/i)).not.toBeInTheDocument();
  });

  it('still warns about a second history source on one folder', async () => {
    getCorpus.mockResolvedValue(
      corpus({ sources: [source({ kind: 'githistory', rootPath: 'api-repo' })] }),
    );
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    expect(within(dialog).queryByText(/already indexes/i)).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    expect(within(dialog).getByText(/already indexes that folder’s history/i)).toBeInTheDocument();
  });

  /**
   * A history source indexes commits, so the settings that describe files do not apply
   * to it. Leaving them on screen would offer a size cap and a .gitignore toggle for
   * work that reads neither, and sending them would leave a source whose displayed
   * filters describe something it does not do.
   */
  it('asks about commits instead of files when the history is wanted', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));

    expect(within(dialog).getByLabelText('Size limit (MB)')).toBeInTheDocument();

    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    expect(within(dialog).queryByLabelText('Size limit (MB)')).not.toBeInTheDocument();
    expect(within(dialog).queryByText(/Respect \.gitignore/)).not.toBeInTheDocument();
    expect(within(dialog).getByText(/^The diff$/)).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ gitHistory: true, git: { includeDiff: false } });
    expect(addSource.mock.calls[0][1].maxFileBytes).toBeUndefined();
    expect(addSource.mock.calls[0][1].useGitignore).toBeUndefined();
  });

  it('sends the diff setting when it is asked for', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));
    await user.click(within(dialog).getByRole('checkbox', { name: /^The diff/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ git: { includeDiff: true } });
  });

  /**
   * The add and edit dialogs share one set of history fields. A source over a checkout's
   * HEAD follows a local branch that moves only when someone pulls; choosing the ref when
   * the source is added is how that is avoided rather than repaired.
   */
  it('lets the ref be chosen when the history is added', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    await pickBranch(user, dialog, /^origin\/main · last commit/);
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({
      git: { ref: 'refs/remotes/origin/main', includeMessage: true },
    });
    expect(repositoryRefs).toHaveBeenCalledWith('api-repo', 'HEAD');
  });

  /**
   * A refusal belongs where the settings it names still are. Sent to the page, it landed
   * behind the dialog, which stayed open saying nothing.
   */
  it('shows a refusal in the dialog, which stays open', async () => {
    addSource.mockRejectedValue(new ApiError(400, 'Unusable history settings',
      "'main..other' is not a usable ref. Give a branch, a tag or a commit hash."));
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));
    await typeRef(user, dialog, 'main..other');
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    expect(await within(dialog).findByText(/is not a usable ref/)).toBeInTheDocument();
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(props.onError).not.toHaveBeenCalled();
  });

  it('sends the filters it is given, as a list and in bytes', async () => {
    // Globs are typed as a comma separated line and sent as an array; the limit is shown in
    // MB and sent in bytes. Both conversions are places to be quietly wrong.
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /notes/ }));

    await user.click(within(dialog).getByRole('checkbox', { name: 'Include: use the corpus default' }));
    await user.type(within(dialog).getByLabelText('Include'), 'src/**, docs/**');
    await user.click(within(dialog).getByRole('checkbox', { name: 'Exclude: use the corpus default' }));
    await user.type(within(dialog).getByLabelText('Exclude'), '**/vendor/**');
    await user.click(within(dialog).getByRole('checkbox', { name: '.gitignore: use the server default' }));
    await user.click(within(dialog).getByRole('checkbox', { name: /^Respect \.gitignore/ }));
    await user.click(within(dialog).getByRole('checkbox', { name: 'Size limit: use the server default' }));
    const limit = within(dialog).getByLabelText('Size limit (MB)');
    await user.clear(limit);
    await user.type(limit, '20');

    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource).toHaveBeenCalledWith('c1', {
      workspacePath: 'notes',
      useGitignore: false,
      maxFileBytes: 20 * 1024 * 1024,
      includeGlobs: ['src/**', 'docs/**'],
      excludeGlobs: ['**/vendor/**'],
    });
  });

  it('sends nothing for a filter left on its default, so the source follows the corpus', async () => {
    // Two failures guarded here. `''.split(',')` is `['']`, and a glob matching nothing
    // would exclude everything. And any value is an opinion: an empty ARRAY means "no
    // globs, whatever the corpus says", and the .gitignore setting and size cap this
    // dialog used to send for every source pinned each one against the corpus default, so
    // a default for either reached no source added here. Omitted is the only thing that
    // means "follow the corpus".
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddSource();

    await user.click(await within(dialog).findByRole('button', { name: /notes/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource).toHaveBeenCalledWith('c1', { workspacePath: 'notes' });
  });

  it('shows what each default is and where it comes from', async () => {
    // A default the reader cannot see is a value they are asked to accept blind.
    getCorpus.mockResolvedValue(corpus({
      defaults: { useGitignore: null, maxFileBytes: null, includeGlobs: null, excludeGlobs: ['**/*.pdf'] },
      configured: { useGitignore: true, maxFileBytes: 262_144, documentMaxBytes: 512 * 1024 * 1024 },
    }));
    const { dialog } = await openAddSource();

    expect(within(dialog).getByLabelText('Exclude')).toHaveValue('**/*.pdf');
    expect(within(dialog).getByLabelText('Exclude')).toBeDisabled();
    expect(within(dialog).getByRole('checkbox', { name: 'Exclude: use the corpus default' })).toBeChecked();

    expect(within(dialog).getByLabelText('Size limit (MB)')).toHaveValue(0.25);
    expect(within(dialog).getByRole('checkbox', { name: 'Size limit: use the server default' })).toBeChecked();
    expect(within(dialog).getByText(/have a separate limit \(512\.0 MB\)/)).toBeInTheDocument();

    expect(within(dialog).getByRole('checkbox', { name: /^Respect \.gitignore/ })).toBeChecked();
  });

  /**
   * What the source is comes first, and decides the rest. It was a checkbox after the
   * folder, among the file settings it switched off.
   */
  it('asks what to index before anything else', async () => {
    const { dialog } = await openAddSource();

    const kind = within(dialog).getByRole('radiogroup', { name: 'What to index' });
    expect(within(kind).getByRole('radio', { name: 'Files' })).toBeChecked();
    // Before the folder picker in reading order.
    const folder = within(dialog).getByRole('button', { name: 'workspace root' });
    expect(kind.compareDocumentPosition(folder) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});

describe('a count taken while the walk is running', () => {
  // A source added a moment ago sat at "no files" in the warning colour, beside a corpus
  // badge reading "indexing". A folder that has not been walked yet and one that a
  // mistyped path made empty are different problems, and they read identically.
  const twoSources = (over = {}) =>
    corpus({
      sources: [
        source({ id: 's1', rootPath: 'books/manuals', fileCount: 96 }),
        source({ id: 's2', rootPath: 'books/Dev', fileCount: 0 }),
      ],
      ...over,
    });

  it('does not call a source empty while the corpus is still indexing', async () => {
    getCorpus.mockResolvedValue(twoSources({ state: 'indexing' }));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('counting…')).toBeInTheDocument();
    expect(screen.queryByText('no files')).not.toBeInTheDocument();
  });

  it('marks a partial tally as partial rather than as a total', async () => {
    getCorpus.mockResolvedValue(twoSources({ state: 'indexing' }));

    render(<CorpusDetail {...props} />);

    // 96 is what has been counted so far, not what the folder holds. The unit is there
    // for the same reason it is on every other count, and "so far" is what stops it
    // reading as a total — so the assertion below is the one that matters.
    expect(await screen.findByText('96 files so far')).toBeInTheDocument();
    expect(screen.queryByText('96 files')).not.toBeInTheDocument();
  });

  it('takes a running job as indexing even before the corpus state catches up', async () => {
    // The stream knows within a second of a refresh starting; corpus.state is whatever the
    // last load returned, which on a fresh page is already stale.
    getCorpus.mockResolvedValue(twoSources({ state: 'ready' }));
    const live = { c1: { id: 'j1', corpusId: 'c1', state: 'running' } };

    render(<CorpusDetail {...props} live={live as never} />);

    expect(await screen.findByText('counting…')).toBeInTheDocument();
  });

  it('still says a folder brought in nothing once the walk has finished', async () => {
    // The warning this replaced is worth keeping: with the run over, an empty source is a
    // finding, and it is the only place a mistyped path shows up.
    getCorpus.mockResolvedValue(twoSources({ state: 'ready' }));

    render(<CorpusDetail {...props} />);

    const empty = await screen.findByText('no files');
    expect(empty.className).toMatch(/warn/);
    expect(screen.getByText('96 files')).toBeInTheDocument();
  });
});

describe('what each source contributed', () => {
  it('says nothing about it when there is only one source', async () => {
    // The corpus total IS the source total. Repeating it on the row is noise.
    getCorpus.mockResolvedValue(corpus({ sources: [source({ fileCount: 12 })] }));
    render(<CorpusDetail {...props} />);

    await screen.findByText('api-repo');
    expect(screen.queryByText('12 files')).not.toBeInTheDocument();
  });

  it('shows a count per source once there are several', async () => {
    getCorpus.mockResolvedValue(corpus({
      sources: [
        source({ id: 's1', rootPath: 'manuals/AI', fileCount: 34 }),
        source({ id: 's2', rootPath: 'manuals/Philosophy', fileCount: 12 }),
      ],
    }));
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('34 files')).toBeInTheDocument();
    expect(screen.getByText('12 files')).toBeInTheDocument();
  });

  it('calls out a source that brought in nothing', async () => {
    // A mistyped path, an over-eager exclude glob and an index that stopped early all
    // look identical from a corpus-level count: fine. This is the only place it shows.
    getCorpus.mockResolvedValue(corpus({
      sources: [
        source({ id: 's1', rootPath: 'manuals/AI', fileCount: 34 }),
        source({ id: 's2', rootPath: 'manuals/Typo', fileCount: 0 }),
      ],
    }));
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('no files')).toBeInTheDocument();
  });
});

describe('removing a source', () => {
  it('offers a remove control per source', async () => {
    getCorpus.mockResolvedValue(corpus({ sources: [source({ rootPath: 'manuals/AI' })] }));
    render(<CorpusDetail {...props} />);

    expect(await screen.findByRole('button', { name: /Remove source manuals\/AI/ })).toBeInTheDocument();
  });

  it('says what it costs before doing it', async () => {
    // Adding a folder is one click, so removing one should be too, but the cost has to
    // be stated, because the files leave every chunk set, not just the default one.
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus({ sources: [source({ rootPath: 'manuals/AI', fileCount: 34 })] }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source manuals\/AI/ }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/34 files leave the index/)).toBeInTheDocument();
    expect(within(dialog).getByText(/folder on disk is not changed/)).toBeInTheDocument();
    expect(removeSource).not.toHaveBeenCalled();
  });

  it('says what removing the upload source does, not what removing a folder does', async () => {
    // Removing it detaches every uploaded document of the corpus and deletes their chunks in every
    // chunk set. The documents are deleted unless another corpus holds them, and the next upload
    // creates the source again.
    // There is no folder and nothing to index again from scratch.
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus({
      sources: [source({ id: 's2', kind: 'upload', rootPath: null, useGitignore: false, maxFileBytes: 2_147_483_647, fileCount: 3 })],
    }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: 'Remove source uploaded documents' }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/3 documents leave the index immediately, in every chunk set of docs/)).toBeInTheDocument();
    expect(within(dialog).getByText(/uploaded documents are deleted unless another corpus uses them/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/folder/)).not.toBeInTheDocument();
    expect(within(dialog).queryByText(/indexed again/)).not.toBeInTheDocument();
  });

  it('says it removes one uploaded document in the singular', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus({
      sources: [source({ id: 's2', kind: 'upload', rootPath: null, useGitignore: false, fileCount: 1 })],
    }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: 'Remove source uploaded documents' }));

    expect(within(await screen.findByRole('dialog')).getByText(/Its 1 document leaves the index immediately/)).toBeInTheDocument();
  });

  it('keeps the folder wording for a history source', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus({
      sources: [source({ id: 's3', kind: 'githistory', rootPath: 'api-repo', fileCount: 174 })],
    }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source api-repo/ }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/174 commits leave the index/)).toBeInTheDocument();
    expect(within(dialog).getByText(/folder on disk is not changed/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/Documents page/)).not.toBeInTheDocument();
  });

  it('removes it only once confirmed', async () => {
    const user = userEvent.setup();
    removeSource.mockResolvedValue(undefined);
    getCorpus.mockResolvedValue(corpus({ sources: [source({ id: 's9', rootPath: 'manuals/AI' })] }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source manuals\/AI/ }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /^Remove source$/ }));

    await waitFor(() => expect(removeSource).toHaveBeenCalledWith('c1', 's9'));
  });

  it('cancels without removing anything', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus({ sources: [source({ rootPath: 'manuals/AI' })] }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source manuals\/AI/ }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /^Cancel$/ }));

    expect(removeSource).not.toHaveBeenCalled();
  });

  it('says why in the dialog when the server refuses', async () => {
    const user = userEvent.setup();
    removeSource.mockRejectedValue(new ApiError(409, 'Corpus busy', 'The corpus is being indexed. Try again when it finishes.'));
    getCorpus.mockResolvedValue(corpus({ sources: [source({ id: 's9', rootPath: 'manuals/AI' })] }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source manuals\/AI/ }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /^Remove source$/ }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/being indexed/);
    expect(props.onError).not.toHaveBeenCalled();
  });

  it('closes and reads the list again when the source was already removed', async () => {
    const user = userEvent.setup();
    removeSource.mockRejectedValue(new ApiError(404, 'No such source', 'it was removed while this request waited.'));
    getCorpus.mockResolvedValue(corpus({ sources: [source({ id: 's9', rootPath: 'manuals/AI' })] }));
    render(<CorpusDetail {...props} />);

    await user.click(await screen.findByRole('button', { name: /Remove source manuals\/AI/ }));
    const dialog = await screen.findByRole('dialog');
    const reads = getCorpus.mock.calls.length;
    await user.click(within(dialog).getByRole('button', { name: /^Remove source$/ }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await waitFor(() => expect(getCorpus.mock.calls.length).toBeGreaterThan(reads));
    expect(props.onError).not.toHaveBeenCalled();
  });
});

/**
 * Files the corpus has no row for.
 *
 * A file outside every source root is not skipped and not failed: it is absent. Nothing on
 * this page counted it, and a search for it returned other documents, which reads like a
 * ranking result rather than a gap. A real library indexed 95 of 138 files this way.
 *
 * The notice is only worth having if it stays quiet, so most of these are about when it
 * does not appear.
 */
describe('finding one file among many', () => {
  const file = (relativePath: string, id: string) => ({
    id,
    relativePath,
    status: 'indexed',
    chunkCount: 40,
    sizeBytes: 1024,
    statusDetail: null,
  });

  const shelf = [
    file('A Made-Up Manual of Imaginary Machines, 2nd Edition.epub', 'f1'),
    file('A Made-Up Manual of Imaginary Machines, 2nd Edition.pdf', 'f2'),
    file('An Invented Handbook.pdf', 'f3'),
    file('src/Dexicon.Core/Auth/ScopeResolver.cs', 'f4'),
  ];

  // Answers the query rather than returning the shelf whatever is asked, because the
  // filtering is the server's now. A mock that ignores `name` would let a component
  // that never sends it pass.
  beforeEach(() => listFiles.mockImplementation((_: string, opts: { name?: string } = {}) => {
    const matched = opts.name
      ? shelf.filter((f) => f.relativePath.toLowerCase().includes(opts.name!.toLowerCase()))
      : shelf;
    return Promise.resolve({ total: matched.length, chunkSet: 'default', files: matched });
  }));

  it('narrows a shelf of books to the one being looked for', async () => {
    // Ninety-six titles, alphabetical, each present twice. The status tabs do not help
    // when every one of them is indexed and you want a particular book.
    const user = userEvent.setup();
    render(<CorpusDetail {...props} />);

    await user.type(await screen.findByLabelText('Filter files by name'), 'made-up');

    // Both inside the wait. The titles that survive the filter are on screen before the
    // refetch as well, so asserting them first and the absence afterwards passes while
    // the debounced query is still in flight.
    await waitFor(() => {
      expect(screen.getAllByRole('button', { name: /A Made-Up Manual/ })).toHaveLength(2);
      expect(screen.queryByRole('button', { name: /An Invented Handbook/ })).not.toBeInTheDocument();
    });
  });

  it('says the whole corpus was searched rather than looking like an empty one', async () => {
    const user = userEvent.setup();
    render(<CorpusDetail {...props} />);

    await user.type(await screen.findByLabelText('Filter files by name'), 'zzzz');

    expect(await screen.findByText('No file matches your filter')).toBeInTheDocument();
    expect(screen.getByText(/Searched all 12 files in this corpus/)).toBeInTheDocument();
  });

  it('sets a document title in the body face and a path in monospace', async () => {
    // "…Who Have Not Yet Invented Anything, 3rd Edition.epub" wrapped as "3rd Editio / n.epub":
    // break-all is right for a path and wrong for a sentence.
    render(<CorpusDetail {...props} />);

    const book = await screen.findByRole('button', { name: /An Invented Handbook/ });
    expect(book.className).toMatch(/break-words/);
    expect(book.className).not.toMatch(/\bmono\b/);

    const path = screen.getByRole('button', { name: /ScopeResolver\.cs/ });
    expect(path.className).toMatch(/\bmono\b/);
    expect(path.className).toMatch(/break-all/);
  });
});

describe('files no source covers', () => {
  const gap = (over: Partial<{ directory: string; files: string[] }> = {}) => ({
    directory: 'books/manuals',
    files: ['An Invented Handbook.pdf'],
    ...over,
  });

  it('names the directory, the file, and what it means for search', async () => {
    coverage.mockResolvedValue({ gaps: [gap()] });

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/not in any source/)).toBeInTheDocument();
    expect(screen.getByText('books/manuals')).toBeInTheDocument();
    expect(screen.getByText('An Invented Handbook.pdf')).toBeInTheDocument();
    // The consequence, not just the fact. Without it this is a statistic.
    expect(screen.getByText(/Search cannot return it/)).toBeInTheDocument();
  });

  it('says nothing at all when every file is covered', async () => {
    // The ordinary case. A warning that appears when there is nothing to say is one that
    // gets ignored when there is.
    coverage.mockResolvedValue({ gaps: [] });

    render(<CorpusDetail {...props} />);

    await screen.findByText('api-repo');
    expect(screen.queryByText(/not in any source/)).not.toBeInTheDocument();
  });

  it('lists five files and counts the rest', async () => {
    coverage.mockResolvedValue({
      gaps: [gap({ files: Array.from({ length: 12 }, (_, i) => `book-${i + 1}.pdf`) })],
    });

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('book-5.pdf')).toBeInTheDocument();
    expect(screen.queryByText('book-6.pdf')).not.toBeInTheDocument();
    expect(screen.getByText(/and 7 more/)).toBeInTheDocument();
  });

  it('names the workspace root rather than leaving a blank', async () => {
    // The root is the empty string, and "files in  are covered by no source" is what that
    // renders as if it is passed straight through.
    coverage.mockResolvedValue({ gaps: [gap({ directory: '', files: ['README.md'] })] });

    render(<CorpusDetail {...props} />);

    // Named in the sentence and again on the button, which is why this asserts on both
    // rather than on a single match.
    expect(await screen.findByText('the workspace root')).toBeInTheDocument();
    expect(
      screen.getByRole('button', { name: /Add a source on the workspace root/ }),
    ).toBeInTheDocument();
  });

  it('opens the add-source form already pointed at the gap', async () => {
    // The fix is one click from the warning. Retyping a path read off a notice is where
    // this goes wrong.
    const user = userEvent.setup();
    coverage.mockResolvedValue({ gaps: [gap()] });

    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /Add a source on books\/manuals/ }));

    // The picker shows the chosen folder rather than holding it in a text field, so the
    // assertion is on what the reader sees it is about to index.
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText('books/manuals')).toBeInTheDocument();
    expect(within(dialog).getByText(/Indexing/)).toBeInTheDocument();
  });

  /**
   * A gap at the workspace root opened the form with the root chosen, and the form could
   * not be sent: the root is the empty string, and the submit was disabled while the path
   * was falsy. The notice's own button led somewhere with no way forward.
   */
  it('adds a source on the workspace root from a gap there', async () => {
    const user = userEvent.setup();
    addSource.mockResolvedValue({});
    coverage.mockResolvedValue({ gaps: [gap({ directory: '', files: ['README.md'] })] });

    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /Add a source on the workspace root/ }));

    // The form's own submit, found by what it is rather than by its label.
    const dialog = await screen.findByRole('dialog');
    const submit = dialog.querySelector<HTMLButtonElement>('button[type="submit"]');
    expect(submit).not.toBeNull();
    await user.click(submit!);

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ workspacePath: '' });
  });

  it('keeps the page when the endpoint is missing or fails', async () => {
    // The dev loop serves this UI against whatever container is up, which can predate the
    // endpoint entirely. A missing warning is not a broken page, and onError would put a
    // banner on the screen for something the reader can do nothing about.
    coverage.mockRejectedValue(new Error('404'));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('api-repo')).toBeInTheDocument();
    expect(screen.queryByText(/not in any source/)).not.toBeInTheDocument();
    expect(props.onError).not.toHaveBeenCalled();
  });
});

/**
 * Changing a source's filters, and the corpus default they fall back to.
 *
 * Filters were write-once: set when the folder was added and unreachable afterwards, so
 * changing one meant deleting the source, which drops its files from every chunk set, and
 * re-embedding the folder from scratch.
 *
 * The distinction these protect is null against empty. A source with no opinion follows
 * the corpus; a source with an empty list has decided on none. The UI has to send those
 * two differently, or a reset silently re-pins whatever was on screen.
 */
describe('editing a source filter', () => {
  const owning = (over: Partial<Corpus['sources'][number]> = {}) =>
    corpus({
      defaults: {
        useGitignore: false,
        maxFileBytes: 64 * 1024 * 1024,
        includeGlobs: null,
        excludeGlobs: ['**/*.pdf'],
      },
      sources: [source({
        rootPath: 'books/manuals/AI',
        useGitignore: false,
        maxFileBytes: 64 * 1024 * 1024,
        excludeGlobs: ['**/*.pdf'],
        ownUseGitignore: null,
        ownMaxFileBytes: null,
        ownIncludeGlobs: null,
        ownExcludeGlobs: null,
        ...over,
      })] as Corpus['sources'],
    }) as Corpus;

  async function openEdit(c: Corpus) {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(c);
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /Edit source books\/manuals\/AI/ }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('says which values are the corpus and not this source', async () => {
    // Without it a reader takes every value for one they typed here, and editing the
    // corpus default looks like it did nothing.
    getCorpus.mockResolvedValue(owning());
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/some filters from the corpus/)).toBeInTheDocument();
  });

  it('says nothing about inheritance when the source sets everything itself', async () => {
    getCorpus.mockResolvedValue(owning({
      ownUseGitignore: false,
      ownMaxFileBytes: 64 * 1024 * 1024,
      ownIncludeGlobs: [],
      ownExcludeGlobs: ['**/*.pdf'],
    }));
    render(<CorpusDetail {...props} />);

    await screen.findByText('books/manuals/AI');
    expect(screen.queryByText(/some filters from the corpus/)).not.toBeInTheDocument();
  });

  it('says nothing when the corpus sets no defaults to inherit', async () => {
    // Found by looking at the real library: every source there inherits the ABSENCE of
    // globs, so an "inherited" word appeared on all ten rows and said nothing. A label on
    // every row is one a reader learns to skip.
    getCorpus.mockResolvedValue(corpus({
      sources: [source({ rootPath: 'books/manuals/AI' })],
    }));
    render(<CorpusDetail {...props} />);

    await screen.findByText('books/manuals/AI');
    expect(screen.queryByText(/from the corpus/)).not.toBeInTheDocument();
  });

  it('shows what each followed field would actually be', async () => {
    // A tick saying only "use the corpus default" asks someone to accept a value they
    // cannot see, which is the one thing the control is for.
    const { dialog } = await openEdit(owning());

    expect(within(dialog).getByRole('checkbox', { name: /^Respect \.gitignore/ })).not.toBeChecked();
    expect(within(dialog).getByLabelText('Exclude')).toHaveValue('**/*.pdf');
    expect(within(dialog).getByLabelText('Size limit (MB)')).toHaveValue(64);
    for (const field of ['Include', 'Exclude', '.gitignore', 'Size limit']) {
      expect(within(dialog).getByRole('checkbox', { name: `${field}: use the corpus default` })).toBeChecked();
    }
  });

  /**
   * The server's value where the corpus sets none. The dialog showed the source's own value
   * as the default, so a source pinned at 64 MB offered "corpus default (64.0 MB)" when
   * following it gave 256 KB.
   */
  it('offers the server’s value as the default where the corpus sets none', async () => {
    const { user, dialog } = await openEdit(corpus({
      configured: { useGitignore: true, maxFileBytes: 262_144, documentMaxBytes: 512 * 1024 * 1024 },
      sources: [source({ rootPath: 'books/manuals/AI', maxFileBytes: 64 * 1024 * 1024, ownMaxFileBytes: 64 * 1024 * 1024 })],
    }));

    const limit = within(dialog).getByLabelText('Size limit (MB)');
    const followServer = within(dialog).getByRole('checkbox', { name: 'Size limit: use the server default' });
    expect(limit).toHaveValue(64);
    expect(followServer).not.toBeChecked();

    await user.click(followServer);

    expect(limit).toHaveValue(0.25);
    expect(limit).toBeDisabled();
  });

  /**
   * Lists are shown on one line and read back from it. Splitting `:(glob,icase)docs/*.md` at its comma would send
   * two patterns the server refuses, and the form re-sends a list it was not asked to change.
   */
  it('sends lists holding pathspec magic with a comma back as they were stored', async () => {
    const include = [':(glob,icase)docs/*.md', 'src/**'];
    const exclude = [':(top,exclude)vendor', '**/*.min.js'];
    const { user, dialog } = await openEdit(owning({
      ownIncludeGlobs: include, includeGlobs: include, ownExcludeGlobs: exclude, excludeGlobs: exclude,
    }));

    expect(within(dialog).getByPlaceholderText('src/**, docs/**')).toHaveValue(include.join(', '));
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    const body = updateSource.mock.calls[0][2];
    expect(body.includeGlobs).toEqual(include);
    expect(body.excludeGlobs).toEqual(exclude);
  });
  it('clears every field the source still inherits', async () => {
    const { user, dialog } = await openEdit(owning());

    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    const body = updateSource.mock.calls[0][2];
    expect(body.clear).toEqual(
      expect.arrayContaining(['useGitignore', 'maxFileBytes', 'includeGlobs', 'excludeGlobs']),
    );
    // Sent alongside a clear, a value would re-pin the field the reader just released.
    expect(body.excludeGlobs).toBeUndefined();
  });

  it('sends an override when a field is taken off the default', async () => {
    const { user, dialog } = await openEdit(owning());

    await user.click(within(dialog).getByRole('checkbox', { name: 'Exclude: use the corpus default' }));
    const globs = within(dialog).getByPlaceholderText('**/vendor/**, *.min.js');
    await user.clear(globs);
    await user.type(globs, '**/*.epub');
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    const body = updateSource.mock.calls[0][2];
    expect(body.excludeGlobs).toEqual(['**/*.epub']);
    expect(body.clear).not.toContain('excludeGlobs');
  });

  it('can say none at all against a corpus that excludes something', async () => {
    // The case null-versus-empty exists for. A cleared box that is not inherited is an
    // empty array, which is an override rather than an absence.
    const { user, dialog } = await openEdit(owning());

    await user.click(within(dialog).getByRole('checkbox', { name: 'Exclude: use the corpus default' }));
    await user.clear(within(dialog).getByPlaceholderText('**/vendor/**, *.min.js'));
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].excludeGlobs).toEqual([]);
  });

  it('refuses a cap of zero rather than indexing nothing', async () => {
    const { user, dialog } = await openEdit(owning());

    await user.click(within(dialog).getByRole('checkbox', { name: 'Size limit: use the corpus default' }));
    const cap = within(dialog).getByLabelText('Size limit (MB)');
    await user.clear(cap);
    await user.type(cap, '0');

    expect(await within(dialog).findByText(/A limit of zero would index no files/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /^Save changes$/ })).toBeDisabled();
  });

  it('accepts a cap that is not a round number of megabytes', async () => {
    // Found in a browser, not here: `step` on a number input makes anything off the grid
    // invalid, and an invalid field makes the browser refuse to submit the form WITHOUT
    // saying anything. A source on the 256 KB default is 0.25 MB, which is not 0.01 + n/2,
    // so its own edit dialog could not be saved and nothing on screen said why.
    //
    // A size cap is a free value. There is no grid for it to be on.
    const { dialog } = await openEdit(owning({ ownMaxFileBytes: 262_144, maxFileBytes: 262_144 }));

    const cap = within(dialog).getByLabelText('Size limit (MB)') as HTMLInputElement;

    expect(cap.value).toBe('0.25');
    expect(cap.validity.stepMismatch).toBe(false);
    expect(cap.checkValidity()).toBe(true);
    expect(cap.form!.checkValidity()).toBe(true);
  });
});

/**
 * A history source's settings after it was added. The row had no editor, so changing the
 * ref meant the API or removing the source and re-reading every commit.
 */
describe('editing a history source', () => {
  const history = () =>
    corpus({
      sources: [
        source({
          id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
          includeGlobs: [], ownIncludeGlobs: null,
          git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
        }),
      ],
    });

  async function openEditor() {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(history());
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('sends every setting, since the server replaces them all', async () => {
    updateSource.mockResolvedValue({});
    const { user, dialog } = await openEditor();

    await pickBranch(user, dialog, /^origin\/main · last commit/);
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    const [name, id, body] = updateSource.mock.calls[0];
    expect([name, id]).toEqual(['c1', 's2']);
    expect(body.git).toEqual({
      ref: 'refs/remotes/origin/main', includeMessage: true, includeStat: true, includeDiff: false,
      maxDiffBytes: 65536, includeMerges: false, maxCommits: null, keepIndexed: false, since: null,
      includeStashes: false,
    });
    // Following the corpus, as the source did before: nothing new pinned against it.
    expect(body.clear).toEqual(['includeGlobs']);
    expect(body.includeGlobs).toBeUndefined();
  });

  /**
   * Stashes add documents and alter none, as merges do, so ticking the box is not a re-read.
   * A source stored before the setting existed has no value for it and shows it off.
   */
  it('sends the stashes setting, and does not call turning it on a re-read', async () => {
    updateSource.mockResolvedValue({});
    const { user, dialog } = await openEditor();

    const stashes = within(dialog).getByRole('checkbox', { name: /^Stashes/ });
    expect(stashes).not.toBeChecked();

    await user.click(stashes);
    expect(within(dialog).getByText(/The rest are not indexed again/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/saving reads and embeds every commit again/)).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));
    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].git.includeStashes).toBe(true);
  });

  it('shows a refusal in the dialog, which stays open', async () => {
    // What the server says of a ref git cannot be asked with. Reported anywhere else, it
    // lands behind the dialog, and closing it would say the save had worked.
    updateSource.mockRejectedValue(new ApiError(400, 'Unusable history settings',
      "'main..other' is not a usable ref. Give a branch, a tag or a commit hash."));
    const { user, dialog } = await openEditor();

    await typeRef(user, dialog, 'main..other');
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    expect(await within(dialog).findByText(/is not a usable ref/)).toBeInTheDocument();
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(props.onError).not.toHaveBeenCalled();
  });

  /**
   * The two kinds of change cost different amounts. Which commits are selected adds and
   * removes documents; what a document holds changes every one of them.
   */
  it('says when a change re-reads every commit', async () => {
    const { user, dialog } = await openEditor();

    await pickBranch(user, dialog, /^origin\/main · last commit/);
    expect(within(dialog).getByText(/The rest are not indexed again/)).toBeInTheDocument();

    await user.click(within(dialog).getByRole('checkbox', { name: /^The diff/ }));
    expect(within(dialog).getByText(/saving reads and embeds every commit again/)).toBeInTheDocument();
  });

  /**
   * The content fingerprint sorts the paths before hashing, so the same paths in another
   * order make the same documents and nothing is re-read. Warning otherwise would put
   * someone off a harmless save.
   */
  it('does not call reordering the paths a re-read, and does call a new path one', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: ['src/**', 'docs/**'], ownIncludeGlobs: ['src/**', 'docs/**'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    const paths = within(dialog).getByLabelText('Paths');
    await user.clear(paths);
    await user.type(paths, 'docs/**, src/**');
    expect(within(dialog).getByText(/The rest are not indexed again/)).toBeInTheDocument();

    await user.type(paths, ', tests/**');
    expect(within(dialog).getByText(/saving reads and embeds every commit again/)).toBeInTheDocument();
  });

  /**
   * The server fingerprints the paths as git is given them, so `docs` and `/docs` are one filter. Warning of a
   * re-read when one is edited into the other would put someone off a harmless save.
   */
  it('does not call a leading slash on a path a re-read, and does call a different path one', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: ['docs'], ownIncludeGlobs: ['docs'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    const paths = within(dialog).getByLabelText('Paths');
    await user.clear(paths);
    await user.type(paths, '/docs');
    expect(within(dialog).getByText(/The rest are not indexed again/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/saving reads and embeds every commit again/)).not.toBeInTheDocument();

    await user.clear(paths);
    await user.type(paths, 'src');
    expect(within(dialog).getByText(/saving reads and embeds every commit again/)).toBeInTheDocument();
  });

  /**
   * A comma inside pathspec magic is part of the pattern. The list is shown on one line and read back
   * from it, so splitting at that comma rewrote a stored `:(glob,icase)docs/*.md` as two patterns git rejects.
   */
  it('sends a stored list holding magic with a comma back as it was stored', async () => {
    updateSource.mockResolvedValue({});
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: [':(glob,icase)docs/*.md', 'src/**'], ownIncludeGlobs: [':(glob,icase)docs/*.md', 'src/**'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    const paths = within(dialog).getByLabelText('Paths');
    expect(paths).toHaveValue(':(glob,icase)docs/*.md, src/**');
    await user.type(paths, ', tests/**');
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].includeGlobs).toEqual([':(glob,icase)docs/*.md', 'src/**', 'tests/**']);
  });

  /**
   * The paths are read back from the one-line field to judge a change. Reading `:(glob,icase)docs/*.md` as two
   * patterns made the same paths in another order a different set, and the editor called a harmless save a re-read.
   */
  it('compares paths holding magic with a comma as the paths they are', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: [':(glob,icase)docs/*.md', 'src'], ownIncludeGlobs: [':(glob,icase)docs/*.md', 'src'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    const paths = within(dialog).getByLabelText('Paths');
    await user.clear(paths);
    await user.type(paths, 'src, :(glob,icase)docs/*.md');
    expect(within(dialog).queryByText(/saving reads and embeds every commit again/)).not.toBeInTheDocument();

    await user.type(paths, ', tests');
    expect(within(dialog).getByText(/saving reads and embeds every commit again/)).toBeInTheDocument();
  });

  /**
   * An element with a comma outside magic is shown on one line and would be read back as two. An untouched
   * field is not read back: it sends no paths, and the editor does not call the save a re-read.
   */
  it('sends no paths and warns of nothing when the paths field is left alone', async () => {
    updateSource.mockResolvedValue({});
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: ['a,b.txt'], ownIncludeGlobs: ['a,b.txt'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByLabelText('Paths')).toHaveValue('a,b.txt');
    expect(within(dialog).queryByText(/saving reads and embeds every commit again/)).not.toBeInTheDocument();
    await pickBranch(user, dialog, /^origin\/main · last commit/);
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    const body = updateSource.mock.calls[0][2];
    expect(body.includeGlobs).toBeUndefined();
    expect(body.clear).toEqual([]);
  });

  it('sends the paths once the field is edited', async () => {
    updateSource.mockResolvedValue({});
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174,
            includeGlobs: ['docs'], ownIncludeGlobs: ['docs'],
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    const paths = within(dialog).getByLabelText('Paths');
    await user.clear(paths);
    await user.type(paths, 'docs, src');
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].includeGlobs).toEqual(['docs', 'src']);
  });
  /**
   * Keeping is a property of a limit: without one every commit is indexed already, and the
   * server refuses the setting there. Offered only beside a limit, and cleared with it.
   */
  it('offers keeping indexed commits only beside a commit limit', async () => {
    updateSource.mockResolvedValue({});
    const { user, dialog } = await openEditor();

    expect(within(dialog).queryByRole('checkbox', { name: /Keep commits once indexed/ })).not.toBeInTheDocument();

    const limit = within(dialog).getByLabelText(/Newest commits only/);
    await user.type(limit, '500');
    await user.click(within(dialog).getByRole('checkbox', { name: /Keep commits once indexed/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].git).toMatchObject({ maxCommits: 500, keepIndexed: true });
  });

  it('clears keeping when the limit is cleared', async () => {
    updateSource.mockResolvedValue({});
    const { user, dialog } = await openEditor();

    const limit = within(dialog).getByLabelText(/Newest commits only/);
    await user.type(limit, '500');
    await user.click(within(dialog).getByRole('checkbox', { name: /Keep commits once indexed/ }));
    await user.clear(limit);

    expect(within(dialog).queryByRole('checkbox', { name: /Keep commits once indexed/ })).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));

    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].git).toMatchObject({ maxCommits: null, keepIndexed: false });
  });

  it('warns that turning keeping off removes what is past the limit', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(
      corpus({
        sources: [
          source({
            id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 900,
            includeGlobs: [], ownIncludeGlobs: null,
            git: { ref: 'HEAD', includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: 500, keepIndexed: true, since: null },
          }),
        ],
      }),
    );
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).queryByText(/removes every commit except/)).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('checkbox', { name: /Keep commits once indexed/ }));
    expect(within(dialog).getByText(/the refresh removes every commit except the newest\s+500\s+from the index/)).toBeInTheDocument();
  });

  it('is not offered the file settings', async () => {
    const { dialog } = await openEditor();

    expect(within(dialog).queryByLabelText('Size limit (MB)')).not.toBeInTheDocument();
    expect(within(dialog).queryByText(/Respect \.gitignore/)).not.toBeInTheDocument();
    expect(within(dialog).queryByLabelText(/Exclude/)).not.toBeInTheDocument();
  });
});

/**
 * What a history source follows, picked from the repository.
 *
 * It was a text box, and nothing said a local branch was behind: dexhistory sat on one 52
 * commits behind origin/main for three days with every count correct.
 */
describe('choosing what a history source follows', () => {
  async function openAddHistory() {
    const user = userEvent.setup();
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /add source/i }));
    const dialog = await screen.findByRole('dialog');
    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));
    return { user, dialog };
  }

  const historyAt = (ref: string, tracking: Corpus['sources'][number]['tracking'] = null) =>
    corpus({
      sources: [
        source({
          id: 's2', kind: 'githistory', rootPath: 'api-repo', fileCount: 174, includeGlobs: [], ownIncludeGlobs: null,
          git: { ref, includeMessage: true, includeStat: true, includeDiff: false, maxDiffBytes: 65536, includeMerges: false, maxCommits: null, since: null },
          tracking,
        }),
      ],
    });

  it('follows the checked-out branch by default and says how far behind it is', async () => {
    const { dialog } = await openAddHistory();

    expect(await within(dialog).findByRole('radio', { name: 'Checked-out branch' })).toHaveAttribute('aria-checked', 'true');
    expect(await within(dialog).findByText(/currently checked out/)).toHaveTextContent(
      /Indexes main, the branch that is currently checked out, 52 behind origin\/main as of the last fetch 3d ago/);
  });

  it('offers the upstream when the checked-out branch is behind', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddHistory();

    await user.click(await within(dialog).findByRole('button', { name: 'Follow origin/main instead' }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1].git.ref).toBe('refs/remotes/origin/main');
  });

  it('says a picked local branch is behind, and offers its upstream there too', async () => {
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddHistory();

    // "A branch" starts on the branch the checkout has out.
    await user.click(await within(dialog).findByRole('radio', { name: 'A branch' }));
    expect(await within(dialog).findByText(/main is 52 behind origin\/main as of the last fetch/)).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Follow origin/main instead' }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1].git.ref).toBe('refs/remotes/origin/main');
  });

  it('lists local, remote-tracking and prefetched branches, and says how current each group is', async () => {
    const { user, dialog } = await openAddHistory();

    await user.click(await within(dialog).findByRole('radio', { name: 'A branch' }));
    await user.click(within(dialog).getByRole('combobox', { name: 'Branch' }));

    const options = (await screen.findAllByRole('option')).map((o) => o.textContent);
    expect(options).toEqual([
      'main · 52 behind origin/main',
      "feat+x · cannot be followed. 'refs/heads/feat+x' is not a usable ref. Give a branch, a tag or a commit hash.",
      'origin/main · last commit 3d ago',
      'origin/main (prefetched) · last commit 3d ago, differs from origin/main',
    ]);
    expect(screen.getByText(/^Remote-tracking, last git fetch 3d ago/)).toBeInTheDocument();
    expect(screen.getByText(/^Prefetched by git maintenance/)).toBeInTheDocument();
  });

  it('shows a branch it cannot follow, disabled, with the reason', async () => {
    const { user, dialog } = await openAddHistory();

    await user.click(await within(dialog).findByRole('radio', { name: 'A branch' }));
    await user.click(within(dialog).getByRole('combobox', { name: 'Branch' }));

    // In its text, which is also its accessible name. A title would be the only place, and a
    // disabled item takes no pointer events, so nothing could hover it to read one.
    const refused = await screen.findByRole('option', { name: /feat\+x · cannot be followed\. .*not a usable ref/ });
    expect(refused).toHaveAttribute('aria-disabled', 'true');
  });

  it('does not start A branch on a checked-out branch it cannot follow', async () => {
    repositoryRefs.mockResolvedValue(refs({ head: { branch: 'refs/heads/feat+x', sha: 'b'.repeat(40) } }));
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddHistory();

    await user.click(await within(dialog).findByRole('radio', { name: 'A branch' }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1].git.ref).toBe('refs/heads/main');
  });

  it('says why an upstream it cannot follow is not offered instead', async () => {
    const reason = "'refs/remotes/origin/feat+x' is not a usable ref. Give a branch, a tag or a commit hash.";
    const listing = refs().listing!;
    const [main, ...rest] = listing.local.refs;
    repositoryRefs.mockResolvedValue(refs({
      local: {
        ...listing.local,
        refs: [{ ...main, upstream: { ...main.upstream!, name: 'refs/remotes/origin/feat+x', shortName: 'origin/feat+x', refusal: reason } }, ...rest],
      },
    }));
    const { user, dialog } = await openAddHistory();

    expect(await within(dialog).findByText(/cannot be followed instead/)).toHaveTextContent(
      `origin/feat+x cannot be followed instead. ${reason}`);
    expect(within(dialog).queryByRole('button', { name: /instead/ })).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('radio', { name: 'A branch' }));
    expect(await within(dialog).findByText(/cannot be followed instead/)).toBeInTheDocument();
    expect(within(dialog).queryByRole('button', { name: /instead/ })).not.toBeInTheDocument();
  });

  it('falls back to typing a ref when the branches cannot be listed', async () => {
    repositoryRefs.mockRejectedValue(new ApiError(503, 'Could not run git', 'git could not be started.'));
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddHistory();

    expect(await within(dialog).findByText(/branches could not be listed/)).toHaveTextContent(/git could not be started/);
    expect(within(dialog).queryByRole('radio', { name: 'A branch' })).not.toBeInTheDocument();

    // Shown without being chosen: the box is the one control left that says what is followed.
    expect(within(dialog).getByRole('radio', { name: 'Other ref' })).toBeChecked();
    expect(within(dialog).getByLabelText('Ref')).toHaveValue('HEAD');

    await typeRef(user, dialog, 'v1.2.0');
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));
    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1].git.ref).toBe('v1.2.0');
  });

  it('says a folder that is not a repository has no history of its own, and offers the box', async () => {
    repositoryRefs.mockResolvedValue({ path: 'api-repo', isRepository: false, listing: null });
    const { dialog } = await openAddHistory();

    expect(await within(dialog).findByText(/not a repository's root/)).toBeInTheDocument();
    expect(within(dialog).getByRole('radio', { name: 'Other ref' })).toBeChecked();
    expect(within(dialog).getByLabelText('Ref')).toHaveValue('HEAD');
  });

  it('offers the box before a folder is chosen, and the checked-out branch once it is', async () => {
    const user = userEvent.setup();
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /add source/i }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('radio', { name: 'Commit history' }));

    expect(within(dialog).getByText('Choose a folder to list its branches.')).toBeInTheDocument();
    expect(within(dialog).getByLabelText('Ref')).toHaveValue('HEAD');

    await user.click(await within(dialog).findByRole('button', { name: /api-repo/ }));
    expect(await within(dialog).findByText(/the branch that is currently checked out/)).toBeInTheDocument();
    expect(within(dialog).getByRole('radio', { name: 'Checked-out branch' })).toBeChecked();
  });

  it('says what the checked-out branch means when it is chosen without a listing', async () => {
    repositoryRefs.mockRejectedValue(new ApiError(503, 'Could not run git', 'git could not be started.'));
    const { user, dialog } = await openAddHistory();
    await within(dialog).findByText(/branches could not be listed/);

    await user.click(within(dialog).getByRole('radio', { name: 'Checked-out branch' }));
    expect(within(dialog).getByText(/each time the source refreshes/)).toBeInTheDocument();
  });

  it('returns to the checked-out branch when the folder changes', async () => {
    // A branch belongs to the repository it was picked from; another folder's may not have it.
    addSource.mockResolvedValue({});
    const { user, dialog } = await openAddHistory();
    await pickBranch(user, dialog, /^origin\/main · last commit/);

    await user.click(within(dialog).getByRole('button', { name: /notes/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Add source$/ }));

    await waitFor(() => expect(addSource).toHaveBeenCalled());
    expect(addSource.mock.calls[0][1]).toMatchObject({ workspacePath: expect.stringContaining('notes'), git: { ref: 'HEAD' } });
  });

  it('does not rewrite a short branch name on an unchanged save', async () => {
    // A source saved before the picker holds `origin/main`. It shows as picked, and a save
    // that changes nothing else sends it as it was.
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('origin/main'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByRole('radio', { name: 'A branch' })).toHaveAttribute('aria-checked', 'true');
    expect(within(dialog).getByRole('combobox', { name: 'Branch' })).toHaveTextContent(/origin\/main/);

    await user.click(within(dialog).getByRole('button', { name: /^Save changes$/ }));
    await waitFor(() => expect(updateSource).toHaveBeenCalled());
    expect(updateSource.mock.calls[0][2].git.ref).toBe('origin/main');
    expect(repositoryRefs).toHaveBeenCalledWith('api-repo', 'origin/main');
  });

  it('does not show a short name as the branch when git would walk a tag of that name', async () => {
    // git resolves `main` to the tag before the branch, and the listing holds no tags, so
    // only the server's resolution can say which one the source follows.
    repositoryRefs.mockImplementation(async (_path: string, ref?: string) => refsFor(ref, ['refs/tags/main']));
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('main'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByText(/both a tag and a branch/)).toHaveTextContent(
      'main is the name of both a tag and a branch in this repository. git uses the tag, so the tag is indexed.',
    );
    expect(within(dialog).getByRole('radio', { name: 'Other ref' })).toHaveAttribute('aria-checked', 'true');
    expect(within(dialog).getByLabelText('Ref')).toHaveValue('main');
  });

  it('shows a short name as the branch git resolves it to', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('main'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByRole('radio', { name: 'A branch' })).toHaveAttribute('aria-checked', 'true');
    expect(within(dialog).getByRole('combobox', { name: 'Branch' })).toHaveTextContent(/^main/);
    expect(within(dialog).queryByText(/both a tag and a branch/)).not.toBeInTheDocument();
  });

  it('keeps the Ref box while what is typed in it names a listed branch', async () => {
    repositoryRefs.mockImplementation(async (_path: string, ref?: string) => refsFor(ref, ['refs/tags/v1.2.0']));
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('v1.2.0'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');
    const ref = await within(dialog).findByDisplayValue('v1.2.0');
    await within(dialog).findByRole('radio', { name: 'A branch' });

    await user.clear(ref);
    await user.type(ref, 'refs/heads/main-old');

    expect(within(dialog).getByLabelText('Ref')).toHaveValue('refs/heads/main-old');
  });

  it('keeps a tag as Other ref, with no note when it hides nothing', async () => {
    repositoryRefs.mockImplementation(async (_path: string, ref?: string) => refsFor(ref, ['refs/tags/v1.2.0']));
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('v1.2.0'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByRole('radio', { name: 'Other ref' })).toHaveAttribute('aria-checked', 'true');
    expect(within(dialog).getByLabelText('Ref')).toHaveValue('v1.2.0');
    expect(within(dialog).queryByText(/both a tag and a branch/)).not.toBeInTheDocument();
  });

  it('says a tag hides a branch the listing does not hold', async () => {
    // Past the cap, the branch is not in the list; the server still reports what the tag hides.
    repositoryRefs.mockResolvedValue({
      ...refs(),
      listing: { ...refs().listing!, followed: { ref: 'release', name: 'refs/tags/release', shadowed: ['refs/heads/release'] } },
    });
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(historyAt('release'));
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit source api-repo' }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByText(/both a tag and a branch/)).toHaveTextContent(/^release is the name of both a tag and a branch/);
  });

  it('says on the row how far behind its upstream the followed branch was', async () => {
    getCorpus.mockResolvedValue(historyAt('HEAD', {
      ref: 'HEAD', branch: 'refs/heads/main', observedUtc: new Date().toISOString(), lastFetchUtc: threeDaysAgo(),
      upstream: { name: 'refs/remotes/origin/main', shortName: 'origin/main', ahead: 0, behind: 52, gone: false },
    }));
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/52 behind origin\/main/)).toHaveTextContent('· 52 behind origin/main as of the fetch 3d ago');
    expect(screen.getByText(/message and stat/)).toHaveTextContent(/^HEAD \(main\)/);
  });

  it('says on the row when a followed remote was last fetched', async () => {
    getCorpus.mockResolvedValue(historyAt('refs/remotes/origin/main', {
      ref: 'refs/remotes/origin/main', branch: null, upstream: null,
      observedUtc: new Date().toISOString(), lastFetchUtc: threeDaysAgo(),
    }));
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/message and stat/)).toHaveTextContent(/^origin\/main · fetched 3d ago · message and stat/);
  });
});

describe('the corpus default filters', () => {
  async function openDefaults(c: Corpus) {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(c);
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: /Default filters/ }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('says that saving rescans, when there is a source to rescan', async () => {
    const { dialog } = await openDefaults(corpus());
    expect(within(dialog).getByText(/Saving a change rescans the corpus/)).toBeInTheDocument();
  });

  it('sends globs the sources will inherit', async () => {
    const { user, dialog } = await openDefaults(corpus());

    await user.type(within(dialog).getByLabelText('Exclude'), '**/*.test.ts');
    await user.click(within(dialog).getByRole('button', { name: /^Save defaults$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0][1].defaults).toMatchObject({ excludeGlobs: ['**/*.test.ts'] });
    expect(updateCorpus.mock.calls[0][0]).toBe('c1');
  });

  it('sends default lists holding pathspec magic with a comma back as they were stored', async () => {
    const include = [':(glob,icase)docs/*.md', 'src/**'];
    const exclude = [':(top,exclude)vendor', '**/*.min.js'];
    const { user, dialog } = await openDefaults(corpus({
      defaults: { useGitignore: null, maxFileBytes: null, includeGlobs: include, excludeGlobs: exclude },
    }));

    await user.click(within(dialog).getByRole('button', { name: /^Save defaults$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0][1].defaults).toEqual({
      useGitignore: null, maxFileBytes: null, includeGlobs: include, excludeGlobs: exclude,
    });
  });
  it('sends null for a default left unset rather than a value nobody chose', async () => {
    // Null means the server's setting applies. Sending 0 or false here would quietly
    // impose a cap or a gitignore rule on every source in the corpus.
    const { user, dialog } = await openDefaults(corpus());

    await user.click(within(dialog).getByRole('button', { name: /^Save defaults$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0][1].defaults).toEqual({
      useGitignore: null,
      maxFileBytes: null,
      includeGlobs: null,
      excludeGlobs: null,
    });
  });

  it('shows the server’s values where the corpus sets none, and sets one when asked', async () => {
    const { user, dialog } = await openDefaults(corpus({
      configured: { useGitignore: true, maxFileBytes: 262_144, documentMaxBytes: 512 * 1024 * 1024 },
    }));

    const limit = within(dialog).getByLabelText('Size limit (MB)');
    expect(limit).toHaveValue(0.25);
    expect(limit).toBeDisabled();

    await user.click(within(dialog).getByRole('checkbox', { name: 'Size limit: use the server default' }));
    await user.clear(limit);
    await user.type(limit, '8');
    await user.click(within(dialog).getByRole('button', { name: /^Save defaults$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0][1].defaults).toMatchObject({ maxFileBytes: 8 * 1024 * 1024, useGitignore: null });
  });

  it('says what a commit-history source takes from them', async () => {
    const { dialog } = await openDefaults(corpus({ sources: [source({ kind: 'githistory', rootPath: 'api-repo' })] }));

    expect(within(dialog).getByText(/A commit history source uses Include to choose commits/)).toBeInTheDocument();
  });

  it('warns that a source setting its own filters keeps them', async () => {
    // Otherwise saving a default that changes nothing visible reads as a bug.
    const { dialog } = await openDefaults(corpus({
      sources: [source({ ownUseGitignore: true, ownMaxFileBytes: 1024, ownIncludeGlobs: [], ownExcludeGlobs: [] })],
    }));

    expect(within(dialog).getByText(/1 source has some filters of its own/)).toBeInTheDocument();
  });
});


/**
 * A corpus of 190 files showed 100 of them and said nothing, and a 27,000-file one
 * showed 300.
 *
 * Three limits disagreed and the one guard against it could never fire: the API paged at
 * 100 when asked for no limit, the list rendered at most 300 of what it held, and the
 * notice wanted more than 300 FETCHED rows. The visible symptom was a file that had just
 * been added being absent from the list while indexed, searchable and returned by the
 * API.
 *
 * A better notice was the first fix and the wrong one. Filtering and ordering a page can
 * only ever see that page, so a name that IS in the corpus still came back as no match.
 * The server decides both, and the page can be left.
 */
describe('a corpus that needs someone to act', () => {
  it.each([
    ['Unavailable', /could not read everything in its sources/],
    ['Degraded', /did not index everything/],
  ])('says what %s means and where the reason is', async (state, text) => {
    getCorpus.mockResolvedValue(corpus({ state }));
    render(<CorpusDetail {...props} />);
    expect(await screen.findByText(text)).toHaveTextContent('under Activity');
  });

  it('says nothing for a ready one', async () => {
    getCorpus.mockResolvedValue(corpus({ state: 'Ready' }));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: /Default filters/ });
    expect(screen.queryByText(/The last run/)).toBeNull();
  });
});

describe('the file list', () => {
  const file = (relativePath: string) => ({
    id: relativePath,
    relativePath,
    status: 'indexed',
    statusDetail: null,
    chunkCount: 3,
    sizeBytes: 1024,
    language: null,
    mediaType: null,
    extractedChars: 100,
    indexedUtc: new Date().toISOString(),
  });

  const page = (count: number, total: number, from = 0) => ({
    total,
    chunkSet: 'default',
    files: Array.from({ length: count }, (_, i) => file(`book-${from + i}.pdf`)),
  });

  /** The options object the component passed on its most recent fetch. */
  const lastQuery = () => listFiles.mock.calls.at(-1)?.[1] as Record<string, unknown>;

  it('does not tell a corpus with files to run a refresh while they are on their way', async () => {
    // The corpus arrived first and drew the page with an empty list, whose message is
    // "No files. Run a refresh to index this corpus." for one round trip on every visit.
    let answer!: (v: unknown) => void;
    listFiles.mockReturnValue(new Promise((r) => { answer = r; }));

    render(<CorpusDetail {...props} />);
    await waitFor(() => expect(listFiles).toHaveBeenCalled());

    expect(screen.queryByText(/Run a refresh/)).not.toBeInTheDocument();
    expect(screen.getByText('Loading…')).toBeInTheDocument();

    answer(page(1, 1));
    expect(await screen.findByRole('button', { name: 'book-0.pdf' })).toBeInTheDocument();
  });

  it('still draws the corpus when its files cannot be listed', async () => {
    // Fetched side by side, and neither waits on the other: a file list that fails must
    // not hold the whole page on "Loading…".
    const onError = vi.fn();
    listFiles.mockRejectedValue(new ApiError(503, 'Catalogue busy', 'Try again.'));

    render(<CorpusDetail {...props} onError={onError} />);

    expect(await screen.findByRole('heading', { name: 'docs' })).toBeInTheDocument();
    expect(await screen.findByText('The files could not be listed')).toBeInTheDocument();
    expect(screen.queryByText(/Run a refresh/)).not.toBeInTheDocument();
    expect(onError).toHaveBeenCalledWith(expect.objectContaining({ status: 503 }));
  });

  it('does not leave the last good rows up when a later listing fails', async () => {
    // They would read as the answer to the filter that failed.
    listFiles.mockResolvedValue(page(3, 3));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    listFiles.mockRejectedValue(new ApiError(503, 'Catalogue busy', 'Try again.'));
    await userEvent.click(screen.getByRole('radio', { name: 'failed' }));

    expect(await screen.findByText('The files could not be listed')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'book-0.pdf' })).not.toBeInTheDocument();
  });

  it('keeps the newest listing when an older one answers after it', async () => {
    // Changing the tab starts a second listing while the first is still out. When the
    // first answers last, its rows must not replace the second's.
    let answerFirst!: (v: unknown) => void;
    listFiles.mockReturnValueOnce(new Promise((r) => { answerFirst = r; }));
    render(<CorpusDetail {...props} />);
    await waitFor(() => expect(listFiles).toHaveBeenCalledTimes(1));

    listFiles.mockResolvedValueOnce({ total: 1, chunkSet: 'default', files: [file('broken.pdf')] });
    await userEvent.click(await screen.findByRole('radio', { name: 'failed' }));
    expect(await screen.findByRole('button', { name: 'broken.pdf' })).toBeInTheDocument();

    answerFirst(page(3, 3));
    await new Promise((r) => setTimeout(r, 50));

    expect(screen.getByRole('button', { name: 'broken.pdf' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'book-0.pdf' })).not.toBeInTheDocument();
  });

  it('shows the list loading again, not the failure, while a retry is on its way', async () => {
    listFiles.mockRejectedValueOnce(new ApiError(503, 'Catalogue busy', 'Try again.'));
    render(<CorpusDetail {...props} />);
    await screen.findByText('The files could not be listed');

    listFiles.mockReturnValue(new Promise(() => {}));
    await userEvent.click(screen.getByRole('radio', { name: 'failed' }));

    await waitFor(() => expect(screen.queryByText('The files could not be listed')).not.toBeInTheDocument());
    expect(screen.getByText('Loading…')).toBeInTheDocument();
  });

  it('says "1 chunk" of a file holding one', async () => {
    listFiles.mockResolvedValue({ total: 1, chunkSet: 'default', files: [{ ...file('one.md'), chunkCount: 1 }] });

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/^1 chunk ·/)).toBeInTheDocument();
  });

  it('asks for one page rather than everything', async () => {
    listFiles.mockResolvedValue(page(100, 27033));

    render(<CorpusDetail {...props} />);
    await waitFor(() => expect(listFiles).toHaveBeenCalled());

    expect(lastQuery().limit).toBe(100);
    expect(lastQuery().offset).toBe(0);
  });

  it('says which page of how many matches it is showing', async () => {
    listFiles.mockResolvedValue(page(100, 27033));

    render(<CorpusDetail {...props} />);

    expect(await screen.findByText(/1–100 of 27,033/)).toBeInTheDocument();
  });

  /**
   * The point of the change. A client-side filter searches the rows it fetched, so on a
   * corpus larger than a page a file that exists reads as one that does not.
   */
  it('sends the name filter to the server instead of filtering the page', async () => {
    listFiles.mockResolvedValue(page(100, 27033));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    await userEvent.type(screen.getByLabelText('Filter files by name'), 'papers');

    await waitFor(() => expect(lastQuery().name).toBe('papers'));
  });

  it('returns to the first page when the filter changes', async () => {
    listFiles.mockResolvedValue(page(100, 27033));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    await userEvent.click(screen.getByRole('button', { name: 'Next' }));
    await waitFor(() => expect(lastQuery().offset).toBe(100));

    await userEvent.type(screen.getByLabelText('Filter files by name'), 'papers');

    // Paging arithmetic over a different result set lands somewhere arbitrary, and an
    // empty page reads as no matches.
    await waitFor(() => expect(lastQuery().offset).toBe(0));
  });

  it('pages forward and back', async () => {
    listFiles.mockResolvedValue(page(100, 250));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    expect(screen.getByRole('button', { name: 'Previous' })).toBeDisabled();

    await userEvent.click(screen.getByRole('button', { name: 'Next' }));
    await waitFor(() => expect(lastQuery().offset).toBe(100));

    await userEvent.click(screen.getByRole('button', { name: 'Previous' }));
    await waitFor(() => expect(lastQuery().offset).toBe(0));
  });

  /**
   * The debounce used to be armed by any keystroke, and by the first render, and it reset
   * the offset when it fired whether or not the query had changed. A page turned inside
   * that window went back to the first one, with nothing on screen saying why.
   *
   * It is also what made `pages forward and back` fail on a slow runner: the click landed
   * before the timer armed at mount, and the reset arrived between the click and the
   * assertion.
   */
  it('keeps the page when the filter is touched without changing', async () => {
    listFiles.mockResolvedValue(page(100, 250));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    await userEvent.click(screen.getByRole('button', { name: 'Next' }));
    await waitFor(() => expect(lastQuery().offset).toBe(100));

    // The filter is trimmed, so a trailing space matches exactly the same rows.
    await userEvent.type(screen.getByLabelText('Filter files by name'), ' ');
    await new Promise((resolve) => setTimeout(resolve, 400));   // past the 250ms pause

    expect(lastQuery().offset).toBe(100);
  });

  it('stops paging at the end', async () => {
    listFiles.mockResolvedValue(page(40, 40));

    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    expect(screen.getByRole('button', { name: 'Next' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Previous' })).toBeDisabled();
  });

  it('sorts on the server', async () => {
    listFiles.mockResolvedValue(page(100, 27033));
    render(<CorpusDetail {...props} />);
    await screen.findByRole('button', { name: 'book-0.pdf' });

    await userEvent.click(screen.getByRole('radio', { name: 'size' }));

    await waitFor(() => expect(lastQuery().sort).toBe('size'));
  });

  /**
   * "No match" now means the whole corpus was searched, which is the difference between
   * a file being absent and being on another page.
   */
  it('says the whole corpus was searched when nothing matches', async () => {
    listFiles.mockResolvedValue({ total: 0, chunkSet: 'default', files: [] });

    render(<CorpusDetail {...props} />);
    await userEvent.type(await screen.findByLabelText('Filter files by name'), 'zzz');

    expect(await screen.findByText('No file matches your filter')).toBeInTheDocument();
    expect(screen.getByText(/Searched all 12 files in this corpus/)).toBeInTheDocument();
  });

  it('counts every file of the sources among those searched, not only the indexed ones', async () => {
    // A corpus of 6 indexed files and 7 without text said "Searched all 6 files", while the name filter had
    // looked at all 13. The sources' counts include files the set has no state for yet.
    getCorpus.mockResolvedValue(corpus({
      fileCount: 6, skippedCount: 7, failedCount: 2, pendingCount: 0,
      sources: [source({ id: 's1', fileCount: 15 }), source({ id: 's2', kind: 'upload', rootPath: null, fileCount: 3 })],
    }));
    listFiles.mockResolvedValue({ total: 0, chunkSet: 'default', files: [] });

    render(<CorpusDetail {...props} />);
    await userEvent.type(await screen.findByLabelText('Filter files by name'), 'zzz');

    expect(await screen.findByText('No file matches your filter')).toBeInTheDocument();
    expect(screen.getByText(/Searched all 18 files in this corpus/)).toBeInTheDocument();
  });

  it('says a status tab is empty as news, not as a search gone wrong', async () => {
    // "No file matches your filter. Clear the filter to see them." under the failed tab of a
    // corpus where nothing failed.
    listFiles.mockResolvedValue(page(1, 1));
    render(<CorpusDetail {...props} />);
    await screen.findByText('book-0.pdf');
    listFiles.mockResolvedValue({ total: 0, chunkSet: 'default', files: [] });

    await userEvent.click(screen.getByRole('radio', { name: 'failed' }));

    expect(await screen.findByText('No failed files')).toBeInTheDocument();
    expect(screen.queryByText(/Clear the filter/)).not.toBeInTheDocument();
  });

  it('names the empty status by what it means: no text', async () => {
    // "No empty files" read as a claim about file sizes.
    listFiles.mockResolvedValue(page(1, 1));
    render(<CorpusDetail {...props} />);
    await screen.findByText('book-0.pdf');
    listFiles.mockResolvedValue({ total: 0, chunkSet: 'default', files: [] });

    await userEvent.click(screen.getByRole('radio', { name: 'no text' }));

    expect(listFiles).toHaveBeenLastCalledWith(expect.anything(), expect.objectContaining({ status: 'empty' }));
    expect(await screen.findByText('No files without text')).toBeInTheDocument();
  });
});

describe('when a run finishes', () => {
  /** The last event of a run, as the server sends it: the state name in `phase`. */
  const finished = {
    c1: {
      jobId: 'j1', corpusId: 'c1', phase: 'Succeeded', filesTotal: 12,
      filesDone: 12, filesSkipped: 0, filesFailed: 0, chunksWritten: 114,
      currentFile: null, error: null,
    },
  } as unknown as typeof props.live;

  const lastRun = (over: Record<string, unknown>) =>
    ({ c1: { ...(finished as unknown as Record<string, object>).c1, ...over } }) as unknown as typeof props.live;

  it('shows no percentage while the next source is being listed', async () => {
    render(<CorpusDetail {...props} live={lastRun({ phase: 'discover' })} />);

    const bar = await screen.findByRole('progressbar');
    expect(bar).toHaveAttribute('aria-valuetext', 'Finding files · 12 files done so far');
    expect(bar).not.toHaveAttribute('aria-valuenow');
  });

  /**
   * A refresh over an unchanged tree. "Succeeded · 37/37 documents · 0 chunks" read as 37
   * documents done. Not "nothing changed" either: the counters cannot say that, since a
   * newly excluded file counts as skipped after its vectors go, and a vanished one is not
   * counted at all. They can say nothing was re-indexed.
   */
  it('says a run that re-indexed nothing did not, rather than counting it as done', async () => {
    render(<CorpusDetail {...props} live={lastRun({ filesDone: 0, filesSkipped: 12, chunksWritten: 0 })} />);

    expect(await screen.findByRole('progressbar')).toHaveAttribute(
      'aria-valuetext', 'Succeeded · no files re-indexed, 12 checked (counted once per chunk set)');
  });

  it('still counts a run that did something, and one that failed without reading anything', async () => {
    const { unmount } = render(<CorpusDetail {...props} live={finished} />);
    expect(await screen.findByRole('progressbar')).toHaveAttribute(
      'aria-valuetext', 'Succeeded · 12/12 files · 114 chunks');
    unmount();

    // Failed outright is not "nothing changed": nothing was read because the run broke.
    render(<CorpusDetail {...props} live={lastRun({ phase: 'Failed', filesDone: 0, chunksWritten: 0 })} />);
    expect(await screen.findByRole('progressbar')).toHaveAttribute(
      'aria-valuetext', 'Failed · 0/12 files · 0 chunks');
  });

  it('re-reads the corpus, because the counts on screen are from before the run', async () => {
    render(<CorpusDetail {...props} live={finished} />);

    // Once for the mount, once because the run ended.
    await waitFor(() => expect(getCorpus).toHaveBeenCalledTimes(2));
  });

  it('does not re-read it again on every filter and sort after that', async () => {
    // Nothing clears a finished event out of `live`, and `load` changes identity with
    // the filter, the sort and the page — so a condition rather than a key fetched the
    // corpus twice for every interaction for the rest of the session.
    render(<CorpusDetail {...props} live={finished} />);
    await waitFor(() => expect(getCorpus).toHaveBeenCalledTimes(2));

    await userEvent.click(await screen.findByRole('radio', { name: 'size' }));

    // The sort change reloads once. The finished event must not add a second.
    await waitFor(() => expect(getCorpus).toHaveBeenCalledTimes(3));
    await new Promise((r) => setTimeout(r, 50));
    expect(getCorpus).toHaveBeenCalledTimes(3);
  });
});

describe('the chunk sets on a corpus page', () => {
  /**
   * They sat under the file list: 5.8 screens down on a 1,834-file corpus, so which model a
   * corpus used was effectively not on the page.
   */
  // Node 25 defines its own global localStorage, and without a storage file it is a stub
  // with no methods, which shadows jsdom's. The page guards every call, so it renders either
  // way; whether it remembers can only be observed through a working Storage.
  beforeEach(() => {
    const items = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      get length() { return items.size; },
      clear: () => items.clear(),
      getItem: (k: string) => items.get(k) ?? null,
      key: (i: number) => [...items.keys()][i] ?? null,
      removeItem: (k: string) => { items.delete(k); },
      setItem: (k: string, v: string) => { items.set(k, String(v)); },
    } satisfies Storage);
    getCorpus.mockResolvedValue(corpus({ chunkSets: [chunkSet()] }));
  });
  afterEach(() => vi.unstubAllGlobals());

  it('sit above the file list, collapsed, naming the set search uses', async () => {
    render(<CorpusDetail {...props} />);

    const toggle = await screen.findByRole('button', { name: /Chunk sets/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(toggle).toHaveTextContent('docs:default');

    const files = screen.getByRole('radiogroup', { name: 'File status' });
    expect(toggle.compareDocumentPosition(files) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('stay open once opened, in this browser', async () => {
    const first = render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Chunk sets/ }));
    expect(localStorage.getItem('dexicon.chunkSets.open')).toBe('1');
    first.unmount();

    render(<CorpusDetail {...props} />);

    expect(await screen.findByRole('button', { name: /Chunk sets/ })).toHaveAttribute('aria-expanded', 'true');
  });

  it('are opened from the full reindex dialog, which sends a model change there', async () => {
    // jsdom has no layout, so no scrollIntoView; stubbed to see that it is asked for.
    const scrollIntoView = vi.fn();
    Element.prototype.scrollIntoView = scrollIntoView;
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await userEvent.click(await screen.findByRole('button', { name: 'Open Chunk sets' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    const toggle = screen.getByRole('button', { name: /Chunk sets/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    // Focus goes where the page went, not back to Full reindex.
    await waitFor(() => expect(toggle).toHaveFocus());
    await waitFor(() => expect(scrollIntoView).toHaveBeenCalled());
    delete (Element.prototype as { scrollIntoView?: unknown }).scrollIntoView;
  });
});

describe('deleting a corpus', () => {
  it('counts the chunks of every set it deletes, not only the default one', async () => {
    // `corpus.chunkCount` is the default set's. Deleting the corpus deletes all of them,
    // so a corpus cut two ways said 114 of its 475.
    getCorpus.mockResolvedValue(corpus({
      chunkCount: 114,
      chunkSets: [chunkSet(), chunkSet({ id: 'cs2', name: 'fine', isDefault: false, chunkCount: 361 })],
    }));
    render(<CorpusDetail {...props} />);

    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }));

    expect(within(screen.getByRole('dialog')).getByText(/This deletes 475 chunks across its 2 chunk sets from the vector store/))
      .toBeInTheDocument();
  });

  it('says that uploaded documents no other corpus holds are deleted, and only for a corpus that has an upload source', async () => {
    // Removing a corpus releases its uploaded documents the way a last detach does. A corpus of folders has none.
    getCorpus.mockResolvedValue(corpus({
      sources: [source({ id: 's2', kind: 'upload', rootPath: null, useGitignore: false, maxFileBytes: 2_147_483_647, fileCount: 3 })],
    }));
    const { unmount } = render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    expect(within(screen.getByRole('dialog')).getByText(/Uploaded documents that no other corpus holds are deleted/))
      .toBeInTheDocument();
    unmount();

    getCorpus.mockResolvedValue(corpus({ sources: [source()] }));
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    expect(within(screen.getByRole('dialog')).getByText(/Files on disk are not changed/)).toBeInTheDocument();
    expect(within(screen.getByRole('dialog')).queryByText(/Uploaded documents that no other corpus holds/))
      .not.toBeInTheDocument();
  });
});

describe('the full reindex', () => {
  /**
   * It sat one click from Refresh with nothing between them, and the two are not
   * comparable: Refresh embeds what moved, this embeds everything.
   */
  it('asks before it queues anything', async () => {
    render(<CorpusDetail {...props} />);

    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    expect(reindex).not.toHaveBeenCalled();
    expect(await screen.findByText(/Full reindex of docs/)).toBeInTheDocument();
  });

  it('queues the full one once confirmed', async () => {
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await userEvent.click(await screen.findByRole('button', { name: /Reindex everything/ }));

    expect(reindex).toHaveBeenCalledWith('c1', true);
  });

  it('offers the cheap one at the moment of doubt', async () => {
    // The dialog is where someone finds out this is not what they wanted. Making them
    // cancel and go looking for the other button is where they confirm instead.
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await userEvent.click(await screen.findByRole('button', { name: /Refresh instead/ }));

    expect(reindex).toHaveBeenCalledWith('c1', false);
  });

  it('queues nothing on cancel', async () => {
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await userEvent.click(await screen.findByRole('button', { name: 'Cancel' }));

    expect(reindex).not.toHaveBeenCalled();
    expect(screen.queryByText(/Full reindex of docs/)).not.toBeInTheDocument();
  });

  it('says why in the dialog when the server refuses', async () => {
    reindex.mockRejectedValue(new ApiError(503, 'Embedding unavailable', 'Ollama did not answer.'));
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await userEvent.click(await screen.findByRole('button', { name: /Reindex everything/ }));

    const dialog = screen.getByRole('dialog');
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/did not answer/);
    expect(props.onError).not.toHaveBeenCalled();
  });

  it('clears the last failure when it tries again', async () => {
    // A stale message beside a retry in flight reads as that retry's result.
    reindex
      .mockRejectedValueOnce(new ApiError(503, 'Embedding unavailable', 'Ollama did not answer.'))
      .mockReturnValueOnce(new Promise(() => {}));
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));
    const dialog = screen.getByRole('dialog');

    await userEvent.click(within(dialog).getByRole('button', { name: /Reindex everything/ }));
    await within(dialog).findByRole('alert');

    await userEvent.click(within(dialog).getByRole('button', { name: /Reindex everything/ }));
    await waitFor(() => expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument());
  });

  it('opens with focus on Cancel', async () => {
    // The link to Chunk sets is the first control in the dialog, so focus started there.
    // Cancel is the one control that does nothing.
    render(<CorpusDetail {...props} />);

    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    await waitFor(() => expect(screen.getByRole('button', { name: 'Cancel' })).toHaveFocus());
  });

  it('names every set and what it will embed with', async () => {
    // The job names no chunk set, so the indexer runs each of them. A corpus cut two ways
    // costs both, and nothing else on the screen says so.
    getCorpus.mockResolvedValue(
      corpus({
        chunkSets: [
          chunkSet({ id: 'a', name: 'default', chunkCount: 131 }),
          chunkSet({ id: 'b', name: 'gemma', isDefault: false, embeddingModel: 'embeddinggemma', chunkCount: 135 }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('docs:default')).toBeInTheDocument();
    expect(within(dialog).getByText('docs:gemma')).toBeInTheDocument();
    expect(within(dialog).getByText('embeddinggemma')).toBeInTheDocument();
    // 131 + 135 across both sets, not the default's alone. Chunks sum honestly: each one
    // belongs to exactly one set.
    expect(within(dialog).getByText('266')).toBeInTheDocument();
    expect(within(dialog).getByText(/each of this corpus’s 2 chunk sets/)).toBeInTheDocument();
  });

  it('counts files per set rather than totalling them', async () => {
    // `corpus.fileCount` is the DEFAULT set's, by design — it is what an unqualified
    // search reaches. Labelling a run over every set with it says a number that is not
    // the work; summing across sets says one that is not files, since a file held in two
    // sets is one file.
    getCorpus.mockResolvedValue(
      corpus({
        fileCount: 16,
        chunkSets: [
          chunkSet({ id: 'a', name: 'default', fileCount: 16, chunkCount: 131 }),
          chunkSet({ id: 'b', name: 'gemma', isDefault: false, fileCount: 14, chunkCount: 135 }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const dialog = await screen.findByRole('dialog');
    const text = dialog.textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('16 files');
    expect(text).toContain('14 files');
    // Neither the default's count nor a sum stands in for the whole run.
    expect(text).not.toContain('30 files');
  });

  it('calls multi-set failures failures, because one file can be two of them', async () => {
    getCorpus.mockResolvedValue(
      corpus({
        chunkSets: [
          chunkSet({ id: 'a', name: 'default', failedCount: 8 }),
          chunkSet({ id: 'b', name: 'gemma', isDefault: false, failedCount: 8 }),
        ],
      }),
    );

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('16 failures across 2 chunk sets');
    expect(text).not.toContain('16 files failed');
  });

  it('says a model change needs a chunk set rather than this', async () => {
    // The reason people reach for this button, and the one thing it cannot do: a model is
    // a different vector space.
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    expect(await screen.findByText(/To switch to another embedding model, add a chunk set/))
      .toBeInTheDocument();
  });

  it('mentions the failures it will retry, and which of them a refresh retries', async () => {
    // Otherwise a failed file is a reason to reach for the expensive button when the cheap
    // one would have done it: a refresh retries a failure that may not recur.
    getCorpus.mockResolvedValue(corpus({ chunkSets: [chunkSet({ failedCount: 8 })] }));

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    expect(await screen.findByText(/8 files failed last time/)).toBeInTheDocument();
  });

  it('fails commits on a history corpus, not files', async () => {
    // `unitFor` is used for every other count on this screen. Hardcoding "files" here
    // made the warning contradict the source row above it.
    getCorpus.mockResolvedValue(
      corpus({
        sources: [source({ id: 's2', kind: 'githistory' })],
        chunkSets: [chunkSet({ failedCount: 3 })],
      }),
    );

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('3 commits failed last time');
    expect(text).not.toContain('3 files failed');
  });

  it('does not claim the item being reindexed stays searchable', async () => {
    // The indexer deletes a file's vectors and then writes the replacement, so the one in
    // hand IS missing for that moment — and stays missing if its embedding fails or the
    // job is interrupted. "Search keeps working" was true of the corpus and false of the
    // item, which is the half someone would notice.
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('You can keep searching while this runs');
    expect(text).toContain('is missing from search while it is being replaced');
    expect(text).toContain('it stays missing until it is indexed again');
    expect(text).not.toContain('Search keeps working while it runs');
  });

  it('does not promise to embed what it will only record', async () => {
    // A full pass reads everything and embeds what it can chunk. An excluded, oversize or
    // empty item gets a row and no vectors, and a failure gets neither — so "every file is
    // embedded again" was a claim about work that does not happen.
    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('embedded again if its text can be read');
    expect(text).toContain('excluded, too large, empty, encrypted or corrupt is not embedded, and is removed from search');
    expect(text).not.toContain('Every file is read, chunked and embedded again');
  });

  it('describes the pass in the corpus’s own unit', async () => {
    getCorpus.mockResolvedValue(
      corpus({ sources: [source({ id: 's2', kind: 'githistory' })], chunkSets: [chunkSet()] }),
    );

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('Every commit is read again');
    expect(text).not.toContain('Every file is read again');
  });

  it('says the chunk figure is what is held now, not what the run will produce', async () => {
    // There is no planned count to ask for: a pending row has no chunks yet, a failed one
    // keeps its last, and a changed file will produce a different number. Announcing this
    // as the work would let a corpus mid-sweep claim it has nothing to do.
    getCorpus.mockResolvedValue(corpus({ chunkSets: [chunkSet({ chunkCount: 131 })] }));

    render(<CorpusDetail {...props} />);
    await userEvent.click(await screen.findByRole('button', { name: /Full reindex/ }));

    const text = (await screen.findByRole('dialog')).textContent?.replace(/\s+/g, ' ') ?? '';

    expect(text).toContain('holds 131 chunks today');
    expect(text).not.toContain('chunks to embed');
  });
});

describe('the corpus description', () => {
  async function openDescription(c: Corpus) {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(c);
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit description' }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('saves the new text, and only the description', async () => {
    const { user, dialog } = await openDescription({ ...corpus(), description: 'Old text' });

    const input = within(dialog).getByLabelText('Description');
    expect(input).toHaveAttribute('maxlength', '500');
    await user.clear(input);
    await user.type(input, 'New text');
    await user.click(within(dialog).getByRole('button', { name: /^Save$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0][1]).toEqual({ description: 'New text' });
  });

  it('sends an empty string to clear it', async () => {
    const { user, dialog } = await openDescription({ ...corpus(), description: 'Old text' });

    await user.clear(within(dialog).getByLabelText('Description'));
    await user.click(within(dialog).getByRole('button', { name: /^Save$/ }));

    await waitFor(() => expect(updateCorpus).toHaveBeenCalled());
    expect(updateCorpus.mock.calls[0]).toEqual(['c1', { description: '' }]);
  });

  it('sends nothing when the text was not edited', async () => {
    const { user, dialog } = await openDescription({ ...corpus(), description: 'two\nlines' });

    await user.click(within(dialog).getByRole('button', { name: /^Save$/ }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(updateCorpus).not.toHaveBeenCalled();
  });

  it('sends nothing when the corpus changed under an untouched dialog', async () => {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue({ ...corpus(), description: 'as the dialog opened' });
    const view = render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Edit description' }));
    const dialog = await screen.findByRole('dialog');

    // Someone else changes it, and a finished job makes the page load the corpus again.
    getCorpus.mockResolvedValue({ ...corpus(), description: 'set by an agent since' });
    const ended = { jobId: 'j9', corpusId: corpus().id, phase: 'Succeeded', filesTotal: 1, filesDone: 1, chunksWritten: 1 };
    view.rerender(<CorpusDetail {...props} live={{ [corpus().id]: ended } as never} />);
    await screen.findByText('set by an agent since');
    await user.click(within(dialog).getByRole('button', { name: /^Save$/ }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(updateCorpus).not.toHaveBeenCalled();
  });

  it('will not save an edit to a stored description that is still over the limit', async () => {
    const { user, dialog } = await openDescription({ ...corpus(), description: 'x'.repeat(600) });

    await user.type(within(dialog).getByLabelText('Description'), '{Backspace}');

    expect(within(dialog).getByText(/At most 500 characters; this one is 599/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /^Save$/ })).toBeDisabled();
  });
});

describe('a page opened by name', () => {
  const ended = { c1: { jobId: 'j1', corpusId: 'c1', phase: 'Succeeded', filesTotal: 1, filesDone: 1, chunksWritten: 1 } };

  it('reads by id once it knows it, so a name given to another corpus is not followed', async () => {
    const view = render(<CorpusDetail {...props} />);
    await screen.findByText('api-repo');
    expect(getCorpus).toHaveBeenLastCalledWith('docs');
    // The files of the first read follow the id too.
    await waitFor(() => expect(listFiles.mock.calls.at(-1)?.[0]).toBe('c1'));

    view.rerender(<CorpusDetail {...props} live={ended as never} />);

    await waitFor(() => expect(getCorpus).toHaveBeenLastCalledWith('c1'));
    await waitFor(() => expect(listFiles).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(coverage).toHaveBeenCalledTimes(2));
    expect(listFiles.mock.calls.at(-1)?.[0]).toBe('c1');
    expect(coverage.mock.calls.at(-1)?.[0]).toBe('c1');
  });

  it('reads the corpus again when a job starts, once, and when it ends', async () => {
    const running = (filesDone: number) => ({ c1: { ...ended.c1, phase: 'embed', filesDone } });
    const view = render(<CorpusDetail {...props} />);
    await screen.findByText('api-repo');
    expect(getCorpus).toHaveBeenCalledTimes(1);

    // Waiting its turn: nothing has changed yet.
    view.rerender(<CorpusDetail {...props} live={{ c1: { ...ended.c1, phase: 'queued' } } as never} />);
    expect(getCorpus).toHaveBeenCalledTimes(1);

    getCorpus.mockResolvedValue({ ...corpus(), state: 'indexing' });
    view.rerender(<CorpusDetail {...props} live={running(0) as never} />);
    expect(await screen.findByText('indexing')).toBeInTheDocument();
    view.rerender(<CorpusDetail {...props} live={running(1) as never} />);
    expect(getCorpus).toHaveBeenCalledTimes(2);

    view.rerender(<CorpusDetail {...props} live={ended as never} />);
    await waitFor(() => expect(getCorpus).toHaveBeenCalledTimes(3));
  });

  it('does not read the corpus twice when it opens during a job', async () => {
    getCorpus.mockResolvedValue({ ...corpus(), state: 'indexing' });
    render(<CorpusDetail {...props} live={{ c1: { ...ended.c1, phase: 'embed' } } as never} />);
    await screen.findByText('api-repo');
    await waitFor(() => expect(coverage).toHaveBeenCalled());

    expect(getCorpus).toHaveBeenCalledTimes(1);
  });

  it('keeps the rows it has while the same corpus reloads', async () => {
    const user = userEvent.setup();
    listFiles.mockResolvedValue({
      files: [{ id: 'f1', relativePath: 'old.md', status: 'indexed', chunkCount: 1, sizeBytes: 1 }], total: 1,
    });
    render(<CorpusDetail {...props} />);
    await screen.findByText('old.md');

    listFiles.mockReturnValue(new Promise(() => {}));
    const asked = listFiles.mock.calls.length;
    await user.click(screen.getByRole('radio', { name: 'size' }));

    await waitFor(() => expect(listFiles.mock.calls.length).toBeGreaterThan(asked));
    expect(screen.getByText('old.md')).toBeInTheDocument();
  });

  it('refreshes and deletes the corpus it loaded, by id', async () => {
    const user = userEvent.setup();
    reindex.mockResolvedValue({});
    deleteCorpus.mockResolvedValue(undefined);
    render(<CorpusDetail {...props} />);
    await screen.findByText('api-repo');

    await user.click(screen.getByRole('button', { name: /^Refresh$/ }));
    expect(reindex).toHaveBeenCalledWith('c1');

    await user.click(screen.getByRole('button', { name: /^Delete$/ }));
    const dialog = await screen.findByRole('dialog');
    await user.type(within(dialog).getByRole('textbox'), 'docs');
    await user.click(within(dialog).getByRole('button', { name: /delete/i }));
    await waitFor(() => expect(deleteCorpus).toHaveBeenCalledWith('c1'));
  });
});

describe('renaming a corpus', () => {
  async function openRename() {
    const user = userEvent.setup();
    getCorpus.mockResolvedValue(corpus());
    renameCorpus.mockResolvedValue({});
    render(<CorpusDetail {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Rename corpus' }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('warns what stops finding it, sends the new name, and tells the page its new address', async () => {
    const { user, dialog } = await openRename();
    expect(within(dialog).getByText(/use the old name will no longer find it/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /^Rename$/ })).toBeDisabled();

    const input = within(dialog).getByLabelText('New name');
    await user.clear(input);
    await user.type(input, '  handbook ');
    await user.click(within(dialog).getByRole('button', { name: /^Rename$/ }));

    await waitFor(() => expect(props.onRenamed).toHaveBeenCalledWith('handbook'));
    expect(renameCorpus).toHaveBeenCalledWith(corpus().id, 'handbook');
  });

  it('stays open with the server\'s reason when the name is refused', async () => {
    const { user, dialog } = await openRename();
    renameCorpus.mockRejectedValue(new Error('A corpus with that name already exists.'));

    await user.type(within(dialog).getByLabelText('New name'), '-2');
    await user.click(within(dialog).getByRole('button', { name: /^Rename$/ }));

    expect(await within(dialog).findByText(/already exists/)).toBeInTheDocument();
    expect(props.onRenamed).not.toHaveBeenCalled();
  });
});

describe('a corpus that could not be loaded', () => {
  const unknown = new ApiError(400, 'Unknown or unreadable corpus', "Unknown corpus 'docs'. Corpora this key can reach: notes.");

  it('says there is no corpus of that name and links back, with no error above it', async () => {
    const user = userEvent.setup();
    getCorpus.mockRejectedValue(unknown);
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText("There is no corpus named 'docs'")).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();
    expect(props.onError).not.toHaveBeenCalled();
    await user.click(screen.getByRole('button', { name: 'Back to Corpora' }));
    expect(props.onBack).toHaveBeenCalled();
  });

  it('offers another try after any other failure', async () => {
    const user = userEvent.setup();
    const failure = new ApiError(500, 'Server error');
    getCorpus.mockRejectedValueOnce(failure);
    render(<CorpusDetail {...props} />);

    expect(await screen.findByText('This corpus could not be loaded')).toBeInTheDocument();
    expect(props.onError).toHaveBeenCalledWith(failure);

    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('api-repo')).toBeInTheDocument();
  });
});
