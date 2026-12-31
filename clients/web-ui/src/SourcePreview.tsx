import { useMutation } from '@tanstack/react-query';
import { ListTree } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { api, type SourcePreview } from './api';
import type { PreviewSourceRequest } from './generated';
import { Button, ErrorBanner, Notice, Spinner, formatBytes } from './ui';

/**
 * Shows which files the settings above would index, before they are saved.
 *
 * A change to the settings, or closing the dialog, stops a running preview and clears the result, so a
 * list cannot be read as describing filters that have since changed.
 */
export function SourcePreviewPanel({ corpusId, request, disabled }: {
  corpusId: string;
  request: PreviewSourceRequest;
  disabled: boolean;
}) {
  return (
    <PreviewPanel settings={JSON.stringify(request)} disabled={disabled}
      load={(signal) => api.previewSource(corpusId, request, signal)}
      hint="See which files these settings would index. Nothing is saved." />
  );
}

/** The button and its result, for any preview the server offers. A new `settings` value clears the result. */
export function PreviewPanel({ settings, load, hint, disabled }: {
  settings: string;
  load: (signal: AbortSignal) => Promise<SourcePreview>;
  hint: string;
  disabled: boolean;
}) {
  const running = useRef<AbortController | null>(null);
  const preview = useMutation({
    mutationFn: () => {
      running.current = new AbortController();
      return load(running.current.signal);
    },
  });

  const { reset } = preview;
  useEffect(() => () => {
    running.current?.abort();
    reset();
  }, [settings, reset]);

  return (
    <div className="mb-3.5 grid gap-2">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" disabled={disabled || preview.isPending} onClick={() => preview.mutate()}>
          {preview.isPending ? <Spinner /> : <ListTree />}
          Preview files
        </Button>
        <span className="text-xs text-muted-foreground">
          {hint}
        </span>
      </div>
      <ErrorBanner error={preview.error} onDismiss={preview.reset} />
      {preview.data && <PreviewResult preview={preview.data} />}
    </div>
  );
}

const count = (n: number, one: string, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;

function PreviewResult({ preview }: { preview: SourcePreview }) {
  const { changes } = preview;
  // For a folder none of which is indexed, the comparison only repeats the total above it.
  const compare = changes.removedCount > 0 || changes.addedCount !== preview.fileCount;

  return (
    <div role="status" className="grid gap-2 rounded-lg border border-border px-3.5 py-2.5 text-xs">
      <p className="m-0 text-sm font-semibold">
        {preview.fileCount === 0
          ? 'No files would be indexed.'
          : `${count(preview.fileCount, 'file')} (${formatBytes(preview.totalBytes)}) would be indexed.`}
      </p>

      {compare && (
        <p className="m-0">
          {changes.addedCount === 0 && changes.removedCount === 0
            ? 'Compared with the files indexed now, no file would be added or removed.'
            : `Compared with the files indexed now, ${count(changes.addedCount, 'file')} would be added and ${changes.removedCount.toLocaleString()} removed.`}
        </p>
      )}

      <Groups label="File types" groups={preview.fileTypes} total={preview.fileCount}
        unnamed="no extension" others="other types" />
      <Groups label="Folders" groups={preview.folders} total={preview.fileCount}
        unnamed="not in a subfolder" others="other folders" />

      {compare && (
        <>
          <Paths summary={`Files that would be removed (${changes.removedCount.toLocaleString()})`}
            paths={changes.removed} total={changes.removedCount} />
          <Paths summary={`Files that would be added (${changes.addedCount.toLocaleString()})`}
            paths={changes.added} total={changes.addedCount} />
        </>
      )}
      <Paths summary={`Files that would be indexed (${preview.fileCount.toLocaleString()})`}
        paths={preview.files} total={preview.fileCount} />
      <Paths summary={`Files that would be skipped (${preview.skippedCount.toLocaleString()})`}
        paths={preview.skipped.map((s) => `${s.path}: ${s.reason}`)} total={preview.skippedCount} />

      {preview.ownedElsewhereCount > 0 && (
        <p className="m-0">
          {count(preview.ownedElsewhereCount, 'file')}{' '}
          {preview.ownedElsewhereCount === 1 ? 'is not counted here: it is' : 'are not counted here: they are'} in a
          folder that another source of this corpus covers.
        </p>
      )}

      {preview.warnings.length > 0 && (
        <Notice tone="warn" className="text-xs">
          {preview.warnings.map((w) => <div key={w}>{w}</div>)}
        </Notice>
      )}
    </div>
  );
}

function Groups({ label, groups, total, unnamed, others }: {
  label: string;
  groups: SourcePreview['fileTypes'];
  total: number;
  unnamed: string;
  others: string;
}) {
  if (groups.length === 0) return null;

  // The server lists the largest groups only; every file is in one, so the rest is what is left of the total.
  const rest = total - groups.reduce((sum, g) => sum + g.files, 0);
  const entries = groups.map((g) => `${g.name || unnamed} (${g.files.toLocaleString()})`);
  if (rest > 0) entries.push(`${others} (${rest.toLocaleString()})`);

  return (
    <p className="m-0">
      <span className="font-semibold">{label}: </span>
      {entries.join(', ')}
    </p>
  );
}

function Paths({ summary, paths, total }: { summary: string; paths: string[]; total: number }) {
  if (total === 0) return null;

  return (
    <details>
      <summary className="cursor-pointer font-semibold">{summary}</summary>
      <ul className="mono mt-1 mb-0 max-h-48 list-none overflow-auto p-0">
        {paths.map((p) => <li key={p} className="break-all">{p}</li>)}
      </ul>
      {total > paths.length && (
        <p className="m-0 mt-1 text-muted-foreground">
          The first {paths.length.toLocaleString()} are listed.
        </p>
      )}
    </details>
  );
}
