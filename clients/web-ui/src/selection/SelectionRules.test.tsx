import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SelectionPanel } from './Selection';
import { doc, page, panelProps, view } from './fixtures';

const selection = vi.fn();
const selectionDocuments = vi.fn();
const selectionHistory = vi.fn();
const previewSelection = vi.fn();
const saveSelection = vi.fn();

vi.mock('../api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api')>()),
  api: {
    selection: (...a: unknown[]) => selection(...a),
    selectionDocuments: (...a: unknown[]) => selectionDocuments(...a),
    selectionHistory: (...a: unknown[]) => selectionHistory(...a),
    previewSelection: (...a: unknown[]) => previewSelection(...a),
    saveSelection: (...a: unknown[]) => saveSelection(...a),
    selectionExcerpts: () => Promise.resolve([]),
  },
}));

const props = panelProps();

/** The query of the latest page asked for, without the parts left unset. */
const asked = () => JSON.parse(JSON.stringify(selectionDocuments.mock.lastCall![1])) as unknown;

beforeEach(() => {
  vi.clearAllMocks();
  selection.mockResolvedValue(view());
  selectionDocuments.mockResolvedValue(page([doc('notes/a.md')]));
  saveSelection.mockResolvedValue(view());
});

async function open() {
  const user = userEvent.setup();
  render(<SelectionPanel {...props} />);
  await screen.findByRole('list', { name: 'Documents to choose from' });
  return user;
}

async function edit() {
  const user = await open();
  await user.click(screen.getByRole('button', { name: 'Edit corpora and rules' }));
  return { user, dialog: await screen.findByRole('dialog') };
}

const group = (dialog: HTMLElement, number: number) => within(dialog).getByRole('group', { name: `Rule ${number}` });

async function addTest(user: ReturnType<typeof userEvent.setup>, rule: HTMLElement, name: string) {
  await user.click(within(rule).getByRole('button', { name: /add a condition/ }));
  await user.click(await screen.findByRole('menuitem', { name }));
  // The menu finishes closing a turn of the timers later.
  await new Promise((resolve) => setTimeout(resolve, 0));
}

const field = (rule: HTMLElement, name: string) => within(rule).getByRole('textbox', { name });

describe('conditions on absent words and on how often words appear', () => {
  const rules = [
    { verdict: 'Include' as const, textContains: ['index'], textMinPerThousand: 3, textDoesNotContain: ['draft'] },
    { verdict: 'Exclude' as const, titleDoesNotContain: ['sql'] },
  ];

  it('shows the saved values and sends the edited ones', async () => {
    selection.mockResolvedValue(view({ rules }));
    const { user, dialog } = await edit();
    expect(field(group(dialog, 1), 'How often (optional)')).toHaveValue('3');
    expect(field(group(dialog, 1), 'Words not in the text')).toHaveValue('draft');
    expect(field(group(dialog, 2), 'Words not in the title')).toHaveValue('sql');

    await user.clear(field(group(dialog, 1), 'How often (optional)'));
    await user.type(field(group(dialog, 1), 'How often (optional)'), '2.5');
    await addTest(user, group(dialog, 2), 'Words in the text');
    await user.type(field(group(dialog, 2), 'Words in the text'), 'tuning');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    expect(saveSelection).toHaveBeenCalledWith('c9', expect.objectContaining({
      rules: [
        { verdict: 'Include', textContains: ['index'], textMinPerThousand: 2.5, textDoesNotContain: ['draft'] },
        { verdict: 'Exclude', titleDoesNotContain: ['sql'], textContains: ['tuning'] },
      ],
    }));
  });

  it('removes how often together with the words in the text', async () => {
    selection.mockResolvedValue(view({ rules }));
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Remove words in the text from rule 1' }));
    expect(within(dialog).queryByRole('textbox', { name: 'How often (optional)' })).not.toBeInTheDocument();
    await addTest(user, group(dialog, 1), 'Words in the text');
    expect(field(group(dialog, 1), 'How often (optional)')).toHaveValue('');
  });

  it('blocks save and preview while how often cannot be used', async () => {
    selection.mockResolvedValue(view({ rules }));
    previewSelection.mockResolvedValue({
      documents: 4, rules: [{ count: 4, documents: [] }, { count: 0, documents: [] }],
      noRule: { count: 0, documents: [] }, unread: 0,
    });
    const { user, dialog } = await edit();
    const rate = field(group(dialog, 1), 'How often (optional)');
    const save = within(dialog).getByRole('button', { name: 'Save' });
    const preview = within(dialog).getByRole('button', { name: 'Preview' });
    const type = async (value: string) => {
      await user.clear(rate);
      if (value) await user.type(rate, value);
    };

    // With the field empty, what would be sent matches what is sent while the field cannot be used.
    await type('');
    await user.click(preview);
    expect(await within(dialog).findByText('Rule 1 (Include): 4 documents')).toBeInTheDocument();

    for (const value of ['abc', '0', '-1', '1001']) {
      await type(value);
      expect(within(dialog).getByText('Rule 1: "How often" must be a number above 0 and no more than 1,000.'))
        .toBeInTheDocument();
      expect(save).toBeDisabled();
      expect(preview).toBeDisabled();
      expect(within(dialog).queryByText(/Rule 1 \(Include\)/)).not.toBeInTheDocument();
    }

    await type('1000');
    expect(save).toBeEnabled();
    expect(preview).toBeEnabled();

    await user.clear(field(group(dialog, 1), 'Words in the text'));
    expect(within(dialog).getByText('Rule 1: fill in "Words in the text", or clear "How often".'))
      .toBeInTheDocument();
    expect(save).toBeDisabled();
  });
});

describe('the saved rules on a curated corpus', () => {
  it('describes each rule and lists the documents of the one pressed', async () => {
    selection.mockResolvedValue(view({
      rules: [
        // A list with nothing in it is no condition.
        { verdict: 'Include', paths: [], titleContains: ['sql', 'database'], textContains: ['index'], textMinPerThousand: 3 },
        { verdict: 'Exclude', inputs: ['manuals'], textDoesNotContain: ['a', 'b', 'c', 'd', 'e'] },
      ],
      byRule: [12, 1],
      noRule: 7,
    }));
    const user = await open();
    const list = screen.getByRole('list', { name: 'Rules' });
    expect(within(list).getAllByRole('listitem').map((item) => item.textContent)).toEqual([
      '1. Include: title has "sql" or "database"; text has "index" at least 3 times per 1,000 words12 documents',
      '2. Leave out: from "manuals"; text does not have "a", "b", "c" and 2 more1 document',
      'No rule matches7 documents',
    ]);

    const second = screen.getByRole('button', { name: 'Rule 2: 1 document' });
    await user.click(second);
    await waitFor(() => expect(asked()).toEqual({ rule: '2', offset: 0, limit: 50 }));
    expect(second).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('Showing documents where rule 2 is the first that matches.')).toBeInTheDocument();
    await user.click(second);
    await waitFor(() => expect(asked()).toEqual({ offset: 0, limit: 50 }));
    expect(second).toHaveAttribute('aria-pressed', 'false');

    await user.click(screen.getByRole('button', { name: 'No rule matches: 7 documents' }));
    await waitFor(() => expect(asked()).toEqual({ rule: 'none', offset: 0, limit: 50 }));
    await user.click(screen.getByRole('button', { name: 'Show all documents' }));
    await waitFor(() => expect(asked()).toEqual({ offset: 0, limit: 50 }));
  });

  it('names the rule that matched a document, on the row and in its history', async () => {
    selectionDocuments.mockResolvedValue(page([
      doc('a.md', { rule: 3 }),
      doc('b.md', { rule: null, matchesNoRule: true, verdict: 'Exclude' }),
      doc('c.md', { method: 'person', actorName: 'Sam', rule: 1 }),
      doc('d.md', { rule: null }),
    ]));
    selectionHistory.mockResolvedValue([
      { verdict: 'Exclude', method: 'rule', actorName: null, reason: null, rule: 2, decidedUtc: '2026-01-01T00:00:00Z' },
    ]);
    const user = await open();
    const rows = within(screen.getByRole('list', { name: 'Documents to choose from' })).getAllByRole('listitem');

    expect(rows[0]).toHaveTextContent('Decided by rule 3');
    expect(rows[1]).toHaveTextContent('No rule matched');
    expect(rows[2]).toHaveTextContent('Decided by Sam');
    expect(rows[2]).not.toHaveTextContent('Decided by rule');
    expect(rows[3]).toHaveTextContent('Decided before the rules or corpora changed');

    await user.click(screen.getByRole('button', { name: 'History of a.md' }));
    expect(await within(rows[0]).findByText(/Decided by rule 2/)).toBeInTheDocument();
  });
});

describe('suggested documents and the order of the list', () => {
  it('shows the suggested documents, then all of them again', async () => {
    selection.mockResolvedValue(view({ suggested: 2 }));
    const user = await open();
    expect(screen.getByText('2 documents among the closest to the topic match no rule and have no decision from a person.')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Show them' }));
    await waitFor(() => expect(asked()).toEqual({ suggested: true, offset: 0, limit: 50 }));
    expect(screen.getByText('Showing documents among the closest to the topic that no rule matches and no person has decided on.'))
      .toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Show all documents' }));
    await waitFor(() => expect(asked()).toEqual({ offset: 0, limit: 50 }));
  });

  it('offers an order only once the documents have been compared with the topic', async () => {
    await open();
    expect(screen.queryByRole('combobox', { name: 'Order' })).not.toBeInTheDocument();
    expect(screen.queryByText(/among the closest to the topic/)).not.toBeInTheDocument();
  });

  it('goes to the first page on a new order, and keeps the order when a count is pressed', async () => {
    selection.mockResolvedValue(view({ compared: true }));
    selectionDocuments.mockImplementation(async (_id: string, q: { offset: number }) =>
      page([doc(`${q.offset}.md`)], 120));
    const user = await open();
    const order = screen.getByRole('combobox', { name: 'Order' });
    const choose = async (name: string) => {
      await user.click(order);
      await user.click(await screen.findByRole('option', { name }));
    };
    expect(order).toHaveTextContent('Closest to the topic first');

    await user.click(screen.getByRole('button', { name: 'Next' }));
    await screen.findByRole('checkbox', { name: 'Select 50.md' });
    await choose('Furthest from the topic first');
    await waitFor(() => expect(asked()).toEqual({ order: 'Furthest', offset: 0, limit: 50 }));

    await user.click(screen.getByRole('button', { name: 'Left out 1' }));
    await waitFor(() => expect(asked()).toEqual({ verdict: 'exclude', order: 'Furthest', offset: 0, limit: 50 }));

    await choose('By path');
    await waitFor(() => expect(asked()).toEqual({ verdict: 'exclude', order: 'Path', offset: 0, limit: 50 }));
  });
});
