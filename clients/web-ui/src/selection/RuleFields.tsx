import { Button, Field, Input, MultiSelect, Select, SelectItem, Textarea } from '../ui';
import { matchesEverything, type RuleDraft } from './ruleDrafts';
import { RULE_ACTIONS } from './verdicts';

export function RuleFields({ rule, number, last, inputs, onChange, onMove, onRemove }: {
  rule: RuleDraft;
  number: number;
  last: boolean;
  /** The corpora chosen above, which a rule can be limited to. */
  inputs: string[];
  onChange: (rule: RuleDraft) => void;
  onMove: (by: -1 | 1) => void;
  onRemove: () => void;
}) {
  const set = (change: Partial<RuleDraft>) => onChange({ ...rule, ...change });
  // A corpus this rule names stays on offer after it is unticked above, so it can be unticked here too.
  const options = [...new Set([...inputs, ...rule.inputs])];

  return (
    <fieldset
      data-rule={rule.id}
      tabIndex={-1}
      className="mb-3 min-w-0 rounded-lg border border-border px-3.5 pt-2 pb-0.5 outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
    >
      <legend className="px-1 text-xs font-semibold">Rule {number}</legend>
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <Select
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
      <Field label="From these corpora">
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
      </Field>
      <Field label="Path patterns" hint="One pattern on each line, such as *.pdf or docs/**. A path can match any one.">
        <Textarea rows={2} className="mono" value={rule.paths} onChange={(e) => set({ paths: e.target.value })} />
      </Field>
      <Field label="Words in the title" hint="One word or phrase on each line. A title can contain any one.">
        <Textarea rows={2} value={rule.titleContains} onChange={(e) => set({ titleContains: e.target.value })} />
      </Field>
      <Field label="Words in the text" hint="One word or phrase on each line. A document can contain any one.">
        <Textarea rows={2} value={rule.textContains} onChange={(e) => set({ textContains: e.target.value })} />
      </Field>
      <Field
        label="Text pattern"
        hint="A regular expression to find in the text. Lookahead, lookbehind and backreferences cannot be used."
      >
        <Input className="mono" value={rule.textPattern} onChange={(e) => set({ textPattern: e.target.value })} />
      </Field>
      {matchesEverything(rule) && <p className="mt-0 mb-3 text-xs">This rule matches every document.</p>}
    </fieldset>
  );
}
