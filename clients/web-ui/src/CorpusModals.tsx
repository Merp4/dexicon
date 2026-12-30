import { useState } from 'react';
import { api, ApiError, type Corpus } from './api';
import { Badge, Button, ErrorBanner, Field, Input, Modal, Notice, Spinner } from './ui';
import { RefreshCw, RotateCcw, Trash2 } from 'lucide-react';
import { sourceName } from './lib/sources';
import { count, unitFor, unitOf } from './lib/units';
import { DESCRIPTION_MAX, DESCRIPTION_HINT } from './description';

export function DescriptionModal({ corpus, onClose, onSaved }: {
  corpus: Corpus;
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  // Taken once, when the dialog opens. The page reloads the corpus under an open dialog when a job ends, and
  // comparing with the newer value would send the older text back over it on a Save with nothing typed.
  const [stored] = useState(corpus.description ?? '');
  const [description, setDescription] = useState(stored);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  // Only a description stored through the API can be over the limit: the input stops typing at it.
  const tooLong = description !== stored && description.length > DESCRIPTION_MAX;

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    // Nothing typed, nothing sent: the input drops line breaks from a stored value, and saving what it
    // shows would rewrite a description nobody edited.
    if (description === stored) {
      onClose();
      return;
    }
    setBusy(true);
    setError(null);
    try {
      // An empty string clears it. A field left out would leave it as it is.
      await api.updateCorpus(corpus.id, { description });
      await onSaved();
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  }

  return (
    <Modal title={`Description of ${corpus.name}`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form onSubmit={submit}>
        <Field label="Description" hint={DESCRIPTION_HINT}>
          <Input
            maxLength={DESCRIPTION_MAX}
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            autoFocus
          />
        </Field>
        {tooLong && (
          <Notice tone="warn" className="text-xs">
            At most {DESCRIPTION_MAX} characters; this one is {description.length}.
          </Notice>
        )}
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose} disabled={busy}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy || tooLong}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

export function RemoveSourceModal({ corpus, source, onClose, onRemoved }: {
  corpus: Corpus;
  source: Corpus['sources'][number];
  onClose: () => void;
  onRemoved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const where = sourceName(source);
  // An upload source holds documents, not files in a folder.
  const unit = (n: number) => source.kind === 'upload' ? (n === 1 ? 'document' : 'documents') : unitOf(source, n);

  return (
    <Modal title={`Remove ${where}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      {/* No typed confirmation, unlike deleting a corpus: a folder is recoverable by adding
          it back, and the cost of getting it wrong is a reindex rather than an index that no
          longer exists. Uploaded documents are not: they are deleted unless another corpus
          holds them, and uploading them again is the way back. Say what it costs and take one
          click. */}
      <p className="mt-0 text-sm">
        {source.fileCount
          ? `Its ${source.fileCount.toLocaleString()} ${unit(source.fileCount)} ${source.fileCount === 1 ? 'leaves' : 'leave'} the index immediately, in every chunk set of ${corpus.name}.`
          : `It has no indexed ${unit(0)}, so nothing leaves the index.`}
        {source.kind === 'upload'
          // Its files are the corpus's attachments of uploaded documents, not files in a folder.
          ? ' The uploaded documents are deleted unless another corpus uses them. If you upload one again, this source is created again.'
          : ' The folder on disk is not changed. If you add it again, all of it is indexed again.'}
      </p>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button
          variant="danger"
          disabled={busy}
          onClick={async () => {
            setBusy(true);
            setError(null);
            try { await api.removeSource(corpus.id, source.id); await onRemoved(); }
            catch (e) {
              // Gone already, removed by another request. The list is read again, which is what the
              // person wanted to see.
              if (e instanceof ApiError && e.status === 404) { await onRemoved(); return; }
              setError(e);
              setBusy(false);
            }
          }}
        >
          <Trash2 />
          {busy ? 'Removing…' : 'Remove source'}
        </Button>
      </div>
    </Modal>
  );
}

export function DeleteCorpusModal({ corpus, onClose, onDeleted }: { corpus: Corpus; onClose: () => void; onDeleted: () => Promise<void> }) {
  const [error, setError] = useState<unknown>(null);
  const [typed, setTyped] = useState('');

  // Every set's, because deleting the corpus deletes all of them. `corpus.chunkCount` is
  // the default set's alone, so a corpus cut two ways under-stated what this destroys.
  const sets = corpus.chunkSets;
  const chunks = sets.reduce((n, s) => n + s.chunkCount, 0);

  return (
    <Modal title={`Delete ${corpus.name}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        This deletes {count(chunks, 'chunk')}
        {sets.length > 1 && ` across its ${sets.length} chunk sets`} from the vector store and removes the corpus from
        the catalogue. Files on disk are not changed. To get the corpus back, you would have to index everything again.
        {corpus.sources.some((s) => s.kind === 'upload')
          && ' Uploaded documents that no other corpus holds are deleted; upload them again to restore them.'}
      </p>
      {/* Typing the name, because this destroys an index that may have taken an hour. */}
      <Field label={`Type "${corpus.name}" to confirm`}>
        <Input className="font-mono" value={typed} onChange={(e) => setTyped(e.target.value)} autoFocus />
      </Field>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button variant="danger"
          disabled={typed !== corpus.name}
          onClick={async () => {
            setError(null);
            try { await api.deleteCorpus(corpus.id); await onDeleted(); } catch (e) { setError(e); }
          }}
        >
          <Trash2 />
          Delete permanently
        </Button>
      </div>
    </Modal>
  );
}

/**
 * What a full reindex is about to do, before it does it.
 *
 * It sat one click from Refresh with nothing between them, and the two are not
 * comparable: Refresh embeds what moved, this embeds everything. On the largest corpus
 * here that is 177,536 chunks against a normal refresh's none.
 *
 * Nothing is lost by running it, so there is no name to type — this asks about cost, not
 * about damage. What it does carry is the two routes people actually want when they reach
 * for it, because neither is this button: a different model needs a new chunk set, and new
 * or changed files need Refresh.
 */
export function FullReindexModal({
  corpus,
  onClose,
  onShowChunkSets,
  finalFocus,
}: {
  corpus: Corpus;
  onClose: () => void;
  /** Close this and open the chunk sets, which is where a model change is made. */
  onShowChunkSets: () => void;
  /** Where focus goes when this closes; see Modal. */
  finalFocus: () => HTMLElement | null;
}) {
  const [error, setError] = useState<unknown>(null);
  const [queueing, setQueueing] = useState(false);

  // Every set, because the job names no chunk set and the indexer then runs each of them.
  // A corpus cut two ways costs both, which is not visible anywhere else on this screen.
  //
  // Chunks sum honestly: a chunk belongs to exactly one set. Files do NOT —
  // `corpus.fileCount` is the DEFAULT set's, by design, because that is what an
  // unqualified search reaches, and a file indexed in two sets is one file. So the total
  // here is chunks, and files are named per set, where the number means something.
  //
  // It is what the catalogue holds NOW, not a plan. A pending row has no chunks yet, a
  // failed one keeps the count it last had, and a file that changed will produce a
  // different number this time. The API has no planned figure to ask for, so the wording
  // says what this is — "it holds N chunks today" — rather than promising the work.
  const sets = corpus.chunkSets;
  const chunks = sets.reduce((n, s) => n + s.chunkCount, 0);

  // Failures are per (set, file) too, so the same file can appear in both. Counted, not
  // called files, once there is more than one set to conflate.
  const failed = sets.reduce((n, s) => n + s.failedCount, 0);

  // A git-history corpus counts commits and a mixed one counts documents. The rest of
  // this screen already says so; a hardcoded "files" here would contradict the row above
  // it.
  const unit = unitFor(corpus.sources, failed);

  const run = async (full: boolean) => {
    setQueueing(true);
    setError(null);
    try {
      await api.reindex(corpus.id, full);
      onClose();
    } catch (e) {
      setError(e);
      setQueueing(false);
    }
  };

  return (
    <Modal title={`Full reindex of ${corpus.name}?`} onClose={onClose} width={560} finalFocus={finalFocus}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        Every {unitFor(corpus.sources, 1)} is read again, even if it has not changed, and embedded again if its text
        can be read, in{' '}
        {sets.length === 1 ? 'this corpus’s chunk set' : <>each of this corpus’s {sets.length} chunk sets</>}.
        The corpus holds <strong>{chunks.toLocaleString()}</strong> {chunks === 1 ? 'chunk' : 'chunks'} today.
        Embedding takes most of the time.
      </p>

      <p className="text-sm">
        A {unitFor(corpus.sources, 1)} that is now excluded, too large, empty, encrypted or corrupt is not embedded, and is
        removed from search.
      </p>

      <p className="text-sm">
        You can keep searching while this runs. Each {unitFor(corpus.sources, 1)} is missing from search while it is
        being replaced. If embedding fails or the job is interrupted at that point, it stays missing until it is
        indexed again.
      </p>

      {/* The settings it will apply. They are set per chunk set and nowhere near this
          button, so a reindex was run to pick up a change without any way to see, here,
          what the change was. */}
      <div className="card p-3 grid gap-1.5 text-xs">
        <div className="dim">The reindex uses the current settings of each chunk set:</div>
        {sets.map((s) => (
          <div key={s.id} className="flex flex-wrap items-baseline gap-2">
            <span className="mono font-semibold">{corpus.name}:{s.name}</span>
            {s.isDefault && <Badge tone="accent">default</Badge>}
            <span className="mono dim">{s.embeddingModel}</span>
            <span className="dim">
              {s.chunkSize} / {s.chunkOverlap} overlap · {s.fileCount.toLocaleString()}{' '}
              {unitFor(corpus.sources, s.fileCount)} · {count(s.chunkCount, 'chunk')}
            </span>
          </div>
        ))}
        <div className="dim">To change these settings, open Chunk sets. Saving a change there indexes that set again, so you do not need a full reindex as well.</div>
      </div>

      {failed > 0 && (
        <Notice tone="warn">
          {sets.length === 1 ? (
            <>{failed.toLocaleString()} {unit} failed last time.</>
          ) : (
            // Per (set, file), so one that failed in both sets is counted twice. Calling
            // that a count of documents would overstate how much is wrong.
            <>{failed.toLocaleString()} failures across {sets.length} chunk sets.
              A {unitFor(corpus.sources, 1)} that failed in several sets is counted once for each.</>
          )}{' '}
          A full reindex retries them. Refresh retries failures that may be temporary, such as embedding
          errors and timeouts, but not files that cannot be read (encrypted or corrupt).
        </Notice>
      )}

      <Notice tone="accent">
        <strong>To switch to another embedding model, add a chunk set.</strong> A full reindex keeps the
        current model. The new set is built alongside this one and replaces it as the default when you
        promote it.{' '}
        <button type="button" className="underline underline-offset-2" onClick={onShowChunkSets}>
          Open Chunk sets
        </button>
        .
      </Notice>

      <div className="mt-4 flex flex-wrap justify-end gap-2">
        <Button onClick={onClose} autoFocus>Cancel</Button>
        <Button disabled={queueing} onClick={() => void run(false)}>
          <RefreshCw />
          Refresh instead
        </Button>
        <Button variant="danger" disabled={queueing} onClick={() => void run(true)}>
          {queueing ? <Spinner /> : <RotateCcw />}
          Reindex everything
        </Button>
      </div>
    </Modal>
  );
}
