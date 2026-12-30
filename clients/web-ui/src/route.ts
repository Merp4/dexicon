/**
 * The addresses of the screens, which react-router reads from the URL's fragment (`HashRouter`).
 *
 * In the hash, not the path. The app is served by the same origin that serves the API, and
 * every path but `/` and the static files on the anonymous list needs a token: a real path
 * would 401 on reload, which is the failure this exists to fix. Widening the anonymous list
 * to cover the SPA's routes would trade a security surface for a prettier URL, and the
 * browser never asks the server for a fragment.
 *
 * Reload, bookmark, and the back button all work from this.
 */

export const VIEWS = [
  'search', 'corpora', 'documents', 'jobs', 'searches', 'approvals', 'models', 'access', 'settings', 'dependencies',
] as const;

export type View = (typeof VIEWS)[number];

export interface Route {
  view: View;
  /** The corpus whose detail page is open. Only meaningful on `corpora`. */
  corpus?: string;
}

const DEFAULT: Route = { view: 'search' };

/** A `%` typed by hand that starts no escape makes decodeURIComponent throw. The segment is then read as it stands. */
function decode(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

/**
 * Read the router's path. Anything unrecognised is the default screen rather than an error:
 * a hand-edited or stale URL should land somewhere useful, not on a blank page.
 */
export function parsePath(pathname: string): Route {
  const parts = pathname.split('/').filter(Boolean).map(decode);
  const [view, ...rest] = parts;

  if (!view || !(VIEWS as readonly string[]).includes(view)) return DEFAULT;

  // A corpus name can contain anything a name can, so the remainder is joined back rather
  // than assumed to be one segment.
  const corpus = rest.join('/');

  return view === 'corpora' && corpus ? { view: 'corpora', corpus } : { view: view as View };
}

/**
 * The path for a route. Encoded per segment, so a corpus with a slash or a space in its
 * name survives the round trip.
 */
export function toPath(route: Route): string {
  const parts: string[] = [route.view];
  if (route.view === 'corpora' && route.corpus) parts.push(route.corpus);

  return `/${parts.map(segment).join('/')}`;
}

/** A name of `.` or `..` is escaped as well: the router would resolve it as a step in the path. */
function segment(part: string): string {
  return part === '.' || part === '..' ? part.replaceAll('.', '%2E') : encodeURIComponent(part);
}
