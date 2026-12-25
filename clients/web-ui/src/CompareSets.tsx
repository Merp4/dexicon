import { useState, type FormEvent } from 'react';
import { api, type ChunkSet, type Corpus, type SearchHit, type SearchResult } from './api';
import { citationOf } from './hitContext';
import type { SearchMode } from './searchState';
import { count } from './lib/units';
import { Badge, Button, ErrorBanner, Input, Modal, Notice, Segmented, Spinner } from './ui';

/** How many results each set is asked for. */
const RESULTS = 10;

/** A file in one set's results: its best passage, its place, and its place in the other set's results. */
export interface RankedFile {
  hit: SearchHit;
  rank: number;
  /** Null when the other set's results do not hold the file. */
  otherRank: number | null;
}

const fileOf = (hit: SearchHit) => `${hit.sourceId ?? ''}\n${hit.filePath}`;

/** The files of a result list in order, each once, at its best passage. */
function filesOf(hits: SearchHit[]): Map<string, SearchHit> {
  const files = new Map<string, SearchHit>();
  for (const hit of hits) if (!files.has(fileOf(hit))) files.set(fileOf(hit), hit);
  return files;
}

/**
 * One list's files with their places in the other. By file, because two sets cut the same file into different passages, and
 * by place, because scores from different models or framings are not on one scale.
 */
export function rankedAgainst(hits: SearchHit[], other: SearchHit[]): RankedFile[] {
  const places = new Map([...filesOf(other).keys()].map((key, i) => [key, i + 1]));
  return [...filesOf(hits)].map(([key, hit], i) => ({ hit, rank: i + 1, otherRank: places.get(key) ?? null }));
}

/** What a file's place in the candidate set is against its place in the current one. */
export function movement({ rank, otherRank }: RankedFile): { text: string; tone: 'ok' | 'warn' | undefined } {
  if (otherRank == null) return { text: 'new', tone: 'ok' };
  if (otherRank === rank) return { text: 'same', tone: undefined };
  return otherRank > rank ? { text: `up from ${otherRank}`, tone: 'ok' } : { text: `down from ${otherRank}`, tone: 'warn' };
}

/**
 * One query searched in the corpus's default set and in another, side by side, to read before promoting. Search takes a set by
 * its `corpus:set` name, so this asks for nothing a caller could not.
 */
export function CompareSetsModal({
  corpus,
  current,
  candidate,
  onClose,
}: {
  corpus: Corpus;
  current: ChunkSet;
  candidate: ChunkSet;
  onClose: () => void;
}) {
  const [query, setQuery] = useState('');
  const [mode, setMode] = useState<SearchMode>('hybrid');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [answers, setAnswers] = useState<{ current: SearchResult; candidate: SearchResult } | null>(null);

  async function compare(e: FormEvent) {
    e.preventDefault();
    const text = query.trim();
    // One comparison at a time: the button is disabled while one runs, and a disabled button also stops Enter.
    if (!text || busy) return;
    setBusy(true);
    setError(null);
    setAnswers(null);
    const search = (set: ChunkSet) => api.search({ query: text, mode, limit: RESULTS, corpus: [`${corpus.name}:${set.name}`] });
    try {
      const [a, b] = await Promise.all([search(current), search(candidate)]);
      setAnswers({ current: a, candidate: b });
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  }

  const before = answers && rankedAgainst(answers.current.hits, answers.candidate.hits);
  const after = answers && rankedAgainst(answers.candidate.hits, answers.current.hits);
  const degraded = answers && (answers.current.degradedReason ?? answers.candidate.degradedReason);

  return (
    <Modal title={`Compare ${corpus.name}:${current.name} with ${candidate.name}`} onClose={onClose} width={1000}>
      <div className="grid gap-3">
        <form onSubmit={(e) => void compare(e)} className="flex flex-wrap items-center gap-2">
          <Input
            autoFocus
            className="min-w-48 flex-1"
            aria-label="Query"
            placeholder="A question this corpus should answer"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
          <Segmented
            label="Search mode"
            value={mode}
            onChange={setMode}
            options={[
              { value: 'hybrid', label: 'hybrid' },
              { value: 'semantic', label: 'semantic' },
              { value: 'keyword', label: 'keyword' },
            ]}
          />
          <Button type="submit" variant="primary" disabled={busy || !query.trim()}>{busy ? <Spinner /> : 'Compare'}</Button>
        </form>

        <ErrorBanner error={error} onDismiss={() => setError(null)} />
        {candidate.pendingCount > 0 && (
          <Notice tone="warn">
            {candidate.name} is still indexing, so its results are incomplete.
          </Notice>
        )}
        {degraded && <Notice tone="warn">{degraded}</Notice>}

        {before && after && (
          <>
            <p className="dim m-0 text-xs" role="status">
              {before.length === 0 && after.length === 0
                ? 'Neither set returned a result.'
                : `${after.filter((f) => f.otherRank != null).length} of ${count(after.length, 'file')} from ${candidate.name} are also in the results from ${current.name}. Each set was asked for ${RESULTS} results; a file is listed once, at its best passage.`}
            </p>
            <div className="grid gap-4 md:grid-cols-2">
              <Column title={`${corpus.name}:${current.name}`} note="search uses this set" files={before} badge={(f) => (f.otherRank == null ? { text: `not in ${candidate.name}`, tone: 'warn' } : null)} />
              <Column title={`${corpus.name}:${candidate.name}`} files={after} badge={movement} />
            </div>
          </>
        )}
      </div>
    </Modal>
  );
}

function Column({
  title,
  note,
  files,
  badge,
}: {
  title: string;
  note?: string;
  files: RankedFile[];
  badge: (file: RankedFile) => { text: string; tone: 'ok' | 'warn' | undefined } | null;
}) {
  return (
    <section aria-label={title} className="min-w-0">
      <h3 className="mono m-0 text-sm [overflow-wrap:anywhere]">
        {title}
        {note && <span className="dim font-sans text-xs font-normal"> {note}</span>}
      </h3>
      {files.length === 0 && <p className="dim mt-2 mb-0 text-sm">No results.</p>}
      <ol className="m-0 mt-2 grid list-none gap-1.5 p-0">
        {files.map((file) => {
          const mark = badge(file);
          return (
            <li key={fileOf(file.hit)}>
              <details className="rounded-md border border-border px-2.5 py-1.5 text-sm">
                <summary className="cursor-pointer">
                  <span className="tabular-nums">{file.rank}.</span>{' '}
                  <span className="mono [overflow-wrap:anywhere]">{citationOf(file.hit)}</span>{' '}
                  {mark && <Badge tone={mark.tone}>{mark.text}</Badge>}
                  {file.hit.section && <span className="dim block text-xs [overflow-wrap:anywhere]">{file.hit.section}</span>}
                </summary>
                <p className="mt-1.5 mb-0 max-h-60 overflow-y-auto text-xs whitespace-pre-wrap [overflow-wrap:anywhere]">{file.hit.content}</p>
              </details>
            </li>
          );
        })}
      </ol>
    </section>
  );
}
