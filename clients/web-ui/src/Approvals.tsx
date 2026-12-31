import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Check, Trash2, X } from 'lucide-react';
import { api, type ConfigRequest, type Proposal } from './api';
import {
  Badge, Button, Empty, ErrorBanner, Modal, Notice, Segmented, Spinner, localTime, relativeTime,
  type Tone,
} from './ui';
import { useHeld, type Held } from './held';
import { PreviewPanel } from './SourcePreview';
import { count } from './lib/units';
import {
  getApiConfigRequestsOptions, getApiConfigRequestsQueryKey, getApiProposalsOptions, getApiProposalsQueryKey,
} from './generated/@tanstack/react-query.gen';
import { useReportError } from './query';

/**
 * What agents have asked for, to be decided here: removals from a key holding `propose`, and
 * configuration changes from a key holding `configure-with-approval`.
 *
 * Each shows the reason the agent gave. What would go or change is worked out by the server when
 * this list was read, and is not the agent's description. Approving asks first; rejecting leaves
 * everything as it is and can be asked for again.
 */

type Tab = 'waiting' | 'decided';

/** A removal or a configuration change, as one row of the list. */
type Item = { removal: Proposal; change?: never } | { change: ConfigRequest; removal?: never };

/** Waiting ones oldest first, so none is buried; decided ones newest first. */
function inOrder(tab: Tab, removals: Proposal[], changes: ConfigRequest[]): Item[] {
  const items: Item[] = [...removals.map((removal) => ({ removal })), ...changes.map((change) => ({ change }))];
  const at = (i: Item) => {
    const row = i.removal ?? i.change;
    return Date.parse((tab === 'waiting' ? row.createdUtc : row.decidedUtc) ?? row.createdUtc);
  };
  return items.sort((a, b) => (tab === 'waiting' ? at(a) - at(b) : at(b) - at(a)));
}

/** The folder as a sentence names it. An empty path is the workspace root: everything mounted. */
const folderName = (folder: string) => (folder === '' ? 'the whole workspace' : folder);

// The server's note naming characters outside ASCII is about the name, so it stays outside the quotes.
const NOTE = / \[non-ASCII: [^\]]*\]$/;
const quoted = (text: string) => {
  const note = NOTE.exec(text)?.[0] ?? '';
  const name = text.slice(0, text.length - note.length);
  return `"${name.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"${note}`;
};

/** What a configuration change is, as a sentence. */
export function changeHeadline(c: ConfigRequest): string {
  const folder = folderName(c.folder ?? '');
  const what = c.sourceKind === 'history' ? `the commit history of ${folder}` : folder;
  switch (c.kind) {
    // Quoted: the name is the agent's choice, and unquoted it can read as more of the sentence.
    case 'create_corpus': return c.folder == null
      ? `Create the corpus ${quoted(c.corpusName)}`
      : `Create the corpus ${quoted(c.corpusName)} and index ${c.folder === '' ? folder : quoted(c.folder)}`;
    case 'change_corpus': return `Change the corpus ${c.corpusName}`;
    case 'add_source': return `Add ${what} to ${c.corpusName}`;
    case 'change_source': return `Change how ${c.corpusName} indexes ${what}`;
    default: return `Change ${c.corpusName}`;
  }
}

/** Whether a request adds a folder of files, which the server can list before it is approved. */
function addsFiles(c: ConfigRequest): boolean {
  return (c.kind === 'add_source' || (c.kind === 'create_corpus' && c.folder != null)) && c.sourceKind !== 'history';
}

/** What a person should know a change opens up or takes away before approving it. */
function consequence(c: ConfigRequest): string | null {
  if (c.kind === 'add_source' || (c.kind === 'create_corpus' && c.folder != null)) {
    return c.sourceKind === 'history'
      ? 'Anyone, and any agent, that can search this corpus will be able to search this commit history. It can '
        + 'contain text that has since been deleted from the folder.'
      : 'Anyone, and any agent, that can search this corpus will be able to search the files in this folder.';
  }
  // A change to what is indexed can go either way: a looser filter lets files in that were left out.
  if (c.kind !== 'create_corpus' && c.changes.some((l) => ['include', 'exclude', 'gitignore', 'maxFileKb', 'diff',
    'maxDiffKb', 'maxCommits', 'since', 'message', 'stat', 'merges', 'stashes', 'follow', 'keepIndexed'].includes(l.setting)))
    return 'The next refresh can add content to the index as well as remove it. Anyone, and any agent, that can '
      + 'search this corpus will be able to search the added content.';
  return null;
}

/** A setting in words, close to its label in the source form. A request carries the names that the configure tools use. */
const SETTING_LABEL: Record<string, string> = {
  description: 'Description',
  include: 'Include',
  exclude: 'Exclude',
  gitignore: 'Respect .gitignore',
  maxFileKb: 'Size limit (KB)',
  follow: 'Follow',
  message: 'Commit message',
  stat: 'Commit stat',
  diff: 'Commit diff',
  maxDiffKb: 'Largest diff per commit (KB)',
  merges: 'Merge commits',
  maxCommits: 'Newest commits only',
  keepIndexed: 'Keep commits once indexed',
  since: 'Committed since',
  stashes: 'Stashes',
};

/** The settings a change sets, each with what is there now where there is something to compare. */
function Changes({ lines }: { lines: ConfigRequest['changes'] }) {
  if (lines.length === 0) return null;
  return (
    <ul className="m-0 flex list-none flex-col gap-0.5 p-0 text-sm">
      {lines.map((l) => (
        <li key={l.setting} className="break-words">
          <span className="text-muted-foreground">{SETTING_LABEL[l.setting] ?? l.setting}: </span>
          {l.from != null && <><span className="whitespace-pre-wrap text-muted-foreground line-through">{l.from}</span>{' → '}</>}
          <span className="whitespace-pre-wrap">{l.to}</span>
        </li>
      ))}
    </ul>
  );
}

const POLL_MS = 30_000;

const KIND: Record<string, string> = {
  source: 'Source',
  chunk_set: 'Chunk set',
  document: 'Document',
  corpus: 'Corpus',
};

/** What it is about, as a sentence: the verb a person would use for that kind of removal. */
export function headline(p: Proposal): string {
  switch (p.kind) {
    case 'source': return `Remove the source ${p.target} from ${p.corpusName}`;
    case 'chunk_set': return `Delete the chunk set ${p.target} from ${p.corpusName}`;
    case 'document': return `Detach the document ${p.target} from ${p.corpusName}`;
    default: return `Delete the corpus ${p.corpusName}`;
  }
}

/**
 * What approving would take, from the figures the server worked out. A history source's label
 * (`history:`) is all a request carries of it, and a source that indexes stashes holds stashes and
 * their untracked files beside its commits, so its units are counted as documents.
 */
export function takes(p: Proposal): string | null {
  const f = p.facts;
  if (!f) return null;

  const unit = p.target.startsWith('history:') ? 'document' : 'file';
  const chunks = count(f.chunks, 'chunk');
  const sets = count(f.chunkSets, 'chunk set');

  switch (p.kind) {
    case 'source': return `${count(f.files, unit)} and ${chunks}, across ${sets}`;
    case 'chunk_set': return `${chunks}, from ${count(f.files, 'file')}`;
    case 'document': return `${chunks}, across ${sets}`;
    default: return `${count(f.sources, 'source')}, ${count(f.files, 'file')} and ${chunks}, across ${sets}`;
  }
}

/**
 * What an answered approval leaves to be said before its dialog closes: that the request failed, or what failed
 * after it was applied. Null when there is nothing, including for one already known to have no target.
 */
function toShow(done: { status: string; error?: string | null }, gone: boolean): string | null {
  if (done.status === 'failed') return gone ? null : `The request failed: ${done.error ?? 'no reason was recorded'}`;
  return done.error || null;
}

const OUTCOME_TONE: Record<string, Tone> = { approved: 'ok', rejected: 'neutral', failed: 'warn' };

export function ApprovalsView({ onError, onDecided, shownTab }: {
  onError: (e: unknown) => void;
  /** After a request is approved or rejected: what was removed changes the corpora and the count. */
  onDecided: () => void;
  /** The tab to show, where the shell keeps it in the address. */
  shownTab?: Held<Tab>;
}) {
  const [tab, setTab] = useHeld<Tab>(shownTab, 'waiting');
  const queryClient = useQueryClient();
  // Each tab has its own query keys, so one tab's rows are never drawn under the other.
  const query = { decided: tab === 'decided' };
  const removals = useQuery({ ...getApiProposalsOptions({ query }), refetchInterval: POLL_MS });
  const changes = useQuery({ ...getApiConfigRequestsOptions({ query }), refetchInterval: POLL_MS });
  const rows = useMemo(
    () => (removals.data && changes.data ? inOrder(tab, removals.data, changes.data) : null),
    [tab, removals.data, changes.data],
  );
  useReportError(removals, onError);
  useReportError(changes, onError);
  // A failed first load ends the wait, and it stays ended while the next poll tries again.
  const failed = [removals, changes].some((q) => q.data === undefined && q.isFetchedAfterMount && q.errorUpdateCount > 0);
  const [confirming, setConfirming] = useState<Item | null>(null);
  // A refusal belongs to the row it came from, not to a banner at the top of the page.
  const [refused, setRefused] = useState<Record<string, unknown>>({});

  const decided = () => {
    void queryClient.invalidateQueries({ queryKey: getApiProposalsQueryKey() });
    void queryClient.invalidateQueries({ queryKey: getApiConfigRequestsQueryKey() });
    onDecided();
  };

  // The row as last read, so that a dialog left open names what approving would act on now: a corpus renamed
  // since it opened, for one. A row no longer listed is shown as it was.
  const idOf = (i: Item) => (i.removal ?? i.change).id;
  const shownInDialog = confirming && (rows?.find((i) => idOf(i) === idOf(confirming)) ?? confirming);

  const rejection = useMutation({
    mutationFn: ({ id, send }: { id: string; send: (id: string) => Promise<unknown> }) => send(id),
    onMutate: ({ id }) => setRefused(({ [id]: _gone, ...rest }) => rest),
    onSuccess: () => decided(),
    onError: (e, { id }) => setRefused((prev) => ({ ...prev, [id]: e })),
  });
  const rejecting = rejection.isPending ? rejection.variables.id : null;
  const reject = (id: string, send: (id: string) => Promise<unknown>) => rejection.mutate({ id, send });

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="m-0 text-lg">Approvals</h1>
          <p className="m-0 mt-1 max-w-[70ch] text-sm text-muted-foreground">
            What agents have asked for: removals (the propose scope) and configuration changes (the
            configure-with-approval scope). Nothing happens until you approve it. A removal cannot be
            undone. Rejecting leaves things as they are, and the agent can ask again.
          </p>
        </div>
        <Segmented<Tab>
          label="Which requests"
          value={tab}
          onChange={setTab}
          options={[
            { value: 'waiting', label: 'Waiting' },
            { value: 'decided', label: 'Decided' },
          ]}
        />
      </div>

      {rows === null && (failed
        ? (
          <Empty
            title="The requests could not be loaded"
            hint="Check that Dexicon is running, then try again."
            action={(
              <Button
                disabled={removals.isFetching || changes.isFetching}
                onClick={() => { onError(null); void removals.refetch(); void changes.refetch(); }}
              >
                Try again
              </Button>
            )}
          />
        )
        : <p className="m-0 flex items-center gap-2 text-sm text-muted-foreground"><Spinner /> Loading…</p>
      )}

      {rows !== null && rows.length === 0 && (
        tab === 'waiting'
          ? <Empty
              title="Nothing is waiting"
              hint="When an agent holding the propose or configure-with-approval scope asks for something, it appears here. Grant the scopes to a key on the Access page."
            />
          : <Empty title="Nothing has been decided yet" />
      )}

      {rows !== null && rows.length > 0 && (
        <ul aria-label={tab === 'waiting' ? 'Requests waiting for a decision' : 'Requests already decided'}
          className="m-0 flex list-none flex-col gap-3 p-0">
          {rows.map(({ removal: p, change: c }) => c ? (
            <li key={c.id} className="flex flex-col gap-2.5 rounded-lg border border-border bg-card p-4">
              <div className="flex flex-wrap items-center gap-2">
                <Badge>Configuration</Badge>
                <strong className="min-w-0 whitespace-pre-wrap break-words">{changeHeadline(c)}</strong>
                {tab === 'decided' && (
                  <Badge tone={OUTCOME_TONE[c.status] ?? 'neutral'}>{c.status}</Badge>
                )}
              </div>

              <Changes lines={c.changes} />

              {tab === 'waiting' && addsFiles(c) && !c.gone && !c.blocker && (
                // A decision on any request can change what this one would index, so it clears the list.
                <PreviewPanel disabled={false}
                  settings={JSON.stringify([rows.map((r) => r.change?.id ?? r.removal?.id), c.changes])}
                  load={(signal) => api.previewConfigRequest(c.id, signal)}
                  hint="See which files approving this would index. Nothing is approved." />
              )}
              {tab === 'waiting' && consequence(c) && (
                <p className="m-0 text-sm text-muted-foreground">{consequence(c)}</p>
              )}
              {tab === 'waiting' && c.gone && (
                <Notice tone="warn">
                  This request is for something that no longer exists. If you approve it, nothing changes and the request is marked as failed.
                </Notice>
              )}
              {tab === 'waiting' && c.blocker && (
                <Notice tone="warn">It cannot be approved now: {c.blocker}</Notice>
              )}

              <blockquote className="m-0 border-l-2 border-border pl-3 text-sm">
                <span className="block text-xs uppercase tracking-wide text-muted-foreground">
                  {c.keyName} said
                </span>
                {c.reason}
              </blockquote>

              <p className="m-0 text-xs text-muted-foreground">
                {tab === 'waiting'
                  ? <>Asked <time title={localTime(c.createdUtc)}>{relativeTime(c.createdUtc)}</time></>
                  : <>Decided <time title={localTime(c.decidedUtc)}>{relativeTime(c.decidedUtc)}</time>
                    {c.status === 'approved' && ': it was applied'}
                    {c.status === 'rejected' && ': nothing changed'}
                    {c.error && `: ${c.error}`}</>}
              </p>

              {refused[c.id] != null && (
                <ErrorBanner
                  error={refused[c.id]}
                  onDismiss={() => setRefused(({ [c.id]: _gone, ...rest }) => rest)}
                />
              )}

              {tab === 'waiting' && (
                <div className="flex flex-wrap justify-end gap-2">
                  <Button
                    aria-label={`Reject: ${changeHeadline(c)}`}
                    disabled={rejecting === c.id}
                    onClick={() => reject(c.id, api.rejectConfigRequest)}
                  >
                    <X />
                    {rejecting === c.id ? 'Rejecting…' : 'Reject'}
                  </Button>
                  <Button
                    variant="primary"
                    aria-label={`Approve: ${changeHeadline(c)}`}
                    disabled={Boolean(c.blocker)}
                    onClick={() => setConfirming({ change: c })}
                  >
                    <Check />
                    Approve
                  </Button>
                </div>
              )}
            </li>
          ) : (
            <li key={p.id} className="flex flex-col gap-2.5 rounded-lg border border-border bg-card p-4">
              <div className="flex flex-wrap items-center gap-2">
                <Badge>{KIND[p.kind] ?? p.kind}</Badge>
                <strong className="min-w-0 whitespace-pre-wrap break-words">{headline(p)}</strong>
                {tab === 'decided' && (
                  <Badge tone={OUTCOME_TONE[p.status] ?? 'neutral'}>{p.status}</Badge>
                )}
              </div>

              {tab === 'waiting' && takes(p) && (
                <p className="m-0 text-sm">
                  <span className="text-muted-foreground">Would remove </span>{takes(p)}.
                </p>
              )}

              {tab === 'waiting' && p.gone && (
                <Notice tone="warn">
                  This request is for something that no longer exists. If you approve it, nothing is removed and the request is marked as failed.
                </Notice>
              )}
              {tab === 'waiting' && p.facts?.blocker && (
                <Notice tone="warn">
                  It cannot be approved now: {p.facts.blocker}.
                </Notice>
              )}

              <blockquote className="m-0 border-l-2 border-border pl-3 text-sm">
                <span className="block text-xs uppercase tracking-wide text-muted-foreground">
                  {p.keyName} said
                </span>
                {p.reason}
              </blockquote>

              <p className="m-0 text-xs text-muted-foreground">
                {tab === 'waiting'
                  ? <>Asked <time title={localTime(p.createdUtc)}>{relativeTime(p.createdUtc)}</time></>
                  : <>Decided <time title={localTime(p.decidedUtc)}>{relativeTime(p.decidedUtc)}</time>
                    {p.status === 'approved' && ': it was removed'}
                    {p.status === 'rejected' && ': it stays'}
                    {p.status === 'failed' && p.error && `: ${p.error}`}</>}
              </p>

              {refused[p.id] != null && (
                <ErrorBanner
                  error={refused[p.id]}
                  onDismiss={() => setRefused(({ [p.id]: _gone, ...rest }) => rest)}
                />
              )}

              {tab === 'waiting' && (
                <div className="flex flex-wrap justify-end gap-2">
                  <Button
                    aria-label={`Reject: ${headline(p)}`}
                    disabled={rejecting === p.id}
                    onClick={() => reject(p.id, api.rejectProposal)}
                  >
                    <X />
                    {rejecting === p.id ? 'Rejecting…' : 'Reject'}
                  </Button>
                  <Button
                    variant="danger"
                    aria-label={`Approve: ${headline(p)}`}
                    disabled={Boolean(p.facts?.blocker)}
                    onClick={() => setConfirming({ removal: p })}
                  >
                    <Check />
                    Approve
                  </Button>
                </div>
              )}
            </li>
          ))}
        </ul>
      )}

      {shownInDialog?.change && (
        <ApproveChangeModal
          change={shownInDialog.change}
          onClose={() => setConfirming(null)}
          onApproved={() => { setConfirming(null); decided(); }}
        />
      )}
      {shownInDialog?.removal && (
        <ApproveModal
          proposal={shownInDialog.removal}
          onClose={() => setConfirming(null)}
          onApproved={() => { setConfirming(null); decided(); }}
        />
      )}
    </div>
  );
}

/** Approving a configuration change, asked first, with the settings said again where the decision is made. */
function ApproveChangeModal({ change: c, onClose, onApproved }: {
  change: ConfigRequest;
  onClose: () => void;
  onApproved: () => void;
}) {
  const [outcome, setOutcome] = useState<string | null>(null);
  const approve = useMutation({
    // `gone` is taken when the request is sent: the list can be read again while it is out.
    mutationFn: async () => {
      const { gone } = c;
      return { gone, done: await api.approveConfigRequest(c.id) };
    },
    onSuccess: ({ done, gone }) => {
      const note = toShow(done, gone);
      if (note === null) onApproved();
      else setOutcome(note);
    },
  });
  const busy = approve.isPending;

  return (
    <Modal
      title={c.gone ? 'Record this request as failed?' : `${changeHeadline(c)}?`}
      // Not while the approval is in flight: its answer has to have somewhere to be shown.
      onClose={outcome !== null ? onApproved : busy ? () => {} : onClose}
    >
      <ErrorBanner error={approve.error} onDismiss={approve.reset} />
      {outcome !== null && <Notice tone="warn">{outcome}</Notice>}
      {c.gone
        ? <p className="mt-0 text-sm">This request is for something that no longer exists, so nothing will change.</p>
        : <>
            <Changes lines={c.changes} />
            {consequence(c) && <p className="text-sm">{consequence(c)}</p>}
            {outcome === null && c.blocker && <Notice tone="warn">It cannot be approved now: {c.blocker}</Notice>}
          </>}
      <div className="mt-3 flex justify-end gap-2">
        {outcome !== null ? <Button onClick={onApproved}>Close</Button> : <>
          <Button disabled={busy} onClick={onClose}>Cancel</Button>
          <Button
            variant="primary"
            disabled={busy || Boolean(c.blocker)}
            onClick={() => approve.mutate()}
          >
            <Check />
            {busy ? 'Approving…' : c.gone ? 'Record as failed' : 'Approve and apply'}
          </Button>
        </>}
      </div>
    </Modal>
  );
}

/**
 * Approving, asked first. It runs the same removal the delete buttons run, which nothing here can
 * undo, so the figures are said again where the decision is made. A refusal from the server is
 * shown in this dialog, which is where the person is looking when it comes.
 */
function ApproveModal({ proposal: p, onClose, onApproved }: {
  proposal: Proposal;
  onClose: () => void;
  onApproved: () => void;
}) {
  const [outcome, setOutcome] = useState<string | null>(null);
  const approve = useMutation({
    // `gone` is taken when the request is sent: the list can be read again while it is out.
    mutationFn: async () => {
      const { gone } = p;
      return { gone, done: await api.approveProposal(p.id) };
    },
    onSuccess: ({ done, gone }) => {
      const note = toShow(done, gone);
      if (note === null) onApproved();
      else setOutcome(note);
    },
  });
  const busy = approve.isPending;
  const amount = takes(p);

  return (
    <Modal
      title={p.gone ? 'Record this request as failed?' : `${headline(p)}?`}
      onClose={outcome !== null ? onApproved : busy ? () => {} : onClose}
    >
      <ErrorBanner error={approve.error} onDismiss={approve.reset} />
      {outcome !== null && <Notice tone="warn">{outcome}</Notice>}
      <p className="mt-0 text-sm">
        {p.gone
          ? 'This request is for something that no longer exists, so nothing will be removed. The request is marked as failed.'
          : <>
              {amount ? <>This removes {amount}. </> : null}
              {p.kind === 'document'
                // An uploaded document has no file on disk to index again. Its bytes and extracted
                // text are deleted with its last attachment, and getting it back means uploading it.
                ? 'The document is deleted from storage if no other corpus holds it. This cannot be undone: upload the document again to restore it.'
                : p.kind === 'corpus'
                  // Removing a corpus releases its uploaded documents the way a last detach does.
                  ? 'Files on disk are not changed. Uploaded documents that no other corpus holds are deleted. '
                    + 'This cannot be undone: to restore the corpus, index the folders again and upload the documents again.'
                  : 'Files on disk are not changed. This cannot be undone: index it again to restore it.'}
            </>}
      </p>
      <div className="flex justify-end gap-2">
        {outcome !== null ? <Button onClick={onApproved}>Close</Button> : <>
          <Button disabled={busy} onClick={onClose}>Cancel</Button>
          <Button
            variant="danger"
            disabled={busy}
            onClick={() => approve.mutate()}
          >
            <Trash2 />
            {busy ? 'Approving…' : p.gone ? 'Record as failed' : 'Approve and remove'}
          </Button>
        </>}
      </div>
    </Modal>
  );
}
