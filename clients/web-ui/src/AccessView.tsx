import { useCallback, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import {
  getApiCorporaOptions,
  getApiCorporaQueryKey,
  getApiTokensOptions,
  getApiTokensQueryKey,
} from './generated/@tanstack/react-query.gen';
import { readAgain, useReportError } from './query';
import { api, type TokenSummary } from './api';
import { Badge, Button, CopyButton, Empty, Modal, Notice, Spinner, localTime, relativeTime } from './ui';
import { Plus } from 'lucide-react';
import { cn } from 'cn';
import { NO_TOKENS, NO_CORPORA } from './lists';
import { RenameModal } from './RenameModal';
import { RevokeTokenModal, ScopesModal, CorpusMappingModal, CreateTokenModal, scopesOf } from './KeyModals';

// A button held back this way can still take the focus a closing dialog gives back, which a disabled one cannot.
const HELD = 'aria-disabled:cursor-default aria-disabled:opacity-50';

// ── Access ──────────────────────────────────────────────────────────────────

export function AccessView({ onError }: { onError: (e: unknown) => void }) {
  const queryClient = useQueryClient();
  const tokensQuery = useQuery(getApiTokensOptions());
  // Needed to render a mapping as names rather than ids, and to offer the ticks.
  const corporaQuery = useQuery(getApiCorporaOptions());
  const tokens = tokensQuery.data ?? NO_TOKENS;
  const corpora = corporaQuery.data ?? NO_CORPORA;
  // Both, so a key is not drawn with an id where its corpus's name is about to arrive.
  // The corpus list only supplies names, so a retry of one that failed leaves the keys on screen.
  const loaded = tokensQuery.data !== undefined
    && (corporaQuery.data !== undefined || corporaQuery.errorUpdateCount > 0);
  // A failed first load of the keys ends the wait, and this visit keeps saying so while it tries the load again.
  const failed = tokensQuery.data === undefined && tokensQuery.isFetchedAfterMount && tokensQuery.errorUpdateCount > 0;
  // The scope and corpus dialogs copy a key's values and save them whole, so they open only from a list that has
  // been read since this screen was opened and is not being read again.
  const current = tokensQuery.isFetchedAfterMount && !tokensQuery.isFetching && !tokensQuery.isError;
  // The corpus dialog's ticks come from the corpus list.
  const canMap = current && corporaQuery.data !== undefined;
  // A failed corpus list is reported by the shell's banner.
  useReportError(tokensQuery, onError);
  const [creating, setCreating] = useState(false);
  const [mapping, setMapping] = useState<TokenSummary | null>(null);
  const [scoping, setScoping] = useState<TokenSummary | null>(null);
  const [revoking, setRevoking] = useState<TokenSummary | null>(null);
  const [renamingKey, setRenamingKey] = useState<TokenSummary | null>(null);
  const [issued, setIssued] = useState<Awaited<ReturnType<typeof api.createToken>> | null>(null);

  const load = useCallback(async () => {
    await Promise.all([
      readAgain(queryClient, getApiTokensQueryKey()),
      readAgain(queryClient, getApiCorporaQueryKey()),
    ]);
  }, [queryClient]);

  const nameOf = useCallback(
    (id: string) => corpora.find((c) => c.id === id)?.name ?? id,
    [corpora],
  );

  const active = tokens.filter((t) => !t.revokedUtc);
  const revoked = tokens.filter((t) => t.revokedUtc);

  return (
    <div className="grid gap-5">
      <h1 className="m-0 text-lg">Access</h1>

      <section>
        <div className="flex justify-between items-center mb-3">
          <h2 className="mt-0 mx-0 mb-0 text-base">API keys</h2>
          <Button variant="primary" onClick={() => setCreating(true)}><Plus />New key</Button>
        </div>

        {failed ? (
          <Empty
            title="The keys could not be loaded"
            hint="Check that Dexicon is running, then try again."
            action={(
              <Button
                disabled={tokensQuery.isFetching}
                onClick={() => {
                  onError(null);
                  void tokensQuery.refetch();
                  if (corporaQuery.data === undefined) void corporaQuery.refetch();
                }}
              >
                Try again
              </Button>
            )}
          />
        ) : !loaded ? (
          <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
        ) : tokens.length === 0 ? (
          <Empty title="No keys" hint="A key is how an agent authenticates. Create one per agent, then choose what it can reach." />
        ) : (
          <>
            {active.length === 0 ? (
              <p className="dim m-0 text-sm">No active keys.</p>
            ) : (
              // One card per key, as Corpora and Activity list their items.
              <ul className="m-0 grid list-none gap-3 p-0" aria-label="Keys">
                {active.map((t) => (
                  <li key={t.id} className="card p-3.5">
                    <KeyHeading token={t} />
                    <div className="flex flex-wrap items-end gap-x-4 gap-y-2">
                      <div className="min-w-0 flex-1 basis-72"><KeyFacts token={t} nameOf={nameOf} /></div>
                      {/* The same four in the same order on every card, at the same place: bottom right. */}
                      <div className="ml-auto flex flex-wrap justify-end gap-2">
                        <Button size="xs" aria-label={`Rename the key ${t.name}`} onClick={() => setRenamingKey(t)}>
                          Rename
                        </Button>
                        <Button size="xs" className={HELD} aria-label={`Edit scopes of ${t.name}`} aria-disabled={!current || undefined}
                          onClick={() => { if (current) setScoping(t); }}>
                          Edit scopes
                        </Button>
                        <Button size="xs" className={HELD} aria-label={`Edit corpora of ${t.name}`} aria-disabled={!canMap || undefined}
                          onClick={() => { if (canMap) setMapping(t); }}>
                          Edit corpora
                        </Button>
                        {/* Outlined here and solid in the dialog that confirms it. */}
                        <Button size="xs" className={REVOKE} aria-label={`Revoke ${t.name}`} onClick={() => setRevoking(t)}>
                          Revoke
                        </Button>
                      </div>
                    </div>
                  </li>
                ))}
              </ul>
            )}

            {/* Kept for the record, out of the way of the keys that work. */}
            {revoked.length > 0 && (
              <details className="mt-3">
                <summary className="dim min-h-[24px] cursor-pointer text-xs">Revoked keys ({revoked.length})</summary>
                <ul className="m-0 mt-2 grid list-none gap-3 p-0" aria-label="Revoked keys">
                  {revoked.map((t) => (
                    <li key={t.id} className="card p-3.5">
                      <KeyHeading token={t} />
                      <KeyFacts token={t} nameOf={nameOf} />
                    </li>
                  ))}
                </ul>
              </details>
            )}
          </>
        )}
        <p className="dim text-xs mt-2">
          A key's secret is shown only once, when the key is created. Only a hash of it is stored, so it cannot be
          recovered. Changes to a key apply on the agent's next call, but tools from an added scope appear only
          after the agent's client reconnects.
        </p>
      </section>

      {renamingKey && (
        <RenameModal
          title={`Rename the key ${renamingKey.name}`}
          current={renamingKey.name}
          save={(to) => api.renameToken(renamingKey.id, to)}
          onClose={() => setRenamingKey(null)}
          onSaved={async () => { setRenamingKey(null); await load(); }}
        />
      )}

      {revoking && (
        <RevokeTokenModal
          token={revoking}
          onClose={() => setRevoking(null)}
          onRevoked={async () => { setRevoking(null); await load(); }}
        />
      )}

      {scoping && (
        <ScopesModal
          token={scoping}
          onClose={() => setScoping(null)}
          onSaved={async () => { setScoping(null); await load(); }}
        />
      )}

      {mapping && (
        <CorpusMappingModal
          token={mapping}
          corpora={corpora}
          onClose={() => setMapping(null)}
          onSaved={async () => { setMapping(null); await load(); }}
        />
      )}

      {creating && (
        <CreateTokenModal
          corpora={corpora}
          corporaListed={corporaQuery.data !== undefined}
          onClose={() => setCreating(false)}
          onCreated={async (t) => { setCreating(false); setIssued(t); await load(); }}
        />
      )}

      {issued && (
        <Modal title="Key created" onClose={() => setIssued(null)} width={680}>
          <Notice tone="warn" className="mb-3.5">
            <strong>Copy it now.</strong> It is shown only once. Only a hash is stored, so it cannot be recovered.
          </Notice>
          <pre className="mono overflow-x-auto rounded-md bg-muted p-3 text-xs break-all whitespace-pre-wrap">
            {issued.secret}
          </pre>
          <div className="flex gap-2 mb-4">
            <CopyButton text={issued.secret} label="Copy key" />
          </div>

          {/* The step between "installed" and "working". */}
          <p className="text-xs font-semibold mt-0 mx-0 mb-1.5">Connect an agent</p>
          <pre className="mono overflow-x-auto rounded-md bg-muted p-3 text-xs break-all whitespace-pre-wrap">
            {issued.mcpAddCommand}
          </pre>
          <CopyButton text={issued.mcpAddCommand} label="Copy command" />
        </Modal>
      )}
    </div>
  );
}

/** A red outline, with `dark:` twins because the outline variant sets its own dark border and fill. */
const REVOKE = 'border-[color-mix(in_oklab,var(--danger)_45%,transparent)] text-[var(--danger-text)] '
  + 'hover:bg-[color-mix(in_oklab,var(--danger)_12%,transparent)] hover:text-[var(--danger-text)] '
  + 'dark:border-[color-mix(in_oklab,var(--danger)_45%,transparent)] dark:hover:bg-[color-mix(in_oklab,var(--danger)_18%,transparent)]';

/** A key's name, with when it was last used at the right. */
function KeyHeading({ token }: { token: TokenSummary }) {
  return (
    <div className="flex flex-wrap items-center gap-2">
      <strong className={cn(token.revokedUtc && 'dim')}>{token.name}</strong>
      {!token.revokedUtc && token.expiresUtc && new Date(token.expiresUtc) < new Date() && <Badge tone="warn">expired</Badge>}
      <span className="flex-1" />
      <span className="dim text-xs" title={localTime(token.lastUsedUtc)}>
        {token.lastUsedUtc ? `used ${relativeTime(token.lastUsedUtc)}` : 'never used'}
      </span>
    </div>
  );
}

/** What a key can do and which corpora it reaches, in two aligned rows. */
function KeyFacts({ token, nameOf }: { token: TokenSummary; nameOf: (id: string) => string }) {
  return (
    <dl className="m-0 mt-1.5 grid grid-cols-[4rem_minmax(0,1fr)] items-baseline gap-x-2 gap-y-1 text-xs">
      <dt className="dim">Scopes</dt>
      <dd className="m-0 flex min-h-[24px] flex-wrap items-center gap-1.5">
        {scopesOf(token).map((s) => <Badge key={s}>{s}</Badge>)}
      </dd>
      {/* A key reaches every corpus, some, or none. None is what a key is left with when the corpus it was
          restricted to is removed, so it is shown as a warning, not as the absence of a restriction. */}
      <dt className="dim">Reaches</dt>
      <dd className="m-0 flex min-h-[24px] flex-wrap items-center gap-1.5">
        {token.allCorpora
          ? <Badge>every corpus</Badge>
          : token.corpusIds.length === 0
            ? <Badge tone="warn">no corpus</Badge>
            : token.corpusIds.map((id) => <Badge key={id}>{nameOf(id)}</Badge>)}
      </dd>
      {token.expiresUtc && !token.revokedUtc && (
        <>
          <dt className="dim">Expires</dt>
          <dd className="m-0 flex min-h-[24px] items-center">{localTime(token.expiresUtc)}</dd>
        </>
      )}
    </dl>
  );
}
