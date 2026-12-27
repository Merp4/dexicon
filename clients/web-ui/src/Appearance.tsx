import { useState } from 'react';
import { choices, choose, current, type Choice, type Preference } from '@/lib/appearance';
import { cn } from '@/lib/utils';
import { Segmented } from './ui';

function usePreference<P extends Preference>(name: P) {
  const [value, setValue] = useState<Choice<P>>(() => current(name));
  return [
    value,
    (next: Choice<P>) => {
      choose(name, next);
      setValue(next);
    },
  ] as const;
}

function Row({ name, children }: { name: string; children: React.ReactNode }) {
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-1.5">
      <span className="dim w-28 text-sm">{name}</span>
      {children}
    </div>
  );
}

export function Appearance() {
  const [theme, setTheme] = usePreference('theme');
  const [palette, setPalette] = usePreference('palette');
  const [accent, setAccent] = usePreference('accent');
  const [density, setDensity] = usePreference('density');

  return (
    <section className="card grid gap-3 p-3.5">
      <h2 className="m-0 text-base">Appearance</h2>
      <Row name="Mode">
        <Segmented
          label="Mode"
          value={theme}
          onChange={setTheme}
          options={choices('theme').map((value) => ({
            value,
            label: value,
            title: value === 'auto' ? 'Follow the operating system' : undefined,
          }))}
        />
      </Row>
      <Row name="Theme">
        <Segmented
          label="Theme"
          className="h-auto flex-wrap"
          value={palette}
          onChange={setPalette}
          options={choices('palette').map((value) => ({ value, label: value }))}
        />
      </Row>
      <Row name="Accent colour">
        <Segmented
          label="Accent colour"
          className="h-auto flex-wrap"
          value={accent}
          onChange={setAccent}
          // Swatches alone, to keep the row short. Each still has its name for a screen reader and as a tooltip. The
          // chosen one is outlined, because a swatch cannot change its text colour as the other controls do.
          options={choices('accent').map((value) => ({
            value,
            title: value,
            label: (
              <>
                <span
                  aria-hidden="true"
                  data-swatch={value}
                  className={cn('swatch size-3.5 rounded-full', value === accent && 'outline-2 outline-offset-2 outline-[var(--text)] forced-colors:outline-[CanvasText]')}
                />
                <span className="sr-only">{value}</span>
              </>
            ),
          }))}
        />
        <span className="dim text-xs">{accent}</span>
      </Row>
      <Row name="Density">
        <Segmented
          label="Density"
          value={density}
          onChange={setDensity}
          options={choices('density').map((value) => ({
            value,
            label: value,
            title: value === 'compact' ? 'Less space between and inside controls' : undefined,
          }))}
        />
      </Row>
    </section>
  );
}
