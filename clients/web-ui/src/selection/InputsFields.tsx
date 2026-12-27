import type { Corpus } from '../api';
import { Field, MultiSelect, Notice, Textarea } from '../ui';

/** The server's limit on the text that says what belongs. */
export const CRITERIA_MAX = 2000;

/**
 * The corpora that can be chosen from: those with a folder, and curated ones, which pass on what they hold. Uploaded
 * documents and commit history are not offered to a curated corpus. A name already chosen stays listed, so that it can
 * be unticked.
 */
function inputChoices(corpora: Corpus[], chosen: string[], self?: string): string[] {
  const offered = corpora
    .filter((c) => c.name !== self && c.sources.some((s) => s.kind === 'workspace' || s.kind === 'selection'))
    .map((c) => c.name);
  return [...new Set([...offered, ...chosen])].sort((a, b) => a.localeCompare(b));
}

/** The corpora a curated corpus chooses from and what belongs in it, as the create and edit dialogs ask for them. */
export function InputsFields({ corpora, self, inputs, onInputs, criteria, onCriteria }: {
  corpora: Corpus[];
  /** The corpus being edited, which cannot choose from itself. */
  self?: string;
  inputs: string[];
  onInputs: (next: string[]) => void;
  criteria: string;
  onCriteria: (next: string) => void;
}) {
  const choices = inputChoices(corpora, inputs, self);

  return (
    <>
      <Field
        label="Corpora to choose from"
        hint="Choose one or more. Only files from folders can be chosen, not uploaded documents or commit history."
      >
        <MultiSelect
          className="max-w-full"
          aria-label="Corpora to choose from"
          noneLabel="None chosen"
          summary={(n) => `${n} corpora`}
          options={choices}
          value={inputs}
          onToggle={(name, on) => onInputs(choices.filter((c) => (c === name ? on : inputs.includes(c))))}
          onClear={() => onInputs([])}
        />
      </Field>
      <Notice tone="warn" role="none" className="mb-3.5 text-xs">
        Anyone whose key can search this corpus can read the documents you include, even if their key cannot search the
        corpora they come from.
      </Notice>
      <Field
        label="What to include (optional)"
        hint="Describe the documents this corpus is for. Dexicon uses this to list the closest documents first and to suggest ones your rules missed. Only the rules and people's decisions include documents."
      >
        <Textarea rows={3} maxLength={CRITERIA_MAX} value={criteria} onChange={(e) => onCriteria(e.target.value)} />
      </Field>
    </>
  );
}
