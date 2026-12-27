import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { Appearance } from './Appearance';
import { restore } from './lib/appearance';

const root = document.documentElement;
const clear = () => {
  localStorage.clear();
  delete root.dataset.theme;
  delete root.dataset.accent;
  delete root.dataset.density;
  delete root.dataset.palette;
};

describe('the display preferences', () => {
  beforeEach(clear);
  afterEach(clear);

  const pick = async (group: string, choice: RegExp) =>
    userEvent.setup().click(within(screen.getByRole('radiogroup', { name: group })).getByRole('radio', { name: choice }));

  it('are restored from the last visit', () => {
    localStorage.setItem('dexicon.theme', 'dark');
    localStorage.setItem('dexicon.accent', 'teal');
    localStorage.setItem('dexicon.density', 'compact');

    restore();

    expect(root.dataset).toMatchObject({ theme: 'dark', accent: 'teal', density: 'compact' });
  });

  it('ignore a stored value that is not one of the choices', () => {
    localStorage.setItem('dexicon.accent', 'chartreuse');

    restore();

    expect(root.dataset.accent).toBeUndefined();
  });

  it('apply a choice and remember it', async () => {
    render(<Appearance />);

    await pick('Theme', /red/);
    await pick('Accent colour', /violet/);
    await pick('Density', /compact/);

    expect(root.dataset.palette).toBe('red');
    expect(localStorage.getItem('dexicon.palette')).toBe('red');
    expect(root.dataset.accent).toBe('violet');
    expect(root.dataset.density).toBe('compact');
    expect(localStorage.getItem('dexicon.accent')).toBe('violet');
    expect(localStorage.getItem('dexicon.density')).toBe('compact');
  });

  it('set no attribute for a default', async () => {
    root.dataset.accent = 'pink';
    render(<Appearance />);

    await pick('Accent colour', /blue/);

    expect(root.dataset.accent).toBeUndefined();
    expect(localStorage.getItem('dexicon.accent')).toBe('blue');
  });
});
