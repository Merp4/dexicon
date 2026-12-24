import { useId } from 'react';
import { ChevronRight } from 'lucide-react';
import { cn } from 'cn';
import { CheckField, Field, Input } from './ui';
import {
  MAX_CHARS_PER_HIT, activeFilterCount, charsPerHitProblem, type SearchDraft,
} from './searchState';

/**
 * The search form's less-used filters, behind a disclosure that says how many are set, whether it is open or closed.
 *
 * Each field is a parameter of `POST /api/search`. The text fields are trimmed and sent only when they hold something, and
 * "one hit per title" and "characters per hit" take the server's default until they are changed.
 */
export function SearchFilterPanel({
  draft,
  onChange,
  open,
  onOpenChange,
}: {
  draft: SearchDraft;
  onChange: (patch: Partial<SearchDraft>) => void;
  open: boolean;
  onOpenChange: (open: boolean) => void;
}) {
  const panelId = useId();
  const active = activeFilterCount(draft);
  const charsProblem = charsPerHitProblem(draft.maxChars);

  return (
    <div className="grid gap-3">
      <button
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={() => onOpenChange(!open)}
        className="flex w-fit items-center gap-1.5 rounded-sm text-sm font-semibold outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
      >
        <ChevronRight aria-hidden className={cn('size-4 shrink-0 transition-transform', open && 'rotate-90')} />
        Filters
        {/* The space is for the accessible name: the gap between flex items is visual only. */}
        {active > 0 && <>{' '}<span className="dim text-xs font-normal">{active} active</span></>}
      </button>

      {/* The Search button is disabled while the field is invalid, so the reason is not left behind a closed panel. */}
      {!open && charsProblem && (
        <p role="alert" className="m-0 text-xs text-[var(--danger-text)]">Characters per hit: {charsProblem}.</p>
      )}

      {open && (
        <div id={panelId} className="grid gap-x-4 gap-y-0 sm:grid-cols-2">
          <Field label="Path prefix" hint="Files under a folder or a file, relative to the source root, such as src/Auth.">
            <Input value={draft.pathPrefix} onChange={(e) => onChange({ pathPrefix: e.target.value })} />
          </Field>
          <Field label="Source" hint="A source root as search results cite it. A parent folder matches everything beneath it.">
            <Input value={draft.source} onChange={(e) => onChange({ source: e.target.value })} />
          </Field>
          <Field label="Language">
            <Input value={draft.language} onChange={(e) => onChange({ language: e.target.value })} />
          </Field>
          <Field label="Symbol">
            <Input value={draft.symbol} onChange={(e) => onChange({ symbol: e.target.value })} />
          </Field>
          <Field label="Exact phrase" hint="Words in this order. Searched on its own when the query is empty.">
            <Input value={draft.phrase} onChange={(e) => onChange({ phrase: e.target.value })} />
          </Field>
          <Field
            label="Characters per hit"
            hint={charsProblem
              ? <span role="alert" className="text-[var(--danger-text)]">{charsProblem}.</span>
              : 'Empty uses the server default. 0 returns whole chunks.'}
          >
            <Input
              type="number"
              min={0}
              max={MAX_CHARS_PER_HIT}
              inputMode="numeric"
              aria-invalid={charsProblem !== null || undefined}
              value={draft.maxChars}
              onChange={(e) => onChange({ maxChars: e.target.value })}
            />
          </Field>

          <div className="sm:col-span-2">
            <CheckField
              label="One hit per title"
              hint="Documents that share a title, such as a PDF and its EPUB, return one hit."
              // Back on is the server's default, which is stored as no choice so that it is not sent and not counted.
              checked={draft.distinctTitles ?? true}
              onChange={(on) => onChange({ distinctTitles: on ? null : false })}
            />
          </div>

        </div>
      )}
    </div>
  );
}
