import { useEffect, useId, useRef, useState } from 'react';
import { ChevronRight, X } from 'lucide-react';
import { cn } from 'cn';
import { api, type LanguageFiles } from './api';
import { SuggestInput, named, type Suggestion } from './SuggestInput';
import { CheckField, Field, Input } from './ui';
import {
  MAX_CHARS_PER_HIT, activeFilterCount, charsPerHitProblem, languagesOf, type SearchDraft,
} from './searchState';

/**
 * What to show for a language whose name in the index is not how a person would write it. Typing is matched against it, so
 * the row for `text` names the document formats that the index files under it.
 */
const LANGUAGE_LABEL: Record<string, string> = {
  cpp: 'cpp (C++)',
  csharp: 'csharp (C#)',
  fsharp: 'fsharp (F#)',
  text: 'text (PDF, Word, PowerPoint, EPUB, transcripts, commits, other files)',
  vb: 'vb (Visual Basic)',
};

/**
 * The File type filter, which is `language` in the request. Chooses the languages a hit may be in, from those the corpora in scope hold. When that list is empty or cannot be read, a
 * name can still be typed, and the server refuses one that it does not know.
 */
function LanguageFilter({ scope, value, onChange }: { scope: string[]; value: string; onChange: (value: string) => void }) {
  const [text, setText] = useState('');
  /** Undefined while the list is on its way, and null when it could not be read. */
  const [found, setFound] = useState<LanguageFiles[] | null | undefined>(undefined);
  const box = useRef<HTMLInputElement>(null);
  /** The box was left with text that names no single language, so it is not part of the search. */
  const [unused, setUnused] = useState(false);
  /** The text was left before the list arrived, so nothing has checked it yet. */
  const unchecked = useRef(false);
  const chosen = languagesOf(value);
  const key = scope.join(',');

  useEffect(() => {
    let left = false;
    setFound(undefined);
    void (async () => {
      try {
        const answer = await api.listLanguages(scope);
        if (!left) setFound(answer);
      } catch {
        if (!left) setFound(null);
      }
    })();
    return () => { left = true; };
    // `key` is the scope's content: the list is a new array on each render.
  }, [key]);

  const options: Suggestion[] = (found ?? []).map((l) => ({
    value: l.language,
    label: LANGUAGE_LABEL[l.language],
    note: `${l.files.toLocaleString()} ${l.files === 1 ? 'file' : 'files'}`,
  }));

  const set = (names: string[]) => onChange(names.join(','));
  const toggle = (name: string) => {
    set(chosen.includes(name) ? chosen.filter((c) => c !== name) : [...chosen, name]);
    setText('');
    setUnused(false);
  };

  /**
   * Decides what becomes of text left in the box, which would otherwise be missing from the search without a word. A
   * language named in full is taken as chosen, and so is any text when there is no list to check it against. The form says
   * when it uses neither.
   */
  function settle() {
    const typed = text.trim();
    if (typed === '') return;
    // What is chosen stays known by its name and label when the scope no longer holds it.
    const known = [...options, ...chosen.map((c) => ({ value: c, label: LANGUAGE_LABEL[c] }))];
    const noList = found !== undefined && options.length === 0;
    const name = named(known, typed)?.value ?? (noList ? typed : null);
    unchecked.current = found === undefined;
    if (name === null) {
      setUnused(true);
      return;
    }
    if (!chosen.includes(name)) set([...chosen, name]);
    setText('');
    setUnused(false);
  }

  // Text left while the list was on its way is looked at again when the list arrives. Text that a list has already refused
  // is not, because a scope with no list would then take it.
  useEffect(() => {
    if (unused && unchecked.current && found !== undefined) settle();
  }, [found]);

  return (
    <>
      <SuggestInput
        inputRef={box}
        text={text}
        onText={(typed) => {
          setText(typed);
          setUnused(false);
        }}
        options={options}
        selected={chosen}
        onPick={toggle}
        placeholder={chosen.length ? 'Add another file type' : 'Any file type'}
        onLeave={settle}
      />
      {unused && (
        <p role="alert" className="m-0 text-xs text-[var(--danger-text)]">
          The search does not use the text in this box. Choose a file type from the list.
        </p>
      )}
      {chosen.length > 0 && (
        <div className="flex flex-wrap gap-1.5">
          {chosen.map((name) => (
            <button
              key={name}
              type="button"
              aria-label={`Remove ${name}`}
              onClick={() => {
                toggle(name);
                // The button goes with the name, and would take the focus with it.
                box.current?.focus();
              }}
              className="flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs wrap-anywhere outline-none hover:bg-accent focus-visible:ring-[3px] focus-visible:ring-ring/50"
            >
              {name}
              <X aria-hidden className="size-3" />
            </button>
          ))}
        </div>
      )}
    </>
  );
}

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
  scope = [],
  sources = [],
}: {
  draft: SearchDraft;
  onChange: (patch: Partial<SearchDraft>) => void;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** The corpora and chunk sets searched, which decide the languages offered. Empty is every corpus. */
  scope?: string[];
  /** The folders of the corpora searched, which the Source field suggests. */
  sources?: Suggestion[];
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
          <Field label="Path prefix" hint="Only search this folder or file, such as src/Auth. The path starts inside the source, so leave out the source's own folder.">
            <Input value={draft.pathPrefix} onChange={(e) => onChange({ pathPrefix: e.target.value })} />
          </Field>
          <Field label="Source" hint="Only search files from this source folder. To search several sources at once, type the folder that contains them.">
            <SuggestInput
              text={draft.source}
              onText={(source) => onChange({ source })}
              options={sources}
              onPick={(source) => onChange({ source })}
              placeholder="Any source"
            />
          </Field>
          <Field label="File type" hint="Only search these types of file, such as C#, Markdown or SQL. You can choose several.">
            <LanguageFilter scope={scope} value={draft.language} onChange={(language) => onChange({ language })} />
          </Field>
          <Field label="Symbol" hint="Only search code that declares this class, function or other name, such as SearchService. Leave out the namespace, and use the same upper and lower case as the code. Works for C#, TypeScript, JavaScript, Python, Go, Rust and Java, but does not find every method, for example those of TypeScript and JavaScript classes.">
            <Input value={draft.symbol} onChange={(e) => onChange({ symbol: e.target.value })} />
          </Field>
          <Field label="Exact phrase" hint="Only show results that contain these words next to each other, in this order. You can leave the query empty and search for the phrase alone.">
            <Input value={draft.phrase} onChange={(e) => onChange({ phrase: e.target.value })} />
          </Field>
          <Field
            label="Characters per hit"
            hint={charsProblem
              ? <span role="alert" className="text-[var(--danger-text)]">{charsProblem}.</span>
              : 'How much text to show for each result. Leave this empty for the server default, or enter 0 to show whole chunks.'}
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
              hint="Show one result per file. The same document in two formats in one folder, such as a PDF and an EPUB, counts as one file. If other files have exactly the same text as a result, the result lists them instead of showing each one."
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
