import { useEffect, useId, useRef, useState } from 'react';
import { api, type SelectionDocumentPage, type SelectionView, type Verdict } from '../api';
import { Button, Checkbox, Empty, Input, Select, SelectItem, Spinner } from '../ui';
import { count } from '../lib/units';
import { DocumentRow } from './DocumentRow';
import type { DocumentFilters } from './useDocumentQuery';
import { VERDICT_FILTERS } from './verdicts';

const PAGE = 50;

/** The longest reason the server stores. */
const REASON_MAX = 300;

/** The value of an unset filter: a select item cannot have an empty one. */
const ANY = 'all';

const unset = (value: string) => (value === ANY ? '' : value);

export function SelectionDocuments({ corpusId, inputs, filters, revision, onDecided, onError }: {
  corpusId: string;
  inputs: string[];
  filters: DocumentFilters;
  /** Changes when the documents or their verdicts may have changed, to read the page again. */
  revision: string;
  onDecided: (view: SelectionView) => void;
  onError: (e: unknown) => void;
}) {
  const { query, typed, setTyped, narrow, toPage } = filters;
  const [page, setPage] = useState<SelectionDocumentPage | null>(null);
  const [loading, setLoading] = useState(true);
  // Held with the query it was made under, so a new filter or page starts with nothing selected.
  const [picked, setPicked] = useState<{ query: typeof query; paths: ReadonlySet<string> } | null>(null);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [said, setSaid] = useState('');
  const reasonId = useId();
  const generation = useRef(0);

  useEffect(() => {
    const mine = ++generation.current;
    const latest = () => generation.current === mine;
    setLoading(true);

    api.selectionDocuments(corpusId, {
      verdict: query.verdict || undefined,
      input: query.input || undefined,
      method: query.method || undefined,
      text: query.text || undefined,
      changed: query.changed || undefined,
      offset: query.offset,
      limit: PAGE,
    }).then(
      (answer) => {
        if (!latest()) return;
        // The rows of the last page were decided away, so there is now an earlier last page.
        if (answer.documents.length === 0 && answer.total > 0 && query.offset > 0) {
          toPage(Math.floor((answer.total - 1) / PAGE) * PAGE);
          return;
        }
        setPage(answer);
        setLoading(false);
      },
      (e: unknown) => {
        if (!latest()) return;
        setPage(null);
        setLoading(false);
        onError(e);
      },
    );

    return () => { generation.current += 1; };
  }, [corpusId, query, revision, toPage, onError]);

  const documents = page?.documents ?? [];
  const paths = picked?.query === query ? picked.paths : new Set<string>();
  const selected = documents.filter((d) => paths.has(d.path));
  const byPerson = selected.filter((d) => d.method === 'person');
  const filtered = Boolean(query.verdict || query.input || query.method || query.text || query.changed);

  const select = (path: string, on: boolean) => {
    const next = new Set(paths);
    if (on) next.add(path);
    else next.delete(path);
    setPicked({ query, paths: next });
    setSaid('');
  };

  async function decide(change: { verdict: Verdict } | { withdraw: true }, targets: string[]) {
    setBusy(true);
    setSaid('');
    try {
      const view = await api.decideSelection(corpusId, {
        ...change,
        paths: targets,
        reason: reason.trim() || undefined,
      });
      setPicked(null);
      setReason('');
      setSaid(`Saved for ${count(targets.length, 'document')}.`);
      onDecided(view);
    } catch (e) {
      onError(e);
    } finally {
      setBusy(false);
    }
  }

  const choose = (verdict: Verdict) => decide({ verdict }, selected.map((d) => d.path));
  const idle = busy || selected.length === 0;

  return (
    <div className="mt-4">
      <div className="mb-2 flex flex-wrap items-center gap-2">
        <Input
          type="search"
          className="min-w-[200px] flex-1"
          aria-label="Filter documents by path"
          placeholder="Filter by path"
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
        />
        <Select
          aria-label="Verdict"
          value={query.verdict || ANY}
          onValueChange={(v) => narrow({ verdict: unset(v) })}
        >
          <SelectItem value={ANY}>Any verdict</SelectItem>
          {VERDICT_FILTERS.map((v) => <SelectItem key={v.key} value={v.key}>{v.label}</SelectItem>)}
        </Select>
        <Select
          aria-label="From corpus"
          value={query.input || ANY}
          onValueChange={(v) => narrow({ input: unset(v) })}
        >
          <SelectItem value={ANY}>From any corpus</SelectItem>
          {inputs.map((name) => <SelectItem key={name} value={name}>From {name}</SelectItem>)}
        </Select>
        <Select
          aria-label="Decided by"
          value={query.method || ANY}
          onValueChange={(v) => narrow({ method: unset(v) })}
        >
          <SelectItem value={ANY}>Decided by anyone</SelectItem>
          <SelectItem value="rule">Decided by the rules</SelectItem>
          <SelectItem value="person">Decided by a person</SelectItem>
        </Select>
      </div>

      {query.changed && (
        <p className="mt-0 mb-2 text-sm">
          Showing documents that changed after a person decided on them.{' '}
          <Button size="sm" onClick={() => narrow({ changed: false })}>Show all documents</Button>
        </p>
      )}

      <p role="status" className="dim m-0 text-xs">{said}</p>

      {!page ? (
        loading ? <Spinner /> : <Empty title="The documents could not be listed" />
      ) : documents.length === 0 ? (
        <Empty
          title={filtered ? 'No documents match these filters' : 'No documents to choose from'}
          hint={filtered
            ? 'Change or clear the filters to see more.'
            : 'Refresh the corpora this one chooses from, or choose other corpora.'}
        />
      ) : (
        <>
          <div className="mb-2 flex flex-wrap items-center gap-2 text-sm">
            <label className="flex items-center gap-2">
              <Checkbox
                checked={selected.length === documents.length}
                onCheckedChange={(on) => {
                  setPicked({ query, paths: new Set(on === true ? documents.map((d) => d.path) : []) });
                  setSaid('');
                }}
              />
              Select all on this page
            </label>
            <span className="dim text-xs">{selected.length.toLocaleString()} selected</span>
          </div>
          <div className="mb-2 flex flex-wrap items-center gap-2">
            <label className="text-xs" htmlFor={reasonId}>Reason (optional)</label>
            <Input
              id={reasonId}
              className="min-w-[180px] flex-1"
              maxLength={REASON_MAX}
              value={reason}
              onChange={(e) => setReason(e.target.value)}
            />
            <Button size="sm" disabled={idle} onClick={() => choose('Include')}>Include</Button>
            <Button size="sm" disabled={idle} onClick={() => choose('Exclude')}>Leave out</Button>
            <Button size="sm" disabled={idle} onClick={() => choose('Review')}>Mark for review</Button>
            <Button
              size="sm"
              disabled={busy || byPerson.length === 0}
              onClick={() => decide({ withdraw: true }, byPerson.map((d) => d.path))}
            >
              Undo my decision
            </Button>
          </div>
          <ul className="card m-0 list-none overflow-hidden p-0" aria-label="Documents to choose from">
            {documents.map((d) => (
              <DocumentRow
                key={d.path}
                corpusId={corpusId}
                document={d}
                selected={paths.has(d.path)}
                onSelect={(on) => select(d.path, on)}
                onError={onError}
              />
            ))}
          </ul>
          <div className="dim mt-2 flex items-center gap-2 text-xs">
            <span>
              {(query.offset + 1).toLocaleString()}–{(query.offset + documents.length).toLocaleString()} of{' '}
              {page.total.toLocaleString()}
              {filtered && ' matching'}
              {loading && ' · loading…'}
            </span>
            <span className="flex-1" />
            <Button
              className="h-7 px-2"
              disabled={loading || query.offset === 0}
              onClick={() => toPage(Math.max(0, query.offset - PAGE))}
            >
              Previous
            </Button>
            <Button
              className="h-7 px-2"
              disabled={loading || query.offset + documents.length >= page.total}
              onClick={() => toPage(query.offset + PAGE)}
            >
              Next
            </Button>
          </div>
        </>
      )}
    </div>
  );
}
