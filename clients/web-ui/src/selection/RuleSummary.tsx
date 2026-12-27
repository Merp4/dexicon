import type { SelectionView } from '../api';
import { Chip } from '../ui';
import { count } from '../lib/units';
import { describeRule } from './ruleDrafts';
import type { DocumentFilters } from './useDocumentQuery';
import { RULE_ACTIONS } from './verdicts';

/** The saved rules on the panel, each with the number of documents it matches, which lists them when pressed. */
export function RuleSummary({ view, filters }: { view: SelectionView; filters: DocumentFilters }) {
  const { query, narrow, showOnly } = filters;

  const matches = (rule: string, documents: number, label: string) => {
    const active = query.rule === rule;
    return (
      <Chip
        type="button"
        size="sm"
        active={active}
        aria-label={`${label}: ${count(documents, 'document')}`}
        // Alone, so the list holds as many documents as the count says.
        onClick={() => (active ? narrow({ rule: '' }) : showOnly({ rule }))}
      >
        {count(documents, 'document')}
      </Chip>
    );
  };

  return (
    <ul aria-label="Rules" className="mt-2 mb-0 list-none p-0 text-xs">
      {view.rules.map((rule, i) => (
        <li key={i} className="flex items-center gap-2 py-0.5">
          <span className="min-w-0 flex-1 [overflow-wrap:anywhere]">
            {i + 1}. {RULE_ACTIONS.find((a) => a.value === rule.verdict)?.label}: {describeRule(rule)}
          </span>
          {matches(String(i + 1), view.byRule[i] ?? 0, `Rule ${i + 1}`)}
        </li>
      ))}
      <li className="flex items-center gap-2 py-0.5">
        <span className="min-w-0 flex-1">No rule matches</span>
        {matches('none', view.noRule, 'No rule matches')}
      </li>
    </ul>
  );
}
