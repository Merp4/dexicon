import { useEffect, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { api, type EmbeddingModelInfo } from './api';
import { Button, ErrorBanner, Field, Input, Modal, Select, SelectItem, Spinner, formatBytes } from './ui';
import { sameModelName } from './lib/modelNames';
import { WorkspacePicker } from './WorkspacePicker';
import { suggestedOverlap, usableChunkTokens } from './chunkLimits';
import { DESCRIPTION_HINT, DESCRIPTION_MAX } from './description';

export function CreateCorpusModal({ onClose, onCreated }: { onClose: () => void; onCreated: () => Promise<void> }) {
  const [name, setName] = useState('');
  const [loadError, setLoadError] = useState<unknown>(null);
  const [description, setDescription] = useState('');
  const [path, setPath] = useState('');
  const [models, setModels] = useState<EmbeddingModelInfo[]>([]);
  const [model, setModel] = useState('');

  useEffect(() => {
    // The model belongs here, not only on the chunk set form. A corpus is born with a
    // set, and that set's model is the one thing about it that cannot be edited later,
    // because a different model is a different vector space. Leaving it out meant every
    // corpus made in this UI took the configured default, and changing it afterwards
    // meant building a second set and promoting it.
    api.listEmbeddingModels()
      .then((r) => {
        setModels(r.models);
        // The server's configured default, matched to what the provider actually lists
        // (`nomic-embed-text` there, `nomic-embed-text:latest` here).
        const configured = r.models.find((m) => sameModelName(m.name, r.configured));
        setModel(configured?.name ?? r.models[0]?.name ?? '');
      })
      .catch((e) => {
        // Said, rather than an empty picker that reads as a provider with no models. The
        // corpus can still be created, on the server's configured default.
        setModels([]);
        setLoadError(e);
      });
  }, []);

  const chosen = models.find((m) => m.name === model);
  const measured = chosen?.measured ?? null;

  const create = useMutation({
    mutationFn: async () => {
      await api.createCorpus({
        name,
        description: description || undefined,
        workspacePath: path || undefined,
        embeddingModel: model || undefined,
        // Only when the model has been measured. Sending a guess would pin a size into
        // the one property of a chunk set nobody can edit afterwards.
        chunkSize: measured ? usableChunkTokens(measured.recommendedChunkTokens) : undefined,
        chunkOverlap: measured ? suggestedOverlap(usableChunkTokens(measured.recommendedChunkTokens)) : undefined,
      });
      await onCreated();
    },
  });
  const busy = create.isPending;

  function submit(e: React.FormEvent) {
    e.preventDefault();
    setLoadError(null);
    create.mutate();
  }

  return (
    <Modal title="New corpus" onClose={onClose}>
      {/* `reset` also forgets a create that is still running, so it is called only to clear a failed one. */}
      <ErrorBanner error={create.error ?? loadError} onDismiss={() => { if (create.isError) create.reset(); setLoadError(null); }} />
      <form onSubmit={submit}>
        <Field label="Name" hint="Agents pass this to search_index, so keep it short and memorable. No colons.">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="api-repo" autoFocus />
        </Field>
        <Field
          label="Description"
          hint={DESCRIPTION_HINT}
        >
          <Input
            maxLength={DESCRIPTION_MAX}
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            placeholder="Architecture and .NET books: design trade-offs, not API reference"
          />
        </Field>
        <Field
          label="Embedding model"
          hint={
            'You cannot change this after the corpus is created. To use another model later, add a chunk set. ' +
            (measured
              ? (measured.maxInputChars != null
                  ? `Measured input limit ${measured.maxInputChars.toLocaleString()} characters`
                  : 'Measured: no limit found up to the largest size tested') +
                `${measured.charsPerToken ? ` · ${measured.charsPerToken} chars/token` : ''}` +
                ` · chunks of ${usableChunkTokens(measured.recommendedChunkTokens).toLocaleString()} tokens`
              : 'Run Test limits under Settings, Embedding models, to measure a model.')
          }
        >
          {models.length > 0 ? (
            <Select value={model} onValueChange={setModel}>
              {models.map((m) => (
                <SelectItem key={m.name} value={m.name}>
                  {m.name} ({formatBytes(m.sizeBytes)})
                  {m.measured ? ` · ${usableChunkTokens(m.measured.recommendedChunkTokens).toLocaleString()} tokens` : ''}
                </SelectItem>
              ))}
            </Select>
          ) : (
            <Input value={model} onChange={(e) => setModel(e.target.value)} placeholder="embeddinggemma" />
          )}
        </Field>

        <Field
          label="Folder (optional)"
          hint="This folder becomes the corpus's first source and uses its default filters. You can add more folders, or a repository's commit history, on the corpus page."
        >
          {/* The root here means no source yet, which is what the request sends for it, so
              the picker is told nothing is chosen rather than that the root is. */}
          <WorkspacePicker value={path || null} onChange={setPath} emptyText="No folder chosen. You can add sources later, from the corpus page." disabled={busy} />
        </Field>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={!name.trim() || busy}>
            {busy ? <Spinner /> : null} Create
          </Button>
        </div>
      </form>
    </Modal>
  );
}
