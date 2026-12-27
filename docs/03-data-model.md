# Data model

Two stores, with a strict division:

- **SQLite (`/data/catalog.db`)**: the control plane. Who exists, what is indexed, what is
  visible to whom, what the indexer did. Everything that needs to be listed, filtered,
  joined, or audited.
- **Qdrant**: the retrieval plane. Chunks and their vectors. Everything that needs to be
  searched by similarity.

Nothing is authoritative in both. Where a fact appears in both (file hash, chunk count) the
catalogue is authoritative and Qdrant is a derived view that can be rebuilt from scratch.

## Core concepts

| Concept | Definition |
|---|---|
| **Key** | An agent's credential. Carries one or more of `search`, `ingest`, `configure` or `configure-with-approval`, `propose` and `destroy`, never `admin`, and maps to the corpora it may reach. |
| **Proposal** | A removal an agent asked for and a person has yet to decide, or the record of how it was decided. Holds no foreign keys, so it outlives what it names. |
| **Search log row** | One search that ran: who asked, by which surface, what, and how it went. Holds the first 500 characters of the query and of each filter unless `DEXICON__SEARCHLOG__STOREQUERYTEXT` is false. Removed after `DEXICON__SEARCHLOG__RETENTIONDAYS` days, 30 by default; 0 or less keeps every row ([D-52](decisions.md#d-52-every-search-that-ran-is-recorded-and-an-administrator-can-read-the-record), [10](10-security-secrets.md#what-the-search-log-holds)). No foreign keys. |
| **Corpus** | A named, searchable body of content. The unit of reindexing and of search scope. It has no owner: which keys reach it is a property of those keys. |
| **Chunk set** | One way of cutting and embedding a corpus: a model, a vector space, a chunking strategy. A corpus carries one or more, over the same documents. Addressed as `corpus:set`. |
| **Source** | Where a corpus gets its content: a `workspace` mount path, a `githistory` repository under a mount (its commits), or `upload` (files pushed through the UI/API). A corpus has one or more. |
| **Blob** | An uploaded document's bytes, content-addressed by SHA-256. Carries no name. |
| **File** | One *attachment* within a source: a path, plus (for uploads) the blob it points at. Several corpora may attach the same blob. |
| **Chunk** | One embedded span of a file, produced by one chunk set. The unit stored in Qdrant and returned by search. |

**The split that matters.** Bytes, extracted text and chunking are three separate
things:

```
  blobs              the bytes            content-addressed, stored once
  blob_texts         the extracted text   cached per blob, redone only when the extractor changes
  file_texts         the extracted text   the same, for files on a mount
  files              an attachment        one per (corpus, document)
  chunk_sets         the chunk settings   what actually varies
  file_chunk_states  a file, per set      indexed here, pending there
```

One document can therefore live in several corpora AND be cut several ways within one of
them, with the expensive part, storage and extraction, performed once. See
[04](04-ingestion.md#chunk-sets-a-corpus-can-be-cut-several-ways-at-once).

A corpus is the right grain for visibility because it is the thing a human names
("the API repo", "the RFC library") and the thing an agent scopes a query to. It is the
wrong grain for chunk settings, which is why those moved: the model in particular could
never be changed while it lived on the corpus, because a different model is a different
collection ([D-21](decisions.md#d-21-chunk-sets-not-corpus-level-chunking)).

Indexing state is per `(file, chunk set)`, not per file. A hash, a chunk count and a
status describe a file *as cut by a particular set*: the same document may be freshly
indexed in one set and still pending in another.

## SQLite schema

The listing is logical. It follows the EF Core model (`CatalogDbContext` and
`CatalogDbContextModelSnapshot`); the physical database differs in these ways:

- Table names are as shown. Column names are the PascalCase property names, so
  `created_utc` is `CreatedUtc` and `chunk_set_id` is `ChunkSetId`.
- An enum column holds the member name in its original case (`Ready`, `Indexed`,
  `GitHistory`, `Refresh`), so a query for `status = 'indexed'` matches nothing. The values
  in the comments below are the stored ones. Columns that are free strings (`boundary_mode`,
  `phase`, `scopes`) keep the lowercase values shown.
- Dates are `TEXT`, booleans are `INTEGER`.
- In a catalogue created by the migrations, only three columns carry a `DEFAULT` clause:
  `blob_texts.extractor_version` (0), `chunk_sets.embedding_provider` (`'ollama'`) and
  `tokens.all_corpora` (0). The other defaults of the entity classes are applied by the
  application and are not written in the listing.
- Index names are `IX_<table>_<Columns>` (`IX_token_corpora_CorpusId`), primary keys are
  `PK_<table>` and foreign keys `FK_<table>_<referenced table>_<Column>`. A `UNIQUE`
  clause on a table is a unique index.

The listing was compared with the `sqlite_master` of a catalogue created by the shipped
migrations (through `KeyReachIsExplicit`) for table, column, nullability, type,
foreign-key action and index. The six `chunk_sets` columns added after it
(`ChunkSetsRecordAModelCanary`, `ChunkSetsRecordTheirFraming`, `ChunkSetsCanEmbedTitles` and `ChunkSetsRecordCoveredSources`, all nullable, no `DEFAULT`), the
`jobs` index on state (`JobsHaveAStateIndex`) and the `search_log` table (`SearchesAreRecorded` and `SearchLogRecordsFilters`) were taken from those migrations and the model snapshot.

```sql
-- Identity ------------------------------------------------------------------
-- One row. The only route to the admin scope, so nothing that can delete a corpus
-- ever lives in an agent's configuration file. See 07-auth.md.
CREATE TABLE admin_credential (
  id             TEXT PRIMARY KEY,          -- always 'admin'
  password_hash  BLOB NOT NULL,             -- see 10-security-secrets.md
  password_salt  BLOB NOT NULL,
  updated_utc    TEXT NOT NULL
);

CREATE TABLE tokens (
  id            TEXT PRIMARY KEY,           -- public id, shown in UI
  name          TEXT NOT NULL,
  token_hash    BLOB NOT NULL,              -- see 10-security-secrets.md
  token_salt    BLOB NOT NULL,
  scopes        TEXT NOT NULL,              -- csv: search, ingest, configure or configure-with-approval, propose, destroy. Never admin.
  created_utc   TEXT NOT NULL,
  last_used_utc TEXT,
  expires_utc   TEXT,
  revoked_utc   TEXT,
  all_corpora   INTEGER NOT NULL DEFAULT 0  -- 1: reaches every corpus, including ones made later
);

-- What a key reaches when all_corpora is 0: the corpora named here, and no corpus
-- when there are no rows. Removing a corpus deletes its rows, which leaves a key
-- restricted to that corpus reaching nothing; it does not lift the restriction.
-- Read per request rather than cached on the principal, so an edit in the UI reaches
-- the agent on its next call.
CREATE TABLE token_corpora (
  token_id   TEXT NOT NULL REFERENCES tokens(id) ON DELETE CASCADE,
  corpus_id  TEXT NOT NULL REFERENCES corpora(id) ON DELETE CASCADE,
  PRIMARY KEY (token_id, corpus_id)
);
CREATE INDEX ix_token_corpora_corpus ON token_corpora(corpus_id);

-- Content -------------------------------------------------------------------
CREATE TABLE corpora (
  id                   TEXT PRIMARY KEY,    -- ULID
  name                 TEXT NOT NULL,
  description          TEXT,
  state                TEXT NOT NULL,       -- Ready | Degraded | Unavailable: the last pass's outcome.
                                            -- `Indexing` is reported, never stored (D-37)
  created_utc          TEXT NOT NULL,
  last_indexed_utc     TEXT,
  -- The lease (CorpusLeases): who is working this corpus and until when. Renewed while
  -- the holder runs; a holder that stops renewing becomes reclaimable.
  held_by              TEXT,
  held_until_utc       TEXT,
  -- Filters every source of the corpus inherits unless it sets its own (see sources).
  default_include_globs TEXT,               -- json array
  default_exclude_globs TEXT,               -- json array
  default_use_gitignore INTEGER,
  default_max_file_bytes INTEGER,
  -- Globally unique, because the name is what an agent passes to search_index and it
  -- has to resolve to one corpus.
  UNIQUE (name)
);

-- One way of cutting and embedding this corpus. Several may exist over the same
-- documents: a coarse set and a fine one, or the live set and its replacement on a new
-- model while that replacement backfills.
CREATE TABLE chunk_sets (
  id                      TEXT PRIMARY KEY,    -- ULID
  corpus_id               TEXT NOT NULL REFERENCES corpora(id) ON DELETE CASCADE,
  name                    TEXT NOT NULL,       -- addressed as corpus:name; no colon, not . or ..
  description             TEXT,
  -- Which configured backend embeds the set: the name of a configured provider, such as ollama
  -- or openai. The model within it, for Azure OpenAI the deployment, is embedding_model below.
  -- Resolved against configuration at use; credentials never reach the catalogue.
  embedding_provider      TEXT NOT NULL DEFAULT 'ollama',
  -- The vector space. Pinned per set: changing a set's model in place would strand its
  -- vectors in a collection nothing addresses. Changing model means a NEW set.
  embedding_model         TEXT NOT NULL,
  embedding_dimensions    INTEGER NOT NULL,
  collection_name         TEXT NOT NULL,       -- derived; see below
  chunk_size              INTEGER NOT NULL,
  chunk_overlap           INTEGER NOT NULL,
  boundary_mode           TEXT NOT NULL,       -- none | blank-line | language-aware | custom
  custom_boundary_pattern TEXT,                -- required when boundary_mode = custom
  unit_aware              INTEGER NOT NULL,    -- page/chapter/slide forces a split
  sentence_aware          INTEGER NOT NULL,    -- cut at a sentence, not a word
  heading_context         INTEGER NOT NULL,    -- embed under the heading trail
  title_context           INTEGER,             -- embed under the file's title; NULL = made before the option, off
  -- Exactly one per corpus. It is what an unqualified corpus name resolves to, and
  -- promotion (flipping this flag) is the only moment search changes.
  is_default              INTEGER NOT NULL,
  state                   TEXT NOT NULL,       -- Ready | Degraded | Unavailable, as for corpora
  created_utc             TEXT NOT NULL,
  last_indexed_utc        TEXT,
  -- When the latest pass that reached the end of every source for the set started, with or without failed
  -- files. NULL until one has. A version without the column does not write it. Read by promote.
  sources_covered_utc     TEXT,
  -- What embedding_model answered to a fixed sentence (ModelCanary.Text) when the set was last known to hold
  -- only that model's vectors, as little-endian float32. NULL until the first check records it, which
  -- precedes the set's first write; a full or rebuild pass replaces it. A name does not identify weights.
  canary_vector           BLOB,
  -- Cosine similarity between canary_vector and the model's answer at the last check. Below 0.999 the set is
  -- reported in /healthz as changed. Computed against the constant at read time, so no flag is stored.
  canary_similarity       REAL,
  canary_checked_utc      TEXT,
  -- The document template the model's profile gave when the set's vectors were last all embedded with one
  -- framing (ModelFraming). NULL until the first check records it, which precedes the set's first write; a full
  -- or rebuild pass replaces it under the condition that replaces canary_vector. /healthz compares it with the
  -- template the profile gives at read time, so no flag is stored. {title} is written as none, so title_context
  -- does not show here. The query template is not kept: it changes
  -- what a search sends and leaves the stored vectors as they are.
  framing_recorded        TEXT,
  UNIQUE (corpus_id, name)
);
CREATE INDEX ix_chunk_sets_default ON chunk_sets(corpus_id, is_default);

CREATE TABLE sources (
  id                TEXT PRIMARY KEY,
  corpus_id         TEXT NOT NULL REFERENCES corpora(id) ON DELETE CASCADE,
  kind              TEXT NOT NULL,          -- Workspace | Upload | GitHistory | Selection
  root_path         TEXT,                   -- workspace, githistory: path under /workspaces; selection: empty
  -- The four filters are NULL to inherit: 04 lists the three layers they resolve through.
  include_globs     TEXT,                   -- json array
  exclude_globs     TEXT,                   -- json array
  use_gitignore     INTEGER,
  max_file_bytes    INTEGER,
  git_options       TEXT,                   -- githistory: json, the settings in 04
  newest_commit_sha TEXT,                   -- githistory: what the last pass found
  newest_commit_utc TEXT,                   --   and its author date
  git_tracking      TEXT,                   -- githistory: json, how current the followed ref was
  created_utc       TEXT NOT NULL
);
CREATE INDEX ix_sources_corpus ON sources(corpus_id);

-- The settings of a Selection source: a curated corpus, which takes its documents from other corpora (D-61).
CREATE TABLE selections (
  source_id        TEXT PRIMARY KEY REFERENCES sources(id) ON DELETE CASCADE,
  criteria         TEXT NOT NULL,           -- the topic, in words
  rules            TEXT NOT NULL,           -- json array, in order
  rules_version    INTEGER NOT NULL,        -- raised when the rules or the inputs change
  criteria_version INTEGER NOT NULL
);

CREATE TABLE selection_inputs (
  source_id TEXT NOT NULL REFERENCES selections(source_id) ON DELETE CASCADE,
  corpus_id TEXT NOT NULL REFERENCES corpora(id) ON DELETE RESTRICT,
  PRIMARY KEY (source_id, corpus_id)
);

-- What was decided about each document. Rows are added and never changed. Keyed by path and not by a files row,
-- because the index removes the row of a document that is left out.
CREATE TABLE selection_decisions (
  sequence         INTEGER PRIMARY KEY AUTOINCREMENT,  -- the order decisions were made in
  source_id        TEXT NOT NULL REFERENCES selections(source_id) ON DELETE CASCADE,
  path             TEXT NOT NULL,           -- in the workspace
  sha256           TEXT,                    -- of the file's bytes, NULL if no input has read it
  verdict          TEXT,                    -- Review | Include | Exclude | NeedsPerson; NULL withdraws the last
  method           TEXT NOT NULL,           -- rule | person
  actor_id         TEXT,
  actor_name       TEXT,
  rules_version    INTEGER NOT NULL,
  criteria_version INTEGER NOT NULL,
  evaluated_for    TEXT,                    -- a rule's verdict: hash of the content, rules version and inputs it was for
  rule             INTEGER,                 -- a rule's verdict: which rule matched, counted from 1; NULL if none did
  reason           TEXT,
  decided_utc      TEXT NOT NULL
);
CREATE INDEX ix_selection_decisions ON selection_decisions(source_id, path, sequence);

-- How close each document of the inputs is to the topic (criteria). Orders the documents for a reviewer.
CREATE TABLE selection_closeness (
  source_id        TEXT NOT NULL REFERENCES selections(source_id) ON DELETE CASCADE,
  path             TEXT NOT NULL,
  made_from        TEXT NOT NULL,           -- hash of the content, model and templates the vector was made from
  vector           BLOB NOT NULL,           -- of the title and the start of the text, little-endian float32
  score            REAL NOT NULL,           -- cosine similarity to the topic; 0 while there is none
  criteria_version INTEGER NOT NULL,        -- the topic the score is for
  PRIMARY KEY (source_id, path)
);

-- The ATTACHMENT. What the file is, shared by every chunk set that reads it. What each
-- set MADE of it lives in file_chunk_states below.
CREATE TABLE files (
  id              TEXT PRIMARY KEY,
  source_id       TEXT NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
  relative_path   TEXT NOT NULL,            -- forward slashes, always
  -- Upload-sourced files only: the blob this is an attachment OF. Several corpora
  -- can point at one blob and chunk it differently, which is the point of the split.
  blob_sha256     TEXT REFERENCES blobs(sha256) ON DELETE RESTRICT,
  size_bytes      INTEGER NOT NULL,
  media_type      TEXT,
  language        TEXT,
  extracted_chars INTEGER NOT NULL,
  UNIQUE (source_id, relative_path)
);
CREATE INDEX ix_files_blob ON files(blob_sha256);

-- One file as ONE chunk set sees it. This is where indexing state lives, because a hash,
-- a chunk count and a status are properties of a file *as cut by a particular set*, not
-- of the attachment. The same document can be freshly indexed in one set and pending in
-- another, and while a replacement set backfills that is the normal state of affairs.
CREATE TABLE file_chunk_states (
  file_id       TEXT NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  chunk_set_id  TEXT NOT NULL REFERENCES chunk_sets(id) ON DELETE CASCADE,
  -- NOT a bare content hash: a CHUNKING FINGERPRINT over the content AND everything that
  -- decides what ends up in Qdrant. With a content hash alone, changing a chunk size left
  -- every file looking unchanged, so a refresh re-chunked nothing and the new setting
  -- silently did not apply. See 04-ingestion.md.
  content_hash  TEXT,                       -- NULL until successfully indexed
  -- SHA-256 of the file's BYTES as THIS set last read them: the key into file_texts,
  -- and so the only way to reach a workspace document whole. Per set rather than on
  -- the attachment, because a job can target one set while the others keep serving,
  -- and a file-wide hash would point a reader for a still-old set at the new document.
  source_sha256 TEXT,                       -- NULL for uploads; files.blob_sha256 serves
  -- Hash of the file's size, modified time and the chunking settings, written when a pass
  -- reaches an outcome that reading the same bytes again would repeat. A walk that finds
  -- the same key does not open the file. NULL for uploads and commits, and cleared by every
  -- pass that touches the row. See 04-ingestion.md and D-38.
  settled_for   TEXT,
  chunk_count   INTEGER NOT NULL,
  status        TEXT NOT NULL,              -- Pending | Indexed | Skipped | Failed | Empty
  status_detail TEXT,                       -- why, in words, for skipped/failed/empty
  indexed_utc   TEXT,
  PRIMARY KEY (file_id, chunk_set_id)
);
-- The indexer's read of what a set still has to do.
CREATE INDEX ix_file_chunk_states_status ON file_chunk_states(chunk_set_id, status);

-- Blob store for uploads. Content lives at /data/blobs/<sha256[0:2]>/<sha256>.
-- Carries no name: the same PDF can be attached to different corpora under
-- different names, so the name belongs to the attachment, not the bytes.
-- A blob is kept while a file row references it: the detach, replacement or removal
-- that drops the last reference deletes the blob, its text and its bytes (D-43).
-- Startup deletes any blob that no file references, such as the one an upload
-- left when its attachment failed, and then any file under the blob root that
-- no blob row names (D-43).
CREATE TABLE blobs (
  sha256             TEXT PRIMARY KEY,
  size_bytes         INTEGER NOT NULL,
  media_type         TEXT,
  original_file_name TEXT,               -- display only
  created_utc        TEXT NOT NULL
);

-- Extracted text, cached against the bytes. THE table that makes re-chunking cheap
-- and lets one document be chunked differently per corpus.
--
-- Extraction is deterministic in the bytes and expensive (1.5 s of layout analysis
-- for a 437-page PDF); chunking is cheap and corpus-specific. Splitting them means
-- changing a chunk size, or attaching a document to a second corpus, never re-opens
-- the file.
CREATE TABLE blob_texts (
  sha256            TEXT PRIMARY KEY REFERENCES blobs(sha256) ON DELETE CASCADE,
  text              TEXT NOT NULL,
  units_json        TEXT,                -- page/slide/chapter offsets, for provenance
  title             TEXT,                -- from the document's own metadata
  extracted_chars   INTEGER NOT NULL,
  extractor         TEXT NOT NULL,
  extractor_version INTEGER NOT NULL DEFAULT 0,   -- so an extractor fix invalidates the cache
  extracted_utc     TEXT NOT NULL,
  empty_reason      TEXT                 -- readable but yielded nothing: a scanned PDF
);

-- The same, for files that live on a mount rather than in the blob store.
--
-- Keyed on a hash of the FILE'S BYTES, not of the text extracted from them: the key has
-- to be computable without doing the work it exists to avoid. And on the extractor with
-- it, because which extractor runs is decided by extension, so the same bytes under two
-- extensions are two different parses; DOCX, PPTX and EPUB are all zip containers that a
-- rename moves between. No foreign key, because there is no row for a file on disk to
-- point at, and two corpora indexing the same file share one row.
--
-- This is also the only place a workspace document exists whole. Chunks carry their own
-- text and nothing else did, so without this the content survives only as pieces.
CREATE TABLE file_texts (
  sha256            TEXT NOT NULL,       -- SHA-256 of the file's bytes
  extractor         TEXT NOT NULL,
  text              TEXT NOT NULL,
  units_json        TEXT,
  title             TEXT,
  extracted_chars   INTEGER NOT NULL,
  extractor_version INTEGER NOT NULL,
  extracted_utc     TEXT NOT NULL,
  empty_reason      TEXT,
  PRIMARY KEY (sha256, extractor)
);

-- Embedding models ----------------------------------------------------------
-- Saved task framing for one embedding model. A choice: it wins over the built-in
-- suggestion (04). The model is stored in lower case and without a `:latest` tag, as it
-- is in model_measurements, and a lookup reduces the name it is given the same way.
CREATE TABLE model_profiles (
  provider          TEXT NOT NULL,
  model             TEXT NOT NULL,
  document_template TEXT NOT NULL,          -- contains {text}, and may contain {title}
  query_template    TEXT NOT NULL,          -- contains {text}
  notes             TEXT,
  created_utc       TEXT NOT NULL,
  updated_utc       TEXT NOT NULL,          -- when a template last changed; a save of the same templates leaves it
  PRIMARY KEY (provider, model)
);

-- What a probe measured about a model: a fact, kept apart from the profile above.
-- NULL is not 0, and it does not always mean the probe is incomplete: max_input_chars is NULL
-- when the probe found no limit below its ceiling of 262,144 characters, and chars_per_token
-- and context_tokens are NULL when the provider supplies no token counts.
CREATE TABLE model_measurements (
  provider                 TEXT NOT NULL,
  model                    TEXT NOT NULL,
  dimensions               INTEGER NOT NULL,
  max_input_chars          INTEGER,
  truncates_silently       INTEGER NOT NULL,
  recommended_chunk_chars  INTEGER NOT NULL,
  recommended_chunk_tokens INTEGER NOT NULL,
  chars_per_token          REAL,
  context_tokens           INTEGER,
  measured_utc             TEXT NOT NULL,
  PRIMARY KEY (provider, model)
);

-- Operations ----------------------------------------------------------------
CREATE TABLE jobs (
  id             TEXT PRIMARY KEY,
  corpus_id      TEXT NOT NULL REFERENCES corpora(id) ON DELETE CASCADE,
  -- The one set the job targets; NULL is every set of the corpus. Dropping a set after
  -- promoting its replacement sets the column to NULL and keeps the record of the job
  -- that built it.
  chunk_set_id   TEXT REFERENCES chunk_sets(id) ON DELETE SET NULL,
  kind           TEXT NOT NULL,             -- Full | Refresh | Rebuild
  state          TEXT NOT NULL,             -- Queued | Running | Succeeded | Failed | Degraded | Cancelled
  phase          TEXT,                      -- discover | compare | extract | embed | upsert | reconcile
  files_total    INTEGER NOT NULL,
  files_done     INTEGER NOT NULL,
  files_skipped  INTEGER NOT NULL,
  files_failed   INTEGER NOT NULL,
  chunks_written INTEGER NOT NULL,
  error          TEXT,
  queued_utc     TEXT NOT NULL,             -- never NULL, unlike started_utc
  started_utc    TEXT,
  finished_utc   TEXT
);
CREATE INDEX ix_jobs_corpus ON jobs(corpus_id, started_utc);
CREATE INDEX ix_jobs_chunk_set ON jobs(chunk_set_id);
CREATE INDEX ix_jobs_state ON jobs(state, corpus_id);   -- the live jobs, read by every search

-- Removals an agent has asked for, and how each was decided (D-39). NO FOREIGN KEYS: it is
-- a record of what was asked, and it outlives the key, the corpus and the thing it names,
-- which is why the names are copied in. The target is held by id.
CREATE TABLE proposals (
  id            TEXT PRIMARY KEY,
  created_utc   TEXT NOT NULL,              -- the waiting list is read oldest first
  token_id      TEXT NOT NULL,              -- the key that asked: caps its waiting count, and
  token_name    TEXT NOT NULL,              --   shown to the person deciding, as it was named then
  corpus_id     TEXT NOT NULL,
  corpus_name   TEXT NOT NULL,
  kind          TEXT NOT NULL,              -- Source | ChunkSet | Document | Corpus
  target_id     TEXT NOT NULL,              -- the source, chunk set, file or corpus, by id
  target_label  TEXT NOT NULL,              -- what the target was called then
  reason        TEXT NOT NULL,              -- the agent's words, one line, at most 300 characters
  status        TEXT NOT NULL,              -- Pending | Approved | Rejected | Failed. A concurrency token
  decided_utc   TEXT,
  error         TEXT                        -- why a proposal failed: what was gone when it was approved
);
CREATE INDEX ix_proposals_status ON proposals(status, created_utc);
CREATE INDEX ix_proposals_token ON proposals(token_id, status);
CREATE INDEX ix_proposals_target ON proposals(kind, target_id, status);

-- Configuration changes agents have asked for (D-56). No foreign keys, as for proposals.
CREATE TABLE config_requests (
  id            TEXT PRIMARY KEY,
  created_utc   TEXT NOT NULL,
  token_id      TEXT NOT NULL,              -- the key that asked, which an approval runs as
  token_name    TEXT NOT NULL,
  kind          TEXT NOT NULL,              -- CreateCorpus | ChangeCorpus | AddSource | ChangeSource
  corpus_id     TEXT,                       -- null for a corpus still to be created
  corpus_name   TEXT NOT NULL,
  source_id     TEXT,                       -- set for ChangeSource
  arguments     TEXT NOT NULL,              -- the tool's arguments as JSON, at most 16,000 characters
  reason        TEXT NOT NULL,              -- one line, at most 300 characters
  status        TEXT NOT NULL,              -- Pending | Approved | Rejected | Failed. A concurrency token
  decided_utc   TEXT,
  error         TEXT
);
CREATE INDEX ix_config_requests_status ON config_requests(status, created_utc);
CREATE INDEX ix_config_requests_token ON config_requests(token_id, status);

-- One row for each search that ran (D-52). NO FOREIGN KEYS, as for proposals: the key and the
-- corpora are copied in by the names they had then. Written off the request path by SearchLogWriter and
-- deleted once a day after DEXICON__SEARCHLOG__RETENTIONDAYS days (0 or less keeps every row).
CREATE TABLE search_log (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,  -- arrival order; what a page of the list continues from
  at_utc      TEXT NOT NULL,
  token_id    TEXT NOT NULL,
  token_name  TEXT NOT NULL,                      -- "admin" for a search made from the UI
  surface     TEXT NOT NULL,                      -- Mcp | Api | Context | Other (a caller that did not say)
  corpora     TEXT NOT NULL,                      -- comma separated, `books` or `books:fine`; cut at 500 characters at a name, ending ,…
  mode        TEXT NOT NULL,                      -- the mode that ran: keyword when embeddings were unavailable
  query       TEXT,                               -- cut at 500 characters; NULL when STOREQUERYTEXT is off
  query_chars INTEGER NOT NULL,                   -- the whole query's length
  filters     TEXT,                               -- JSON: the limit and the filters; without their text when STOREQUERYTEXT is off;
                                                  -- NULL on rows from before 0.13.0
  hits        INTEGER NOT NULL,
  top_score   REAL,                               -- the first hit's score, in the units of `mode`; NULL with no hits
  took_ms     INTEGER NOT NULL,
  degraded    INTEGER NOT NULL,
  noted       INTEGER NOT NULL                    -- the result carried a note
);
CREATE INDEX ix_search_log_at ON search_log(at_utc);
CREATE INDEX ix_search_log_hits ON search_log(hits, id);
```

`chunk_count` on `file_chunk_states` is written by the indexer **and read back** by the corpus detail
screen and by `index_status`. Every column above has a named reader; a column nothing reads
is a feature that does not exist.

## Qdrant collections

### Naming

One collection **per provider, embedding model and dimensionality**, shared by every corpus:

```
dexicon__{provider_slug}__{model_slug}__{dimensions}

e.g.  dexicon__ollama__embeddinggemma__768
      dexicon__ollama__nomic-embed-text__768
      dexicon__ollama__qwen3-embedding-0-6b__1024
      dexicon__openai__text-embedding-3-small__1536
```

Each part is lowercased with `[^a-z0-9]` collapsed to `-`. Encoding provider, model and
dimensions in the name makes a mismatch structurally impossible: a chunk set pinned to a
model can only ever point at that model's collection.

**The provider is in the name** because two providers can serve a model of the same name,
and those are different vectors. Without it an OpenAI set and a local set would share a
collection, each writing vectors into the other's space.

**`:latest` is stripped first.** Ollama lists `embeddinggemma:latest` and a configuration
file says `embeddinggemma`; they are one model and one vector space, and slugging them raw
produced `embeddinggemma-latest__768` alongside `embeddinggemma__768`: two collections
holding vectors that belong together, neither aware of the other. Only `:latest` goes:
`:v1.5` and `:0.6b` are different weights producing different vectors.

A chunk set stores the collection name it was built with, so a change to this scheme leaves
existing sets where they are rather than moving them underneath a running system.

### Vectors

| Name | Kind | Config |
|---|---|---|
| `dense` | dense | size = model dimensions, distance = Cosine |
| `sparse` | sparse | `modifier: idf`: clients push saturated term frequencies for chunks and raw counts for queries, Qdrant applies IDF |

### Collection config: multitenancy

```json
{
  "vectors":        { "dense":  { "size": 768, "distance": "Cosine" } },
  "sparse_vectors": { "sparse": { "modifier": "idf" } },
  "hnsw_config":    { "m": 0, "payload_m": 16 }
}
```

`m: 0` disables the global HNSW graph; `payload_m: 16` builds a graph **per corpus**
instead. Combined with the payload index below, this is Qdrant's recommended many-tenant
layout. This has one significant consequence:

> **An unfiltered query against this collection has no index to use.** It degrades to brute
> force. Forgetting the scope filter is therefore both *blocked* (by the guard in
> [07](07-auth.md)) and *slow*. Two independent mechanisms, on purpose.

**Measured** in the M0 spike, 2026-09-16. 50,007 points across 20 corpora, Qdrant
1.16.3, collection reporting `m=0, payload_m=16` server-side, status `Green`, all vectors
indexed:

| Query | Mean over 25 runs |
|---|---|
| Filtered to one corpus | **1.5 ms** |
| No filter | **3.1 ms**, 2.0× slower |

Two caveats. The gap is a factor of two rather than a hard barrier: it is a deterrent and
a signal, not a safety mechanism. The application and repository guards in
[07](07-auth.md) are what prevent a leak. And it will
widen with corpus size: 50k points is small enough that a brute-force scan is still cheap.

Isolation itself was verified too: a query embedded from another
corpus's most distinctive content (`"doomsday launch code hunter2"`) returned **zero**
points from that corpus when filtered to a different one.

### Payload indexes

```json
{ "field_name": "corpus_id",    "field_schema": { "type": "keyword", "is_tenant": true } }
{ "field_name": "chunk_set_id", "field_schema": "keyword" }
{ "field_name": "source_id",    "field_schema": "keyword" }
{ "field_name": "file_path",    "field_schema": "keyword" }
{ "field_name": "path_prefixes", "field_schema": "keyword" }
{ "field_name": "language",     "field_schema": "keyword" }
{ "field_name": "kind",         "field_schema": "keyword" }
{ "field_name": "sparse_weighting", "field_schema": "keyword" }
{ "field_name": "symbols",      "field_schema": "keyword" }
{ "field_name": "section",      "field_schema": "keyword" }
```

The indexes are created when a collection is first used. Qdrant answers creating an index that is
already there with success, so a failure (Qdrant unreachable, a timeout, a refusal) is logged as a
warning that names the field. The collection is used without the missing index, and a filter on that
field scans instead, returning the same results more slowly. The next use of the collection after one
minute tries every index again, so a restart is not needed to create it.

`content` has no payload index. Keyword search runs on the `sparse` vector. A search with a
`phrase` adds a `match.phrase` condition on `content`, which Qdrant evaluates without an index by
tokenising the text of each chunk the query reaches ([05](05-search.md#exact-phrases)).

**`corpus_id` is the `is_tenant` field.** It is what every query filters on, so
co-locating storage by corpus matches the access pattern exactly. Qdrant's name for the
key is historical here: there are no tenants, and there is no `tenant_id` in the payload.
It used to be written on every point and read by nothing, which is a field that invites
someone to filter on it. Removed by
[D-28](decisions.md#d-28-an-admin-password-and-scoped-api-keys). See
[D-04](decisions.md#d-04-corpus-as-the-qdrant-tenant-key).

**`chunk_set_id` is an ordinary filter, not a second tenant key.** It narrows *within* a
corpus's partition, which `corpus_id` has already selected, so it needs no co-location of
its own. Re-keying the tenant index onto the set would have been invasive and bought
nothing. A point's **id** does derive from the set (see [Point payload](#point-payload)).
Keying it on the corpus would cause two sets holding the same file at the same index to
overwrite each other, without error, and only for the paths they share.

### Point payload

```jsonc
{
  "kind":        "chunk",            // always chunk
  "sparse_weighting": "saturated",   // the sparse vector holds saturated term frequencies (k1 = 1.2); absent on a chunk stored before the field existed; indexed, read by the start-up backfill
  "corpus_id":    "01JD...",         // scope key; indexed, is_tenant
  "chunk_set_id": "01JD...",         // which chunking produced this; indexed, ordinary filter
  "source_id":   "01JD...",
  "file_path":   "src/Auth/TokenService.cs",   // relative to source root
  "path_prefixes": ["src", "src/auth", "src/auth/tokenservice.cs"],   // the folders above file_path and the file, lower-cased; indexed; what pathPrefix matches
  "file_hash":   "a1b2c3...",        // lets a reindex detect staleness without a catalog hit
  "media_type":  "text/x-csharp",
  "language":    "csharp",
  "start_line":  120,                // text sources
  "end_line":    168,
  "page":        3,                  // page (PDF), slide (PPTX) or chapter (EPUB); omitted for line-addressed content
  "section":     "Retry policy",     // Markdown heading at start_line, the page, slide or chapter label, or message, stat or diff
  "symbols":     ["TokenService", "Refresh"],
  "chunk_index": 7,
  "content":     "…the chunk text…",  // stored: results must be usable without a file read
  "indexed_utc": "2026-09-16T12:00:00Z"
}
```

`media_type`, `language`, `page`, `section` and `symbols` are written only when the chunk
has a value; the other fields are always present.

For a Markdown file, `section` is the innermost ATX heading in effect on the chunk's
`start_line`, outside code fences, whatever headings the chunk goes on to contain. It is
absent above the first heading. A chunk that opens with overlap carried from the section
before it takes that section's heading, as `page` takes the page of the chunk's first line.

For a commit or a stash of a git-history source, `section` is `message`, `stat` or `diff`, and every line of the chunk
is in that section: the chunker starts a new chunk where a section starts
([04](04-ingestion.md#git-history-a-repositorys-commits)). The search filter `section` matches the value exactly
([05](05-search.md#shape-of-a-query)).

Point id is a deterministic UUID derived from a SHA-256 of
`chunk_set_id | source_id | file_path | chunk_index`: the first 16 bytes of the hash with
the version-5 and RFC 4122 variant bits set (`QdrantVectorStore.DeterministicId`). It is
not an RFC 4122 UUIDv5, which hashes a namespace with SHA-1. A re-index of an unchanged
file is idempotent and a changed file's stale chunks are addressable without a scroll.

Keyed on the **set**, not the corpus: two sets hold the same file at the same chunk index,
and a corpus-keyed id would cause them to overwrite each other without error, and only
for the file paths they share. `source_id` is part of it because `file_path` is relative
to the source root, and two sources of one corpus can hold the same path.

**Content is stored in the payload.** It costs storage and it is the right call: an agent
that must open the file to see what it matched has gained nothing over grep, and a corpus
built from uploads may have no file to open.

## Identifier conventions

- Corpus, source, file, job, token ids: **ULID** (sortable, URL-safe, no coordination).
- Qdrant point ids: deterministic UUIDs, derived as above. Never random.
- Paths: always forward slashes, always relative to the source root, never absolute. An
  absolute host path in a payload is a leak.

## Lifecycle and cascades

| Action | Effect |
|---|---|
| Delete file from disk | Next reconcile deletes its chunks (`chunk_set_id`, `source_id`, `file_path`) and its state row, per set. The `files` row survives until the LAST set has let go of it. Removing it earlier would strand the other sets' vectors with nothing left to name them. |
| Detach document | Chunks deleted per set, then the `files` row (its state rows cascade). When no other `files` row references the blob, the blob row, its `blob_texts` row and its bytes are deleted too ([D-43](decisions.md#d-43-detaching-a-document-deletes-it-when-no-corpus-holds-it)). |
| Delete source | Chunks deleted per file, once per chunk set (`chunk_set_id`, `source_id`, `file_path`); the source's files and their state rows cascade. For an upload source, each blob that no other `files` row references is then deleted as for a detach. |
| Delete chunk set | Chunks deleted by `chunk_set_id` filter; state rows cascade. Refused for the default set, for the only set (a corpus with no sets is a corpus nothing can search) and while a job is working on the set. |
| Delete corpus | Refused while a curated corpus takes documents from it. Otherwise chunks are deleted by `corpus_id` filter, once per distinct collection its sets occupy. Cascades to its sources, files, chunk sets, jobs and the rows mapping keys to it; each blob that no other `files` row references is then deleted as for a detach. A key restricted only to that corpus is left restricted to nothing and reaches no corpus (`can reach no corpora`); map it to another corpus under Access, or revoke it. A key set to every corpus is unchanged. |
| Change embedding model | Not an edit, and not a corpus-level act at all. Add a chunk set on the new model; it backfills while the live set keeps serving; promote when complete; drop the old set. See [D-21](decisions.md#d-21-chunk-sets-not-corpus-level-chunking). |

### Job history

A scheduled refresh adds a row to `jobs` for each corpus at each interval, and on an unchanged corpus the job indexes
nothing. At start and then daily, `JobHistory` deletes the jobs that succeeded, indexed no file and wrote no chunk, seven
days after they were queued. A refresh that only removed files has both counts at zero, so it is one of these; so is a run
whose only result was files that could not be read, and those files stay on the corpus's Files list with the reason. Every
other job is kept, and so is the newest job of each corpus, which `index_status` reports. The deletes run in batches of 1,000, so indexing can write between them. SQLite reuses the freed
space and the catalogue file does not shrink.

## Storage budget

Rough, for planning. 768-dim float32 dense vector = 3 KB; sparse vector ≈ 0.4 KB; payload
with stored content ≈ 1.2 KB at a 768-token chunk.

| Corpus | Files | Chunks | Qdrant |
|---|---|---|---|
| Medium repo | 5 000 | ~40 000 | ~180 MB |
| Large repo | 50 000 | ~400 000 | ~1.8 GB |
| 200 PDFs (~100 pp each) | 200 | ~16 000 | ~75 MB |

Quantization (scalar `int8`) cuts the dense component by ~4× and is a configuration change,
not a schema change. Left off by default; revisit when there are measurements.
