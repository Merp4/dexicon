import { useMemo, useRef, useState, type Dispatch, type SetStateAction } from 'react';
import type { SearchResult } from './api';
import { emptyDraft, type SearchDraft } from './searchState';

/**
 * What the Search screen shows, held by the shell so that it outlives the screen.
 *
 * The screen is unmounted when another one opens, and its own state went with it: the query, the filters and the results
 * were gone on return. The address names the search that ran (address.ts), not the answer or the edits made to the form
 * since. The browser's storage is not used. The store lasts until the shell does, which a sign-out ends.
 */
export interface SearchState {
  draft: SearchDraft;
  result: SearchResult | null;
  /** Why the latest search failed, shown on this screen until another search starts or the person dismisses it. */
  error: unknown;
  explain: boolean;
  filtersOpen: boolean;
  /** Whether a search is running, so that a screen opened mid-request shows it. Cleared when the latest answer lands. */
  busy: boolean;
  /** What the person has to check about the scope and the section that Search again restored, shown until they search or change the scope. */
  scopeNotice: string | null;
  /** Set by another screen to have the Search screen run the form as it stands. The Search screen clears it as it runs. */
  pendingRun: boolean;
  /** The parameters of the latest search run or opened, which the address holds while that search is the one shown. */
  ran: string | null;
}

export const emptySearch: SearchState = {
  draft: emptyDraft, result: null, error: null, explain: false, filtersOpen: false, busy: false, scopeNotice: null, pendingRun: false, ran: null,
};

export interface SearchStore {
  state: SearchState;
  setState: Dispatch<SetStateAction<SearchState>>;
  /** Starts a search, which drops the answer to any earlier one, and returns its number. */
  begin: () => number;
  /** Whether no search has started since the one with this number. */
  isLatest: (n: number) => boolean;
  /**
   * Replaces the form with this one and drops the answer to the old one, including one still on its way. The Search screen is
   * asked to run it unless `scopeNotice` says the scope needs checking first. `ran` is the address's parameters when the
   * form came from the address.
   */
  searchAgain: (draft: SearchDraft, scopeNotice: string | null, ran?: string) => void;
}

export function useSearchStore(): SearchStore {
  const [state, setState] = useState<SearchState>(emptySearch);
  const started = useRef(0);

  return useMemo(() => ({
    state,
    setState,
    begin: () => ++started.current,
    isLatest: (n: number) => n === started.current,
    searchAgain: (draft: SearchDraft, scopeNotice: string | null, ran?: string) => {
      ++started.current;
      setState((s) => ({
        ...s, draft, result: null, error: null, busy: false, scopeNotice, pendingRun: scopeNotice === null, ran: ran ?? null,
      }));
    },
  }), [state]);
}
