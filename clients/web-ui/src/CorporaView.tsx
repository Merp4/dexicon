import { useRef, useState } from 'react';
import { isRunning, type Corpus, type Progress } from './api';
import {
  Badge,
  Button,
  CardButton,
  Empty,
  Input,
  MultiSelect,
  Select,
  SelectItem,
  localTime,
  relativeTime,
  stateTone,
} from './ui';
import { Plus, RefreshCw } from 'lucide-react';
import { count, unitFor } from './lib/units';
import {
  CORPORA_SORTS,
  CORPUS_STATES,
  corporaListed,
  NO_CORPORA_FILTER,
  type CorporaFilter,
  type CorporaSort,
} from './corporaList';
import { ProgressBar } from './ProgressBar';
import { CreateCorpusModal } from './CreateCorpusModal';

// ── Corpora ─────────────────────────────────────────────────────────────────

/** The corpus states, in the order the State filter lists them, as the API sends them. */
export function CorporaView({
  corpora,
  listed = true,
  live,
  onRefresh,
  onOpen,
  filter,
  onFilter,
  sort,
  onSort,
}: {
  corpora: Corpus[];
  /** Whether the list has loaded. Until it has, an empty list says nothing about the corpora there are. */
  listed?: boolean;
  live: Record<string, Progress>;
  onRefresh: () => Promise<void>;
  onOpen: (name: string) => void;
  filter: CorporaFilter;
  onFilter: (next: CorporaFilter) => void;
  sort: CorporaSort;
  onSort: (next: CorporaSort) => void;
}) {
  const [creating, setCreating] = useState(false);
  const filterText = useRef<HTMLInputElement>(null);
  const { text, states } = filter;
  const byText = text.trim() !== '';
  const shown = corporaListed(corpora, filter, sort);
  const noMatch = byText && states.length > 0
    ? 'No corpus in the states you chose has that text in its name, description or source folders.'
    : byText ? 'No corpus has that text in its name, description or source folders.' : 'No corpus is in the states you chose.';

  return (
    <div className="grid gap-4">
      <div className="flex justify-between items-center">
        <h1 className="m-0 text-lg">Corpora</h1>
        <Button variant="primary" onClick={() => setCreating(true)}><Plus />New corpus</Button>
      </div>

      {corpora.length > 0 && (
        <div className="flex flex-wrap items-center gap-2">
          <Input
            ref={filterText}
            className="w-64"
            type="search"
            aria-label="Name, description or source folder contains"
            placeholder="Name, description or source"
            value={text}
            onChange={(e) => onFilter({ ...filter, text: e.target.value })}
          />
          <MultiSelect
            className="min-w-36"
            aria-label="State"
            noneLabel="Any state"
            summary={(n) => `${n} states`}
            options={CORPUS_STATES}
            labelOf={(s) => s[0].toUpperCase() + s.slice(1)}
            value={states}
            onToggle={(s, on) => onFilter({ ...filter, states: CORPUS_STATES.filter((x) => (x === s ? on : states.includes(x))) })}
            onClear={() => onFilter({ ...filter, states: [] })}
          />
          <span className="flex items-center gap-2">
            <span aria-hidden className="dim text-xs whitespace-nowrap">Sort by</span>
            <Select
              className="w-fit min-w-36"
              aria-label="Sort by"
              value={sort}
              onValueChange={(next) => onSort(next as CorporaSort)}
            >
              {Object.entries(CORPORA_SORTS).map(([value, label]) => <SelectItem key={value} value={value}>{label}</SelectItem>)}
            </Select>
          </span>
          {/* Always mounted: a live region inserted with its first content is often not announced. */}
          <span className="dim text-xs" aria-live="polite">
            {byText || states.length > 0 ? `${shown.length} of ${count(corpora.length, 'corpus', 'corpora')}` : ''}
          </span>
        </div>
      )}

      {!listed ? (
        <Empty title="The corpus list did not load" action={<Button onClick={() => void onRefresh()}><RefreshCw />Try again</Button>} />
      ) : corpora.length === 0 ? (
        <Empty
          title="No corpora yet"
          hint="A corpus is a named body of content: a repository, a folder of docs, a PDF library."
          action={<Button variant="primary" onClick={() => setCreating(true)}><Plus />Create the first one</Button>}
        />
      ) : shown.length === 0 ? (
        <Empty
          title="No corpus matches"
          hint={noMatch}
          // The button goes with this message, so the focus moves to the filter it cleared.
          action={<Button onClick={() => { onFilter(NO_CORPORA_FILTER); filterText.current?.focus(); }}>Clear the filters</Button>}
        />
      ) : (
        <div className="grid gap-3">
          {shown.map(({ corpus: c, folders }) => {
            const job = live[c.id];
            const running = isRunning(job);
            return (
              <CardButton key={c.id} onClick={() => onOpen(c.name)}>
                <div className="flex gap-2 items-center flex-wrap">
                  <strong>{c.name}</strong>
                  <Badge tone={stateTone(c.state)}>{c.state}</Badge>
                  <span className="flex-1" />
                  <span className="dim text-xs" title={localTime(c.lastIndexedUtc)}>{c.lastIndexedUtc ? `indexed ${relativeTime(c.lastIndexedUtc)}` : 'not indexed yet'}</span>
                </div>

                {c.description && <p className="dim mt-1.5 mx-0 mb-0 text-sm">{c.description}</p>}
                {/* Nothing else on the card holds the text that was typed. */}
                {folders.length > 0 && (
                  <p className="mt-1.5 mx-0 mb-0 text-xs wrap-anywhere">
                    Source folder: {folders[0]}{folders.length > 1 && ` and ${folders.length - 1} more`}
                  </p>
                )}

                <div className="dim mt-2 text-xs flex gap-3.5 flex-wrap">
                  <span>{c.fileCount.toLocaleString()} {unitFor(c.sources, c.fileCount)}</span>
                  <span>{count(c.chunkCount, 'chunk')}</span>
                  {/* Discovered by a sweep and not yet indexed. Separate from the file count,
                      which is what is searchable: a corpus added while another indexes used to
                      read as empty until its turn came round. */}
                  {c.pendingCount > 0 && (
                    <span title="found in the source folders, not indexed yet">
                      {c.pendingCount.toLocaleString()} awaiting indexing
                    </span>
                  )}
                  {c.skippedCount > 0 && <span>{c.skippedCount.toLocaleString()} skipped</span>}
                  {c.failedCount > 0 && <span className="text-[var(--danger-text)]">{c.failedCount.toLocaleString()} failed</span>}
                  {/* The default set is what this corpus answers to unqualified. */}
                  <span className="mono">
                    {c.chunkSets.find((s) => s.isDefault)?.embeddingModel ?? c.chunkSets[0]?.embeddingModel ?? '—'}
                  </span>
                  {c.chunkSets.length > 1 && <span>{c.chunkSets.length} chunk sets</span>}
                </div>

                {running && <ProgressBar job={job} sources={c.sources} />}
              </CardButton>
            );
          })}
        </div>
      )}

      {/* The filters are cleared, or they could hide the corpus just made. */}
      {creating && (
        <CreateCorpusModal
          onClose={() => setCreating(false)}
          onCreated={async () => { setCreating(false); onFilter(NO_CORPORA_FILTER); await onRefresh(); }}
        />
      )}
    </div>
  );
}
