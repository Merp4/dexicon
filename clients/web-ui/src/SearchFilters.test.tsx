import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import type { Corpus, SearchResult } from './api';
import { pickScope, scopeControl } from './test/scope';

/**
 * The search form's filters. Each is a parameter the API already takes, and each is sent only when the person set it,
 * so a request with none of them is the request the screen made before they were on it.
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
  { id: 'c1', name: 'docs', chunkSets: [{ name: 'default', isDefault: true }] },
  { id: 'c2', name: 'api-repo', chunkSets: [{ name: 'default', isDefault: true }, { name: 'fine', isDefault: false }] },
  { id: 'c3', name: 'notes', chunkSets: [{ name: 'default', isDefault: true }] },
] as unknown as Corpus[];

const answer = {
  query: 'chunk sets',
  mode: 'Hybrid',
  degraded: false,
  degradedReason: null,
  scope: [{ id: 'c1', name: 'docs', state: 'Ready' }],
  hits: [],
  tookMs: 5,
  note: null,
} as unknown as SearchResult;

type User = ReturnType<typeof userEvent.setup>;

function open() {
  const user = userEvent.setup();
  render(<SearchView corpora={corpora} onError={vi.fn()} />);
  return user;
}

async function showFilters(user: User) {
  await user.click(screen.getByRole('button', { name: /^Filters/ }));
}

async function ask(user: User, text = 'chunk sets') {
  const box = screen.getByPlaceholderText(/Ask a question/);
  if (text) await user.type(box, text);
  await user.click(screen.getByRole('button', { name: 'Search' }));
  await waitFor(() => expect(search).toHaveBeenCalled());
  return search.mock.calls[search.mock.calls.length - 1][0] as Record<string, unknown>;
}

beforeEach(() => {
  vi.clearAllMocks();
  search.mockResolvedValue(answer);
});

describe('the filters disclosure', () => {
  it('is collapsed until opened', async () => {
    const user = open();

    const toggle = screen.getByRole('button', { name: /^Filters/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByLabelText('Path prefix')).not.toBeInTheDocument();

    await user.click(toggle);

    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByLabelText('Path prefix')).toBeInTheDocument();
  });

  it('counts the filters that are set while it is collapsed', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Path prefix'), 'src/Auth');
    await user.type(screen.getByLabelText('Language'), 'csharp');
    await showFilters(user);

    expect(screen.getByRole('button', { name: 'Filters 2 active' })).toHaveAttribute('aria-expanded', 'false');
  });

  it('shows no count while nothing is set', () => {
    open();

    expect(screen.getByRole('button', { name: 'Filters' })).toBeInTheDocument();
  });

  it('does not count a field that holds only spaces', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Symbol'), '   ');
    await showFilters(user);

    expect(screen.getByRole('button', { name: 'Filters' })).toBeInTheDocument();
  });
});

describe('sending a filter', () => {
  it('sends only the query, the mode and the limit when no filter is set', async () => {
    const user = open();

    const sent = await ask(user);

    expect(Object.keys(sent).sort()).toEqual(['limit', 'mode', 'query']);
  });

  it.each([
    ['Path prefix', 'pathPrefix', 'src/Auth'],
    ['Source', 'source', 'manuals/AI'],
    ['Language', 'language', 'csharp'],
    ['Symbol', 'symbol', 'RefreshAsync'],
    ['Exact phrase', 'phrase', 'chunk set id'],
  ])('sends %s as %s', async (label, name, value) => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText(label), value);

    const sent = await ask(user);

    expect(sent[name]).toBe(value);
  });

  it('trims a value, and sends nothing for one of spaces', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Path prefix'), '  src/Auth ');
    await user.type(screen.getByLabelText('Language'), '   ');

    const sent = await ask(user);

    expect(sent.pathPrefix).toBe('src/Auth');
    expect('language' in sent).toBe(false);
  });

  it('sends characters per hit only when a number is entered', async () => {
    // An empty number field reads as 0 to Number(), and 0 asks for whole chunks.
    const user = open();
    await showFilters(user);

    expect('maxCharsPerHit' in await ask(user)).toBe(false);

    await user.type(screen.getByLabelText('Characters per hit'), '800');
    expect((await ask(user, '')).maxCharsPerHit).toBe(800);
  });

  it('sends 0 characters per hit when 0 is entered, which asks for whole chunks', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Characters per hit'), '0');

    expect((await ask(user)).maxCharsPerHit).toBe(0);
  });

  it('sends distinctTitles false when one hit per title is switched off, and nothing once it is back on', async () => {
    const user = open();
    await showFilters(user);
    const box = screen.getByRole('checkbox', { name: 'One hit per title' });
    expect(box).toBeChecked();

    await user.click(box);
    expect((await ask(user)).distinctTitles).toBe(false);

    await user.click(box);
    search.mockClear();
    expect('distinctTitles' in await ask(user, '')).toBe(false);
    expect(screen.getByRole('button', { name: 'Filters' })).toBeInTheDocument();
  });
});

describe('an exact phrase', () => {
  it('can be searched without a query', async () => {
    // The server takes a phrase alone and searches for it.
    const user = open();
    await showFilters(user);
    expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled();

    await user.type(screen.getByLabelText('Exact phrase'), 'chunk set id');
    expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();

    const sent = await ask(user, '');

    expect(sent.query).toBe('');
    expect(sent.phrase).toBe('chunk set id');
  });
});

describe('choosing several corpora', () => {
  it('sends every corpus ticked, in the order the corpora are listed', async () => {
    const user = open();
    await pickScope(user, 'notes', 'docs');

    expect((await ask(user)).corpus).toEqual(['docs', 'notes']);
  });

  it('keeps the dropdown open while items are ticked', async () => {
    const user = open();
    await user.click(scopeControl());
    await user.click(await screen.findByRole('menuitemcheckbox', { name: 'notes' }));

    expect(screen.getByRole('menuitemcheckbox', { name: 'notes' })).toHaveAttribute('aria-checked', 'true');
    expect(screen.getByRole('menuitemcheckbox', { name: 'docs' })).toHaveAttribute('aria-checked', 'false');
    expect(screen.getByRole('menuitemcheckbox', { name: 'All corpora' })).toHaveAttribute('aria-checked', 'false');
  });

  it('names the choice on the dropdown, and in its accessible name', async () => {
    const user = open();
    expect(scopeControl()).toHaveAccessibleName('Corpus scope: All corpora');

    await pickScope(user, 'notes');
    expect(scopeControl()).toHaveTextContent('notes');
    expect(scopeControl()).toHaveAccessibleName('Corpus scope: notes');

    await pickScope(user, 'docs');
    expect(scopeControl()).toHaveTextContent('2 corpora');
    expect(scopeControl()).toHaveAccessibleName('Corpus scope: 2 corpora');
  });

  it('removes a corpus whose tick is cleared', async () => {
    const user = open();
    await pickScope(user, 'notes', 'docs', 'notes');

    expect((await ask(user)).corpus).toEqual(['docs']);
  });

  it('clears every tick when All corpora is chosen, and then sends no scope', async () => {
    const user = open();
    await pickScope(user, 'notes', 'docs', 'All corpora');

    expect(scopeControl()).toHaveTextContent('All corpora');
    expect('corpus' in (await ask(user))).toBe(false);
  });

  it('offers a chunk set other than the default as corpus:set', async () => {
    const user = open();
    await pickScope(user, 'api-repo:fine');

    expect((await ask(user)).corpus).toEqual(['api-repo:fine']);
    expect(scopeControl()).toHaveTextContent('api-repo:fine');
  });

  it('does not offer a set for a corpus that has only the default', async () => {
    const user = open();
    await user.click(scopeControl());

    expect(await screen.findAllByRole('menuitemcheckbox')).toHaveLength(5);
    expect(screen.queryByRole('menuitemcheckbox', { name: 'docs:default' })).not.toBeInTheDocument();
  });

  it('does not count the scope as a filter', async () => {
    const user = open();
    await pickScope(user, 'notes', 'docs');

    expect(screen.queryByRole('button', { name: /active/ })).not.toBeInTheDocument();
  });

  it('has no corpus tick boxes under Filters', async () => {
    const user = open();
    await showFilters(user);

    expect(screen.queryByRole('group', { name: 'Corpora to search' })).not.toBeInTheDocument();
  });
});

describe('characters per hit that the server would read as something else', () => {
  it.each(['-5', '0.9', '-0.5', '100001'])('shows a message for %s and does not search', async (text) => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'chunk sets');
    await user.type(screen.getByLabelText('Characters per hit'), text);

    expect(screen.getByLabelText('Characters per hit')).toBeInvalid();
    expect(screen.getByRole('alert')).toHaveTextContent('Use a whole number from 0 to 100,000');
    expect(screen.getByRole('button', { name: 'Search' })).toBeDisabled();
    await user.type(screen.getByPlaceholderText(/Ask a question/), '{Enter}');
    expect(search).not.toHaveBeenCalled();
  });

  it('searches again once the entry is cleared', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Characters per hit'), '-5');
    await user.clear(screen.getByLabelText('Characters per hit'));

    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect('maxCharsPerHit' in await ask(user)).toBe(false);
  });

  it('shows the message beside a closed panel, because the field is hidden and Search is disabled', async () => {
    const user = open();
    await showFilters(user);
    await user.type(screen.getByLabelText('Characters per hit'), '-5');
    await showFilters(user);

    expect(screen.getByRole('alert')).toHaveTextContent('Characters per hit: Use a whole number from 0 to 100,000');
  });
});
