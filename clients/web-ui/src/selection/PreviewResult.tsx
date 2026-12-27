import type { SelectionPreview, SelectionPreviewGroup, SelectionRule, SelectionTopicPreview } from '../api';
import { count } from '../lib/units';
import { RULE_ACTIONS, verdictOf } from './verdicts';

/**
 * What unsaved rules would decide, and what an unsaved topic would put first and suggest. Mounted before there is a result, so the line that is announced appears in a live
 * region that already exists; the lists of titles are outside it.
 */
export function PreviewResult({ preview, rules }: {
  preview: SelectionPreview | null;
  rules: SelectionRule[];
}) {
  const action = (verdict: string) => RULE_ACTIONS.find((a) => a.value === verdict)?.label;

  return (
    <div className="text-xs">
      <div role="status">
        {preview && (
          <>
            <p className="mt-2 mb-1">What the rules would do with {count(preview.documents, 'document')}:</p>
            {preview.unread > 0 && (
              <p className="my-1">
                The text of {count(preview.unread, 'document')} could not be read, so the rules could not decide on
                {preview.unread === 1 ? ' it' : ' them'}.
              </p>
            )}
          </>
        )}
      </div>

      {preview && (
        <>
          {Boolean(preview.topic?.closest.length) && <p className="my-1">Each list is in order of closeness to the topic.</p>}
          {preview.rules.map((group, i) => (
            <Group
              key={i}
              label={`Rule ${i + 1}${rules[i] ? ` (${action(rules[i].verdict)})` : ''}`}
              name={`Documents for rule ${i + 1}`}
              group={group}
            />
          ))}
          <Group label="No rule matches, so left out" name="Documents that no rule matches" group={preview.noRule} />
          <p className="mt-2 mb-0">Decisions made by hand on single documents are kept.</p>
          {preview.topic && <TopicResult topic={preview.topic} rules={rules} />}
        </>
      )}
    </div>
  );
}

function Group({ label, name, group }: { label: string; name: string; group: SelectionPreviewGroup }) {
  return (
    <details className="my-1">
      <summary className="cursor-pointer">{label}: {count(group.count, 'document')}</summary>
      {/* Reachable by keyboard, so that the list can be scrolled without a pointer. */}
      <ul tabIndex={0} aria-label={name} className="my-1 max-h-56 list-none overflow-y-auto pl-4">
        {group.documents.map((d) => (
          <li key={d.path} className="py-0.5 [overflow-wrap:anywhere]">
            {d.title}
            {d.title !== d.path && <div className="mono dim break-all">{d.path}</div>}
          </li>
        ))}
      </ul>
      {group.count > group.documents.length && (
        <p className="my-1 pl-4">The first {group.documents.length.toLocaleString()} of {group.count.toLocaleString()}.</p>
      )}
    </details>
  );
}

function TopicResult({ topic, rules }: { topic: SelectionTopicPreview; rules: SelectionRule[] }) {
  if (!topic.available) {
    return <p className="mt-3 mb-0">The topic could not be previewed, because the embedding model did not answer or could not be used. The server log says why.</p>;
  }

  /** What would put the document in or leave it out if this were saved. */
  const outcome = (match: SelectionTopicPreview['closest'][number]) => {
    if (match.personVerdict) return `${verdictOf(match.personVerdict).label} by hand`;
    // The server leaves a null field out of its answer, so this also has to match undefined.
    if (match.rule == null) return match.suggested ? 'No rule matches: suggested' : 'No rule matches';
    const action = RULE_ACTIONS.find((a) => a.value === rules[Number(match.rule) - 1]?.verdict)?.label;
    return `Rule ${match.rule}${action ? `: ${action}` : ''}`;
  };

  return (
    <>
      <p className="mt-3 mb-1">How the topic would order them:</p>
      {Number(topic.notCompared) > 0 && (
        <p className="my-1">
          {count(topic.notCompared, 'document')} {Number(topic.notCompared) === 1 ? 'is' : 'are'} not ranked against the
          topic yet, so this order and the suggestions may change. A refresh after you save ranks
          {Number(topic.notCompared) === 1 ? ' it, if its' : ' them, if their'} text can be read.
        </p>
      )}
      {topic.closest.length > 0 && (
        <details className="my-1" open>
          <summary className="cursor-pointer">
            In order of closeness to the topic: {count(topic.closest.length, 'document')}
          </summary>
          <ol tabIndex={0} aria-label="Documents closest to the topic" className="my-1 max-h-72 overflow-y-auto pl-8">
            {topic.closest.map((d) => (
              <li key={d.path} className="py-0.5 [overflow-wrap:anywhere]">
                {d.title}
                <div className="dim">{outcome(d)}</div>
                {d.title !== d.path && <div className="mono dim break-all">{d.path}</div>}
              </li>
            ))}
          </ol>
        </details>
      )}
      <Group label="Suggested: close to the topic, with no matching rule" name="Documents the topic would suggest" group={topic.suggested} />
      {Number(topic.suggested.count) > 0 && <p className="my-1">After you save, you can include them on the corpus page.</p>}
    </>
  );
}
