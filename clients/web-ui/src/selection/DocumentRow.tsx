import { useEffect, useState } from 'react';
import { api, type Excerpt, type SelectionDocument, type SelectionHistoryEntry } from '../api';
import { Badge, Button, Checkbox, Spinner, localTime } from '../ui';
import { ExcerptText } from './ExcerptText';
import { verdictOf } from './verdicts';

/** `rule` is null for the rules' verdict when none matched. */
function decidedBy(method: string, actorName: string | null | undefined, rule: number | string | null | undefined): string {
  if (method === 'rule') return rule == null ? 'No rule matched' : `Decided by rule ${rule}`;
  return actorName ? `Decided by ${actorName}` : 'Decided by a person';
}

/** Why an included document is not in search results. Nothing for one that is. */
function IndexBadge({ status }: { status: SelectionDocument['indexStatus'] }) {
  switch (status) {
    case 'Indexed': return null;
    case 'Empty': return <Badge tone="warn">No text found in this file</Badge>;
    case 'Failed': return <Badge tone="warn">Could not be indexed</Badge>;
    case 'Skipped': return <Badge tone="warn">Skipped by the last refresh</Badge>;
    default: return <Badge>Not in the index yet</Badge>;
  }
}

export function DocumentRow({ corpusId, document, selected, onSelect, excerpt, hasWords, onRead, onError }: {
  corpusId: string;
  document: SelectionDocument;
  selected: boolean;
  onSelect: (selected: boolean) => void;
  /** Undefined until it has been read, and null when the text could not be. */
  excerpt: Excerpt | null | undefined;
  hasWords: boolean;
  onRead: () => void;
  onError: (e: unknown) => void;
}) {
  const [open, setOpen] = useState(false);
  const verdict = verdictOf(document.verdict);
  // The rules, or the corpora they choose from, were edited and have not run on it since.
  const rulesChanged = document.method === 'rule' && document.rule == null && !document.matchesNoRule;

  return (
    <li className="flex gap-2.5 border-t border-border px-3 py-2 first:border-t-0">
      <Checkbox
        className="mt-0.5"
        aria-label={`Select ${document.path}`}
        checked={selected}
        onCheckedChange={(checked) => onSelect(checked === true)}
      />
      <div className="min-w-0 flex-1">
        <div className="flex flex-wrap items-baseline gap-2">
          <span className="text-sm font-medium [overflow-wrap:anywhere]">{document.title}</span>
          <Badge tone={verdict.tone}>{verdict.label}</Badge>
          {document.changed && <Badge tone="warn">Changed since this decision</Badge>}
          {document.verdict === 'Include' && <IndexBadge status={document.indexStatus} />}
        </div>
        {document.title !== document.path && <div className="mono dim text-xs break-all">{document.path}</div>}
        <div className="dim text-xs [overflow-wrap:anywhere]">
          From {document.inputs.join(', ')}
          {document.method && ` · ${rulesChanged ? 'Decided before the rules or corpora changed' : decidedBy(document.method, document.actorName, document.rule)}`}
          {document.reason && `: ${document.reason}`}
        </div>
        {excerpt !== undefined && (
          <ExcerptText
            excerpt={excerpt}
            hasWords={hasWords}
            badged={document.verdict === 'Include' && document.indexStatus === 'Empty'}
          />
        )}
        <Button variant="ghost" size="sm" className="h-6 px-1.5 text-xs" aria-label={`Read ${document.path}`} onClick={onRead}>
          Read
        </Button>
        <Button
          variant="ghost"
          size="sm"
          className="h-6 px-1.5 text-xs"
          aria-expanded={open}
          aria-label={`History of ${document.path}`}
          onClick={() => setOpen(!open)}
        >
          History
        </Button>
        {/* Keyed on the decision, so an open history is read again after a new one. */}
        {open && (
          <History key={document.decidedUtc ?? ''} corpusId={corpusId} path={document.path} onError={onError} />
        )}
      </div>
    </li>
  );
}

function History({ corpusId, path, onError }: { corpusId: string; path: string; onError: (e: unknown) => void }) {
  const [entries, setEntries] = useState<SelectionHistoryEntry[] | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let current = true;
    api.selectionHistory(corpusId, path).then(
      (answer) => { if (current) setEntries(answer); },
      (e: unknown) => {
        if (!current) return;
        setFailed(true);
        onError(e);
      },
    );
    return () => { current = false; };
  }, [corpusId, path, onError]);

  if (failed) return <p className="dim m-0 text-xs">The history could not be read.</p>;
  if (!entries) return <Spinner />;
  if (entries.length === 0) return <p className="dim m-0 text-xs">Nothing has been decided yet.</p>;

  return (
    <>
    {entries.some((e) => e.rule != null) && <p className="dim m-0 mt-1 text-xs">Rule numbers are from the time of each decision.</p>}
    <ul className="dim m-0 mt-1 list-none border-l-2 border-border py-0 pl-2.5 text-xs">
      {entries.map((entry, i) => (
        <li key={i} className="[overflow-wrap:anywhere]">
          {localTime(entry.decidedUtc)} · {entry.verdict ? verdictOf(entry.verdict).label : 'Decision undone'} ·{' '}
          {decidedBy(entry.method, entry.actorName, entry.rule)}
          {entry.reason && `: ${entry.reason}`}
        </li>
      ))}
    </ul>
    </>
  );
}
