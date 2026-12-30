import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import { setToken } from './api';

/** A screen that cannot be drawn, inside the signed-in app. */
const broken = vi.fn(() => true);

vi.mock('./Appearance', () => ({
  Appearance: () => {
    if (broken()) throw new Error('a made-up failure');
    return <p>appearance drawn</p>;
  },
}));

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  subscribeToProgress: () => () => {},
}));

beforeEach(() => {
  vi.spyOn(console, 'error').mockImplementation(() => {});
  // Every read is left waiting: only the shell and the screen under test are of interest.
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})));
  broken.mockReturnValue(true);
  setToken('dexs_test');
  window.location.hash = '#/settings';
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  setToken(null);
  window.location.hash = '';
});

describe('a screen that cannot be drawn', () => {
  it('keeps the top bar, and another screen recovers', async () => {
    const user = userEvent.setup();
    render(<App />);

    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not be shown.');

    // Access, because it is drawn without waiting for the corpora. A screen that waits shows "Loading" in place
    // of the whole boundary, which would remove the message without the boundary resetting.
    await user.click(screen.getByRole('link', { name: 'Access' }));

    expect(await screen.findByRole('heading', { name: 'Access' })).toBeInTheDocument();
    expect(screen.queryByText('This page could not be shown.')).not.toBeInTheDocument();
  });

  it('is drawn again when only the parameters in the address change', async () => {
    render(<App />);
    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not be shown.');

    broken.mockReturnValue(false);
    await act(async () => {
      window.location.hash = '#/settings?again=1';
      window.dispatchEvent(new PopStateEvent('popstate'));
    });

    expect(await screen.findByText('appearance drawn')).toBeInTheDocument();
  });
});
