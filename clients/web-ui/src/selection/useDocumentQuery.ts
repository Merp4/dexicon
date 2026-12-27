import { useCallback, useEffect, useState } from 'react';
import type { SelectionOrder } from '../api';

const TEXT_DEBOUNCE_MS = 250;

/** Which documents of a curated corpus the list asks for. An empty string leaves that filter off. */
export interface DocumentQuery {
  verdict: string;
  input: string;
  method: string;
  text: string;
  changed: boolean;
  /** A rule's number, or `none` for the documents that no rule matches. */
  rule: string;
  /** Only the documents that no rule matches and that are close to the description. */
  suggested: boolean;
  /** An empty string is the server's order, closest to the description first. It is not a filter. */
  order: '' | SelectionOrder;
  offset: number;
}

const EVERY: DocumentQuery = {
  verdict: '', input: '', method: '', text: '', changed: false, rule: '', suggested: false, order: '', offset: 0,
};

/** The list's filters and page. The panel holds them, so its counts can filter the list too. */
export function useDocumentQuery() {
  const [query, setQuery] = useState<DocumentQuery>(EVERY);
  const [typed, setTyped] = useState('');

  useEffect(() => {
    const text = typed.trim();
    if (text === query.text) return;

    const timer = setTimeout(() => setQuery((q) => ({ ...q, text, offset: 0 })), TEXT_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [typed, query.text]);

  /** A changed filter goes back to the first page: an offset into other results lands anywhere. */
  const narrow = useCallback(
    (change: Partial<DocumentQuery>) => setQuery((q) => ({ ...q, ...change, offset: 0 })),
    [],
  );

  /** These filters and no others, including no typed text. The chosen order stays. */
  const showOnly = useCallback((change: Partial<DocumentQuery>) => {
    setTyped('');
    setQuery((q) => ({ ...EVERY, order: q.order, ...change }));
  }, []);

  const toPage = useCallback((offset: number) => setQuery((q) => ({ ...q, offset })), []);

  return { query, typed, setTyped, narrow, showOnly, toPage };
}

export type DocumentFilters = ReturnType<typeof useDocumentQuery>;
