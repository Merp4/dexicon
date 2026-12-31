import { Fragment, useCallback, useEffect, useId, useRef, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import {
  api,
  ApiError,
  getToken,
  type ChunkSet,
  type Corpus,
  type EmbeddingModelInfo,
  type EmbeddingProviderInfo,
  type ModelCapabilities,
  type ModelPullEvent,
} from './api';
import {
  Badge, Button, CheckField, CopyButton, Empty, ErrorBanner, Field, Input, Modal, Notice, Section, Segmented,
  Select, SelectItem, Spinner, formatBytes, localTime, relativeTime, stateTone,
} from './ui';
import { ChevronRight, Trash2, TriangleAlert } from 'lucide-react';
import { cn } from 'cn';
import { count, unitFor } from './lib/units';
import { CompareSetsModal } from './CompareSets';
import { suggestedOverlap, usableChunkTokens } from './chunkLimits';
import { sameModelName } from './lib/modelNames';

/**
 * A confirmation the app draws itself.
 *
 * The two destructive actions on this screen used `window.confirm`, which paints a dialog
 * the page has no say over: it ignores the theme, so a dark UI produced a white box; it
 * puts the destructive action wherever the browser likes rather than where every other
 * dialog here puts it; and after the second one a browser offers to suppress further
 * dialogs for the session, at which point deleting a chunk set stops asking at all.
 *
 * `tone="primary"` is for a change that is reversible but not local: promoting a set
 * changes what every search of the corpus returns, and is undone by promoting back.
 */
function ConfirmModal({
  title,
  confirmLabel,
  onConfirm,
  onClose,
  tone = 'danger',
  children,
}: {
  title: string;
  confirmLabel: string;
  onConfirm: () => void;
  onClose: () => void;
  tone?: 'danger' | 'primary';
  children: React.ReactNode;
}) {
  return (
    <Modal title={title} onClose={onClose}>
      <p className="mt-0 text-sm">{children}</p>
      <div className="mt-4 flex justify-end gap-2">
        <Button onClick={onClose}>Cancel</Button>
        <Button variant={tone} onClick={onConfirm}>
          {tone === 'danger' && <Trash2 />}
          {confirmLabel}
        </Button>
      </div>
    </Modal>
  );
}

/**
 * A corpus's chunk sets, as a disclosure: one line naming the set search uses, the full list
 * when opened.
 *
 * The screen exists to make the SAFE migration obvious and the unsafe one awkward.
 * Adding a set never touches what search returns; promoting it does, once, and only
 * when it is complete. So "Add" is an ordinary button and "Promote" is the one that
 * announces what it is about to change.
 *
 * It sat under the file list, which put which model a corpus uses 5.8 screens down on a
 * 1,834-file corpus. Now it sits near the top of the page, and opening it is the caller's
 * state so the page can remember it and the reindex dialog can open it. Collapsed must not
 * hide work in progress, so a set that is building, pending or failed shows in the line too.
 */
export function ChunkSetsPanel({
  corpus,
  onChanged,
  open,
  onOpenChange,
}: {
  corpus: Corpus;
  onChanged: () => void;
  open: boolean;
  onOpenChange: (open: boolean) => void;
}) {
  const listId = useId();
  const [adding, setAdding] = useState(false);
  const [editing, setEditing] = useState<ChunkSet | null>(null);
  const [deleting, setDeleting] = useState<ChunkSet | null>(null);
  const [promoting, setPromoting] = useState<ChunkSet | null>(null);
  const [comparingId, setComparingId] = useState<string | null>(null);
  // Kept here and not read from the mutation, which holds only the latest call's error: an action on one set can
  // still be running when an action on another starts.
  const [error, setError] = useState<unknown>(null);
  const act = useMutation({
    mutationFn: ({ run }: { id: string; run: () => Promise<unknown> }) => run(),
    onMutate: () => setError(null),
    onSuccess: () => onChanged(),
    onError: (e) => {
      setError(e);
      // The set is gone (404), or it was kept without its vectors because it became the default or the
      // only set meanwhile (409). The list shows what it showed before the request, so it is read again.
      if (e instanceof ApiError && (e.status === 404 || e.status === 409)) onChanged();
    },
  });
  const busy = act.isPending ? act.variables.id : null;

  const searched = corpus.chunkSets.find((s) => s.isDefault) ?? corpus.chunkSets[0];
  // Looked up in the list as it is now, so the dialog follows a refresh and closes when its set is deleted or becomes the default.
  const comparing = corpus.chunkSets.find((s) => s.id === comparingId && s !== searched);
  const comparingGone = comparingId !== null && !comparing;
  // Forgotten once closed that way, or the dialog would open again if the set stopped being the default.
  useEffect(() => { if (comparingGone) setComparingId(null); }, [comparingGone]);
  const others = corpus.chunkSets.length - (searched ? 1 : 0);
  const needsAttention = corpus.chunkSets.filter(
    (s) => s !== searched && (s.state !== 'ready' || s.pendingCount > 0 || s.failedCount > 0),
  );

  return (
    <div>
      <div className="flex justify-between items-center gap-3">
        <button
          type="button"
          aria-expanded={open}
          aria-controls={listId}
          onClick={() => onOpenChange(!open)}
          className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 rounded-sm text-left outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
        >
          <ChevronRight
            aria-hidden
            className={cn('size-4 shrink-0 transition-transform', open && 'rotate-90')}
          />
          {/* The `{' '}` between parts is for the button's accessible name, which is its
              text run together: the gaps here are flex gaps, which are visual only, so a
              screen reader heard "Chunk setsdocs:default". A space between flex items
              is not rendered, so the layout is unchanged. */}
          <strong className="text-sm">Chunk sets</strong>{' '}
          {open ? (
            <span className="dim text-xs">Each set has its own embedding model and chunk settings. Search uses the default set.</span>
          ) : (
            searched && (
              <span className="dim text-xs flex flex-wrap items-center gap-x-1.5 gap-y-1">
                <span className="mono text-foreground">{corpus.name}:{searched.name}</span>{' '}
                <span>
                  {searched.embeddingModel} ({searched.embeddingDimensions}d) · {searched.chunkSize} / {searched.chunkOverlap}
                  {' · '}{count(searched.chunkCount, 'chunk')}
                </span>{' '}
                <Badge tone={stateTone(searched.state)}>{searched.state}</Badge>
                {searched.pendingCount > 0 && (
                  <>{' '}<Badge tone="warn">{searched.pendingCount.toLocaleString()} pending</Badge></>
                )}
                {searched.failedCount > 0 && <>{' '}<Badge tone="danger">{searched.failedCount} failed</Badge></>}
                {others > 0 && <>{' '}<span>+{others} more</span></>}
                {needsAttention.map((s) => (
                  <Fragment key={s.id}>
                    {' '}
                    <Badge
                      // The tone the open list gives the same set, so unavailable and degraded
                      // stay red; ready with work still pending is a warning.
                      tone={s.failedCount > 0 ? 'danger' : s.state !== 'ready' ? stateTone(s.state) : 'warn'}
                    >
                      {s.name}: {s.state}
                      {s.pendingCount > 0 && `, ${s.pendingCount.toLocaleString()} pending`}
                      {s.failedCount > 0 && `, ${s.failedCount} failed`}
                    </Badge>
                  </Fragment>
                ))}
              </span>
            )
          )}
        </button>
        <Button className="shrink-0" onClick={() => setAdding(true)}>+ Add set</Button>
      </div>

      {/* Outside the list, so an action that fails after the list is closed still says so. */}
      {error != null && (
        <div className="mt-2.5">
          <ErrorBanner error={error} onDismiss={() => setError(null)} />
        </div>
      )}

      <div id={listId} hidden={!open} className="mt-2.5">
      <div className="grid gap-2">
        {corpus.chunkSets.map((set) => (
          <div key={set.id} className="card py-3 px-3.5">
            <div className="flex flex-wrap justify-between gap-4 items-start">
              {/* Grows and shrinks from 16rem, so a description wraps inside it. Sized by its
                  content, a one-line description pushed a non-default set's four buttons
                  onto a row of their own. */}
              <div className="min-w-0 flex-1 basis-64">
                <div className="flex items-center gap-2 flex-wrap">
                  <span className="mono font-semibold">
                    {corpus.name}:{set.name}
                  </span>
                  {set.isDefault && <Badge tone="accent">default</Badge>}
                  <Badge tone={stateTone(set.state)}>{set.state}</Badge>
                  {set.pendingCount > 0 && (
                    <Badge tone="warn">
                      {set.pendingCount.toLocaleString()} pending
                    </Badge>
                  )}
                  {set.failedCount > 0 && <Badge tone="danger">{set.failedCount} failed</Badge>}
                </div>

                {set.description && (
                  <p className="dim mt-1 mx-0 mb-0 text-xs">{set.description}</p>
                )}

                <div className="dim text-xs mt-1.5">
                  <span className="mono">{set.embeddingProvider}/{set.embeddingModel}</span>{' '}
                  ({set.embeddingDimensions} dimensions) ·{' '}
                  {set.chunkSize} tokens / {set.chunkOverlap} overlap · {set.boundaryMode}
                  {set.unitAware && ' · unit-aware'}
                  {set.sentenceAware && ' · sentence-aware'}
                  {set.headingContext && ' · heading context'}
                  {set.titleContext && ' · title context'}
                </div>

                <div className="dim text-xs mt-1">
                  {set.fileCount.toLocaleString()} {unitFor(corpus.sources, set.fileCount)} · {count(set.chunkCount, 'chunk')} ·{' '}
                  <span title={set.lastIndexedUtc ? localTime(set.lastIndexedUtc) : undefined}>
                    {set.lastIndexedUtc ? `indexed ${relativeTime(set.lastIndexedUtc)}` : 'not indexed yet'}
                  </span>
                </div>
              </div>

              <div className="flex flex-wrap gap-1.5">
                <CopyButton text={`${corpus.name}:${set.name}`} label="Copy name" />
                <Button onClick={() => setEditing(set)}>Edit</Button>

                {searched && set !== searched && (
                  <Button
                    disabled={set.chunkCount === 0}
                    title={set.chunkCount === 0 ? 'Nothing is indexed in this set yet' : `Search this set and ${searched.name} with one query`}
                    onClick={() => setComparingId(set.id)}
                  >
                    Compare
                  </Button>
                )}

                {!set.isDefault && (
                  <Button
                    // The server decides. It leaves a null field out of its JSON, so no reason arrives as undefined.
                    disabled={busy === set.id || !!set.promoteBlocker}
                    // Disabled while work is outstanding, with the reason written below the buttons: a disabled button
                    // takes no pointer events, so its title is never shown.
                    title="Make this the set that search uses"
                    onClick={() => setPromoting(set)}
                  >
                    {busy === set.id ? <Spinner /> : 'Promote'}
                  </Button>
                )}

                {!set.isDefault && corpus.chunkSets.length > 1 && (
                  <Button
                    variant="danger"
                    disabled={busy === set.id}
                    onClick={() => setDeleting(set)}
                  >
                    <Trash2 />
                    Delete
                  </Button>
                )}
              </div>
            </div>
            {!set.isDefault && set.promoteBlocker && (
              <p className="dim m-0 mt-2 text-xs wrap-anywhere">Promote is not available yet. {set.promoteBlocker}</p>
            )}
          </div>
        ))}
      </div>
      </div>

      {deleting && (
        <ConfirmModal
          title={`Delete ${corpus.name}:${deleting.name}?`}
          confirmLabel="Delete chunk set"
          onClose={() => setDeleting(null)}
          onConfirm={() => {
            const set = deleting;
            setDeleting(null);
            act.mutate({ id: set.id, run: () => api.deleteChunkSet(corpus.id, set.id) });
          }}
        >
          This deletes {count(deleting.chunkCount, 'chunk')} from the vector store. The
          other sets of {corpus.name} are not changed. To get this set back, add a set with the
          same settings.
        </ConfirmModal>
      )}

      {/* It was one click with no question, and it changes what every search of the
          corpus returns, including the agents' over MCP. */}
      {promoting && (
        <ConfirmModal
          title={`Search ${corpus.name} with ${promoting.name}?`}
          confirmLabel="Promote"
          tone="primary"
          onClose={() => setPromoting(null)}
          onConfirm={() => {
            const set = promoting;
            setPromoting(null);
            act.mutate({ id: set.id, run: () => api.promoteChunkSet(corpus.id, set.id) });
          }}
        >
          Searches of {corpus.name} will use {corpus.name}:{promoting.name} ({promoting.embeddingModel},{' '}
          {count(promoting.chunkCount, 'chunk')})
          {searched && searched.id !== promoting.id && (
            <> instead of {corpus.name}:{searched.name} ({searched.embeddingModel})</>
          )}
          . Both sets are kept. Promote {searched?.name ?? 'the other'} again to switch back.
        </ConfirmModal>
      )}

      {comparing && searched && (
        <CompareSetsModal corpus={corpus} current={searched} candidate={comparing} onClose={() => setComparingId(null)} />
      )}

      {adding && (
        <ChunkSetModal
          corpus={corpus}
          onClose={() => setAdding(false)}
          onSaved={() => {
            setAdding(false);
            onChanged();
          }}
        />
      )}

      {editing && (
        <ChunkSetModal
          corpus={corpus}
          existing={editing}
          onClose={() => setEditing(null)}
          onSaved={() => {
            setEditing(null);
            onChanged();
          }}
        />
      )}
    </div>
  );
}

function ChunkSetModal({
  corpus,
  existing,
  onClose,
  onSaved,
}: {
  corpus: Corpus;
  existing?: ChunkSet;
  onClose: () => void;
  onSaved: () => void;
}) {
  // Inherit from the default set, so "the same but finer" is two edits rather than six.
  const template = existing ?? corpus.chunkSets.find((s) => s.isDefault) ?? corpus.chunkSets[0];

  const [name, setName] = useState(existing?.name ?? '');
  const [description, setDescription] = useState(existing?.description ?? '');
  const [provider, setProvider] = useState(template?.embeddingProvider ?? 'ollama');
  const [model, setModel] = useState(template?.embeddingModel ?? '');
  const [chunkSize, setChunkSize] = useState(template?.chunkSize ?? 768);
  const [chunkOverlap, setChunkOverlap] = useState(template?.chunkOverlap ?? 100);
  const [boundaryMode, setBoundaryMode] = useState(template?.boundaryMode ?? 'language-aware');
  const [pattern, setPattern] = useState(template?.customBoundaryPattern ?? '');
  const [unitAware, setUnitAware] = useState(template?.unitAware ?? false);
  const [sentenceAware, setSentenceAware] = useState(template?.sentenceAware ?? false);
  const [headingContext, setHeadingContext] = useState(template?.headingContext ?? false);
  // Null is a set made before the option existed: off for that set, and on for a new one that copies it.
  const [titleContext, setTitleContext] = useState(template?.titleContext ?? !existing);

  // Whether the chunk size on screen is still ours to move. The moment someone types a
  // size they have made a decision, and a later model change must not quietly undo it.
  const [sizeIsOurs, setSizeIsOurs] = useState(!existing);

  const [providers, setProviders] = useState<EmbeddingProviderInfo[]>([]);
  const [models, setModels] = useState<EmbeddingModelInfo[]>([]);

  useEffect(() => {
    api.listEmbeddingProviders().then((r) => setProviders(r.providers)).catch(() => setProviders([]));
  }, []);

  useEffect(() => {
    // Best effort, and per provider: a picker is nicer than a text box, but a backend
    // being unreachable must not stop someone editing chunk settings that have nothing
    // to do with it.
    api
      .listEmbeddingModels(provider)
      .then((r) => {
        setModels(r.models);
        // The catalogue stores `nomic-embed-text`; the provider lists the same model as
        // `nomic-embed-text:latest`. Adopt the provider's spelling, or the picker holds a
        // value that is none of its own options and shows nothing at all.
        setModel((current) => r.models.find((m) => sameModelName(m.name, current))?.name ?? current);
      })
      .catch(() => setModels([]));
  }, [provider]);

  const save = useMutation({
    mutationFn: async () => {
      if (existing) {
        // Only what was changed. A set stored before a rule existed (a size over 8,192) can then be saved
        // after editing its description, and a save that changes nothing re-chunks nothing.
        const changed = <T,>(next: T, was: T): T | undefined => (next === was ? undefined : next);
        await api.updateChunkSet(corpus.id, existing.id, {
          description: changed(description, existing.description ?? ''),
          chunkSize: changed(chunkSize, existing.chunkSize),
          chunkOverlap: changed(chunkOverlap, existing.chunkOverlap),
          boundaryMode: changed(boundaryMode, existing.boundaryMode),
          customBoundaryPattern:
            boundaryMode === 'custom' ? changed(pattern, existing.customBoundaryPattern ?? '') : undefined,
          unitAware: changed(unitAware, existing.unitAware),
          sentenceAware: changed(sentenceAware, existing.sentenceAware),
          headingContext: changed(headingContext, existing.headingContext),
          titleContext: changed(titleContext, existing.titleContext ?? false),
        });
      } else {
        await api.createChunkSet(corpus.id, {
          name,
          description,
          embeddingProvider: provider,
          embeddingModel: model,
          chunkSize,
          chunkOverlap,
          boundaryMode,
          customBoundaryPattern: boundaryMode === 'custom' ? pattern : null,
          unitAware,
          sentenceAware,
          headingContext,
          titleContext,
        });
      }
      onSaved();
    },
  });
  const saving = save.isPending;

  const chosenProvider = providers.find((p) => p.name === provider);
  const chosenModel = models.find((m) => sameModelName(m.name, model));
  const measured = chosenModel?.measured ?? null;
  const takesTitle = chosenModel?.documentTemplate.includes('{title}');

  // What this model was measured to accept, in the same unit the field is in. The chunker
  // budgets characters at a flat 4 per token, so that is the conversion that decides
  // whether a chunk fits, not the model's real ratio, which is why a model measured at
  // 2.8 can truncate a chunk the field says is well inside its limit.
  const limitInFieldTokens =
    measured?.maxInputChars != null ? Math.floor(measured.maxInputChars / 4) : null;
  const overLimit = limitInFieldTokens != null && chunkSize > limitInFieldTokens;

  useEffect(() => {
    // React to the model, but only while the size is still a suggestion. A model that has
    // never been probed has nothing to suggest, so the field keeps the inherited value
    // rather than snapping to a guess.
    if (!sizeIsOurs || existing || !measured) return;
    const size = usableChunkTokens(measured.recommendedChunkTokens);
    setChunkSize(size);
    setChunkOverlap(suggestedOverlap(size));
  }, [measured, sizeIsOurs, existing]);

  return (
    <Modal title={existing ? `Edit ${corpus.name}:${existing.name}` : 'Add a chunk set'} onClose={onClose} width={620}>
      <ErrorBanner error={save.error} onDismiss={save.reset} />

      {!existing && (
        <Field label="Name" hint="To search this set, use corpus:name. The name cannot contain a colon.">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="fine" autoFocus />
        </Field>
      )}

      <Field label="Description" hint="Optional. What this chunk set is for.">
        <Input value={description} onChange={(e) => setDescription(e.target.value)} />
      </Field>

      {!existing && providers.length > 0 && (
        <Field label="Provider" hint="The service that creates the embeddings. Its credentials are set in the server configuration.">
          <Select value={provider} onValueChange={setProvider}>
            {providers.map((p) => (
              <SelectItem key={p.name} value={p.name} disabled={!p.configured}>
                {p.name} ({p.kind}){p.configured ? '' : ' (not configured)'}
              </SelectItem>
            ))}
          </Select>
        </Field>
      )}

      {!existing && chosenProvider?.detail && (
        <Notice tone="warn" className="-mt-2 mb-3.5 text-xs">
          {chosenProvider.detail}
        </Notice>
      )}

      {!existing && (
        <Field
          label="Embedding model"
          hint="You cannot change this after the set is created. To use another model, add a new set."
        >
          {models.length > 0 ? (
            <Select value={model} onValueChange={setModel} placeholder="Choose a model">
              {model && !models.some((m) => sameModelName(m.name, model)) && (
                <SelectItem value={model}>{model}</SelectItem>
              )}
              {models.map((m) => (
                <SelectItem key={m.name} value={m.name}>
                  {m.name} ({formatBytes(m.sizeBytes)}){m.inUse ? ' · in use' : ''}
                </SelectItem>
              ))}
            </Select>
          ) : (
            <Input value={model} onChange={(e) => setModel(e.target.value)} />
          )}
        </Field>
      )}

      {existing && (
        <p className="dim text-xs mt-0">
          <span className="mono">{existing.embeddingProvider}/{existing.embeddingModel}</span> cannot be changed
          for this set. To use another model or provider, add a set with it and promote that set once it has finished building.
        </p>
      )}

      <div className="grid grid-cols-2 gap-3">
        <Field
          label="Chunk size (tokens)"
          hint={
            measured
              ? `${chosenModel?.name.split(':')[0]}: ` +
                (measured.maxInputChars != null
                  ? `measured input limit ${measured.maxInputChars.toLocaleString()} characters`
                  : 'no limit found up to the largest size tested') +
                `${measured.charsPerToken ? ` · ${measured.charsPerToken} chars/token` : ''}` +
                ` · suggested ${usableChunkTokens(measured.recommendedChunkTokens).toLocaleString()}`
              : 'Estimated at four characters per token. Run Test limits under Settings, Embedding models, to measure this model.'
          }
        >
          <Input
            type="number"
            value={chunkSize}
            min={64}
            max={8192}
            aria-invalid={overLimit || undefined}
            onChange={(e) => {
              // Typed, so it is theirs now.
              setSizeIsOurs(false);
              setChunkSize(Number(e.target.value));
            }}
          />
        </Field>
        <Field label="Overlap (tokens)" hint="Must be smaller than the chunk size.">
          <Input
            type="number"
            value={chunkOverlap}
            min={0}
            onChange={(e) => setChunkOverlap(Number(e.target.value))}
          />
        </Field>
      </div>

      {/* The failure this exists to prevent: a model that returns a perfectly good
          vector for the part it read, so the rest of every chunk is in no index and
          nothing reports a problem. */}
      {overLimit && (
        <Notice tone="warn" className="-mt-2 mb-3.5">
          {chosenModel?.name.split(':')[0]} accepts about{' '}
          {measured?.maxInputChars?.toLocaleString()} characters, roughly{' '}
          {limitInFieldTokens?.toLocaleString()} at four characters per token. At {chunkSize.toLocaleString()},{' '}
          {measured?.truncatesSilently
            ? 'it drops the end of every full chunk without an error.'
            : 'it rejects full chunks.'}
        </Notice>
      )}

      <Field label="Boundary mode" hint="Where to split the text. Each chunk ends at the last boundary of this kind that fits in the chunk size. If there is none, or the chunk would be too short, it is split at the chunk size.">
        <Select value={boundaryMode} onValueChange={setBoundaryMode}>
          <SelectItem value="language-aware">language-aware — member and declaration boundaries</SelectItem>
          <SelectItem value="blank-line">blank-line — paragraphs</SelectItem>
          <SelectItem value="none">none — size only</SelectItem>
          <SelectItem value="custom">custom — your own regex</SelectItem>
        </Select>
      </Field>

      {boundaryMode === 'custom' && (
        <Field label="Boundary pattern" hint="A .NET regular expression, matched against each line. You cannot save one that is not valid.">
          <Input className="mono" value={pattern} onChange={(e) => setPattern(e.target.value)} placeholder="^## " />
        </Field>
      )}

      <Section title="Structure">
        <CheckField
          checked={headingContext}
          onChange={setHeadingContext}
          label="Heading context"
          hint="For Markdown files, include the section headings when each chunk is embedded, so that a search for the section's topic can find it. The stored text does not change."
        />
        <CheckField
          checked={titleContext}
          onChange={setTitleContext}
          label="Title context"
          hint={
            'Include the title of the file when each chunk is embedded. The title is the file name for PDF, Word, '
            + 'PowerPoint, EPUB, HTML and notebook files, and the path for other files. Commit history has no titles. The stored '
            + 'text does not change.'
            + (takesTitle === false
              ? ` It has no effect with ${chosenModel?.name.split(':')[0]}, because the framing of that model (under Settings, Embedding models) does not contain {title}.`
              : '')
          }
        />
        <CheckField
          checked={unitAware}
          onChange={setUnitAware}
          label="Unit-aware boundaries"
          hint="Start a new chunk at each page of a PDF, chapter of an EPUB or slide of a PowerPoint file."
        />
        <CheckField
          checked={sentenceAware}
          onChange={setSentenceAware}
          label="Sentence-aware splitting"
          hint="When a single line is longer than the chunk size, split it at the end of a sentence where possible."
        />
      </Section>

      <div className="flex justify-between items-center mt-4">
        <span className="dim text-xs max-w-[380px]">
          {existing
            ? 'If you change a chunking setting, this set is indexed again. Other sets are not affected.'
            : 'The new set is built in the background. Search keeps using the current default set until you promote the new one.'}
        </span>
        <div className="flex gap-2">
          <Button onClick={onClose}>Cancel</Button>
          <Button
            variant="primary"
            disabled={saving || (!existing && name.trim().length === 0)}
            onClick={() => save.mutate()}
          >
            {saving ? <Spinner /> : existing ? 'Save' : 'Add set'}
          </Button>
        </div>
      </div>
    </Modal>
  );
}


/**
 * Model management.
 *
 * Pulls are gigabytes and minutes, so progress streams rather than the page hanging on
 * a request. Deletion is guarded server-side, since a model a chunk set embeds with
 * cannot be removed, and the reason is shown here rather than discovered by trying.
 */
export function ModelsView() {
  const [providers, setProviders] = useState<EmbeddingProviderInfo[]>([]);
  const [provider, setProvider] = useState<string>('');
  // The provider new corpora are created against. `configured` below is a model name and the
  // server answers with the same one for every provider, so it names the default model only
  // under this one.
  const [defaultProvider, setDefaultProvider] = useState<string>('');
  const [models, setModels] = useState<EmbeddingModelInfo[]>([]);
  const [managed, setManaged] = useState(true);
  const [configured, setConfigured] = useState('');
  const [note, setNote] = useState<string | undefined>();
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<unknown>(null);

  const [pullName, setPullName] = useState('');
  const [pull, setPull] = useState<ModelPullEvent | null>(null);

  const [probing, setProbing] = useState<string | null>(null);

  // Seconds the probe has been running, and the handle to stop it. A spinner that never
  // ends and never says how long it has been going is indistinguishable from a hang, and
  // this one can legitimately take a minute: it embeds two dozen inputs, and the embedding
  // service answers indexing first.
  const [probeSeconds, setProbeSeconds] = useState(0);
  const probeAbort = useRef<AbortController | null>(null);
  const [probed, setProbed] = useState<Record<string, ModelCapabilities>>({});
  const [editingProfile, setEditingProfile] = useState<EmbeddingModelInfo | null>(null);
  const [removing, setRemoving] = useState<string | null>(null);

  // The models are listed for a provider, so without the providers there is nothing to wait for.
  const [noProviders, setNoProviders] = useState(false);
  const loadProviders = useCallback(() => {
    setNoProviders(false);
    setError(null);
    api
      .listEmbeddingProviders()
      .then((r) => {
        setProviders(r.providers);
        setDefaultProvider(r.default);
        setProvider((current) => current || r.default);
      })
      .catch((e) => {
        setError(e);
        setNoProviders(true);
      });
  }, []);
  useEffect(() => { loadProviders(); }, [loadProviders]);

  // The provider whose models are on screen, and whether the last list asked for could not be read at all.
  const listedFor = useRef<string | null>(null);
  const [noList, setNoList] = useState(false);
  // The provider selected now. A pull or a measurement reads the list again with the one it started with.
  const selected = useRef(provider);
  selected.current = provider;

  const refresh = async (name = provider) => {
    if (!name) return;
    try {
      const r = await api.listEmbeddingModels(name);
      // A late answer for another provider changes nothing on screen.
      if (selected.current !== name) return;
      listedFor.current = name;
      setNoList(false);
      setModels(r.models);
      setManaged(r.managed);
      setConfigured(r.configured);
      setNote(r.note ?? undefined);
      setError(null);
    } catch (e) {
      if (selected.current !== name) return;
      setError(e);
      // A list already read for this provider stays on screen, under the error.
      if (listedFor.current !== name) {
        listedFor.current = null;
        setModels([]);
        setNoList(true);
      }
    } finally {
      if (selected.current === name) setLoading(false);
    }
  };

  useEffect(() => {
    if (!provider) return;
    // One provider's failure is not shown under another while that one is read.
    if (noList) {
      setNoList(false);
      setLoading(true);
    }
    void refresh(provider);
  }, [provider]);

  const startPull = async () => {
    const model = pullName.trim();
    if (!model) return;

    setPull({ model, status: 'starting' });
    setError(null);

    try {
      // fetch rather than EventSource: EventSource cannot send an Authorization header,
      // and the token deliberately does not live in a cookie.
      const response = await fetch('/api/embedding-models/pull', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${getToken() ?? ''}` },
        body: JSON.stringify({ model, provider }),
      });

      if (!response.ok || !response.body) throw new Error(`Pull failed: ${response.status}`);

      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = '';

      for (;;) {
        const { done, value } = await reader.read();
        if (done) break;

        buffer += decoder.decode(value, { stream: true });
        const frames = buffer.split('\n\n');
        buffer = frames.pop() ?? '';

        for (const frame of frames) {
          const line = frame.split('\n').find((l) => l.startsWith('data: '));
          if (!line) continue;
          const event = JSON.parse(line.slice(6)) as ModelPullEvent;
          // Thrown, so a failed pull keeps the typed name and skips the reload below, which
          // clears the error.
          if (event.error) throw new Error(event.error);
          setPull(event);
        }
      }

      setPullName('');
      await refresh();
    } catch (e) {
      setError(e);
    } finally {
      setTimeout(() => setPull(null), 2000);
    }
  };

  const probe = async (model: string) => {
    const abort = new AbortController();
    probeAbort.current = abort;
    setProbing(model);
    setProbeSeconds(0);
    setError(null);

    const ticking = setInterval(() => setProbeSeconds((s) => s + 1), 1000);

    try {
      const capabilities = await api.probeEmbeddingModel(model, provider, abort.signal);
      setProbed((all) => ({ ...all, [model]: capabilities }));

      // The probe is now SAVED, so the row itself changes: a model that said
      // "dimensions unknown until first use" knows them, and the chunk set form can
      // suggest a size. Without re-reading, the card below the panel kept describing an
      // unmeasured model until someone happened to reload.
      await refresh();
    } catch (e) {
      // Stopping something you started is not an error to report back to you.
      if (!abort.signal.aborted) setError(e);
    } finally {
      clearInterval(ticking);
      probeAbort.current = null;
      setProbing(null);
    }
  };

  const remove = async (model: string) => {
    setRemoving(null);
    try {
      await api.deleteEmbeddingModel(model, provider);
      await refresh();
    } catch (e) {
      setError(e);
    }
  };

  const current = providers.find((p) => p.name === provider);

  // A new corpus is created against the default provider and the configured model together.
  // Ollama lists `embeddinggemma:latest` where the configuration says `embeddinggemma`.
  const isDefaultForNewCorpora = (name: string) => provider === defaultProvider && sameModelName(name, configured);

  return (
    <div className="grid gap-4">
      <div>
        <h1 className="m-0 text-lg">Embedding models</h1>
        <p className="dim mt-1 mx-0 mb-0 text-sm">
          Each chunk set uses one provider and one model. You cannot change the model of an existing set. To use
          another model, add a new set.
        </p>
      </div>

      <ErrorBanner error={error} onDismiss={() => setError(null)} />

      {/* Picking a provider is one-of-N, so it is the control the app uses for that
          everywhere else. As a row of buttons it was N tab stops with no arrow keys, and
          the current one was marked by an inline style rather than by being selected —
          nothing announced which of them was in force. */}
      {providers.length > 1 && (
        <Segmented
          className="justify-self-start"
          label="Embedding provider"
          value={provider}
          onChange={setProvider}
          options={providers.map((p) => ({
            value: p.name,
            title: p.detail ?? `${p.kind}${p.managed ? ', models can be pulled' : ', models are set in the configuration'}`,
            label: (
              <span className="flex items-center gap-1">
                {p.name}
                {!p.configured && (
                  <>
                    <TriangleAlert aria-hidden className="size-3 text-[var(--warn-text)]" />
                    <span className="sr-only">not configured</span>
                  </>
                )}
              </span>
            ),
          }))}
        />
      )}

      {current?.detail && (
        <Notice tone="warn">
          {current.detail}
          <p className="dim mt-1 mx-0 mb-0 text-xs">
            Credentials come from the environment. A chunk set records only which provider to use.
          </p>
        </Notice>
      )}

      {managed && (
        <div className="card py-3.5 px-4">
          <Field
            label="Pull a model"
            hint="The name of an Ollama model, such as mxbai-embed-large. The download can be from several hundred megabytes to a few gigabytes."
          >
            <div className="flex gap-2">
              <Input
                value={pullName}
                onChange={(e) => setPullName(e.target.value)}
                placeholder="mxbai-embed-large"
                disabled={pull !== null}
                onKeyDown={(e) => e.key === 'Enter' && void startPull()}
              />
              <Button variant="primary" disabled={pull !== null || !pullName.trim()} onClick={() => void startPull()}>
                {pull ? <Spinner /> : 'Pull'}
              </Button>
            </div>
          </Field>

          {pull && (
            <div className="mt-1.5">
              <div className="flex justify-between text-xs">
                <span className="mono">{pull.model}</span>
                <span className="dim">
                  {pull.status}
                  {pull.total ? ` · ${formatBytes(pull.completed ?? 0)} / ${formatBytes(pull.total)}` : ''}
                </span>
              </div>
              <div
                role="progressbar"
                aria-label={`Pulling ${pull.model}`}
                aria-valuemin={0}
                aria-valuemax={100}
                aria-valuenow={Math.round(pull.percent ?? 0)}
                className="h-2 border border-[var(--border)] bg-muted rounded-sm mt-1 overflow-hidden"
              >
                <div
                  className={cn(
                    'h-full transition-[width] duration-200 ease-linear',
                    pull.done ? 'bg-[var(--ok)]' : 'bg-[var(--accent)]',
                  )}
                  // The one thing that genuinely belongs inline: a live percentage cannot
                  // be a class without generating a class per percent.
                  style={{ width: `${pull.percent ?? 0}%` }}
                />
              </div>
            </div>
          )}
        </div>
      )}

      {removing && (
        <ConfirmModal
          title={`Delete ${removing}?`}
          confirmLabel="Delete model"
          onClose={() => setRemoving(null)}
          onConfirm={() => void remove(removing)}
        >
          This deletes the files of the model to free disk space. The index is not affected. To use the model
          again, you have to download it again.
        </ConfirmModal>
      )}

      {editingProfile && (
        <FramingModal
          provider={provider}
          model={editingProfile}
          onClose={() => setEditingProfile(null)}
          onSaved={async () => {
            setEditingProfile(null);
            await refresh();
          }}
        />
      )}

      {note && <Notice tone="warn">{note}</Notice>}

      {noProviders ? (
        <Empty
          title="The models could not be loaded"
          hint="Check that Dexicon is running, then try again."
          action={<Button onClick={loadProviders}>Try again</Button>}
        />
      ) : loading ? (
        <Empty title="Loading…" />
      ) : noList ? (
        <Empty
          title="The models could not be loaded"
          hint="Check that the embedding provider is running, then try again."
          action={<Button onClick={() => { setNoList(false); setLoading(true); void refresh(); }}>Try again</Button>}
        />
      ) : (
        <div className="card p-0 overflow-hidden">
          {/* `i &&`, because a border above the first row draws a line immediately under
              the top of the card. */}
          {models.map((m, i) => {
            const caps = probed[m.name];
            return (
              <div key={m.name} className={cn('py-3 px-4', i && 'border-t border-border')}>
                {/* Wrapping, because the card clips: at phone width the three actions
                    sat outside `overflow-hidden` and Delete could not be reached at all. */}
                <div className="flex flex-wrap justify-between items-center gap-4">
                  <div className="min-w-0">
                    <div className="flex items-center gap-2 flex-wrap">
                      <span className="mono font-semibold">{m.name}</span>
                      {m.inUse && <Badge tone="accent">in use</Badge>}
                      {isDefaultForNewCorpora(m.name) && <Badge tone="ok">default for new corpora</Badge>}
                    </div>
                    <div className="dim text-xs mt-1">
                      {m.sizeBytes > 0 ? formatBytes(m.sizeBytes) : provider}
                      {m.dimensions ? ` · ${m.dimensions} dimensions` : ' · dimensions unknown until first use'}
                    </div>

                    {/* Framing is the setting nobody thinks to ask about and the one that
                        silently costs recall, so it is stated on every row rather than
                        hidden behind the editor. */}
                    <div className="text-xs mt-1">
                      {m.templateOrigin === 'none' ? (
                        <span className="text-[var(--warn-text)]">
                          no framing for this model; text is embedded unchanged
                        </span>
                      ) : (
                        <span className="dim">
                          <span className="mono">{m.queryTemplate}</span>
                          {m.templateOrigin === 'builtin' && ' · built-in default'}
                          {m.templateOrigin === 'configured' && ' · configured here'}
                        </span>
                      )}
                    </div>
                  </div>

                  <div className="flex flex-wrap gap-1.5">
                    <Button
                      title="How text is wrapped before it is embedded"
                      onClick={() => setEditingProfile(m)}
                    >
                      Framing
                    </Button>

                    {probing === m.name ? (
                      <Button
                        title="Stop measuring"
                        onClick={() => probeAbort.current?.abort()}
                      >
                        <Spinner />
                        Stop ({probeSeconds}s)
                      </Button>
                    ) : (
                      <Button
                        disabled={probing !== null}
                        title="Measure how much text this model accepts. Nothing is indexed"
                        onClick={() => void probe(m.name)}
                      >
                        Test limits
                      </Button>
                    )}

                    {managed && (
                      <Button
                        variant="danger"
                        disabled={m.inUse}
                        title={m.inUse ? 'A chunk set uses this model. Delete or replace that set first.' : 'Remove from Ollama'}
                        onClick={() => setRemoving(m.name)}
                      >
                        <Trash2 />
                        Delete
                      </Button>
                    )}
                  </div>
                </div>

                {caps && (
                  <div
                    className={cn(
                      'card mt-2.5 px-3 py-2.5 text-xs',
                      // Silent truncation is the whole reason to run a probe: a model that
                      // drops the end of every chunk without saying so.
                      caps.truncatesSilently &&
                        'border-[color-mix(in_oklab,var(--warn)_45%,transparent)]',
                    )}
                  >
                    <div className="flex gap-5 flex-wrap">
                      <span>
                        <strong>{caps.dimensions}</strong> dimensions
                      </span>
                      <span>
                        {caps.maxInputChars ? (
                          <>accepts <strong>{caps.maxInputChars.toLocaleString()}</strong> chars</>
                        ) : (
                          'no limit found up to the largest size tested'
                        )}
                      </span>
                      <span>
                        suggested chunk size <strong>{usableChunkTokens(caps.recommendedChunkTokens).toLocaleString()}</strong> tokens
                      </span>
                      {/* The number that makes the one above mean anything. The chunker
                          budgets in characters at a flat 4 per token; this is what this
                          model actually does, so a gap between them is the size of the
                          error in every "tokens" figure on this screen. */}
                      {caps.charsPerToken != null && (
                        <span>
                          measured <strong>{caps.charsPerToken}</strong> chars/token
                          {Math.abs(caps.charsPerToken - 4) >= 0.5 && (
                            <span className="dim"> · the chunker assumes 4</span>
                          )}
                        </span>
                      )}
                      {caps.truncatesSilently && <Badge tone="warn">cuts long text without an error</Badge>}
                    </div>
                    <p className="dim mt-1.5 mx-0 mb-0">{caps.summary}</p>
                    <p className="dim mt-1 mx-0 mb-0 text-xs">
                      {caps.embedCalls} embed calls, {(caps.tookMs / 1000).toFixed(1)}s. Nothing was indexed.
                    </p>
                  </div>
                )}
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}

/**
 * The task framing for one model.
 *
 * Most embedding models are trained with an instruction wrapped around the input and
 * retrieve measurably worse without it, and nothing fails, so the only symptom is a
 * worse ranking. Built-in defaults cover the models this build knows; this is how you
 * correct one, or configure a model released after it.
 */
function FramingModal({
  provider,
  model,
  onClose,
  onSaved,
}: {
  provider: string;
  model: EmbeddingModelInfo;
  onClose: () => void;
  onSaved: () => void;
}) {
  const [documentTemplate, setDocumentTemplate] = useState(model.documentTemplate);
  const [queryTemplate, setQueryTemplate] = useState(model.queryTemplate);
  const [notes, setNotes] = useState('');
  // What the server answered, kept to show before closing: the chunk sets it queued, or the note of a save that queued none.
  const [saved, setSaved] = useState<{ reindexing: string[]; note?: string | null } | null>(null);

  const valid =
    documentTemplate.includes('{text}') && queryTemplate.includes('{text}') && !queryTemplate.includes('{title}');

  const save = useMutation({
    mutationFn: () => api.saveModelProfile({
      provider,
      model: model.name,
      documentTemplate,
      queryTemplate,
      notes: notes || undefined,
    }),
    // Shown before closing: re-indexing is a consequence people should see coming. A save that queued
    // nothing carries a note only when the templates were already the saved ones, and closing without it
    // leaves the click unanswered. The note of a save that queued sets repeats the list, so it is not shown.
    onSuccess: (r) => {
      if (r.reindexing.length > 0 || r.note) setSaved({ reindexing: r.reindexing, note: r.note });
      else onSaved();
    },
  });
  const saving = save.isPending;

  return (
    <Modal title={`Framing: ${model.name}`} onClose={onClose} width={620}>
      <ErrorBanner error={save.error} onDismiss={save.reset} />

      {saved ? (
        <div>
          {saved.reindexing.length > 0 ? (
            <>
              <p className="text-sm">
                Saved. {saved.reindexing.length} chunk set{saved.reindexing.length === 1 ? ' is' : 's are'} being indexed again, because
                the new framing changes their embeddings:
              </p>
              <ul className="mono text-sm">
                {saved.reindexing.map((s) => <li key={s}>{s}</li>)}
              </ul>
            </>
          ) : (
            <p className="text-sm">Saved. {saved.note}</p>
          )}
          <div className="flex justify-end">
            <Button variant="primary" onClick={onSaved}>Done</Button>
          </div>
        </div>
      ) : (
        <>
          <p className="dim text-sm mt-0">
            {model.templateOrigin === 'none' && 'This model has no framing: text is embedded exactly as it is. '}
            {model.templateOrigin === 'builtin' && 'Currently using a built-in default. Saving overrides it. '}
            {model.templateOrigin === 'configured' && 'Configured here. '}
            Put <span className="mono">{'{text}'}</span> where the content goes. To embed the content unchanged, use only <span className="mono">{'{text}'}</span>.
            In the indexed text, <span className="mono">{'{title}'}</span> is replaced by the title of the file in chunk sets with title
            context on. In other chunk sets, and for commit history, it is replaced by the word <span className="mono">none</span>.
          </p>

          <Field label="Indexed text" hint="Applied to every chunk as it is indexed.">
            <Input
              className="mono"
              value={documentTemplate}
              onChange={(e) => setDocumentTemplate(e.target.value)}
              placeholder="search_document: {text}"
            />
          </Field>

          <Field label="Search queries" hint="Applied to the query before it is embedded.">
            <Input
              className="mono"
              value={queryTemplate}
              onChange={(e) => setQueryTemplate(e.target.value)}
              placeholder="search_query: {text}"
            />
          </Field>

          <Field label="Notes" hint="Optional. Where these values came from.">
            <Input value={notes} onChange={(e) => setNotes(e.target.value)} placeholder="from the model card" />
          </Field>

          {!valid && (
            <Notice tone="warn" className="mb-3.5 text-xs">
              {queryTemplate.includes('{title}') ? (
                <>A query has no title, so <span className="mono">{'{title}'}</span> can only be in the indexed text.</>
              ) : (
                <>
                  Both templates must contain <span className="mono">{'{text}'}</span>. Without it, every input would
                  be embedded as the same text.
                </>
              )}
            </Notice>
          )}

          {model.inUse && (
            <p className="dim text-xs">
              This model is in use. If you change either template, every chunk set that uses it is indexed again.
            </p>
          )}

          <div className="flex gap-2 justify-end mt-4">
            <Button onClick={onClose}>Cancel</Button>
            <Button variant="primary" disabled={saving || !valid} onClick={() => save.mutate()}>
              {saving ? <Spinner /> : 'Save'}
            </Button>
          </div>
        </>
      )}
    </Modal>
  );
}
