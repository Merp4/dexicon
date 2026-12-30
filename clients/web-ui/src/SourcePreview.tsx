import { useMutation } from '@tanstack/react-query';
import { ListTree } from 'lucide-react';
import { api, type SourcePreview } from './api';
import type { PreviewSourceRequest } from './generated';
import { Button, ErrorBanner, Notice, Spinner, formatBytes } from './ui';

/**
 * Shows which files the settings above would index, before they are saved.
 *
 * The result is shown only while the settings match the ones it was asked with, so a list cannot
 * be read as describing filters that have since changed.
 */
export function SourcePreviewPanel({ corpusId, request, disabled }: {
  corpusId: string;
  request: PreviewSourceRequest;
  disabled: boolean;
}) {
  const preview = useMutation({
    mutationFn: (body: PreviewSourceRequest) => api.previewSource(corpusId, body),
  });
  const current = preview.variables !== undefined && JSON.stringify(preview.variables) === JSON.stringify(request);

  return (
    <div className="mb-3.5 grid gap-2">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" disabled={disabled || preview.isPending} onClick={() => preview.mutate(request)}>
          {preview.isPending ? <Spinner /> : <ListTree />}
          Preview files
        </Button>
        <span className="text-xs text-muted-foreground">
          See which files these settings would index. Nothing is saved.
        </span>
      </div>
      {current && <ErrorBanner error={preview.error} onDismiss={preview.reset} />}
      {current && preview.data && <PreviewResult preview={preview.data} />}
    </div>
  );
}

const count = (n: number, one: string, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;

function PreviewResult({ preview }: { preview: SourcePreview }) {
  const { changes } = preview;

  return (
    <div role="status" className="grid gap-2 rounded-lg border border-border px-3.5 py-2.5 text-xs">
      <p className="m-0 text-sm font-semibold">
        {preview.fileCount === 0
          ? 'No files would be indexed.'
          : `${count(preview.fileCount, 'file')} (${formatBytes(preview.totalBytes)}) would be indexed.`}
      </p>

      {changes && (
        <p className="m-0">
          {changes.addedCount === 0 && changes.removedCount === 0
            ? 'Saving would not change which files are in the index.'
            : `Saving would add ${count(changes.addedCount, 'file')} to the index and remove ${changes.removedCount.toLocaleString()}.`}
        </p>
      )}

      <Groups label="File types" groups={preview.fileTypes} unnamed="no extension" />
      <Groups label="Folders" groups={preview.folders} unnamed="not in a subfolder" />

      {changes && (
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
          {count(preview.ownedElsewhereCount, 'file')} {preview.ownedElsewhereCount === 1 ? 'is' : 'are'} left to
          another source of this corpus that covers the same folder or a folder inside it.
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

function Groups({ label, groups, unnamed }: { label: string; groups: SourcePreview['fileTypes']; unnamed: string }) {
  if (groups.length === 0) return null;

  return (
    <p className="m-0">
      <span className="font-semibold">{label}: </span>
      {groups.map((g) => `${g.name || unnamed} (${g.files.toLocaleString()})`).join(', ')}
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
