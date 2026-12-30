import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { MemoryRouter } from 'react-router';
import { JobCounts } from './JobCounts';
import { renderWithQuery } from './test/query';

const failures = vi.fn();

vi.mock('./generated/sdk.gen', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./generated/sdk.gen')>()),
  getApiJobsByIdFailures: async (o: { path: { id: string } }) => ({ data: await failures(o.path.id) }),
}));

const row = (path: string, chunkSet = 'default', reason = 'the file could not be read') => ({ path, chunkSet, reason });

function show(over: Partial<Parameters<typeof JobCounts>[0]> = {}) {
  return renderWithQuery(
    <MemoryRouter>
      <JobCounts jobId="j1" done={3} skipped={0} failed={2} chunks={9} running={false} corpus="my notes" {...over} />
    </MemoryRouter>,
  );
}

beforeEach(() => {
  vi.clearAllMocks();
  failures.mockResolvedValue([row('a.pdf'), row('b.docx')]);
});

describe('the files a job could not index', () => {
  it('are asked for only when opened, and listed with their reasons', async () => {
    const user = userEvent.setup();
    show();
    const toggle = screen.getByRole('button', { name: '2 failed' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(failures).not.toHaveBeenCalled();

    await user.click(toggle);

    expect(await screen.findByText('a.pdf')).toBeInTheDocument();
    expect(screen.getByText('b.docx')).toBeInTheDocument();
    expect(screen.getAllByText('the file could not be read')).toHaveLength(2);
    expect(failures).toHaveBeenCalledWith('j1');
    expect(screen.queryByText(/\(chunk set/)).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Show the files now failing in the default chunk set' }))
      .toHaveAttribute('href', '/corpora/my%20notes?status=failed');

    await user.click(toggle);
    expect(screen.queryByText('a.pdf')).not.toBeInTheDocument();
  });

  it('name their chunk set when there is more than one', async () => {
    failures.mockResolvedValue([row('a.pdf', 'default'), row('a.pdf', 'small')]);
    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button', { name: '2 failed' }));

    expect(await screen.findByText('(chunk set small)')).toBeInTheDocument();
  });

  it('are described as not kept for a run recorded without them', async () => {
    failures.mockResolvedValue([]);
    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button', { name: '2 failed' }));

    expect(await screen.findByText('No list of files was kept for this run.')).toBeInTheDocument();
  });

  it('say when the list stops short of the count', async () => {
    failures.mockResolvedValue(Array.from({ length: 100 }, (_, i) => row(`f${i}.pdf`)));
    const user = userEvent.setup();
    show({ failed: 250 });

    await user.click(screen.getByRole('button', { name: '250 failed' }));

    expect(await screen.findByText('100 of 250 failures are listed.')).toBeInTheDocument();
  });

  it('say when the list could not be loaded', async () => {
    failures.mockRejectedValue(new Error('no'));
    const user = userEvent.setup();
    show();

    await user.click(screen.getByRole('button', { name: '2 failed' }));

    expect(await screen.findByText('The list of files could not be loaded.')).toBeInTheDocument();
  });

  it('stay on screen when reading them again fails', async () => {
    const user = userEvent.setup();
    const view = show();
    await user.click(screen.getByRole('button', { name: '2 failed' }));
    await screen.findByText('a.pdf');

    // A running job's count rises, which reads the list again.
    failures.mockRejectedValue(new Error('no'));
    view.rerender(
      <MemoryRouter>
        <JobCounts jobId="j1" done={3} skipped={0} failed={3} chunks={9} running corpus="my notes" />
      </MemoryRouter>,
    );
    await waitFor(() => expect(failures).toHaveBeenCalledTimes(2));
    // The refused read reaches the screen a tick after the call.
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)));

    expect(screen.getByText('a.pdf')).toBeInTheDocument();
    expect(screen.queryByText('The list of files could not be loaded.')).not.toBeInTheDocument();
  });

  it('have no button when nothing failed', () => {
    show({ failed: 0 });

    expect(screen.queryByRole('button')).not.toBeInTheDocument();
    expect(screen.getByText('3 indexed')).toBeInTheDocument();
  });
});
