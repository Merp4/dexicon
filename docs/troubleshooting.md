# Troubleshooting

This page lists common setup problems by symptom.

---

## "My PDF is in the corpus but nothing matches it"

Look at the file's status in the corpus. A PDF with no text layer (a scan, or a photo of a page) is
marked `empty`, which the web UI shows as **no text**. The reason reads
`no text layer (probably a scanned PDF), and OCR is not supported`. Dexicon does not perform OCR
(reading text from images), so such a file has no text to index.

If the status is `indexed` but search still misses text that is definitely in the file, check the
chunk count (a chunk is a piece of a file). Very few chunks for a book-sized document usually means
that the text was extracted as a few very long lines, and that the embedding model silently cut off
the end of each. Open the **Embedding models** tab under Settings and run **Test limits** on
the model. The test reports the model's real size limit, and whether the model truncates longer
text or returns an error.

---

## "The agent connected but sees no corpora"

There are three causes. Check them in this order.

1. The key has no `search` scope (a scope is a permission that a key holds). `list_corpora` returns
   `This key has scopes [ingest] and needs 'search'`. Issue a key that has the scope.
2. The key is not mapped to the corpora. A key reaches every corpus when it is set to do so under
   Access. Otherwise it reaches only the corpora that are ticked for it. If it was restricted to a
   single corpus and that corpus has been removed, it reaches none. `list_corpora` then says
   `Key 'x' can reach no corpora`. Choose every corpus or tick one, and the next call sees the
   change.
3. No corpus has been created yet, and `list_corpora` returns the same `can reach no corpora`
   message. Create one in the web UI. A new corpus is listed before its first index has finished.
   The web UI shows that job, and `index_status` reports it too.

---

## "The agent lacks `index_refresh` or the configure tools"

The server lists to a key only the tools that its scopes allow
([Connecting an agent](12-clients.md#key-scopes)). There are two causes. Check them in this order.

1. The key lacks the scope. The `ingest` scope lists `index_refresh`. The `configure` scope lists
   `list_folders`, `configure_corpus` and `configure_source`, and `configure-with-approval` lists
   those three and `configure_status`. The `propose` scope lists `propose_removal` and
   `removal_status`. A key adopted from `DEXICON_BOOTSTRAP_TOKEN` starts with only `search` and
   `ingest`, so it has no configure tools until you tick `configure` for it under Access.
2. The client has not listed the tools again. The server sends no notification when a key's scopes
   change. A client lists the tools when it connects, and keeps that list. After you tick a scope,
   restart the client session. Whether a reconnect command lists the tools again depends on the
   client.

If you call a tool without its scope, the server refuses the call with a message such as this one:
`This key has scopes [search] and needs 'ingest'. Whoever runs Dexicon can grant it on the Access page.`
The brackets hold the scopes that the key has.

---

## "Search returns nothing, but the corpus says it is indexed"

Check `/healthz` (the server's health endpoint) or click **Check connectivity** under Settings →
Dependencies. Both check the default model only, and a chunk set may use another. For the corpora that your key reaches, `/healthz` also lists models
that Ollama no longer has (`missingModels`), chunk sets whose model now gives different results
(`changedModels`), and chunk sets whose document template has changed since they were embedded
(`changedFramings`). The document template is the text that is added around a chunk before it is
embedded.

For Ollama, the result can be up to 15 seconds old. "Reachable" means only that Ollama responded and
listed the model, so a model that fails to load still shows as reachable. For a hosted provider, a successful result can be up to an hour old.
The `degradedReason` field of a degraded search response gives the current error.

If embeddings are unavailable, semantic and hybrid search degrade to **keyword only** and say so in
the response. The REST result carries `degraded: true`
and a `degradedReason`, and the MCP reply carries a `! DEGRADED: <reason>` line after its header.
Keyword search continues to work.

If the corpus was indexed a while ago and nothing matches at all, its vectors may be in a collection
that nothing reads any more. A collection is where Qdrant, the vector database, stores vectors.
An upgrade that changes the extraction code, the chunking code or the model's document and query
templates can mark every file `pending`. Reindex, and check that the chunk counts return.

---

## "A search says a corpus could not read all of its source"

The search note reads as follows: `Corpus 'books' (last indexed 2026-11-01 08:30Z) could not read
all of its source on its last pass, so some results can be from an earlier pass.` A pass is one indexing run
over a corpus. The note says `never` in place of the date if the set has not completed a pass, and
it names a chunk set other than the default as `books:name`. The results are real, but those from
what could not be read are only as recent as the date in the note. Dexicon removes nothing that is already indexed
when a source (a folder or repository that the corpus reads), or a folder inside one, is out of reach. The job message, on the **Jobs** screen
and in `index_status`, says which source failed and why:

- `Workspace path 'p' is not available under /workspaces.`: the folder does not exist in the
  container, because it is not under `WORKSPACE_ROOT` or because the drive or share behind the mount
  is unavailable. Check with
  `docker compose exec dexicon ls /workspaces`.
- `Source 'p' is not a git repository, so it has no history to index.`: a history source (one that
  indexes commits) has to point at the repository's root, which holds `.git`.
- `Source 'p' could not read 'x' ...` or `Source 'p' could not read its folder ...`: the server cannot open or list
  the folder named, or in the second message the source's own folder. Where the name is a `.gitignore` or
  `.git/info/exclude`, the server cannot open that file, and nothing is indexed from its folder until it can. See
  [folders and files that cannot be read](04-ingestion.md#folders-and-files-that-cannot-be-read).
- `Source 'p' was not indexed because ...`: the directory walk cannot use an ignore file or a glob,
  or one of them is past its limit. The message names the file and the line.

A source at the workspace root appears as `(workspace root)` in these messages. The state describes
the last pass only, so a **Refresh** that reaches the source replaces it. A different note says that
a corpus `had files that failed to embed on its last pass`. It means that the embedding service did
not answer for some files. Those files are missing from results until a later pass indexes them,
and a refresh retries them.

---

## "The mount path is not in the picker"

The picker shows what is mounted at `/workspaces` inside the container, not your host's file system.
If your code is not under `WORKSPACE_ROOT` in `.env`, neither the container nor the picker can see
it.

```bash
grep WORKSPACE_ROOT .env
docker compose exec dexicon ls /workspaces
```

The second command shows what Dexicon can see. A path that is not in its output does not exist for
Dexicon, even if it exists on the host.

Mounts are read-only by design. Dexicon does not write to source trees.

---

## "Everything is 401"

- **No key**: the response is `Provide a key: Authorization: Bearer dex_…, or sign in at / for the UI.`
- **Revoked or expired**: a revoked key is refused on the next request. An expired key can still be
  accepted for up to 60 seconds, which is how long the server caches the identity behind a key (the
  principal cache).
- **Lost a key**: you cannot recover it, because only a PBKDF2 hash (a one-way fingerprint) of its
  secret is stored. Sign in, issue another key under **Access**, and then revoke the old one.
- **Lost the admin password**: set `DEXICON_ADMIN_PASSWORD` in `.env` and recreate the container
  with `docker compose up -d`. Dexicon applies a configured password on every start. Do not delete the
  catalogue (the database that records the corpora) to recover, because that deletes every corpus.
- **Pasted a key into the sign-in form**: the form takes the password, not a key. It sends what you
  type to `POST /api/session` as a password, so a key is refused with "Incorrect password" and
  counts as a failed attempt.
- **The password is refused, and then the form waits**: the log prints the password in double
  quotes, and the quotes are not part of it. After two failed attempts, each further failure doubles
  the wait, up to 30 seconds. All callers share one count of failures. The count is reset by a
  correct password, or after 15 minutes without a failure.
- **"Another sign-in is being checked"**: sign-in attempts are checked one at a time, and this one
  waited 35 seconds (`DEXICON_ADMIN_SIGNINWAITSECONDS`) without getting a turn. Try again after the
  number of seconds in the message. If it keeps appearing, something else is sending attempts to
  the sign-in endpoint, such as a script retrying with an old password. The log has a `Failed admin sign-in` line for each wrong password that was checked.

---

## "The first run sits doing nothing for ten minutes"

Ollama is downloading the embedding model, which is several hundred megabytes. The container's
healthcheck waits until the **model** is present, not only until the Ollama daemon is running, so
that Dexicon does not start indexing before the model can embed.

```bash
docker compose logs -f dexicon-ollama
```

`docker compose up -d` waits for that healthcheck, which allows about ten minutes. On a slow
connection the command can give up first, reporting a dependency that failed to become healthy. The
download continues in the container. When `docker compose logs dexicon-ollama` shows that the pull
has finished, run `docker compose up -d` again.

---

## "Warnings on first start"

```
[WRN] The migration operation '"PRAGMA foreign_keys = 0;\n"' from migration '"DocumentLibrary"' cannot be executed in a transaction. If the app is terminated or an unrecoverable error occurs ...
[WRN] Overriding HTTP_PORTS '"8080"' and HTTPS_PORTS '""'. Binding to values defined by URLS instead '"http://0.0.0.0:8477"'.
```

These warnings are expected, and Dexicon does not suppress them. The first comes from a schema
migration of the catalogue database, which rebuilds a table with foreign keys disabled outside the
transaction. This matters only if the process is killed *during* a
migration. [Deployment](09-deployment.md#the-warnings-on-first-run) says what to do then, and lists
all the warnings. The `HTTP_PORTS` line is ASP.NET Core reporting that the base image sets one port
and Dexicon sets another.

---

## "Indexing is slow"

With Ollama on a CPU, `embeddinggemma` embeds roughly 0.5 to 2 chunks per second. On a CPU-only
desktop, batches of 32 chunks of about 1,000 characters took 15 to 81 seconds. A 400-page book is
thousands of chunks. This is normal for the hardware. A job whose phase or file count is still
changing has not stalled.

To make indexing faster, use a GPU (`docker-compose.gpu.yml`), raise
`DEXICON_EMBEDDING_MAXCONCURRENCY` and `OLLAMA_NUM_PARALLEL` together in `.env`, or use a smaller
model. A corpus with several chunk sets walks the directory tree once for each set, so it costs
proportionally more.

---

## "The build fails with MSB3027, file locked by Dexicon"

This happens only when you run the app on the host. The detached development instance holds its own
DLLs, and `dotnet test` rebuilds the host project because the test project references it.

```powershell
./scripts/dev.ps1 test      # stops, tests, restarts if it was running
```

---

## "I changed a setting and nothing happened"

**Chunking settings** belong to a chunk set, not to the corpus. Changing it queues a re-chunk of that
set only.

An **embedding model** cannot be edited, because vectors from different models cannot be compared. Add a chunk set on the new
model. Searches keep using the current set while Dexicon fills the new one (the backfill). When the
new set is complete, promote it, which makes it the default set.

A setting in **`.env`** takes effect when the container is recreated, so run `docker compose up -d`.
Dexicon reads its configuration at startup, and `docker compose restart` keeps the old environment.
`.env` accepts the `DEXICON_*` names that are listed in `.env.example` and in
[Deployment](09-deployment.md#configuration). Compose passes the application's settings to the
container as `DEXICON__SECTION__KEY`. It uses `DEXICON_BIND`, `DEXICON_PORT`, `DEXICON_TAG`,
`DEXICON_OWNER` and `DEXICON_GPU_DEVICE_IDS` itself, to decide how to run the containers. A
`DEXICON__*` name written in `.env` is not passed at all.

If a documented setting has no effect, report it.

---

## "A history source's newest commit stopped moving"

A history source follows a git ref, such as a branch, which only git on the host updates. Find your case below. In the first two, the source's row shows the quoted text.

- **"52 behind origin/main"**: the source follows a local branch, often through `HEAD`, and nobody
  has pulled. Either edit the source and pick **Follow origin/main instead**, or pull.
- **"fetched 3d ago"**: the source follows a remote-tracking branch, and the host has not fetched
  since then. Schedule `git fetch`, or run `git maintenance start` and follow the prefetched ref, as
  [Ingestion](04-ingestion.md#following-a-remote-without-dexicon-fetching) describes.
- **A prefetched ref**: `git maintenance` has stopped running, or it cannot reach its credential. A
  prefetch records no time, so the only sign is a newest commit that stops moving.

---

## "The container restarts in a loop"

```
[12:00:00Z FTL] Dexicon terminated unexpectedly
System.ArgumentException: A bootstrap token must start with 'dex_'. (Parameter 'presented')
```

`DEXICON_BOOTSTRAP_TOKEN` in `.env` is set to a value that is not a Dexicon key. The value must have
the form `dex_<id>_<secret>`. A value that starts with `dex_` but has no second underscore fails
with `Expected the form dex_<id>_<secret>.` Blank the setting, or use a key issued under **Access**,
and then run `docker compose up -d`.

---

## Getting more detail

```bash
docker compose logs -f dexicon
DEXICON_LOG_LEVEL=Debug docker compose up -d dexicon
```

To keep the log level, set `DEXICON_LOG_LEVEL` in `.env`. Log times are in UTC and end in `Z`, as
times in the API do.

If this page does not cover your problem, open an issue that includes the log lines around the
failure and says what you expected instead. Report a security problem through the process in
[SECURITY.md](../SECURITY.md), not through the issue tracker.
