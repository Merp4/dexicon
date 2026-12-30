import { useState } from 'react';

/** A value and the way to change it, wherever it is kept. */
export type Held<T> = readonly [T, (value: T) => void];

/** The value a screen was given to show, or one it keeps itself when it was given none. */
export function useHeld<T>(given: Held<T> | undefined, initial: T): Held<T> {
  const own = useState<T>(initial);
  return given ?? own;
}

/** A file open over a screen, and the lines it was opened at. */
export interface OpenFile {
  corpus: string;
  path: string;
  line?: number;
  through?: number;
}

/** What the file list of a corpus page is narrowed and ordered by. */
export interface FileListing {
  name: string;
  status: string;
  sort: string;
}

export const NO_LISTING: FileListing = { name: '', status: '', sort: 'path' };
