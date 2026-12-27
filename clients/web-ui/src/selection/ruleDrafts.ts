import type { SelectionRule, Verdict } from '../api';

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
}

export const newRule = (id: number): RuleDraft => ({
  id,
  verdict: 'Include',
  inputs: [],
  paths: '',
  titleContains: '',
  textContains: '',
  textPattern: '',
});

export const toDraft = (rule: SelectionRule, id: number): RuleDraft => ({
  id,
  verdict: rule.verdict,
  inputs: rule.inputs ?? [],
  paths: (rule.paths ?? []).join('\n'),
  titleContains: (rule.titleContains ?? []).join('\n'),
  textContains: (rule.textContains ?? []).join('\n'),
  textPattern: rule.textPattern ?? '',
});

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
