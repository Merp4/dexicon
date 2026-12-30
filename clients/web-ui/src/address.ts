import { useEffect, useRef } from 'react';
import { useLocation, useNavigate, useSearchParams } from 'react-router';
import type { Corpus } from './api';
import { CORPUS_STATES, type CorporaFilter } from './corporaList';
import { NO_LISTING, type FileListing, type Held, type OpenFile } from './held';
import type { SearchesFilter } from './Searches';
import { HISTORY_SECTIONS, linkNotice, searchFromParams, searchToParams } from './searchState';
import type { SearchStore } from './searchStore';

/**
 * What the address holds after the path: a search, the filters of a list, a tab, or a file open over the screen. The shell
 * reads it here and hands each screen what to show, so a reload, a bookmark or a link sent to someone shows the same thing.
 * The fragment is not sent to the server; it is kept in the browser's history.
 */

/** The names of the parameters for something open over a screen. */
export const OPEN_PARAMS = ['file', 'in', 'line', 'to', 'doc'];

function put(params: URLSearchParams, name: string, value: string | number | undefined) {
  if (value === undefined || value === '') params.delete(name);
  else params.set(name, String(value));
}

function putAll(params: URLSearchParams, name: string, values: string[]) {
  params.delete(name);
  for (const value of values) params.append(name, value);
}

/** A change to filters or a tab. It replaces the history entry: Back leaves the screen and does not step through them. */
function useChange() {
  const [params, setParams] = useSearchParams();
  const { pathname, state } = useLocation();
  const at = useRef(pathname);
  at.current = pathname;
  const change = (edit: (next: URLSearchParams) => void) => {
    // A screen that waited for an answer before changing its filters may have been left: writing would bring it back.
    if (at.current !== pathname) return;
    const next = new URLSearchParams(params);
    edit(next);
    setParams(next, { replace: true, state });
  };
  return { params, change };
}

/** Something open over a screen. Opening it adds a history entry, so that Back closes it. */
function useOpen<T>(
  names: string[],
  read: (params: URLSearchParams) => T | null,
  write: (params: URLSearchParams, value: T) => void,
): Held<T | null> {
  const [params, setParams] = useSearchParams();
  const { state } = useLocation();
  const navigate = useNavigate();
  const value = read(params);

  return [value, (next) => {
    const to = new URLSearchParams(params);
    for (const name of names) to.delete(name);
    if (next !== null) {
      write(to, next);
      setParams(to, value === null ? { state: { opened: names[0] } } : { replace: true, state });
      return;
    }
    // Opened from this screen, so closing it is going back. Opened by a link, there is nothing to go back to.
    if ((state as { opened?: string } | null)?.opened === names[0]) void navigate(-1);
    else setParams(to, { replace: true });
  }];
}

function line(value: string | null): number | undefined {
  const n = Number(value);
  return Number.isInteger(n) && n > 0 ? n : undefined;
}

/** A file open over a screen. `corpus` is the screen's own, on a screen that shows one corpus. */
export function useFileInAddress(corpus?: string): Held<OpenFile | null> {
  return useOpen<OpenFile>(
    ['file', 'in', 'line', 'to'],
    (params) => {
      const path = params.get('file');
      const from = corpus ?? params.get('in');
      return path && from ? { corpus: from, path, line: line(params.get('line')), through: line(params.get('to')) } : null;
    },
    (params, file) => {
      params.set('file', file.path);
      if (corpus === undefined) params.set('in', file.corpus);
      put(params, 'line', file.line);
      put(params, 'to', file.through);
    },
  );
}

/** The uploaded document whose text is open, by its hash. */
export function useDocumentInAddress(): Held<string | null> {
  return useOpen<string>(['doc'], (params) => params.get('doc'), (params, hash) => params.set('doc', hash));
}

/** The tab a screen is on. The first of `tabs` is the one a bare address shows. */
export function useTabInAddress<T extends string>(tabs: readonly [T, ...T[]]): Held<T> {
  const { params, change } = useChange();
  const named = tabs.find((t) => t === params.get('tab')) ?? tabs[0];
  return [named, (tab) => change((next) => put(next, 'tab', tab === tabs[0] ? undefined : tab))];
}

export function useCorporaFilterInAddress(): Held<CorporaFilter> {
  const { params, change } = useChange();
  return [
    { text: params.get('contains') ?? '', states: CORPUS_STATES.filter((s) => params.getAll('state').includes(s)) },
    (filter) => change((next) => {
      put(next, 'contains', filter.text);
      putAll(next, 'state', filter.states);
    }),
  ];
}

const FILE_STATUSES = ['indexed', 'skipped', 'empty', 'failed'];
const FILE_SORTS = ['path', 'size', 'chunks', 'status'];

export function useFileListingInAddress(): Held<FileListing> {
  const { params, change } = useChange();
  const status = params.get('status') ?? '';
  const sort = params.get('sort') ?? '';
  return [
    {
      name: params.get('name') ?? '',
      status: FILE_STATUSES.includes(status) ? status : NO_LISTING.status,
      sort: FILE_SORTS.includes(sort) ? sort : NO_LISTING.sort,
    },
    (listing) => change((next) => {
      put(next, 'name', listing.name);
      put(next, 'status', listing.status);
      put(next, 'sort', listing.sort === NO_LISTING.sort ? undefined : listing.sort);
    }),
  ];
}

export function useSearchesFilterInAddress(): Held<SearchesFilter> {
  const { params, change } = useChange();
  return [
    {
      which: params.get('show') === 'nothing' ? 'nothing' : 'all',
      surfaces: params.getAll('surface'),
      key: params.get('key') ?? '',
      corpus: params.get('corpus') ?? '',
    },
    (filter) => change((next) => {
      put(next, 'show', filter.which === 'nothing' ? 'nothing' : undefined);
      putAll(next, 'surface', filter.surfaces);
      put(next, 'key', filter.key);
      put(next, 'corpus', filter.corpus);
    }),
  ];
}

/**
 * Keeps the Search screen and its address in step. An address with a search in it fills the form and runs it, unless the
 * search could only run wider than it says. Returns what the screen calls with each search it runs, which writes it to the address.
 */
export function useSearchAddress(
  search: SearchStore,
  /** Whether the Search screen is showing, with the corpus list it checks a scope against read or given up on. */
  showing: boolean,
  corpora: Corpus[],
  listed: boolean,
): (ran: string, replace: boolean) => void {
  const [params, setParams] = useSearchParams();
  const named = showing ? searchFromParams(params) : null;
  // A section the form cannot hold is left out of the form, and is still part of what the link says.
  const section = params.get('section') ?? '';
  const unheld = section !== '' && !HISTORY_SECTIONS.includes(section) ? `&${new URLSearchParams({ section })}` : '';
  const address = named ? searchToParams(named).toString() + unheld : '';

  useEffect(() => {
    // The same search as the one on the screen, which keeps its answer: coming back to it does not run it again.
    if (!address || address === search.state.ran) return;
    const draft = searchFromParams(new URLSearchParams(address))!;
    search.searchAgain(draft, linkNotice(params.get('section'), draft, corpora, listed), address);
  }, [address]);

  // A run adds a history entry, so Back returns to the search before. A run that the address or Search again asked for,
  // and the first one on a bare address, take the place of the entry there.
  return (ran, replace) => {
    if (ran === address) return;
    const next = new URLSearchParams(ran);
    const inPlace = replace || !address;
    // A file opened by the link that ran this search stays open over it.
    if (inPlace) for (const name of OPEN_PARAMS) for (const value of params.getAll(name)) next.append(name, value);
    setParams(next, { replace: inPlace });
  };
}
