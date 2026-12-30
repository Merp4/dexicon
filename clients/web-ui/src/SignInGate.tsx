import { useState } from 'react';
import { api, ApiError, setToken } from './api';
import { Button, ErrorBanner, Field, Input, Spinner } from './ui';

/**
 * The password, exchanged for a session bearer.
 *
 * It used to take a pasted API token, which meant the first thing a new install asked of
 * someone was to grep a 60-character secret out of a container log. The key model stayed;
 * it is now for agents, and administration is this.
 */
export function SignInGate({ onToken }: { onToken: (t: string) => void }) {
  const [value, setValue] = useState('');
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // Where the password is found. Closed until asked for, or until a password is refused.
  const [help, setHelp] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      // Anonymous, so the stale bearer of a previous session must not be sent with it.
      setToken(null);
      const session = await api.signIn(value);
      setToken(session.token);
      onToken(session.token);
    } catch (err) {
      setToken(null);
      setError(err);
      if (err instanceof ApiError && err.status === 401) setHelp(true);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="grid min-h-[100dvh] place-items-center p-4">
      <form onSubmit={submit} className="card p-6 w-[100%] max-w-[480px]">
        <h1 className="mt-0 mx-0 mb-1 text-xl">Dexicon</h1>
        <p className="dim mt-0 mx-0 mb-5 text-sm">
          Sign in to continue.
        </p>

        <Field
          label="Admin password"
        >
          <Input
            type="password"
            aria-describedby={help ? 'password-help' : undefined}
            autoComplete="current-password"
            autoFocus
            value={value}
            onChange={(e) => setValue(e.target.value)}
          />
        </Field>

        <button
          type="button"
          className="dim -mt-2 mb-3.5 min-h-[24px] text-xs underline underline-offset-2"
          aria-expanded={help}
          aria-controls="password-help"
          onClick={() => setHelp((shown) => !shown)}
        >
          Where do I find the password?
        </button>
        {/* Set as code, so the command reads as one thing to copy rather than as a sentence that happens to
            contain a pipe. */}
        <p id="password-help" hidden={!help} className="dim -mt-2 mb-3.5 text-xs">
          On a fresh install it is printed once in the container log, in quotes on the third line:{' '}
          <code className="mono">docker compose logs dexicon | grep -A 2 'admin password'</code>. Enter it without the
          quotes. Set <code className="mono">DEXICON_ADMIN_PASSWORD</code> in <code className="mono">.env</code> to pin
          your own.
        </p>

        {error != null && <div className="mb-3.5"><ErrorBanner error={error} /></div>}

        <Button variant="primary" type="submit" disabled={!value.trim() || busy} className="w-[100%] justify-center">
          {busy ? <Spinner /> : null} Continue
        </Button>
      </form>
    </div>
  );
}
