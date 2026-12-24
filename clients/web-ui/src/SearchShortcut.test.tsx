import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { SearchView } from './App';
import type { Corpus } from './api';

/** The "/" key moves focus to the query box, and only when the person is not typing or in a dialog. */
vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: { search: vi.fn(), fileText: vi.fn() },
}));

const corpora = [{ id: 'c1', name: 'docs' }] as Corpus[];

function open(extra?: React.ReactNode) {
  render(<><SearchView corpora={corpora} onError={vi.fn()} />{extra}</>);
  return { user: userEvent.setup(), box: screen.getByPlaceholderText(/Ask a question/) };
}

describe('the slash shortcut', () => {
  it('focuses the query box from the page', async () => {
    const { user, box } = open(<button>elsewhere</button>);
    screen.getByRole('button', { name: 'elsewhere' }).focus();

    await user.keyboard('/');

    expect(box).toHaveFocus();
    expect(box).toHaveValue('');
  });

  it('leaves a slash typed in a text field alone', async () => {
    const { user } = open();
    await user.click(screen.getByRole('button', { name: /^Filters/ }));
    const path = screen.getByLabelText('Path prefix');

    await user.type(path, 'src/Auth');

    expect(path).toHaveValue('src/Auth');
    expect(path).toHaveFocus();
  });

  it('leaves a slash typed in a textarea alone', async () => {
    const { user, box } = open(<textarea aria-label="notes" />);
    const notes = screen.getByLabelText('notes');

    await user.type(notes, 'a/b');

    expect(notes).toHaveValue('a/b');
    expect(box).not.toHaveFocus();
  });

  it('does not take focus from a select', async () => {
    const { user, box } = open(<select aria-label="pick"><option>a</option></select>);
    screen.getByLabelText('pick').focus();

    await user.keyboard('/');

    expect(box).not.toHaveFocus();
  });

  it('does not take focus from editable content', async () => {
    const { user, box } = open(<div contentEditable suppressContentEditableWarning tabIndex={0} aria-label="rich">x</div>);
    screen.getByLabelText('rich').focus();

    await user.keyboard('/');

    expect(box).not.toHaveFocus();
  });

  it('does not take focus while a dialog is open', async () => {
    const { user, box } = open(<div role="dialog" aria-label="Open file"><button>Close</button></div>);
    screen.getByRole('button', { name: 'Close' }).focus();

    await user.keyboard('/');

    expect(box).not.toHaveFocus();
  });

  it('does not take focus while a list of choices is open', async () => {
    const { user, box } = open(<div role="listbox" aria-label="choices"><div role="option" tabIndex={0}>one</div></div>);
    screen.getByRole('option', { name: 'one' }).focus();

    await user.keyboard('/');

    expect(box).not.toHaveFocus();
  });

  it('leaves a shortcut with a modifier to the browser', async () => {
    const { user, box } = open(<button>elsewhere</button>);
    screen.getByRole('button', { name: 'elsewhere' }).focus();

    await user.keyboard('{Control>}/{/Control}');

    expect(box).not.toHaveFocus();
  });
});
