import { act, render, screen } from '@testing-library/react';
import { HashRouter, useLocation, useNavigate, type NavigateFunction } from 'react-router';
import { beforeEach, describe, expect, it } from 'vitest';
import { parsePath, toPath } from './route';

let navigate: NavigateFunction;

function Named() {
  navigate = useNavigate();
  return <output>{parsePath(useLocation().pathname).corpus ?? ''}</output>;
}

/**
 * A corpus name is free text, and the router treats what it is given as a path, so `toPath` has to
 * survive it. The server refuses the two names a path would resolve, `.` and `..`.
 */
describe('a corpus name through the router', () => {
  beforeEach(() => {
    window.location.hash = '#/corpora';
  });

  it.each(['my books', 'a/b', 'q&a', 'héllo', '100% docs', 'a%2Fb', 'what?', 'x#y', 'trailing/', '...'])(
    'keeps %s on the way in and on reload',
    async (corpus) => {
      const first = render(<HashRouter><Named /></HashRouter>);
      await act(async () => { await navigate(toPath({ view: 'corpora', corpus })); });
      expect(screen.getByRole('status').textContent).toBe(corpus);
      first.unmount();

      render(<HashRouter><Named /></HashRouter>);
      expect(screen.getByRole('status').textContent).toBe(corpus);
    },
  );
});
