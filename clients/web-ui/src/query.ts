import { QueryClient, type QueryKey } from '@tanstack/react-query';
import { useState } from 'react';

/**
 * The query cache for one signed-in session. Each sign-in gets a new one, so data loaded with one sign-in is not
 * shown after the next.
 *
 * `retry` is off so that a refusal is shown at once. `networkMode` is `always` because the API is
 * the server that sent this page: the default pauses every request while the browser reports that
 * it is offline, which on a machine with no internet connection includes requests to localhost.
 */
export function createQueryClient(): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false, networkMode: 'always' },
      mutations: { retry: false, networkMode: 'always' },
    },
  });
}

/**
 * Reads a query again, cancelling a read already on its way. Invalidating alone joins a first read that has not
 * answered, whose answer can be older than the change being read for.
 */
export async function readAgain(client: QueryClient, queryKey: QueryKey): Promise<void> {
  await client.cancelQueries({ queryKey });
  await client.invalidateQueries({ queryKey });
}

/**
 * The error of the last read that answered. TanStack clears `error` while it reads again a query that has no data,
 * which would take a banner or a stale mark down for the length of each retry.
 */
export function useLastError({ error, isFetching }: { error: unknown; isFetching: boolean }): unknown {
  const [last, setLast] = useState(error);
  const next = error ?? (isFetching ? last : null);
  if (next !== last) setLast(next);
  return next;
}
