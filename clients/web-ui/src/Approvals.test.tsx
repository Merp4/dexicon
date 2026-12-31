import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApprovalsView, changeHeadline, headline, takes } from './Approvals';
import { api, ApiError, type ConfigRequest, type Proposal } from './api';
import { renderWithQuery } from './test/query';

/**
 * Removals agents have asked for, decided by a person.
 *
 * Approving removes something for good, so it asks first with the figures the server worked out,
 * and a refusal appears where the person is looking: in the dialog for an approval, on the
 * request for a rejection. What would go is the server's figure and the agent's reason is shown
 * as text beside it.
 */
const listProposals = vi.fn();
const approveProposal = vi.fn();
const rejectProposal = vi.fn();
const listConfigRequests = vi.fn();
const approveConfigRequest = vi.fn();
const rejectConfigRequest = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: {
    listProposals: (...a: unknown[]) => listProposals(...a),
    approveProposal: (...a: unknown[]) => approveProposal(...a),
    rejectProposal: (...a: unknown[]) => rejectProposal(...a),
    listConfigRequests: (...a: unknown[]) => listConfigRequests(...a),
    approveConfigRequest: (...a: unknown[]) => approveConfigRequest(...a),
    rejectConfigRequest: (...a: unknown[]) => rejectConfigRequest(...a),
  },
}));

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getApiProposals: async (o: { query: { decided: boolean } }) => ({ data: await api.listProposals(o.query.decided) }),
  getApiConfigRequests: async (o: { query: { decided: boolean } }) => ({ data: await api.listConfigRequests(o.query.decided) }),
}));

function proposal(over: Partial<Proposal> = {}): Proposal {
  return {
    id: 'p1',
    createdUtc: new Date(Date.now() - 3 * 60_000).toISOString(),
    keyName: 'research-agent',
    corpusName: 'notes',
    kind: 'source',
    target: 'files:docs',
    reason: 'superseded by the new export',
    status: 'pending',
    decidedUtc: null,
    error: null,
    gone: false,
    facts: { sources: 1, files: 214, chunks: 1912, chunkSets: 2, blocker: null },
    ...over,
  };
}

const onError = vi.fn();
const onDecided = vi.fn();

function show() {
  return renderWithQuery(<ApprovalsView onError={onError} onDecided={onDecided} />);
}

beforeEach(() => {
  vi.clearAllMocks();
  listProposals.mockResolvedValue([proposal()]);
  approveProposal.mockResolvedValue(proposal({ status: 'approved' }));
  rejectProposal.mockResolvedValue(proposal({ status: 'rejected' }));
  listConfigRequests.mockResolvedValue([]);
  approveConfigRequest.mockResolvedValue({});
  rejectConfigRequest.mockResolvedValue({});
});

describe('what is waiting', () => {
  it('says what each request would remove, how much, and who asked for it and why', async () => {
    show();

    expect(await screen.findByText('Remove the source files:docs from notes')).toBeInTheDocument();
    expect(screen.getByText(/214 files and 1,912 chunks, across 2 chunk sets/)).toBeInTheDocument();
    expect(screen.getByText('research-agent said')).toBeInTheDocument();
    expect(screen.getByText('superseded by the new export')).toBeInTheDocument();
    expect(screen.getByText(/Asked/)).toBeInTheDocument();
    expect(listProposals).toHaveBeenCalledWith(false);
  });

  it('shows the agent\'s reason as text, not as markup', async () => {
    listProposals.mockResolvedValue([proposal({ reason: '<img src=x onerror=alert(1)> **now**' })]);
    show();

    expect(await screen.findByText('<img src=x onerror=alert(1)> **now**')).toBeInTheDocument();
    expect(document.querySelector('img')).toBeNull();
  });

  it('counts documents for a history source, which may hold stashes beside its commits', async () => {
    listProposals.mockResolvedValue([proposal({ target: 'history:repos/app' })]);
    show();

    expect(await screen.findByText(/214 documents and 1,912 chunks/)).toBeInTheDocument();
  });

  it('says plainly that nothing is waiting, and where requests come from', async () => {
    listProposals.mockResolvedValue([]);
    show();

    expect(await screen.findByText('Nothing is waiting')).toBeInTheDocument();
    expect(screen.getByText(/Grant the scopes to a key on the Access page/)).toBeInTheDocument();
  });

  it('warns when the target has gone, and when something stands in the way', async () => {
    listProposals.mockResolvedValue([
      proposal({ id: 'gone', gone: true, facts: null }),
      proposal({
        id: 'blocked', kind: 'chunk_set', target: 'alt-1',
        facts: { sources: 0, files: 12, chunks: 300, chunkSets: 1, blocker: 'it is the default chunk set' },
      }),
    ]);
    show();

    expect(await screen.findByText(/no longer exists\. If you approve it, nothing is removed and the request is marked as failed/)).toBeInTheDocument();
    expect(screen.getByText(/cannot be approved now: it is the default chunk set/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Approve: Delete the chunk set alt-1/ })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Approve: Remove the source files:docs/ })).toBeEnabled();
  });
});

describe('approving', () => {
  it('asks first, with the figures, and removes nothing until it is confirmed', async () => {
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog', { name: 'Remove the source files:docs from notes?' });
    expect(within(dialog).getByText(/This removes 214 files and 1,912 chunks, across 2 chunk sets/)).toBeInTheDocument();
    expect(approveProposal).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(approveProposal).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('approves on confirmation, reloads the list and tells the page something moved', async () => {
    const user = userEvent.setup();
    show();
    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog');
    listProposals.mockResolvedValue([]);

    await user.click(within(dialog).getByRole('button', { name: 'Approve and remove' }));

    expect(approveProposal).toHaveBeenCalledWith('p1');
    await waitFor(() => expect(onDecided).toHaveBeenCalledTimes(1));
    expect(await screen.findByText('Nothing is waiting')).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('reads the configuration requests again too once a removal is approved', async () => {
    const user = userEvent.setup();
    show();
    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog');
    const reads = listConfigRequests.mock.calls.length;

    await user.click(within(dialog).getByRole('button', { name: 'Approve and remove' }));

    await waitFor(() => expect(listConfigRequests.mock.calls.length).toBeGreaterThan(reads));
  });

  it('says an uploaded document is deleted with its last attachment, not that it is indexed again', async () => {
    listProposals.mockResolvedValue([
      proposal({ kind: 'document', target: 'paper.md', facts: { sources: 1, files: 1, chunks: 12, chunkSets: 2, blocker: null } }),
    ]);
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Detach the document/ }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/This removes 12 chunks, across 2 chunk sets/)).toBeInTheDocument();
    expect(within(dialog).getByText(/deleted from storage if no other corpus holds it\. This cannot be undone: upload the document again/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/files on disk/i)).not.toBeInTheDocument();
    expect(within(dialog).queryByText(/index it again/i)).not.toBeInTheDocument();
  });

  it('keeps the files-on-disk wording for a source', async () => {
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/Files on disk are not changed/)).toBeInTheDocument();
  });

  it('says removing a corpus deletes the uploaded documents no other corpus holds', async () => {
    listProposals.mockResolvedValue([
      proposal({ kind: 'corpus', target: 'notes', facts: { sources: 2, files: 9, chunks: 40, chunkSets: 1, blocker: null } }),
    ]);
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Delete the corpus notes/ }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).getByText(/Files on disk are not changed\. Uploaded documents that no other corpus holds are deleted/))
      .toBeInTheDocument();
    expect(within(dialog).getByText(/index the folders again and upload the documents again/)).toBeInTheDocument();
  });

  it('shows a refusal in the dialog and leaves the dialog open to be read', async () => {
    const user = userEvent.setup();
    approveProposal.mockRejectedValue(new ApiError(
      409, 'Cannot delete a chunk set while it is being indexed', 'A job is working on \'alt-1\'.'));
    show();
    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog');

    await user.click(within(dialog).getByRole('button', { name: 'Approve and remove' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/A job is working on 'alt-1'/);
    expect(within(dialog).getByRole('button', { name: 'Approve and remove' })).toBeEnabled();
    expect(onError).not.toHaveBeenCalled();
    expect(onDecided).not.toHaveBeenCalled();
  });

  it('stays open to say why, when approving a removal records it as failed', async () => {
    const user = userEvent.setup();
    approveProposal.mockResolvedValue(proposal({ status: 'failed', error: 'It was removed meanwhile.' }));
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Approve and remove' }));

    expect(await within(dialog).findByText(/It was removed meanwhile/)).toBeInTheDocument();
    expect(onDecided).not.toHaveBeenCalled();
    await user.click(within(dialog).getByText('Close', { selector: 'button' }));
    expect(onDecided).toHaveBeenCalled();
  });

  it('records a request whose target has gone as failed, and says that before it does', async () => {
    const user = userEvent.setup();
    listProposals.mockResolvedValue([proposal({ gone: true, facts: null })]);
    show();

    await user.click(await screen.findByRole('button', { name: /Approve:/ }));
    const dialog = await screen.findByRole('dialog', { name: 'Record this request as failed?' });

    expect(within(dialog).getByText(/nothing will be removed/)).toBeInTheDocument();
    approveProposal.mockResolvedValue(proposal({ status: 'failed', error: 'The source is no longer there.' }));
    await user.click(within(dialog).getByRole('button', { name: 'Record as failed' }));
    expect(approveProposal).toHaveBeenCalledWith('p1');
    // The card had said so already, so there is nothing to stay open for.
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('cannot close a removal while its approval is in flight', async () => {
    const user = userEvent.setup();
    approveProposal.mockReturnValue(new Promise(() => {}));
    show();

    await user.click(await screen.findByRole('button', { name: /Approve: Remove the source/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Approve and remove' }));

    expect(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' })).toBeDisabled();
    await user.keyboard('{Escape}');
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });
});

describe('rejecting', () => {
  it('rejects without asking, since nothing is lost, and reloads', async () => {
    const user = userEvent.setup();
    show();
    listProposals.mockResolvedValue([]);

    await user.click(await screen.findByRole('button', { name: /Reject: Remove the source/ }));

    expect(rejectProposal).toHaveBeenCalledWith('p1');
    await waitFor(() => expect(onDecided).toHaveBeenCalledTimes(1));
    expect(await screen.findByText('Nothing is waiting')).toBeInTheDocument();
  });

  it('shows a refusal on the request it came from', async () => {
    const user = userEvent.setup();
    rejectProposal.mockRejectedValue(new ApiError(409, 'Already decided', 'This proposal was decided by someone else a moment ago.'));
    listProposals.mockResolvedValue([proposal(), proposal({ id: 'p2', target: 'files:notes' })]);
    show();

    const first = (await screen.findAllByRole('listitem'))[0];
    await user.click(within(first).getByRole('button', { name: /Reject:/ }));

    expect(await within(first).findByRole('alert')).toHaveTextContent(/decided by someone else/);
    expect(within(screen.getAllByRole('listitem')[1]).queryByRole('alert')).not.toBeInTheDocument();
    expect(onError).not.toHaveBeenCalled();
  });
});

describe('what has been decided', () => {
  it('lists the outcomes, with the reason one failed, and offers no action on them', async () => {
    const user = userEvent.setup();
    listProposals.mockImplementation((decided: boolean) => Promise.resolve(decided
      ? [
        proposal({ id: 'a', status: 'approved', decidedUtc: new Date().toISOString(), facts: null }),
        proposal({ id: 'r', target: 'files:notes', status: 'rejected', decidedUtc: new Date().toISOString(), facts: null }),
        proposal({
          id: 'f', target: 'files:old', status: 'failed', decidedUtc: new Date().toISOString(), facts: null,
          error: 'The source is no longer there.',
        }),
      ]
      : [proposal()]));
    show();
    await screen.findByText('Remove the source files:docs from notes');

    await user.click(screen.getByRole('radio', { name: 'Decided' }));

    expect(await screen.findByText('approved')).toBeInTheDocument();
    expect(screen.getByText('rejected')).toBeInTheDocument();
    expect(screen.getByText('failed')).toBeInTheDocument();
    expect(screen.getByText(/it was removed/)).toBeInTheDocument();
    expect(screen.getByText(/it stays/)).toBeInTheDocument();
    expect(screen.getByText(/The source is no longer there\./)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Approve:|Reject:/ })).not.toBeInTheDocument();
    expect(listProposals).toHaveBeenLastCalledWith(true);
  });

  it('does not draw the waiting requests as decided ones while the decided list loads', async () => {
    const user = userEvent.setup();
    let answer!: (rows: Proposal[]) => void;
    listProposals.mockImplementation((decided: boolean) => decided
      ? new Promise<Proposal[]>((resolve) => { answer = resolve; })
      : Promise.resolve([proposal()]));
    show();
    await screen.findByText('Remove the source files:docs from notes');

    // Testing Library flushes effects before it returns, so the commit that would draw the old
    // rows is gone by the time anything can query the page. What React added is recorded as it
    // happens instead.
    const drawn: string[] = [];
    const watch = new MutationObserver((records) => records.forEach((r) => r.addedNodes.forEach((n) => drawn.push(n.textContent ?? ''))));
    watch.observe(document.body, { childList: true, subtree: true });

    await user.click(screen.getByRole('radio', { name: 'Decided' }));
    await screen.findByText(/Loading/);
    watch.disconnect();

    expect(drawn.join('\n')).not.toContain('pending');
    expect(screen.queryByText('Remove the source files:docs from notes')).not.toBeInTheDocument();

    answer([proposal({ id: 'a', status: 'approved', decidedUtc: new Date().toISOString(), facts: null })]);
    expect(await screen.findByText('approved')).toBeInTheDocument();
  });

  it('says so when nothing has been decided', async () => {
    const user = userEvent.setup();
    listProposals.mockImplementation((decided: boolean) => Promise.resolve(decided ? [] : [proposal()]));
    show();
    await screen.findByText('Remove the source files:docs from notes');

    await user.click(screen.getByRole('radio', { name: 'Decided' }));

    expect(await screen.findByText('Nothing has been decided yet')).toBeInTheDocument();
  });
});

function change(over: Partial<ConfigRequest> = {}): ConfigRequest {
  return {
    id: 'c1',
    createdUtc: new Date(Date.now() - 2 * 60_000).toISOString(),
    keyName: 'laptop-agent',
    corpusName: 'notes',
    kind: 'add_source',
    reason: 'the drafts are needed',
    status: 'pending',
    changes: [{ setting: 'exclude', from: '**/bin/**', to: '**/draft/**' }],
    gone: false,
    folder: 'drafts',
    sourceKind: 'files',
    ...over,
  };
}

describe('configuration changes', () => {
  beforeEach(() => {
    listProposals.mockResolvedValue([]);
    listConfigRequests.mockResolvedValue([change()]);
  });

  it('names a setting in words, and one it does not know as it came', async () => {
    listConfigRequests.mockResolvedValue([change({
      changes: [{ setting: 'maxFileKb', from: '256', to: '512' }, { setting: 'somethingNew', from: null, to: 'on' }],
    })]);
    show();

    expect(await screen.findByText('Size limit (KB):')).toBeInTheDocument();
    expect(screen.getByText('somethingNew:')).toBeInTheDocument();
  });

  it('shows what would change, who asked, and what it opens up', async () => {
    show();

    expect(await screen.findByText('Add drafts to notes')).toBeInTheDocument();
    expect(screen.getByText('**/bin/**')).toBeInTheDocument();
    expect(screen.getByText('**/draft/**')).toBeInTheDocument();
    expect(screen.getByText('the drafts are needed')).toBeInTheDocument();
    expect(screen.getByText(/laptop-agent said/)).toBeInTheDocument();
    expect(screen.getByText(/will be able to search the files in this folder/)).toBeInTheDocument();
  });

  it('asks before applying, and applies only on the second answer', async () => {
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));
    expect(approveConfigRequest).not.toHaveBeenCalled();

    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Approve and apply' }));

    expect(approveConfigRequest).toHaveBeenCalledWith('c1');
    expect(approveProposal).not.toHaveBeenCalled();
    expect(onDecided).toHaveBeenCalled();
  });

  it('says so when approving records the request as failed, rather than closing', async () => {
    const user = userEvent.setup();
    approveConfigRequest.mockResolvedValue(change({ status: 'failed', error: 'The source is no longer there.' }));
    show();

    await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Approve and apply' }));

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText(/The source is no longer there/)).toBeInTheDocument();
    expect(onDecided).not.toHaveBeenCalled();
    // The dialog's own corner button is also named Close; this is the one with the words.
    await user.click(within(dialog).getByText('Close', { selector: 'button' }));
    expect(onDecided).toHaveBeenCalled();
  });

  it('rejects through the configuration route', async () => {
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: 'Reject: Add drafts to notes' }));

    expect(rejectConfigRequest).toHaveBeenCalledWith('c1');
    expect(rejectProposal).not.toHaveBeenCalled();
  });

  it('cannot be approved while something stands in the way', async () => {
    listConfigRequests.mockResolvedValue([change({ blocker: 'The folder is already indexed.' })]);
    show();

    expect(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' })).toBeDisabled();
    expect(screen.getByText(/already indexed/)).toBeInTheDocument();
  });

  it('lists removals and changes together, oldest first', async () => {
    listProposals.mockResolvedValue([proposal()]);
    // Older than the removal, so that the order is not the order the two lists are joined in.
    listConfigRequests.mockResolvedValue([change({ createdUtc: new Date(Date.now() - 24 * 60 * 60_000).toISOString() })]);
    show();

    await screen.findByText('Add drafts to notes');
    const rows = screen.getAllByRole('listitem').filter((li) => li.querySelector('blockquote'));
    expect(rows).toHaveLength(2);
    expect(rows[0]).toHaveTextContent('laptop-agent');
    expect(rows[1]).toHaveTextContent('research-agent');
  });

  it('says a changed filter can add to the index as well as remove from it', async () => {
    listConfigRequests.mockResolvedValue([change({ kind: 'change_source' })]);
    show();

    expect(await screen.findByText(/can add content to the index as well as remove it/)).toBeInTheDocument();
  });

  it('says a commit history holds what the folder no longer does', async () => {
    listConfigRequests.mockResolvedValue([change({ sourceKind: 'history' })]);
    show();

    expect(await screen.findByText(/search this commit history/)).toBeInTheDocument();
  });

  it('stays open to say what failed after a change was applied', async () => {
    const user = userEvent.setup();
    approveConfigRequest.mockResolvedValue(change({ status: 'approved', error: 'Applied, but a step after it failed.' }));
    show();

    await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Approve and apply' }));

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText(/a step after it failed/)).toBeInTheDocument();
    expect(onDecided).not.toHaveBeenCalled();
    await user.click(within(dialog).getByText('Close', { selector: 'button' }));
    expect(onDecided).toHaveBeenCalled();
  });

  it('cannot be closed while the approval is in flight, so the answer has somewhere to go', async () => {
    const user = userEvent.setup();
    let answer: (value: unknown) => void = () => {};
    approveConfigRequest.mockReturnValue(new Promise((resolve) => { answer = resolve; }));
    show();

    await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Approve and apply' }));

    expect(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' })).toBeDisabled();
    await user.keyboard('{Escape}');
    expect(screen.getByRole('dialog')).toBeInTheDocument();

    answer(change({ status: 'failed', error: 'The source is no longer there.' }));
    expect(await screen.findByText(/The source is no longer there/)).toBeInTheDocument();
  });

  it('will not approve from a dialog once something stands in the way', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
      show();
      await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));

      listConfigRequests.mockResolvedValue([change({ blocker: 'The folder is away.' })]);
      await vi.advanceTimersByTimeAsync(30_000);

      const dialog = await screen.findByRole('dialog');
      expect(await within(dialog).findByText(/The folder is away/)).toBeInTheDocument();
      expect(within(dialog).getByRole('button', { name: 'Approve and apply' })).toBeDisabled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps the open dialog on what the request says now', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
      show();
      await user.click(await screen.findByRole('button', { name: 'Approve: Add drafts to notes' }));

      // Renamed elsewhere; the next poll reads it.
      listConfigRequests.mockResolvedValue([change({ corpusName: 'handbook' })]);
      await vi.advanceTimersByTimeAsync(30_000);

      expect(await screen.findByRole('dialog', { name: 'Add drafts to handbook?' })).toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  });

  it('names each kind, and the whole workspace where the folder is the root', () => {
    expect(changeHeadline(change({ kind: 'create_corpus', corpusName: 'papers', folder: null }))).toBe('Create the corpus "papers"');
    expect(changeHeadline(change({ kind: 'create_corpus', corpusName: 'papers', folder: '' })))
      .toBe('Create the corpus "papers" and index the whole workspace');
    // A name worded as the rest of the sentence stays inside its quotes.
    expect(changeHeadline(change({ kind: 'create_corpus', corpusName: 'notes and index "docs"', folder: null })))
      .toBe('Create the corpus "notes and index \\"docs\\""');
    expect(changeHeadline(change({ kind: 'create_corpus', corpusName: 'café [non-ASCII: U+00E9]', folder: null })))
      .toBe('Create the corpus "café" [non-ASCII: U+00E9]');
    expect(changeHeadline(change({ kind: 'change_corpus', folder: null }))).toBe('Change the corpus notes');
    expect(changeHeadline(change({ kind: 'change_source', sourceKind: 'history', folder: 'repos/app' })))
      .toBe('Change how notes indexes the commit history of repos/app');
  });
});

describe('the words for each kind', () => {
  it('names what is removed from where', () => {
    const base = proposal();
    expect(headline({ ...base, kind: 'source', target: 'files:docs' })).toBe('Remove the source files:docs from notes');
    expect(headline({ ...base, kind: 'chunk_set', target: 'alt-1' })).toBe('Delete the chunk set alt-1 from notes');
    expect(headline({ ...base, kind: 'document', target: 'paper.md' })).toBe('Detach the document paper.md from notes');
    expect(headline({ ...base, kind: 'corpus', target: 'notes' })).toBe('Delete the corpus notes');
  });

  it('counts what each kind would take, singular where it is one', () => {
    const facts = { sources: 3, files: 58, chunks: 402, chunkSets: 1, blocker: null };
    const base = proposal({ facts });
    expect(takes({ ...base, kind: 'corpus' })).toBe('3 sources, 58 files and 402 chunks, across 1 chunk set');
    expect(takes({ ...base, kind: 'chunk_set' })).toBe('402 chunks, from 58 files');
    expect(takes({ ...base, kind: 'document', facts: { ...facts, chunks: 1, chunkSets: 2 } })).toBe('1 chunk, across 2 chunk sets');
    expect(takes({ ...base, facts: null })).toBeNull();
  });
});

describe('requests that could not be read', () => {
  it('stops loading and offers another try', async () => {
    const user = userEvent.setup();
    listProposals.mockRejectedValueOnce(new ApiError(400, 'Bad request'));
    show();

    expect(await screen.findByText('The requests could not be loaded')).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('Remove the source files:docs from notes')).toBeInTheDocument();
  });
});
