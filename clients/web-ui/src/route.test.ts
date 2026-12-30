import { describe, expect, it } from 'vitest';
import { parsePath, toPath, VIEWS } from './route';

/**
 * Reloading the page used to land on Search, whatever you were looking at, because the app
 * kept no view state in the URL. So did a bookmark, and the back button did nothing at all.
 *
 * The hash carries it. Not the path: every path but `/` and the static files on the
 * anonymous list needs a token, so a real path would 401 on the very reload this is meant to
 * fix, and widening the anonymous list would trade a security surface for a prettier URL.
 */
describe('the screen in the address', () => {
  it('round-trips every view', () => {
    for (const view of VIEWS) {
      expect(parsePath(toPath({ view }))).toEqual({ view });
    }
  });

  it('round-trips an open corpus', () => {
    const route = { view: 'corpora' as const, corpus: 'books' };
    expect(parsePath(toPath(route))).toEqual(route);
  });

  it('survives a corpus name that needs encoding', () => {
    // Names are free text. A slash would otherwise read as another path segment, and a
    // space would break the URL outright.
    for (const corpus of ['my books', 'a/b', 'q&a', 'héllo', '100% docs']) {
      expect(parsePath(toPath({ view: 'corpora', corpus }))).toEqual({ view: 'corpora', corpus });
    }
  });

  it('lands somewhere useful rather than nowhere', () => {
    // Hand-edited, stale, or from an older version of the app. A blank screen would be the
    // worst of the available answers.
    for (const path of ['', '/', '/nonsense', '/search/extra', 'garbage']) {
      expect(parsePath(path).view).toBe('search');
    }
  });

  it('reads a percent sign that starts no escape as itself', () => {
    expect(parsePath('/corpora/100%')).toEqual({ view: 'corpora', corpus: '100%' });
  });

  it('ignores a corpus on a view that has no corpus', () => {
    // `/jobs/books` is not a screen. Keeping the name would leave state pointing at
    // something the view cannot show.
    expect(parsePath('/jobs/books')).toEqual({ view: 'jobs' });
  });

  it('reads a path with or without the leading slash', () => {
    expect(parsePath('/corpora')).toEqual({ view: 'corpora' });
    expect(parsePath('corpora')).toEqual({ view: 'corpora' });
  });

  it('writes no corpus segment when none is open', () => {
    // Otherwise the list and the detail page share a URL, and the back button cannot tell
    // them apart.
    expect(toPath({ view: 'corpora' })).toBe('/corpora');
    expect(toPath({ view: 'corpora', corpus: 'books' })).toBe('/corpora/books');
  });
});
