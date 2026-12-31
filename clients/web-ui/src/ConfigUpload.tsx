import { useRef, useState, type ChangeEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Upload } from 'lucide-react';
import { api, type ConfigExport, type ConfigImportResult, type ImportItem } from './api';
import { Badge, Button, ErrorBanner, Modal, Notice, Spinner, type Tone } from './ui';

/**
 * A configuration file read into this instance. The file is checked first, which changes nothing and lists what applying it
 * would do; applying is a second step that asks. It adds corpora and sources and updates the filters of those that are there. It
 * deletes none of them, though a narrower filter removes the files it excludes from the index. See D-54.
 */

const TONE: Record<string, Tone> = {
  create: 'accent',
  update: 'accent',
  unchanged: 'neutral',
  'not imported': 'neutral',
  extra: 'neutral',
  refused: 'warn',
  failed: 'danger',
};

/** The counts as one line, in the order a person reads them: what changes, then what does not, then what went wrong. */
export function summary(counts: Record<string, number>): string {
  const order = ['create', 'update', 'unchanged', 'not imported', 'extra', 'refused', 'failed'];
  const known = order.filter((k) => counts[k]).map((k) => `${counts[k]} ${k}`);
  const other = Object.keys(counts).filter((k) => !order.includes(k)).map((k) => `${counts[k]} ${k}`);
  return [...known, ...other].join(', ') || 'nothing in the file';
}

export function ConfigUpload() {
  const [loaded, setLoaded] = useState<{ name: string; body: ConfigExport } | null>(null);
  const [result, setResult] = useState<ConfigImportResult | null>(null);
  // Why the chosen file could not be read.
  const [unreadable, setUnreadable] = useState<Error | null>(null);
  const [confirming, setConfirming] = useState(false);
  const input = useRef<HTMLInputElement>(null);

  const importing = useMutation({
    mutationFn: ({ body, apply }: { body: ConfigExport; apply: boolean }) => api.importConfig(body, apply),
    onSuccess: setResult,
  });
  const busy = !importing.isPending ? null : importing.variables.apply ? 'apply' : 'check';

  async function choose(e: ChangeEvent<HTMLInputElement>) {
    const picked = e.target.files?.[0];
    setResult(null);
    setUnreadable(null);
    importing.reset();
    setLoaded(null);
    if (!picked) return;

    try {
      const body: unknown = JSON.parse(await picked.text());
      if (typeof body !== 'object' || body === null || Array.isArray(body)) throw new Error('not an object');
      setLoaded({ name: picked.name, body: body as ConfigExport });
    } catch {
      setUnreadable(new Error(`${picked.name} is not a JSON configuration file.`));
    }
  }

  function run(apply: boolean) {
    if (!loaded) return;
    setUnreadable(null);
    importing.mutate({ body: loaded.body, apply });
  }

  const checked = result !== null && !result.applied;
  const indexed = (result?.items ?? []).map((item, at) => ({ item, at }));
  const changes = indexed.filter(({ item }) => item.outcome !== 'unchanged');
  const unchanged = indexed.filter(({ item }) => item.outcome === 'unchanged');
  const queues = result?.items.filter((i) => i.outcome === 'create' || i.outcome === 'update').length ?? 0;

  return (
    <div className="border-t border-border pt-5">
      <h3 className="mt-0 mx-0 mb-1.5 text-sm">Import</h3>
      <p className="mt-0 mb-3 text-sm text-muted-foreground">
        Import a configuration file into this instance. Check the file first to see what would change; the check
        itself does not change anything. When you apply it, missing corpora and sources are added, and the
        settings of existing ones are updated. No corpus, source or chunk set is deleted, but if a filter becomes
        narrower, the files it excludes are removed from the index. For a new corpus, only the default chunk set is
        imported. Other chunk sets, keys and model profiles are not imported, and the check lists them.
      </p>

      <input
        ref={input}
        type="file"
        accept=".json,application/json"
        aria-label="Configuration file"
        disabled={busy !== null}
        className="mb-3 block w-full text-sm text-muted-foreground file:mr-3 file:h-9 file:rounded-md file:border file:border-solid file:border-input file:bg-transparent file:px-3 file:text-sm file:font-medium file:text-foreground enabled:file:hover:bg-accent enabled:file:hover:text-accent-foreground"
        onChange={(e) => void choose(e)}
      />

      <div className="flex flex-wrap gap-2">
        <Button disabled={!loaded || busy !== null} onClick={() => run(false)}>
          {busy === 'check' ? <Spinner /> : <Upload />}
          {busy === 'check' ? 'Checking…' : 'Check the file'}
        </Button>
        <Button variant="danger" disabled={!checked || busy !== null} onClick={() => setConfirming(true)}>
          Apply
        </Button>
      </div>

      <ErrorBanner error={importing.error ?? unreadable} onDismiss={() => { importing.reset(); setUnreadable(null); }} />

      {result && (
        <div className="mt-3 grid gap-2">
          <Notice tone={result.applied ? 'ok' : 'neutral'}>
            {result.applied ? 'Applied' : 'Checked, nothing changed'}: {summary(result.counts)}.
          </Notice>
          {/* What changes or went wrong comes first. An instance of a hundred sources would otherwise bury two changes
              under the rows that say nothing. */}
          <ul aria-label="What the file does" className="m-0 grid list-none gap-1.5 p-0 text-sm">
            {changes.map(({ item, at }) => (
              <ItemRow key={`${at}-${item.kind}-${item.name}`} item={item} />
            ))}
          </ul>
          {unchanged.length > 0 && (
            <details className="text-sm">
              <summary className="cursor-pointer text-muted-foreground">{unchanged.length} unchanged</summary>
              <ul aria-label="Unchanged" className="m-0 mt-2 grid list-none gap-1.5 p-0">
                {unchanged.map(({ item, at }) => (
                  <ItemRow key={`${at}-${item.kind}-${item.name}`} item={item} />
                ))}
              </ul>
            </details>
          )}
        </div>
      )}

      {confirming && (
        <Modal title="Apply this file?" onClose={() => setConfirming(false)}>
          <p className="mt-0 text-sm">
            {queues} {queues === 1 ? 'item makes' : 'items make'} a change. Adding or changing a source, or
            changing a corpus default filter, queues a refresh. On a large instance this can mean a lot of indexing.
            If a filter becomes narrower, the files it excludes are removed from the index. No corpus, source or
            chunk set is deleted. The import cannot be undone in one step. To reverse it, delete what it created on
            the corpus page, and apply the earlier file to restore the settings it changed.
          </p>
          <div className="flex justify-end gap-2">
            <Button onClick={() => setConfirming(false)}>Cancel</Button>
            <Button variant="danger" onClick={() => { setConfirming(false); run(true); }}>Apply</Button>
          </div>
        </Modal>
      )}
    </div>
  );
}

function ItemRow({ item }: { item: ImportItem }) {
  return (
    <li className="flex flex-wrap items-baseline gap-x-2 gap-y-0.5 rounded-md border border-border px-2.5 py-1.5">
      <Badge tone={TONE[item.outcome] ?? 'neutral'}>{item.outcome}</Badge>
      <span className="text-xs uppercase tracking-wide text-muted-foreground">{item.kind}</span>
      <span className="break-words font-medium [overflow-wrap:anywhere]">{item.name}</span>
      {item.detail && <span className="w-full text-muted-foreground [overflow-wrap:anywhere]">{item.detail}</span>}
    </li>
  );
}
