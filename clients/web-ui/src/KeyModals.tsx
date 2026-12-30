import { useState } from 'react';
import { api, type Corpus, type TokenSummary, type CorpusReach } from './api';
import {
  Button,
  Chip,
  ErrorBanner,
  Field,
  Input,
  Modal,
  Notice,
  Segmented,
  Select,
  SelectItem,
  Spinner,
  localTime,
  relativeTime,
} from './ui';
import { Check } from 'lucide-react';

/**
 * Revoking a key, asked first. It was one click on a red button with no question, and
 * nothing on this screen can undo it: the agent holding the key is locked out on its next
 * call and needs a new key.
 */
export function RevokeTokenModal({ token, onClose, onRevoked }: {
  token: TokenSummary;
  onClose: () => void;
  onRevoked: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return (
    <Modal title={`Revoke ${token.name}?`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <p className="mt-0 text-sm">
        {token.lastUsedUtc
          ? <span title={localTime(token.lastUsedUtc)}>{`It was last used ${relativeTime(token.lastUsedUtc)}. `}</span>
          : 'It has never been used. '}
        Anything using this key is refused on its next call. A revoked key cannot be restored: create a
        new key for the agent.
      </p>
      <div className="flex gap-2 justify-end">
        <Button onClick={onClose}>Cancel</Button>
        <Button
          variant="danger"
          disabled={busy}
          onClick={async () => {
            setBusy(true);
            setError(null);
            try { await api.revokeToken(token.id); await onRevoked(); }
            catch (e) { setError(e); setBusy(false); }
          }}
        >
          {busy ? 'Revoking…' : 'Revoke key'}
        </Button>
      </div>
    </Modal>
  );
}

/** A key's scopes, from the stored form the API sends: "search,ingest". */
export function scopesOf(t: TokenSummary): string[] {
  return t.scopes.split(',').map((s) => s.trim()).filter(Boolean);
}

/** The scopes a key can hold, and what each lets its agent do. */
const KEY_SCOPES: { id: string; does: string }[] = [
  { id: 'search', does: 'search and read the corpora the key reaches' },
  {
    id: 'ingest',
    does: 'queue a reindex (index_refresh) and add or attach documents over the API. '
      + 'Detaching a document needs destroy, as does replacing one by sending different content under its name',
  },
  {
    id: 'configure',
    does: 'create corpora and add or change their folders and filters (list_folders, '
      + 'configure_corpus, configure_source). It cannot remove a corpus or a source. A narrower filter, limit or history setting does remove files or '
      + 'commits from the index, and you are not asked first',
  },
  {
    id: 'configure-with-approval',
    does: 'ask for the same changes as configure. Each one waits for your decision under Approvals, and nothing changes '
      + 'until you approve it. list_folders needs no approval, so the agent can see the names of the mounted folders',
  },
  {
    id: 'propose',
    does: 'request removal of a source, chunk set, document or corpus (propose_removal). '
      + 'Each request waits for your decision under Approvals. The key does not need configure for this',
  },
  {
    id: 'destroy',
    does: 'detach an uploaded document from a corpus over the API, or (with ingest) replace it by sending different '
      + 'content under its name; the old document is deleted when no other corpus holds it. '
      + 'You are not asked first. '
      + 'A key cannot remove sources, chunk sets or corpora. With propose, it can ask you to remove them. '
      + 'The key does not need ingest to detach a document',
  },
];

function ScopeField({ value, onChange }: { value: string[]; onChange: (scopes: string[]) => void }) {
  // A key holds one of the two configure scopes: picking one drops the other.
  const other: Record<string, string> = { configure: 'configure-with-approval', 'configure-with-approval': 'configure' };
  const toggle = (s: string) => onChange(value.includes(s)
    ? value.filter((x) => x !== s)
    : [...value.filter((x) => x !== other[s]), s]);

  return (
    <Field label="Scopes" hint="Administration needs the admin password and cannot be given to a key.">
      <div className="flex gap-1.5 flex-wrap">
        {KEY_SCOPES.map(({ id }) => (
          <Chip key={id} type="button" active={value.includes(id)} onClick={() => toggle(id)}>
            {value.includes(id) && <Check />}
            {id}
          </Chip>
        ))}
      </div>
      <ul className="text-xs text-muted-foreground m-0 pl-4">
        {KEY_SCOPES.map(({ id, does }) => <li key={id}><strong>{id}</strong>: {does}.</li>)}
      </ul>
      {/* What the corpus mapping cannot limit: a folder no corpus reads becomes readable
          once the agent adds it to one it reaches. */}
      {value.includes('configure') && (
        <Notice tone="warn">
          With configure, the agent can add any mounted folder to any corpus that it can reach, including one that it creates. Limiting the
          key to certain corpora does not limit which folders it can add. Any key with search that can reach that
          corpus can then search those folders, including this key if you also tick search.
        </Notice>
      )}
      {/* Detaching and replacing a document happen with no one deciding. */}
      {value.includes('destroy') && (
        <Notice tone="warn">
          With destroy, the agent can detach any document from the corpora it can reach, without asking you first. If
          the key also has ingest, it can replace a document in the same way. A document that no other corpus uses
          is then deleted. To restore it, upload the file again.
        </Notice>
      )}
    </Field>
  );
}

/**
 * What a key may do, replaced outright as the mapping is. The server drops its cached
 * principals, so a scope removed is refused on the agent's next call.
 */
export function ScopesModal({ token, onClose, onSaved }: {
  token: TokenSummary;
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [scopes, setScopes] = useState<string[]>(() => scopesOf(token));
  const [busy, setBusy] = useState(false);

  return (
    <Modal title={`What ${token.name} can do`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          try { await api.setTokenScopes(token.id, scopes); await onSaved(); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <ScopeField value={scopes} onChange={setScopes} />
        <p className="dim text-xs mt-3 mb-0">
          {scopes.length === 0
            ? 'A key needs at least one scope. To stop a key working, revoke it.'
            : 'A removed scope is refused on the agent\'s next call. Tools from an added scope appear after the agent\'s client reconnects.'}
        </p>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={scopes.length === 0 || busy}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

/**
 * Which corpora a key reaches: every corpus, or only the ones ticked.
 *
 * The choice is its own control, and nothing ticked is not a way to say "every corpus". A key
 * restricted to nothing reaches nothing, which is what it is left with when the corpus it was
 * restricted to is removed.
 */
function CorpusReachField({ corpora, all, picked, onAll, onPicked }: {
  corpora: Corpus[];
  all: boolean;
  picked: string[];
  onAll: (all: boolean) => void;
  onPicked: (picked: string[]) => void;
}) {
  return (
    <>
      <Segmented
        label="Corpora this key reaches"
        value={all ? 'all' : 'some'}
        onChange={(v) => onAll(v === 'all')}
        options={[
          { value: 'all', label: 'Every corpus', title: 'Includes corpora created later' },
          { value: 'some', label: 'Only these', title: 'Only the corpora ticked below' },
        ]}
      />

      {all ? (
        <p className="dim text-xs mt-3 mb-0">Includes corpora created later.</p>
      ) : (
        <>
          {corpora.length === 0 ? (
            <p className="dim text-xs mt-3 mb-0">No corpora yet.</p>
          ) : (
            <div className="flex gap-1.5 flex-wrap mt-3">
              {corpora.map((c) => (
                <Chip
                  key={c.id}
                  type="button"
                  active={picked.includes(c.id)}
                  onClick={() => onPicked(
                    picked.includes(c.id) ? picked.filter((x) => x !== c.id) : [...picked, c.id])}
                >
                  {picked.includes(c.id) && <Check />}
                  {c.name}
                </Chip>
              ))}
            </div>
          )}
          <p className="dim text-xs mt-3 mb-0">
            {picked.length === 0
              ? 'Nothing is ticked, so this key reaches no corpus.'
              : `${picked.length} of ${corpora.length} corpora. Corpora created later are not included.`}
          </p>
        </>
      )}
    </>
  );
}

const reachOf = (all: boolean, picked: string[]): CorpusReach => all ? { all: true } : { all: false, corpusIds: picked };

/**
 * Which corpora a key may reach.
 *
 * Replaces the reach outright rather than patching it, because the whole set of ticks is
 * edited at once and a partial update would need a way to say "leave that one alone" that
 * is indistinguishable from "untick it".
 */
export function CorpusMappingModal({ token, corpora, onClose, onSaved }: {
  token: TokenSummary;
  corpora: Corpus[];
  onClose: () => void;
  onSaved: () => Promise<void>;
}) {
  const [error, setError] = useState<unknown>(null);
  const [all, setAll] = useState(token.allCorpora);
  const [picked, setPicked] = useState<string[]>(token.corpusIds);
  const [busy, setBusy] = useState(false);

  return (
    <Modal title={`What ${token.name} can reach`} onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          try { await api.setTokenCorpora(token.id, reachOf(all, picked)); await onSaved(); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <CorpusReachField corpora={corpora} all={all} picked={picked} onAll={setAll} onPicked={setPicked} />
        <p className="dim text-xs mt-1 mb-0">The agent sees the change on its next call.</p>

        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}

export function CreateTokenModal({ onClose, onCreated, corpora }: {
  onClose: () => void;
  onCreated: (t: Awaited<ReturnType<typeof api.createToken>>) => Promise<void>;
  corpora: Corpus[];
}) {
  const [error, setError] = useState<unknown>(null);
  const [name, setName] = useState('');
  const [scopes, setScopes] = useState<string[]>(['search']);
  const [all, setAll] = useState(true);
  const [picked, setPicked] = useState<string[]>([]);
  const [expiresInDays, setExpiresInDays] = useState('0');
  const [busy, setBusy] = useState(false);

  // Restricted to nothing is a state a key reaches when its corpus is removed. Issuing one that
  // way is a key that cannot do anything, so it is not offered.
  const reachesNothing = !all && picked.length === 0;

  return (
    <Modal title="New key" onClose={onClose}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          setError(null);
          // 0, the choice of no expiry, is left out of the request.
          try { await onCreated(await api.createToken(name, scopes, reachOf(all, picked), Number(expiresInDays) || undefined)); }
          catch (err) { setError(err); setBusy(false); }
        }}
      >
        <Field label="Name" hint="Which agent this is for. It appears in Search history and in the server log.">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="claude-code" autoFocus />
        </Field>
        <ScopeField value={scopes} onChange={setScopes} />
        <Field
          label="Corpora"
          hint="The corpora this key can reach. You can change this later without creating a new key."
        >
          {corpora.length === 0 ? (
            <p className="dim text-xs m-0">No corpora yet. The key will reach every corpus you create.</p>
          ) : (
            <CorpusReachField corpora={corpora} all={all} picked={picked} onAll={setAll} onPicked={setPicked} />
          )}
        </Field>
        <Field label="Expires" hint="The key stops working after this time. You cannot change it later.">
          <Select className="w-auto" value={expiresInDays} onValueChange={setExpiresInDays} aria-label="Expires">
            <SelectItem value="0">Never</SelectItem>
            <SelectItem value="7">In 7 days</SelectItem>
            <SelectItem value="30">In 30 days</SelectItem>
            <SelectItem value="90">In 90 days</SelectItem>
            <SelectItem value="365">In 1 year</SelectItem>
          </Select>
        </Field>
        <div className="flex gap-2 justify-end mt-4">
          <Button type="button" onClick={onClose}>Cancel</Button>
          <Button
            variant="primary"
            type="submit"
            disabled={!name.trim() || scopes.length === 0 || reachesNothing || busy}
            title={reachesNothing ? 'Tick a corpus, or choose every corpus' : undefined}
          >
            {busy ? <Spinner /> : null} Create
          </Button>
        </div>
      </form>
    </Modal>
  );
}
