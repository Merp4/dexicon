import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import { useSearchStore } from './searchStore';
import type { Corpus, SearchResult } from './api';

/**
 * The search screen keeps what it holds while another screen is open. The shell owns the store and the screen draws from it,
 * so leaving the screen unmounts the drawing and not the state.
 */
const search = vi.fn();

vi.mock('./api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./api')>();
  return {
    ...actual,
    api: {
      search: (...a: unknown[]) => search(...a),
      fileText: vi.fn(),
    },
  };
});

const corpora = [
  { id: 'c1', name: 'docs' },
  { id: 'c2', name: 'notes' },
] as Corpus[];

function answer(query: string, path: string): SearchResult {
  return {
    query,
    mode: 'Hybrid',
    degraded: false,
    degradedReason: null,
    scope: [{ id: 'c1', name: 'docs', state: 'Ready' }],
    hits: [{
      corpusId: 'c1', corpusName: 'docs', filePath: path, startLine: 1, endLine: 2,
      content: `text of ${path}`, score: 0.5, location: `${path}:1-2`, symbols: [],
    }],
    tookMs: 3,
    note: null,
  } as unknown as SearchResult;
}

/** The shell's part: a store that outlives the screen, and a button that stands for going to another screen. */
function Shell({ list = corpora, listed = true }: { list?: Corpus[]; listed?: boolean }) {
  const store = useSearchStore();
  const [onSearch, setOnSearch] = useState(true);

  return (
    <>
      <button onClick={() => setOnSearch((v) => !v)}>{onSearch ? 'Leave' : 'Return'}</button>
      {onSearch && <SearchView corpora={list} corporaListed={listed} onError={vi.fn()} store={store} />}
    </>
  );
}

beforeEach(() => {
  vi.clearAllMocks();
  search.mockResolvedValue(answer('chunk sets', 'a.md'));
});

describe('leaving the search screen and coming back', () => {
  it('shows the last query and its results without searching again', async () => {
    const user = userEvent.setup();
    render(<Shell />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    expect(await screen.findByText('a.md:1-2')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Leave' }));
    expect(screen.queryByPlaceholderText(/Ask a question/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Return' }));

    expect(screen.getByPlaceholderText(/Ask a question/)).toHaveValue('chunk sets');
    expect(screen.getByText('a.md:1-2')).toBeInTheDocument();
    expect(search).toHaveBeenCalledTimes(1);
  });

  it('keeps the mode, the scope and the filters', async () => {
    const user = userEvent.setup();
    render(<Shell />);
    await user.click(screen.getByRole('radio', { name: 'keyword' }));
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.type(screen.getByLabelText('Path prefix'), 'src/Auth');
    await user.click(screen.getByRole('checkbox', { name: 'notes' }));

    await user.click(screen.getByRole('button', { name: 'Leave' }));
    await user.click(screen.getByRole('button', { name: 'Return' }));

    expect(screen.getByRole('radio', { name: 'keyword' })).toBeChecked();
    expect(screen.getByRole('combobox', { name: 'Corpus scope' })).toHaveTextContent('notes');
    expect(screen.getByRole('button', { name: 'Filters 1 active' })).toBeInTheDocument();
    expect(screen.getByLabelText('Path prefix')).toHaveValue('src/Auth');
  });

  it('keeps the answer of a search that finished while another screen was open', async () => {
    let finish: (r: SearchResult) => void = () => {};
    search.mockReturnValue(new Promise<SearchResult>((resolve) => { finish = resolve; }));
    const user = userEvent.setup();
    render(<Shell />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await user.click(screen.getByRole('button', { name: 'Leave' }));

    finish(answer('chunk sets', 'late.md'));
    await user.click(screen.getByRole('button', { name: 'Return' }));

    expect(await screen.findByText('late.md:1-2')).toBeInTheDocument();
  });

  it('drops a kept corpus that has since been deleted, rather than sending a name the server refuses', async () => {
    const user = userEvent.setup();
    const view = render(<Shell />);
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.click(screen.getByRole('checkbox', { name: 'notes' }));

    view.rerender(<Shell list={[corpora[0]]} />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets');
    await user.click(screen.getByRole('button', { name: 'Search' }));

    await waitFor(() => expect(search).toHaveBeenCalled());
    expect('corpus' in search.mock.calls[0][0]).toBe(false);
    expect(screen.getByRole('combobox', { name: 'Corpus scope' })).toHaveTextContent('All corpora');
  });

  it('says which kept corpus was dropped, and that the search then covers every corpus', async () => {
    const user = userEvent.setup();
    const view = render(<Shell />);
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.click(screen.getByRole('checkbox', { name: 'notes' }));

    view.rerender(<Shell list={[corpora[0]]} />);

    expect(screen.getByRole('status')).toHaveTextContent(
      'notes is no longer in the corpus list and was left out of the scope. The search covers every corpus.',
    );
  });

  it('keeps the scope while the corpus list has not loaded, because an empty list then means unknown', async () => {
    const user = userEvent.setup();
    const view = render(<Shell />);
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.click(screen.getByRole('checkbox', { name: 'notes' }));

    view.rerender(<Shell list={[]} listed={false} />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets');
    await user.click(screen.getByRole('button', { name: 'Search' }));

    await waitFor(() => expect(search).toHaveBeenCalled());
    expect(search.mock.calls[0][0].corpus).toEqual(['notes']);
    expect(screen.queryByRole('status')).not.toBeInTheDocument();
  });
});

describe('two searches in flight', () => {
  it('shows the answer of the later one even when the earlier one arrives last', async () => {
    const answers: ((r: SearchResult) => void)[] = [];
    search.mockImplementation(() => new Promise<SearchResult>((resolve) => { answers.push(resolve); }));
    const user = userEvent.setup();
    render(<Shell />);
    const box = screen.getByPlaceholderText(/Ask a question/);

    // Enter submits whether or not a search is running, so a second can start before the first answers.
    await user.type(box, 'first{Enter}');
    await user.clear(box);
    await user.type(box, 'second{Enter}');
    await waitFor(() => expect(answers).toHaveLength(2));

    answers[1](answer('second', 'second.md'));
    expect(await screen.findByText('second.md:1-2')).toBeInTheDocument();
    answers[0](answer('first', 'first.md'));

    await waitFor(() => expect(screen.queryByText('first.md:1-2')).not.toBeInTheDocument());
    expect(screen.getByText('second.md:1-2')).toBeInTheDocument();
  });
});

describe('a search in flight when the screen is left', () => {
  it('shows the wait again on return, until the answer lands', async () => {
    let answerIt: (r: SearchResult) => void = () => undefined;
    search.mockImplementation(() => new Promise<SearchResult>((resolve) => { answerIt = resolve; }));
    const user = userEvent.setup();
    render(<Shell />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets{Enter}');
    await waitFor(() => expect(search).toHaveBeenCalled());

    await user.click(screen.getByRole('button', { name: 'Leave' }));
    await user.click(screen.getByRole('button', { name: 'Return' }));

    expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled();
    expect(document.querySelector('.animate-pulse')).not.toBeNull();

    answerIt(answer('chunk sets', 'late.md'));
    expect(await screen.findByText('late.md:1-2')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();
  });

  it('does not leave an old answer to land under a form that was not searched', async () => {
    const answers: ((r: SearchResult) => void)[] = [];
    search.mockImplementation(() => new Promise<SearchResult>((resolve) => { answers.push(resolve); }));
    const user = userEvent.setup();
    render(<Shell />);
    const box = screen.getByPlaceholderText(/Ask a question/);
    await user.type(box, 'first{Enter}');
    await waitFor(() => expect(answers).toHaveLength(1));

    // Enter on a form that cannot be searched starts nothing, and the earlier answer is no longer wanted.
    await user.clear(box);
    await user.type(box, '{Enter}');
    answers[0](answer('first', 'first.md'));

    await waitFor(() => expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled());
    expect(screen.queryByText('first.md:1-2')).not.toBeInTheDocument();
  });
});
