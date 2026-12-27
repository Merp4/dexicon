import type { ReactNode } from 'react';
import { ActionMenu, Button, Field, Input, MultiSelect, Select, SelectItem, Textarea } from '../ui';
import { matchesEverything, TESTS, withoutTest, type RuleDraft, type TestKey } from './ruleDrafts';
import { RULE_ACTIONS } from './verdicts';

/** Enough rows to show every entry, up to a height that still leaves the rest of the rule in view. */
const rowsFor = (text: string) => Math.min(10, Math.max(2, text.split('\n').length));

export function RuleFields({ rule, number, last, inputs, onChange, onMove, onRemove }: {
  rule: RuleDraft;
  number: number;
  last: boolean;
  /** The corpora chosen above, which a rule can be limited to. */
  inputs: string[];
  /** `focus` selects, within the rule, where focus goes once the change is on screen. */
  onChange: (rule: RuleDraft, focus?: string) => void;
  onMove: (by: -1 | 1) => void;
  onRemove: () => void;
}) {
  const set = (change: Partial<RuleDraft>) => onChange({ ...rule, ...change });
  // A corpus this rule names stays on offer after it is unticked above, so it can be unticked here too.
  const options = [...new Set([...inputs, ...rule.inputs])];
  const unused = TESTS.filter((test) => !rule.shown.includes(test.key));

  const addTest = (key: TestKey) => onChange(
    { ...rule, shown: [...rule.shown, key] },
    // The corpora test's control is the button that opens its list; its Remove button comes first in the page.
    `[data-test="${key}"] ${key === 'inputs' ? '[aria-haspopup="menu"]' : key === 'textPattern' ? 'input' : 'textarea'}`,
  );

  /** `extra` is a second field that belongs to the same test, and goes with it. */
  const fields: Record<TestKey, { hint?: string; control: ReactNode; extra?: ReactNode }> = {
    inputs: {
      control: (
        <MultiSelect
          aria-label={`Rule ${number}: from these corpora`}
          noneLabel="Any corpus"
          summary={(n) => `${n} corpora`}
          options={options}
          value={rule.inputs}
          onToggle={(name) => set({
            inputs: rule.inputs.includes(name)
              ? rule.inputs.filter((n) => n !== name)
              : [...rule.inputs, name],
          })}
          onClear={() => set({ inputs: [] })}
        />
      ),
    },
    paths: {
      hint: 'One pattern on each line, such as *.pdf or docs/**. The path must match at least one of them.',
      control: <Textarea rows={rowsFor(rule.paths)} className="mono" value={rule.paths} onChange={(e) => set({ paths: e.target.value })} />,
    },
    titleContains: {
      hint: 'One word or phrase on each line. The title must contain at least one of them. Plurals are found too. Add * to the end of a line to find longer forms of its last word: restor* finds restore, restored and restoring.',
      control: <Textarea rows={rowsFor(rule.titleContains)} value={rule.titleContains} onChange={(e) => set({ titleContains: e.target.value })} />,
    },
    titleDoesNotContain: {
      hint: 'One word or phrase on each line. The title must contain none of them. Plurals and * work here too.',
      control: <Textarea rows={rowsFor(rule.titleDoesNotContain)} value={rule.titleDoesNotContain} onChange={(e) => set({ titleDoesNotContain: e.target.value })} />,
    },
    textContains: {
      hint: 'One word or phrase on each line. The text must contain at least one of them. Plurals are found too. Add * to the end of a line to find longer forms of its last word: restor* finds restore, restored and restoring.',
      control: <Textarea rows={rowsFor(rule.textContains)} value={rule.textContains} onChange={(e) => set({ textContains: e.target.value })} />,
      extra: (
        <Field
          label="How often (optional)"
          hint="The fewest times these words, counted together, must appear per 1,000 words, on average over the document. Leave this empty to accept a single mention. To find documents that are mainly about a topic, try 3."
        >
          <Input
            className="w-24"
            inputMode="decimal"
            value={rule.textMinPerThousand}
            onChange={(e) => set({ textMinPerThousand: e.target.value })}
          />
        </Field>
      ),
    },
    textDoesNotContain: {
      hint: 'One word or phrase on each line. If the text mentions any of them, even once, this rule does not match. Plurals and * work here too. To leave out documents that are mainly about something, add a Leave out rule above this one instead, with the condition Words in the text, and fill in How often.',
      control: <Textarea rows={rowsFor(rule.textDoesNotContain)} value={rule.textDoesNotContain} onChange={(e) => set({ textDoesNotContain: e.target.value })} />,
    },
    textPattern: {
      hint: 'A regular expression to find in the text. Lookahead, lookbehind and backreferences cannot be used.',
      control: <Input className="mono" value={rule.textPattern} onChange={(e) => set({ textPattern: e.target.value })} />,
    },
  };

  return (
    <fieldset
      data-rule={rule.id}
      tabIndex={-1}
      className="mb-3 min-w-0 rounded-lg border border-border px-3.5 pt-2 pb-0.5 outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
    >
      <legend className="px-1 text-xs font-semibold">Rule {number}</legend>
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <Select
          className="w-full sm:w-fit"
          aria-label={`Rule ${number}: what to do`}
          value={rule.verdict}
          onValueChange={(v) => set({ verdict: v as RuleDraft['verdict'] })}
        >
          {RULE_ACTIONS.filter((a) => a.value !== 'NeedsPerson' || rule.verdict === a.value).map((a) => <SelectItem key={a.value} value={a.value}>{a.label}</SelectItem>)}
        </Select>
        <span className="flex-1" />
        <Button
          type="button"
          size="sm"
          data-move="up"
          aria-label={`Move rule ${number} up`}
          disabled={number === 1}
          onClick={() => onMove(-1)}
        >
          Move up
        </Button>
        <Button
          type="button"
          size="sm"
          data-move="down"
          aria-label={`Move rule ${number} down`}
          disabled={last}
          onClick={() => onMove(1)}
        >
          Move down
        </Button>
        <Button type="button" size="sm" aria-label={`Remove rule ${number}`} onClick={onRemove}>
          Remove
        </Button>
      </div>
      {TESTS.filter((test) => rule.shown.includes(test.key)).map(({ key, label, remove }) => (
        <div key={key} data-test={key}>
          <Field
            label={label}
            hint={fields[key].hint}
            aside={(
              <Button
                type="button"
                variant="ghost"
                size="xs"
                aria-label={`Remove ${remove} from rule ${number}`}
                onClick={() => onChange(withoutTest(rule, key), '[data-add-test]')}
              >
                Remove
              </Button>
            )}
          >
            {fields[key].control}
          </Field>
          {fields[key].extra}
        </div>
      ))}
      {unused.length > 0 && (
        <div className="mb-3">
          <ActionMenu
            data-add-test
            text="Add a condition"
            aria-label={`Rule ${number}: add a condition`}
            items={unused}
            onChoose={addTest}
          />
        </div>
      )}
      {matchesEverything(rule) && <p className="mt-0 mb-3 text-xs">This rule matches every document.</p>}
    </fieldset>
  );
}
