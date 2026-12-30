import { screen, within } from '@testing-library/react';
import { expect, it } from 'vitest';
import { SettingsView } from './SettingsView';
import { renderWithQuery as render } from './test/query';

it('has the configuration export and import in one panel', () => {
  render(<SettingsView />);
  const panel = within(screen.getByRole('heading', { level: 2, name: 'Configuration' }).closest('section')!);
  expect(panel.getAllByRole('heading', { level: 3 }).map((h) => h.textContent)).toEqual(['Export', 'Import']);
  expect(panel.getByRole('button', { name: 'Download configuration' })).toBeInTheDocument();
  expect(panel.getByRole('button', { name: 'Check the file' })).toBeInTheDocument();
});
