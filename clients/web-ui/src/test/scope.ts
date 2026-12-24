import { screen } from '@testing-library/react';
import type userEvent from '@testing-library/user-event';

type User = ReturnType<typeof userEvent.setup>;

/** The Search screen's Corpus scope dropdown, whose accessible name is the label and the choice. */
export const scopeControl = () => screen.getByRole('button', { name: /^Corpus scope:/ });

/** Opens the Corpus scope dropdown, chooses each item named in turn, and closes it with Escape. */
export async function pickScope(user: User, ...names: string[]) {
  await user.click(scopeControl());
  for (const name of names) await user.click(await screen.findByRole('menuitemcheckbox', { name }));
  await user.keyboard('{Escape}');
}
