import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SelectionPanel } from './Selection';
import type { Corpus, SelectionDocument, SelectionDocumentPage, SelectionView } from '../api';

const selection = vi.fn();
const selectionDocuments = vi.fn();
const selectionHistory = vi.fn();
const decideSelection = vi.fn();
const previewSelection = vi.fn();
const saveSelection = vi.fn();

vi.mock('../api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api')>()),
  api: {
    selection: (...a: unknown[]) => selection(...a),
    selectionDocuments: (...a: unknown[]) => selectionDocuments(...a),
    selectionHistory: (...a: unknown[]) => selectionHistory(...a),
    decideSelection: (...a: unknown[]) => decideSelection(...a),
    previewSelection: (...a: unknown[]) => previewSelection(...a),
    saveSelection: (...a: unknown[]) => saveSelection(...a),
  },
}));

const corpus = { id: 'c9', name: 'topic', sources: [] } as unknown as Corpus;
const manuals = { id: 'c1', name: 'manuals', sources: [{ kind: 'workspace' }] } as unknown as Corpus;

function view(over: Partial<SelectionView> = {}): SelectionView {
  return {
    inputs: ['manuals'],
    criteria: 'Release notes',
    rules: [
      { verdict: 'Include', paths: ['notes/**'] },
      { verdict: 'Exclude', titleContains: ['draft'] },
    ],
    counts: { include: 2, exclude: 1, review: 0, needsPerson: 0, undecided: 0 },
    changed: 0,
    toAdd: 0,
    toRemove: 0,
    ...over,
  };
}

function doc(path: string, over: Partial<SelectionDocument> = {}): SelectionDocument {
  return {
    path,
    title: path,
    inputs: ['manuals'],
    sizeBytes: 10,
    verdict: 'Include',
    method: 'rule',
    actorName: null,
    reason: 'Rule 1',
    decidedUtc: '2026-01-01T00:00:00Z',
    changed: false,
    indexStatus: 'Indexed',
    ...over,
  };
}

const page = (documents: SelectionDocument[], total = documents.length): SelectionDocumentPage => ({ total, documents });

const props = {
  corpus,
  corpora: [manuals, corpus],
  run: '',
  onRefresh: vi.fn(),
  onSaved: vi.fn(),
  onError: vi.fn(),
};

/** The query of the latest page asked for, without the parts left unset. */
const asked = () => JSON.parse(JSON.stringify(selectionDocuments.mock.lastCall![1])) as unknown;

beforeEach(() => {
  vi.clearAllMocks();
  selection.mockResolvedValue(view());
  selectionDocuments.mockResolvedValue(page([doc('notes/a.md')]));
  decideSelection.mockResolvedValue(view());
  saveSelection.mockResolvedValue(view());
});

async function open() {
  const user = userEvent.setup();
  render(<SelectionPanel {...props} />);
  await screen.findByRole('list', { name: 'Documents to choose from' });
  return user;
}

describe('deciding on the documents of a curated corpus', () => {
  it('sends the selected rows with the reason, and undoes only what a person decided', async () => {
    selectionDocuments.mockResolvedValue(page([
      doc('a.md'),
      doc('b.md', { method: 'person', reason: null }),
      doc('c.md'),
    ]));
    const user = await open();
    expect(screen.getByRole('button', { name: 'Leave out' })).toBeDisabled();

    await user.click(screen.getByRole('checkbox', { name: 'Select a.md' }));
    expect(screen.getByRole('button', { name: 'Undo my decision' })).toBeDisabled();
    await user.click(screen.getByRole('checkbox', { name: 'Select b.md' }));
    await user.type(screen.getByRole('textbox', { name: 'Reason (optional)' }), 'out of date');
    const reads = selectionDocuments.mock.calls.length;
    await user.click(screen.getByRole('button', { name: 'Leave out' }));

    expect(decideSelection).toHaveBeenLastCalledWith(
      'c9', { verdict: 'Exclude', paths: ['a.md', 'b.md'], reason: 'out of date' });
    expect(await screen.findByText('Saved for 2 documents.')).toBeInTheDocument();
    await waitFor(() => expect(selectionDocuments.mock.calls.length).toBeGreaterThan(reads));

    await user.click(await screen.findByRole('checkbox', { name: 'Select all on this page' }));
    await user.click(screen.getByRole('button', { name: 'Undo my decision' }));

    expect(decideSelection).toHaveBeenLastCalledWith('c9', { withdraw: true, paths: ['b.md'], reason: undefined });
  });
});

describe('finding documents in a curated corpus', () => {
  it('asks the server for the page and the filters shown', async () => {
    selectionDocuments.mockImplementation(async (_id: string, q: { offset: number }) =>
      page([doc(`${q.offset}.md`)], 120));
    const user = await open();
    expect(asked()).toEqual({ offset: 0, limit: 50 });

    await user.click(screen.getByRole('button', { name: 'Next' }));
    await screen.findByRole('checkbox', { name: 'Select 50.md' });
    expect(asked()).toEqual({ offset: 50, limit: 50 });

    await user.click(screen.getByRole('combobox', { name: 'Decided by' }));
    await user.click(await screen.findByRole('option', { name: 'Decided by a person' }));
    await waitFor(() => expect(asked()).toEqual({ method: 'person', offset: 0, limit: 50 }));

    await user.type(screen.getByRole('searchbox', { name: 'Filter documents by path' }), 'notes');
    await waitFor(() => expect(asked()).toEqual({ method: 'person', text: 'notes', offset: 0, limit: 50 }));

    // A count shows that many documents, so it replaces the other filters.
    await user.click(screen.getByRole('button', { name: 'Left out 1' }));
    await waitFor(() => expect(asked()).toEqual({ verdict: 'exclude', offset: 0, limit: 50 }));
    expect(screen.getByRole('searchbox', { name: 'Filter documents by path' })).toHaveValue('');
  });

  it('ignores an answer for a filter that has since changed', async () => {
    const user = await open();
    let late: (p: SelectionDocumentPage) => void = () => {};
    selectionDocuments.mockImplementationOnce(() => new Promise((resolve) => { late = resolve; }));
    selectionDocuments.mockResolvedValue(page([doc('newer.md')]));

    await user.click(screen.getByRole('button', { name: 'Included 2' }));
    await user.click(screen.getByRole('button', { name: 'Left out 1' }));
    await screen.findByRole('checkbox', { name: 'Select newer.md' });
    late(page([doc('older.md')]));
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(screen.queryByRole('checkbox', { name: 'Select older.md' })).not.toBeInTheDocument();
    expect(screen.getByRole('checkbox', { name: 'Select newer.md' })).toBeInTheDocument();
  });
});

describe('editing the rules of a curated corpus', () => {
  async function edit() {
    const user = await open();
    await user.click(screen.getByRole('button', { name: 'Edit corpora and rules' }));
    return { user, dialog: await screen.findByRole('dialog') };
  }

  it('saves the rules in the order shown, without the tests left empty', async () => {
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Add rule' }));
    const added = within(dialog).getByRole('group', { name: 'Rule 3' });
    await user.type(within(added).getByRole('textbox', { name: 'Words in the text' }), 'breaking change\n\nremoved ');
    await user.click(within(added).getByRole('button', { name: 'Move rule 3 up' }));
    // The rule keeps the focus where it went, so it can be moved again from the keyboard.
    expect(within(dialog).getByRole('button', { name: 'Move rule 2 up' })).toHaveFocus();
    await user.keyboard('{Enter}');
    await user.click(within(dialog).getByRole('button', { name: 'Remove rule 3' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    expect(saveSelection).toHaveBeenCalledWith('c9', {
      inputs: ['manuals'],
      criteria: 'Release notes',
      rules: [
        { verdict: 'Include', textContains: ['breaking change', 'removed'] },
        { verdict: 'Include', paths: ['notes/**'] },
      ],
    });
    await waitFor(() => expect(props.onSaved).toHaveBeenCalled());
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('previews what each rule decides, and drops the counts when a rule changes', async () => {
    previewSelection.mockResolvedValue({ documents: 10, byRule: [6, 1], noRule: 3, needText: 0 });
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Preview' }));

    expect(await within(dialog).findByText('Rule 1 (Include): 6 documents')).toBeInTheDocument();
    expect(within(dialog).getByText('Rule 2 (Leave out): 1 document')).toBeInTheDocument();
    expect(within(dialog).getByText('No rule matches, so left out: 3 documents')).toBeInTheDocument();
    expect(previewSelection).toHaveBeenCalledWith('c9', expect.objectContaining({ inputs: ['manuals'] }));
    expect(saveSelection).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Move rule 1 down' }));

    expect(within(dialog).queryByText(/No rule matches/)).not.toBeInTheDocument();
  });
});
