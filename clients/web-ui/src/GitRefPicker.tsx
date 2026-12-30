import { useEffect, useRef, useState } from 'react';
import { api, type GitRef, type GitRefsResponse, type GitUpstream } from './api';
import {
  Button, Field, Input, Notice, Segmented, Select, SelectGroup, SelectItem, SelectLabel, localTime, relativeTime,
} from './ui';
import { distance, isStale, listedRef, refLabel } from './lib/refs';

type Mode = 'head' | 'branch' | 'other';

/**
 * What a history source follows: the branch the checkout has out, a branch picked from the
 * repository, or a ref typed in, for a tag or a commit.
 *
 * It was a text box alone, and nothing on screen said a local branch was behind its
 * upstream: dexhistory sat on one 52 commits behind origin/main for three days with every
 * count correct. So the picker lists the repository's own refs, says how far each local
 * branch is from its upstream as of the last fetch, and says when that was. Dexicon does
 * not fetch; the host does, with its own login, and this reads what it left.
 *
 * Stores the same `ref` string the text box did. A pick stores the full name; a source
 * saved with a short name shows as picked and is not rewritten until someone picks again.
 */
export function GitRefPicker({
  value,
  onChange,
  repositoryPath,
}: {
  value: string;
  onChange: (ref: string) => void;
  /** The folder the source reads, relative to the workspace; '' is the root. Null before one is chosen. */
  repositoryPath: string | null;
}) {
  const [read, setRead] = useState<{ path: string; result?: GitRefsResponse; error?: unknown } | null>(null);

  // Chosen by the person, or null to follow what the value says. Derived rather than set
  // when the listing arrives, so a stored ref shows in the mode it belongs to.
  const [chosen, setChosen] = useState<Mode | null>(null);

  // The value when the folder was read, which is the stored one, or HEAD after the folder
  // changes. The server resolves it as git would, since the listing holds no tags and a
  // short name's spelling cannot say which ref git walks for it. Kept in a ref so that
  // picking or typing does not read the repository again.
  const asked = useRef(value);
  useEffect(() => { asked.current = value; });

  useEffect(() => {
    setChosen(null);
    if (repositoryPath === null) {
      setRead(null);
      return;
    }

    let current = true;
    setRead({ path: repositoryPath });
    api.repositoryRefs(repositoryPath, asked.current).then(
      (result) => { if (current) setRead({ path: repositoryPath, result }); },
      (error: unknown) => { if (current) setRead({ path: repositoryPath, error }); },
    );
    return () => { current = false; };
  }, [repositoryPath]);

  const listing = read?.result?.isRepository ? read.result.listing : null;
  const picked = listing ? listedRef(listing, value) : null;
  const loading = repositoryPath !== null && !read?.result && read?.error === undefined;

  // Without a listing, and none on the way, the text box is the one control that can say
  // what is followed, so it is what shows until someone chooses otherwise.
  const mode: Mode = chosen
    ?? (listing
      ? (value === 'HEAD' ? 'head' : picked ? 'branch' : 'other')
      : (loading && value === 'HEAD' ? 'head' : 'other'));

  // A short name that is both a tag and a branch: git walks the tag, which a person
  // reading the name would not expect. The server says what the tag hides, since the branch
  // can be past the listing's cap and the listing holds no tags.
  const shadowed = !!listing
    && listing.followed?.ref === value
    && !!listing.followed.name?.startsWith('refs/tags/')
    && (listing.followed.shadowed?.length ?? 0) > 0;

  const headRef = listing?.head.branch
    ? listing.local.refs.find((r) => r.name === listing.head.branch)
    : undefined;

  const choose = (next: Mode) => {
    setChosen(next);
    if (next === 'head') onChange('HEAD');
    if (next === 'branch' && listing && !picked) {
      // A checked-out branch the server refuses is listed, disabled; it is not a default.
      const first = (headRef && !headRef.refusal ? headRef : undefined) ?? listing.local.refs.find((r) => !r.refusal);
      if (first) onChange(first.name);
    }
  };

  return (
    <div className="mb-3.5 grid gap-2">
      {/* Shown as well as announced: three bare options read as a mode of the dialog, not
          as the choice of what to follow. */}
      <span className="-mb-0.5 text-xs font-semibold">Follow</span>
      <Segmented
        label="Follow"
        className="justify-self-start"
        value={mode}
        onChange={choose}
        options={[
          { value: 'head', label: 'Checked-out branch', title: 'HEAD: the branch that is currently checked out' },
          ...(listing ? [{ value: 'branch' as const, label: 'A branch', title: 'A local, remote-tracking or prefetched branch' }] : []),
          { value: 'other', label: 'Other ref', title: 'A tag, a commit or any other git ref' },
        ]}
      />

      {repositoryPath === null && (
        <p className="dim m-0 text-xs">Choose a folder to list its branches.</p>
      )}
      {loading && <p className="dim m-0 text-xs">Reading the repository's branches…</p>}
      {read?.error !== undefined && (
        <Notice tone="warn" className="text-xs">
          The branches could not be listed. Type a ref instead. Reason:{' '}
          {read.error instanceof Error ? read.error.message : String(read.error)}
        </Notice>
      )}
      {read?.result && !read.result.isRepository && (
        <Notice tone="warn" className="text-xs">
          This folder is not a repository's root, so it has no history of its own. Choose the folder that holds
          .git.
        </Notice>
      )}

      {mode === 'head' && !listing && !loading && (
        <p className="m-0 text-xs">
          Indexes the branch that is checked out (<span className="mono">HEAD</span>) each time the source refreshes.
        </p>
      )}

      {mode === 'head' && listing && (
        <>
          <p className="m-0 text-xs">
            {listing.head.branch ? (
              <>
                Indexes <span className="mono">{refLabel(listing.head.branch)}</span>, the branch that is
                currently checked out{headRef?.upstream && distance(headRef.upstream) ? `, ${distance(headRef.upstream)}` : ''}
                {headRef?.upstream && (
                  <span title={listing.lastFetchUtc ? localTime(listing.lastFetchUtc) : undefined}>
                    {` as of the last fetch${listing.lastFetchUtc ? ` ${relativeTime(listing.lastFetchUtc)}` : ''}`}
                  </span>
                )}.
              </>
            ) : listing.head.sha ? (
              <>
                No branch is checked out. The repository is at commit <span
                className="mono">{listing.head.sha.slice(0, 7)}</span>, and the source indexes up to that commit
                until HEAD moves.
              </>
            ) : (
              'The repository has no commits yet.'
            )}
          </p>
          {headRef?.upstream && isStale(headRef.upstream) && !headRef.upstream.gone && (
            <Notice tone="warn" className="flex flex-wrap items-center gap-2 text-xs">
              <span>A local branch gets the commits from its remote only when someone pulls.</span>
              <FollowUpstream
                upstream={headRef.upstream}
                onFollow={(name) => {
                  setChosen('branch');
                  onChange(name);
                }}
              />
            </Notice>
          )}
          <p className="dim m-0 text-xs">
            If someone checks out another branch, commits that are not on that branch are removed from the index
            at the next refresh.
          </p>
        </>
      )}

      {mode === 'branch' && listing && (
        <>
          <Field label="Branch" hint="The full name of the branch is saved, so a tag with the same name is never used by mistake.">
            <Select value={picked?.ref.name ?? ''} onValueChange={onChange} placeholder="Choose a branch">
              <SelectGroup>
                <SelectLabel>Local{listing.local.truncated ? ', newest 200' : ''}</SelectLabel>
                {listing.local.refs.map((r) => (
                  <RefItem key={r.name} r={r}>
                    {r.upstream ? distance(r.upstream) ?? r.upstream.shortName : 'no upstream'}
                  </RefItem>
                ))}
              </SelectGroup>
              {listing.remoteTracking.refs.length > 0 && (
                <SelectGroup>
                  <SelectLabel>
                    Remote-tracking{listing.remoteTracking.truncated ? ', newest 200' : ''}
                    {listing.lastFetchUtc ? `, last git fetch ${relativeTime(listing.lastFetchUtc)}` : ', never fetched'}
                  </SelectLabel>
                  {listing.remoteTracking.refs.map((r) => (
                    <RefItem key={r.name} r={r}>{r.committedUtc ? `last commit ${relativeTime(r.committedUtc)}` : null}</RefItem>
                  ))}
                </SelectGroup>
              )}
              {listing.prefetched.refs.length > 0 && (
                <SelectGroup>
                  <SelectLabel>Prefetched by git maintenance{listing.prefetched.truncated ? ', newest 200' : ''}</SelectLabel>
                  {listing.prefetched.refs.map((r) => (
                    <RefItem key={r.name} r={r}>
                      {r.committedUtc ? `last commit ${relativeTime(r.committedUtc)}` : null}
                      {/* Differs, not ahead: a fetch after the prefetch leaves the copy behind,
                          and only the tips are compared. */}
                      {r.mirrors && r.sameAsMirrored != null
                        ? `, ${r.sameAsMirrored ? 'same as' : 'differs from'} ${refLabel(r.mirrors)}`
                        : null}
                    </RefItem>
                  ))}
                </SelectGroup>
              )}
            </Select>
          </Field>

          {picked?.kind === 'local' && picked.ref.upstream && isStale(picked.ref.upstream) && (
            <Notice tone="warn" className="flex flex-wrap items-center gap-2 text-xs">
              <span>
                {refLabel(picked.ref.name)} is {distance(picked.ref.upstream)} as of the last fetch. A local
                branch gets the commits from its remote only when someone pulls.
              </span>
              {!picked.ref.upstream.gone && <FollowUpstream upstream={picked.ref.upstream} onFollow={onChange} />}
            </Notice>
          )}
          {picked?.kind === 'remote' && (
            <p className="dim m-0 text-xs">
              Updated when git fetch runs on the host. Dexicon does not run it.
              {listing.lastFetchUtc
                ? <span title={localTime(listing.lastFetchUtc)}>{` The last fetch was ${relativeTime(listing.lastFetchUtc)}.`}</span>
                : ' This repository has never been fetched.'}
            </p>
          )}
          {picked?.kind === 'prefetched' && (
            <p className="dim m-0 text-xs">
              Updated by git maintenance, which runs every hour once you have run <span className="mono">git
              maintenance start</span> in this repository on the host. git does not record when it last ran, so
              only the date of the last commit is shown.
            </p>
          )}
        </>
      )}

      {mode === 'other' && (
        <Field label="Ref" hint="A branch, tag or commit. If it does not exist, the source becomes unavailable at the next refresh, and its job under Activity gives git's reason.">
          <Input
            className="mono"
            value={value}
            // The box stays while someone types in it, also when what is typed so far names a listed branch.
            onChange={(e) => { setChosen('other'); onChange(e.target.value); }}
            placeholder="HEAD"
          />
        </Field>
      )}
      {mode === 'other' && shadowed && (
        <p className="dim m-0 text-xs">
          <span className="mono">{value}</span> is the name of both a tag and a branch in this repository. git uses
          the tag, so the tag is indexed. To index the branch, choose A branch above and pick it from the list.
        </p>
      )}
    </div>
  );
}

/**
 * The offer to follow a branch's upstream in its place, or why it cannot be: an upstream
 * the server refuses would only be refused again on save.
 */
function FollowUpstream({ upstream, onFollow }: { upstream: GitUpstream; onFollow: (name: string) => void }) {
  if (upstream.refusal)
    return (
      <span>
        <bdi className="mono">{upstream.shortName}</bdi> cannot be followed instead. {upstream.refusal}
      </span>
    );

  // type="button": this sits inside the add dialog's form, and a button there submits by
  // default, which added the source before the ref changed.
  return (
    <Button type="button" size="xs" onClick={() => onFollow(upstream.name)}>
      Follow {upstream.shortName} instead
    </Button>
  );
}

/**
 * One ref in the picker. Short on purpose: an item's text is also what the closed select
 * shows. A name the server refuses is listed, disabled, with the reason in its text, so a
 * branch that exists is never simply missing. The reason is not a title: a disabled item
 * takes no pointer events, so nothing could hover it.
 */
function RefItem({ r, children }: { r: GitRef; children: React.ReactNode }) {
  return (
    <SelectItem value={r.name} disabled={!!r.refusal}>
      <bdi className="mono">{refLabel(r.name)}</bdi>
      {/* The separator is a text node of its own. Inside the span, its leading space was
          at an element's edge, which an accessible name drops: "main· 52 behind". */}
      {(r.refusal || children) && ' · '}
      <span className="dim text-xs">{r.refusal ? `cannot be followed. ${r.refusal}` : children}</span>
    </SelectItem>
  );
}
