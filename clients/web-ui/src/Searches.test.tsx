import { act, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { useState } from 'react';
import { focusManager } from '@tanstack/react-query';
import { SearchesView, queryFor, score, whatWasAsked } from './Searches';
import { api, ApiError } from './api';
import type { SearchLogItem, SearchLogPage } from './api';
import { renderWithQuery } from './test/query';

/**
 * The searches screen: what a row says, what the notice says about what is kept, and that every filter
 * goes to the server. A filter applied to the rows already fetched cannot find the empty searches that
 * fell off the end of the page, which is what the log is for.
 */
const listSearches = vi.fn();

const listTokens = vi.fn().mockResolvedValue([{ name: 'laptop' }, { name: 'hook' }, { name: 'hook' }]);

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: { listSearches: (...a: unknown[]) => listSearches(...a), listTokens: () => listTokens() },
}));

// The screens read through the generated query options, which call the generated SDK, so the SDK is
// pointed at the same answers as the `api` mock above.
vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getApiSearches: async (o: { query: unknown }) => ({ data: await api.listSearches(o.query as never) }),
  getApiTokens: async () => ({ data: await api.listTokens() }),
}));

let seq = 0;

function item(over: Partial<SearchLogItem> = {}): SearchLogItem {
  seq += 1;
  return {
    id: seq,
    atUtc: '2026-11-20T09:00:00Z',
    keyName: 'agent',
    surface: 'Mcp',
    corpora: 'docs',
    mode: 'hybrid',
    query: 'how are keys stored',
    queryChars: 19,
    hits: 3,
    topScore: 0.8125,
    tookMs: 42,
    degraded: false,
    noted: false,
    filters: null,
    ...over,
  };
}

function page(items: SearchLogItem[], over: Partial<SearchLogPage> = {}): SearchLogPage {
  return {
    items,
    nextBefore: null,
    matching: items.length,
    oldestUtc: '2026-11-19T09:00:00Z',
    settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 0 },
    ...over,
  };
}

beforeEach(() => {
  listSearches.mockReset().mockResolvedValue({ items: [], nextBefore: null });
});

describe('what a row says', () => {
  it('shows the text that was kept', () => {
    expect(whatWasAsked({ query: 'alpha', queryChars: 5 })).toBe('alpha');
  });

  it('marks text that was cut', () => {
    expect(whatWasAsked({ query: 'alpha', queryChars: 600 })).toBe('alpha…');
  });

  it('says how long the query was when no text is kept', () => {
    expect(whatWasAsked({ query: null, queryChars: 1 })).toBe('Text not stored (1 character)');
    expect(whatWasAsked({ query: null, queryChars: 16 })).toBe('Text not stored (16 characters)');
  });

  it('shows a score to three places and nothing when there was no hit', () => {
    expect(score({ topScore: 0.8125 })).toBe('0.813');
    expect(score({ topScore: null })).toBe('');
  });
});

describe('the searches screen', () => {
  it('lists each search with its interface, its hits and its time taken', async () => {
    listSearches.mockResolvedValue(page([
      item({ keyName: 'hook', surface: 'Context', corpora: 'docs,books', query: 'what is a chunk set', hits: 0, topScore: null }),
      item({ keyName: 'agent', degraded: true, tookMs: 910 }),
    ]));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    const rows = within(await screen.findByRole('table')).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(2);
    expect(within(rows[0]).getByText('hook')).toBeInTheDocument();
    expect(within(rows[0]).getByText('Context API')).toBeInTheDocument();
    expect(within(rows[0]).getByText('none')).toBeInTheDocument();
    expect(within(rows[1]).getByText('MCP tool')).toBeInTheDocument();
    expect(within(rows[1]).getByText('910 ms')).toBeInTheDocument();
    expect(within(rows[1]).getByText('keyword only')).toBeInTheDocument();
  });

  it('keeps a table row with a cell for every column when a narrow screen lays it out as a block', async () => {
    listSearches.mockResolvedValue(page([item({ hits: 0, topScore: null })]));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    // jsdom applies no stylesheet, so this reads what the stylesheet acts on: the written roles, which stand in for the
    // ones a browser drops with the table layout, and the absence of a class that takes a cell out of the row.
    const table = await screen.findByRole('table');
    expect(table).toHaveAttribute('role', 'table');
    expect(table.querySelectorAll('thead:not([role]), tbody:not([role]), tr:not([role]), th:not([role]), td:not([role])')).toHaveLength(0);
    const cells = table.querySelectorAll('td');
    expect(cells).toHaveLength(table.querySelectorAll('th').length);
    for (const cell of cells) expect(cell).not.toHaveClass('max-lg:hidden');
  });

  it('flags a search that did not name its interface', async () => {
    listSearches.mockResolvedValue(page([item({ surface: 'Other' })]));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText('Unknown')).toBeInTheDocument();
  });

  it('says how long the text is kept and that backups hold it', async () => {
    listSearches.mockResolvedValue(page([item()]));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/Kept for 30 days/)).toBeInTheDocument();
    expect(screen.getByText(/is included in backups of the catalogue/)).toBeInTheDocument();
  });

  it('says when no text is stored', async () => {
    listSearches.mockResolvedValue(page([item({ query: null })], {
      settings: { enabled: true, storesQueryText: false, retentionDays: 7, dropped: 0 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/Query and filter text is not stored/)).toBeInTheDocument();
    expect(screen.getByText(/Kept for 7 days/)).toBeInTheDocument();
  });

  it('says so when the log is switched off', async () => {
    listSearches.mockResolvedValue(page([], {
      settings: { enabled: false, storesQueryText: true, retentionDays: 30, dropped: 0 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    const notice = (await screen.findByText(/DEXICON__SEARCHLOG__ENABLED/)).closest('[role="status"]') as HTMLElement;
    expect(notice).toHaveTextContent('The search log is switched off (DEXICON__SEARCHLOG__ENABLED), so new searches are not recorded.');
    expect(screen.getByText('No searches recorded')).toBeInTheDocument();
    expect(screen.getByText('The search log is switched off.')).toBeInTheDocument();
  });

  it('reports searches the log could not keep', async () => {
    listSearches.mockResolvedValue(page([item()], {
      settings: { enabled: true, storesQueryText: true, retentionDays: 30, dropped: 3 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/3 searches could not be recorded since the server started/)).toBeInTheDocument();
  });

  it('asks the server for the searches that found nothing, not the rows already here', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');

    await user.click(screen.getByRole('radio', { name: 'No results' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ noResults: true })));
  });

  it('sends a typed key and corpus filter when the form is submitted, not on each keystroke', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');
    listSearches.mockClear();

    await user.type(screen.getByLabelText('Key name'), 'hook');
    await user.type(screen.getByLabelText('Corpus name'), 'doc');
    expect(listSearches).not.toHaveBeenCalled();

    await user.click(screen.getByRole('button', { name: 'Filter' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ key: 'hook', corpus: 'doc' })));
  });

  it('continues from the id the last page ended on', async () => {
    listSearches.mockResolvedValueOnce(page([item({ id: 900 })], { nextBefore: 900, matching: 2 }));
    listSearches.mockResolvedValueOnce(page([item({ id: 12, query: 'an older one', queryChars: 12 })], { nextBefore: null, matching: 2 }));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Older searches' }));

    expect(await screen.findByText('an older one')).toBeInTheDocument();
    expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ before: 900 }));
    expect(screen.queryByRole('button', { name: 'Older searches' })).not.toBeInTheDocument();
  });

  it('hands a failed read to the error banner', async () => {
    const failure = new Error('refused');
    listSearches.mockRejectedValue(failure);
    const onError = vi.fn();

    renderWithQuery(<SearchesView onError={onError} />);

    await vi.waitFor(() => expect(onError).toHaveBeenCalledWith(failure));
  });
});

describe('what a request for a page carries', () => {
  it('carries only the filters that are set', () => {
    expect(queryFor('all', [], { key: '', corpus: '' })).toEqual({ limit: 50 });
    expect(queryFor('nothing', ['mcp'], { key: 'hook', corpus: 'docs' }))
      .toEqual({ limit: 50, noResults: true, surface: ['mcp'], key: 'hook', corpus: 'docs' });
  });

  it('carries every interface ticked', () => {
    expect(queryFor('all', ['mcp', 'context'], { key: '', corpus: '' })).toEqual({ limit: 50, surface: ['mcp', 'context'] });
  });
});

describe('the key and corpus filters', () => {
  it('suggest the names there are, and filter by the one chosen', async () => {
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} corpusNames={['docs', 'books']} />);

    await user.click(screen.getByLabelText('Key name'));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['hook', 'laptop']);
    await user.click(screen.getByRole('option', { name: 'hook' }));
    await user.type(screen.getByLabelText('Corpus name'), 'bo{ArrowDown}{Enter}');
    expect(screen.getByLabelText('Corpus name')).toHaveValue('books');
    await user.click(screen.getByRole('button', { name: 'Filter' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ key: 'hook', corpus: 'books' })));
  });
});

describe('choosing interfaces', () => {
  const control = () => screen.getByRole('button', { name: /^Interface:/ });

  it('asks for every interface ticked, in the order the menu lists them, and keeps the menu open', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByText('MCP tool');

    await user.click(control());
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'Context API' }));
    await user.click(screen.getByRole('menuitemcheckbox', { name: 'MCP tool' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ surface: ['mcp', 'context'] })));
    expect(control()).toHaveAccessibleName('Interface: 2 interfaces');
  });

  it('names one interface by its label, and asks for every interface again on Any interface', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByText('MCP tool');

    await user.click(control());
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'Web UI or REST API' }));
    expect(control()).toHaveAccessibleName('Interface: Web UI or REST API');

    await user.click(screen.getByRole('menuitemcheckbox', { name: 'Any interface' }));
    await vi.waitFor(() => expect(listSearches.mock.lastCall?.[0]).not.toHaveProperty('surface'));
    expect(control()).toHaveAccessibleName('Interface: Any interface');
  });
});

describe('the searches screen, branch by branch', () => {
  it('stops asking for the empty searches when All is chosen again', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');

    await user.click(screen.getByRole('radio', { name: 'No results' }));
    await user.click(screen.getByRole('radio', { name: 'All' }));

    await vi.waitFor(() => expect(listSearches.mock.lastCall?.[0]).not.toHaveProperty('noResults'));
  });

  it('trims the key and the corpus before it asks', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');

    await user.type(screen.getByLabelText('Key name'), '  hook  ');
    await user.type(screen.getByLabelText('Corpus name'), ' docs ');
    await user.click(screen.getByRole('button', { name: 'Filter' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ key: 'hook', corpus: 'docs' })));
  });

  it('says the log is kept indefinitely when retention is zero', async () => {
    listSearches.mockResolvedValue(page([item()], {
      settings: { enabled: true, storesQueryText: true, retentionDays: 0, dropped: 0 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/Kept indefinitely/)).toBeInTheDocument();
  });

  it('says no search matches when a filter leaves nothing, and not that nothing was recorded', async () => {
    listSearches.mockResolvedValueOnce(page([item()]));
    listSearches.mockResolvedValue(page([], { matching: 0 }));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');

    await user.click(screen.getByRole('radio', { name: 'No results' }));

    expect(await screen.findByText('No searches match')).toBeInTheDocument();
    expect(screen.queryByText('No searches recorded')).not.toBeInTheDocument();
  });

  it('counts the searches that match, not the rows on the page', async () => {
    listSearches.mockResolvedValue(page([item()], { matching: 7, nextBefore: 3 }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/7 searches recorded/)).toBeInTheDocument();
  });

  it('says how far back the log goes', async () => {
    listSearches.mockResolvedValue(page([item()], { oldestUtc: '2026-11-01T09:00:00Z' }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/The oldest was/)).toBeInTheDocument();
  });

  it('asks again when Refresh is pressed', async () => {
    listSearches.mockResolvedValue(page([item()]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');
    listSearches.mockClear();

    await user.click(screen.getByRole('button', { name: 'Refresh' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenCalledTimes(1));
  });

  it('keeps the rows it has when it loads older ones, and drops them when a filter changes', async () => {
    listSearches.mockResolvedValueOnce(page([item({ id: 900, query: 'the newest one', queryChars: 14 })], { nextBefore: 900, matching: 3 }));
    listSearches.mockResolvedValueOnce(page([item({ id: 12, query: 'an older one', queryChars: 12 })], { nextBefore: 12, matching: 3 }));
    listSearches.mockResolvedValueOnce(page([item({ id: 3, query: 'the oldest one', queryChars: 14 })], { matching: 3 }));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Older searches' }));
    expect(await screen.findByText('an older one')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Older searches' }));
    expect(await screen.findByText('the oldest one')).toBeInTheDocument();
    expect(screen.getByText('an older one')).toBeInTheDocument();
    expect(screen.getByText('the newest one')).toBeInTheDocument();

    listSearches.mockResolvedValue(page([item({ id: 950, query: 'a filtered one', queryChars: 14 })]));
    await user.click(screen.getByRole('radio', { name: 'No results' }));

    expect(await screen.findByText('a filtered one')).toBeInTheDocument();
    expect(screen.queryByText('an older one')).not.toBeInTheDocument();
    expect(screen.queryByText('the newest one')).not.toBeInTheDocument();
  });

  it('asks for older searches under the filters that are set', async () => {
    listSearches.mockResolvedValueOnce(page([item()]));
    listSearches.mockResolvedValueOnce(page([item({ id: 7 })], { nextBefore: 7, matching: 2 }));
    listSearches.mockResolvedValueOnce(page([item({ id: 3 })], { matching: 2 }));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);
    await screen.findByRole('table');

    await user.click(screen.getByRole('radio', { name: 'No results' }));
    await user.click(await screen.findByRole('button', { name: 'Older searches' }));

    await vi.waitFor(() => expect(listSearches).toHaveBeenLastCalledWith(expect.objectContaining({ noResults: true, before: 7 })));
  });

  it('drops older searches that arrive after the filters changed', async () => {
    let releaseOlder: (p: SearchLogPage) => void = () => {};
    listSearches.mockResolvedValueOnce(page([item({ id: 900 })], { nextBefore: 900, matching: 2 }));
    listSearches.mockReturnValueOnce(new Promise<SearchLogPage>((resolve) => { releaseOlder = resolve; }));
    listSearches.mockResolvedValue(page([item({ id: 950, query: 'under the new filter', queryChars: 20 })]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);

    await user.click(await screen.findByRole('button', { name: 'Older searches' }));
    await user.click(screen.getByRole('radio', { name: 'No results' }));
    expect(await screen.findByText('under the new filter')).toBeInTheDocument();
    await act(async () => { releaseOlder(page([item({ id: 12, query: 'under the old filter', queryChars: 19 })])); });

    expect(screen.queryByText('under the old filter')).not.toBeInTheDocument();
  });

  it('says indefinitely when retention is below zero too', async () => {
    listSearches.mockResolvedValue(page([item()], {
      settings: { enabled: true, storesQueryText: true, retentionDays: -1, dropped: 0 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText(/Kept indefinitely/)).toBeInTheDocument();
  });

  it('hands a failed load of older searches to the error banner', async () => {
    const failure = new Error('refused');
    listSearches.mockResolvedValueOnce(page([item()], { nextBefore: 5, matching: 2 }));
    listSearches.mockRejectedValueOnce(failure);
    const onError = vi.fn();
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={onError} />);

    await user.click(await screen.findByRole('button', { name: 'Older searches' }));

    await vi.waitFor(() => expect(onError).toHaveBeenCalledWith(failure));
  });

  it('shows the answer to the filter that was last chosen when an earlier answer arrives late', async () => {
    let releaseFirst: (p: SearchLogPage) => void = () => {};
    listSearches.mockReturnValueOnce(new Promise<SearchLogPage>((resolve) => { releaseFirst = resolve; }));
    listSearches.mockResolvedValue(page([item({ query: 'the filtered answer', queryChars: 19 })]));
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} />);

    await user.click(screen.getByRole('radio', { name: 'No results' }));
    expect(await screen.findByText('the filtered answer')).toBeInTheDocument();
    await act(async () => { releaseFirst(page([item({ query: 'the stale answer', queryChars: 16 })])); });

    expect(listSearches).toHaveBeenCalledTimes(2);
    expect(screen.queryByText('the stale answer')).not.toBeInTheDocument();
    expect(screen.getByText('the filtered answer')).toBeInTheDocument();
  });

  it('marks a search that did not name its interface as a defect, and one that did as ordinary', async () => {
    listSearches.mockResolvedValue(page([item({ surface: 'Other' }), item({ surface: 'Mcp' })]));

    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect((await screen.findByText('Unknown')).className).toMatch(/warn/);
    expect(screen.getByText('MCP tool').className).not.toMatch(/warn/);
  });
});

describe('the count line under a filter', () => {
  it.each([[1, '1 search matches'], [2, '2 searches match']])('says %i of them as "%s"', async (n, said) => {
    listSearches.mockResolvedValue(page(Array.from({ length: n }, (_, i) => item({ id: i + 1 })), { matching: n }));

    renderWithQuery(<SearchesView onError={vi.fn()} />);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('radio', { name: 'No results' }));

    expect(await screen.findByText(new RegExp(`^${said}`))).toBeInTheDocument();
  });
});

describe('searching again from a row', () => {
  it('offers the action on a row whose whole text was kept, and hands the row over', async () => {
    const row = item({ query: 'how are keys stored', queryChars: 19 });
    listSearches.mockResolvedValue(page([row]));
    const onSearchAgain = vi.fn();
    const user = userEvent.setup();
    renderWithQuery(<SearchesView onError={vi.fn()} onSearchAgain={onSearchAgain} />);

    await user.click(await screen.findByRole('button', { name: 'Search again: how are keys stored' }));

    expect(onSearchAgain).toHaveBeenCalledWith(row);
  });

  it('names the action with at most 80 characters of a long query', async () => {
    const query = 'x'.repeat(200);
    listSearches.mockResolvedValue(page([item({ query, queryChars: 200 })]));
    renderWithQuery(<SearchesView onError={vi.fn()} onSearchAgain={vi.fn()} />);

    expect(await screen.findByRole('button', { name: `Search again: ${'x'.repeat(80)}…` })).toBeInTheDocument();
  });

  it('offers nothing on a row with no stored text', async () => {
    listSearches.mockResolvedValue(page([item({ query: null })], {
      settings: { enabled: true, storesQueryText: false, retentionDays: 7, dropped: 0 },
    }));

    renderWithQuery(<SearchesView onError={vi.fn()} onSearchAgain={vi.fn()} />);

    await screen.findByRole('table');
    expect(screen.queryByRole('button', { name: /Search again/ })).not.toBeInTheDocument();
  });

  it('offers nothing on a row whose text was cut', async () => {
    listSearches.mockResolvedValue(page([item({ query: 'alpha', queryChars: 600 })]));

    renderWithQuery(<SearchesView onError={vi.fn()} onSearchAgain={vi.fn()} />);

    await screen.findByRole('table');
    expect(screen.queryByRole('button', { name: /Search again/ })).not.toBeInTheDocument();
  });
});

describe('the pages a visit loaded', () => {
  function Reopened() {
    const [open, setOpen] = useState(true);
    return (
      <>
        <button type="button" onClick={() => setOpen((o) => !o)}>leave or return</button>
        {open && <SearchesView onError={() => {}} />}
      </>
    );
  }

  it('are dropped on leaving, so that coming back starts from the newest page', async () => {
    listSearches.mockResolvedValueOnce(page([item({ id: 900 })], { nextBefore: 900, matching: 2 }));
    listSearches.mockResolvedValueOnce(page([item({ id: 12, query: 'an older one', queryChars: 12 })], { matching: 2 }));
    listSearches.mockReturnValue(new Promise(() => {}));
    const user = userEvent.setup();
    renderWithQuery(<Reopened />);
    await user.click(await screen.findByRole('button', { name: 'Older searches' }));
    expect(await screen.findByText('an older one')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'leave or return' }));
    await act(() => new Promise<void>((r) => setTimeout(r, 5)));
    await user.click(screen.getByRole('button', { name: 'leave or return' }));

    expect(screen.getByText('Loading…')).toBeInTheDocument();
    expect(screen.queryByText('an older one')).not.toBeInTheDocument();
  });

  it('are not read again when the tab is returned to', async () => {
    listSearches.mockResolvedValue(page([item()]));
    renderWithQuery(<SearchesView onError={() => {}} />);
    await screen.findByText(/1 search recorded/);
    const reads = listSearches.mock.calls.length;

    await act(async () => { focusManager.setFocused(false); focusManager.setFocused(true); });

    expect(listSearches).toHaveBeenCalledTimes(reads);
    focusManager.setFocused(undefined);
  });
});

describe('a search log that could not be read', () => {
  it('stops loading and offers another try', async () => {
    const user = userEvent.setup();
    listSearches.mockRejectedValueOnce(new ApiError(400, 'Bad request'));
    renderWithQuery(<SearchesView onError={vi.fn()} />);

    expect(await screen.findByText('The searches could not be loaded')).toBeInTheDocument();
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument();

    listSearches.mockResolvedValue(page([item()]));
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('table')).toBeInTheDocument();
  });
});
