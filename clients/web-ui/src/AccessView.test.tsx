import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { AccessView } from './AccessView';
import { api, ApiError, type TokenSummary } from './api';
import { localTime } from './ui';
import { renderWithQuery } from './test/query';
import { focusManager } from '@tanstack/react-query';
import { useState } from 'react';

/**
 * API keys. Revoking one locks an agent out on its next call, and nothing on this screen
 * can undo it, so it asks first and a refusal is shown in the dialog that asked.
 */
const listTokens = vi.fn();
const listCorpora = vi.fn();
const revokeToken = vi.fn();
const setTokenScopes = vi.fn();
const renameToken = vi.fn();
const createToken = vi.fn();
const setTokenCorpora = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    listTokens: (...a: unknown[]) => listTokens(...a),
    listCorpora: (...a: unknown[]) => listCorpora(...a),
    revokeToken: (...a: unknown[]) => revokeToken(...a),
    setTokenScopes: (...a: unknown[]) => setTokenScopes(...a),
    renameToken: (...a: unknown[]) => renameToken(...a),
    createToken: (...a: unknown[]) => createToken(...a),
    setTokenCorpora: (...a: unknown[]) => setTokenCorpora(...a),
  },
}));

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getApiTokens: async () => ({ data: await api.listTokens() }),
  getApiCorpora: async () => ({ data: await api.listCorpora() }),
}));

function token(over: Partial<TokenSummary> = {}): TokenSummary {
  return {
    id: 't1',
    name: 'laptop-agent',
    scopes: 'search',
    createdUtc: new Date().toISOString(),
    lastUsedUtc: null,
    expiresUtc: null,
    revokedUtc: null,
    corpusIds: [],
    allCorpora: true,
    ...over,
  };
}

beforeEach(() => {
  vi.clearAllMocks();
  listTokens.mockResolvedValue([token()]);
  listCorpora.mockResolvedValue([]);
  revokeToken.mockResolvedValue(undefined);
  setTokenScopes.mockResolvedValue(token());
  createToken.mockResolvedValue({ token: token(), secret: 'dex_a_b', mcpAddCommand: 'claude mcp add' });
  setTokenCorpora.mockResolvedValue(token());
});

describe('the key list', () => {
  it('shows each scope on its own, not the stored comma list', async () => {
    listTokens.mockResolvedValue([token({ scopes: 'search,ingest' })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText('ingest')).toBeInTheDocument();
    expect(screen.getByText('search')).toBeInTheDocument();
    expect(screen.queryByText('search,ingest')).not.toBeInTheDocument();
  });
});

describe('revoked keys', () => {
  it('are listed apart from the active ones, under a section that starts closed', async () => {
    listTokens.mockResolvedValue([
      token({ id: 'old', name: 'old-agent', revokedUtc: new Date().toISOString() }),
      token(),
    ]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    const active = await screen.findByRole('list', { name: 'Keys' });
    expect(within(active).getByText('laptop-agent')).toBeInTheDocument();
    expect(within(active).queryByText('old-agent')).not.toBeInTheDocument();
    expect(screen.getByText('old-agent')).not.toBeVisible();

    await userEvent.click(screen.getByText('Revoked keys (1)'));
    expect(screen.getByText('old-agent')).toBeVisible();
  });
});

describe('an expired key', () => {
  it('stays in the list with a badge that says so', async () => {
    listTokens.mockResolvedValue([token({ expiresUtc: new Date(Date.now() - 60_000).toISOString() })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    const keys = await screen.findByRole('list', { name: 'Keys' });
    expect(within(keys).getByText('expired')).toBeInTheDocument();
  });
});

describe('revoking a key', () => {
  it('asks first, and revokes nothing on cancel', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Revoke laptop-agent' }));
    const dialog = await screen.findByRole('dialog', { name: 'Revoke laptop-agent?' });
    expect(dialog).toHaveTextContent(/cannot be restored/);
    expect(revokeToken).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(revokeToken).not.toHaveBeenCalled();
  });

  it('revokes once confirmed, and reloads the list', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Revoke laptop-agent' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Revoke key' }));

    expect(revokeToken).toHaveBeenCalledWith('t1');
    await waitFor(() => expect(listTokens).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('says why in the dialog when the server refuses', async () => {
    revokeToken.mockRejectedValue(new ApiError(404, 'Not found', 'No such key.'));
    const onError = vi.fn();
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={onError} />);

    await user.click(await screen.findByRole('button', { name: 'Revoke laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Revoke key' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/No such key/);
    expect(onError).not.toHaveBeenCalled();
  });

  it('is not offered on a key already revoked', async () => {
    listTokens.mockResolvedValue([token({ revokedUtc: new Date().toISOString() })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText('Revoked keys (1)')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Revoke / })).not.toBeInTheDocument();
  });
});

/**
 * A key's scopes. Granting configure to an agent that already works should not mean issuing
 * it a new key, and what configure reaches is said where it is granted, because the corpus
 * mapping does not limit it.
 */
describe("a key's scopes", () => {
  it('are changed in place, and the list reloads', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit scopes of laptop-agent' }));
    const dialog = await screen.findByRole('dialog', { name: 'What laptop-agent can do' });
    await user.click(within(dialog).getByRole('button', { name: 'configure' }));
    expect(within(dialog).getByText(/does not limit which folders it can add/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));

    expect(setTokenScopes).toHaveBeenCalledWith('t1', ['search', 'configure']);
    await waitFor(() => expect(listTokens).toHaveBeenCalledTimes(2));
  });

  it('cannot be left empty', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit scopes of laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'search' }));

    expect(within(dialog).getByText(/needs at least one scope/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /Save/ })).toBeDisabled();
  });

  it('are not offered for change on a revoked key', async () => {
    listTokens.mockResolvedValue([token({ revokedUtc: new Date().toISOString() })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText('Revoked keys (1)')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Edit scopes of laptop-agent' })).not.toBeInTheDocument();
  });

  it('include configure when a key is created', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'setup-agent');
    await user.click(within(dialog).getByRole('button', { name: 'configure' }));
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));

    expect(createToken).toHaveBeenCalledWith('setup-agent', ['search', 'configure'], { all: true }, undefined);
  });

  it.each([
    ['In 7 days', 7],
    ['In 30 days', 30],
    ['In 90 days', 90],
    ['In 1 year', 365],
  ])('are created to expire when %s is chosen', async (choice, days) => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'short-lived');
    await user.click(within(dialog).getByRole('combobox', { name: 'Expires' }));
    await user.click(await screen.findByRole('option', { name: choice }));
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));

    expect(createToken).toHaveBeenCalledWith('short-lived', ['search'], { all: true }, days);
  });

  it('show the date they expire, and nothing for a key that never does', async () => {
    listTokens.mockResolvedValue([
      token({ id: 't1', name: 'for-a-week', expiresUtc: '2031-03-04T12:00:00Z' }),
      token({ id: 't2', name: 'for-ever' }),
    ]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText(localTime('2031-03-04T12:00:00Z'))).toBeInTheDocument();
    expect(screen.getAllByText('Expires')).toHaveLength(1);
  });

  it('show no date once revoked', async () => {
    const user = userEvent.setup();
    listTokens.mockResolvedValue([
      token({ name: 'gone', expiresUtc: '2031-03-04T12:00:00Z', revokedUtc: '2026-01-02T12:00:00Z' }),
    ]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByText('Revoked keys (1)'));

    expect(screen.getByText('gone')).toBeInTheDocument();
    expect(screen.queryByText('Expires')).not.toBeInTheDocument();
  });

  it('hold one of configure and configure-with-approval, never both', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    const configure = within(dialog).getByRole('button', { name: 'configure' });
    const approval = within(dialog).getByRole('button', { name: 'configure-with-approval' });

    await user.click(configure);
    await user.click(approval);
    expect(configure).toHaveAttribute('aria-pressed', 'false');

    await user.click(configure);
    expect(approval).toHaveAttribute('aria-pressed', 'false');

    await user.click(approval);
    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'careful-agent');
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));
    expect(createToken).toHaveBeenCalledWith('careful-agent', ['search', 'configure-with-approval'], { all: true }, undefined);
  });

  /**
   * Asking for a removal is its own scope, so an agent can be given it without being able to
   * configure anything, and the other way round. Nothing about it is ticked for a new key.
   */
  it('offer propose on its own, and never ticked for a new key', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    const propose = within(dialog).getByRole('button', { name: 'propose' });
    const configure = within(dialog).getByRole('button', { name: 'configure' });
    expect(propose).toHaveAttribute('aria-pressed', 'false');
    expect(within(dialog).getByText(/Each request waits for your decision under Approvals/)).toBeInTheDocument();

    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'reviewer');
    await user.click(propose);
    expect(configure).toHaveAttribute('aria-pressed', 'false');
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));

    expect(createToken).toHaveBeenCalledWith('reviewer', ['search', 'propose'], { all: true }, undefined);
  });

  /**
   * Detaching a document is its own scope, separate from adding one. A key that was given ingest
   * can no longer detach unless it also holds destroy, so ingest says so and destroy says what it
   * does, and ticking it warns that nothing asks first.
   */
  it('offer destroy on its own, never ticked for a new key, and warn when it is', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    const ingest = within(dialog).getByRole('button', { name: 'ingest' });
    const destroy = within(dialog).getByRole('button', { name: 'destroy' });
    expect(destroy).toHaveAttribute('aria-pressed', 'false');
    expect(within(dialog).getByText(/Detaching a document needs destroy/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/without asking you first\. .*A document that no other corpus uses\s+is then deleted/)).not.toBeInTheDocument();

    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'cleaner');
    await user.click(destroy);
    expect(ingest).toHaveAttribute('aria-pressed', 'false');
    expect(within(dialog).getByText(/without asking you first\. .*A document that no other corpus uses\s+is then deleted/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));

    expect(createToken).toHaveBeenCalledWith('cleaner', ['search', 'destroy'], { all: true }, undefined);
  });

  it('can give an existing key destroy, and the key keeps what it held', async () => {
    const user = userEvent.setup();
    listTokens.mockResolvedValue([token({ scopes: 'search,ingest' })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit scopes of laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'destroy' }));
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));

    expect(setTokenScopes).toHaveBeenCalledWith('t1', ['search', 'ingest', 'destroy']);
  });
});

/**
 * What a key reaches is every corpus, some, or none, and the three look different. A key left
 * with no corpus (the one it was restricted to was removed) is shown as such, and ticking nothing
 * is never a way to say "every corpus".
 */
describe('what a key reaches', () => {
  const corpora = [{ id: 'c1', name: 'books' }, { id: 'c2', name: 'docs' }];

  beforeEach(() => {
    listCorpora.mockResolvedValue(corpora);
  });

  it('names every corpus, the corpora ticked, or no corpus', async () => {
    listTokens.mockResolvedValue([
      token({ id: 'a', name: 'wide' }),
      token({ id: 'b', name: 'narrow', allCorpora: false, corpusIds: ['c1'] }),
      token({ id: 'c', name: 'stranded', allCorpora: false, corpusIds: [] }),
    ]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText('every corpus')).toBeInTheDocument();
    expect(screen.getByText('books')).toBeInTheDocument();
    expect(screen.getByText('no corpus')).toBeInTheDocument();
    expect(screen.getByText('no corpus').className).toMatch(/warn/);
  });

  it('starts an existing key on what it reaches', async () => {
    listTokens.mockResolvedValue([token({ allCorpora: false, corpusIds: ['c1'] })]);
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit corpora of laptop-agent' }));
    const dialog = await screen.findByRole('dialog', { name: 'What laptop-agent can reach' });

    expect(within(dialog).getByRole('radio', { name: 'Only these' })).toBeChecked();
    expect(within(dialog).getByRole('button', { name: 'books' })).toHaveAttribute('aria-pressed', 'true');
    expect(within(dialog).getByRole('button', { name: 'docs' })).toHaveAttribute('aria-pressed', 'false');
  });

  it('saves nothing ticked as no corpus, and says so first', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit corpora of laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('radio', { name: 'Every corpus' })).toBeChecked();
    await user.click(within(dialog).getByRole('radio', { name: 'Only these' }));
    expect(within(dialog).getByText(/this key reaches no corpus/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));

    expect(setTokenCorpora).toHaveBeenCalledWith('t1', { all: false, corpusIds: [] });
  });

  it('saves the corpora ticked', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit corpora of laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('radio', { name: 'Only these' }));
    await user.click(within(dialog).getByRole('button', { name: 'docs' }));
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));

    expect(setTokenCorpora).toHaveBeenCalledWith('t1', { all: false, corpusIds: ['c2'] });
  });

  it('saves every corpus only when it is chosen', async () => {
    listTokens.mockResolvedValue([token({ allCorpora: false, corpusIds: [] })]);
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Edit corpora of laptop-agent' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));
    expect(setTokenCorpora).toHaveBeenLastCalledWith('t1', { all: false, corpusIds: [] });

    await user.click(await screen.findByRole('button', { name: 'Edit corpora of laptop-agent' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('radio', { name: 'Every corpus' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: /Save/ }));
    expect(setTokenCorpora).toHaveBeenLastCalledWith('t1', { all: true });
  });

  it('is not offered as nothing ticked when a key is created', async () => {
    const user = userEvent.setup();
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: /New key/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New key' });
    await user.type(within(dialog).getByPlaceholderText('claude-code'), 'project-agent');
    expect(within(dialog).getByRole('radio', { name: 'Every corpus' })).toBeChecked();

    await user.click(within(dialog).getByRole('radio', { name: 'Only these' }));
    expect(within(dialog).getByRole('button', { name: /Create/ })).toBeDisabled();

    await user.click(within(dialog).getByRole('button', { name: 'books' }));
    await user.click(within(dialog).getByRole('button', { name: /Create/ }));

    expect(createToken).toHaveBeenCalledWith('project-agent', ['search'], { all: false, corpusIds: ['c1'] }, undefined);
  });
});

describe('before the keys and the corpora have arrived', () => {
  it('says it is loading, and neither that there are no keys nor an id in place of a name', async () => {
    let answer!: (c: unknown[]) => void;
    listTokens.mockResolvedValue([token({ allCorpora: false, corpusIds: ['c1'] })]);
    listCorpora.mockReturnValue(new Promise((resolve) => { answer = resolve; }));

    renderWithQuery(<AccessView onError={() => {}} />);

    expect(await screen.findByText('Loading…')).toBeInTheDocument();
    // The keys have answered by now and the corpora have not.
    await act(async () => {});
    expect(screen.queryByText('No keys')).not.toBeInTheDocument();
    expect(screen.queryByText('c1')).not.toBeInTheDocument();

    answer([{ id: 'c1', name: 'docs' }]);

    expect(await screen.findByText('docs')).toBeInTheDocument();
    expect(screen.queryByText('c1')).not.toBeInTheDocument();
  });
});

describe('when the first load fails', () => {
  it('ends the wait and says so, and does not stay on Loading', async () => {
    const onError = vi.fn();
    listTokens.mockRejectedValue(new Error('refused'));
    listCorpora.mockResolvedValue([]);

    renderWithQuery(<AccessView onError={onError} />);

    await waitFor(() => expect(onError).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByText('Loading…')).not.toBeInTheDocument());
  });

  it('says the keys could not be loaded and offers another try, rather than that there are none', async () => {
    listTokens.mockRejectedValueOnce(new Error('refused'));
    renderWithQuery(<AccessView onError={vi.fn()} />);

    expect(await screen.findByText('The keys could not be loaded')).toBeInTheDocument();
    expect(screen.queryByText('No keys')).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('laptop-agent')).toBeInTheDocument();
  });

  it('reads the corpus list again too, where that failed with the keys', async () => {
    listTokens.mockRejectedValueOnce(new Error('refused'));
    listCorpora.mockRejectedValueOnce(new Error('refused'));
    renderWithQuery(<AccessView onError={vi.fn()} />);
    await screen.findByText('The keys could not be loaded');

    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));

    await waitFor(() => expect(listCorpora).toHaveBeenCalledTimes(2));
  });

  it('does not tell someone creating a key that there are no corpora', async () => {
    listCorpora.mockRejectedValue(new Error('refused'));
    renderWithQuery(<AccessView onError={vi.fn()} />);
    expect(await screen.findByText('laptop-agent')).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: /new key/i }));

    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/The corpus list has not loaded/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/No corpora yet/)).not.toBeInTheDocument();
  });
});

describe('renaming a key', () => {
  it('sends the new name and reads the list again', async () => {
    const user = userEvent.setup();
    renameToken.mockResolvedValue({});
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: `Rename the key ${token().name}` }));
    const dialog = await screen.findByRole('dialog');
    const input = within(dialog).getByLabelText('New name');
    await user.clear(input);
    await user.type(input, 'laptop agent');
    await user.click(within(dialog).getByRole('button', { name: /^Rename$/ }));

    await waitFor(() => expect(renameToken).toHaveBeenCalledWith(token().id, 'laptop agent'));
    await waitFor(() => expect(listTokens).toHaveBeenCalledTimes(2));
  });

  it('offers no rename for a revoked key', async () => {
    listTokens.mockResolvedValue([token({ revokedUtc: new Date().toISOString() })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await screen.findByText('Revoked keys (1)');
    expect(screen.queryByRole('button', { name: /Rename the key/ })).not.toBeInTheDocument();
  });
});

/** Access with a button that leaves the screen and opens it again, over one query cache. */
function Reopened({ onError = () => {} }: { onError?: (e: unknown) => void }) {
  const [open, setOpen] = useState(true);
  return (
    <>
      <button type="button" onClick={() => setOpen((o) => !o)}>leave or return</button>
      {open && <AccessView onError={onError} />}
    </>
  );
}

const reopen = async () => {
  await userEvent.click(screen.getByRole('button', { name: 'leave or return' }));
  await userEvent.click(screen.getByRole('button', { name: 'leave or return' }));
};

describe('a list that was read before the screen was opened', () => {
  it('cannot be edited from until it has been read again', async () => {
    renderWithQuery(<Reopened />);
    await waitFor(() => expect(screen.getByRole('button', { name: /edit scopes of laptop-agent/i })).not.toHaveAttribute('aria-disabled'));

    let answer: (keys: TokenSummary[]) => void = () => {};
    listTokens.mockReturnValue(new Promise((r) => { answer = r; }));
    await reopen();

    expect(screen.getByRole('button', { name: /edit scopes of laptop-agent/i })).toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('button', { name: /edit corpora of laptop-agent/i })).toHaveAttribute('aria-disabled', 'true');

    answer([token({ scopes: 'search,ingest' })]);
    await waitFor(() => expect(screen.getByRole('button', { name: /edit scopes of laptop-agent/i })).not.toHaveAttribute('aria-disabled'));
    expect(screen.getByRole('button', { name: /edit corpora of laptop-agent/i })).not.toHaveAttribute('aria-disabled');
  });

  it('cannot be edited from when reading it again fails', async () => {
    renderWithQuery(<Reopened />);
    await waitFor(() => expect(screen.getByRole('button', { name: /edit scopes of laptop-agent/i })).not.toHaveAttribute('aria-disabled'));

    listTokens.mockRejectedValue(new Error('the server is busy'));
    await reopen();
    await waitFor(() => expect(listTokens).toHaveBeenCalledTimes(2));
    await new Promise((r) => setTimeout(r, 20));

    expect(screen.getByRole('button', { name: /edit scopes of laptop-agent/i })).toHaveAttribute('aria-disabled', 'true');
  });
});

describe('a key list that cannot be read', () => {
  it('says it is loading while it is tried again, and not that there are no keys', async () => {
    listTokens.mockRejectedValue(new Error('the server is busy'));
    renderWithQuery(<Reopened />);
    expect(await screen.findByText('The keys could not be loaded')).toBeInTheDocument();

    listTokens.mockReturnValue(new Promise(() => {}));
    await reopen();

    expect(screen.getByText('Loading…')).toBeInTheDocument();
    expect(screen.queryByText('No keys')).not.toBeInTheDocument();
  });

  it('is read again after a change made while its first read had not answered', async () => {
    listTokens.mockReturnValueOnce(new Promise(() => {})).mockResolvedValue([token({ name: 'made-just-now' })]);
    renderWithQuery(<AccessView onError={vi.fn()} />);

    await userEvent.click(screen.getByRole('button', { name: /new key/i }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByLabelText('Name'), 'made-just-now');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create' }));

    await waitFor(() => expect(listTokens).toHaveBeenCalledTimes(2));
    expect(await screen.findByText('made-just-now', { selector: 'h3, span, strong, div' })).toBeInTheDocument();
  });

  it('leaves a failed corpus list to the banner that reports it', async () => {
    listCorpora.mockRejectedValue(new Error('the corpus list could not be read'));
    const onError = vi.fn();
    renderWithQuery(<AccessView onError={onError} />);

    expect(await screen.findByText('laptop-agent')).toBeInTheDocument();
    expect(onError).not.toHaveBeenCalled();
    // Its ticks come from that list, so there is nothing to choose from.
    expect(screen.getByRole('button', { name: /edit corpora of laptop-agent/i })).toHaveAttribute('aria-disabled', 'true');
  });
});

describe('the key list while something is being read', () => {
  const scopes = () => screen.getByRole('button', { name: /edit scopes of laptop-agent/i });

  it('stays on screen while a failed corpus list is tried again', async () => {
    listCorpora.mockRejectedValue(new Error('the corpus list could not be read'));
    renderWithQuery(<AccessView onError={vi.fn()} />);
    expect(await screen.findByText('laptop-agent')).toBeInTheDocument();

    listCorpora.mockReturnValue(new Promise(() => {}));
    await act(async () => { focusManager.setFocused(false); focusManager.setFocused(true); });

    expect(screen.getByRole('button', { name: /revoke laptop-agent/i })).toBeInTheDocument();
    focusManager.setFocused(undefined);
  });

  it('cannot be edited from while the keys are read again', async () => {
    renderWithQuery(<AccessView onError={vi.fn()} />);
    await waitFor(() => expect(scopes()).not.toHaveAttribute('aria-disabled'));

    listTokens.mockReturnValue(new Promise(() => {}));
    await act(async () => { focusManager.setFocused(false); focusManager.setFocused(true); });

    expect(scopes()).toHaveAttribute('aria-disabled', 'true');
    focusManager.setFocused(undefined);
  });

  it('does not report again a failure from an earlier visit', async () => {
    const onError = vi.fn();
    renderWithQuery(<Reopened onError={onError} />);
    await waitFor(() => expect(scopes()).not.toHaveAttribute('aria-disabled'));
    listTokens.mockRejectedValue(new Error('the server is busy'));
    await reopen();
    await waitFor(() => expect(onError).toHaveBeenCalledTimes(1));

    listTokens.mockResolvedValue([token()]);
    await reopen();
    await waitFor(() => expect(scopes()).not.toHaveAttribute('aria-disabled'));

    expect(onError).toHaveBeenCalledTimes(1);
  });
});

describe('an edit button that is held back while the list is read', () => {
  const scopes = () => screen.getByRole('button', { name: /edit scopes of laptop-agent/i });

  it('keeps the keyboard focus its dialog gives back after a save', async () => {
    renderWithQuery(<AccessView onError={vi.fn()} />);
    await waitFor(() => expect(scopes()).not.toHaveAttribute('aria-disabled'));
    await userEvent.click(scopes());
    listTokens.mockReturnValue(new Promise(() => {}));

    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /Save/ }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await waitFor(() => expect(scopes()).toHaveFocus());
    expect(scopes()).toHaveAttribute('aria-disabled', 'true');
  });

  it('opens nothing when pressed', async () => {
    renderWithQuery(<AccessView onError={vi.fn()} />);
    await waitFor(() => expect(scopes()).not.toHaveAttribute('aria-disabled'));
    listTokens.mockReturnValue(new Promise(() => {}));
    await act(async () => { focusManager.setFocused(false); focusManager.setFocused(true); });

    await userEvent.click(scopes());
    await userEvent.click(screen.getByRole('button', { name: /edit corpora of laptop-agent/i }));

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    focusManager.setFocused(undefined);
  });
});
