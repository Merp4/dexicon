import { useMemo, useRef, useState, type Dispatch, type SetStateAction } from 'react';
import type { SearchResult } from './api';
import { emptyDraft, type SearchDraft } from './searchState';

/**
 * What the Search screen shows, held by the shell so that it outlives the screen.
 *
 * The screen is unmounted when another one opens, and its own state went with it: the query, the filters and the results
 * were gone on return. The address does not carry them (docs/08-ui.md, Routing), and the browser's storage is not used, so
 * a deployment that stores no query text keeps none in the browser either. The store lasts until the shell does, which a
 * sign-out ends.
 */
export interface SearchState {
  draft: SearchDraft;
  result: SearchResult | null;
  explain: boolean;
  filtersOpen: boolean;
}

export const emptySearch: SearchState = { draft: emptyDraft, result: null, explain: false, filtersOpen: false };

export interface SearchStore {
  state: SearchState;
  setState: Dispatch<SetStateAction<SearchState>>;
  /** Starts a search and returns its number. */
  begin: () => number;
  /** Whether no search has started since the one with this number. */
  isLatest: (n: number) => boolean;
}

export function useSearchStore(): SearchStore {
  const [state, setState] = useState<SearchState>(emptySearch);
  const started = useRef(0);

  return useMemo(() => ({
    state,
    setState,
    begin: () => ++started.current,
    isLatest: (n: number) => n === started.current,
  }), [state]);
}
