import { useState } from 'react';
import { api, type Health } from './api';
import { Badge, Button, ErrorBanner, Spinner, localTime } from './ui';
import { Appearance } from './Appearance';
import { ConfigDownload } from './ConfigDownload';
import { ConfigUpload } from './ConfigUpload';
import { Row } from './Row';

// ── Settings ────────────────────────────────────────────────────────────────

/** Whether a service answers. Before the first health report there is nothing to say, which is not the same as no. */
function ReachableBadge({ reachable }: { reachable: boolean | undefined }) {
  if (reachable === undefined) return <Badge>not known yet</Badge>;
  return <Badge tone={reachable ? 'ok' : 'danger'}>{reachable ? 'reachable' : 'unreachable'}</Badge>;
}

/** The services Dexicon needs, whether each answers, and a check on demand. */
export function DependenciesView({ health }: { health: Health | null }) {
  // The dots in the header are a 15-second poll and keep their last known value on a
  // failure, which is right for a status light and wrong for "is it working NOW". This
  // asks, once, and reports what came back, including how long it took, because a
  // dependency that answers in eight seconds is a different problem from one that does
  // not answer at all.
  const [checking, setChecking] = useState(false);
  const [checked, setChecked] = useState<{ health: Health; tookMs: number } | null>(null);
  const [checkError, setCheckError] = useState<unknown>(null);

  const checkConnectivity = async () => {
    setChecking(true);
    setCheckError(null);
    const started = performance.now();
    try {
      setChecked({ health: await api.health(), tookMs: Math.round(performance.now() - started) });
    } catch (e) {
      setCheckError(e);
      setChecked(null);
    } finally {
      setChecking(false);
    }
  };

  return (
    <div className="grid gap-5 max-w-[680px]">
      <h1 className="m-0 text-lg">Dependencies</h1>

      <section className="card p-3.5">
        {/* Read-only: endpoints come from the environment. Making them editable here
            would mean storing them, and an endpoint is not a user preference. */}
        <div className="grid gap-2 text-sm">
          <Row label="Qdrant"><span className="mono">{health?.qdrant.endpoint ?? '—'}</span> <ReachableBadge reachable={health?.qdrant.reachable} /></Row>
          <Row label="Embeddings">
            <span className="mono">{health?.ollama.endpoint ?? '—'}</span>{' '}
            <ReachableBadge reachable={health?.ollama.reachable} />{' '}
            {health?.ollama.provider && <Badge>{health.ollama.provider}</Badge>}
          </Row>
          {/* "Model" implied the deployment had one. It has a default for new corpora;
              every chunk set records the model it was built with and keeps it. */}
          <Row label="Default model">
            <span className="mono">{health?.ollama.model ?? '—'}</span>
            {health?.ollama.dimensions ? ` · ${health.ollama.dimensions}d` : ''}
          </Row>
          <Row label="Corpora">{health?.corpora ?? 0}</Row>
        </div>

        <div className="mt-3">
          {/* The label stays put while it runs. Swapping it for a bare spinner left an
              unlabelled square where the button had been, and a screen reader reading a
              button with no name. */}
          <Button disabled={checking} onClick={() => void checkConnectivity()}>
            {checking ? <Spinner /> : null}
            {checking ? 'Checking…' : 'Check connectivity'}
          </Button>

          <ErrorBanner error={checkError} onDismiss={() => setCheckError(null)} />

          {checked && (
            <div className="mt-2.5 text-sm grid gap-1">
              <Row label="Checked">
                {localTime(new Date().toISOString())} · {checked.tookMs} ms
              </Row>
              <Row label="Qdrant">
                <Badge tone={checked.health.qdrant.reachable ? 'ok' : 'danger'}>
                  {checked.health.qdrant.reachable ? 'answered' : 'no answer'}
                </Badge>
              </Row>
              <Row label="Embeddings">
                <Badge tone={checked.health.ollama.reachable ? 'ok' : 'danger'}>
                  {checked.health.ollama.reachable ? 'answered' : 'no answer'}
                </Badge>{' '}
                {checked.health.ollama.error && (
                  <span className="dim text-xs">{checked.health.ollama.error}</span>
                )}
              </Row>
              {!checked.health.ollama.reachable && (
                <p className="dim m-0 text-xs">
                  While the default model is unavailable, hybrid and semantic searches of its chunk sets use keywords
                  only, and the response says so. Files that cannot be embedded are marked as failed, and the next
                  refresh tries them again.
                </p>
              )}
            </div>
          )}
        </div>
        <p className="dim text-xs mt-3 mx-0 mb-0">
          These come from the environment (DEXICON__QDRANT__ENDPOINT, DEXICON__OLLAMA__ENDPOINT) and are shown read-only.
        </p>
      </section>
    </div>
  );
}

export function SettingsView() {
  return (
    <div className="grid gap-5 max-w-[680px]">
      <h1 className="m-0 text-lg">General</h1>

      <Appearance />

      <section className="card grid gap-5 p-3.5">
        <h2 className="m-0 text-base">Configuration</h2>
        <ConfigDownload />
        <ConfigUpload />
      </section>
    </div>
  );
}
