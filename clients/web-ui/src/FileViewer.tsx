import { useEffect, useRef, useState } from 'react';
import { api, type IndexedFileText } from './api';
import { Badge, Button, CopyButton, ErrorBanner, Modal, Notice, Spinner } from './ui';
import { cn } from 'cn';

/**
 * One indexed file, read back.
 *
 * Deliberately NOT the file on disk. This is what was indexed, which is what search is
 * actually searching, which is what to examine when a result is surprising, and the
 * only thing available for an uploaded PDF, which has no file. Where the index is missing
 * lines, the text says so inline rather than closing the gap without notice.
 */
export function FileViewer({
  corpus,
  path,
  aroundLine,
  throughLine,
  onClose,
}: {
  corpus: string;
  path: string;
  aroundLine?: number;
  /**
   * The last line of the hit, marked with the first. Only the first was marked, and a hit
   * is often forty lines, so the viewer showed where the passage began and not where it
   * ended.
   */
  throughLine?: number;
  onClose: () => void;
}) {
  const [file, setFile] = useState<IndexedFileText | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [more, setMore] = useState(false);
  const highlight = useRef<HTMLSpanElement>(null);

  useEffect(() => {
    let current = true;
    (async () => {
      try {
        let read = await api.fileText(corpus, path);
        // Opened at a hit past the first window, read on until its last line is in, as a
        // reader pressing Read on would. The response is a window of 400,000 characters,
        // so a hit late in a book was neither marked nor scrolled to.
        //
        // While more follows, `endLine` is not a whole line here: a window that ends on a
        // newline counts the next line, whose text is in the next window, and one that ends
        // mid-line holds only the start of it. So the last complete line is one before.
        const want = throughLine ?? aroundLine;
        while (current && want !== undefined && read.nextOffset != null && read.endLine <= want) {
          const next = await api.fileText(corpus, path, read.nextOffset);
          read = { ...next, startLine: read.startLine, text: read.text + next.text };
        }
        if (current) setFile(read);
      } catch (e) {
        if (current) setError(e);
      }
    })();
    return () => { current = false; };
  }, [corpus, path, aroundLine, throughLine]);

  /**
   * Read on from where the last window stopped.
   *
   * A book is bigger than one response, and the viewer used to stop at 400,000 characters,
   * show a "truncated" badge and offer nothing further, which for a 700-page book meant
   * the first chapter or two and no way to reach the rest.
   */
  async function readOn() {
    if (!file?.nextOffset) return;
    setMore(true);
    setError(null);
    try {
      const next = await api.fileText(corpus, path, file.nextOffset);
      setFile({ ...next, startLine: file.startLine, text: file.text + next.text });
    } catch (e) {
      setError(e);
    } finally {
      setMore(false);
    }
  }

  useEffect(() => {
    // Opened from a search hit, so land on the hit rather than at the top of a long file.
    highlight.current?.scrollIntoView({ block: 'center' });
  }, [file]);

  const lines = file?.text.split('\n') ?? [];

  return (
    <Modal title={path} onClose={onClose} width={980}>
      {/* A load that failed is what the viewer has to show, so it stays until the dialog
          closes: dismissing it would bring back "Reading…" with nothing being read. */}
      <ErrorBanner error={error} onDismiss={file ? () => setError(null) : undefined} />
      {!file ? (
        // A load that failed says so above, rather than reading for ever.
        error == null && <p className="flex items-center gap-2"><Spinner /> Reading…</p>
      ) : (
        <>
          <div className="mb-2.5 flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
            <span className="mono">{file.corpus}:{file.chunkSet}</span>
            <span>lines {file.startLine}–{file.endLine}</span>
            {/* A gap means the index really is missing those lines. Saying so is the
                difference between reading a file and reading a plausible one. */}
            {file.gaps > 0 && (
              <Badge tone="warn">
                {file.gaps} line range{file.gaps === 1 ? '' : 's'} not indexed (marked in the text)
              </Badge>
            )}
            {/* How much of the file is on screen. The old badge said "truncated" and
                stopped there, which states a problem and offers no way out of it. */}
            {(file.totalChars ?? 0) > file.text.length && (
              <span>
                {Math.round((100 * file.text.length) / (file.totalChars ?? 1))}% of{' '}
                {(file.totalChars ?? 0).toLocaleString()} characters
              </span>
            )}
            <span className="flex-1" />
            {file.nextOffset != null && (
              <Button size="xs" disabled={more} onClick={readOn}>
                {more ? 'Reading…' : 'Show more'}
              </Button>
            )}
            <CopyButton text={file.text} label="Copy text" />
          </div>

          {/* Present when another source of the corpus holds a file at this path. The text
              below is one of them, and the list shows both. */}
          {file.warning && <Notice tone="warn" className="mb-2.5 text-xs">{file.warning}</Notice>}

          <pre className="mono m-0 max-h-[62vh] overflow-auto rounded-md bg-muted p-3 text-xs whitespace-pre">
            {lines.map((line, i) => {
              const n = file.startLine + i;
              const isHit = aroundLine !== undefined && n >= aroundLine && n <= Math.max(aroundLine, throughLine ?? aroundLine);
              return (
                <span
                  key={i}
                  // The first line of the hit, which is where the reader lands.
                  ref={n === aroundLine ? highlight : undefined}
                  className={cn('block forced-colors:border-l-4 forced-colors:border-[Canvas]', isHit && 'rounded-sm bg-[var(--accent-soft)] forced-colors:rounded-none forced-colors:border-[Highlight]')}
                >
                  <span className="mr-3 inline-block w-10 shrink-0 text-right text-muted-foreground select-none">
                    {n}
                  </span>
                  {line}
                </span>
              );
            })}
          </pre>
        </>
      )}
    </Modal>
  );
}
