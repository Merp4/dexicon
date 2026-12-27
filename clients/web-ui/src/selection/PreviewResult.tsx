import type { SelectionPreview, SelectionPreviewGroup, SelectionRule } from '../api';
import { count } from '../lib/units';
import { RULE_ACTIONS } from './verdicts';

/**
 * What unsaved rules would decide. Mounted before there is a result, so the line that is announced appears in a live
 * region that already exists; the lists of titles are outside it.
 */
export function PreviewResult({ preview, rules, compared }: {
  preview: SelectionPreview | null;
  rules: SelectionRule[];
  /** The documents have been compared with the saved description, which orders each list. */
  compared: boolean;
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
          {compared && <p className="my-1">Each list starts with the documents closest to the saved description.</p>}
          {preview.rules.map((group, i) => (
            <Group
              key={i}
              label={`Rule ${i + 1}${rules[i] ? ` (${action(rules[i].verdict)})` : ''}`}
              name={`Documents for rule ${i + 1}`}
              group={group}
            />
          ))}
          <Group label="No rule matches, so left out" name="Documents that no rule matches" group={preview.noRule} />
          <p className="mt-2 mb-0">Documents that a person has decided on keep that decision.</p>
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
