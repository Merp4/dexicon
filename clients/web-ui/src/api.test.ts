import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import optionsSource from '../../../src/Dexicon.Core/Configuration/DexiconOptions.cs?raw';
import { ApiError, UPLOAD_BATCH_FILES, api, setToken } from './api';
import { getApiCorporaOptions } from './generated/@tanstack/react-query.gen';
import { client } from './generated/client.gen';

/**
 * What the app does with a request that fails.
 *
 * This exists because of a bug that took the whole UI down. The generator was told
 * `throwOnError: true` and it had no effect: the generated SDK still defaults
 * to `ThrowOnError = false`, so a failed request came back as `{ data: undefined }`
 * rather than throwing. The facade returned that `undefined`, a component stored it in
 * state, and the next `.map` threw "Cannot read properties of undefined". A blank page,
 * on every load, while ErrorBanner sat there unused.
 *
 * Nothing in the type system objected: `data` is optional, and `data as T` erases it.
 * So the guarantee is asserted here instead.
 */
const problem = (status: number, title: string, detail: string) =>
  new Response(JSON.stringify({ type: 'about:blank', title, detail, status }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });

let fetchMock: ReturnType<typeof vi.fn>;

beforeEach(() => {
  fetchMock = vi.fn();
  client.setConfig({
    ...client.getConfig(),
    // The client's own `fetch`, not the global: it resolves `globalThis.fetch` when the
    // client is constructed, so a global stub installed later never reaches it.
    fetch: fetchMock as unknown as typeof fetch,
    // The app runs same-origin and sends `/api/...`. Outside a browser `new Request()` is
    // undici's, which rejects a relative URL, so the tests need an origin to resolve
    // against. Nothing else about the request changes.
    baseUrl: 'http://dexicon.test',
  });
});

afterEach(() => {
  setToken(null);
  client.setConfig({ ...client.getConfig(), fetch: undefined, baseUrl: '' });
});

describe('every request', () => {
  it('carries the bearer token', async () => {
    // The regression this file was written for. The client's `auth` option is only
    // consulted for operations the OpenAPI document marks as secured, and the document
    // declares no security schemes, so `auth` never ran, every request went out
    // anonymous, and the UI told people their token was wrong.
    setToken('dex_test-token');
    fetchMock.mockResolvedValue(new Response('[]', {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    }));

    await api.listCorpora();

    const request = fetchMock.mock.calls[0][0] as Request;
    expect(request.headers.get('Authorization')).toBe('Bearer dex_test-token');
  });

  it('sends no Authorization header when there is no token', async () => {
    // An empty bearer is not the same as none, and the server answers them differently.
    fetchMock.mockResolvedValue(new Response('[]', {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    }));

    await api.listCorpora();

    expect((fetchMock.mock.calls[0][0] as Request).headers.has('Authorization')).toBe(false);
  });
});

describe('a failing request', () => {
  it('rejects rather than resolving with undefined', async () => {
    fetchMock.mockResolvedValue(problem(401, 'Missing credentials', 'Provide a token.'));

    await expect(api.listCorpora()).rejects.toBeInstanceOf(ApiError);
  });

  it('carries the server’s own message, which is written for a person to act on', async () => {
    // "Unknown corpus 'api'. Corpora this key can reach: api-repo, rfc-library." is the most useful
    // thing in the response; a generic "Request failed" throws it away.
    fetchMock.mockResolvedValue(
      problem(404, 'Unknown corpus', "Unknown corpus 'api'. Corpora this key can reach: api-repo."),
    );

    await expect(api.getCorpus('api')).rejects.toMatchObject({
      status: 404,
      title: 'Unknown corpus',
      detail: "Unknown corpus 'api'. Corpora this key can reach: api-repo.",
    });
  });

  it('reports a status even when the body is not problem details', async () => {
    // A proxy or a crash can answer with anything at all.
    fetchMock.mockResolvedValue(new Response('<html>502</html>', { status: 502 }));

    await expect(api.listJobs()).rejects.toMatchObject({ status: 502 });
  });

  it('reports a network failure rather than swallowing it', async () => {
    fetchMock.mockRejectedValue(new TypeError('Failed to fetch'));

    await expect(api.listCorpora()).rejects.toBeInstanceOf(ApiError);
  });
});

describe('a successful request', () => {
  it('resolves with the body', async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify([{ id: 'c1', name: 'docs' }]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    );

    await expect(api.listCorpora()).resolves.toEqual([{ id: 'c1', name: 'docs' }]);
  });

  it('accepts a 204 with no body, because deletes answer that way', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 204 }));

    // null, not undefined: the client parses an empty body to null. Either way nothing
    // threw, which is what the delete call sites rely on.
    await expect(api.deleteCorpus('docs')).resolves.toBeNull();
  });
});

/**
 * Signing out ends the session on the server.
 *
 * The page clears the token as soon as it asks to sign out, and the interceptor reads the
 * token when the request goes out, which is later. The DELETE left with no Authorization
 * header, the server answered 204 with nothing to revoke, and the session went on working
 * until it expired. Measured live: the old token read /api/corpora with 200 after Sign out.
 */
describe('signing out', () => {
  const noContent = () => new Response(null, { status: 204 });

  it('sends the session it ends, though the page clears it at once', async () => {
    setToken('dxs_session');
    fetchMock.mockResolvedValue(noContent());

    const done = api.signOut();
    setToken(null);
    await done;

    const request = fetchMock.mock.calls[0][0] as Request;
    expect(request.method).toBe('DELETE');
    expect(request.headers.get('Authorization')).toBe('Bearer dxs_session');
  });

  it('does not end a session stored after it was asked', async () => {
    // A sign-out caused by a 401 can run behind a new sign-in in the same tab.
    setToken('dxs_old');
    fetchMock.mockResolvedValue(noContent());

    const done = api.signOut();
    setToken('dxs_new');
    await done;

    expect((fetchMock.mock.calls[0][0] as Request).headers.get('Authorization')).toBe('Bearer dxs_old');
  });

  it('asks nothing of the server with no session to end', async () => {
    await api.signOut();

    expect(fetchMock).not.toHaveBeenCalled();
  });
});

/**
 * A drop of many files is sent as several requests, because the server reads at most ten file
 * parts from one (`UploadOptions.BatchFiles`). The responses are merged into the one the
 * Documents screen summarises.
 */
describe('uploading many files', () => {
  /** What the result says of a file that was never sent. */
  const UNSENT = 'Not sent: an earlier request failed.';
  const files =(n: number) =>
    Array.from({ length: n }, (_, i) => new File(['x'], `f${String(i + 1).padStart(2, '0')}.txt`));

  /** The file names in the multipart body of one recorded call to `fetch`. */
  const sentNames = (call: unknown[]) => {
    const init = call[1] as RequestInit;
    return init.body instanceof FormData ? init.body.getAll('files').map((f) => (f as File).name) : [];
  };

  /** The answer for a request: every file in it stored, and a job named for the request. */
  const accepted = (n: number) => (_url: string, init: RequestInit) => {
    const sent = sentNames([_url, init]);
    return Promise.resolve(new Response(JSON.stringify({
      corpus: 'library',
      stored: sent.map((fileName) => ({ fileName, deduplicated: false })),
      failed: [],
      job: { id: `job-${n}` },
    }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
  };

  let uploadFetch: ReturnType<typeof vi.fn>;
  beforeEach(() => {
    uploadFetch = vi.fn();
    vi.stubGlobal('fetch', uploadFetch);
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('sends 25 files as requests of 10, 10 and 5, in order', async () => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockImplementationOnce(accepted(2))
      .mockImplementationOnce(accepted(3));

    const result = await api.uploadDocuments('library', files(25));

    expect(uploadFetch).toHaveBeenCalledTimes(3);
    const sent = uploadFetch.mock.calls.map(sentNames);
    expect(sent.map((n) => n.length)).toEqual([10, 10, 5]);
    expect(sent.flat()).toEqual(files(25).map((f) => f.name));
    expect(uploadFetch.mock.calls[0][0]).toBe('/api/corpora/library/documents');
    expect(result.stored.map((s) => s.fileName)).toEqual(files(25).map((f) => f.name));
    expect(result.corpus).toBe('library');
    expect(result.failed).toEqual([]);
    expect(result.job).toEqual({ id: 'job-3' });
  });

  it('sends a request after the previous one has answered', async () => {
    let release: () => void = () => {};
    uploadFetch
      .mockImplementationOnce((url: string, init: RequestInit) => new Promise((resolve) => {
        release = () => resolve(accepted(1)(url, init));
      }))
      .mockImplementationOnce(accepted(2));

    const done = api.uploadDocuments('library', files(11));
    await new Promise((r) => setTimeout(r, 0));
    expect(uploadFetch).toHaveBeenCalledTimes(1);
    release();
    await done;

    expect(uploadFetch).toHaveBeenCalledTimes(2);
  });

  it('concatenates the files each request refused, in order', async () => {
    uploadFetch
      .mockResolvedValueOnce(new Response(JSON.stringify({
        corpus: 'library',
        stored: [{ fileName: 'f01.txt', deduplicated: false }],
        failed: [{ file: 'f02.txt', error: 'f02.txt is empty.' }],
        job: { id: 'job-1' },
      }), { status: 200 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({
        corpus: 'library',
        stored: [{ fileName: 'f11.txt', deduplicated: true }],
        failed: [{ file: null, error: 'The request is over the bound.' }],
        job: { id: 'job-2' },
      }), { status: 200 }));

    const result = await api.uploadDocuments('library', files(11));

    expect(result.stored.map((s) => s.fileName)).toEqual(['f01.txt', 'f11.txt']);
    expect(result.failed).toEqual([
      { file: 'f02.txt', error: 'f02.txt is empty.' },
      { file: null, error: 'The request is over the bound.' },
    ]);
  });

  it('keeps what was stored when a later request fails, sends no more, and lists the unsent files', async () => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(problem(503, 'Service Unavailable', 'The catalogue is busy.'));

    const result = await api.uploadDocuments('library', files(25));

    expect(uploadFetch).toHaveBeenCalledTimes(2);
    expect(result.stored).toHaveLength(10);
    expect(result.failed).toEqual([
      { file: null, error: 'Service Unavailable: The catalogue is busy.' },
      ...files(25).slice(20).map((f) => ({ file: f.name, error: UNSENT })),
    ]);
    expect(result.job).toEqual({ id: 'job-1' });
  });

  it('sends the next request after one in which every file was refused', async () => {
    // The server answers 400 when nothing in a request was stored. Before batching, the files after
    // the refused ones in the same drop were stored, so the files after a refused batch still go.
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(problem(400, 'No files could be stored', 'f11.txt: empty; f12.txt: empty'))
      .mockImplementationOnce(accepted(3));

    const result = await api.uploadDocuments('library', files(21));

    expect(uploadFetch).toHaveBeenCalledTimes(3);
    expect(result.stored.map((s) => s.fileName)).toEqual([...files(10), ...files(21).slice(20)].map((f) => f.name));
    expect(result.failed).toEqual([
      { file: null, error: 'No files could be stored: f11.txt: empty; f12.txt: empty' },
    ]);
    expect(result.job).toEqual({ id: 'job-3' });
  });

  it.each([409, 413, 415, 422])('sends the next request after a %i answer', async (status) => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(problem(status, 'Refused', 'nothing stored'))
      .mockImplementationOnce(accepted(3));

    const result = await api.uploadDocuments('library', files(21));

    expect(uploadFetch).toHaveBeenCalledTimes(3);
    expect(result.stored).toHaveLength(11);
    expect(result.failed).toEqual([{ file: null, error: 'Refused: nothing stored' }]);
  });

  it.each([
    [401, 'Missing credentials', 'Provide a token.'],
    [403, 'Forbidden', 'The key lacks the ingest scope.'],
  ])('stops at a %i answer, as every later request would get the same one', async (status, title, detail) => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(problem(status, title, detail))
      .mockImplementationOnce(accepted(3));

    const result = await api.uploadDocuments('library', files(25));

    expect(uploadFetch).toHaveBeenCalledTimes(2);
    expect(result.stored).toHaveLength(10);
    expect(result.failed).toEqual([
      { file: null, error: `${title}: ${detail}` },
      ...files(25).slice(20).map((f) => ({ file: f.name, error: UNSENT })),
    ]);
  });

  it('returns the later batches when the first was refused outright', async () => {
    uploadFetch
      .mockResolvedValueOnce(problem(400, 'No files could be stored', 'f01.txt: empty'))
      .mockImplementationOnce(accepted(2));

    const result = await api.uploadDocuments('library', files(15));

    expect(result.stored).toHaveLength(5);
    expect(result.corpus).toBe('library');
    expect(result.failed).toEqual([{ file: null, error: 'No files could be stored: f01.txt: empty' }]);
  });

  it('rejects with the first error when every request was refused', async () => {
    uploadFetch
      .mockResolvedValueOnce(problem(400, 'No files could be stored', 'first'))
      .mockResolvedValueOnce(problem(400, 'No files could be stored', 'second'))
      .mockResolvedValueOnce(problem(413, 'Payload too large', 'third'));

    await expect(api.uploadDocuments('library', files(25))).rejects.toMatchObject({
      status: 400,
      message: 'No files could be stored: first',
    });
    expect(uploadFetch).toHaveBeenCalledTimes(3);
  });

  it('rejects with the first error when a request answered but nothing was stored anywhere', async () => {
    uploadFetch
      .mockResolvedValueOnce(new Response(JSON.stringify({
        corpus: 'library', stored: [], failed: [{ file: 'f01.txt', error: 'f01.txt is empty.' }], job: {},
      }), { status: 200 }))
      .mockResolvedValueOnce(problem(503, 'Service Unavailable', 'The catalogue is busy.'));

    await expect(api.uploadDocuments('library', files(15))).rejects.toMatchObject({ status: 503 });
  });

  it('records a refused request, then stops at a server error and lists what it did not send', async () => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(problem(400, 'No files could be stored', 'f11.txt: empty'))
      .mockResolvedValueOnce(problem(500, 'Internal Server Error', 'boom'))
      .mockImplementationOnce(accepted(4));

    const result = await api.uploadDocuments('library', files(35));

    expect(uploadFetch).toHaveBeenCalledTimes(3);
    expect(result.stored).toHaveLength(10);
    expect(result.failed).toEqual([
      { file: null, error: 'No files could be stored: f11.txt: empty' },
      { file: null, error: 'Internal Server Error: boom' },
      ...files(35).slice(30).map((f) => ({ file: f.name, error: UNSENT })),
    ]);
  });

  it('rejects with the first error when the first request fails with a server error', async () => {
    uploadFetch.mockResolvedValueOnce(problem(503, 'Service Unavailable', 'The catalogue is busy.'));

    await expect(api.uploadDocuments('library', files(25))).rejects.toMatchObject({
      status: 503,
      message: 'Service Unavailable: The catalogue is busy.',
    });
    expect(uploadFetch).toHaveBeenCalledTimes(1);
  });

  it('treats an empty answer to a later request as a failure that stops the drop', async () => {
    // The files in that request may have been stored; the response that says so did not arrive.
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockResolvedValueOnce(new Response('', { status: 200 }));

    const result = await api.uploadDocuments('library', files(25));

    expect(uploadFetch).toHaveBeenCalledTimes(2);
    expect(result.stored).toHaveLength(10);
    expect(result.failed[0].file).toBeNull();
    expect(result.failed[0].error).toContain('not an upload result');
    expect(result.failed.slice(1)).toEqual(files(25).slice(20).map((f) => ({ file: f.name, error: UNSENT })));
  });

  it('rejects an answer that is not an upload result', async () => {
    uploadFetch.mockResolvedValueOnce(new Response('{}', { status: 200 }));

    await expect(api.uploadDocuments('library', files(3))).rejects.toBeInstanceOf(ApiError);
  });

  it('reports a failure answered with a page rather than JSON by its status text', async () => {
    uploadFetch.mockResolvedValueOnce(
      new Response('<html>502 Bad Gateway</html>', {
        status: 502,
        statusText: 'Bad Gateway',
        headers: { 'Content-Type': 'text/html' },
      }),
    );

    await expect(api.uploadDocuments('library', files(3))).rejects.toMatchObject({
      status: 502,
      message: 'Bad Gateway',
    });
  });

  it('uses the same batch size as the server', () => {
    // `UploadOptions.BatchFiles` is a compile-time constant on the server and appears in neither
    // the OpenAPI document nor a setting, so the UI repeats it. Read from the source so that
    // changing one side fails here.
    const serverBatch = Number(optionsSource.match(/\bBatchFiles\s*=\s*(\d+)\s*;/)?.[1]);
    // A pattern that found nothing would make the comparison below fail for the wrong reason.
    expect(serverBatch).toBeGreaterThan(0);
    expect(UPLOAD_BATCH_FILES).toBe(serverBatch);
  });

  it('keeps what was stored when a later request does not reach the server', async () => {
    uploadFetch
      .mockImplementationOnce(accepted(1))
      .mockRejectedValueOnce(new TypeError('Failed to fetch'));

    const result = await api.uploadDocuments('library', files(15));

    expect(uploadFetch).toHaveBeenCalledTimes(2);
    expect(result.stored).toHaveLength(10);
    expect(result.failed).toEqual([{ file: null, error: 'Failed to fetch' }]);
  });

  it('rejects when the one request fails, as before', async () => {
    uploadFetch.mockResolvedValueOnce(problem(401, 'Missing credentials', 'Provide a token.'));

    await expect(api.uploadDocuments('library', files(3))).rejects.toMatchObject({
      status: 401,
      message: 'Missing credentials: Provide a token.',
    });
    expect(uploadFetch).toHaveBeenCalledTimes(1);
  });

  it('makes exactly one request for 10 files and returns its answer as it came', async () => {
    uploadFetch.mockImplementationOnce(accepted(1));

    const result = await api.uploadDocuments('library', files(10));

    expect(uploadFetch).toHaveBeenCalledTimes(1);
    expect(sentNames(uploadFetch.mock.calls[0])).toHaveLength(10);
    expect(result.stored).toHaveLength(10);
    expect(result.job).toEqual({ id: 'job-1' });
  });
});

/**
 * What a key's reach looks like on the wire. The server tells "every corpus" from "no corpus" by
 * `allCorpora`, so a body that left it out, or sent an empty list for either, would be refused.
 */
describe("a key's reach on the wire", () => {
  const ok = () => new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
  const sentBody = async () => (await (fetchMock.mock.calls[0][0] as Request).json()) as Record<string, unknown>;

  it('says every corpus when a key is created for all of them', async () => {
    fetchMock.mockResolvedValue(ok());

    await api.createToken('agent', ['search'], { all: true });

    expect(await sentBody()).toEqual({ name: 'agent', scopes: ['search'], allCorpora: true });
  });

  it('sends the days until a new key expires', async () => {
    fetchMock.mockResolvedValue(ok());

    await api.createToken('agent', ['search'], { all: true }, 30);

    expect(await sentBody()).toEqual({ name: 'agent', scopes: ['search'], allCorpora: true, expiresInDays: 30 });
  });

  it('says none when a key is restricted to an empty list', async () => {
    fetchMock.mockResolvedValue(ok());

    await api.setTokenCorpora('t1', { all: false, corpusIds: [] });

    expect(await sentBody()).toEqual({ allCorpora: false, corpusIds: [] });
  });

  it('lists the corpora a key is restricted to', async () => {
    fetchMock.mockResolvedValue(ok());

    await api.setTokenCorpora('t1', { all: false, corpusIds: ['c1', 'c2'] });

    expect(await sentBody()).toEqual({ allCorpora: false, corpusIds: ['c1', 'c2'] });
  });

  it('sends no list when a key is set to every corpus', async () => {
    fetchMock.mockResolvedValue(ok());

    await api.setTokenCorpora('t1', { all: true });

    expect(await sentBody()).toEqual({ allCorpora: true });
  });
});
/** A screen that reads through the generated query options fails with the same error as a call through `api`. */
describe('a failure from the generated query options', () => {
  it('is an ApiError carrying the server\'s own message', async () => {
    fetchMock.mockImplementation(async () => problem(404, 'Not found', "Unknown corpus 'api'."));
    const options = getApiCorporaOptions();

    const read = options.queryFn!({ queryKey: options.queryKey, signal: new AbortController().signal } as never);

    await expect(read).rejects.toBeInstanceOf(ApiError);
    await expect(read).rejects.toMatchObject({ status: 404, title: 'Not found', detail: "Unknown corpus 'api'." });
  });
});
