import { useEffect, useId, useRef, useState, type Ref } from 'react';
import { Check } from 'lucide-react';
import { cn } from 'cn';
import { Input } from './ui';

export interface Suggestion {
  value: string;
  /** What the list shows and typing is matched against, where it differs from the value. */
  label?: string;
  /** Shown at the end of the row. */
  note?: string;
}

/** The suggestions whose value or label holds the text, ignoring case. All of them while the box is empty. */
export function matching(options: Suggestion[], text: string): Suggestion[] {
  const needle = text.trim().toLowerCase();
  if (needle === '') return options;
  return options.filter((o) => o.value.toLowerCase().includes(needle) || (o.label ?? '').toLowerCase().includes(needle));
}

/** The suggestion the text names in full: its value, its label, or the part of the label in brackets, ignoring case. */
export function named(options: Suggestion[], text: string): Suggestion | undefined {
  const name = text.trim().toLowerCase();
  if (name === '') return undefined;
  return options.find((o) => o.value.toLowerCase() === name)
    ?? options.find((o) => {
      const label = (o.label ?? '').toLowerCase();
      return label === name || label.endsWith(`(${name})`);
    });
}

/**
 * A text box that lists the values it can take, narrowed by what is typed.
 *
 * With `selected`, it chooses any number of them: the list stays open and ticks what is chosen. Without it, choosing one
 * replaces the text, and text that is not in the list is kept, because the list is only a suggestion.
 */
export function SuggestInput({
  text,
  onText,
  options,
  onPick,
  selected,
  placeholder,
  onLeave,
  className,
  inputRef,
  'aria-label': ariaLabel,
}: {
  text: string;
  onText: (text: string) => void;
  options: Suggestion[];
  onPick: (value: string) => void;
  selected?: string[];
  placeholder?: string;
  /** The text is left as it stands: the focus moves away, or Enter is pressed with no row to choose. */
  onLeave?: () => void;
  className?: string;
  inputRef?: Ref<HTMLInputElement>;
  /** For a box outside a Field, which names its own control. */
  'aria-label'?: string;
}) {
  const listId = useId();
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(-1);
  // The text a choice put in the box, which would narrow the list to that value alone. The box may open holding one.
  const [picked, setPicked] = useState<string | null>(text);
  const shown = !selected && text === picked ? options : matching(options, text);
  const listed = open && shown.length > 0;
  const current = listed && active >= 0 && active < shown.length ? active : -1;

  const list = useRef<HTMLUListElement>(null);
  useEffect(() => {
    if (current >= 0) list.current?.children[current]?.scrollIntoView?.({ block: 'nearest' });
  }, [current]);

  /** The row Enter would choose after typing: the one named in full, or else the first that is not chosen yet. */
  function firstRow(typed: string): number {
    const rows = matching(options, typed);
    const exact = named(rows, typed);
    if (exact) return selected?.includes(exact.value) ? -1 : rows.indexOf(exact);
    return rows.findIndex((o) => !selected?.includes(o.value));
  }

  function pick(value: string) {
    onPick(value);
    setActive(-1);
    if (!selected) {
      setPicked(value);
      setOpen(false);
    }
  }

  function onKeyDown(e: React.KeyboardEvent) {
    // The keys belong to an input method while it composes a character.
    if (e.nativeEvent.isComposing) return;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      setOpen(true);
      const step = e.key === 'ArrowDown' ? 1 : -1;
      const from = current < 0 && step < 0 ? 0 : current;
      if (shown.length) setActive((from + step + shown.length) % shown.length);
    } else if (e.key === 'Enter' && current >= 0) {
      // Chooses the row. Without one, Enter submits the form as it does in any other field.
      e.preventDefault();
      pick(shown[current].value);
    } else if (e.key === 'Enter' && selected && text.trim() !== '') {
      // Text that is not a choice would be left out of the form's request, so it is settled first.
      e.preventDefault();
      onLeave?.();
    } else if (e.key === 'Enter') {
      setOpen(false);
    } else if (e.key === 'Escape' && listed) {
      e.preventDefault();
      e.stopPropagation();
      setOpen(false);
      setActive(-1);
    }
  }

  return (
    <div className={cn('relative', className)}>
      <Input
        ref={inputRef}
        aria-label={ariaLabel}
        role="combobox"
        autoComplete="off"
        aria-autocomplete="list"
        aria-expanded={listed}
        aria-controls={listed ? listId : undefined}
        aria-activedescendant={current >= 0 ? `${listId}-${current}` : undefined}
        placeholder={placeholder}
        value={text}
        onChange={(e) => {
          onText(e.target.value);
          setPicked(null);
          setOpen(true);
          // Several are chosen by typing part of a name and pressing Enter. A single box may keep text that is not listed,
          // so there Enter submits what was typed unless a row was reached with the arrow keys.
          setActive(selected && e.target.value.trim() !== '' ? firstRow(e.target.value) : -1);
        }}
        onClick={() => setOpen(true)}
        onBlur={() => {
          setOpen(false);
          setActive(-1);
          onLeave?.();
        }}
        onKeyDown={onKeyDown}
      />
      {listed && (
        <ul
          ref={list}
          id={listId}
          // Kept from taking the focus, which would close the list before the click arrives.
          onMouseDown={(e) => e.preventDefault()}
          role="listbox"
          aria-label="Suggestions"
          aria-multiselectable={selected ? true : undefined}
          className="absolute inset-x-0 top-full z-50 m-0 mt-1 max-h-64 list-none overflow-y-auto rounded-md border bg-popover p-1 text-popover-foreground shadow-md"
        >
          {shown.map((o, i) => (
            <li
              key={o.value}
              id={`${listId}-${i}`}
              role="option"
              aria-selected={selected ? selected.includes(o.value) : o.value === text}
              className={cn('flex cursor-default items-center gap-2 rounded-sm px-2 py-1.5 text-sm wrap-anywhere hover:bg-accent', i === current && 'bg-accent text-accent-foreground forced-colors:outline-2 forced-colors:-outline-offset-2 forced-colors:outline-[Highlight]')}
              onClick={() => pick(o.value)}
            >
              {selected && <Check aria-hidden className={cn('size-4 shrink-0', !selected.includes(o.value) && 'invisible')} />}
              <span className="min-w-0 flex-1">{o.label ?? o.value}</span>
              {o.note && <span className="dim max-w-[50%] text-right text-xs">{o.note}</span>}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
