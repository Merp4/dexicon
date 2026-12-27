import { useEffect, useId, useRef, useState } from 'react';
import { api, type SelectionDocumentPage, type SelectionView, type Verdict } from '../api';
import { Button, Checkbox, Empty, Input, Select, SelectItem, Spinner } from '../ui';
import { count } from '../lib/units';
import { DocumentRow } from './DocumentRow';
import type { DocumentFilters } from './useDocumentQuery';

const PAGE = 50;

/** The longest reason the server stores. */
const REASON_MAX = 300;

/** The value of an unset filter: a select item cannot have an empty one. */
const ANY = 'all';

const unset = (value: string) => (value === ANY ? '' : value);

export function SelectionDocuments({ corpusId, inputs, filters, revision, onDecided, onDecideFailed, onError }: {
  corpusId: string;
  inputs: string[];
  filters: DocumentFilters;
  /** Changes when the documents or their verdicts may have changed, to read the page again. */
  revision: string;
  onDecided: (view: SelectionView) => void;
  /** The request failed, which does not say whether the decision was saved. */
  onDecideFailed: () => void;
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
  // Takes focus when the button that had it is disabled or removed.
  const status = useRef<HTMLParagraphElement>(null);
  const focusStatus = () => status.current?.focus({ preventScroll: true });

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
  // A corpus being filtered by stays on offer when it is no longer chosen, so the filter can be changed.
  const corpora = query.input && !inputs.includes(query.input) ? [...inputs, query.input] : inputs;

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
      onDecideFailed();
    } finally {
      setBusy(false);
      // Saving disabled the button that was pressed. Focus that has moved to another control since stays there.
      const at = document.activeElement;
      if (!at || at === document.body || at.matches(':disabled')) focusStatus();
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
          aria-label="Filter by title or path"
          placeholder="Filter by title or path"
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
        />
        {corpora.length > 1 && (
          <Select
            className="w-full sm:w-fit"
            aria-label="From corpus"
            value={query.input || ANY}
            onValueChange={(v) => narrow({ input: unset(v) })}
          >
            <SelectItem value={ANY}>From any corpus</SelectItem>
            {corpora.map((name) => <SelectItem key={name} value={name}>From {name}</SelectItem>)}
          </Select>
        )}
        <Select
          className="w-full sm:w-fit"
          aria-label="Decided by"
          value={query.method || ANY}
          onValueChange={(v) => narrow({ method: unset(v) })}
        >
          <SelectItem value={ANY}>Decided by rules or people</SelectItem>
          <SelectItem value="rule">Decided by the rules</SelectItem>
          <SelectItem value="person">Decided by a person</SelectItem>
        </Select>
      </div>

      {query.changed && (
        <p className="mt-0 mb-2 text-sm">
          Showing documents whose file changed after a person decided on them.{' '}
          <Button size="sm" onClick={() => { narrow({ changed: false }); focusStatus(); }}>Show all documents</Button>
        </p>
      )}

      <p ref={status} role="status" tabIndex={-1} className="dim m-0 text-xs outline-none">{said}</p>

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
              disabled={busy}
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
              disabled={query.offset === 0}
              onClick={() => toPage(Math.max(0, query.offset - PAGE))}
            >
              Previous
            </Button>
            <Button
              className="h-7 px-2"
              disabled={query.offset + PAGE >= page.total}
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
