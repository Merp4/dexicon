import { useState, type FormEvent } from 'react';
import { api, type ChunkSet, type Corpus, type SearchHit, type SearchResult } from './api';
import { citationOf } from './hitContext';
import type { SearchMode } from './searchState';
import { count, unitFor } from './lib/units';
import { Badge, Button, ErrorBanner, Input, Modal, Notice, Segmented, Spinner } from './ui';

/** How many results each set is asked for. */
const RESULTS = 10;

/** A document in one set's results: its passage, its place, and its place in the other set's results. */
export interface RankedHit {
  hit: SearchHit;
  rank: number;
  /** Null when the other set's results do not hold the document. */
  otherRank: number | null;
}

/** The extensions the server extracts text from, which its title rule drops. */
const DOCUMENT_FORMAT = /(?<=[^/])\.(pdf|docx|pptx|epub|html?|ipynb)$/i;

/**
 * What makes two hits the same document, as `SearchPresentation.TitleKey` has it on the server. A result list holds one hit per
 * document, and with the PDF and the EPUB of one book in a corpus, each set may answer with a different one.
 */
export function documentOf(hit: Pick<SearchHit, 'filePath' | 'sourceRoot' | 'sourceId'>): string {
  const path = hit.filePath.replaceAll('\\', '/').replace(DOCUMENT_FORMAT, '');
  if (hit.sourceRoot == null) return `${hit.sourceId ?? ''}\0${path}`.toLowerCase();

  // The path from the workspace root, so that one file indexed through two overlapping sources is one document.
  const folder = hit.sourceRoot.replaceAll('\\', '/').replace(/^\/+|\/+$/g, '');
  return (folder ? `${folder}/${path}` : path).toLowerCase();
}

/**
 * One list's documents with their places in the other. By document, because two sets cut the same file into different passages,
 * and by place, because scores from different models or framings are not on one scale.
 */
export function rankedAgainst(hits: SearchHit[], other: SearchHit[]): RankedHit[] {
  const places = new Map(other.map((hit, i) => [documentOf(hit), i + 1]));
  // A file that a result names as having its text is in that list too, at that result's place, unless it has its own.
  // A copy that is itself a result of this list does not lend its place to another result. Two results naming the same
  // file that is not one of them can both take its place.
  other.forEach((hit, i) => hit.sameTextAt?.forEach((copy) => {
    if (!places.has(documentOf(copy))) places.set(documentOf(copy), i + 1);
  }));
  const results = new Set(hits.map(documentOf));
  const placeOf = (hit: SearchHit) => {
    const own = places.get(documentOf(hit));
    if (own != null) return own;
    const throughCopies = (hit.sameTextAt ?? []).map(documentOf).filter((file) => !results.has(file))
      .flatMap((file) => places.get(file) ?? []);
    return throughCopies.length > 0 ? Math.min(...throughCopies) : null;
  };
  return hits.map((hit, i) => ({ hit, rank: i + 1, otherRank: placeOf(hit) }));
}

type Mark = { text: string; tone: 'ok' | 'warn' | undefined };

/** Only in this list of results. The other set may hold the document further down. */
const ONLY_HERE: Mark = { text: 'only here', tone: 'warn' };

/** What a document's place in the candidate set is against its place in the current one. */
export function movement({ rank, otherRank }: RankedHit): Mark {
  if (otherRank == null) return ONLY_HERE;
  if (otherRank === rank) return { text: 'same', tone: undefined };
  return otherRank > rank ? { text: `up from ${otherRank}`, tone: 'ok' } : { text: `down from ${otherRank}`, tone: 'warn' };
}

/** A set's answer with the name it was asked under, so an answer on screen is not relabelled when the default changes. */
interface Answer {
  name: string;
  result: SearchResult;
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
  const [answers, setAnswers] = useState<{ current: Answer; candidate: Answer } | null>(null);

  async function compare(e: FormEvent) {
    e.preventDefault();
    const text = query.trim();
    // One comparison at a time: the button is disabled while one runs, and a disabled button also stops Enter.
    if (!text || busy) return;
    setBusy(true);
    setError(null);
    setAnswers(null);
    const search = async (set: ChunkSet): Promise<Answer> => {
      const name = `${corpus.name}:${set.name}`;
      return { name, result: await api.search({ query: text, mode, limit: RESULTS, corpus: [name] }) };
    };
    try {
      const [a, b] = await Promise.all([search(current), search(candidate)]);
      setAnswers({ current: a, candidate: b });
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  }

  const before = answers && rankedAgainst(answers.current.result.hits, answers.candidate.result.hits);
  const after = answers && rankedAgainst(answers.candidate.result.hits, answers.current.result.hits);
  const both = after?.filter((d) => d.otherRank != null).length ?? 0;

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
          <Button type="submit" variant="primary" disabled={busy || !query.trim()} aria-label={busy ? 'Comparing' : 'Compare'}>{busy ? <Spinner /> : 'Compare'}</Button>
        </form>

        <ErrorBanner error={error} onDismiss={() => setError(null)} />
        {[current, candidate].filter((set) => set.pendingCount > 0).map((set) => (
          <Notice key={set.id} tone="warn">
            {set.pendingCount.toLocaleString()} {unitFor(corpus.sources, set.pendingCount)} still to index in {set.name}, so its results are incomplete.
          </Notice>
        ))}
        {/* Always mounted, and never display:none: a live region that appears with its first content is often not announced. */}
        <p className="dim m-0 text-xs empty:sr-only" role="status">
          {answers && before && after
            && `${count(both, 'document')} in both lists. ${answers.current.name} returned ${before.length} and ${answers.candidate.name} returned ${after.length}, out of ${RESULTS} requested from each.`}
        </p>
        {answers && before && after && (
          <div className="grid gap-4 md:grid-cols-2">
            <Column answer={answers.current} hits={before} mark={(d) => (d.otherRank == null ? ONLY_HERE : null)} />
            <Column answer={answers.candidate} hits={after} mark={movement} />
          </div>
        )}
      </div>
    </Modal>
  );
}

function Column({ answer, hits, mark }: { answer: Answer; hits: RankedHit[]; mark: (hit: RankedHit) => Mark | null }) {
  const { name, result } = answer;
  return (
    <section aria-label={name} className="grid min-w-0 content-start gap-2">
      <h3 className="mono m-0 text-sm [overflow-wrap:anywhere]">{name}</h3>
      {/* On the set they are about: with two models, one can answer without its embeddings while the other does not. */}
      {result.degraded && <Notice tone="warn">{result.degradedReason}</Notice>}
      {result.note && <Notice tone="warn">{result.note}</Notice>}
      {hits.length === 0 && <p className="dim m-0 text-sm">No results.</p>}
      <ol className="m-0 grid list-none gap-1.5 p-0">
        {hits.map((ranked) => {
          const { hit, rank } = ranked;
          const badge = mark(ranked);
          return (
            <li key={documentOf(hit)}>
              <details className="rounded-md border border-border px-2.5 py-1.5 text-sm">
                <summary className="cursor-pointer">
                  <span className="tabular-nums">{rank}.</span>{' '}
                  <span className="mono [overflow-wrap:anywhere]">{citationOf(hit)}</span>{' '}
                  {badge && <Badge tone={badge.tone}>{badge.text}</Badge>}
                  {hit.section && <span className="dim block text-xs [overflow-wrap:anywhere]">{hit.section}</span>}
                </summary>
                <p className="mt-1.5 mb-0 max-h-60 overflow-y-auto text-xs whitespace-pre-wrap [overflow-wrap:anywhere]">{hit.content}</p>
              </details>
            </li>
          );
        })}
      </ol>
    </section>
  );
}
