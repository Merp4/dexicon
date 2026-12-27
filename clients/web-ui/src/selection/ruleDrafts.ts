import type { SelectionRule, Verdict } from '../api';

/** The tests a rule can make, in the order its fields are shown. */
export const TESTS = [
  { key: 'inputs', label: 'From these corpora', remove: 'the corpora test' },
  { key: 'paths', label: 'Path patterns', remove: 'path patterns' },
  { key: 'titleContains', label: 'Words in the title', remove: 'words in the title' },
  { key: 'textContains', label: 'Words in the text', remove: 'words in the text' },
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
  textContains: string;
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
  textContains: '',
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
    textContains: (rule.textContains ?? []).join('\n'),
    textPattern: rule.textPattern ?? '',
  };
  return { ...draft, shown: TESTS.map((test) => test.key).filter((key) => draft[key].length > 0) };
}

/** The rule without a test: its field goes and what was in it is cleared. */
export function withoutTest(draft: RuleDraft, key: TestKey): RuleDraft {
  const blank = newRule(draft.id);
  return { ...draft, [key]: blank[key], shown: draft.shown.filter((k) => k !== key) };
}

const lines = (raw: string) => raw.split('\n').map((line) => line.trim()).filter(Boolean);

/** A test nobody filled in is left out: the server refuses an empty list. */
export function toRule(draft: RuleDraft): SelectionRule {
  const rule: SelectionRule = { verdict: draft.verdict };
  if (draft.inputs.length) rule.inputs = draft.inputs;

  for (const key of ['paths', 'titleContains', 'textContains'] as const) {
    const entries = lines(draft[key]);
    if (entries.length) rule[key] = entries;
  }

  if (draft.textPattern) rule.textPattern = draft.textPattern;
  return rule;
}

export const matchesEverything = (draft: RuleDraft) => Object.keys(toRule(draft)).length === 1;
