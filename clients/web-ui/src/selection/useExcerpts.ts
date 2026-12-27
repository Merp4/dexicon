import { useEffect, useRef, useState } from 'react';
import { api, type Excerpt } from '../api';

interface Held {
  corpusId: string;
  /** Null for a document whose text could not be read. A path with no answer yet is absent. */
  byPath: ReadonlyMap<string, Excerpt | null>;
}

const NONE: Held['byPath'] = new Map();

/**
 * The excerpts for one page of documents. The last answer is kept until the next one arrives.
 *
 * `readAgain` changes when the same documents can have other excerpts: the rules were saved or a job ran. A decision
 * changes neither, so it asks for nothing.
 */
export function useExcerpts(corpusId: string, paths: string[], readAgain: string, onError: (e: unknown) => void) {
  const [held, setHeld] = useState<Held>({ corpusId, byPath: NONE });
  const generation = useRef(0);
  const wanted = JSON.stringify(paths);

  useEffect(() => {
    const asked = JSON.parse(wanted) as string[];
    // The server refuses a request with no paths.
    if (!asked.length) return;
    const mine = ++generation.current;

    api.selectionExcerpts(corpusId, asked).then(
      (answer) => {
        if (generation.current !== mine) return;
        setHeld({ corpusId, byPath: new Map(answer.map((a) => [a.path, a.excerpt ?? null])) });
      },
      (e: unknown) => {
        if (generation.current !== mine) return;
        setHeld({ corpusId, byPath: NONE });
        onError(e);
      },
    );

    return () => { generation.current += 1; };
  }, [corpusId, wanted, readAgain, onError]);

  // Two curated corpora can hold the same path, so another corpus's excerpts are never shown.
  return held.corpusId === corpusId ? held.byPath : NONE;
}
