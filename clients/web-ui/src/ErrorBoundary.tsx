import { Component, type ErrorInfo, type ReactNode } from 'react';
import { Button } from './ui';

/**
 * Shows a message in place of whatever could not be drawn, where React would otherwise remove the whole app. React only
 * offers this to a class. A change of `resetKey` draws the children again, so leaving a broken screen recovers.
 */
export class ErrorBoundary extends Component<{ resetKey?: string; children: ReactNode }, { error: Error | null }> {
  state: { error: Error | null } = { error: null };

  static getDerivedStateFromError(error: unknown) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }

  componentDidCatch(error: unknown, info: ErrorInfo) {
    console.error(error, info.componentStack);
  }

  componentDidUpdate(previous: { resetKey?: string }) {
    if (this.state.error && previous.resetKey !== this.props.resetKey) this.setState({ error: null });
  }

  render() {
    const { error } = this.state;
    if (!error) return this.props.children;
    return (
      <div role="alert" className="m-4 rounded-md border border-border bg-card p-4">
        <p className="m-0 font-semibold">This page could not be shown.</p>
        <p className="dim m-0 mt-1 text-sm">Reload the page to try again.</p>
        <pre className="dim my-3 overflow-x-auto text-xs whitespace-pre-wrap">{error.message}</pre>
        <Button onClick={() => window.location.reload()}>Reload</Button>
      </div>
    );
  }
}
