import { QueryClient } from '@tanstack/react-query';

/**
 * The query cache for one signed-in session. Each sign-in gets a new one, so what one key read is
 * never drawn for the next.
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
