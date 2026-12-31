# Auth

## What the auth model protects

Dexicon is a local developer tool that a small team may share. Its auth model limits which corpora
a credential can reach. It does not separate one user's data from another's. A corpus is a named
collection of sources that are indexed and searched together, and a key is the credential that an
agent presents. A key reaches every corpus, or the corpora it is mapped to. A search that names a
corpus the key cannot reach returns an error rather than an empty result. Anyone who can reach the
Docker socket, the Qdrant port or the data volume can read everything, and nothing done in the
application changes that. The admin password reaches every corpus, because the UI has to list a
corpus before an administrator can map a key to it.

[Deployment](09-deployment.md) describes how to close the infrastructure gaps.

## The model

```
password ──▶ session ──▶ admin, every corpus
                                                    ┌──▶ Qdrant filter
key ──────▶ principal ──▶ mapped corpora ───────────┘   (enforcement)
             (+ scopes)
```

There are two credentials. The administrator signs in with a password
and gets a session, which reaches every corpus. An agent presents an API key. The server turns the
key into a principal, which is its record of the authenticated caller: the key's id, name and
scopes. A scope is a permission. The corpora that the key reaches become the filter on the Qdrant
query, and that filter is where the limit is enforced.

### The admin password

An install has one admin password. It is the only route to the `admin` scope, so no agent's
configuration file ever holds a credential that can delete a corpus or mint a key.

- The password is seeded from `DEXICON__ADMIN__PASSWORD`, which is `DEXICON_ADMIN_PASSWORD` in
  `.env`. Without that, it is generated and printed once to the container log on first start. The
  log shows it in double quotes, two lines below a box headed `Dexicon admin password`, so this
  command finds it: `docker compose logs dexicon | grep -A 2 "admin password"`. A value that is set
  is applied on every start, which is also the way back in after forgetting the password. Nothing in
  the UI or the API changes the password.
- It is stored in the catalogue (the SQLite database) as a PBKDF2-HMAC-SHA256 hash with 600 000
  iterations and a 32-byte salt, and it is verified in constant time. The environment is read at
  start-up and not on each request.
- To sign in, a client posts the password to `POST /api/session`, which returns a `dexs_…` bearer
  token valid for 12 hours. The session is held in memory and nowhere else, so a restart signs you
  out. `DELETE /api/session` ends the session at once.

A person can choose the admin password and a bootstrap key, and a chosen value can be guessed. Choose
a long random value for each. Failed password attempts are throttled by a delay: 1 second before the third
attempt, doubling with each further failure to a cap of 30 seconds. Failures are counted globally,
because there is one password and all callers reach the container from the same gateway address. The
delay is served before the password is checked, so a correct password sent during an attack waits
too. The counter is reset by a successful sign-in, by 15 minutes without a failure and by a restart.

One attempt is checked at a time, so the delay also separates attempts that are sent together.
Another attempt waits for its turn, and is refused with 429 and a `Retry-After` header when the wait
runs out. The wait is 35 seconds by default, longer than the longest delay, so a second tab or a
reloaded page does not get a refusal when one attempt is ahead of it. `DEXICON_ADMIN_SIGNINWAITSECONDS` changes it, from 1 to 300.
No value turns off the one-at-a-time check. A refused attempt is not checked and does not count as a
failure. A queue with no limit on the wait was rejected, because the owner would wait behind every
guess already sent.

A lockout after repeated failures was rejected, because anyone able to reach the port could use it to
deny the owner access. The one-at-a-time rule has a weaker form of that cost: a caller who keeps
sending attempts can have the owner's attempts refused for as long as they continue. Signed-in
sessions and API keys are not affected. If this happens, find and stop the caller, or restrict who can
reach the port.

### API keys

An agent authenticates with an API key. Use one key per agent, because the corpus mapping belongs to
the key.

- A key has the form `dex_<26-char ULID>_<32-byte base64url secret>`, where a ULID is a sortable
  unique identifier. The prefix lets secret scanners find keys by searching for it, and the id lets
  the UI show and revoke a key without storing its secret. A key adopted from
  `DEXICON__BOOTSTRAP__TOKEN` keeps the id it was given.
- A key is stored with the same PBKDF2 parameters as the password. It is shown once, at creation,
  with a copy button, and cannot be shown again because the secret is not stored.
- A key holds one or more scopes, and each scope permits a group of operations:
  - `search` reads and queries.
  - `ingest` additionally permits a reindex of the corpora the key is mapped to, and permits
    uploading and attaching documents
    ([D-28](decisions.md#d-28-an-admin-password-and-scoped-api-keys)).
  - `configure` permits creating corpora, and adding or changing their sources and filters, over
    MCP. A source is what a corpus reads its content from, such as a folder. `configure` removes no
    corpus or source, though a narrower filter, limit or history setting drops what it leaves out
    from the index at the next refresh
    ([D-36](decisions.md#d-36-a-configure-scope-agents-set-up-what-is-indexed)).
  - `configure-with-approval` permits asking for the same changes. Each one is applied only when an
    administrator approves it
    ([D-56](decisions.md#d-56-a-keys-configuration-changes-can-wait-for-approval)).
  - `propose` permits asking for a source, chunk set (one way of cutting and embedding a corpus),
    document or corpus to be removed. A person then approves or rejects the request, and the scope
    itself removes nothing
    ([D-39](decisions.md#d-39-agents-ask-for-removals-and-a-person-decides)).
  - `destroy` permits detaching an uploaded document from a corpus over the API, and replacing one by
    sending different content under its name (which also needs `ingest`). No person decides either.
    Both delete the old document when no other corpus holds it
    ([D-40](decisions.md#d-40-detaching-a-document-has-a-scope-of-its-own),
    [D-43](decisions.md#d-43-detaching-a-document-deletes-it-when-no-corpus-holds-it)).
- The scopes are independent, and a key holds the ones it is given. `propose` is neither implied by
  `configure` nor required for it, and `ingest` does not carry `destroy`. The exception is that a
  key holds `configure` or `configure-with-approval` and not both. A request for both is answered
  400 `Conflicting scopes`.
- `admin` is not issuable to a key. `POST /api/tokens` and `PUT /api/tokens/{id}/scopes` answer
  400 `Unknown scope` when it is requested, and the token service drops it from any key that reaches
  it another way.
- A key adopted from the environment starts with `search` and `ingest` only, and the others can be
  added afterwards.
- At the 0.6.7 upgrade, the migration `GrantDestroyToIngestKeys` gave `destroy` once to every key
  that held `ingest`, so none of them lost the ability to detach a document. A key issued after that
  upgrade holds what is ticked when it is created, and the Access page ticks `search` alone by
  default. Releases after 0.9.0 grant no scope by migration. They say under **Upgrading** in
  `CHANGELOG.md` which keys a change to their scopes or reach affects
  ([D-57](decisions.md#d-57-a-migration-grants-no-scope-and-a-release-names-the-keys-its-scope-changes-affect)).
- Scopes can be changed after issue, on the Access page or with `PUT /api/tokens/{id}/scopes`, under
  the same rules. The change evicts cached principals, so a removed scope is refused on the agent's
  next call. A key holds at least one scope: `PUT` with none answers 400 `No scope`, and a
  `POST /api/tokens` that names none issues `search`.
- A key can be renamed, on the Access page or with `PUT /api/tokens/{id}/name`
  ([D-55](decisions.md#d-55-a-corpus-and-a-key-can-be-renamed-by-the-administrator)). Its secret,
  scopes and reach do not change. A name, new or changed, is at most 200 characters with no control
  character. A revoked key keeps its name.
- A key may have an expiry, set with `expiresInDays` on `POST /api/tokens`. The value is 0 to
  36,500, where 0 means no expiry, and anything else is `400`. The Access page offers no expiry, 7, 30 or 90
  days, or one year when a key is created, and shows the date on the key. An expiry cannot be changed afterwards.
- A key can be revoked, and revocation is effective immediately. The server caches each principal for
  60 s, and revocation stops the cached entry being used. A request that is already being verified when the key is
  revoked, or its scopes are changed, still completes, but its result is not reused. While
  `DEXICON__BOOTSTRAP__TOKEN` is set, a revoked bootstrap key is restored at the next start, so remove
  the variable as well.

### What a key reaches

The `AllCorpora` column of the `tokens` table, and the rows in the `token_corpora` table, decide
what a key reaches. Both are edited in the UI under **Access**.

| `AllCorpora` | Rows | Reaches |
|---|---|---|
| true | none | every corpus, including ones created later |
| false | one or more | exactly those |
| false | none | no corpus |

Removing a corpus deletes the rows that name it, so a key restricted to that one corpus is left
restricted to nothing and does not start reaching every corpus. Such a key is refused with
`can reach no corpora`. Give it a corpus under **Access**, or revoke it.

A new key reaches every corpus when the request names neither `allCorpora` nor `corpusIds`.
Otherwise the request sends `allCorpora: true`, or `corpusIds` with the whole set of corpora.
`POST /api/tokens` and `PUT /api/tokens/{id}/corpora` refuse an empty `corpusIds` sent without
`allCorpora`. With `allCorpora: false`, an empty list means no corpus. `PUT /api/tokens/{id}/corpora` also refuses a
request with neither field. A refused request changes nothing. A request names at most 1,000 corpora.
A principal whose key has no row in `tokens` reaches no corpus.

The mapping does not limit `configure`. A key holding it can add any mounted folder to a corpus it
reaches, or create a corpus over that folder, and then search it. Such a key therefore reaches the
whole workspace (the folders mounted into the container), and the Access page says so when the scope
is ticked. When a restricted key creates a corpus, the corpus is added to its mapping, so that the
key can reach what it made. This includes a key restricted to nothing.

A key holding `configure-with-approval` has the same reach, and gains it one approved change at a
time. `list_folders` needs no approval, so the key sees the names of the mounted folders and which
of its corpora read them. Revoking a key does not cancel the requests it has made. Reject them on
the Approvals screen.

The mapping is read from the catalogue on every request. It is kept out of the 60-second principal
cache so that ticking a corpus takes effect on the agent's next call, with no restart and no change to
the agent's configuration. A newly granted scope can take longer to show, as the next section
describes.

### The MCP tool list is not live

A key is not shown the MCP tools that its scopes do not allow. Listing them and refusing the call
was rejected, because an agent that can see a tool will call it, spend a turn on the error, and
sometimes retry.

| A key without | Is not shown |
|---|---|
| `ingest` | `index_refresh` |
| both `configure` and `configure-with-approval` | `list_folders`, `configure_corpus`, `configure_source` |
| `configure-with-approval` | `configure_status` |
| `propose` | `propose_removal`, `removal_status` |
| `search` | the six tools that read the index: `search_index`, `find_similar`, `list_corpora`, `list_files`, `get_context`, `index_status` |

A list-tools filter registered in `Program.cs` removes the hidden tools from `tools/list`, and
`ToolVisibility.HiddenFrom` decides which they are. The list request carries the bearer token like
every other request. Each tool also checks its scope when it is called.

The transport is stateless
([D-12](decisions.md#d-12-stateless-streamable-http-mcp-2026-07-28)), which means that the server
keeps no session with a client. There is therefore no `notifications/tools/list_changed` to send,
and a client lists the tools when it connects and caches the list. A newly granted scope reaches an
agent's tool list when its client reconnects. A newly mapped corpus reaches the agent on its next
call. The UI says so next to the tick.

### Browser auth

The SPA (the web UI) holds the session bearer token in `sessionStorage` and sends it as
`Authorization: Bearer`. It uses no cookies, so it is not exposed to CSRF (cross-site request
forgery). Closing the tab discards the browser's copy of the token. The session itself lasts until
sign-out, a restart or 12 hours.

### Paths served without a credential

The auth middleware runs before any endpoint handles a request, and it lets these paths through
without a bearer token: `/`, `/index.html`, `/favicon.ico`, `/robots.txt`, everything under
`/assets/`, `/healthz/live`, `/healthz/ready`, and `/api/session` (sign-in and sign-out). Matching
is by exact path, or by the `/assets/` prefix, and ignores case.

Every other path requires a credential, including `/healthz`, `/mcp` and
`/openapi/integration.json`. A request without one to any other path is therefore answered 401,
whether or not the path exists. With a credential, a path that does not exist is answered 404
([UI](08-ui.md#shell)). The static file middleware runs ahead of the auth middleware and serves the
web root, which the image fills with `index.html` and the files under `assets/`.

## Enforcement

Every search and every read of a named corpus calls one function. Listings filter by the same
visibility query.

```csharp
// The corpora this principal may read, given what they asked for.
// Throws ScopeResolutionException if the result would be empty.
Task<ResolvedScope> ResolveReadableAsync(Principal principal, IReadOnlyList<string>? requested);
```

The function follows these rules:

1. It starts from the corpora the caller may reach. For an admin session that is every corpus. For a
   key it is every corpus when its `AllCorpora` is set, and otherwise the corpora mapped to it,
   which may be none.
2. If `requested` is non-empty, it intersects the two. A requested corpus that is not reachable
   produces a named error (`Unknown corpus 'x'. Corpora this key can reach: …`). Dropping it
   silently would return incomplete results.
3. If the result is empty, it throws. No search reaches Qdrant without a `corpus_id` filter. Reads of
   a file's chunks (`get_context`, the file view, a `dexicon://` resource and the neighbouring chunks
   around a hit) resolve the scope first and then filter by chunk set. The indexer and the start-up
   passes (`PurgeUnsetChunksAsync`, the path-prefix and sparse-weighting backfills) query without a
   scope, and they answer no request.

Rule 3 is enforced in three layers:

- In the application, `ResolveReadableAsync` throws and never returns an empty scope.
- In the repository class, `QdrantVectorStore.SearchAsync` raises `UnscopedQueryException` for a
  search with no corpus in its scope, and the exception names the method.
- In storage, `hnsw_config.m = 0` turns off the collection-wide index for dense vectors, so an
  unfiltered dense query has to scan them all. It does not affect the index for sparse vectors. This
  layer does not prevent a leak: it only makes an unfiltered query slower, at about twice the time of
  a filtered one ([Data model](03-data-model.md#collection-config-multitenancy)). The two layers above
  are what prevent a leak.

A write to an existing corpus passes two checks. The first is the scope guard at the endpoint, which decides from the
key's scopes what the caller may do:

| Scope | Decides whether the caller may |
|---|---|
| `ingest` | reindex at all |
| `configure` | change a corpus or its sources |
| `configure-with-approval` | ask for such a change |
| `propose` | ask for a removal |
| `destroy` | detach or replace a document |

The second is `ResolveWritableAsync`, which applies the same resolution and decides which corpus the
caller meant, within what it can reach. Neither check substitutes for the other. Approving or
rejecting a request requires `admin`, which no key can hold, so no key can approve its own request.

Access to a stored document depends on its attachment, which means on the corpora that hold it.
Knowing the document's hash grants nothing. A key reads the text of a document, and attaches it to
another corpus, only when a corpus the key reaches holds it. A request for a document that only
other corpora hold is answered `404`, the same as for a document that does not exist. An
administrator reaches every corpus, so the same rule lets an administrator attach any document that
a corpus holds. A document that no corpus holds is deleted by the last detach, or at the next start
when an upload stored it and could not attach it. An attach of its hash is answered `404`.

A key that is revoked or has expired reaches no corpus from then on. A session that has signed out
reaches none either, including through a progress stream that was opened before: the stream shows
nothing from its next heartbeat. Corpus names are unique across the instance, so a key that tries to
create a corpus under a name in use learns that the name is taken. It is not told the stored name of
the corpus that holds it. `/healthz` counts the corpora a key reaches, and reports a running job
only if the job is in one of them.

### Tests

`KeyScopingTests` covers these behaviours:

- A key mapped to one corpus sees only that one.
- Naming another corpus, by name or by guessed id, is a `ScopeResolutionException` and not an empty
  list.
- A key set to every corpus sees everything, including a corpus made later.
- A key restricted to nothing, or with no row, sees nothing.
- Removing the corpus a key was restricted to leaves it seeing nothing.
- Editing a mapping changes what the same principal resolves to without the key being reissued.
- An empty scope throws.
- The vector store refuses a query with no corpus filter.

`KeyReachTests` holds the tests for the requests that set a key's reach, and for the migration that
gave existing keys the setting. `AdminPasswordTests` covers the password round trip, that changing
the password invalidates the old one, that a key requesting `admin` does not get it, and that the
throttle doubles, caps and resets, and that a second attempt waits for its turn and is refused when the wait runs out.

## Audit

Every authenticated request writes a structured log line. It holds the credential's id and name,
never its value, plus the method, path and status. A rejected credential (401) is logged at Warning
level with the reason. A failed sign-in logs the consecutive count and the delay that the next
attempt will wait. A 403 for a missing scope appears only in the request line. The bodies of the 401
and 403 answers are in [The integration API](13-integration.md#errors).

A rejected credential has no id or name to log, so its line carries the remote address, the caller's
user agent and eight hex characters of a SHA-256 of what was presented. These distinguish a browser
tab left open on an expired session from someone working through a list of guesses. The digest is 32
bits, which is enough to recognise a repeating caller while revealing little. It is not secret: anyone
who can read the logs can compute the digest of a candidate credential and compare, with a 1 in 2^32
chance of a false match.

The user agent is the caller's own text, so it is capped, and every control character in it is
replaced with U+FFFD before it is logged. Control characters in the request path and in a key's name
and id are replaced in the same way. The console template also escapes properties. The
replacement also protects outputs that this escaping does not cover.

The audit trail is the container log. Storing it in SQLite is deferred to v2. A mapping change is
logged as a request, without what changed, so the log cannot be used to restore the mapping on a fresh
machine ([D-28](decisions.md#d-28-an-admin-password-and-scoped-api-keys)).

## What is deferred, and why

| Deferred | Reason |
|---|---|
| OIDC / SSO (sign-in through an external identity provider) | A local dev tool with three users does not need an identity provider, and adding one would double the auth surface. It can be added later without replacing the password and key model. |
| More than one admin | Several passwords would be user accounts, which [D-10](decisions.md#d-10-static-tokens-and-a-tenant-header) rejected and D-28 did not reinstate. |
| A named mapping that several keys share | It would add one entity and two join tables to hold a list that each key can hold directly. It is worth adding when keys start being kept in sync by hand. |
| Per-corpus write ownership | A corpus has no owner, and `ingest` governs reindexing over whatever a key reaches. This is worth revisiting if an endpoint is ever shared across a team. |
| Rate limiting per key | A key that Dexicon issues has a random 32-byte secret and is not guessable. Throttling a key would let anyone degrade an agent's traffic by presenting bad bearer tokens. The password is throttled because a person chooses it. |
| Restoring the mapping from a file | The configuration export ([D-53](decisions.md#d-53-the-configuration-can-be-downloaded-as-a-file)) writes each key's scopes and reach without its secret, and import ([D-54](decisions.md#d-54-a-configuration-file-can-be-read-into-an-instance-without-deleting-a-corpus-source-or-chunk-set)) reports keys as `not imported`. Reading them needs a way to create a key without a secret and give it one on the Access page. |
