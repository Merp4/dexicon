import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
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
    localStorage.setItem('dexicon.palette', 'sepia');

    restore();

    expect(root.dataset).toMatchObject({ theme: 'dark', accent: 'teal', density: 'compact', palette: 'sepia' });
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

  it('are shown as chosen when Settings opens', () => {
    root.dataset.palette = 'sepia';
    root.dataset.density = 'compact';

    render(<Appearance />);

    for (const [group, choice] of [['Theme', 'sepia'], ['Density', 'compact'], ['Mode', 'auto']]) {
      const radios = within(screen.getByRole('radiogroup', { name: group }));
      expect(radios.getByRole('radio', { checked: true })).toHaveTextContent(choice);
    }
  });

  it('still apply when the browser blocks storage', async () => {
    const blocked = () => {
      throw new Error('blocked');
    };
    const write = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(blocked);
    const read = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(blocked);
    render(<Appearance />);

    expect(() => restore()).not.toThrow();
    await pick('Theme', /sepia/);

    expect(root.dataset.palette).toBe('sepia');
    write.mockRestore();
    read.mockRestore();
  });

  it('set no attribute for a default', async () => {
    root.dataset.accent = 'pink';
    render(<Appearance />);

    await pick('Accent colour', /blue/);

    expect(root.dataset.accent).toBeUndefined();
    expect(localStorage.getItem('dexicon.accent')).toBe('blue');
  });
});
