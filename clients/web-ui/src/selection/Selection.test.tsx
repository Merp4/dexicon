import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SelectionPanel } from './Selection';
import type { SelectionDocumentPage, SelectionView } from '../api';
import { doc, page, panelProps, view } from './fixtures';

const selection = vi.fn();
const selectionDocuments = vi.fn();
const selectionHistory = vi.fn();
const decideSelection = vi.fn();
const previewSelection = vi.fn();
const saveSelection = vi.fn();
const selectionExcerpts = vi.fn();

vi.mock('../api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api')>()),
  api: {
    selection: (...a: unknown[]) => selection(...a),
    selectionDocuments: (...a: unknown[]) => selectionDocuments(...a),
    selectionHistory: (...a: unknown[]) => selectionHistory(...a),
    decideSelection: (...a: unknown[]) => decideSelection(...a),
    previewSelection: (...a: unknown[]) => previewSelection(...a),
    saveSelection: (...a: unknown[]) => saveSelection(...a),
    selectionExcerpts: (...a: unknown[]) => selectionExcerpts(...a),
  },
}));

const props = panelProps();

/** One turn of the timers, for focus that a closing menu moves later. */
const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

/** The query of the latest page asked for, without the parts left unset. */
const asked = () => JSON.parse(JSON.stringify(selectionDocuments.mock.lastCall![1])) as unknown;

beforeEach(() => {
  vi.clearAllMocks();
  selection.mockResolvedValue(view());
  selectionDocuments.mockResolvedValue(page([doc('notes/a.md')]));
  decideSelection.mockResolvedValue(view());
  saveSelection.mockResolvedValue(view());
  selectionExcerpts.mockResolvedValue([]);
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
  it('keeps focus and reads the counts again after a decision, whether or not it was saved', async () => {
    const user = await open();
    const decide = async () => {
      await user.click(screen.getByRole('checkbox', { name: 'Select notes/a.md' }));
      const reads = [selection.mock.calls.length, selectionDocuments.mock.calls.length];
      await user.click(screen.getByRole('button', { name: 'Leave out' }));
      await waitFor(() => expect(selection.mock.calls.length).toBe(reads[0] + 1));
      expect(selectionDocuments.mock.calls.length).toBe(reads[1] + 1);
      await waitFor(() => expect(document.activeElement).toHaveAttribute('role', 'status'));
    };

    await decide();
    decideSelection.mockRejectedValueOnce(new Error('lost'));
    await decide();
    expect(props.onError).toHaveBeenCalledTimes(1);
  });

  it('leaves focus in a field the person moved to while a decision was being saved', async () => {
    const user = await open();
    let save = (_: SelectionView) => {};
    decideSelection.mockReturnValueOnce(new Promise<SelectionView>((resolve) => { save = resolve; }));
    await user.click(screen.getByRole('checkbox', { name: 'Select notes/a.md' }));
    await user.click(screen.getByRole('button', { name: 'Leave out' }));
    expect(screen.getByRole('textbox', { name: 'Reason (optional)' })).toBeDisabled();

    const filter = screen.getByRole('searchbox', { name: 'Filter by title or path' });
    await user.click(filter);
    save(view());
    await screen.findByText('Saved for 1 document.');
    await tick();
    expect(filter).toHaveFocus();
  });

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

    await user.type(screen.getByRole('searchbox', { name: 'Filter by title or path' }), 'notes');
    await waitFor(() => expect(asked()).toEqual({ method: 'person', text: 'notes', offset: 0, limit: 50 }));

    // A count shows that many documents, so it replaces the other filters.
    await user.click(screen.getByRole('button', { name: 'Left out 1' }));
    await waitFor(() => expect(asked()).toEqual({ verdict: 'exclude', offset: 0, limit: 50 }));
    expect(screen.getByRole('searchbox', { name: 'Filter by title or path' })).toHaveValue('');
    // The counts are the verdict filter, and one corpus leaves nothing to choose between.
    expect(screen.queryByRole('combobox', { name: 'Verdict' })).not.toBeInTheDocument();
    expect(screen.queryByRole('combobox', { name: 'From corpus' })).not.toBeInTheDocument();
  });

  it('keeps a filter that is in effect on screen, so that it can be cleared', async () => {
    const { counts } = view();
    selection.mockResolvedValue(view({ inputs: ['manuals', 'notes'], counts: { ...counts, needsPerson: 1 } }));
    const user = userEvent.setup();
    const { rerender } = render(<SelectionPanel {...props} />);
    await user.click(await screen.findByRole('button', { name: 'Needs a person 1' }));
    await user.click(screen.getByRole('combobox', { name: 'From corpus' }));
    await user.click(await screen.findByRole('option', { name: 'From notes' }));
    await waitFor(() => expect(asked()).toEqual({ verdict: 'needsPerson', input: 'notes', offset: 0, limit: 50 }));

    // A job ends, and the corpus it filters by and the last document needing a person are gone.
    selection.mockResolvedValue(view());
    rerender(<SelectionPanel {...props} run="j1" />);
    const chip = await screen.findByRole('button', { name: 'Needs a person 0' });
    expect(screen.getByRole('combobox', { name: 'From corpus' })).toHaveTextContent('From notes');

    await user.click(chip);
    await waitFor(() => expect(asked()).toEqual({ input: 'notes', offset: 0, limit: 50 }));
    expect(screen.queryByRole('button', { name: 'Needs a person 0' })).not.toBeInTheDocument();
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

  const rule = (dialog: HTMLElement, number: number) => within(dialog).getByRole('group', { name: `Rule ${number}` });

  /** Chooses from a rule's menu, then lets the menu finish closing, which is when it could take the focus back. */
  async function addTest(user: ReturnType<typeof userEvent.setup>, group: HTMLElement, name: string) {
    await user.click(within(group).getByRole('button', { name: /add a condition/ }));
    await user.click(await screen.findByRole('menuitem', { name }));
    await tick();
  }

  it('shows the tests each rule uses, and adds and removes others', async () => {
    const { user, dialog } = await edit();
    const first = rule(dialog, 1);

    // Each saved rule shows the one test it uses.
    expect(within(first).getByRole('textbox', { name: 'Path patterns' })).toHaveValue('notes/**');
    expect(within(first).getAllByRole('textbox')).toHaveLength(1);
    expect(within(rule(dialog, 2)).getByRole('textbox', { name: 'Words in the title' })).toHaveValue('draft');
    expect(within(rule(dialog, 2)).getAllByRole('textbox')).toHaveLength(1);

    const menu = within(first).getByRole('button', { name: 'Rule 1: add a condition' });
    await user.click(menu);
    expect((await screen.findAllByRole('menuitem')).map((item) => item.textContent))
      .toEqual([
        'From these corpora', 'Words in the title', 'Words not in the title', 'Words in the text', 'Words not in the text',
        'Text pattern',
      ]);
    await user.keyboard('{Escape}');
    await tick();
    expect(menu).toHaveFocus();
    expect(screen.getByRole('dialog')).toBeInTheDocument();

    await addTest(user, first, 'Words in the text');
    const words = within(first).getByRole('textbox', { name: 'Words in the text' });
    expect(words).toHaveFocus();
    // Every entry stays in view.
    await user.type(words, 'one{Enter}two{Enter}three');
    expect(words).toHaveAttribute('rows', '3');
    await user.clear(words);
    // A field emptied by hand stays where it is.
    await user.type(words, 'x');
    await user.clear(words);
    expect(words).toBeInTheDocument();

    menu.focus();
    await user.keyboard('{Enter}');
    await screen.findByRole('menuitem', { name: 'From these corpora' });
    await user.keyboard('{Enter}');
    await tick();
    expect(within(first).getByRole('button', { name: 'Rule 1: from these corpora: Any corpus' })).toHaveFocus();
    expect(within(first).getByRole('button', { name: 'Remove the corpora from rule 1' })).toBeInTheDocument();

    await addTest(user, first, 'Text pattern');
    expect(within(first).getByRole('textbox', { name: 'Text pattern' })).toHaveFocus();
    // The last unused test takes the menu away with it.
    await addTest(user, first, 'Words in the title');
    expect(within(first).getByRole('textbox', { name: 'Words in the title' })).toHaveFocus();
    await addTest(user, first, 'Words not in the title');
    await addTest(user, first, 'Words not in the text');
    expect(within(first).queryByRole('button', { name: 'Rule 1: add a condition' })).not.toBeInTheDocument();

    await user.click(within(first).getByRole('button', { name: 'Remove path patterns from rule 1' }));
    expect(within(first).queryByRole('textbox', { name: 'Path patterns' })).not.toBeInTheDocument();
    expect(within(first).getByRole('button', { name: 'Rule 1: add a condition' })).toHaveFocus();
    await addTest(user, first, 'Path patterns');
    expect(within(first).getByRole('textbox', { name: 'Path patterns' })).toHaveValue('');

    await user.click(within(dialog).getByRole('button', { name: 'Remove words in the title from rule 2' }));
    expect(within(rule(dialog, 2)).queryByRole('textbox')).not.toBeInTheDocument();
    expect(within(rule(dialog, 2)).getByText('This rule matches every document.')).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(saveSelection).toHaveBeenCalledWith('c9', expect.objectContaining({
      rules: [{ verdict: 'Include' }, { verdict: 'Exclude' }],
    }));
  });

  it('saves the rules in the order shown, without the tests left empty', async () => {
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Add rule' }));
    const added = rule(dialog, 3);
    // A new rule starts with the title test, which is left empty here.
    expect(within(added).getAllByRole('textbox')).toEqual([
      within(added).getByRole('textbox', { name: 'Words in the title' }),
    ]);
    await addTest(user, added, 'Words in the text');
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

  it('stays open while it saves, so that a refusal keeps what was typed', async () => {
    let refuse!: (e: Error) => void;
    saveSelection.mockReturnValue(new Promise((_, reject) => { refuse = reject; }));
    const user = await open();
    await user.click(screen.getByRole('button', { name: 'Edit corpora and rules' }));
    await user.click(await screen.findByRole('button', { name: 'Save' }));
    await user.keyboard('{Escape}');
    refuse(new Error('Rule 1 cannot be used'));

    expect(await screen.findByText(/Rule 1 cannot be used/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
  });

  it('previews the documents of each rule, and drops the lists when a rule changes', async () => {
    const found = (count: number, ...titles: string[]) =>
      ({ count, documents: titles.map((title) => ({ path: `${title}.pdf`, title })) });
    previewSelection.mockResolvedValue({
      documents: 200, rules: [{ count: 150, documents: [{ path: 'a/sql.pdf', title: 'SQL Performance' }] },
        found(1, 'Draft')], noRule: { count: 1, documents: [{ path: 'b.md', title: 'b.md' }] }, unread: 2, topic: null,
    });
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Preview' }));

    const first = (await within(dialog).findByText('Rule 1 (Include): 150 documents')).closest('details')!;
    expect(first.open).toBe(false);
    await user.click(within(first).getByText('Rule 1 (Include): 150 documents'));
    expect(first.open).toBe(true);
    expect(within(first).getByRole('list', { name: 'Documents for rule 1' })).toHaveTextContent('SQL Performance');
    expect(within(first).getByText('a/sql.pdf')).toBeInTheDocument();
    expect(within(first).getByText('The first 1 of 150.')).toBeInTheDocument();
    expect(within(dialog).getByText('Rule 2 (Leave out): 1 document')).toBeInTheDocument();
    // A path that is also the title is written once, and a whole list is not called the first of it.
    const none = within(dialog).getByText('No rule matches, so left out: 1 document').closest('details')!;
    expect(within(none).getAllByText('b.md')).toHaveLength(1);
    expect(within(none).queryByText(/The first/)).not.toBeInTheDocument();
    expect(within(dialog).getByText(
      'The text of 2 documents could not be read, so the rules could not decide on them.')).toBeInTheDocument();
    expect(within(dialog).queryByText(/the topic would order/)).not.toBeInTheDocument();
    expect(previewSelection).toHaveBeenCalledWith('c9', expect.objectContaining({ inputs: ['manuals'] }));
    expect(saveSelection).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Move rule 1 down' }));
    expect(within(dialog).queryByText(/No rule matches/)).not.toBeInTheDocument();
  });

  it('takes one preview at a time', async () => {
    let answer: (p: unknown) => void = () => {};
    previewSelection.mockReturnValue(new Promise((resolve) => { answer = resolve; }));
    const { user, dialog } = await edit();
    const button = within(dialog).getByRole('button', { name: 'Preview' });

    await user.click(button);
    await user.click(button);
    expect(previewSelection).toHaveBeenCalledOnce();
    expect(button).toHaveAttribute('aria-disabled', 'true');
    expect(button).toHaveFocus();
    answer({ documents: 0, rules: [], noRule: { count: 0, documents: [] }, unread: 0, topic: null });

    expect(await within(dialog).findByText('What the rules would do with 0 documents:')).toBeInTheDocument();
    expect(button).toHaveAttribute('aria-disabled', 'false');
    expect(within(dialog).queryByText(/could not be read/)).not.toBeInTheDocument();
  });

  it('shows what an unsaved topic would put first, what would decide each, and what it would suggest', async () => {
    // As the server sends it: a field with no value is left out.
    const match = (title: string, rule: number | null, personVerdict: string | null, suggested: boolean) =>
      ({ path: `${title}.md`, title, ...(rule === null ? {} : { rule }), ...(personVerdict ? { personVerdict } : {}), suggested });
    previewSelection.mockResolvedValue({
      documents: 6, rules: [{ count: 1, documents: [] }, { count: 0, documents: [] }],
      noRule: { count: 5, documents: [] }, unread: 0,
      topic: {
        available: true, notCompared: 2,
        closest: [match('Matched', 1, null, false), match('Missed', null, null, true),
          match('Refused', null, 'Exclude', false), match('Far', null, null, false)],
        suggested: { count: 1, documents: [{ path: 'Missed.md', title: 'Missed' }] },
      },
    });
    const { user, dialog } = await edit();
    const topic = within(dialog).getByRole('textbox', { name: 'Topic (optional)' });
    // The topic is asked for after the rules, and above the button that tries both.
    const after = (first: HTMLElement, second: HTMLElement) =>
      Boolean(first.compareDocumentPosition(second) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(after(within(dialog).getByRole('button', { name: 'Add rule' }), topic)).toBe(true);
    expect(after(topic, within(dialog).getByRole('button', { name: 'Preview' }))).toBe(true);
    await user.clear(topic);
    await user.type(topic, 'Databases');
    await user.click(within(dialog).getByRole('button', { name: 'Preview' }));

    const list = await within(dialog).findByRole('list', { name: 'Documents closest to the topic' });
    expect(within(list).getAllByRole('listitem').map((i) => i.textContent)).toEqual([
      'MatchedRule 1: IncludeMatched.md',
      'MissedNo rule matches: suggestedMissed.md',
      'RefusedLeft out by handRefused.md',
      'FarNo rule matchesFar.md',
    ]);
    expect(within(dialog).getByText('Each list is in order of closeness to the topic.')).toBeInTheDocument();
    expect(within(dialog).getByText('Suggested: close to the topic, with no matching rule: 1 document')).toBeInTheDocument();
    expect(within(dialog).getByText(/2 documents are not ranked against the\s+topic yet, so this order and the suggestions may change/)).toBeInTheDocument();
    expect(previewSelection).toHaveBeenCalledWith('c9', expect.objectContaining({ criteria: 'Databases' }));
    expect(saveSelection).not.toHaveBeenCalled();
  });

  it('says that the topic could not be previewed when the model does not answer', async () => {
    previewSelection.mockResolvedValue({
      documents: 1, rules: [], noRule: { count: 1, documents: [] }, unread: 0,
      topic: { available: false, notCompared: 0, closest: [], suggested: { count: 0, documents: [] } },
    });
    const { user, dialog } = await edit();

    await user.click(within(dialog).getByRole('button', { name: 'Preview' }));

    expect(await within(dialog).findByText('The topic could not be previewed, because the embedding model did not answer or could not be used. The server log says why.'))
      .toBeInTheDocument();
    expect(within(dialog).queryByRole('list', { name: 'Documents closest to the topic' })).not.toBeInTheDocument();
  });
});
