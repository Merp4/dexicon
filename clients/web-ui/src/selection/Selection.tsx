import { useEffect, useRef, useState } from 'react';
import { api, type Corpus, type SelectionView } from '../api';
import { Button, Chip, Spinner } from '../ui';
import { count } from '../lib/units';
import { SelectionDocuments } from './SelectionDocuments';
import { SelectionEditModal } from './SelectionEditModal';
import { useDocumentQuery, type DocumentFilters } from './useDocumentQuery';
import { VERDICT_FILTERS } from './verdicts';

/** A curated corpus on its page: what it chooses from, what has been decided, and the documents. */
export function SelectionPanel({ corpus, corpora, run, onRefresh, onSaved, onError }: {
  corpus: Corpus;
  corpora: Corpus[];
  /** Changes when a job on this corpus starts or ends, which is when verdicts and counts move. */
  run: string;
  onRefresh: () => void;
  onSaved: () => void;
  onError: (e: unknown) => void;
}) {
  const [view, setView] = useState<SelectionView | null>(null);
  const [failed, setFailed] = useState(false);
  const [changes, setChanges] = useState(0);
  const [editing, setEditing] = useState(false);
  const filters = useDocumentQuery();
  const generation = useRef(0);

  useEffect(() => {
    const mine = ++generation.current;
    api.selection(corpus.id).then(
      (answer) => {
        if (generation.current !== mine) return;
        setView(answer);
        setFailed(false);
      },
      (e: unknown) => {
        if (generation.current !== mine) return;
        setFailed(true);
        onError(e);
      },
    );
    return () => { generation.current += 1; };
  }, [corpus.id, run, changes, onError]);

  const readAgain = () => setChanges((n) => n + 1);

  /**
   * Shows the view that came back from a save or a decision, and reads it again: a job that ended while the request ran
   * can have changed the counts since.
   */
  const apply = (next: SelectionView) => {
    setView(next);
    readAgain();
  };

  return (
    <section className="card p-3.5" aria-label="Chosen documents">
      <div className="flex items-center gap-3">
        <h3 className="m-0 flex-1 text-sm font-semibold">Chosen documents</h3>
        {view && <Button size="sm" onClick={() => setEditing(true)}>Edit corpora and rules</Button>}
      </div>

      {!view ? (
        failed
          ? <p className="text-sm">The choice of documents could not be read. Reload the page to try again.</p>
          : <Spinner />
      ) : (
        <>
          <Summary view={view} filters={filters} onRefresh={onRefresh} />
          <SelectionDocuments
            corpusId={corpus.id}
            inputs={view.inputs}
            filters={filters}
            revision={`${run} ${changes}`}
            onDecided={apply}
            onDecideFailed={readAgain}
            onError={onError}
          />
        </>
      )}

      {view && editing && (
        <SelectionEditModal
          corpus={corpus}
          corpora={corpora}
          view={view}
          onClose={() => setEditing(false)}
          onSaved={(next) => {
            apply(next);
            // A corpus filter for a corpus no longer chosen would hide every document.
            filters.showOnly({});
            setEditing(false);
            onSaved();
          }}
        />
      )}
    </section>
  );
}

function Summary({ view, filters, onRefresh }: {
  view: SelectionView;
  filters: DocumentFilters;
  onRefresh: () => void;
}) {
  const { query, narrow, showOnly } = filters;
  const { toAdd, toRemove, changed } = view;

  const pending = [
    toAdd > 0 && `adds ${count(toAdd, 'document')}`,
    toRemove > 0 && `removes ${count(toRemove, 'document')}`,
  ].filter(Boolean).join(' and ');

  return (
    <div className="mt-2 text-sm">
      <p className="m-0 [overflow-wrap:anywhere]">Chosen from: {view.inputs.join(', ')}</p>
      <p className="mt-1 mb-2 [overflow-wrap:anywhere]">
        {view.criteria
          ? `What belongs: ${view.criteria}`
          : 'There is no description of what belongs here. Add one to help whoever reviews the documents.'}
      </p>

      <div role="group" aria-label="Show documents by verdict" className="flex flex-wrap gap-2">
        {VERDICT_FILTERS.filter((v) => v.key !== 'needsPerson' || view.counts[v.key] > 0 || query.verdict === v.key).map((v) => {
          const active = query.verdict === v.key;
          return (
            <Chip
              key={v.key}
              type="button"
              size="sm"
              active={active}
              // Alone, so the list holds as many documents as the count says.
              onClick={() => (active ? narrow({ verdict: '' }) : showOnly({ verdict: v.key }))}
            >
              {v.label} <span className="font-semibold">{view.counts[v.key].toLocaleString()}</span>
            </Chip>
          );
        })}
      </div>

      {view.rules.length === 0 && (
        <p className="mt-2 mb-0">
          There are no rules yet, so a refresh leaves out every document that a person has not included.
        </p>
      )}

      {pending && (
        <p className="mt-2 mb-0 flex flex-wrap items-center gap-2">
          <span role="status">The next refresh {pending}.</span>
          <Button size="sm" onClick={onRefresh}>Refresh now</Button>
        </p>
      )}

      {changed > 0 && (
        <p className="mt-2 mb-0 flex flex-wrap items-center gap-2">
          {count(changed, 'document')} changed after a person decided on {changed === 1 ? 'it' : 'them'}.
          <Button size="sm" onClick={() => showOnly({ changed: true })}>
            Show {changed === 1 ? 'it' : 'them'}
          </Button>
        </p>
      )}
    </div>
  );
}
