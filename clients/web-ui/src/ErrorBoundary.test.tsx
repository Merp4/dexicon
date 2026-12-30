import { render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ErrorBoundary } from './ErrorBoundary';

function Broken(): never {
  throw new Error('a made-up failure');
}

afterEach(() => vi.restoreAllMocks());

describe('the error boundary', () => {
  it('shows the failure in place of what could not be drawn', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    render(
      <>
        <p>header</p>
        <ErrorBoundary><Broken /></ErrorBoundary>
      </>,
    );

    expect(screen.getByRole('alert')).toHaveTextContent('This page could not be shown.');
    expect(screen.getByRole('alert')).toHaveTextContent('a made-up failure');
    expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument();
    expect(screen.getByText('header')).toBeInTheDocument();
  });

  it('draws again when the reset key changes', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const { rerender } = render(<ErrorBoundary resetKey="/a"><Broken /></ErrorBoundary>);
    expect(screen.getByRole('alert')).toBeInTheDocument();

    rerender(<ErrorBoundary resetKey="/b"><p>another screen</p></ErrorBoundary>);

    expect(screen.getByText('another screen')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('keeps the message while the reset key is the same', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const { rerender } = render(<ErrorBoundary resetKey="/a"><Broken /></ErrorBoundary>);

    rerender(<ErrorBoundary resetKey="/a"><p>the same screen</p></ErrorBoundary>);

    expect(screen.getByRole('alert')).toBeInTheDocument();
  });
});
