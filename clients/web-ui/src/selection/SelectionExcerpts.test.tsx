import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SelectionPanel } from './Selection';
import type { Excerpt, SelectionExcerpt } from '../api';
import { doc, page, panelProps, view } from './fixtures';

const selection = vi.fn();
const selectionDocuments = vi.fn();
const selectionExcerpts = vi.fn();
const decideSelection = vi.fn();
const fileText = vi.fn();

vi.mock('../api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api')>()),
  api: {
    selection: (...a: unknown[]) => selection(...a),
    selectionDocuments: (...a: unknown[]) => selectionDocuments(...a),
    selectionExcerpts: (...a: unknown[]) => selectionExcerpts(...a),
    decideSelection: (...a: unknown[]) => decideSelection(...a),
    fileText: (...a: unknown[]) => fileText(...a),
  },
}));

const props = panelProps();

const excerpt = (text: string, over: Partial<Excerpt> = {}): Excerpt =>
  ({ text, marks: [], fromStart: false, words: [], wordCount: 9800, ...over });

// As the server sends it: a document with no excerpt has no `excerpt` field.
const answer = (...entries: [string, Excerpt | null][]): SelectionExcerpt[] =>
  entries.map(([path, found]) => (found ? { path, excerpt: found } : { path }) as SelectionExcerpt);

const textRules = view({ rules: [{ verdict: 'Include', textContains: ['database'] }], byRule: [1] });

beforeEach(() => {
  vi.clearAllMocks();
  selection.mockResolvedValue(textRules);
  selectionDocuments.mockResolvedValue(page([doc('a.md')]));
  selectionExcerpts.mockResolvedValue(answer(['a.md', excerpt('The database grew.')]));
  decideSelection.mockResolvedValue(textRules);
});

async function open() {
  const user = userEvent.setup();
  const shown = render(<SelectionPanel {...props} />);
  await screen.findByRole('list', { name: 'Documents to choose from' });
  return { user, ...shown };
}

const rows = () => within(screen.getByRole('list', { name: 'Documents to choose from' })).getAllByRole('listitem');

describe('excerpts in the list of documents', () => {
  it('marks the words of the rules and says how often each appears', async () => {
    selectionDocuments.mockResolvedValue(page([doc('a.md'), doc('b.md'), doc('c.md'), doc('d.md')]));
    selectionExcerpts.mockResolvedValue(answer(
      ['a.md', excerpt('One database and an SQL database here.', {
        marks: [{ start: 4, length: 8 }, { start: 20, length: 3 }, { start: 24, length: 8 }],
        words: [{ word: 'database', count: 41 }, { word: 'sql', count: 1 }],
      })],
      ['b.md', null],
      ['c.md', excerpt('', { fromStart: true, wordCount: 0 })],
      ['d.md', excerpt('Opening words.', { fromStart: true, wordCount: 120 })],
    ));
    await open();

    expect(await screen.findByText('database 41 times, sql 1 time · about 9,800 words')).toBeInTheDocument();
    expect([...rows()[0].querySelectorAll('mark')].map((m) => m.textContent)).toEqual(['database', 'SQL', 'database']);
    expect(rows()[0]).toHaveTextContent('One database and an SQL database here.');
    expect(within(rows()[1]).getByText('The text could not be read.')).toBeInTheDocument();
    expect(within(rows()[2]).getByText('No text found in this file.')).toBeInTheDocument();
    expect(within(rows()[3]).getByText('The text has none of the words in the Include and Mark for review rules · about 120 words')).toBeInTheDocument();
    expect(selectionExcerpts).toHaveBeenCalledExactlyOnceWith('c9', ['a.md', 'b.md', 'c.md', 'd.md']);
  });

  it('gives only the length when no rule names words, and says once that a file is empty', async () => {
    selection.mockResolvedValue(view({
      rules: [{ verdict: 'Include', paths: ['notes/**'], textContains: [] }, { verdict: 'Exclude', titleContains: ['draft'] }],
    }));
    selectionDocuments.mockResolvedValue(page([doc('a.md'), doc('b.md', { indexStatus: 'Empty' })]));
    selectionExcerpts.mockResolvedValue(answer(
      ['a.md', excerpt('Opening words.', { fromStart: true })],
      ['b.md', excerpt('', { fromStart: true, wordCount: 0 })],
    ));
    await open();

    expect(await screen.findByText('About 9,800 words')).toBeInTheDocument();
    expect(screen.queryByText(/has none of the words/)).not.toBeInTheDocument();
    expect(screen.queryByText('No text found in this file.')).not.toBeInTheDocument();
    expect(within(rows()[1]).getByText('No text found in this file')).toBeInTheDocument();
  });

  it('ignores a late answer for a page that is no longer shown', async () => {
    let late: (a: SelectionExcerpt[]) => void = () => {};
    selectionExcerpts.mockImplementationOnce(() => new Promise((resolve) => { late = resolve; }));
    const { user } = await open();
    selectionDocuments.mockResolvedValue(page([doc('a.md'), doc('b.md')]));
    selectionExcerpts.mockResolvedValue(answer(['a.md', excerpt('Newer text.')]));

    await user.click(screen.getByRole('button', { name: 'Included 2' }));
    expect(await screen.findByText('Newer text.')).toBeInTheDocument();
    late(answer(['a.md', excerpt('Older text.')]));
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(screen.getByText('Newer text.')).toBeInTheDocument();
    expect(screen.queryByText('Older text.')).not.toBeInTheDocument();
  });

  it('asks again after a job, and not after a decision', async () => {
    const { user, rerender } = await open();
    await screen.findByText('grew', { exact: false });
    const pages = selectionDocuments.mock.calls.length;

    await user.click(screen.getByRole('checkbox', { name: 'Select a.md' }));
    await user.click(screen.getByRole('button', { name: 'Leave out' }));
    await waitFor(() => expect(selectionDocuments.mock.calls.length).toBeGreaterThan(pages));
    await screen.findByText('Saved for 1 document.');
    expect(selectionExcerpts).toHaveBeenCalledTimes(1);
    expect(screen.getByText('The database grew.')).toBeInTheDocument();

    rerender(<SelectionPanel {...props} run="j1" />);
    await waitFor(() => expect(selectionExcerpts).toHaveBeenCalledTimes(2));
  });

  it('keeps the list when the excerpts cannot be read', async () => {
    selectionExcerpts.mockRejectedValue(new Error('lost'));
    await open();

    await waitFor(() => expect(props.onError).toHaveBeenCalledTimes(1));
    expect(rows()).toHaveLength(1);
    expect(screen.queryByText('The text could not be read.')).not.toBeInTheDocument();
  });

  it('opens a document from where it is read, and returns to the button on close', async () => {
    fileText.mockResolvedValue({
      text: 'the whole file', nextOffset: null, startLine: 1, endLine: 1, totalLines: 1, truncated: false, chunkCount: 1,
    });
    const { user } = await open();
    const read = screen.getByRole('button', { name: 'Read a.md' });

    await user.click(read);
    expect(await within(await screen.findByRole('dialog')).findByText('the whole file')).toBeInTheDocument();
    expect(fileText).toHaveBeenCalledWith('manuals', 'original/a.md');

    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await waitFor(() => expect(read).toHaveFocus());
  });
});
