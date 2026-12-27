import type { SelectionCounts, Verdict } from '../api';
import type { Tone } from '../ui';

/**
 * The four verdicts, and the words each goes by.
 *
 * `value` is what a rule and a decision carry. `key` is the same verdict as the document listing filters by it and as
 * the counts name it.
 */
export const VERDICTS: readonly { value: Verdict; key: keyof SelectionCounts; label: string; tone: Tone }[] = [
  { value: 'Include', key: 'include', label: 'Included', tone: 'ok' },
  { value: 'Exclude', key: 'exclude', label: 'Left out', tone: 'neutral' },
  { value: 'Review', key: 'review', label: 'Marked for review', tone: 'accent' },
  { value: 'NeedsPerson', key: 'needsPerson', label: 'Needs a person', tone: 'warn' },
];

/** The counts and the filter also cover a document nothing has decided on. */
export const UNDECIDED = { key: 'undecided', label: 'Not decided yet', tone: 'neutral' } as const;

export const VERDICT_FILTERS = [...VERDICTS, UNDECIDED];

export const verdictOf = (value: string | null | undefined) => VERDICTS.find((v) => v.value === value) ?? UNDECIDED;

/**
 * What a rule does with a document it matches. "Ask a person" is not offered while a person is the only reviewer, because
 * it would do what "Mark for review" does. The API takes it, so a rule that has it still shows it.
 */
export const RULE_ACTIONS: readonly { value: Verdict; label: string }[] = [
  { value: 'Include', label: 'Include' },
  { value: 'Exclude', label: 'Leave out' },
  { value: 'Review', label: 'Mark for review' },
  { value: 'NeedsPerson', label: 'Ask a person' },
];
