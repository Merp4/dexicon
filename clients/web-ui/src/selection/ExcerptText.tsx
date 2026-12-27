import type { ReactNode } from 'react';
import type { Excerpt, ExcerptMark } from '../api';
import { count } from '../lib/units';

/** The text with each marked span highlighted. Marks are in order, and two can overlap. */
function marked(text: string, marks: ExcerptMark[]) {
  const parts: ReactNode[] = [];
  let at = 0;
  for (const mark of marks) {
    const start = Math.max(at, mark.start);
    const end = Math.min(text.length, mark.start + mark.length);
    if (end <= start) continue;
    parts.push(text.slice(at, start));
    parts.push(<mark key={start} className="rounded-sm bg-[var(--accent-soft)] font-semibold text-foreground">{text.slice(start, end)}</mark>);
    at = end;
  }
  parts.push(text.slice(at));
  return parts;
}

/** `about 9,800 words`: the length is an estimate, so it is given to two figures. */
const length = (words: number) =>
  `about ${words.toLocaleString(undefined, { maximumSignificantDigits: 2 })} ${words === 1 ? 'word' : 'words'}`;

const capitalised = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

/** A passage of a document in the list, and which words of the rules it has. */
export function ExcerptText({ excerpt, hasWords, badged }: {
  /** Null when the text could not be read. */
  excerpt: Excerpt | null;
  /** Some rule names words or a pattern to find, so finding none is worth saying. */
  hasWords: boolean;
  /** The row already says that the file has no text. */
  badged: boolean;
}) {
  if (!excerpt) return <p className="dim m-0 text-xs">The text could not be read.</p>;
  if (!excerpt.text) return badged ? null : <p className="dim m-0 text-xs">No text found in this file.</p>;

  const found = excerpt.words.map((w) => `${w.word} ${count(w.count, 'time')}`).join(', ')
    || (excerpt.fromStart && hasWords ? 'The text has none of the words in the Include and Mark for review rules' : '');

  return (
    <div className="my-1">
      <p className="m-0 line-clamp-3 text-xs [overflow-wrap:anywhere]">{marked(excerpt.text, excerpt.marks)}</p>
      <p className="dim m-0 text-xs [overflow-wrap:anywhere]">
        {found ? `${found} · ${length(excerpt.wordCount)}` : capitalised(length(excerpt.wordCount))}
      </p>
    </div>
  );
}
