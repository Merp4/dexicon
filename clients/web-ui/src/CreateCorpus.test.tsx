import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { useState, type ComponentProps } from 'react';
import { CorporaView } from './App';
import { NO_CORPORA_FILTER, useCorporaSort, type CorporaFilter } from './corporaList';
import { ApiError, type Corpus, type EmbeddingModelInfo } from './api';

/**
 * Creating a corpus, and choosing what will embed it.
 *
 * The form had no model picker at all: it sent a name, a description and a path, so every
 * corpus made in this UI silently took whatever the server was configured with. That is
 * the one property of a corpus that cannot be edited afterwards, since a different model is a
 * different vector space, so getting it by default and discovering it later meant
 * building a second chunk set and promoting it.
 */
const createCorpus = vi.fn();
const listEmbeddingModels = vi.fn();
const browse = vi.fn();
const saveSelection = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    createCorpus: (...a: unknown[]) => createCorpus(...a),
    listEmbeddingModels: (...a: unknown[]) => listEmbeddingModels(...a),
    browse: (...a: unknown[]) => browse(...a),
    saveSelection: (...a: unknown[]) => saveSelection(...a),
  },
}));

function model(name: string, measured: EmbeddingModelInfo['measured'] = null): EmbeddingModelInfo {
  return {
    name,
    sizeBytes: 622_000_000,
    dimensions: 768,
    inUse: false,
    documentTemplate: '{text}',
    queryTemplate: '{text}',
    templateOrigin: 'none',
    measured,
  };
}

const props = { corpora: [], live: {}, onRefresh: async () => {}, onOpen: vi.fn() };

/** The list with its filter and sort held in state, as App holds them. */
function Listed(p: Omit<ComponentProps<typeof CorporaView>, 'filter' | 'onFilter' | 'sort' | 'onSort'>) {
  const [filter, setFilter] = useState<CorporaFilter>(NO_CORPORA_FILTER);
  const [sort, setSort] = useCorporaSort();
  return <CorporaView {...p} filter={filter} onFilter={setFilter} sort={sort} onSort={setSort} />;
}

beforeEach(() => {
  vi.clearAllMocks();
  localStorage.removeItem('dexicon.corporaSort');
  createCorpus.mockResolvedValue({});
  browse.mockResolvedValue({ entries: [{ name: 'src', relativePath: 'src', isDirectory: true }] });
  listEmbeddingModels.mockResolvedValue({
    provider: 'ollama',
    managed: true,
    configured: 'embeddinggemma',
    note: null,
    models: [
      model('embeddinggemma:latest'),
      model('mxbai-embed-large:latest', {
        maxInputChars: 2816, truncatesSilently: true, recommendedChunkTokens: 665,
        charsPerToken: 2.82, measuredUtc: new Date().toISOString(),
      }),
      model('qwen3-embedding:0.6b', {
        maxInputChars: 131_072, truncatesSilently: false, recommendedChunkTokens: 29_491,
        charsPerToken: 4, measuredUtc: new Date().toISOString(),
      }),
    ],
  });
});

async function openCreate() {
  const user = userEvent.setup();
  render(<Listed {...props} />);

  await user.click(screen.getByRole('button', { name: /new corpus/i }));
  const dialog = await screen.findByRole('dialog');
  await waitFor(() => expect(listEmbeddingModels).toHaveBeenCalled());
  return { user, dialog };
}

describe('creating a corpus', () => {
  it('offers a model rather than silently using the configured one', async () => {
    const { dialog } = await openCreate();

    expect(within(dialog).getByLabelText('Embedding model')).toBeInTheDocument();
  });

  it('starts on the server’s configured default, matched past the :latest tag', async () => {
    // The server says `embeddinggemma`; the provider lists `embeddinggemma:latest`.
    // Comparing them raw would leave the field on whatever happened to be first.
    const { dialog } = await openCreate();

    expect(within(dialog).getByLabelText('Embedding model'))
      .toHaveTextContent('embeddinggemma:latest');
  });

  it('starts on a configured default written with its Ollama namespace', async () => {
    listEmbeddingModels.mockResolvedValueOnce({
      provider: 'ollama',
      managed: true,
      configured: 'library/embeddinggemma',
      note: null,
      models: [model('mxbai-embed-large:latest'), model('embeddinggemma:latest')],
    });

    const { dialog } = await openCreate();

    expect(within(dialog).getByLabelText('Embedding model'))
      .toHaveTextContent('embeddinggemma:latest');
  });

  it('sends the chosen model', async () => {
    const { user, dialog } = await openCreate();

    await user.type(within(dialog).getByLabelText(/^Name/), 'api-repo');
    await user.click(within(dialog).getByLabelText('Embedding model'));
    await user.click(await screen.findByRole('option', { name: /mxbai/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

    await waitFor(() => expect(createCorpus).toHaveBeenCalled());
    expect(createCorpus.mock.calls[0][0]).toMatchObject({
      name: 'api-repo',
      embeddingModel: 'mxbai-embed-large:latest',
    });
  });

  it('sizes the first chunk set to what that model was measured at', async () => {
    // mxbai accepts 2,816 characters. Born at the default 768 tokens it would truncate
    // every full chunk from the first index, in the one setting that cannot be edited.
    const { user, dialog } = await openCreate();

    await user.type(within(dialog).getByLabelText(/^Name/), 'api-repo');
    await user.click(within(dialog).getByLabelText('Embedding model'));
    await user.click(await screen.findByRole('option', { name: /mxbai/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

    await waitFor(() => expect(createCorpus).toHaveBeenCalled());
    expect(createCorpus.mock.calls[0][0]).toMatchObject({ chunkSize: 665, chunkOverlap: 83 });
  });

  it('sends no more than the server accepts for a model with a very long context', async () => {
    // The server refuses a chunk size over 8,192 tokens, and 0.9 of a 32k context is 29,491. Sent as
    // recommended, the dialog got a 400 it had no field to correct.
    const { user, dialog } = await openCreate();

    await user.type(within(dialog).getByLabelText(/^Name/), 'api-repo');
    await user.click(within(dialog).getByLabelText('Embedding model'));
    await user.click(await screen.findByRole('option', { name: /qwen3/ }));
    await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

    await waitFor(() => expect(createCorpus).toHaveBeenCalled());
    expect(createCorpus.mock.calls[0][0]).toMatchObject({ chunkSize: 8192, chunkOverlap: 1024 });
  });

  it('shows the capped size in the hint and in the model list', async () => {
    const { user, dialog } = await openCreate();

    await user.click(within(dialog).getByLabelText('Embedding model'));
    const option = await screen.findByRole('option', { name: /qwen3/ });
    expect(option).toHaveTextContent('8,192 tokens');
    expect(option).not.toHaveTextContent('29,491');
    await user.click(option);

    expect(within(dialog).getByText(/chunks of 8,192 tokens/)).toBeInTheDocument();
  });

  it('sends no chunk size for a model nobody has measured', async () => {
    // A guess pinned into an uneditable setting is worse than the server's own default.
    const { user, dialog } = await openCreate();

    await user.type(within(dialog).getByLabelText(/^Name/), 'api-repo');
    await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

    await waitFor(() => expect(createCorpus).toHaveBeenCalled());
    expect(createCorpus.mock.calls[0][0].chunkSize).toBeUndefined();
  });

  it('says the model cannot be changed later, because it cannot', async () => {
    const { dialog } = await openCreate();

    expect(within(dialog).getByText(/cannot change this after the corpus is created/i))
      .toBeInTheDocument();
  });
  /**
   * Measured on the running app: a name already taken came back 409, and the message
   * rendered in the page's banner, under the dialog's overlay and inside the subtree
   * Radix marks aria-hidden. The dialog stayed open with nothing in it to say why.
   */
  it('shows a refusal in the dialog, which stays open', async () => {
    createCorpus.mockRejectedValue(new ApiError(409, 'Corpus already exists', "A corpus named 'docs' already exists."));
    const { user, dialog } = await openCreate();

    await user.type(within(dialog).getByLabelText(/^Name/), 'docs');
    await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/already exists/);
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });

  it('brings the refusal into view, since the dialog may have scrolled past it', async () => {
    // Measured in a 768px window: after pressing Create at the foot of a scrolled dialog,
    // the banner at its top sat 70px above the visible area.
    const scrolled: Element[] = [];
    const original = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = function (this: Element) { scrolled.push(this); };
    try {
      createCorpus.mockRejectedValue(new ApiError(409, 'Corpus already exists', "A corpus named 'docs' already exists."));
      const { user, dialog } = await openCreate();

      await user.type(within(dialog).getByLabelText(/^Name/), 'docs');
      await user.click(within(dialog).getByRole('button', { name: /^Create$/ }));

      const alert = await within(dialog).findByRole('alert');
      expect(scrolled).toContain(alert);
    } finally {
      Element.prototype.scrollIntoView = original;
    }
  });

  it('says why the model list is empty when it could not be read', async () => {
    // An empty picker with no reason reads as a provider with no models.
    listEmbeddingModels.mockRejectedValue(new ApiError(503, 'Embedding provider unreachable', 'Ollama did not answer.'));
    const user = userEvent.setup();
    render(<Listed {...props} />);

    await user.click(screen.getByRole('button', { name: /new corpus/i }));
    const dialog = await screen.findByRole('dialog');

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/did not answer/);
  });
});

describe('the list of corpora', () => {
  it('says a corpus that has never run is not indexed yet, rather than "indexed never"', () => {
    const fresh = {
      id: 'c1', name: 'fresh', state: 'ready', description: null, lastIndexedUtc: null,
      fileCount: 0, chunkCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
    } as unknown as Corpus;

    render(<Listed {...props} corpora={[fresh]} />);

    expect(screen.getByText('not indexed yet')).toBeInTheDocument();
    expect(screen.queryByText(/indexed never/)).not.toBeInTheDocument();
  });
});

describe('finding a corpus in the list', () => {
  const corpus = (name: string, state: string, description: string | null = null) => ({
    id: name, name, state, description, lastIndexedUtc: null,
    fileCount: 0, chunkCount: 0, pendingCount: 0, skippedCount: 0, failedCount: 0, sources: [], chunkSets: [],
  }) as unknown as Corpus;
  const list = [
    corpus('books', 'indexing', 'Technical library of PDF and EPUB'),
    corpus('docs', 'ready', 'Project documentation'),
    corpus('history', 'degraded', 'Commit history of the repository'),
  ];
  const names = () => screen.queryAllByRole('button').map((b) => b.querySelector('strong')?.textContent).filter(Boolean);

  it('matches the text in a name or a description, ignoring case and padding, and says how many match', async () => {
    const user = userEvent.setup();
    render(<Listed {...props} corpora={list} />);

    await user.type(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }), '  PDF ');
    expect(names()).toEqual(['books']);
    expect(screen.getByText('1 of 3 corpora')).toBeInTheDocument();

    await user.clear(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }));
    await user.type(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }), 'his');
    expect(names()).toEqual(['history']);
  });

  it('sorts by the choice in the menu, and keeps it for the next visit', async () => {
    const user = userEvent.setup();
    const sized = [{ ...list[0], chunkCount: 5 }, { ...list[1], chunkCount: 90 }, { ...list[2], chunkCount: 40 }];
    const first = render(<Listed {...props} corpora={sized} />);
    expect(names()).toEqual(['books', 'docs', 'history']);

    await user.click(screen.getByRole('combobox', { name: 'Sort by' }));
    await user.click(await screen.findByRole('option', { name: 'Most chunks' }));
    expect(names()).toEqual(['docs', 'history', 'books']);

    first.unmount();
    render(<Listed {...props} corpora={sized} />);
    expect(names()).toEqual(['docs', 'history', 'books']);
    expect(screen.getByRole('combobox', { name: 'Sort by' })).toHaveTextContent('Most chunks');
  });

  it('names the source folder when only that matches the text', async () => {
    const user = userEvent.setup();
    const folder = (rootPath: string) => ({ id: rootPath, kind: 'workspace', rootPath }) as unknown as Corpus['sources'][number];
    render(<Listed {...props} corpora={[list[0], { ...list[1], sources: [folder('repos/App/docs'), folder('repos/App/docs'), folder('repos/app/two')] }]} />);

    await user.type(screen.getByRole('searchbox'), 'repos/APP');
    expect(names()).toEqual(['docs']);
    expect(screen.getByText('Source folder: repos/App/docs and 1 more')).toBeInTheDocument();

    await user.clear(screen.getByRole('searchbox'));
    await user.type(screen.getByRole('searchbox'), 'doc');
    expect(screen.queryByText(/^Source folder:/)).not.toBeInTheDocument();
  });

  it('keeps the corpora in any of the states ticked', async () => {
    const user = userEvent.setup();
    render(<Listed {...props} corpora={list} />);

    await user.click(screen.getByRole('button', { name: 'State: Any state' }));
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'Degraded' }));
    await user.click(screen.getByRole('menuitemcheckbox', { name: 'Ready' }));

    expect(names()).toEqual(['docs', 'history']);
    expect(screen.getByRole('button', { name: 'State: 2 states' })).toBeInTheDocument();
  });

  it('says when nothing matches and clears both filters on request', async () => {
    const user = userEvent.setup();
    render(<Listed {...props} corpora={list} />);

    await user.type(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }), 'nothing like this');
    expect(screen.getByText('No corpus matches')).toBeInTheDocument();

    expect(screen.getByText('No corpus has that text in its name, description or source folders.')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Clear the filters' }));
    expect(names()).toEqual(['books', 'docs', 'history']);
    expect(screen.queryByText(/of 3 corpora/)).not.toBeInTheDocument();
    expect(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' })).toHaveFocus();
  });

  it('clears the filters when a corpus is created, so they cannot hide it', async () => {
    const user = userEvent.setup();
    render(<Listed {...props} corpora={list} />);
    await user.type(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }), 'books');
    await user.click(screen.getByRole('button', { name: 'New corpus' }));
    const dialog = await screen.findByRole('dialog');

    await user.type(within(dialog).getByLabelText(/^Name/), 'fresh');
    await user.click(within(dialog).getByRole('button', { name: /^Create/ }));

    await waitFor(() => expect(names()).toEqual(['books', 'docs', 'history']));
    expect(createCorpus).toHaveBeenCalled();
  });

  it.each([
    [false, 'No corpus is in the states you chose.'],
    [true, 'No corpus in the states you chose has that text in its name, description or source folders.'],
  ])('names only the filters that are set when nothing matches (text set: %s)', async (withText, hint) => {
    const user = userEvent.setup();
    render(<Listed {...props} corpora={list} />);

    if (withText) await user.type(screen.getByRole('searchbox', { name: 'Name, description or source folder contains' }), 'books');
    await user.click(screen.getByRole('button', { name: 'State: Any state' }));
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'Unavailable' }));

    expect(screen.getByText(hint)).toBeInTheDocument();
  });

  it('shows no filters while there are no corpora', () => {
    render(<Listed {...props} />);

    expect(screen.queryByRole('searchbox')).not.toBeInTheDocument();
    expect(screen.getByText('No corpora yet')).toBeInTheDocument();
  });
});


describe('creating a corpus that chooses documents from others', () => {
  const folders: Corpus = {
    id: 'c1', name: 'manuals', description: null, state: 'ready', createdUtc: new Date().toISOString(),
    lastIndexedUtc: null, sourceCount: 1, fileCount: 3, chunkCount: 9, skippedCount: 0, pendingCount: 0,
    failedCount: 0, chunkSets: [],
    sources: [{ id: 's1', kind: 'workspace', rootPath: 'manuals' } as Corpus['sources'][number]],
  };

  it('keeps the corpus it made when the choice is not saved, and retries only the choice', async () => {
    createCorpus.mockResolvedValue({ id: 'c9' });
    let save = (_: unknown) => {};
    saveSelection
      .mockRejectedValueOnce(new ApiError(400, 'Bad request', 'Choose a corpus.'))
      .mockReturnValueOnce(new Promise((resolve) => { save = resolve; }));
    const onRefresh = vi.fn(async () => {});
    const user = userEvent.setup();
    render(<Listed {...props} corpora={[folders]} onRefresh={onRefresh} />);
    await user.click(screen.getByRole('button', { name: /new corpus/i }));
    const dialog = await screen.findByRole('dialog');

    await user.type(within(dialog).getByRole('textbox', { name: 'Name' }), 'topic');
    await user.click(within(dialog).getByRole('radio', { name: 'Choose from other corpora' }));
    await user.click(within(dialog).getByRole('button', { name: 'Corpora to choose from: None chosen' }));
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'manuals' }));
    await user.keyboard('{Escape}');
    await user.type(within(dialog).getByRole('textbox', { name: 'What to include (optional)' }), 'Release notes');
    expect(within(dialog).getByText(/even if their key cannot search the corpora they come from/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Create' }));

    expect(await within(dialog).findByText(/The corpus was created, but/)).toBeInTheDocument();
    expect(onRefresh).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Try again' }));
    // Closing now would hide a second refusal.
    expect(within(dialog).getByText('Close', { selector: 'form button' })).toBeDisabled();
    save({});

    await waitFor(() => expect(onRefresh).toHaveBeenCalled());
    expect(createCorpus).toHaveBeenCalledTimes(1);
    expect((createCorpus.mock.calls[0][0] as { workspacePath?: string }).workspacePath).toBeUndefined();
    expect(saveSelection).toHaveBeenCalledTimes(2);
    expect(saveSelection).toHaveBeenLastCalledWith('c9', { inputs: ['manuals'], criteria: 'Release notes', rules: [] });
  });
});
