import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import type { Corpus, SearchResult } from './api';
import { languagesOf, sourceSuggestions } from './searchState';
import { matching } from './SuggestInput';
import { pickScope } from './test/scope';

/** The File type and Source filters suggest what the corpora in scope hold. */
const search = vi.fn();
const listLanguages = vi.fn();

vi.mock('./api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./api')>();
  return {
    ...actual,
    api: {
      search: (...a: unknown[]) => search(...a),
      listLanguages: (...a: unknown[]) => listLanguages(...a),
      fileText: vi.fn(),
    },
  };
});

const corpora = [
  { id: 'c1', name: 'docs', chunkSets: [], sources: [{ id: 's1', kind: 'workspace', rootPath: 'repos/app/docs' }, { id: 's0', kind: 'upload', rootPath: null }] },
  { id: 'c2', name: 'code', chunkSets: [], sources: [{ id: 's2', kind: 'workspace', rootPath: 'repos/app' }] },
  { id: 'c3', name: 'log', chunkSets: [], sources: [{ id: 's3', kind: 'githistory', rootPath: 'repos/app' }] },
] as unknown as Corpus[];

const answer = { query: 'q', mode: 'Hybrid', degraded: false, scope: [], hits: [], tookMs: 5 } as unknown as SearchResult;

const languageBox = () => screen.getByRole('combobox', { name: 'File type' });
const sourceBox = () => screen.getByRole('combobox', { name: 'Source' });
const options = () => within(screen.getByRole('listbox')).getAllByRole('option').map((o) => o.textContent);

async function open() {
  const user = userEvent.setup();
  render(<SearchView corpora={corpora} />);
  await user.type(screen.getByPlaceholderText(/Ask a question/), 'q');
  await user.click(screen.getByRole('button', { name: /^Filters/ }));
  await waitFor(() => expect(listLanguages).toHaveBeenCalled());
  return user;
}

async function sent(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: 'Search' }));
  await waitFor(() => expect(search).toHaveBeenCalled());
  return search.mock.calls[search.mock.calls.length - 1][0] as Record<string, unknown>;
}

beforeEach(() => {
  search.mockReset().mockResolvedValue(answer);
  listLanguages.mockReset().mockResolvedValue([
    { language: 'csharp', files: 1200 }, { language: 'markdown', files: 40 }, { language: 'css', files: 1 },
  ]);
});

describe('the File type filter', () => {
  it('lists the languages in scope with their file counts, and sends every one chosen', async () => {
    const user = await open();
    await user.click(languageBox());
    expect(options()).toEqual(['csharp (C#)1,200 files', 'markdown40 files', 'css1 file']);

    await user.click(screen.getByRole('option', { name: /csharp/ }));
    // Still open, for the next one.
    await user.click(screen.getByRole('option', { name: /markdown/ }));
    expect(screen.getByRole('option', { name: /csharp/ })).toHaveAttribute('aria-selected', 'true');

    expect(await sent(user)).toMatchObject({ language: 'csharp,markdown' });
  });

  it('finds a language by the way a person writes it, and Enter chooses it without searching', async () => {
    const user = await open();
    await user.type(languageBox(), 'c#');
    expect(options()).toEqual(['csharp (C#)1,200 files']);
    await user.keyboard('{Enter}');

    expect(search).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Remove csharp' })).toBeInTheDocument();
    expect(languageBox()).toHaveValue('');
  });

  it('finds documents by the name of their format', async () => {
    listLanguages.mockResolvedValue([{ language: 'markdown', files: 40 }, { language: 'text', files: 9 }]);
    const user = await open();
    await user.type(languageBox(), 'pdf');
    expect(options()).toEqual(['text (PDF, Word, PowerPoint, EPUB, transcripts, commits, other files)9 files']);
    await user.keyboard('{Enter}');
    expect(await sent(user)).toMatchObject({ language: 'text' });
  });

  it('takes a name off again', async () => {
    const user = await open();
    await user.type(languageBox(), 'css{Enter}');
    await user.click(screen.getByRole('button', { name: 'Remove css' }));
    expect(await sent(user)).not.toHaveProperty('language');
  });

  it('uses a language named in full, and says when it does not use the text', async () => {
    const user = await open();
    await user.type(languageBox(), 'c#');
    expect(await sent(user)).toHaveProperty('language', 'csharp');
    await user.click(screen.getByRole('button', { name: 'Remove csharp' }));
    await user.type(languageBox(), 'Markdown');
    expect(await sent(user)).toMatchObject({ language: 'markdown' });

    await user.type(languageBox(), 'cs');
    expect(await sent(user)).toHaveProperty('language', 'markdown');
    expect(screen.getByRole('alert')).toHaveTextContent('The search does not use the text in this box.');
    await user.type(languageBox(), 's');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('does not search on Enter with text that is no language, and says so', async () => {
    const user = await open();
    await user.type(languageBox(), 'zzz{Enter}');
    expect(search).not.toHaveBeenCalled();
    expect(screen.getByRole('alert')).toHaveTextContent('The search does not use the text in this box.');
  });

  it('does not take a chosen language off when its name is typed again', async () => {
    const user = await open();
    await user.type(languageBox(), 'css{Enter}');
    await user.type(languageBox(), 'css{Enter}');
    expect(screen.getByRole('button', { name: 'Remove css' })).toBeInTheDocument();
    expect(languageBox()).toHaveValue('');
    // With the box empty, Enter searches as it does in the other fields.
    await user.keyboard('{Enter}');
    await waitFor(() => expect(search).toHaveBeenCalled());
  });

  it('takes the language named, not one that only contains the name', async () => {
    listLanguages.mockResolvedValue([
      { language: 'javascript', files: 9 }, { language: 'java', files: 2 }, { language: 'scss', files: 5 }, { language: 'css', files: 1 },
    ]);
    const user = await open();
    await user.type(languageBox(), 'java{Enter}');
    await user.type(languageBox(), 'css{Enter}');
    // Chosen already: typing it again adds neither it nor scss.
    await user.type(languageBox(), 'css{Enter}');
    expect(await sent(user)).toHaveProperty('language', 'java,css');
  });

  it('does not swap a language that the scope does not hold for one that contains its name', async () => {
    listLanguages.mockResolvedValue([{ language: 'javascript', files: 9 }]);
    const user = await open();
    await user.type(languageBox(), 'java');
    expect(await sent(user)).not.toHaveProperty('language');
    expect(screen.getByRole('alert')).toBeInTheDocument();
  });

  it('sends nothing typed while the list is on its way, and chooses it when the list arrives', async () => {
    let arrive = (_: unknown) => {};
    listLanguages.mockReturnValue(new Promise((resolve) => { arrive = resolve; }));
    const user = await open();
    await user.type(languageBox(), 'c#');
    expect(await sent(user)).not.toHaveProperty('language');
    expect(screen.getByRole('alert')).toBeInTheDocument();

    arrive([{ language: 'csharp', files: 3 }]);
    expect(await screen.findByRole('button', { name: 'Remove csharp' })).toBeInTheDocument();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('takes a typed name when the scope holds no files, where there is no list to choose from', async () => {
    listLanguages.mockResolvedValue([]);
    const user = await open();
    await user.type(languageBox(), 'python');
    expect(await sent(user)).toMatchObject({ language: 'python' });
  });

  it('knows a chosen language that the scope no longer holds', async () => {
    const user = await open();
    await user.type(languageBox(), 'css{Enter}');
    listLanguages.mockResolvedValue([{ language: 'markdown', files: 2 }]);
    await pickScope(user, 'docs');
    await user.keyboard('{Escape}');
    await user.type(languageBox(), 'CSS');
    expect(await sent(user)).toMatchObject({ language: 'css' });
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('does not take text that a list refused when the next scope has no list', async () => {
    const user = await open();
    await user.type(languageBox(), 'pyth');
    await sent(user);
    expect(screen.getByRole('alert')).toBeInTheDocument();
    listLanguages.mockResolvedValue([]);
    await pickScope(user, 'docs');
    await user.keyboard('{Escape}');
    await waitFor(() => expect(listLanguages).toHaveBeenLastCalledWith(['docs']));
    expect(screen.queryByRole('button', { name: 'Remove pyth' })).toBeNull();
    expect(await sent(user)).not.toHaveProperty('language');
    expect(screen.getByRole('alert')).toBeInTheDocument();
  });

  it('knows a chosen language by its other name when the scope no longer holds it', async () => {
    const user = await open();
    await user.type(languageBox(), 'c#{Enter}');
    listLanguages.mockResolvedValue([]);
    await pickScope(user, 'docs');
    await user.keyboard('{Escape}');
    await user.type(languageBox(), 'C#');
    expect(await sent(user)).toMatchObject({ language: 'csharp' });
    expect(screen.queryByRole('button', { name: 'Remove C#' })).toBeNull();
  });

  it('puts the focus back in the box when a language is removed', async () => {
    const user = await open();
    await user.type(languageBox(), 'css{Enter}');
    await user.click(screen.getByRole('button', { name: 'Remove css' }));
    expect(languageBox()).toHaveFocus();
  });

  it('asks again when the scope changes', async () => {
    const user = await open();
    expect(listLanguages).toHaveBeenLastCalledWith([]);
    await pickScope(user, 'code');
    await waitFor(() => expect(listLanguages).toHaveBeenLastCalledWith(['code']));
  });

  it('takes a typed name when the list cannot be read', async () => {
    listLanguages.mockRejectedValue(new Error('offline'));
    const user = await open();
    await user.type(languageBox(), 'python');
    expect(screen.queryByRole('listbox')).toBeNull();
    expect(await sent(user)).toMatchObject({ language: 'python' });
  });

  it('closes on Escape and keeps what was chosen', async () => {
    const user = await open();
    await user.type(languageBox(), 'css{Enter}');
    expect(screen.getByRole('listbox')).toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('listbox')).toBeNull();
    expect(screen.getByRole('button', { name: 'Remove css' })).toBeInTheDocument();
  });
});

describe('the Source filter', () => {
  it('suggests the folders of the corpora in scope, and one is chosen with the arrow keys', async () => {
    const user = await open();
    await user.click(sourceBox());
    expect(options()).toEqual(['repos/appcode, log', 'repos/app/docsdocs']);
    await user.keyboard('{ArrowDown}{ArrowDown}{Enter}');
    expect(sourceBox()).toHaveValue('repos/app/docs');
    expect(screen.queryByRole('listbox')).toBeNull();
    expect(await sent(user)).toMatchObject({ source: 'repos/app/docs' });
  });

  it('keeps text that is not in the list, and Enter searches with it', async () => {
    const user = await open();
    await user.type(sourceBox(), 'repos{Enter}');
    await waitFor(() => expect(search).toHaveBeenCalled());
    expect(search.mock.calls[0][0]).toMatchObject({ source: 'repos' });
    // The list would cover the answer.
    expect(screen.queryByRole('listbox')).toBeNull();
  });

  it('lists every folder again when the filters are reopened with one chosen', async () => {
    const user = await open();
    await user.click(sourceBox());
    const all = options();
    expect(all.length).toBeGreaterThan(1);
    await user.click(screen.getByRole('option', { name: /repos\/app\/docs/ }));
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    expect(sourceBox()).toHaveValue('repos/app/docs');
    await user.click(sourceBox());
    expect(options()).toEqual(all);
  });

  it('narrows the list by typed text that is also a value', async () => {
    const user = await open();
    await user.type(sourceBox(), 'repos/app/docs');
    expect(options()).toEqual(['repos/app/docsdocs']);
  });

  it('suggests a source at the workspace root as a slash, and sends the slash', async () => {
    const atRoot = [{ id: 'c4', name: 'all', chunkSets: [], sources: [{ id: 's4', kind: 'workspace', rootPath: '' }] }] as unknown as Corpus[];
    const user = userEvent.setup();
    render(<SearchView corpora={[...corpora, ...atRoot]} />);
    await user.type(screen.getByPlaceholderText(/Ask a question/), 'q');
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    await user.click(sourceBox());
    expect(options()).toEqual(['/ (source at the workspace root)all', 'repos/appcode, log', 'repos/app/docsdocs']);
    await user.click(screen.getByRole('option', { name: /workspace root/ }));
    expect(sourceBox()).toHaveValue('/');
    expect(await sent(user)).toMatchObject({ source: '/' });
  });

  it('offers no folder for a curated corpus', () => {
    const curated = [{ id: 'c4', name: 'topic', sources: [{ id: 's4', kind: 'selection', rootPath: '' }] }] as unknown as Corpus[];
    expect(sourceSuggestions([], curated)).toEqual([]);
  });

  it('is limited to the scope, by corpus also for a named chunk set', () => {
    expect(sourceSuggestions(['docs:fine'], corpora)).toEqual([{ value: 'repos/app/docs', note: 'docs' }]);
  });
});

it('reads the names of a language filter once each', () => {
  expect(languagesOf(' csharp, ,css,csharp')).toEqual(['csharp', 'css']);
  expect(matching([{ value: 'css' }, { value: 'csharp', label: 'csharp (C#)' }], ' C# ')).toHaveLength(1);
});
