// Display preferences kept in this browser. Each one is a data attribute on <html> that design-system/tokens.css reads,
// and the first value of each list is the default, which sets no attribute. `theme` is auto, light or dark, which
// Settings calls Mode, and `palette` is what Settings calls Theme.
const PREFERENCES = {
  theme: { key: 'dexicon.theme', values: ['auto', 'light', 'dark'] },
  palette: { key: 'dexicon.palette', values: ['default', 'slate', 'midnight', 'blue', 'teal', 'green', 'red', 'plum', 'sepia', 'contrast'] },
  accent: { key: 'dexicon.accent', values: ['blue', 'indigo', 'violet', 'pink', 'teal', 'brown', 'slate', 'ink'] },
  density: { key: 'dexicon.density', values: ['comfortable', 'compact'] },
} as const;

export type Preference = keyof typeof PREFERENCES;
export type Choice<P extends Preference> = (typeof PREFERENCES)[P]['values'][number];

export const choices = <P extends Preference>(name: P): readonly Choice<P>[] => PREFERENCES[name].values;

/** The value in use on this page. */
export function current<P extends Preference>(name: P): Choice<P> {
  const applied = document.documentElement.dataset[name];
  return choices(name).find((value) => value === applied) ?? choices(name)[0];
}

function apply<P extends Preference>(name: P, value: Choice<P>) {
  if (value === choices(name)[0]) delete document.documentElement.dataset[name];
  else document.documentElement.dataset[name] = value;
}

/** Applies a choice and remembers it. */
export function choose<P extends Preference>(name: P, value: Choice<P>) {
  apply(name, value);
  try {
    localStorage.setItem(PREFERENCES[name].key, value);
  } catch {
    /* blocked storage: the choice lasts until the page is closed */
  }
}

/** Applies the remembered choices. A stored value that is not one of the choices is ignored. */
export function restore() {
  for (const name of Object.keys(PREFERENCES) as Preference[]) {
    try {
      const saved = localStorage.getItem(PREFERENCES[name].key);
      const known = choices(name).find((value) => value === saved);
      if (known) apply(name, known);
    } catch {
      /* blocked storage: the defaults apply */
    }
  }
}
