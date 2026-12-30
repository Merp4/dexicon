import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router';
import { type Health } from './api';
import { Badge, Button, Notice } from './ui';
import { TriangleAlert } from 'lucide-react';
import { toPath } from './route';

export function HealthDots({ health, connected, stale }: { health: Health | null; connected: boolean; stale: boolean }) {
  const [open, setOpen] = useState(false);
  const wrapper = useRef<HTMLDivElement>(null);

  // Escape and a click elsewhere, which is what every other popover on the web does and
  // what the rest of this app's dialogs already do. Without them the panel could only be
  // dismissed by finding the button again, so it sat over the page while you worked.
  useEffect(() => {
    if (!open) return;

    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && setOpen(false);
    const onPointer = (e: PointerEvent) => {
      if (!wrapper.current?.contains(e.target as Node)) setOpen(false);
    };

    document.addEventListener('keydown', onKey);
    document.addEventListener('pointerdown', onPointer);
    return () => {
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('pointerdown', onPointer);
    };
  }, [open]);

  // A dev tool that hides whether its dependencies are healthy wastes an hour of
  // someone's day per incident. One that cries wolf wastes just as much, so an
  // unknown state is grey, never red.
  const dot = (ok: boolean | undefined) => ({
    width: 8,
    height: 8,
    borderRadius: '50%',
    background: ok === undefined ? 'var(--text-dim)' : ok ? 'var(--ok)' : 'var(--danger)',
    opacity: stale ? 0.55 : 1,
    display: 'inline-block',
  });

  const missing = health?.missingModels ?? [];
  // Guarded for the same reason: a container built before the field answers without it.
  const changed = health?.changedModels ?? [];
  const reframed = health?.changedFramings ?? [];
  const missingText = missing.length > 0
    ? `${missing.length} embedding model${missing.length === 1 ? '' : 's'} a chunk set needs ` +
      `${missing.length === 1 ? 'is' : 'are'} missing`
    : '';
  const changedText = changed.length > 0
    ? `${changed.length} chunk set${changed.length === 1 ? '' : 's'} embedded by a model that has changed`
    : '';
  const reframedText = reframed.length > 0
    ? `${reframed.length} chunk set${reframed.length === 1 ? '' : 's'} embedded with a document framing that has changed`
    : '';

  return (
    <div className="sm:relative" ref={wrapper}>
      <Button
        onClick={() => setOpen((v) => !v)}
        aria-expanded={open}
        title={missingText || changedText || reframedText
          ? [missingText, changedText, reframedText].filter(Boolean).join('; ')
          : 'Dependency health'}
      >
        <span style={dot(health?.qdrant.reachable)} /> qdrant
        {/* The configured provider names itself. Hardcoding "ollama" labelled the dot
            with the wrong backend on any deployment whose default is not Ollama. */}
        <span className="ml-1.5" style={dot(health?.ollama.reachable)} /> {health?.ollama.provider ?? 'embeddings'}
        {/* Both dots can be green while a set is unsearchable, so the fault needs a mark
            of its own out here. Behind the click it is a fault the screen knows about and
            does not mention. */}
        {(missing.length > 0 || changed.length > 0 || reframed.length > 0) && (
          <>
            <TriangleAlert aria-hidden className="ml-1 size-3.5 text-[var(--warn-text)]" />
            {missing.length > 0 && (
              <span className="sr-only">
                {missing.length} embedding model{missing.length === 1 ? '' : 's'} missing
              </span>
            )}
            {changed.length > 0 && <span className="sr-only">{changedText}</span>}
            {reframed.length > 0 && <span className="sr-only">{reframedText}</span>}
          </>
        )}
        {stale && <span className="dim ml-1.5 text-xs">· checking</span>}
        {!connected && <span className="dim ml-1.5 text-xs">· reconnecting</span>}
      </Button>

      {/* The same entrance the dialogs use. This is the one panel in the app that is
          hand-rolled rather than a shadcn primitive, and it was the only one that appeared
          with a hard cut. `origin-top-right` so it grows from the button it belongs to
          rather than from its own middle. Reduced motion collapses the duration, handled
          once in index.css.

          Its width is the viewport's below the sm breakpoint and 330px from there. As a fixed
          330px box anchored to the right of the button it sat 84px off the left edge of a
          375px screen, where the wrapped bar leaves the button, and no scrolling reaches the
          part left of the viewport. Below sm the wrapper is not positioned, so the panel takes
          the bar (the header is `relative`) for its containing block and spans it, inset by
          the bar's own padding and no wider than 28rem, from its left edge. */}
      {open && health && (
        <div className="card absolute top-full right-4 left-4 z-20 mt-1 max-w-md origin-top-left p-3 text-xs shadow-lg animate-in fade-in-0 zoom-in-95 duration-150 sm:top-10 sm:right-0 sm:left-auto sm:mt-0 sm:w-[330px] sm:origin-top-right">
          <p className="mt-0 mx-0 mb-2 font-semibold">Qdrant</p>
          <p className="dim mono m-0 break-all">{health.qdrant.endpoint}</p>
          <p className="mt-1 mx-0 mb-3">
            <Badge tone={health.qdrant.reachable ? 'ok' : 'danger'}>{health.qdrant.reachable ? 'reachable' : 'unreachable'}</Badge>
          </p>

          {/* The provider's own name, not "Ollama": the default provider is configurable
              and the response has carried `provider` all along. */}
          <p className="mt-0 mx-0 mb-2 font-semibold">
            Embeddings <span className="dim font-normal">· {health.ollama.provider}</span>
          </p>
          <p className="dim mono m-0 break-all">{health.ollama.endpoint}</p>
          {/* Reachability, said the same way Qdrant says it. This badge used to carry the
              model name instead, so the panel never plainly answered the one question it
              exists for, and colour-coded a model name by whether the backend was up. */}
          <p className="mt-1 mx-0 mb-0">
            <Badge tone={health.ollama.reachable ? 'ok' : 'danger'}>
              {health.ollama.reachable ? 'reachable' : 'unreachable'}
            </Badge>
          </p>
          {/* The default model and its dimensionality used to sit here as two badges,
              which read as "this is what Dexicon embeds with" — true of nothing, since
              every set pins its own. It is also already on screen at the one moment it
              applies, in the corpus form. What belongs in a health panel is the inverse:
              a set whose model the provider no longer has. That set still says `ready`
              and its vectors are still in Qdrant, but its queries cannot be embedded.

              `missing`, not `health.missingModels`: the field is newer than the container
              a dev loop may be running against, and reading `.length` off the undefined it
              returns took the whole page down the moment the panel was opened. See the
              same note on a source's globs in CorpusDetail.tsx. */}
          {missing.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {missing.map((m) => (
                <Notice key={`${m.provider}/${m.model}`} tone="danger" className="text-xs">
                  <strong className="mono">{m.model}</strong> is gone from{' '}
                  <span className="mono">{m.provider}</span>, and{' '}
                  {m.sets.length === 1 ? 'a chunk set needs it' : `${m.sets.length} chunk sets need it`}:{' '}
                  <span className="mono">{m.sets.join(', ')}</span>. Searches of{' '}
                  {m.sets.length === 1 ? 'it' : 'them'} use keywords only until the model is
                  pulled again.
                </Notice>
              ))}
            </div>
          )}
          {/* A set that still answers, from two models. Nothing fails, which is why it needs saying:
              the model pulled under a name is not the one that embedded the set's files, so the
              files indexed since rank against the rest by a measure that means nothing. The fix is
              per set, the same as for a missing model. */}
          {changed.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {changed.map((c) => (
                <Notice key={c.set} tone="warn" className="text-xs">
                  <strong className="mono">{c.set}</strong> was built with an earlier version of{' '}
                  <span className="mono">{c.model}</span>. The current version returns different embeddings
                  (similarity {c.similarity.toFixed(3)}; 1 means identical). Files indexed since the change use
                  the current version, so results from this set may be less accurate. To fix this, run a full
                  reindex of its corpus.
                </Notice>
              ))}
            </div>
          )}
          {/* A set whose files were embedded under another document framing than its model's profile
              gives now. Saving a new or changed profile rebuilds the sets on it, so what reaches here is a framing that
              changed without a rebuild: a release adding a built-in entry. Queries use the current
              framing, and the stored vectors keep the old one. */}
          {reframed.length > 0 && (
            <div className="mt-2.5 grid gap-1.5">
              {reframed.map((c) => (
                <Notice key={c.set} tone="warn" className="text-xs">
                  <strong className="mono">{c.set}</strong> was last fully embedded with the document framing{' '}
                  <span className="mono">{c.recorded}</span> (the text added around each chunk before it is
                  embedded). The framing of <span className="mono">{c.model}</span> is now{' '}
                  <span className="mono">{c.current}</span>. Results from this set may
                  be less accurate until you run a full reindex of its corpus.
                </Notice>
              ))}
            </div>
          )}
          {health.ollama.error && (
            <p className="mt-2 mx-0 mb-0 text-[var(--danger-text)]">{health.ollama.error}</p>
          )}
          {!health.ollama.reachable && (
            <p className="dim mt-2 mx-0 mb-0">
              While the default model is unavailable, hybrid and semantic searches of its chunk sets use keywords
              only. Files that cannot be embedded are marked as failed, and the next refresh tries them again.
            </p>
          )}
          <p className="mt-3 mx-0 mb-0">
            <Link className="underline underline-offset-2" to={toPath({ view: 'dependencies' })} onClick={() => setOpen(false)}>Open Dependencies</Link>
          </p>
        </div>
      )}
    </div>
  );
}
