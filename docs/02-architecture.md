# Architecture

## Topology

The deployment has three containers: `dexicon`, `qdrant` and `ollama`. `dexicon` is the only one
this project builds.

```
                      ┌──────────────────────────────────────────┐
  Browser ───────────>│ dexicon  (ASP.NET Core, .NET 11)         │
  MCP clients ───────>│                                          │
                      │  /            SPA (static, wwwroot)      │
                      │  /api/*       REST + SSE                 │
                      │  /mcp         MCP streamable HTTP        │
                      │  /healthz     health; /healthz/live and  │
                      │               /healthz/ready for probes  │
                      │                                          │
                      │  ┌────────────────────────────────────┐  │
                      │  │ WorkScheduler + WorkerPool         │  │
                      │  └────────────────────────────────────┘  │
                      │  ┌────────────────────────────────────┐  │
                      │  │ catalog.db (SQLite, volume)        │  │
                      │  └────────────────────────────────────┘  │
                      └──────┬──────────────────────┬────────────┘
                             │ gRPC 6334            │ HTTP 11434
                             │ (unpublished)        │ (unpublished)
                      ┌──────v──────┐        ┌──────v──────┐
                      │   qdrant    │        │   ollama    │
                      │ (vectors)   │        │ (embeddings)│
                      └─────────────┘        └─────────────┘

  mounts:       ${WORKSPACE_ROOT} ─> /workspaces  (bind mount, read-only)
                dexicon_data      ─> /data        (named volume: catalog.db, uploads)
```

The UI, the API, the MCP server and the indexer run in one container. A separate indexer container
was rejected. It is worthwhile when the indexer runs inside a per-customer container with a different
security boundary, and Dexicon, a single-operator tool on one machine, has no such boundary. It would
add a control API, a token, a network hop and another way to fail
([decision D-01](decisions.md#d-01-single-container)).

## Process layout inside the container

A corpus is a named collection of sources (folders, uploads or git history) that are indexed and
searched together. Its text is cut into short passages called chunks. A
[chunk set](04-ingestion.md#chunk-sets-a-corpus-can-be-cut-several-ways-at-once) is one way of
cutting and embedding a corpus, and a corpus can carry several.

| Component | Kind | Responsibility |
|---|---|---|
| `Api` | ASP.NET Core minimal API | It serves the REST endpoints for the SPA and for integrations ([The integration API](13-integration.md)), and it reports progress over server-sent events (SSE). |
| `Mcp` | `ModelContextProtocol.AspNetCore`, stateless | It provides the tools that agents call ([MCP surface](06-mcp-surface.md)). |
| `WorkScheduler` | in-process queue, one dispatch rule | It holds pending work. A slot is a place for one running job, and each job type has its own number of slots. A job gets a slot when its type has one free and its corpus is idle. |
| `WorkerPool` | `BackgroundService`, one worker per slot | It runs sweeps, index passes and rebuilds, and it emits progress events. A sweep records which files a corpus holds without indexing them. |
| `ScheduledRefreshService` | `BackgroundService` | It queues a refresh of each idle corpus every `DEXICON__INDEXING__REFRESHMINUTES`. The default is 0, which turns the service off. |
| `SearchLogWriter` | `BackgroundService` | It writes the searches that `SearchLog` queued, in batches. Once a day it deletes rows older than `DEXICON__SEARCHLOG__RETENTIONDAYS`, unless that setting is 0 or less ([D-52](decisions.md#d-52-every-search-that-ran-is-recorded-and-an-administrator-can-read-the-record)). |
| `JobHistory` | `BackgroundService` | At start and then once a day, it deletes the jobs that succeeded, indexed nothing and are more than seven days old. It keeps the newest job of each corpus ([Job history](03-data-model.md#job-history)). |
| `PathPrefixBackfillService` | `BackgroundService` | It runs once at start and sets the `path_prefixes` payload (a field stored beside a chunk's vectors) on chunks written before that field existed. After a failure it tries again a minute later, with ten attempts in all ([Data model](03-data-model.md)). |
| `SparseWeightingBackfillService` | `BackgroundService` | It runs once at start. It applies term-frequency saturation to the sparse vectors of older chunks and marks them with the `sparse_weighting` payload field. It retries as `PathPrefixBackfillService` does ([sparse encoding](04-ingestion.md#sparse-encoding)). |
| `ModelCanaryService` | `BackgroundService` | One minute after start, and then every six hours, it embeds a fixed sentence with each chunk set's model and compares the result with the stored vector. It records the document template of a set that has none. The check is advisory, and `/healthz` reports its result ([D-46](decisions.md#d-46-a-chunk-set-records-what-its-model-answers-to-a-fixed-sentence), [D-47](decisions.md#d-47-a-chunk-set-records-the-document-template-it-was-embedded-with)). |
| `Catalog` | EF Core + SQLite | It stores corpora, sources, files, jobs, keys and the corpora that each key reaches. |
| `VectorStore` | `Qdrant.Client` (gRPC) | It manages the Qdrant collections and performs upserts and queries. |
| `Embedder` | `IEmbeddingService` over `IEmbeddingGenerator` (Ollama, OpenAI, Azure OpenAI) | It produces dense vectors. It batches requests and retries failed ones after a randomised delay. |
| `SparseEncoder` | in-process | It produces the sparse vectors used for keyword matching: raw term counts for a query, and saturated term frequencies (k1 1.2) for a chunk. Qdrant applies IDF weighting ([Search](05-search.md), [sparse encoding](04-ingestion.md#sparse-encoding)). |
| `Extractors` | per-format loaders | Each loader turns the bytes or the path of a file into text and metadata ([Ingestion](04-ingestion.md)). |
| `Chunkers` | code-aware, document-aware | They cut text into chunks and record the lines or pages that each chunk came from. |

All of these run in one process, apart from the reading of PDF, DOCX, PPTX, EPUB and HTML files, which the server does
in a child process for each file ([D-63](decisions.md#d-63-documents-are-read-in-a-child-process)). `VectorStore`, `Embedder` and the extractors are used through
interfaces (`IVectorStore`, `IEmbeddingService`, `ITextExtractor`), and the other components are
concrete classes. The boundaries in the table are intended to let the indexer move into its own
container later.

## Stack

| Layer | Choice | Version at time of writing |
|---|---|---|
| Runtime | .NET | 11 STS, a standard-term support release. `global.json` pins the 11.0 SDK. It is supported until 2028-11-14, the same date as .NET 10 LTS ([D-58](decisions.md#d-58-the-runtime-moves-from-net-10-lts-to-net-11-sts)). |
| Web | ASP.NET Core minimal APIs | 11 |
| MCP | `ModelContextProtocol.AspNetCore` | 2.5.0 |
| Vectors | `Qdrant.Client` (gRPC) | 1.21.0 |
| Catalog | EF Core + `Microsoft.Data.Sqlite` | 11 |
| Embeddings | Ollama over HTTP is the default. OpenAI and Azure OpenAI can be configured as providers. All are used through the `Microsoft.Extensions.AI` abstractions. | — |
| SPA | React 19 + Vite + Tailwind v4 | — |
| Logging | Serilog → console, structured | — |

[Ingestion](04-ingestion.md#extraction) lists the third-party extraction libraries and their
licences. All the licences are permissive.

## Request flows

### Search

The diagram follows a search made over MCP.

```
MCP client ──POST /mcp {tools/call search_index}──▶ Mcp
    │  header: Authorization: Bearer <key>
    ▼
AuthN: token → principal            (SQLite lookup by key id, PBKDF2 verify, cached 60 s)
    ▼
Scope resolution: principal + the corpora its key reaches + requested corpora
    → concrete list of visible corpus ids           (SQLite)
    → an empty list is an error, never "all"
    ▼
Embed query (set's provider) ─┐
Encode query sparse          ─┤─▶ Qdrant Query API: prefetch[dense, sparse] + DBSF fusion
                              ─┘   filter: corpus_id ANY [resolved ids]
    ▼
Hydrate: chunk payload → file path, line span, snippet, score
    ▼
Response
```

In the diagram, the principal is the server's record of the authenticated caller. DBSF
(distribution-based score fusion) normalises the scores of the dense and sparse result lists and
then combines them.

An uncached hybrid search over one Qdrant collection makes two external calls, one to the embedding
provider and one to Qdrant. A Qdrant collection holds one vector space. A scope that spans several
embedding models therefore embeds the query once for each model, runs one Qdrant query for each
collection, and merges the hits by score. A query embedding is cached for five minutes by provider,
model, the model's query template and the text. The sparse encoding runs in-process. The target is a
p95 latency under 400 ms over one collection, with `embeddinggemma` already loaded.

### Indexing (the slow path)

The diagram shows what happens after a reindex is requested.

```
UI / API ──POST /api/corpora/{nameOrId}/reindex──▶ enqueue job ──▶ 202 + job summary
                                                  │
                           the scheduler takes it │ (a slot for its type, and its corpus free)
                                                  ▼
  ┌─ discover ──▶ walk /workspaces/<mount> honouring .gitignore + .dexiconignore
  │               or enumerate uploaded blobs
  ├─ triage ────▶ skip binaries, oversize, unchanged (size + mtime)
  ├─ extract ───▶ per-format loader → text + metadata; skip unchanged fingerprint
  ├─ chunk ─────▶ language/format-aware, with line or page provenance
  ├─ embed ─────▶ the set's provider, batched, jittered retry, concurrency bounded per provider
  ├─ upsert ────▶ Qdrant, batched; delete-then-insert per changed file
  └─ reconcile ─▶ drop chunks for files that vanished; write file hashes
                                                  │
                     progress events ─────────────┴──▶ SSE /api/events ──▶ UI
```

For a file in a workspace folder, the check for unchanged content has two steps. First, the pass
compares the file's size, modified time and indexing settings with the recorded values. If they match,
it skips the file without extracting it (the walk reads only the first 8 KB of a non-document file).
No values are recorded after a failure that may not recur, so such a file is tried again. Otherwise
the pass extracts the text, and it re-embeds the file only if the fingerprint has changed. The
fingerprint covers the text, the chunking settings, the embedding provider and model, the model's
templates, and the extractor and chunker versions. For an uploaded document or a commit, the pass
compares only the fingerprint. A full pass, such as a rebuild or a reindex with `full=true`, skips
nothing as unchanged.

The `index_refresh` MCP tool does not call the route in the diagram. It enqueues the same job
directly and replies with a sentence naming the job and its state
([MCP surface](06-mcp-surface.md#index_refresh)).

Job state, per-file outcomes and failures are stored in SQLite, so the UI can show what happened
after a job has finished as well as while it runs.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Ollama unreachable | A file whose embedding still fails after two retries (about 0.5 s and 1 s plus jitter) is skipped and recorded as `failed`. The job ends `degraded` with the reason, and the next scan retries those files. Search falls back to keyword-only and flags `degraded: true` in the response. |
| One file fails to embed | The file is skipped and recorded in `file_chunk_states` with `status: Failed` and the error in `status_detail`, and the scan continues. Its hash is not written, so the next scan retries it. |
| Qdrant unreachable | A search returns a generic problem response with a trace id (500), and the cause is in the log. An index job that cannot reach Qdrant is recorded as `failed`. |
| Query embedding dimensions ≠ the chunk set's pinned dimensions | A hybrid or semantic search on that corpus is refused (409) with a message that names both values and says to rebuild the corpus. The search never runs with mismatched dimensions. |
| PDF with no text layer | The file is recorded with `status: Empty` and `status_detail: "no text layer (probably a scanned PDF), and OCR is not supported"`. The UI shows it as ingested but empty, so it does not go missing from the list. |
| Workspace mount missing | The corpus is marked `unavailable`. The index is kept and can still be searched, and the pass removes nothing that the unreachable source had indexed. A search over the corpus carries a note saying that its source could not be read on the last indexing pass, with the time of the last completed pass (or "never"). A corpus left `degraded` by files that failed to embed gets a note saying that they are missing. |
| A folder under a source cannot be read | The corpus is marked `unavailable` and the job names the folder. What was indexed under it is kept, and the source's other folders are indexed ([04](04-ingestion.md#folders-and-files-that-cannot-be-read)). |
| A chunk set's model or document template has changed since it was built | `/healthz` lists the set as `changedModels` or `changedFramings`, and the health panel shows a notice. The check runs every six hours and before a pass embeds into the set. It is advisory: it never fails or stops a pass, and if a provider does not answer, the earlier state is kept. |
| A payload index cannot be created | A warning names the field. The collection is used without the index, so a filter on the field scans and returns the same results more slowly. Index creation is retried on the next use of the collection, at least a minute later. |
| Data disk full | Catalogue writes are refused. A job makes five attempts at the save that records its outcome, then logs that it gave up. A job that could not save reads `running` until the next start. When the job's lease (its claim on the corpus) lapses, the corpus no longer shows as `indexing`, and the scheduled refresh runs again without a restart. See [When the catalogue cannot be written](04-ingestion.md#when-the-catalogue-cannot-be-written). |

## What is deliberately absent

- There is no message broker. One in-process queue (`WorkScheduler`) feeds a pool of workers, one for
  each concurrency slot, in the same process.
- There is no Redis, because there is only one instance.
- There is no relational database server. SQLite in WAL (write-ahead logging) mode on a volume
  holds the catalogue.
- There is no `FileSystemWatcher`. Watch events go missing across Docker bind mounts without reporting
  anything, so a refresh polls instead ([D-09](decisions.md#d-09-polling-with-content-hashes)). The
  interval is configurable, and a manual reindex is always available.
