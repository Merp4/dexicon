import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Button, ErrorBanner, Field, Input, Modal, Notice, Spinner } from './ui';

/** A new name for a corpus or a key. */
export function RenameModal({ title, current, warning, save, onClose, onSaved }: {
  title: string;
  current: string;
  warning?: string;
  save: (to: string) => Promise<unknown>;
  onClose: () => void;
  onSaved: (to: string) => Promise<void>;
}) {
  // Taken once: the list or page behind the dialog can reload while it is open.
  const [stored] = useState(current);
  const [name, setName] = useState(current);
  const to = name.trim();
  const rename = useMutation({ mutationFn: async () => { await save(to); await onSaved(to); } });
  const busy = rename.isPending;

  function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!to || to === stored) return;
    rename.mutate();
  }

  return (
    <Modal title={title} onClose={onClose}>
      <ErrorBanner error={rename.error} onDismiss={rename.reset} />
      <form onSubmit={submit}>
        <Field label="New name">
          <Input value={name} maxLength={200} onChange={(e) => setName(e.target.value)} autoFocus />
        </Field>
        {warning && <Notice tone="warn" className="text-xs">{warning}</Notice>}
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose} disabled={busy}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy || !to || to === stored}>
            {busy ? <Spinner /> : null} Rename
          </Button>
        </div>
      </form>
    </Modal>
  );
}
