import { useEffect, useRef, useState } from 'react';
import { api, type Corpus, type SelectionPreview, type SelectionRequest, type SelectionView } from '../api';
import { Button, ErrorBanner, Field, Modal, Notice, Spinner, Textarea } from '../ui';
import { InputsFields } from './InputsFields';
import { PreviewResult } from './PreviewResult';
import { newRule, rateProblem, toDraft, toRule, type RuleDraft } from './ruleDrafts';
import { RuleFields } from './RuleFields';

/** The server's limit on the topic. */
const TOPIC_MAX = 2000;

export function SelectionEditModal({ corpus, corpora, view, onClose, onSaved }: {
  corpus: Corpus;
  corpora: Corpus[];
  view: SelectionView;
  onClose: () => void;
  onSaved: (view: SelectionView) => void;
}) {
  // Taken once, when the dialog opens: the panel reads the view again when a job ends.
  const [inputs, setInputs] = useState(view.inputs);
  const [criteria, setCriteria] = useState(view.criteria);
  const [rules, setRules] = useState(() => view.rules.map(toDraft));
  const nextId = useRef(view.rules.length);
  const [preview, setPreview] = useState<{ of: string; counts: SelectionPreview } | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const asked = useRef(0);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [moved, setMoved] = useState('');
  const list = useRef<HTMLDivElement>(null);
  // Where focus goes once the rules have been drawn again, first match first.
  const focus = useRef<string[] | null>(null);

  useEffect(() => {
    const wanted = focus.current;
    focus.current = null;
    for (const selector of wanted ?? []) {
      const target = list.current?.querySelector<HTMLElement>(selector);
      if (target) {
        target.focus();
        return;
      }
    }
  }, [rules]);

  const body: SelectionRequest = { inputs, criteria, rules: rules.map(toRule) };
  const written = JSON.stringify(body);

  // A rule is never changed to fit the corpora: dropping a name would widen what the rule matches.
  const problems = [
    ...(inputs.length === 0 ? ['Choose at least one corpus.'] : []),
    ...rules.flatMap((rule, i) => rule.inputs
      .filter((name) => !inputs.includes(name))
      .map((name) => `Rule ${i + 1} uses ${name}, which is not chosen above. `
        + 'Choose it above, or untick it in the rule.')),
    ...rules.flatMap((rule, i) => {
      const problem = rateProblem(rule);
      return problem ? [`Rule ${i + 1}: ${problem}`] : [];
    }),
  ];

  const move = (from: number, by: -1 | 1) => {
    const to = from + by;
    const next = [...rules];
    [next[from], next[to]] = [next[to], next[from]];
    const row = `[data-rule="${rules[from].id}"]`;
    const [same, other] = by < 0 ? ['up', 'down'] : ['down', 'up'];
    focus.current = [`${row} [data-move="${same}"]:not(:disabled)`, `${row} [data-move="${other}"]`];
    setRules(next);
    setMoved(`Rule ${from + 1} is now rule ${to + 1}.`);
  };

  const remove = (index: number) => {
    const next = rules.filter((_, i) => i !== index);
    const neighbour = next[Math.min(index, next.length - 1)];
    focus.current = [neighbour ? `[data-rule="${neighbour.id}"]` : '[data-add]'];
    setRules(next);
    setMoved(`Rule ${index + 1} removed.`);
  };

  const add = () => {
    const rule = newRule(nextId.current++);
    focus.current = [`[data-rule="${rule.id}"]`];
    setRules([...rules, rule]);
    setMoved('');
  };

  const change = (rule: RuleDraft, within?: string) => {
    if (within) focus.current = [`[data-rule="${rule.id}"] ${within}`];
    setRules(rules.map((r) => (r.id === rule.id ? rule : r)));
  };

  async function runPreview() {
    // Not disabled meanwhile, which would take focus from the button.
    if (previewing) return;
    const mine = ++asked.current;
    setPreviewing(true);
    setError(null);
    try {
      const counts = await api.previewSelection(corpus.id, body);
      if (asked.current === mine) setPreview({ of: written, counts });
    } catch (e) {
      if (asked.current === mine) setError(e);
    } finally {
      if (asked.current === mine) setPreviewing(false);
    }
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (problems.length) return;
    setBusy(true);
    setError(null);
    try {
      onSaved(await api.saveSelection(corpus.id, body));
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  }

  // Counts for rules that have since been edited would read as counts for these. A number that cannot be used is left
  // out of what is sent, so an earlier result can match what is written while there is a problem to fix.
  const shown = preview?.of === written && problems.length === 0 ? preview.counts : null;

  return (
    <Modal title={`Choose documents for ${corpus.name}`} onClose={() => { if (!busy) onClose(); }} width={680}>
      <ErrorBanner error={error} onDismiss={() => setError(null)} />
      <form onSubmit={submit}>
        <InputsFields
          corpora={corpora}
          self={corpus.name}
          inputs={inputs}
          onInputs={setInputs}
        />

        <div ref={list}>
          <h3 className="mt-4 mb-1 text-sm font-semibold">Rules</h3>
          <p className="mt-0 mb-2 text-xs">
            Rules are tried in order, and the first one that matches a document includes it, leaves it out or marks it for
            review. A rule matches when all its conditions are met. Documents that no rule matches are left out. A document
            marked for review stays out of this corpus's search results until you include it.
          </p>
          {rules.map((rule, i) => (
            <RuleFields
              key={rule.id}
              rule={rule}
              number={i + 1}
              last={i === rules.length - 1}
              inputs={inputs}
              onChange={change}
              onMove={(by) => move(i, by)}
              onRemove={() => remove(i)}
            />
          ))}
          <Button type="button" size="sm" data-add onClick={add}>Add rule</Button>
        </div>
        <p role="status" className="sr-only">{moved}</p>

        {problems.map((problem) => (
          <Notice key={problem} tone="warn" role="alert" className="mt-3 text-xs">{problem}</Notice>
        ))}

        <div className="mt-6">
          <Field
            label="Topic (optional)"
            hint="Say what the documents should be about, in a sentence or two. Within each decision, Dexicon lists first the documents whose title and opening come closest to this in meaning. It also suggests some of the closest ones that no rule matches. The topic never includes or leaves out a document. Use Preview to try it before you save."
          >
            <Textarea
              rows={2}
              placeholder="For example: designing, running and tuning databases"
              maxLength={TOPIC_MAX}
              value={criteria}
              onChange={(e) => setCriteria(e.target.value)}
            />
          </Field>
        </div>

        <div className="mt-3">
          <Button type="button" size="sm" className="aria-disabled:opacity-50" aria-disabled={previewing} disabled={busy || problems.length > 0} onClick={runPreview}>
            {previewing ? <Spinner /> : null} Preview
          </Button>
          <PreviewResult preview={shown} rules={body.rules ?? []} />
        </div>

        <p className="dim mt-4 mb-0 text-xs">If you change the corpora, the rules or the topic, saving starts a refresh.</p>
        <div className="mt-2 flex justify-end gap-2">
          <Button type="button" onClick={onClose} disabled={busy}>Cancel</Button>
          <Button variant="primary" type="submit" disabled={busy || problems.length > 0}>
            {busy ? <Spinner /> : null} Save
          </Button>
        </div>
      </form>
    </Modal>
  );
}
