import type { SelectionRule, Verdict } from '../api';
import { count } from '../lib/units';

/** The tests a rule can make, in the order its fields are shown. */
export const TESTS = [
  { key: 'inputs', label: 'From these corpora', remove: 'the corpora' },
  { key: 'paths', label: 'Path patterns', remove: 'path patterns' },
  { key: 'titleContains', label: 'Words in the title', remove: 'words in the title' },
  { key: 'titleDoesNotContain', label: 'Words not in the title', remove: 'words not in the title' },
  { key: 'textContains', label: 'Words in the text', remove: 'words in the text' },
  { key: 'textDoesNotContain', label: 'Words not in the text', remove: 'words not in the text' },
  { key: 'textPattern', label: 'Text pattern', remove: 'text pattern' },
] as const;

export type TestKey = (typeof TESTS)[number]['key'];

/** A rule as its fields hold it: one entry on each line of a list. */
export interface RuleDraft {
  /** Stays with the rule when it moves, so its fields and focus move with it. */
  id: number;
  verdict: Verdict;
  inputs: string[];
  paths: string;
  titleContains: string;
  titleDoesNotContain: string;
  textContains: string;
  /** How often the words in the text must appear per 1,000 words, on average over the document, as typed. Part of the textContains test. */
  textMinPerThousand: string;
  textDoesNotContain: string;
  textPattern: string;
  /** The tests with a field on screen. A field emptied by hand stays until it is removed. */
  shown: TestKey[];
}

export const newRule = (id: number): RuleDraft => ({
  id,
  verdict: 'Include',
  inputs: [],
  paths: '',
  titleContains: '',
  titleDoesNotContain: '',
  textContains: '',
  textMinPerThousand: '',
  textDoesNotContain: '',
  textPattern: '',
  shown: ['titleContains'],
});

export function toDraft(rule: SelectionRule, id: number): RuleDraft {
  const draft = {
    id,
    verdict: rule.verdict,
    inputs: rule.inputs ?? [],
    paths: (rule.paths ?? []).join('\n'),
    titleContains: (rule.titleContains ?? []).join('\n'),
    titleDoesNotContain: (rule.titleDoesNotContain ?? []).join('\n'),
    textContains: (rule.textContains ?? []).join('\n'),
    textMinPerThousand: rule.textMinPerThousand == null ? '' : String(rule.textMinPerThousand),
    textDoesNotContain: (rule.textDoesNotContain ?? []).join('\n'),
    textPattern: rule.textPattern ?? '',
  };
  return { ...draft, shown: TESTS.map((test) => test.key).filter((key) => draft[key].length > 0) };
}

/** The rule without a test: its field goes and what was in it is cleared. */
export function withoutTest(draft: RuleDraft, key: TestKey): RuleDraft {
  const blank = newRule(draft.id);
  const cleared = { ...draft, [key]: blank[key], shown: draft.shown.filter((k) => k !== key) };
  return key === 'textContains' ? { ...cleared, textMinPerThousand: '' } : cleared;
}

const lines = (raw: string) => raw.split('\n').map((line) => line.trim()).filter(Boolean);

/** The largest rate the server accepts. */
const MAX_PER_THOUSAND = 1000;

/** The number typed for how often, or null where nothing usable was typed. */
function rateOf(typed: string): number | null {
  const rate = Number(typed);
  return typed.trim() && rate > 0 && rate <= MAX_PER_THOUSAND ? rate : null;
}

/** Why the number for how often cannot be used, for the dialog to show before saving. */
export function rateProblem(draft: RuleDraft): string | null {
  if (!draft.textMinPerThousand.trim()) return null;
  if (rateOf(draft.textMinPerThousand) === null) return '"How often" must be a number above 0 and no more than 1,000.';
  return lines(draft.textContains).length ? null : 'fill in "Words in the text", or clear "How often".';
}

/** A test nobody filled in is left out: the server refuses an empty list. */
export function toRule(draft: RuleDraft): SelectionRule {
  const rule: SelectionRule = { verdict: draft.verdict };
  if (draft.inputs.length) rule.inputs = draft.inputs;

  for (const key of ['paths', 'titleContains', 'titleDoesNotContain', 'textContains', 'textDoesNotContain'] as const) {
    const entries = lines(draft[key]);
    if (entries.length) rule[key] = entries;
  }

  const rate = rateOf(draft.textMinPerThousand);
  if (rule.textContains && rate !== null) rule.textMinPerThousand = rate;

  if (draft.textPattern) rule.textPattern = draft.textPattern;
  return rule;
}

export const matchesEverything = (draft: RuleDraft) => Object.keys(toRule(draft)).length === 1;

const quoted = (entry: string) => `"${entry}"`;

/** `"a", "b" or "c"`, and after three entries `"a", "b", "c" and 4 more`. */
function either(entries: string[]): string {
  const shown = entries.slice(0, 3).map(quoted);
  if (entries.length > 3) return `${shown.join(', ')} and ${(entries.length - 3).toLocaleString()} more`;
  return shown.length > 1 ? `${shown.slice(0, -1).join(', ')} or ${shown[shown.length - 1]}` : shown[0];
}

/** A rule's conditions in words, as the panel lists them. */
export function describeRule(rule: SelectionRule): string {
  const rate = rule.textMinPerThousand;
  const conditions = [
    rule.inputs?.length && `from ${either(rule.inputs)}`,
    rule.paths?.length && `path matches ${either(rule.paths)}`,
    rule.titleContains?.length && `title has ${either(rule.titleContains)}`,
    rule.titleDoesNotContain?.length && `title does not have ${either(rule.titleDoesNotContain)}`,
    rule.textContains?.length && `text has ${either(rule.textContains)}`
      + (rate == null ? '' : ` at least ${count(rate, 'time')} per 1,000 words`),
    rule.textDoesNotContain?.length && `text does not have ${either(rule.textDoesNotContain)}`,
    rule.textPattern && `text matches the pattern ${quoted(rule.textPattern)}`,
  ].filter(Boolean);
  return conditions.length ? conditions.join('; ') : 'every document';
}
