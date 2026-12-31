# Decisions

Every load-bearing choice, why it was made, and what was rejected. The rejected column is
the useful one: it is what stops the same argument being had again in six months.

Status: **Accepted.** M0 ([roadmap](11-roadmap.md)) ran on 2026-09-16 and confirmed all four
assumptions these decisions rest on. D-06, D-07 and D-12 carry the measured results below.

---

### D-01 Single container

**Decision.** UI, REST API, MCP server, and the indexer run in one process, in one
container. Qdrant and Ollama are separate, as external dependencies.

**Why.** A sidecar indexer earns its keep when it runs inside a per-tenant workspace
container with a different security boundary: untrusted execution on one side,
the platform on the other. Dexicon has no such boundary: it is one operator's tool on one
machine. Splitting would add a control API, a shared token, an internal
network, and a new class of failure, and buy nothing.

**Rejected.** Sidecar indexer (boundary does not exist here); separate UI container (a
static bundle is 200 KB, so serving it from the same host costs nothing and removes a CORS
configuration and a reverse proxy); bundling Qdrant and Ollama into the image (breaks the
upgrade path for both, and people already have Ollama running).

**Revisit if.** Indexing load starts affecting search latency measurably. The component
seams in [02](02-architecture.md) are drawn so the indexer can be lifted out without
touching the API.

---

### D-02 .NET 10 LTS

**Superseded in 0.10.0 by [D-58](#d-58-the-runtime-moves-from-net-10-lts-to-net-11-sts).** The text below is the record of the choice as made.

**Decision.** .NET 10 LTS, ASP.NET Core minimal APIs, C#.

**Why.** The chunker, the gitignore filter, the Qdrant repository and the document loaders
already existed in C#. Rewriting them in Python to follow the ML ecosystem would mean
rewriting the only part that is already proven. .NET 10 is LTS
until November 2028; .NET 11 ships 2026-11-10 as an STS release with the same end date, so
there is nothing to gain by tracking it.

**Rejected.** Python/FastAPI (better embedding ecosystem, but Dexicon calls Ollama over
HTTP and uses none of it); Node/TypeScript (would unify with the SDK but discards the
that code); .NET 11 (STS, no benefit, ships after work starts).

---

### D-03 SQLite for the catalogue

**Decision.** EF Core + SQLite in WAL mode at `/data/catalog.db` for tenants, corpora,
sources, files, jobs, and tokens. Qdrant holds only chunks and vectors.

**Why.** The control plane needs listing, filtering, joining, counting, and transactional
updates, all of which Qdrant handles poorly and a relational store handles natively. SQLite adds
no container and no configuration. Keeping the two planes strictly separated means the
vector store is fully reconstructible from the catalogue plus the sources.

**Rejected.** Qdrant-only, with catalogue data in payloads (every list becomes a scroll,
every count an aggregation, and there are no transactions); Postgres (a fourth container
for a workload that peaks at thousands of rows); LiteDB or files on disk (no migration
story, no query story).

**Amended by** [D-28](#d-28-an-admin-password-and-scoped-api-keys): there is no tenants table.
Among other things the catalogue holds corpora, chunk sets, sources, files, jobs and keys, and
also the admin credential, each key's corpus mapping, stored blobs and their extracted text,
per-set file states, model profiles and measurements, and removal proposals
(`CatalogDbContext`).

---

### D-04 Corpus as the Qdrant tenant key

**Decision.** `corpus_id` carries the payload index with `is_tenant: true`. `tenant_id` is
in the payload but is a plain field.

**Why.** A corpus belongs to exactly one tenant and is never split across tenants, so
partitioning by corpus is finer-grained than partitioning by tenant, and is what queries
filter on, because search is scoped to a corpus set
([05](05-search.md)). Co-locating storage by the field the query filters on is the entire
point of `is_tenant`.

**Rejected.** `tenant_id` as the tenant key (coarser, and every query would carry a second
filter on the field that actually selects); a collection per tenant or per corpus (Qdrant
documents this as rarely efficient, citing per-collection overhead, a 1000-collection ceiling,
and it puts collection lifecycle on the hot path of corpus creation).

**Consequence.** Authorization is resolved in SQLite ([07](07-auth.md))
and enforced as a `corpus_id` filter. The tenant is not part of the Qdrant filter, so a bug
in scope resolution is a leak. That is why three independent guards defend it, one of which
is the storage layout itself.

**Amended by** [D-28](#d-28-an-admin-password-and-scoped-api-keys): `corpus_id` remains the
`is_tenant` key and the `tenant_id` payload field is gone. Qdrant's name for the index
outlived the concept.

---

### D-05 One collection per embedding model

**Decision.** Collections are named `dexicon__{model}__{dims}`, shared by all tenants and
all corpora using that model.

**Why.** A collection has one vector size. Encoding model and dimensions in the name makes
a dimension mismatch structurally impossible rather than a runtime check that someone
forgets. Changing a corpus's model becomes an explicit rebuild into a different collection, which
is an accurate description of the operation.

**Rejected.** A collection per corpus (loses cross-corpus search in one query, multiplies
collection overhead); a single collection with mixed dimensions (not possible); named
vectors per model within one collection (works, but every point then carries every model's
vector, or sparse point structures with awkward filtering).

**Amended: the provider is part of the name.** Collections are named
`dexicon__{provider}__{model}__{dims}`, with the model's `:latest` tag removed, because two
providers can serve a model of the same name and those are different vectors. A chunk set
stores its collection name; a migration rewrote the names built before the provider existed to
`dexicon__ollama__...`. [D-28](#d-28-an-admin-password-and-scoped-api-keys) removed tenants, so
a collection is shared by every corpus whose sets use that provider and model.

---

### D-06 Score fusion server-side

**Decision.** Hybrid search is one Qdrant Query API call with dense and sparse prefetches
and `fusion: dbsf`. No client-side score merging, no weight parameter.

**Revised 2026-09-18.** This said `fusion: rrf` and rejected DBSF below. The rejection was
reasoning, not measurement, and measurement disagreed with it.

**Why.** Dense cosine scores and the sparse keyword scores (term weights with IDF, see [04](04-ingestion.md#sparse-encoding)) are on incomparable scales, and the weight that
balances them is corpus-dependent and drifts as content changes. The approach this replaces
carried a `SemanticWeight` knob defaulted to `0.8` that nobody could set from evidence. RRF
reads rank, not magnitude: no tuning, nothing to mis-set, and one round trip instead of two.

**Why not RRF, which this used to be.** Reading rank rather than magnitude means there is
nothing to mis-set, which reads as a virtue until the two lists differ in quality. A lexical
match at rank 3 of the sparse list then counts for as much as a semantic match at rank 3 of
the dense one, however much worse it is. Concretely: "when should you use an event-driven
architecture" returned a chapter on C# delegates third, because the word "event" appears in
every one of them.

DBSF normalises each list's scores before combining, so a weak lexical match contributes in
proportion to how weak it is. It has no weight either, so the objection that sank
client-side fusion does not apply to it.

**Measured 2026-09-18** over the 96-book library and this repository's own documentation:

| | RRF | DBSF | semantic only |
|---|---|---|---|
| conceptual question, precision@3 | 0.62 | **0.88** | 0.92 |
| verbatim passage, found in top 5 | 0.94 | **0.97** | 1.00 |
| exact identifier, MRR | 0.69 | **0.70** | 0.46 |

Better on all three. The last row is why hybrid exists at all: semantic search cannot find
`DEXICON__INDEXING__DOCUMENTMAXBYTES` at any rank.

**Rejected.** Client-side weighted fusion (a tuning knob with no way to tune it);
narrowing the sparse prefetch so weak lexical matches fall off the end (tried first,
changed nothing, which is what located the problem: the noise is at the TOP of the lexical
list, not in its tail); dense-only (exact identifiers and error strings are exactly what
embeddings are worst at).

**Confirmed by M0** (2026-09-16). `Qdrant.Client` 1.19.0 expresses prefetch + fusion in a
single call, so the fallback to client-side fusion is not needed. That spike also verified
Qdrant's **RRF k=2**: every score matched `1/(2+r₀)+1/(2+r₁)` to 1e-4, which is how the
fusion was confirmed to be rank-based. Worked example in [05](05-search.md).

---

### D-07 Client-side term frequencies with `modifier: idf`

**Decision.** Sparse vectors are computed in-process (tokenize, split identifiers, drop
stopwords, emit `{term_hash: frequency}`) and the sparse index is declared
`modifier: idf`, so Qdrant applies the IDF component itself.

**Revised 2026-12-24.** A document now stores saturated term frequency (k1 1.2) and a query
raw counts; see [04](04-ingestion.md#sparse-encoding).

**Why.** It works on any self-hosted Qdrant with any client, needs no model, needs no
corpus statistics maintained by Dexicon, and costs under a millisecond. Identifier
splitting is what makes it useful on code: a query for "token refresh" has to reach
`TokenService.RefreshAsync`.

**Confirmed by M0** (2026-09-16). `modifier: idf` ranks correctly from client-supplied term
frequencies against a self-hosted Qdrant: a rare term isolated its single document at score
13.39. **Dexicon never has to maintain corpus statistics**, which was the expensive fallback
this decision risked.

**Rejected.** Qdrant's server-side `qdrant/bm25` inference (would remove our tokenizer, but
M0 showed the client-side path already works, so this is now an optimisation rather than a
question); running FastEmbed (a Python dependency for tokenization); no keyword retrieval at
all (dense-only search on code is noticeably worse for exact terms).

---

### D-08 Store chunk content in the payload

**Decision.** The full chunk text is stored in the Qdrant payload and returned by search.

**Why.** A result that only says "this file, these lines" forces the caller to open the
file, which is two round trips to save a kilobyte and impossible for uploaded documents where
there is no file to open. Roughly 1.2 KB per chunk at the default size; on a 400k-chunk
index that is around 480 MB, against a dense-vector cost four times larger.

**Rejected.** Pointers only (fails for uploads, doubles round trips); storing a truncated
preview (the caller cannot tell whether truncation lost the answer).

---

### D-09 Polling with content hashes

**Decision.** Reindexing walks the tree on demand or on an interval, comparing SHA-256
content hashes. No filesystem watcher.

**Why.** `FileSystemWatcher` over Docker bind mounts is unreliable, without reporting it, and worse
on Windows hosts and WSL2, which is the primary environment. Content hashing is the correct
answer regardless, because a watcher tells you a file changed, not whether its content did
(every `git checkout` touches thousands of files whose content is identical). A refresh over
an unchanged tree makes zero embedding calls, which is the property that matters.

**Rejected.** `FileSystemWatcher` (unreliable across the mount, and still needs hashing);
mtime comparison (wrong after checkout, clone, or restore); inotify in the host (outside the
container boundary).

**Amended by** [D-38](#d-38-a-file-the-last-pass-finished-with-is-not-read-again): a file whose
size, modified time and chunking settings match the last pass is skipped before it is hashed.
Content hashing applies to the files that key does not settle.

---

### D-10 Static tokens and a tenant header

**Decision.** One credential type: a bearer token bound to a tenant, with `search` /
`ingest` / `admin` scopes. Tenant resolved from the token, or from `X-Dexicon-Tenant` when
the token is bound to several. No inference.

**Why.** It works identically for the SPA, `curl`, and every MCP client. Claude Code's
`--header "Authorization: Bearer …"` is the documented path for a server with a static
token. OIDC would mean an identity provider in the compose file for a tool with three
users.

**Rejected.** OIDC/SSO (disproportionate; the token model is a clean seam if it is ever
needed); no auth on localhost (the MCP endpoint is reachable by anything on the machine,
and tenancy would be decorative); MCP OAuth flows (the spec supports them, but for a
self-hosted local server they add an authorization server for no gain).

**The rule:** target selection is explicit, validated and least-privilege; an ambiguous
target fails fast rather than being inferred.

**Superseded in part by** [D-28](#d-28-an-admin-password-and-scoped-api-keys): the
credential format and its storage stand. The tenant binding and `X-Dexicon-Tenant` are
gone, `admin` is reachable only through a password, and each key maps to corpora in the
UI.

---

### D-11 Five MCP tools

**Decision.** `search_index`, `list_corpora`, `get_context`, `index_refresh`,
`index_status`. Nothing else.

**Why.** Every tool definition is context the agent pays for on every turn, and a large
surface measurably degrades smaller models: a 12B model, measured against 35 tool
definitions, exhausted its generation budget without calling any of them. Five is enough to
find things, understand them, and know whether the index is current.

**Rejected.** Per-format search tools; separate keyword and semantic tools (a `mode`
parameter, not three tools); admin tools over MCP (tenant and token management belongs in
the UI, where a human is present).

**Amended by** [D-28](#d-28-an-admin-password-and-scoped-api-keys): five tools, four of
which every key sees. `index_refresh` is listed only for a key granted `ingest`.

**Amended by** [D-36](#d-36-a-configure-scope-agents-set-up-what-is-indexed) (2026-09-30):
three configuration tools, listed only for a key granted `configure`. A key without it is
still listed at most these five.

**Amended by** [D-39](#d-39-agents-ask-for-removals-and-a-person-decides) (2026-10-08): two more
tools, `propose_removal` and `removal_status`, listed only for a key granted `propose`. A key
holding every scope is listed ten.

**Amended by** [D-64](#d-64-a-tool-that-lists-the-files-of-a-corpus) (2026-12-30): a read tool,
`list_files`, for the files of a corpus.

---

### D-12 Stateless streamable HTTP, MCP 2026-07-28

**Decision.** `POST /mcp`, streamable HTTP, stateless, protocol revision 2026-07-28, with
negotiation down to 2025-06-18.

**Why.** It is the current revision, all Tier 1 SDKs ship it, and its stateless core, with
no handshake and no `Mcp-Session-Id`, matches Dexicon's model: every search is self-contained
and nothing needs server-to-client calls. The C# SDK already defaults to stateless. Legacy
HTTP+SSE is deprecated in the spec and is not implemented.

**Corrected by M0** (2026-09-16). The decision stands; one premise was wrong. SDK 2.2.0
will not negotiate `2026-07-28` through `initialize`, stopping at `2025-11-25`, because
**2026-07-28 removed the handshake**, so its clients never call `initialize`. Both
populations are served: handshake clients negotiate to at most 2025-11-25, and 2026-07-28
clients issue self-contained requests that work cold. Verified: stateless confirmed (no
`Mcp-Session-Id` ever emitted), static bearer enforced ahead of the handler, and Claude Code
2.1.248 reports `✔ Connected`. Detail in [06](06-mcp-surface.md).

**Rejected.** stdio (one client per process, no tenancy, no sharing between agents, and
transport Dexicon exists to replace); HTTP+SSE (deprecated); pinning to 2025-06-18 (would
work, but starts the project two revisions behind).

---

### D-13 React SPA, served by the API host

**Decision.** React 19 + Vite + Tailwind v4, built at image build time into `wwwroot`.

**Why.** Static output, no runtime dependency, no CORS, no second container, no reverse
proxy. Typed client generated from the OpenAPI document, so a contract change breaks the
build.

**Rejected.** Blazor Server (a stateful circuit for a UI that is mostly forms and a search
box); Blazor WASM (multi-megabyte payload for the same result); server-rendered Razor
(live indexing progress wants a client-side app); a component framework like PrimeReact
("minimal but professional" is better served by Tailwind and a few headless primitives than
by a themed kit).

---

### D-14 Licence

**Decision.** **Apache-2.0.** `LICENSE` holds the canonical text unmodified; copyright sits
in `NOTICE`, which is the split the ASF itself uses and keeps automated licence detection
clean.

**Why, over MIT:**

- **Express patent grant (§3)**, with retaliation termination. Vector search and retrieval
  is a space with real patent activity. MIT is silent on patents, and silence is ambiguity
  nobody wants to test.
- **Trademark clause (§6)** — explicitly withholds trademark rights, so a fork cannot use
  the name established in [D-17](#d-17-name) to imply endorsement. MIT offers nothing here.
- **Contribution terms (§5)** — contributions are under the licence by default, so no CLA
  is needed for basic hygiene.
- **Corporate adoption.** This is a tool people will want to run at work. Apache-2.0 clears
  legal review without a conversation.

**The cost, accepted.** Apache-2.0 is **incompatible with GPLv2** (GPLv3 is fine). Nobody
can vendor Dexicon source into a GPLv2 project. For a self-hosted container application
that is close to hypothetical, and it is the only axis on which MIT wins.

**When MIT would have been right.** If this were a small library meant to be copied into
other codebases. It is an application, so it is not.

**Deadline, corrected.** This was originally recorded as needed *before the first commit*,
alongside the secret-hygiene rules. That conflated two different deadlines. A licence
governs **distribution**: it binds at first publication rather than at a local commit, and the
first three commits were made without one with no consequence. Secret hygiene is the rule
that genuinely cannot be retrofitted, because history is what gets scanned, and that one
did land on commit one. The roadmap and open-questions table now say *before first public
push*.

**Compatible with every dependency** in [04](04-ingestion.md#extraction): PdfPig is
Apache-2.0; AngleSharp and DocumentFormat.OpenXml are MIT; VersOne.Epub is under the Unlicense.

---

### D-15 Read-only workspace mounts

**Decision.** Source trees are bind-mounted read-only at `/workspaces`. A corpus can only
point at a path under that mount.

**Why.** Dexicon reads your code; it must be structurally incapable of writing to it. The
path picker browses the actual mount, so a path that is not mounted cannot be typed. The
constraint is visible rather than a runtime surprise.

**Rejected.** Read-write mounts (nothing needs them); arbitrary host paths through an API
(the container cannot see them, and pretending otherwise produces a confusing failure);
Docker socket access to mount on demand (an enormous privilege for a convenience).

---

### D-16 Approximate token counting

**Decision.** Chunk sizes are measured at four characters per token. No per-model
tokenizer.

**Why.** Exact tokenization means shipping and versioning a tokenizer per embedding model,
and matching it to whichever model Ollama loaded. The approximation costs a few percent
of the context window on a value that is already a heuristic. Chunk size is a target, not a
contract, and the documentation says so rather than implying precision it does not have.

**Rejected.** Per-model tokenizers (dependency and drift for a rounding error);
word counting (worse approximation, same class of error).

**Amended by [D-31](#d-31-a-chunk-is-an-index-entry-and-the-model-decides-how-big-it-can-be).** No tokenizer still holds, for a
firmer reason: parity with the loaded model cannot be shown, and chunking by tokens couples
the index to a tokenizer. What does not hold is "a rounding error" (one index run logged
212 truncations across 74 files), nor the character conversion itself, which D-31 replaces
with the provider's own refusal.

**Amended in the shipped chunker.** The character conversion remains, and uses the measured
ratio where the model has one ([D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured));
the provider's refusal is the backstop behind it. The flat four applies to a model that has not
been measured.

---

### D-17 Name

**Decision.** **Dexicon**: `dex` (index) + `lexicon`. Repository `Merp4/dexicon`, image
`ghcr.io/merp4/dexicon`, config prefix `DEXICON__`, tenant header `X-Dexicon-Tenant`, token
prefix `dex_`, collections `dexicon__{model}__{dims}`, MCP resources `dexicon://`.

**Amended by** [D-28](#d-28-an-admin-password-and-scoped-api-keys) and
[D-05](#d-05-one-collection-per-embedding-model): the tenant header is gone, and collections
are `dexicon__{provider}__{model}__{dims}`. The rest of the naming stands.

**Why.** A lexicon is a reference work that is *consulted*: the reader arrives with a
question and leaves with an answer, which is the category this tool belongs to. Category
signal mattered more than availability, because on the evidence below almost every
candidate was available and few signalled the category correctly.

**How the candidates were judged.** Two kinds of name collision, with very different costs:

- **Cross-field** — the name is used elsewhere, in a domain nobody would confuse with this
  one. Costs search ranking. Survivable.
- **Same-field** — the name is used by another developer or AI tool. Costs identity, and no
  amount of SEO fixes it.

Availability was checked on GitHub (repo count and top stars), npm, PyPI, NuGet, and by
searching for live products.

| Candidate | Outcome |
|---|---|
| **MrIndex** (working title) | Reads as *MRIndex* — MRI. Collides with the EU [HMA MrIndex portal](https://mri-production.cts-mrp.eu/) (exact casing) and an academic MRI muscle-scoring tool. Cross-field, so survivable — but it owns the search term and the `mri_` token prefix compounded it. |
| Tessera | **Same-field**: an existing AI coding-session workspace tool, plus an ERP-AI startup. Worst outcome tested. |
| Rubric | **Same-field**: Rubric Labs, an AI dev-tools studio. |
| Mnemex | **Same-field**: was an MCP memory server until it was renamed in Nov 2025. Recently vacated in exactly this space — maximum confusion. |
| Semtex | **Live US trademark** held by Explosia a.s. (registered Jan 2025), historically enforced against a drinks brand and against Madonna's production company. npm taken. Ruled out on legal grounds, before taste. |
| Riffle, Jackdaw, Dogear, Corpex, Findex, Engram, Peruse, Corpora | Crowded — multiple existing tools or companies each. |
| SemScan / SemScope / Semdex / Semtext | All clean, all in Semgrep's neighbourhood. **`Scan` in particular reads as security scanning** (SAST, secret scanners), which is the wrong category signal for a retrieval tool. |
| Pericope, Corpuscope, Indexicon | Clean. Rejected on pronunciation (Pericope), instrument connotation (Corpuscope reads as a microscope — the MrIndex failure again), and length (Indexicon). |
| **Dexicon** | 16 GitHub repos, all at 0 stars. npm, PyPI, NuGet all free. No product anywhere. Right category signal. |

**Residual risk, accepted.** A faint Pokédex echo, which aids recall more than it misleads.
No security-tool drag, no overloaded abbreviation, no trademark holder.

---

### D-18 Versioned extraction cache

**Decision.** Extracted text is cached per blob and stamped with
`ExtractorVersions.Current`. A bump re-extracts on next index, and the version is part of
the chunking fingerprint so the fresh text is re-chunked.

**Why.** Caching extraction is worthwhile: a 437-page PDF costs ~1.8 s and its bytes
never change. But an unversioned cache is *permanent*, and that turns every extractor bug
into a permanent one
([04](04-ingestion.md#extraction-is-cached-and-the-cache-is-versioned)).
The version is what lets a fix reach documents that were ingested before it, without anyone
re-uploading anything.

A single global version re-extracts PDFs when only the EPUB path changed. That is a bounded
one-off cost on upgrade, and it is cheaper than the per-extractor bookkeeping needed to
avoid it.

The chunker carries its own version in the same fingerprint, for the same reason one stage
later: an algorithm change that produces different chunks from identical input is invisible
to a hash of the input.

**Rejected.** Per-extractor versions (more machinery than the saving is worth); timestamp
comparison against assembly build date (fires on every rebuild, including ones that change
nothing); no versioning (the status quo, which hid a bug that removed ~95% of a book from
the index while reporting success).

---

### D-19 The chunker guarantees its budget

**Decision.** No chunk exceeds `chunk_size × 4` characters. A single line longer than the
whole budget is split at word boundaries, each piece keeping that line's number.

**Why.** The chunker's original rule, never splitting within a line, gives exact
`start_line`/`end_line` on every chunk, which makes a result openable in an editor. That
property is retained and relaxed in one case only, because an over-budget chunk is not
*rejected* by the embedding model: it is truncated without error. The text beyond the
context window is reported as indexed but is absent, and nothing in the system detects
it.

A guarantee that only holds for well-behaved input is not a guarantee. It is enforced by a
property test across chunk sizes, including input with no spaces at all.

**Rejected.** Rejecting over-long lines (loses content); truncating them (loses content and
lies about it); trusting extractors not to produce them, which they did (see
[D-18](#d-18-versioned-extraction-cache)).

**Amended by** [D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured): the factor
is the characters-per-token ratio in force, which is the model's measured ratio where it has
one and 4 where it has not. The budget is also capped at 90% of the model's measured context.

---

### D-20 Jobs are ordered by when they were queued

**Decision.** `IndexJob` carries a non-nullable `QueuedUtc`, and every "latest job" query
orders by it.

**Why.** Ordering on `StartedUtc` with nulls treated as newest appears correct, since
queued work belongs at the top, but a job that *failed before starting* also has a null
`StartedUtc`. Two long-dead failures sat permanently above the running job, so anything
reading the first entry to find "the current job" received a stale answer. The `/api/jobs` list and `index_status` both did; so did a watcher written
against them, which reported an index as failed while it was running perfectly.

A nullable column used as an ordering key is a bug waiting for the right null. A queued
timestamp is also usable data: the UI can now say how long a job has been waiting.

---

### D-21 Chunk sets, not corpus-level chunking

**Decision.** The embedding model and chunk settings belong to a `ChunkSet`, a child of a
corpus. A corpus owns content, sources and visibility; a set owns a vector space and a
strategy, and a corpus may carry several. Sets are addressed as `corpus:set`.

**Why.** The model was the one setting a corpus could never change, because a collection's
name encodes the model and its dimensionality, so changing it means writing into a
different vector space. A re-embed of a three-book corpus measured at roughly twenty
minutes on CPU Ollama, and doing that in place means twenty minutes of half-populated
results. With sets, the replacement is built alongside the live one and promoted when it is
complete: promotion is one `UPDATE` and the only moment search changes.

It also makes "the same document, chunked two ways" workable. That worked before only by
duplicating the corpus, which duplicated its grants and its sources with it.

`corpus:set` rather than a new parameter keeps the MCP surface at five tools ([D-11](#d-11-five-mcp-tools)),
and an unqualified name still means what it always did.

**Rejected.** In-place re-embed (a fifth of the work, but a corpus is degraded for the
duration of every model change); per-document models (different vector spaces cannot be
fused, and a corpus would have to fan out across collections and merge incomparable
scores); keeping chunk settings on the corpus and adding only a model field (the same
problem one field later).

**Amended by** [D-28](#d-28-an-admin-password-and-scoped-api-keys): visibility and grants went
with tenancy. A corpus owns content and sources, and which keys reach it is the key's corpus
mapping.

**Cost, accepted.** A workspace tree is walked once per set. Real but bounded, and most
corpora carry one set; sharing a walk would mean holding the whole discovery in memory,
which a large monorepo makes the worse trade.

---

### D-22 The embedding model is a per-call argument

**Decision.** `IEmbeddingProvider.EmbedAsync` takes the model name. Nothing binds a client
to a model at registration.

**Why.** Chunk sets choose their model at runtime, in the UI, and store it in the
catalogue. Anything resolved from configuration at startup, including keyed DI, cannot see
a set created after the process began, and would either fail to resolve or serve a
different model than the one asked for. Ollama takes the model in the request body, so
there is nothing to bind in the first place.

This also closed a live bug: `EmbedAsync` read the globally configured model and ignored
its caller, so a set pinned to `mxbai-embed-large` would have filled an `mxbai` collection
with `nomic` vectors. No error is raised; the results are wrong.

**Rejected.** Keyed singletons per configured model (the pattern a sibling project uses,
and a good one where models come from configuration. Here the configuration is a database
row that changes while the process runs); a factory with a per-model cache (the same
lifetime problem with more machinery, for a value that is one field on a request).

**Since revised.** The seam is now `Microsoft.Extensions.AI`'s `IEmbeddingGenerator`, which
makes OpenAI and Azure OpenAI a registration rather than a rewrite. The decision above
survives the change intact, because `EmbeddingGenerationOptions.ModelId` carries the model
per call: generators are cached per provider, which is a connection and a credential, and the
model stays an argument. Adopting the abstraction the obvious way, one generator per
configured model, would have reinstated exactly the bug this decision exists to prevent.

---

### D-23 Unit boundaries force a split

**Decision.** With `unitAware`, a page, chapter or slide boundary ends the current chunk
regardless of how little is in it, and no overlap is carried across it.

**Why.** Everywhere else the rule is "size decides when, a boundary decides where"
([D-19](#d-19-the-chunker-guarantees-its-budget) and the section above it), which is right
for prose and unsuitable here. A chapter shorter than the budget would be absorbed into
the next, so requesting chapter-aligned chunks would produce chunks spanning three
chapters: the straddling the setting exists to prevent. Carrying overlap across the
boundary would reintroduce it by the back door.

The cost is that a document of very short pages yields short chunks. That is what
page-aligned chunking means, it is off by default, and the caller asked for it.

---

### Q3, first measurement

`scripts/retrieval-bench.py` runs one query set against two chunk sets and reports where
the expected file ranked. Chunk sets are what make the comparison fair: identical chunking
over identical documents, differing in the model and nothing else. Both sets held 108 chunks.

12 queries over this repository's own docs, hybrid mode:

| | hit@1 | hit@3 | hit@5 | MRR |
|---|---|---|---|---|
| `nomic-embed-text` | 9/12 | 10/12 | 12/12 | 0.829 |
| `embeddinggemma` | 6/12 | 9/12 | 10/12 | 0.632 |

`nomic-embed-text` wins on this sample, and missed nothing inside the top 5 where
`embeddinggemma` missed two queries entirely.

That run had a confound, and naming it turned out to matter more than the numbers:
**Dexicon was sending raw text to the embedding model, with no task framing.** Both models
document one, and a model that expects framing and does not get it underperforms.

### Q3, second measurement — with task framing

Model profiles now apply each model's documented framing, so the same harness was re-run
on the same twelve queries and the same 114 chunks per set:

| | hit@1 | hit@3 | hit@5 | MRR |
|---|---|---|---|---|
| `nomic-embed-text`, raw | 9/12 | 10/12 | 12/12 | 0.829 |
| `nomic-embed-text`, framed | 8/12 | 10/12 | 11/12 | 0.739 |
| `embeddinggemma`, raw | 6/12 | 9/12 | 10/12 | 0.632 |
| `embeddinggemma`, framed | 8/12 | 11/12 | 12/12 | **0.799** |

**`embeddinggemma` improved substantially, 0.632 to 0.799, as the confound predicted.** It was being handicapped by an input format it was never trained on.

`nomic-embed-text` moved the other way, from 0.829 to 0.739. That difference is two
queries out of twelve, which is inside the noise of a sample this small, and it would be
wrong to read it as framing harming it.

**Q3 is still open, and now for a better reason.** The first run suggested a clear winner;
correcting the confound made the two models roughly equivalent, with gemma marginally
ahead. That the ranking flipped when one variable was fixed is the strongest evidence yet
that twelve queries cannot settle this. A real answer needs a query set built from
questions drawn from real use, large enough that a single fortunate retrieval does not
move the result.

What the exercise did settle: task framing is not cosmetic, and Dexicon was getting it
wrong for every model.

### Q3, third measurement — a different chunking, same conclusion

The second run left one obvious question: was gemma's lead an artefact of that particular
chunk size? The same twelve queries were run against a second corpus configuration:
256/40 with unit-aware, sentence-aware and heading context all enabled, 473 chunks per
set, and the model as the only difference between the two sets.

| | hit@1 | hit@3 | hit@5 | MRR |
|---|---|---|---|---|
| `nomic-embed-text`, framed, 256/40 | 8/12 | 10/12 | 11/12 | 0.743 |
| `embeddinggemma`, framed, 256/40 | 10/12 | 10/12 | 12/12 | **0.871** |

**Gemma leads again by a wider margin, and nomic's score changed little between the two
chunkings (0.739 at 768/100, 0.743 at 256/40).** That consistency is what makes the
comparison meaningful: the variable that changed the ranking was the framing, not the
chunking.

`nomic-embed-text` missed one query outright that gemma found at rank 5 ("what is the
Qdrant tenant key and why was it chosen"), and trailed on two others it answered at ranks
3 and 4.

**This still does not settle Q3.** It is an
independent *corpus configuration*, not an independent *query set*: the same twelve
hand-written queries were reused. So it tests whether the finding survives a chunking
change, which it does, and says nothing about whether it survives a different distribution
of questions, which remains the open gap. Two runs agreeing on twelve queries is two
correlated samples, not twenty-four.


### D-24 Model limits are measured

**Decision.** `POST /api/embedding-models/probe` measures a model's real input limit by
embedding throwaway filler and bisecting on whether the tail still affects the vector.
Nothing is indexed.

**Why.** Dexicon had no idea what any model would accept, and the cost of guessing was a
book. An EPUB produced chunks averaging 32,000 characters, the model truncated every one
of them, ~95% of the content was present in no index, and every layer reported success,
because a truncating model returns a valid vector for the part it read. No
assertion could have caught it, because nothing was wrong with any individual result.

Truncation raises no error but is detectable. Changing only the end of an input and
observing whether the vector moves answers whether the model read that far, and bisection
turns that into a limit. This takes roughly two dozen short calls, relies on no
documentation or vendor claim, and works identically for a provider whose limits are not
published.

Measured here: `nomic-embed-text` and `embeddinggemma` both accept ~11,776 characters of
prose and truncate beyond it without raising an error.

**Rejected.** A table of known models (goes stale, and says nothing about a model someone
pulled yesterday); trusting documented context windows (they are in tokens, the chunker
works in characters, and the ratio depends on the text); doing nothing and keeping the
conservative default (which is what allowed the original bug).

---

### D-25 Task framing is data, not code

**Decision.** Each embedding model's task templates are stored per `(provider, model)` and
editable at runtime. Resolution is: a saved row, then a built-in suggestion for a
recognised name, then raw. Templates carry a `{text}` placeholder rather than being
prefixes.

**Why.** Most embedding models are trained with a task instruction wrapped around the
input and retrieve measurably worse without it. One project measured EmbeddingGemma at
recall@1 16/25 without its prefixes and 23/25 with them. Dexicon sent raw text to every
model, which cost recall on every search and also made the Q3 comparison meaningless: two
models penalised by different amounts are not being compared with each other.

Data rather than code because models are added at *runtime* through the Models screen. A
build that hard-coded `if (model.StartsWith("nomic"))` would give every model pulled after
it shipped incorrect framing, and incorrect framing does not fail; it retrieves poorly.
Built-ins keep the common cases correct without becoming the mechanism.

A template, not a prefix, because EmbeddingGemma's document form wraps the text
(`title: none | text: …`) rather than preceding it. One field expresses both, and whatever
the next model wants.

Unknown models are embedded raw and labelled as such, rather than guessed at from the
name: a wrong prefix is worse than none, because the model embeds the literal string
`search_query:` as content.

**Rejected.** A per-model switch in code (breaks the moment someone pulls a model, which is
a supported action); prefixes rather than templates (cannot express Gemma's form);
inferring from the model name (a guess whose failure is not observable); applying it at
the call sites (two places, where omitting one is undetectable, so it is an argument to
`EmbedAsync` instead, which cannot be omitted).

**Consequence.** The framing is part of the chunking fingerprint, so editing a profile
re-indexes every chunk set on that model. This is correct, since documents embedded one
way and queries framed another is the mismatch this exists to prevent, but it means the
editor reports how many sets it is about to re-index.

---

### D-26 The version comes from the git tag, not from a file

**Decision.** MinVer derives the version from the nearest `v*` tag at build time. No
`<Version>` is written down anywhere.

**Why.** A number in a file has to be bumped by somebody, and between cutting a release
and remembering to bump it, the number is wrong. That happened here within an hour: a
build from source reported 0.1.0 while 0.1.1 was the newest release. It is not
decorative: it is what the OpenAPI document carries and what the MCP server reports to
every client, so a stale value misinforms every consumer.

Deriving it also dissolves the question of which commit to tag. There is no bump commit,
so the tag goes on the commit being released, and the tag is the only thing that has to
be right.

**Consequence.** Three, all of them real:

- A build needs history and tags. CI checks out with `fetch-depth: 0`; a shallow clone
  versions itself `0.0.0-alpha.0.N` rather than failing, which states that it does not
  know.
- The container image cannot do this. `.dockerignore` excludes `.git`, because copying
  history into the build context would invalidate the layer cache on every commit, so
  the Dockerfile takes `VERSION` as a build argument, which the release workflow supplies
  from the tag and then verifies against what the built image actually contains. A hand
  build with no argument reports `0.0.0-dev`: an image built outside the pipeline should
  say so rather than impersonate a release.
- The OpenAPI document carries the MAJOR.MINOR only. That document is generated at build
  time and committed, because the image builds the web client from it; a version carrying
  the commit height would make the file differ on every commit and turn CI's
  is-it-current check into noise everyone learns to ignore. A patch does not change the
  contract.

One behaviour to be aware of, since it produces no error: MinVer pins `AssemblyVersion`
to `major.0.0.0` so that a patch release cannot break assembly binding. Reading that as the
product version reports `0.0.0` for any 0.x project, which occurred here. The
informational version is the one to read.

### Q3, fourth measurement — the full sweep (2026-09-17)

81 configurations: three models × three chunk sizes × three boundary modes × three search
modes, over the `docs/` corpus, 55 queries. `scripts/bench/sweep.py`, written up in
[benchmarks.md](benchmarks.md). The first three measurements each varied one thing by hand
and reused twelve queries; this varies everything and reuses none of them.

**What changed as a result:**

- **Hybrid is earned as the default search mode.** Best mean for every model, and the
  highest floor; semantic takes both the single best configuration and the worst.
- **`language-aware` is NOT earned for documents.** It is last of three boundary modes on
  a corpus that is entirely markdown, whose real boundaries are blank lines. It stays the
  default, because it was written for code and the sweep has not been run over a code
  corpus, and changing a default on insufficient evidence is worse than leaving it.
  *(Since revised: the code sweep was run; see the fifth measurement below.)*
- **`nomic-embed-text` stays.** `embeddinggemma` leads by 0.025 mean MRR, consistent with
  the three earlier runs, and still inside the noise of 55 queries. Changing it forces a
  reindex of every corpus; that needs better evidence than "probably".

**And the sweep found something the question was not asking.** `mxbai-embed-large` accepts
2,816 characters. The default chunk size of 768 tokens produces 3,072. Two thirds of that
model's rows measure truncation rather than retrieval, and its steady decline across chunk
sizes is consistent with that. A default that breaks a model the UI offers in a dropdown is
a more significant problem than which model is 2% better, and was the one acted on. See [D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured).

### Q3, fifth measurement — the code corpus (2026-09-17)

The fourth measurement said the code sweep had not been run and that two of its
conclusions were therefore provisional. It has now been run: 52 `(query, expected file)`
pairs over `src/`, the same 81 configurations, in `scripts/bench/queries-code.json`.

**Since revised, twice:**

- **`nomic-embed-text` does not stay.** On documents `embeddinggemma` led by 0.025 mean
  MRR, which the fourth measurement correctly called inside the noise. On code it leads by
  **0.075**, the widest margin any single variable produces in either sweep. Two independent
  corpora agreeing is the better evidence that decision asked for, so the default moved.
  The cost is twice the first download, and that is the whole of the case against it.
- **`language-aware` is not earned for code either**, which was the open question. It is
  last of three boundary modes on both corpora. It still stays, for a different and weaker
  reason than before: the spread across all three modes on code is **0.009**, so changing
  it costs a reindex for a rounding error. The boundary mode is the least load-bearing
  setting in the sweep.

**What did not change.** Hybrid wins both corpora on mean, for every model. Keyword is
markedly weaker on code than on prose, 0.579 against 0.677, which is expected when the
identifier a developer half-remembers is rarely the identifier in the file.

**And a footnote to the truncation finding.** `mxbai-embed-large` takes the single best
code configuration (0.829) at 768 tokens, the one swept size its 2,816-character limit
does not compromise. This is not an argument for the model but confirmation of the earlier
reading: its other rows measured truncation rather than quality. The chunk size is now set from
what a model was measured to accept, so that default is no longer reachable.

### D-27 A chunk budget is characters, and the ratio is measured

**Decision.** Chunk size stays a character budget. The chunker converts tokens to
characters once and counts characters; no tokenizer runs in the chunking path. What
changes is that the conversion ratio is now measured per model rather than assumed to be 4.

**Why not a real tokenizer.** Exactness would mean a vocabulary per model, versioned, for
models pulled at runtime that may not exist yet. The only tokenizer guaranteed correct for
an arbitrary model is the one inside it, and asking it costs a round trip per chunk, tens
of thousands of times per index. Counting characters is free.

**Why measuring is not the same as assuming.** Ollama returns `prompt_eval_count` on an
embed call, so the model's own tokenizer can be asked once and the answer kept. Measured
here: `nomic-embed-text` 2.82 characters per token, `embeddinggemma` 3.80,
`mxbai-embed-large` 2.82. Two of the three are well below 4, so a "768 token" chunk was
nearer 1,090 tokens, and the figure shown in the UI was wrong by 40% in the direction that
causes truncation.

**Consequence.** The probe reports the ratio and the Models screen shows it. The chunker
still divides by 4: using the measured ratio there changes every chunk boundary and
invalidates every index, so it is a migration rather than a fix, and belongs behind its own
decision.

**Amended by [D-31](#d-31-a-chunk-is-an-index-entry-and-the-model-decides-how-big-it-can-be).** That decision is
this one, and it went the other way: rather than chunk by the measured ratio, the ratio
stops deciding the size at all. The provider's refusal does, which costs about 350 ms
against the six seconds a file the measurement costs. The ratio remains worth reporting;
it is no longer worth chunking by.

**Amended in the shipped chunker.** The chunker does divide by the measured ratio. For a model
that has been measured, `ChunkSetOptions.Options` converts the configured size to characters
with that model's ratio and caps the size at 90% of the model's context (`CodeChunker.ContextShare`);
an unmeasured model uses 4. The ratio does not make the size exact, so the provider's refusal
that D-31 describes still splits a chunk the model will not read.

---

### D-28 An admin password and scoped API keys

**Status.** Accepted and implemented, 2026-09-19.

**Decision.** Tenancy goes. One admin password authenticates the UI and is the only route to
the `admin` scope. API keys authenticate agents, carry `search` and optionally `ingest`, and
are mapped to corpora in the UI through a `TokenCorpus` join table where no rows means every
corpus. The mapping is read per request rather than cached into the principal, whose
60-second TTL would otherwise decide how stale a scope change could be. A key that should
reach nothing is revoked, not mapped to an empty set. `X-Dexicon-Tenant` goes, and no header
replaces it.

**Amended by** [D-42](#d-42-whether-a-key-reaches-every-corpus-is-a-setting-on-the-key) (2026-10-11): every
corpus is a setting on the key and is no longer read from the absence of rows, and a key can be restricted to nothing.

**Why.** The tenant did two things: it was the isolation boundary [07](07-auth.md)
describes, and it was how several agents were to share one endpoint and see different
material, chosen by header. The second never worked: `ApiToken.TenantId` is a single column,
so `X-Dexicon-Tenant` can only agree with the token or return 400. The first is a boundary
this tool does not have, since anyone reaching the Qdrant port or the data volume reads
everything regardless, which [07](07-auth.md) says in its opening paragraph.

A corpus-selecting header would have worked, and the choice between it and a server-side
mapping is about where the control lives. A header sits on the far side of the connection, in
as many copies as there are agents, on whatever machines those agents run on, and changing it
costs a reconnect on the clients [12](12-clients.md) lists, though that varies by client. A
mapping sits in one place, next to the corpora it names, and changes while everything is
running. What an agent should see changes more often than how it connects, so it belongs
where it is cheapest to change.

That trade has a real cost on the other side: a header in a client's configuration file is in
version control, and a catalogue row is not. Editing a mapping is an authenticated request
like any other and lands on the audit line [07](07-auth.md) describes, but a log is
not a diff and cannot be replayed onto a fresh machine.

A key is already a stable, authenticated, per-agent identifier that the client never has to
be told about twice, which makes it the thing to hang the mapping on. Tick a corpus in the
UI, and the next `list_corpora` reflects it.

**Scopes.** No key issued in the UI can carry `admin`. Of the four endpoints that required
`ingest`, three are document-library actions that the UI performs and move to `admin`, which
leaves `ingest` meaning one thing: this key may reindex the corpora it is mapped to, as
`POST /api/corpora/{id}/reindex` or the MCP tool `index_refresh`. It is off unless ticked. No
long-lived administrative credential then sits in an agent's configuration. This closes Q4.

**Revised 2026-10-01: `ingest` keeps the document endpoints.** The three document endpoints
(`POST /api/corpora/{id}/documents`, `.../documents/attach` and `DELETE .../documents/{fileId}`)
require `ingest`, and are to stay there. Keeping ingestion an admin concern was a short-term
stance while other functionality came first; automation from an agent for setup and ingestion is
wanted, as long as it can be configured and controlled. So a key holding `ingest` may upload,
attach and detach documents, as well as queue a reindex, and the Access page says so. The
controls are what a key already has: its scopes, which corpora it reaches, the audit line, and
what [D-36](#d-36-a-configure-scope-agents-set-up-what-is-indexed) withholds. Detaching removes a
document from a corpus with no human step, which a proposal-and-approval flow would put back
where it is wanted.

**The password itself.** Seeded from `DEXICON__ADMIN__PASSWORD`, or generated and logged
once on first run where that is blank, which is what `DEXICON__BOOTSTRAP__TOKEN` already does.
It is stored hashed in the catalogue rather than read from the environment on each request, so
it can be changed in the UI without a restart.

**Amended:** no screen or endpoint changes the password. A `DEXICON__ADMIN__PASSWORD` value
is written to the catalogue on every start, so changing the variable and restarting is the way
to change it, and the way back in after a forgotten one.

Failed attempts are throttled by a delay that doubles and is capped, counted globally rather
than per caller: there is one password, so there is one thing to guess, and in a single
container every caller arrives from the same gateway address anyway. A delay and not a
lockout, because with one shared credential a lockout is a denial of service that anyone able
to reach the port can inflict on the owner. The counter resets on success and lives in the
`IMemoryCache` the auth middleware already holds principals in, so a restart clears it, and a
restart needs host access that defeats this model regardless ([07](07-auth.md)). Key
authentication is not throttled: a 32-byte secret is not guessable, and throttling it would
let anyone degrade agent traffic by presenting bad bearers.

**Amended 2026-12-26:** one password attempt is checked at a time. The delay alone did not
separate attempts sent together: they waited it at the same moment and were all checked.
Another attempt waits for its turn and is refused with 429, without being counted, when the
wait runs out. The wait is set by `DEXICON__ADMIN__SIGNINWAITSECONDS` and defaults to 35 s,
above the delay's cap, so that one attempt ahead never gets the owner refused. A queue with no
limit on the wait was rejected, because a burst of N attempts would put the owner N delays
back. The accepted cost is that a caller who keeps sending attempts can have the owner refused for as
long as they continue, which the delay alone never did. The counter has its own in-memory
cache, separate from the one the middleware holds principals in, so revoking a key does not
clear it.

**The MCP surface varies by key.** A key without `ingest` is not shown `index_refresh`,
rather than being refused when it calls it: an agent that can see a tool will call it, spend
a turn on the error, and sometimes retry. `McpRequestFilters.ListToolsFilters` in SDK 2.2.0
wraps the list-tools pipeline and can modify its response, and `tools/list` carries the
bearer like every other request, so the principal is available when the list is built.

**What it removes.** `Tenant`, `/api/tenants`, the Tenants panel, and
`DEXICON__BOOTSTRAP__TENANT`. `Corpus.TenantId` and the `(TenantId, Name)` unique index,
making corpus names globally unique, which is what an agent passing `corpus: ["books"]`
already assumes. Today that assumption is wrong in a way nothing reports: `VisibleAsync`
concatenates owned corpora ahead of shared ones and `ResolveReadableAsync` takes the first
name match, so a tenant that owns `books` and is also granted someone else's `books` reaches
only its own, and the shared one has no name that addresses it. `CorpusVisibility` and
`CorpusGrant`, 27 references across five files under `src/` excluding migrations, plus the
tests and the Access page that read them. The ownership branch of `ResolveWritableAsync`.
`CorpusSummary.TenantId`, `.Owned` and `.Visibility`, with the `viewerTenant` parameter
threaded through `Summarise` to compute `Owned`. The `tenant_id` Qdrant payload field,
written on every point and read nowhere, which
[D-04](#d-04-corpus-as-the-qdrant-tenant-key) already records as a plain field.

**Rejected.** A corpus-selecting header, `X-Dexicon-Corpus` (works, and every change to what
an agent reaches costs a client restart, which is the requirement). An identity or session
header that the UI maps to corpora (the header is not authenticated, so anyone holding the
key can claim any identity, making it a label rather than a control, and it still has to be
configured in the client once). A named mapping that several keys point at, which is a shelf
(an entity and two join tables to hold a list that each key can hold directly; additive
later, and worth adding when keys start being kept in sync by hand). Keeping tenancy and
deleting the header (about thirty lines and a documentation pass, and it leaves the
requirement unmet). Binding a token to several tenants, which
[D-10](#d-10-static-tokens-and-a-tenant-header) already describes (the same join table for a
smaller change, but a tenant is also the write owner, so such a token writes in one tenant
and not another). A global read-only-MCP setting in the UI (one switch cannot express a
read-only research agent alongside a maintenance agent that may refresh, and it duplicates a
control the key already carries). A cookie session for the password (reintroduces the CSRF
surface that a bearer in `sessionStorage` does not have). No default scope at all, with every
call naming its corpus and `list_corpora` returning everything (needs no mapping and no
header, and gives an agent both a longer tool result on every turn and nothing to fall back
on when it omits the argument). Mapping keys to chunk sets rather than corpora (`corpus:set`
already names a set per call and an unqualified name already means the default set, so this
would duplicate that while forcing default-set resolution to consult the mapping too; a key
pinned to one embedding is better expressed as a flag on the mapping row).

**Assumes.** That what an agent should see changes more often than how that agent connects.
That is the whole case for a server-side mapping over a header, and it is an observation
about how the tool gets used rather than a measurement. If a key turns out to be mapped once
and never edited, a header would have been sufficient and cheaper.

It also assumes a key per agent. Two agents sharing one key share its mapping and cannot be
given different material, so the UI has to make issuing a key the obvious thing to do when
adding an agent rather than an administrative chore.

**Cost, accepted.** A password is the first credential here that a human chooses, so it is
the first that can be guessed. PBKDF2 at 600k iterations and the throttle above are what
stand in the way, and what remains is that someone able to reach the port can hold the delay
at its cap and make the owner wait that long to sign in. [07](07-auth.md) defers rate
limiting per token as something to add when someone reports a problem; that stays true of
keys and stops being true of the password.

A key set to every corpus reads every corpus, and a leaked key reads whatever it is mapped to,
where tenancy confined a leak to one tenant. For one operator on one machine that is the
right trade, and the mapping is the mitigation when it stops being. Writes lose their owner:
`ingest` alone governs reindexing. `POST /api/corpora/{id}/documents` stops being reachable
with a key, so a script that uploads needs the admin session. The **Revised 2026-10-01**
paragraph above reverses this: a key holding `ingest` uploads and attaches documents, and
[D-40](#d-40-detaching-a-document-has-a-scope-of-its-own) moved detaching to `destroy`.

**Consequence.** The corpus mapping is live and the tool list is not. The transport is
stateless ([D-12](#d-12-stateless-streamable-http-mcp-2026-07-28)), with no session id and no
server-to-client calls, so there is no `notifications/tools/list_changed` to send and a
client lists on connect and caches. Ticking a corpus lands on the next call; ticking `ingest`
lands when the client reconnects, and the UI has to say so or the difference reads as a
defect. `ListToolsResult` carries `CacheScope` and `TimeToLive` in SDK 2.2.0, which would
narrow that window if clients honour them, untested here.

The password uses the same PBKDF2-HMAC-SHA256 at 600k iterations that tokens use, and is
exchanged for a short-lived admin-scoped bearer held in `sessionStorage`, so the SPA keeps
the bearer model it has and gains no cookie. [07](07-auth.md) stops being about
tenancy. The three guards are unchanged, because enforcement is still the `corpus_id` filter,
the refusal to query on an empty scope, and `hnsw m=0`; they defend a smaller promise.
`TenantIsolationTests` keeps the unknown-corpus error, the empty-scope throw and the
unfiltered-query refusal, and loses its sharing cases.

**Revisit if.** Keys start being kept in sync by hand, which is when a named mapping earns
its entity. Or someone shares an endpoint across a team and wants a corpus only its owner can
reindex, which is the protection this gives up. Or a deployment has to be reproducible from
configuration, on a fresh machine or from a compose file, at which point a mapping that exists
only as catalogue rows is the wrong side of the trade above and wants an export or a
declarative form.

**Supersedes** [D-10](#d-10-static-tokens-and-a-tenant-header) in part: the credential format
and its storage stand, the tenant binding and `X-Dexicon-Tenant` do not. **Amends**
[D-04](#d-04-corpus-as-the-qdrant-tenant-key): `corpus_id` remains the `is_tenant` key, and
the `tenant_id` payload field goes. **Amends** [D-11](#d-11-five-mcp-tools): five tools, four
of which every key sees.

**Amended by** [D-36](#d-36-a-configure-scope-agents-set-up-what-is-indexed) (2026-09-30): a
key can also carry `configure`, and its scopes can be changed after issue. `admin` stays the
password's alone.

**Amended by** [D-39](#d-39-agents-ask-for-removals-and-a-person-decides) (2026-10-08): a key can
also carry `propose`, to ask for a removal that a person decides. `admin` stays the password's alone.

**Amended by** [D-40](#d-40-detaching-a-document-has-a-scope-of-its-own) (2026-10-08): detaching a
document needs `destroy` and no longer `ingest`. A key that held `ingest` when the migration ran was
given `destroy` once, so none of them stopped being able to.

---

### D-29 An integration document, and retrieval in one call

**Decision.** The REST surface gains a second OpenAPI document, `integration`, describing a
named subset: `POST /api/search`, `POST /api/context`, `GET /api/corpora`,
`GET /api/corpora/{nameOrId}`, `POST /api/corpora/{nameOrId}/reindex`, `GET /api/jobs` and
`GET /api/jobs/{id}`. `Dexicon.json` goes on describing everything and goes on generating
the web client. `POST /api/context` is new: one call returning an assembled, cited passage
for a query, budgeted in characters. Outbound webhooks are rejected.

**Why a second document.** [02](02-architecture.md) describes the REST API as serving the
SPA, and that description is the only thing that makes it internal: `/api/search` already
takes the same `dex_` bearer, the same `search` scope and the same per-corpus mapping as
MCP. What the current document cannot carry is a stability promise, because it also
describes `/api/workspaces`, the model probe, pull and delete, `/api/session` and the SSE
stream, which are the admin screens' own plumbing. Publishing it whole as an integration
contract commits the project to the shape of the UI. A subset is a promise that can be
kept, and it carries its own version.

**Mechanism.** `AddOpenApi("integration")` alongside the default registration, with
`WithGroupName` on the endpoints that belong to it. Build-time generation writes
`clients/web-ui/Dexicon_integration.json` beside `Dexicon.json`: a document not named `v1`
takes the suffix. The staleness check in `ci.yml` names `Dexicon.json` by path and has to
name both, or the second document drifts without failing anything.

**Why a context endpoint.** `search_index` and `/api/search` are shaped for a caller with
an agent loop: ranked hits, a character cap per hit, and a second call to `get_context`
when a hit needs its surroundings. A hook, a CI step or a shell script has no loop.
Assembling a passage from those two today costs a round trip per hit and repeats
client-side the de-overlapping the server already does in `DexiconTools.Stitch`, including
its disclosure of gaps as `… lines N-M not indexed …`. One call returns the passage, its
citations, and what it had to leave out.

**Why characters, not tokens.** No tokenizer ships
([D-16](#d-16-approximate-token-counting),
[D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured)), and the consumer's
model is not the embedding model, so a `maxTokens` parameter would be an estimate in the
shape of a budget. The request takes `maxChars`; the response reports `usedChars`,
`truncated` and how many hits were dropped. `degraded` is carried through from the search
result, so a script about to paste keyword-fallback text into a prompt can tell that is
what it holds.

**Why not a sixth MCP tool.** [D-11](#d-11-five-mcp-tools). An agent already has
`search_index` and `get_context`, and a tool definition is context every agent pays for on
every turn, including the ones that would never call this.

**Rejected.** Outbound webhooks: an operator-supplied URL POSTed to from inside the
container is an SSRF path, and it brings signing, retry and a dead-letter story for a
question `/api/events` and `GET /api/jobs` already answer for any caller that can hold a
connection or poll. If polling proves too slow, the cheaper answer is a `wait` parameter on
reindex returning the terminal job state. A separate port or process for the integration
API ([D-01](#d-01-single-container) stands; a second listener adds a boundary that does not
exist here). `maxTokens` (above). Promoting the whole REST surface to a contract (above).

**As built.** `POST /api/context`, and `Dexicon_integration.json` generated beside
`Dexicon.json` in `clients/web-ui`. Both documents come from one build and carry the same
`major.minor`; CI checks both against the code. Assembly is a pure function over ranked
hits, so the budget arithmetic is tested without a vector store, and `Stitch` moved from
the MCP tool class into `Core/Search/Passage` where its four callers can reach it.

One detail is not obvious and cost a regression in the making: giving an endpoint a group
name removes it from every OTHER document under the stock `ShouldInclude` rule, so the
full document, which the web client is generated from, would have lost search, corpora and
jobs the moment they were selected into the integration one. The full document now takes
every endpoint explicitly, and a test asserts that it still does.

**Resolved: the running instance serves the integration document, and only that one.**
The framework's template maps `MapOpenApi` in Development alone, "to minimize the risk of
exposing sensitive information and reduce the vulnerabilities in production", and the
OpenAPI documentation's own remedy where the document is wanted anyway is to apply an
authorization check. The objection recorded here was to exposing the surface
*anonymously*, and `DexiconAuthMiddleware` denies by default, so `/openapi/integration.json`
is behind a bearer without an entry being added anywhere. Authentication and no scope: a
contract is not data, and any key at all can already reach the endpoints it describes.

The full document stays build-time only. Its consumer is a code generator reading the
committed file, and it describes the workspace browser, the model endpoints and sign-in.
`/openapi/v1.json` is a 404 for every method, set by an explicit route: without it a HEAD for an
unpublished name is answered 405.

What the served copy adds over the committed one is the version of the instance actually
answering. An operator can be running an image older than the checkout a consumer
generated from, and nothing in the file says so.

**Amended 2026-09-19: the last block may be cut.** Whole chunks only meant a budget below
the smallest matching chunk returned nothing at all. Measured on this project's book corpus,
one query's smallest chunk was 2,109 characters, so budgets of 1,500 and 2,000 both came back
empty with ten hits behind them, which reads as "nothing matched". It also left the tail of
every budget unspent, when the opening of the next result is the cheapest way to see that a
variant exists.

The last block may now be cut. At most one, always last, never in the middle, and only when
at least 300 characters of it would show, below which a citation and two lines of prose cost
more to read than they return. The cut falls on a line boundary, because a chunk may be
rendered with its line numbers and half a line has the wrong one. The passage says
`… N characters of this chunk not shown …` in the same register as `Stitch`'s gap
disclosure, and the citation reports the lines actually present rather than the chunk's full
span, so a citation is never a claim about text the caller was not given.

`partialBlocks` on the response and `partial` with `omittedChars` on each citation carry it
as data. They are separate from `truncated`, which goes on meaning that hits were dropped: a
budget that lost results and one that shortened them are different things to know, and one
flag covering both could be acted on for neither. A chunk with no line break inside the
budget cannot be cut, so it is dropped as before and the note names the figure that would
have fitted.

**Revisit if.** A pipeline needs to create corpora rather than search and refresh them.
[D-28](#d-28-an-admin-password-and-scoped-api-keys) keeps `admin` off issuable keys, so that
case means the admin password in CI. The narrower answer would be a `manage` scope covering
corpus, source and chunk-set changes while key minting, the password and model management
stay with the password. Not decided here.

---

### D-30 Skills and hooks install with the client, under a dexicon prefix

**Decision.** `scripts/install-mcp.ps1` becomes the one entry point for everything Dexicon
writes into someone else's configuration: the MCP registration it already does, the agent
skill, and two hooks. It gains `-What skill|hooks|mcp|all`, an upgrade path and an
uninstall. Every artefact it writes is named `dexicon-`: the skill directory becomes
`skills/dexicon-search/`, and the hooks are `dexicon-corpora.sh` and `dexicon-context.sh`.
The two hooks are `SessionStart`, which announces the corpora, and `UserPromptSubmit`,
which retrieves a passage for the prompt. Both read their settings from one file the
installer writes. `PostToolUse` reindexing is rejected.

**Why the installer owns them.** The skill is written and good, and nothing installs it.
[12](12-clients.md) says to copy `skills/dexicon/SKILL.md` into `.claude/skills/` by hand,
the README does not mention it at all, and nothing can tell whether the copy in a given
directory is current. Connecting an agent gives it the tools; the skill is what makes it
reach for them, so an install path that stops at MCP registration delivers the half that
does nothing on its own.

**Why the prefix.** `~/.claude/skills/` and `~/.claude/hooks/` are shared namespaces owned
by the user, not by us. A bare `dexicon` skill is unambiguous only until someone installs a
second tool with the same idea, and the prefix makes uninstall a matter of naming what we
own rather than guessing. It is the settled convention among tools that install into these
directories; [rtk](https://github.com/rtk-ai/rtk) is one worked example.

**The directory name is the slash command.** A skill is user-invocable as `/<directory>`
unless its front matter says otherwise, so the rename moves `/dexicon` to `/dexicon-search`,
and that is the visible cost of the prefix. It also exposes something the skill does not
currently do: invoked directly it loads guidance written for the model to read, and then
stops. The installed skill takes an argument, so `/dexicon-search how are refresh tokens
revoked` runs the search and reports the hits, while the guidance stays where it is for the
model to pick up on its own. Neither `disable-model-invocation` nor `user-invocable` is set,
so both routes stay open.

**The hooks talk to a server, not a local binary.** Dexicon runs in a container, so a hook
speaks HTTP to the endpoints
[D-29](#d-29-an-integration-document-and-retrieval-in-one-call) published for exactly this
caller, `POST /api/context` and `GET /api/corpora`, and needs a bearer token to do it. Three
things follow. The token is a `search`-scoped key under
[D-28](#d-28-an-admin-password-and-scoped-api-keys), never the admin password, so a hook
cannot reindex or delete anything. It does not go in the hook script, which lives in a
directory the user reads and backs up. And the call costs real time: measured against this
project's own index of 15,213 chunks, `POST /api/context` returned in 738 ms warm, while a
cold search on the same instance took 5,028 ms.

**Configuration is one file, and it is the file that holds the token.** The installer writes
`~/.claude/dexicon-hooks.env`; both hooks source it, and it is the only thing either of them
reads. `DEXICON_URL`, `DEXICON_TOKEN` and a timeout cover the connection. `POST /api/context`
already takes the knobs worth turning, so the file names them after the fields rather than
inventing a second vocabulary: `DEXICON_CONTEXT_MAX_CHARS`, `DEXICON_CONTEXT_LIMIT`,
`DEXICON_CONTEXT_MODE`, `DEXICON_CONTEXT_NEIGHBOURS`, and `DEXICON_CONTEXT_CORPUS`, which
points the per-prompt hook at one corpus while the agent's own searches still reach
everything. An unset key is not sent at all, so the server's default applies and the hook
does not carry a second copy of it to drift from. Editing that file is the whole
configuration story: nothing to change inside a script the installer overwrites on upgrade.

**Amended 2026-09-26: where the file is read from.** At project scope the installer writes
the file into the project's `.claude`, while the hooks read `~/.claude`'s alone, so a
project install read the user's file or none, and did nothing without error. The hooks now
read the file in the `.claude` directory that holds their `hooks` directory first, and fall
back to `~/.claude/dexicon-hooks.env`; `DEXICON_HOOKS_ENV` overrides both. At project scope
that file, key included, sits inside a repository, and stays out of its version control.

**Why `SessionStart` is the safe one and `UserPromptSubmit` is opt-in.** `SessionStart`
fires once and lists corpora, which is a catalogue read with no embedding in it. It answers
the failure this project keeps hitting, an agent that does not search because it does not
know what is indexed, at a cost paid once per session. `UserPromptSubmit` fires on every
prompt and runs a hybrid search, so the cold figure above lands on the user's first message
of the day. It is worth having and it is not worth having on by default.

**Fail open, and never exit 2.** On `UserPromptSubmit`, exit code 2 blocks the prompt **and
erases it**, so a hook that failed loudly would destroy what the user typed because the
search index was unreachable. Every path exits 0: no `curl`, no `jq`, no configuration file,
a refused or timed-out request, a 401, malformed JSON. A short connect timeout is part of
the contract, not a nicety, because the failure being guarded against is a server that
accepts the connection and then does not answer. Plain stdout is added as context on both
events, so the hooks emit text and do not construct `hookSpecificOutput` themselves.

**Versioned artefacts.** Each installed file carries `# dexicon-hook-version: N` on its
second line, and the skill carries the same in its front matter, so the installer can tell
an old copy from a current one, and either of those from a file the user has edited and
wants left alone. Without it, upgrading means overwriting someone's changes or asking a
question the installer has no way to answer.

**Rejected.** `PostToolUse` reindexing after `Edit` and `Write`: the server already refreshes
on a schedule, so this narrows a staleness window rather than closing a gap, and it makes
every file the agent touches queue work on a machine that may be embedding already. A hook
that rewrites or denies a tool call: a search index that silently redirected `Grep` to
`search_index` would be answering a different question from the one asked, and the skill
already says when each is right. Bundling the token into the hook script. A configuration
file per hook, or settings edited inside the scripts. A bare `dexicon` skill name (above).
Shipping hooks for every client in [12](12-clients.md): the hook APIs differ per client and
each one is a maintenance commitment, so Claude Code first, and a second client only when
someone asks.

**As built.** Python, not shell. The entry said `dexicon-corpora.sh` and
`dexicon-context.sh`, following the shape hooks usually take; the first draft of those was
written, and on this machine it exited 0 and printed nothing, because `jq` is not installed
on a stock Windows box and the hook had just been told to fail quietly. A hook silent for a
missing dependency and silent for a genuine empty result cannot be told apart by the person
running it. The standard library does HTTP and JSON with nothing to install, `scripts/`
already ships four Python programs, and the quoting hazards of assembling JSON in shell go
with it. The files are `dexicon-corpora.py`, `dexicon-context.py` and a shared
`dexicon_hook_lib.py`, and every failure path now warns on stderr as well as exiting 0.

Two figures moved a default. The server's `maxChars` default of 8,000 returned 6,963
characters for one query, which is too much to put in front of every prompt, so the hook
sets 4,000 and says why it differs rather than inheriting. The entry's rule that an unset
key is not sent still holds for every other field. And nothing is truncated to fit: a budget
under the smallest matching chunk returns an empty passage, measured at 2,109 characters for
one query on the book corpus, with 1,500 and 2,000 both returning nothing. The server
already composes a note naming the figure that would have fitted, so the hook prints that
rather than inventing a worse one: on stderr when there is no passage, and into the model's
context when there is, since "still indexing; results are incomplete" is something the
reader needs.

`Get-Interpreter` runs each candidate rather than trusting `Get-Command`. Windows ships a
zero-byte `python3.exe` in WindowsApps that opens the Microsoft Store when no Python is
installed, and `Get-Command` finds it either way, which would install a hook that cannot
start.

**Revisit if.** The `UserPromptSubmit` hook proves useful enough to default on, which needs
a relevance floor Dexicon does not currently expose: `POST /api/context` reports `usedChars`,
`truncated` and `droppedHits`, and a fused `score` on each citation, but no threshold, so a
hook cannot yet tell a good passage from the best of a bad set. A fused DBSF score is
comparable within one search and not across searches ([D-06](#d-06-score-fusion-server-side)),
so the figure would have to be chosen and measured the way the chunk ratio was in
[D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured). A `minScore` parameter
is the smaller change that would make the default defensible (as of 0.7.1 the endpoint has none).

---

### D-31 A chunk is an index entry, and the model decides how big it can be

**Decision.** A chunk stops being the unit a search returns and becomes the unit a search
*finds*: a locator into a document. What a caller reads is assembled from the document
around the hit, at whatever width the caller asks for, which is what `get_context` and
`POST /api/context` already do.

Sizing follows from that. Splitting starts from the whole document and subdivides at a
boundary whenever the provider refuses the input, until every piece is accepted. The model
decides the size, so nothing predicts it. A smaller target may be configured, and then the
recursion is only the guarantee behind it. `TextDensity` is deleted and `CharsPerToken`
stops being load-bearing. Amends [D-16](#d-16-approximate-token-counting) and
[D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured).

**Status.** The locator half is implemented. The self-sizing default is not: chunks are cut at
the configured target, and a chunk the provider refuses is split in two (see the amendment by
measurement below). `TextDensity` is deleted. The per-model ratio still converts the configured
size to characters ([D-27](#d-27-a-chunk-budget-is-characters-and-the-ratio-is-measured)), so
`CharsPerToken` is still read by the chunker.

**What was actually wrong.** The chunk budget is defined in tokens and enforced in
characters, and everything built on that conversion leaks. One index run logged 212
truncation warnings across 74 files, 146 of them in `books`. A truncated embedding is not a
short vector: it is a vector for the opening of a chunk, stored as the vector for the whole
chunk, so the tail is unreachable by meaning and nothing downstream can tell.

The conversion cannot be made exact from this side. Ollama has no tokenize endpoint;
`/api/embed` returns vectors and an aggregate `prompt_eval_count` and nothing per token, so
token boundaries are not observable. A local tokenizer would be exact only if it matched the
model actually loaded, which cannot be shown: a re-pull at a different quantisation or a
provider-side template breaks it silently, and that is worse than a ratio, because a ratio
announces itself as an approximation. It also couples the index to a tokenizer, which is the
downside a book in the indexed library names for token-based chunking: change the tokenizer and reindex.

**The refusal is the measurement, and it is nearly free.** `EmbeddingService` already sets
`truncate: false` so the provider refuses rather than silently shortening. Measured against
this project's own instance:

| input | outcome | time |
|---|---|---|
| 2,000 chars | accepted | 1,429 ms |
| 8,000 chars | accepted | 4,540 ms |
| 20,000 chars | refused | 356 ms |
| 200,000 chars | refused | 449 ms |
| 600,000 chars | refused | 1,071 ms |

A refusal costs about 350 ms and is flat in input size, because the length is checked before
any work is done. Rejecting a whole book costs less than embedding one chunk of it. Walking
a 400,000-character document down to accepted pieces is about six levels, so a couple of
seconds of refusals against minutes of embedding.

Set against that, `TextDensity` embeds three 3,000-character windows per file to estimate a
ratio, which is roughly six seconds a file, or about twenty minutes across the 189 files in
`books` on a full reindex. It spends that to approximate what a 350 ms refusal reports
exactly, and it still let 146 truncations through in the same corpus. The preventive
mechanism costs more than the failure it prevents.

**Why the chunk was the wrong unit to tune.** The retrieval benchmark measures "the rank of
the file that should answer each query... not relevance or passage quality". Its best single
configuration on documents was `embeddinggemma` at 256 tokens, and that result was set aside
twice: "smaller chunks flatter this metric: a file split finer has more chances to land one
chunk in the top ten."

That is only flattery if the chunk is what the caller receives, which makes file rank a
proxy for passage quality. If the chunk is a locator, landing one in the top ten is not a
proxy for the job, it is the job, and the measurement was answering the right question all
along. The same data then says small locators are better, and the reason to discount it was
the assumption this entry removes.

**What the size is for.** Locator precision, not capacity. A small chunk points at a
narrower part of a document, and nothing about it needs to approach a context limit, so the
whole class of overflow stops being reachable in normal operation rather than being guarded
against. Chunk boundaries also stop being load-bearing for what a caller reads, because the
passage is reassembled around the hit either way. They remain how the text is stored and
what a reindex is diffed against.

**The default is self-sizing.** With no configured target, indexing starts from the document
and subdivides on refusal until every piece is accepted. This needs no knowledge of the
model, no ratio, no probe and no configuration, and it is correct against a model nobody has
told it about. A configured target, expected to be small, is a preference for locator
precision; the recursion sits behind it as the guarantee that a wrong target degrades into
smaller pieces rather than into truncated vectors.

**Rejected.** Shipping a tokenizer: unprovable parity, and it couples the index to the
tokenizer. More sample windows in `TextDensity`: a smaller residual on the same class of
error, at a cost already larger than the error. A feedback loop correcting the ratio from
`prompt_eval_count`: still a prediction, still a second mechanism for a number the refusal
settles, and it cannot act until after the chunk it would have sized. A fixed fraction of
the context as a ceiling: the same prediction with a margin on it. Keeping `TextDensity`
beside the recursion: two mechanisms for one decision is how the next inconsistency arrives.

**Consequences.** Chunk boundaries move, so every corpus re-chunks and re-embeds once,
the same cost as an extractor version bump. That happens because `CodeChunker.Version` goes
to 8, not on its own: the per-file ratio narrowed the cut but was computed after the
fingerprint and never entered it, so the key for a file whose density differed from its
model's average is identical before and after. Without the bump those files, which were
most of them, would be skipped as unchanged and keep chunks no code path can produce.

Two claims here were not measured when this was written. The first is now, and it did not
survive; see the amendment below. The second stands open: there is a floor on smallness
where a chunk carries too little meaning to embed distinctively, 256 tokens is
demonstrated, and below that is untested.

**Amended by measurement, 2026-09-20.** The experiment below was run
(`scripts/bench/passages.py`): 55 queries over the `docs` corpus, each carrying a short
literal from the document that answers it, scoring whether the text handed back contains
it. Both arms answer the same query at the same realised length, because an assembled
passage wins on recall for free if it is allowed to be larger.

Both halves now have a figure, and the first attempt at this amendment got the second one wrong: it reported a defect in the assembler as a result about assembly.

**The locator half holds.** Scored on what the caller reads rather than on file rank, a
small chunk is better, and the margin is where the budget is tight. The passage arm with
no neighbours, which is what `POST /api/context` returns by default:

| budget | 256 tokens | 768 tokens |
|---|---|---|
| 1,500 characters | **0.491** | 0.309 |
| 6,000 characters | **0.600** | 0.582 |

That is the result this entry argued was being discounted for the wrong reason, holding up
under the metric it said to use. It converges at a wide budget, where there is room for
several whole 768-token chunks and the size stops deciding what fits.

**Widening the passage was recorded as refuted, and that run was measuring a defect.**
It reported recall collapsing from 0.527 to 0.073 as soon as neighbours were asked for. A
block too large for the remaining budget is cut down to one piece, and `ContextAssembler`
took the lowest chunk index rather than the hit's own, so with neighbours it returned the
chunk furthest BEFORE the match: a top hit at lines 122-165 came back as lines 1-30. The
matched line was absent from 43 of 55 queries at two neighbours and from none at zero,
which is the whole of the collapse.

Rerun after the fix, the same sweep says something different, and not what the first
version of this retraction said either. At 256 tokens with no overlap, passage arm:

| budget | no neighbours | two | five |
|---|---|---|---|
| 1,500 characters | **0.491** | 0.418 | 0.418 |
| 6,000 characters | 0.600 | **0.636** | 0.455 |

So widening costs at a tight budget and pays at a wide one. 0.636 is the best figure
anywhere in the sweep, and at that setting the passage arm beats the chunks arm at the
same realised length (0.636 against 0.564), which is the only place in thirty rows where
the two come apart in the passage's favour. At five neighbours it falls away again: past
some width the budget is spent on one document's surroundings rather than on other
documents.

"Worse at every size and every budget" is therefore refuted by its own corrected
measurement. What replaces it is narrower: neighbour expansion is worth about two chunks
either side, and only when the budget can hold them.

This is still not the experiment this entry asks for. What was tested is chunk-neighbour
expansion inside one shared budget; what the entry proposes is that the chunk is an entry
point and the caller reads the passage out of the whole document. Until recently that
could not be tried at all: the only copy of a workspace file's extracted text was its
chunk payloads, so there was no document to read a window from. `file_texts` gives one,
and `get_context` reads it, taking the caller's line range out of the document rather than
the chunks overlapping it. `POST /api/context`, which the benchmark's passage arm calls,
still expanded by chunk neighbours when this was measured; since 2026-09-21 it takes the text from the
document where one exists, and the span from the chunk neighbours.

**Overlap earns nothing at 256 tokens.** Swept alongside, passage arm with no
neighbours: 256 with no overlap beats 256 with the shipped 100 at both budgets, 0.491
against 0.418 at 1,500 and 0.600 against 0.564 at 6,000. It costs a chunk count, vectors
and embedding time, and returns nothing measurable.

At 768 the picture is less clean: overlap 100 edges ahead of none at a wide budget, 0.600
against 0.582, but half-overlap is worse than either, 0.473, and 768 is not the size this
entry recommends. Nothing here argues for carrying more overlap at the size that shipped.

**What the evidence does not cover.** One corpus of 16 documents and 55 queries, on one
model. Containment is a floor and not a quality score: text holding the answer can still be
padded with noise and this does not say so. The self-sizing default this entry describes
(starting from the whole document and subdividing on refusal) was never implemented and
therefore was not tested; what shipped is the configured target with the refusal behind it.
And the ground truth is authored, which is its weakest point: 15 of the 55 spans were
unique and still identified the wrong fact until review and a full re-read caught them.

**Revisit if.** Reading the passage out of the document, rather than out of the chunks
either side of the hit, still awaits its experiment: `/api/context` has assembled that way since
2026-09-21, and no scored result of it is recorded. The neighbour result above suggests where to
look, since two chunks either side already pays at a wide budget. A larger or more varied
corpus could also move the size result, which rests on 55 questions over 16 documents.

---

### D-32 Discovery is its own pass, and does not queue behind indexing

**Decision.** Walking a corpus and indexing it become separate pieces of work. A sweep
resolves the source's filters, walks the tree, applies source shadowing and writes the
file inventory, then stops: nothing is extracted, chunked or embedded. It runs on its own
lane, so a sweep of one corpus does not wait for another corpus to finish indexing. A file
that has been swept and not yet indexed is `Pending`, and a corpus reports that count
beside its indexed one rather than folding the two together.

**Why.** A corpus added while another was indexing read as empty. A newly added source
repository showed "0 files, 0 chunks, never indexed" with a valid source and 109 entries
visible under it, because its job sat behind a reindex of roughly 1,800 PDFs on a queue
that ran one job at a time. Nothing was broken and nothing said so: the only way to learn
what a corpus contains was to wait for the expensive work to reach it.

That queue now runs several jobs at once (`MaxConcurrentCorpora`), which removes the
waiting this entry was written about but not the reason for the entry: discovery is
cheap, indexing is not, and a corpus should report what it holds without an embedding
pass having to reach it.

The lane is a work type rather than a second queue since
[D-33](#d-33-one-queue-one-pool-a-concurrency-per-work-type): a sweep carries its own
concurrency and is dispatched when its corpus is idle. What this entry argues for is
unchanged, and the "rejected" note below about a `JobKind` on the existing queue is the
reasoning of the time, when that queue had one reader.

The two costs are not comparable. Statting all 1,804 files of that library through the
container's 9p mount takes 2.08s, against 773ms to extract one ordinary 204 KB PDF from it
and 13.4s for an intact 84 MB one, before anything is embedded. Discovery is the half that
answers "what is in here", and it is far cheaper than the half it waits behind.

Cheaper is the claim, not fast. The first sweep of a real code repository took 6m37s: the
tree was 240,704 files because it carries `.git`, `node_modules` and a database's data
directory, and `WorkspaceWalker` descends into every directory and filters the files
afterwards rather than pruning as it goes. Indexing that same tree is still far worse, so
the ordering this entry argues for holds, but a sweep is not reliably seconds and nothing
downstream may assume it is.

That walk now prunes: a directory the filters exclude is skipped rather than descended into
and thrown away. Measured on the same repository, 99.4s becomes 13.9s for an identical
result, 27,001 files kept and 22 skipped either way, and indexing gains the same because
both passes share the walk. It is conditional on negation, because a rule set that
re-includes something beneath an excluded directory makes skipping it a silent loss rather
than an optimisation, and that repository carries exactly such a rule.

Most of the seam is already cut. `IndexedFile` is the inventory and belongs to a source;
`FileChunkState` is per file and chunk set and carries the status, a split the entity
already documents. `FileStatus.Pending` is commented "discovered, not yet chunked".
`Track` writes both rows. `WorkspaceWalker.Walk` and `SourceScope.ShadowedPrefixes` have
no indexing in them. `pendingCount` is already computed by the corpus endpoint and already
rendered by `ChunkSets.tsx`. What is missing is a caller that stops after the walk, and a
lane for it to run on.

**Status.** Accepted and implemented, 2026-09-20. `CorpusSweeper` is the caller that stops after the walk,
and [D-33](#d-33-one-queue-one-pool-a-concurrency-per-work-type) gave it its lane
(`MaxConcurrentSweeps`).

**Rejected.** A new `JobKind` on the existing queue. `IndexJobQueue` is one channel with a
single reader, so a discovery job would wait behind precisely the work it exists to get in
front of: correct, and useless.

Redefining `fileCount` to include pending files. It counts `Indexed` today and every
display reads it that way, next to a chunk count. Widening it silently changes what the
number means on every screen, and the separate count the UI can already render says the
same thing without the ambiguity.

Sweeping a corpus while that same corpus is indexing. Both write `IndexedFile` rows for
the same source, and the reconcile phase deletes rows for files that have gone. Two
writers with deletion on one side is a race for no benefit, since the indexing pass is
walking the tree anyway.

Excluding them needs a claim, not a look. `CorpusState.Indexing` is set inside `RunAsync`,
after the job has been taken off the queue, so a sweep that reads the state and then starts
can be overtaken by an index job that starts in the gap, and both write. The exclusion is
therefore an atomic per-corpus claim: whichever pass takes it runs, the other does not, and
taking it is one conditional write rather than a read followed by a write. If that claim
carries an expiry so a crashed holder cannot block the corpus forever, the expiry has to
exceed the longest legitimate hold, which for indexing is hours on a library this size. An
expiry chosen for how long a sweep takes would release the claim under a running index
job, which is the failure it was added to prevent.

The claim is advisory rather than a fence, and the difference is worth naming. Loss is
noticed on the next renewal, so a holder stalled past its own expiry can still begin a
write before it finds out, and nothing at the write checks who holds the corpus. Fencing
properly means a generation on the claim, carried into every catalogue and vector write and
enforced there, which is a change to the whole write path. It is left advisory because of
what the passes do: one process, a window bounded by the renewal interval, and a sweep that
only adds rows and never overwrites a status, so an overlap produces a row the indexer was
going to write anyway. A pass that deletes or rewrites under the claim ends that reasoning
and needs the fence.

**Consequences.** Two things have to be settled before this lands rather than discovered
during it.

The catalogue is SQLite, opened as `Data Source=…;Cache=Shared`. What that produces was
measured rather than read off the connection string, because the two obvious readings of
it are both wrong.

A database created by that string reports `journal_mode=delete` and `busy_timeout=0`. This
machine's catalogue is in WAL anyway: bytes 18 and 19 of its header both read 2. Journal
mode is persistent once set, so this file carries it and nothing in the startup path
establishes it. A fresh deployment therefore gets rollback journalling, where readers block
writers as well, and behaves differently under a concurrent sweep from the machine the
feature was designed on.

`busy_timeout=0` does not mean the second writer is refused at once, and ordinary
contention is not visible at all. Microsoft.Data.Sqlite retries a busy database for the
command timeout, 30s by default, so a lock held for 500ms, which is the shape of a batched
`SaveChanges`, is waited out in about 600ms with or without any of these settings.

What the settings decide is the behaviour at the two ends of that. Above the command
timeout the write fails, and `Cache=Shared` decides how: measured against a lock held
longer than the caller would wait, a shared-cache connection fails with `SQLITE_LOCKED`,
which no busy timeout can serve, where a private-cache one fails with `SQLITE_BUSY`, which
one can. Below the ceiling, a busy timeout makes the wait a block inside SQLite instead of
a retry loop in the provider. So `Cache=Shared` goes, having arrived with the walking
skeleton with nothing depending on it, and both pragmas are set per connection because
neither can be expressed in a connection string.

The journal mode and the busy timeout are a prerequisite: the sweep does not land before
them. The timeout is a ceiling on how long a caller will wait, not a prediction of how long
a write takes, so it is not sized against any job. It matches the provider's own command
timeout, so neither gives up while the other is still willing to wait. Keeping any single
hold short is the sweep's own job, through batched transactions, and belongs with it.

Indexing stays the only pass that removes anything, and the reason is not symmetry.
Deleting a file that has vanished means deleting its vectors from every set's collection,
and the `IndexedFile` row can only go once the last set has let go of it, which is what
`CorpusIndexer` already threads carefully. A sweep knows nothing about collections and
touches none, so a sweep that removed rows would strand the vectors those rows named. A
sweep only ever adds.

There is no exemption for rows that look empty. `Pending` is not evidence
that a file has no vectors: the upsert runs before the status is set to `Indexed`, and the
save is throttled to about a second, so a crash between them leaves a durable `Pending`
beside vectors that exist. A sweep deleting on that reading would strand exactly what the
rule above exists to protect. Absent and unobserved arrive identically here, and the
ambiguous one must not drive a delete.

The cost is that a corpus which is only ever swept keeps rows for files that have since
gone, including ones that were never indexed at all. Clearing them is per set, not one
event: each set's pass removes its own state, and the shared `IndexedFile` row goes only
once the last set has let go, so a corpus carrying two sets needs an index run of both
before the row disappears. That is the path every corpus is on anyway.

What remains is that a swept-but-unindexed corpus over-reports: it lists files that have
since disappeared until an indexing pass for each set has removed them. That is the
accepted cost and it is the safe direction to be wrong in, because an inventory briefly
too large is a display problem, while one too small hides files that are really there.

The inventory is one row per file and the status is one row per file and chunk set, so a
sweep of a corpus carrying two sets writes two `Pending` rows for everything it finds.
`StatesFor` backfills those during indexing today, which is how a set added to a corpus
full of documents comes to have rows at all. Whether adding a set now triggers a sweep, or
indexing keeps that job, is the same question as reconcile in a different place: one writer
or two.

**Revisit if.** The sweep grows expensive enough to need its own progress and
cancellation. A tree of a million files is a different problem from 1,804, and at that
size discovery stops being the cheap half.

---

### D-33 One queue, one pool, a concurrency per work type

**Decision.** Every piece of background work goes on one queue and is run by one pool of
workers. An item carries its type, its corpus and the key its handler needs: a job id for
indexing and rebuilding, a corpus id for a sweep. Dispatch has one rule: take the first
pending item whose type has a free slot and whose corpus has nothing running.

Each type carries its own limit, configured beside the others:
`MaxConcurrentSweeps` (2), `MaxConcurrentCorpora` (4) for incremental indexing, and
`MaxConcurrentRebuilds` (1). The pool runs their sum. Adding a kind of work is adding a
value to the enum and a limit beside it.

**Why.** [D-32](#d-32-discovery-is-its-own-pass-and-does-not-queue-behind-indexing) gave
discovery its own lane by giving it its own queue and its own reader. That delivered what
it was for, and left two schedulers whose limits could not see each other: the sweep
reader knew nothing of how many index workers were already embedding, and neither could
express that a rebuild costs more than a refresh of a tree where nothing changed.

The busy-corpus case is the clearer symptom. A worker took a job, tried the lease,
found the corpus held by the other lane and called `RequeueLater`, which put the id back
after fifteen seconds. Eligibility was being discovered by attempting the work, so a slot
was occupied by something that could not run and the answer was a timer. Under one
scheduler the ineligible item is simply not taken, and it costs nothing to leave where it
is.

**Except across processes.** A corpus held by another process is invisible to this
scheduler, and the only way to learn of that hold is to take the lease and be refused, so
that case is still discovered by attempting the work and still put back on a fifteen-second
timer. The rule is that a corpus busy in THIS process is skipped; a corpus busy elsewhere
is found out the only way it can be.

Fairness falls out of the corpus rule without any bookkeeping of its own. A corpus with
five queued jobs runs one; its second is ineligible while the first holds the corpus, so
the next corpus is taken instead. Measured on the four live corpora queued together
against 7 slots: all four finished, the peak was 2 running at once, none was starved.

A slot is released by ticket rather than by what was in it. `TryTake` hands out a lease
and `Completed` takes it back, so a late release finds nothing to free. Keying the release
on the item would not do, because the same key may be queued again while the first is
still running, and the stale release would then free the replacement's slot: the same
over-admission a bare counter allows, reached by a different route.

The per-corpus lease stays. The scheduler knows about its own process; the lease is what
excludes a second one, and it is still taken at the door.

**Rejected.** A rotation that serves the least-recently-served corpus. The corpus rule
already prevents starvation, and a rotation adds an ordering that has to be kept in step
with what is running to reach the same outcome.

A priority number per item. One scalar would stand in for two separate facts, the kind of
work and how much of it may run, and tuning it means reasoning about every other kind at
the same time. A limit per type says it directly.

Keeping the two queues and sharing one semaphore between them. Two readers against one
counter is the same admission problem with two places to get it wrong, and the busy-corpus
retry would survive it.

**Revisit if.** A type needs to preempt rather than queue, or the number of types stops
being small enough to configure by hand.

---

### D-34 A commit is a document

**Decision.** A repository's history is indexed as one document per commit, by a source
of its own kind. The document is laid out the way `git show` lays one out; its path is
`commits/<yyyy-MM-dd>-<sha[..12]>`; and what it contains (message, stat, patch, and the
per-commit cap on the patch) is configured per source.

**Why one commit.** The alternatives both index the wrong thing. One file at a revision
multiplies a repository by its history and re-indexes text that did not change: a
27,000-file repository with 5,000 commits is not 27,000 documents, it is tens of millions.
One hunk has no author and no subject, and the question asked of history is why something
changed, which lives in the message.

**Why the diff is off by default.** Measured over 201 commits of this repository: with
patches the history is 5.99 MB and the median commit 11,393 characters, p90 77,220, the
largest 399,527. With the message and the stat it is 449 KB and the median 1,939, which
fits in a single chunk. Thirteen times smaller for the half that answers "when did this
change and why". A repository where the diff is the point turns it on knowing the cost.

The diff also repeats the tree. A repository indexed as files and as history, with the
diff on, holds its changed lines twice under two provenances, and a search over both can
return both.

An oversized patch is stated in UTF-8 bytes rather than cut, and the stat is kept beside
the statement because it is the cheap half and it still answers which files. A diff
truncated mid-hunk reads as a complete change that did something other than what it did,
and nothing downstream can tell.

The cap is on the DOCUMENT, not on memory. A batch's output is read whole before any of
it is measured, so one commit carrying a vendored tree is allocated in full and then
dropped; the reader bounds that separately, by refusing output past a ceiling and
halving the batch to find which commit produced it.

**Why two passes.** `git log --format` over the ref gives shas and dates; the message,
the stat and the patch are fetched in a second call for the commits the catalogue does
not already hold.
A single `git log -p` would produce every patch in the repository in order to discover
that nothing had changed. 77ms against 1,069ms on this repository, and the difference
grows with the history.

That is also why this source's staleness check runs before the read rather than after it.
A file's fingerprint is a hash of its EXTRACTED text, so deciding a file is unchanged
means extracting it first; a commit is immutable, so its sha and the source's content
settings decide its text and the check needs nothing from git.

**Why its own `SourceKind`.** The unit is a commit, the filters mean paths-of-history
rather than files-to-read, the walk is a `git log` rather than a directory descent, and
the file list stays legible instead of mixing files with commits under one set of counts.
A repository whose files and history are both wanted takes two sources over one root, and
adding one is a checkbox on the add-source form, which hides the size cap and the
`.gitignore` toggle because neither means anything to a commit. Since 2026-09-30 it is the
**Commit history** choice at the top of the form instead (**Files** or **Commit history**),
with the same fields hidden.

Everything after "what are the units and how do I read one" is shared with the file path:
the chunking fingerprint, the four empty branches that drop their vectors, the claim
written before the delete, the counters, the reconcile. Each of those is a defect that has
been fixed once already, and a second copy of that loop is where the fixes would stop
applying to half the sources.

**Why a commit limit either rolls or keeps.** `maxCommits` alone is a window over the
newest commits, and the shared reconcile removes each one that falls past it. That suits a
source that only wants recent history, but in the counts the removal looks the same as a
commit rewritten away. `keepIndexed` makes the limit a starting point instead: the
inventory lists the whole reachable history, and a commit the catalogue already holds is
kept while it is in that list. Held means a catalogue row rather than an indexed state, so
a failed read is retried rather than dropped. The window stays the default so that a
stored source keeps its meaning. Offering only `since` was the alternative: it names the
same commits every day, so it never removes one by moving, but a count is what people
reach for first, and a window is a fair choice once it says what it does.

**Rejected.** LibGit2Sharp, though not for the reason first recorded here, and not as
comfortably as that reason suggested.

Alpine is not the obstacle: `LibGit2Sharp.NativeBinaries` ships musl builds for x64, arm
and arm64 beside the glibc ones. The obstacle is the document. It is `git show`'s layout,
chosen so that a model recognises it without being taught, and libgit2 returns structured
objects rather than that text, so using it means writing the hunk headers and the stat
columns by hand, and any difference from what git prints re-indexes every commit in every
history corpus.

What a library would buy is more than the two processes this entry originally weighed
against it. libgit2 does not shell out, so `textconv`, `gpg.program` and `diff.external`
stop being reachable rather than being disabled one flag at a time; and it returns diffs
as data, so the record marker, the `diff --git` ambiguity in a commit message, and the
read ceiling that bounds a batch rather than a commit all stop existing rather than being
handled. Those are the costs to weigh against writing the formatter, and they are the
reason to revisit this rather than treat it as settled.

One `git show` per commit: thousands of process launches for one pass.

A flag on the workspace source rather than a kind. It makes one source mean two things,
and every count, filter and status on it then needs to know which.

Indexing the working tree at each commit, so that history search returns file content as
of a date. That is a different product (time-travel over a corpus) and it needs the
storage to match.

One extraction unit per changed file. A unit number is rendered as a citation anchor, and
a commit's path has no extension, so every citation would read `#page=N` for a page the
commit does not have. The changed paths are in the stat, which is on by default, and
search already matches them there. Revisit when a result needs hunk-level provenance, and give `UnitAnchor` a case for
it then.

A payload field listing the changed paths. No filter or ranking would read it, and the
stat already puts the paths in the text.

Sources that reach the network: an issue tracker, a wiki, a repository to clone. Each
needs an operator-supplied URL fetched from inside the container, the SSRF path
[D-29](#d-29-an-integration-document-and-retrieval-in-one-call) rejected outbound webhooks
for, and a credential per source held in the catalogue in recoverable form, which
[04](04-ingestion.md#embedding-providers) keeps out of it for embedding keys. Cloning is
the operator's job, into the mount the server already reads.

**Note, 2026-09-25: keeping a clone current is the host's job too.** Following a remote was
asked for again, with Dexicon fetching opt-in. An opt-in fetch was designed: a mirror under
`/data`, since `/workspaces` is read-only (D-15), a per-host token from the environment, and
the fetch hardened against the repository's own config. It was dropped for the simpler
answer. The host already holds a working login, and `git maintenance start` or a scheduled
`git fetch` uses it. The picker lists refs a fetch or prefetch left and says how current
they are, so a source follows the remote without Dexicon reaching the network or holding a
credential. See [04](04-ingestion.md#following-a-remote-without-dexicon-fetching).

A sixth MCP tool. History is a corpus, and `search_index` searches corpora
([D-11](#d-11-five-mcp-tools)).

**Revisit if.** A repository large enough that the enumeration itself is slow: 10,000
commits enumerate in a few seconds, and a million would need the inventory to be
incremental as well, keyed on the last sha seen. A source with a limit and `keepIndexed`
lists the whole history on every pass, so it reaches this first.

---

### D-35 Links are not followed

**Decision.** Neither a source path nor the walk follows a symbolic link or a junction. A
source path with a link in it is refused. In the walk, a link to a file or a directory is
recorded as `skipped` ("a link; links are not followed") and is neither read nor entered,
unless the rules in force ignore it. An ignore file that is a link is not read, and
neither is `.git/info/exclude` when any part of its path is one.

**Why.** Following a link means deciding where it leads before reading through it, and
each way of deciding was wrong somewhere:

- `Path.GetFullPath` resolves no links, so `workspace/link` passes a test on its text and
  then is wherever it points.
- `ResolveLinkTarget(returnFinalTarget: true)` leaves a target's parent links unresolved
  on Linux, so `link -> alias/src`, with `alias` pointing out of the workspace, read as
  inside.
- Its `FullName` collapses `..` in the text. POSIX takes `..` from wherever the preceding
  link led; Windows collapses it in the text, as .NET does. Measured on Linux,
  `link -> alias/../hostdir` read as inside, and both the walk and a source rooted at
  `link` returned a file from outside the workspace. The deployed build had this.
- A link back to the root walked the tree again at every level: 41 copies of a one-file
  tree before the platform's own link limit stopped it.
- Several names for one directory indexed it once per name, and removing the duplicates
  needs an identity for a directory and a rule, stable across runs, for which name wins.

The mount does not remove the risk. Measured through a Docker Desktop bind mount from a
Windows drive, links arrive as ordinary Linux symlinks and resolve inside the container.
An absolute Windows target arrives as `/mnt/host/c/...`, which does not exist there, so
the host's files are out of reach. A relative target that climbs above the mount lands in
the container's own filesystem, which holds `/data` and a process environment carrying
the Qdrant key and the admin password.

Git reads an ignore file the same way. Measured with git 2.54, a `.gitignore` that is a
symbolic link is not applied (`unable to access '.gitignore': Symbolic link loop`), and
what it names is reported as untracked.

**Cost.** Measured on the workspace this runs against, 869,756 files: 218 links, every one
to a file, none to a directory, none dangling, none resolving outside `/workspaces`. 100
were under `node_modules`, `.git`, `.venv`, `bin` or `obj`. The other 118 are no longer
indexed under their link's name; their targets are inside the workspace and are indexed
under their own paths wherever a source covers them.

**Rejected.** Resolving each link the way its OS does: `..` per platform, every component
in order. It closes the `..` escape and leaves the loop and the duplicate names to be
handled on top, for directory links this workspace does not have.

Refusing only a link whose target contains `..`. All 218 links here do, so it refuses the
same links while keeping directory following and everything that needs.

**Revisit if.** A workspace needs content that is reachable only through a link and cannot
be added as a source of its own.

---

### D-36 A configure scope: agents set up what is indexed

**Status.** Accepted and implemented, 2026-09-30.

**Decision.** A key can hold a third scope, `configure`. A key holding it is listed three
more MCP tools: `list_folders`, `configure_corpus` and `configure_source`
([06](06-mcp-surface.md#configuration-tools)). With them an agent lists the mounted folders,
creates a corpus, changes a corpus's description and the filters its sources inherit, adds a
folder as a files or history source, and changes a source's filters and history settings.
It removes no corpus, source, chunk set, document or key. A narrower filter or limit does
drop the files or commits it stops selecting from the index when the refresh runs, as it does
in the UI, and widening it again reads them back; the tools' replies say so. Chunk sets,
embedding models, keys and the password stay the admin's. A key's scopes can be changed on
the Access page, through `PUT /api/tokens/{id}/scopes`, without issuing another key.

[D-56](#d-56-a-keys-configuration-changes-can-wait-for-approval) adds a form of this scope whose
changes wait for approval.

**Why.** Setting up a corpus took a person at the UI, while the agent that would search it
could only describe the change. An agent working in a repository knows which folders hold
what and which are build output, and `index_status` now shows it why a file is missing
([06](06-mcp-surface.md#index_status)); with this it can act on that. Every change goes
through `CorpusConfiguration`, the service the UI's endpoints call, so an agent cannot set
what the UI would refuse, and each is logged with the key's name.

**What it reaches.** The corpus mapping does not limit `configure`. A key mapped to one
corpus can add any mounted folder to it, or create another corpus over that folder, and then
search it: `configure` reaches the whole workspace. The Access page says so when the scope is
ticked. A corpus the key creates is added to its mapping when the key is restricted, since otherwise the
key could not reach what it made; a key set to every corpus already reaches it. For the
same reason the key adopted from `DEXICON__BOOTSTRAP__TOKEN` holds `search` and `ingest`
only: `configure` is granted on the Access page, never by a value in `.env`.

**`.gitignore` stays on.** A key cannot turn it off over MCP, for a corpus or a source, and cannot
add a source that follows a corpus whose default the UI turned off, or reset one to follow it:
inheriting it off is turning it off by another route. Passing `gitignore: true` pins it on for
that one source. It is
what keeps a file such as Dexicon's own `.env` out of the index where the workspace root is
the checkout that holds it, as it is here: with it off, `configure` could index the file and
read the admin password and the bootstrap token back by search, which is the route D-28 closed
for keys. `.env` is not in the walker's built-in exclude list, so this rests on `.gitignore`
listing it. A secret that no `.gitignore` names is within reach of a `configure` key like any
other file in the workspace, and keeping such files out of a mounted tree is the operator's.
The rule is also not in force when the walk skips the line that holds it or the file that holds it:
a line over 500 characters or one that cannot be read (including a POSIX class), lines with bytes that are
not valid in the file's encoding, the lines after the thousandth skipped line of a file, and a `.gitignore` that is a link,
is not a regular file or holds a NUL. Each is a warning in the log, except a link, which is
listed among the source's skipped files, and the job still
succeeds, because the file is git's and git applies no stricter reading. A `.gitignore` that cannot be opened is
different: nothing is indexed from its folder until it can be. A `.gitignore` over 1 MiB, past the
rule limits or past 16 MiB of ignore files in the walk fails the source instead
([D-41](#d-41-ignore-patterns-are-matched-by-tokens-and-a-walk-that-cannot-read-its-rules-fails)).
What the guard covers is narrower than "secrets". `.gitignore` is read from a source's root
down, so a source rooted below a repository does not get the repository's own rules, and a
`configure` key can index a gitignored folder by rooting a source on it, as anyone with the UI can.
The guard holds for Dexicon's own `.env` because that file sits at the workspace root, where a
source over the root applies the root's `.gitignore` and no source rooted deeper can contain it.
Applying ancestors' ignore files to a nested root would be a second copy of the walker's rule
engine for one tool, and the answer to "keep secrets out of the index" generally is the built-in
never-index list under Rejected.

A description an agent sets is one line of at most 500 characters, since every other agent
that lists corpora reads it.

**Creating is asked for.** A corpus or source added by mistake stays until someone removes it
in the UI. So `create: true` is required to create either, rather than a name that matched
nothing being taken as a request, and `configure_source` refuses a folder that does not
exist, which the API accepts for a mount that is away.

**Tool count.** [D-11](#d-11-five-mcp-tools) holds for a key without the scope: the
`tools/list` filter [D-28](#d-28-an-admin-password-and-scoped-api-keys) added for `ingest`
also hides the three configuration tools, so such a key is listed at most five. A key
holding `search` and `configure` is listed seven, or eight with `ingest` as well, which is
the cost of the grant; one holding `configure` alone is listed the three, since each tool
that reads the index needs `search`. Each tool checks its scope when called as well.

**Rejected.** Admin over MCP, for [D-11](#d-11-five-mcp-tools)'s reason: deleting and
key management stay where a person is present. A built-in never-index list of secret-bearing
file names in the walker, which would protect every source and not only those agents change,
but alters what existing installs index; left to a decision of its own. Removal over MCP: a source removed by
mistake takes its vectors with it, and rebuilding a large corpus takes hours; a removal an
agent proposes and a person approves in the UI is planned separately. Inferring creation
from an unknown name. Hiding from `list_folders` the folders the key's corpora do not read:
it would not limit what `configure` can add, only make it harder to see.

**Revisit if.** Agents need to remove what they set up, or a deployment needs `configure`
confined to part of the workspace, which would take a per-key folder list.

**Amended by** [D-39](#d-39-agents-ask-for-removals-and-a-person-decides) (2026-10-08): the removal
an agent proposes and a person approves in the UI is built. A key holding `propose` is listed two
more tools, so the counts under **Tool count** are for a key without it.

---

### D-37 Indexing is read, not stored

**Status.** Accepted and implemented, 2026-10-07.

**Decision.** A corpus or chunk set reads `indexing` while a job is queued for it, or is
running with the lease on its corpus still renewed. Nothing writes that state to its row. The
row holds the outcome of the last pass, `ready`, `degraded` or `unavailable`. A job that names a
chunk set covers that set, and one that names none covers every set of its corpus. The
definition is one query, `IndexingActivity`, which the API summaries, the search note, the
scheduled refresh and the health endpoint's active job all use
([04](04-ingestion.md#when-the-catalogue-cannot-be-written)).

**Why.** A job used to write `indexing` when it started and clear it when it finished. A job
that could not save its outcome, as happened when a full disk refused every write for about
four minutes, left the flag set with nothing behind it. The scheduled refresh skips an
`indexing` corpus, so the corpus was skipped until a restart, and search told callers its
results were incomplete for as long as a set read `indexing`. Each repair that followed
(retrying the save, marking dead jobs failed, resetting the corpus from the job history,
resetting it again at startup) was a writer correcting a copy of two facts the catalogue
already keeps current without it: a job is queued, or a job holds a lease that is still
renewed. The lease expires on its own, so a job whose holder died stops counting with nothing
having to notice. Reading the state removes the case the repairs existed for, and a job that
stops leaves the row as the last pass wrote it, so there is no state to reconstruct.

**Rejected.** A repair keyed on the corpus, to find a flag left set by a job that recorded its
own failure: it would have been a third layer over the first two, and each layer needed its own
rule for a set created a moment before its job is queued. Marking the corpus `degraded` at
startup: the failed job row says it was interrupted, and the corpus keeps what it found. Fixing
the display of a job row that still reads `running`: it affects nothing once its lease lapses,
and the next start marks it failed.

**Cost.** Each place that reports a state reads the jobs as well as the row, one small query
per corpus. A row left `indexing` by an earlier version is set to `degraded` once, by a
migration. A new chunk set is stored `degraded`, which is what it reads if its job never runs.

---

### D-38 A file the last pass finished with is not read again

**Status.** Accepted and implemented, 2026-10-07.

**Amended by** [D-44](#d-44-the-chunker-version-has-a-part-for-markdown) (2026-10-21): for a Markdown file the chunker
version in the key also carries `CodeChunker.MarkdownVersion`.

**Decision.** Each file's row keeps `settled_for`, a hash of the file's size, its modified time
as the walk saw them, and the chunking settings (extractor and chunker versions included). A
pass that finds the same key skips the file: it is not read, hashed or compared. The key is
written for every outcome that reading the same bytes again would repeat (indexed, empty, and a
failure the extractor classifies as the file's own content) and for none that might not recur.
The skip does not tell those outcomes apart: `status` already does, and a matching key means
there is nothing to redo whichever it is. A full or rebuild job ignores the key
([04](04-ingestion.md#a-file-the-last-pass-finished-with-is-not-read-again)).

**Why.** Every pass over an unchanged library read every byte of every file, hashed it, loaded
its cached text and compared a fingerprint to conclude nothing had changed: about 3.6 minutes
of reading per ten-minute tick, measured from the job history. A file that could never be
read, such as a truncated PDF, paid the same cost every tick and failed the same way. The key is
computable from the directory walk alone, and it carries the settings, so a change to chunking
or to either version unsettles every file once, as it already re-chunked them.

**Rejected.** Hashing content to decide a file is unchanged: it needs the read the key exists to
avoid. A second record for "failed last time and will fail again": a settled failure and a
settled success are the same fact to the skip, which asks only whether anything changed, so the
distinction would be a field with no reader. Settling every failure: an embedding outage or a
mount that blinked would leave files failed until they were touched. The extractor decides, by
throwing `UnreadableDocumentException` only where a parser rejected the bytes it was given.

**Cost.** One nullable column, added by a migration that touches no data, so the first pass
over each chunk set after upgrading reads every workspace file once and writes the keys; a corpus
with several chunk sets reads its files once per set. Uploaded documents and git-history sources
keep their own fingerprint checks. The walk still opens a file that is
not a document, to look for a NUL byte in its first 8 KB, before the key is compared; a document
is not opened. Moving that check behind the key would take the key into the walk, which the
sweeper, the coverage report and the indexer all share. A file whose bytes change without a
change of size or modified time is not noticed until a full pass. A mount that returns short
reads could make a good file read as corrupt for one pass; it then stays settled as failed until
it changes or a full pass reads it again.

---

### D-39 Agents ask for removals and a person decides

**Status.** Accepted and implemented, 2026-10-08: the scope, the table, the tools, the administrator's
endpoints and the Approvals view in the UI ([08](08-ui.md#approvals)).

**Decision.** A key holding the `propose` scope can ask for a removal with `propose_removal`: a
source, a chunk set, a document or a corpus, and a one-line reason. It reads how its requests were
decided with `removal_status`, which needs no other scope and no corpus that still exists. The request
is a row in `proposals`. Nothing is removed until an administrator approves it, and approving runs the code the
`DELETE` endpoints run (`CorpusConfiguration`'s removals and the document detach), so the two cannot
drift. `propose` is independent of every other scope: a key can hold it without `configure`, and
`configure` without it. Nothing grants it by default: a key adopted from the environment is not given
it, and a key issued without it ticked is not either. An administrator can add it to any key afterwards. Keys that never hold it see no change: the tool is
hidden from them, the table is never written to, and the setup used before this, in which an agent
adds and changes and a key with `destroy` detaches documents directly ([D-40](#d-40-detaching-a-document-has-a-scope-of-its-own)),
remains a configuration like any other ([07](07-auth.md), [06](06-mcp-surface.md#propose_removal)).

**Why.** An agent with `configure` could add and could not remove, so a mistake stood until a person
found it. Giving keys the removals themselves would reverse D-28, which keeps what only a person
should do out of a credential sitting in an agent's configuration. Asking sits between the two: the
agent says what and why, and the person decides with the facts in front of them. The facts are worked
out when the person looks (files, chunks and sets that would go, and anything that would make the
removal refused), so what they read is not the agent's description.

**Properties.** Chosen so that nothing in flight needs a repair (D-37).
- There is no running status. Approving marks the proposal decided on the tracked row and then runs
  the removal, whose save writes both, so the target is gone and the proposal approved together or
  neither. A crash before that save leaves it pending, and approving again retries.
- `Status` is a concurrency token, so two decisions made from the same read cannot both stand.
  Decisions are also taken one at a time. An approval deletes vectors before it saves and Qdrant
  cannot be rolled back, so a rejection saved in between would leave a rejected proposal whose
  vectors are gone and whose files the catalogue still lists. The token alone cannot prevent that,
  only report it afterwards.
- The target is held by id. A source or corpus recreated under the same name is never the thing
  removed.
- A target already gone fails the proposal with that reason, including one removed by a direct
  `DELETE` while the approval was running, which does not take the decision lock: the save conflicts,
  and the stored status tells that apart from a decision made elsewhere. A removal that is refused for a reason
  that can pass (the default set, a set a job is working on) leaves it pending, with the reason.
- An approval deletes vectors before it saves, in the order the admin's `DELETE` uses, and Qdrant
  cannot be rolled back. If the store fails part-way, or the process dies, the proposal is still pending
  and the target still has its row, with some of its vectors gone. Approving again finishes the job.
  Rejecting it instead leaves a target that a pass repairs: each pass compares every indexed file's
  recorded chunk count with the store's own and indexes again the files that disagree, in either direction
  (`ReconcileChunkCountsAsync`). A stored in-flight state that blocks rejection was considered and not
  added: it is the state D-37 removed, it would need its own repair when it outlived the process, and
  the repair that already exists covers the loss.
- A key may have ten waiting, and one request per target waits at a time; asking again returns the
  one waiting. There is no expiry and no worker.
- The row has no foreign keys and copies in the names, so it outlives the key, the corpus and the
  thing it names. It is the first stored record of what an agent asked for; the audit trail
  otherwise is the log.

**Rejected.** MCP elicitation, because the endpoint is stateless, the prompt is not durable, and the
answer cannot be tied to the administrator. A per-key "needs approval" flag on the existing tools,
which makes every tool asynchronous and reverses D-28's choice of scopes. Recording the HTTP request
and replaying it on approval, which runs authentication and validation again against a world that has
moved. Several approvers, expiry and notifications: one person runs the instance, and a waiting
request costs nothing.

**Cost.** One table and a migration that touches no data, two tools, and a scope to issue, show and
document. The tools' definitions cost context only for the keys that hold the scope. Whether document
detach should leave `ingest` for a scope of its own was left to a separate decision,
[D-40](#d-40-detaching-a-document-has-a-scope-of-its-own).

---

### D-40 Detaching a document has a scope of its own

**Status.** Accepted and implemented, 2026-10-08. Follows [D-39](#d-39-agents-ask-for-removals-and-a-person-decides).

**Amended by** [D-43](#d-43-detaching-a-document-deletes-it-when-no-corpus-holds-it) (2026-10-14): a detach also
deletes the document when it removes the last attachment.

**Amended 2026-12-17:** replacing a document, by uploading or attaching different bytes under a name the corpus
holds, also requires `destroy`. `ingest` alone could remove a document that way, which this record set out to
prevent: the replaced document left the corpus, and was deleted when no other corpus held it. Every such
replacement is refused without `destroy`, not only one that would delete the old bytes, because a refusal that
depended on other corpora would tell a key what a corpus it cannot reach holds. The check is made in
`DocumentService` under the attachment lock. A script holding `ingest` alone that re-uploads changed files now
needs `destroy`; keys that held `ingest` at the 0.6.7 upgrade already have it.

**Decision.** `DELETE /api/corpora/{id}/documents/{fileId}` requires `destroy`. `ingest` keeps upload,
attach and reindex. The two are independent: a key can add documents without being able to remove them,
and the other way round. Migration `GrantDestroyToIngestKeys` appends `destroy` once to every key that
holds `ingest` when it runs, so no existing key stops being able to detach. A key issued afterwards is
given what is ticked, `destroy` is never ticked for a new key, and the key adopted from
`DEXICON__BOOTSTRAP__TOKEN` on a fresh install holds `search` and `ingest` only. With D-36 and D-39 the scopes on a key are the whole
configuration, from reading only to trusted automation: `search`; `ingest` and `configure` to add and
set up; `propose` to ask for a removal and wait; `destroy` to detach a document without waiting. `admin`
stays the password's alone, and the setup before D-39, with no proposals, is one combination of these.

**Why.** D-28 kept detach under `ingest` so that ingestion could be automated, and recorded that it
removes a document with no human step. D-39 then gave removals a path a person decides, which left
detach as the one removal a key made directly and one that every key able to add a document could make.
A scope of its own lets an operator hand out adding without removing, and makes the one direct removal
something granted on purpose. Sources, chunk sets and corpora stay out of every key's reach, as D-39 chose.

**Properties.**
- The grant is data only. One `UPDATE` matches `ingest` as a whole word in the comma-separated scopes, so
  a longer word containing it is not taken for it, and skips a key that already holds `destroy`, so
  running it twice changes nothing. A revoked key is included: re-adopting the bootstrap key un-revokes
  it, and it should still do what it did.
- Adopting a key whose id already exists rotates its hash and does not rewrite its scopes, so the grant
  survives a restart.
- `Down` restores nothing. Afterwards there is no telling a key given `destroy` here from one given it on
  the Access page.
- The check is in the endpoint, which is a method of its own so a test calls the handler that is mapped.
  No MCP tool detaches a document, so there is nothing to hide from a `tools/list`. The Access page lists
  the scope, never ticks it for a new key, and warns that nothing asks first.
- Only an uploaded document is detached. The endpoint takes a file id, and a key that can search is
  listed the ids of every file in a corpus, including those a source read from a folder or a commit.
  Those answer 404 and keep their row and vectors; they go when their source does. The same filter sits
  in `VectorStoreCleanup` and `DocumentService.DetachFileAsync`, so the approved removal of a document uses it too.

**Rejected.** A scope that also removes sources, chunk sets and corpora, which reverses D-28's choice
that these are for a person; an agent asks with `propose`. Leaving detach under `ingest`, so adding a
document cannot be given without removing one. Making `destroy` imply `ingest`, or the other way round,
against the independence `configure` and `propose` already have. Putting `destroy` in the bootstrap
set, since a value sitting in `.env` should not carry a removal. Granting it to every key, which would
widen keys that only ever searched.

**Cost.** One scope, a data migration and a row in the Access page's table. A key issued with `ingest`
alone from now on cannot detach a document, so anything scripted against it needs `destroy` added.

---

### D-41 Ignore patterns are matched by tokens, and a walk that cannot read its rules fails

**Status.** Accepted and implemented, 2026-10-10. Follows [D-35](#d-35-links-are-not-followed), which made the
ignore files part of what a walk trusts.

**Decision.** A pattern is read into tokens and matched by moving the set of path positions the tokens so far can
reach through them (`GlobMatcher`, `PathMasks`), with no regular expression. The set is a bit set of one 64-bit word
for each 64 characters of the path, so a match takes at most (tokens + 1) x words + classes x (length + 1) + length
steps whatever the pattern, and there is no match timeout. A walk reads at most 5,000 rules and 60,000 weight from
its ignore files together (`.git/info/exclude`, every `.gitignore` and `.dexiconignore`), and each stored glob list
has a budget of 1,000 rules and 20,000 weight. Weight is one for each token and, for a class, 16 and one for each
member (a character or a range); messages call it "pattern parts". An ignore file over 1 MiB is refused, and a walk
reads at most 16 MiB of them. Passing the rule or weight budget, the file size or the 16 MiB fails the source's walk,
for every kind of file, with a message that names the file and the limit. A line or entry over 500 characters is
refused in a `.dexiconignore` and in a list, which fails the walk, and skipped with a warning in a `.gitignore` or
`.git/info/exclude`. A `.dexiconignore` that cannot be used in any way fails the walk too, wherever it is, including in
a directory the rules ignore but a negation makes the walk enter. A `.gitignore` or `.git/info/exclude` that has a
line that cannot be used skips the line and warns.

**Why.** The first matcher built a .NET regular expression for each rule with a 250 ms match timeout. That
timeout threw out of the middle of a walk for patterns such as `*a*a*a*a*a*a*a*a*a*a*a*a*b`, and it also fired for
`*.so` on a host starved of CPU. The engine that cannot backtrack was tried next, and it matched correctly but
held up to 390 KiB for one rule, so an ignore file in an indexed tree could take gigabytes. A rule held as tokens is
a few hundred bytes. Failing at a limit, where the first design skipped the rules past it, follows from what the
rules are for: the ones after the limit are the ones the operator wrote last, and a walk that dropped them indexed
what they excluded. The bit sets make each token cost one operation per word, the literal search reads each
character once, and every token weighs the same whether the pattern has a wildcard or not. The members of a class
are sorted and merged once and searched by binary search: a scan of 495 members for each case variant of each
position took about 250 to 320 ms for 116 such rules against 4,093 Greek letters, and the search takes about 5 ms against
2,046 (the most that two-byte letters make a Linux path).

**Properties.**
- The meaning is checked against a translation to a regular expression that the tests keep: `GlobOracle` is compared
  with the matcher over 1.3 million random (pattern, prefix, path) triples per run. The classes are read as git
  reads them, by a separate port of git's loop, and both agree with what `git check-ignore` printed.
- The rules a budget lets in cost, to test one file, at most 6 ms for a 255-character path and 70 ms for 4,093
  characters (5,000 rules of `aac` against `a/a/a/...`), and building them allocates at most 4 MiB.
  `IgnoreRuleCostTests.ThePrintedTableIsTheOneInTheDocumentation` (`Category=Benchmark`, run in a release build) prints
  the table in [04](04-ingestion.md), time and memory included. The limits leave three times the largest of 93
  repositories measured (1,373 rules, weight 19,543), a measurement made once on the development machine and not kept
  in the repository.
- Directories are visited in ordinal order, so the file a failure names is the same on every pass.
- `Walk` takes a cancellation token, polled per directory and every 256 files.
- An ignore file is opened without blocking on Linux and macOS (`O_NONBLOCK`) and refused if the handle cannot
  seek. A pipe named `.gitignore` blocked a walk for good when it was read as any other file.
- The `.gitignore` files of a directory the rules ignore are not read, even where a negation makes the walk enter it;
  git reads none there. A `.dexiconignore` there is read, because it is the operator's statement of what to leave
  out and the files the negation brings back are indexed. A directory a negation re-includes is read.
- A `.dexiconignore` with a carriage return inside a line fails the walk, since lines end at a line feed and a file
  with old Mac line endings would otherwise exclude nothing.

**Rejected.** A timeout on the regular expressions, which fails on a loaded host and not only on a bad pattern. The
engine that cannot backtrack, for its memory. A cache of compiled expressions, which would have bounded the
memory by count when the cost is per expression. A token matcher that kept the reachable positions as one byte each
and charged a pattern without a wildcard a twentieth of its tokens: with paths of long repeated runs it took 217 ms to
test one 255-character file against 5,000 rules of `a` x30 then `c` and 2.8 s for 4,093 characters, because the
literal search compared every start against the whole run and `?` and classes kept the window at every segment
start. Skipping the rules past a limit with a warning, for the reason above. Splitting a pattern at slashes and matching segment by segment, which would have changed what `x**/y`
and `a**b` mean. A limit on the work of a whole walk in place of the weight limit: the weight limit bounds one
file's cost directly and is the same on every pass.

**Cost.** Differences from the regular expression translation the walk used before this decision: no class matches
`/` (a negated class never did; a positive one such as `[+-9]` could), a POSIX class such as `[[:alpha:]]` and a
reversed range are refused, `\` inside a class escapes (`[\d]` was the digit class and is the letter `d`),
`[a-z-[b]]` was .NET class subtraction and is now the members `a-z`, `-`, `[` and `b` followed by a literal `]`, and a
line feed in a name is an ordinary character. A source whose lists or ignore files go past a limit fails its pass;
before this decision it was indexed with the rules past the limit skipped. A list stored before the limits existed
fails its source's pass on the first pass after an upgrade if it goes past one. The differences from git that remain
are listed in [04](04-ingestion.md), under "Where the matching differs from git".

---

### D-42 Whether a key reaches every corpus is a setting on the key

**Status.** Accepted and implemented, 2026-10-11. Amends [D-28](#d-28-an-admin-password-and-scoped-api-keys) and
[D-36](#d-36-a-configure-scope-agents-set-up-what-is-indexed).

**Decision.** `tokens.AllCorpora` says whether a key reaches every corpus, including ones created later. When it is
false the key reaches the corpora in `token_corpora` and no others, and a key with no rows reaches nothing. A
principal whose key has no row reaches nothing. The resolver reads both in one query (`ScopeResolver.VisibleQuery`).
A key is created with the setting on when the request names neither `allCorpora` nor `corpusIds`. `POST /api/tokens`
and `PUT /api/tokens/{id}/corpora` take `allCorpora: true` or `corpusIds` as the whole set, and refuse an empty
`corpusIds` without `allCorpora`, since the empty list does not say whether it means none or every corpus. `PUT` also
refuses a request with neither field. A request names at most 1,000 corpora. `TokenSummary` carries `allCorpora`, so a
client can tell a key that reaches every corpus from one that reaches none. The Access page offers **Every corpus**
and **Only these** as a choice and does not read nothing ticked as every corpus.

**Why.** D-28 read "every corpus" from the absence of rows. Removing a corpus deletes the rows that name it
(`ON DELETE CASCADE` on `token_corpora.CorpusId`), so a key restricted to one corpus had no rows once that corpus was
removed, and from then on reached every corpus. That held for an administrator's delete and for an approved removal
([D-39](#d-39-agents-ask-for-removals-and-a-person-decides)) alike, and a key holding `propose` could then ask for the
removal of any corpus it could name. Found on 2026-10-11 by approving the removal of a corpus that a test key was
restricted to, then listing what the key reached.

**Migration.** `KeyReachIsExplicit` adds the column and sets it to true for every key with no rows at that moment,
which is what those keys reached. A key with rows stays restricted to them. A key that a removal had already emptied
before the upgrade has no rows and is made one that reaches every corpus: the catalogue does not record that it was
ever restricted. After the upgrade a removal can no longer do that. The column defaults to false, so a row written
without it is a key that reaches nothing. Going back to a version that reads the absence of rows makes a key
restricted to nothing reach every corpus again. That version also ignores the column: a key it creates has the column
at 0 with no rows, a key it restricts to some corpora keeps the column it had, and a key it sets to every corpus keeps
the column it had and loses its rows. Upgrading again does not repeat the backfill, so the first and third of those
keys reach nothing and a key that was set to every corpus and restricted meanwhile reaches every corpus. Restoring the
backup taken before the upgrade avoids all three.

**Cost.** A script that sends `corpusIds: []` to `POST /api/tokens` to create a key for every corpus is answered `400`
and has to send `allCorpora: true` or leave the field out. `PUT /api/tokens/{id}/corpora` with `{"corpusIds": []}` is
answered `400` where it was a `200` that lifted the restriction, and with `{}` its title changed from `Corpus ids are
required` to `Say which corpora`. A request that names more than 1,000 distinct corpora is answered `400`. In
`GET /api/tokens` and the other replies that carry a `TokenSummary`, `corpusIds` is empty both for a key that reaches
every corpus and for one restricted to nothing. A client written against the earlier API reads an empty list as every
corpus, so it misreads the second and has to read `allCorpora`.

**Rejected.** Revoking a key whose last corpus is removed. It ends the key's other uses and leaves no way to point it at
another corpus, and a revoked key is not repaired from the UI. Keeping the absence of rows as the meaning and adding a
guard in each removal path: a third route to the same state would have been a third place to add it. Keeping an empty
`corpusIds` as every corpus on `POST /api/tokens`, as the field was documented: it is the ambiguity `PUT` refuses, and a
script that builds the list from a filter and finds nothing would create a key that reaches every corpus.

---

### D-43 Detaching a document deletes it when no corpus holds it

**Status.** Accepted and implemented, 2026-10-14. Amends [D-40](#d-40-detaching-a-document-has-a-scope-of-its-own).
Amended 2026-10-15: files under the blob root that no document names are deleted at startup (last property below).

**Decision.** A detach deletes the corpus's file row and chunks, and then the document, if no other file row
references its blob: the blob row, its extracted text (`ON DELETE CASCADE`) and its bytes under the blob root.
The same release runs for each document that stops being referenced by a replacement by name (different bytes
under a name the corpus holds), the removal of an upload source and the removal of a corpus, under the attachment
lock that the attachment itself takes. The blob row is deleted by one statement that carries the condition (no
file row has its hash), so a document that another corpus attached after the check is kept. The bytes are deleted
after the row, and only if no blob row with the hash has been stored again meanwhile. At startup the server
releases every blob row that no file row references. The attach endpoint attaches a document only when a corpus the caller reaches
holds it, for an administrator and a key alike. An attachment that finds its blob gone, because the last holder
detached it after the lookup, fails with `DocumentGoneException`: the attach endpoint answers `404` "No such
document" and an upload lists the file under `failed`. The Documents page asks before a detach and says whether
another corpus holds the document. The Approvals dialog for a document and the confirmation for removing the
uploaded-documents source say that the document is deleted.

**Why.** A detach used to leave the document stored. Under the rule that a hash grants nothing ([07](07-auth.md)), a key could
attach it again only through a corpus it reached that held it, so a document detached from every corpus could be
attached by an administrator alone, was listed nowhere, and kept its bytes and extracted text indefinitely. A key
that administers a corpus over the API could not undo its own detach. Treating the last detach as a delete
removes the state in which a document exists and no one can reach it. A
document exists while a corpus holds it, and uploading it again, which any key with `ingest` can do, is the way
back. No record of who uploaded a document is kept.

**Properties.**
- No migration. A catalogue with documents that nothing holds, from an earlier version, loses them at the first
  start, and going back to the earlier version does not bring them back. An upload stores its blob row before it
  attaches the file, so one whose attachment fails (a name another document holds) leaves a blob row that no
  file references, which the next start deletes.
- Uploading the same bytes again stores and extracts them again. On a 1.5 MB, ~400-page PDF that is 1.823 s where
  an upload of stored bytes takes 0.119 s ([04](04-ingestion.md)).
- An upload of bytes at the moment the last holder of the same bytes detaches them can find its blob gone. That
  upload fails with the `DocumentGoneException` message, or with the extraction failure when the bytes were deleted
  while it read them, and uploading again stores the bytes. An upload that stores a new blob row between the
  release's check for one and its byte delete keeps its text and loses its bytes. That window is two statements
  wide. Such a document searches as any other and is not extracted again after an extractor change, which keeps
  the old text (`DocumentService.CurrentTextFor`).
- A pass that is extracting a document again when its last holder detaches it finds its text row gone.
  `CurrentTextFor` then returns null and does not save the rewrite, and the pass drops the file it read, which the
  detach left without a row.
- A failure to delete the bytes, or to check for a blob stored again before deleting them, is logged and leaves a
  file under the blob root that no row names. A stop between the row delete and the byte delete leaves the same
  file, and a crash during an upload leaves its temporary file. At startup `StrayBlobBytes.SweepAsync` deletes
  two shapes of file and nothing else: a file directly under the root named `.incoming-` and 32 lowercase hex
  digits, and a file named by 64 lowercase hex digits in the folder named by the first two, when no blob row has
  that hash. Links are not followed or deleted, and nothing deeper than the fan-out folder is read. A folder that
  cannot be listed is logged and skipped. A sweep that fails is logged and the next start tries again.
- The sweep takes every file with no row for a leak. It assumes one process owns the data folder (D-01), so that no
  upload is storing a file whose row is not saved yet, and that the catalogue and the blob root are restored
  together (`scripts/backup.sh` archives the volume as a whole). A catalogue restored alone, older than the files
  beside it, makes the newer files look stray, and the sweep deletes them. The one check is a catalogue with no
  blob row at all: the hash-named files are left and a warning says so, because a restored or replaced catalogue
  next to a populated blob root is not a leak and the files may be the only copy. Temporary files are deleted in
  either case. A catalogue emptied by detaching every document keeps its leaked bytes the same way until a document
  is stored.
- EF Core's `ExecuteDeleteAsync` bypasses the change tracker, so the release detaches the `Blob` and `BlobText`
  entries it deleted from the context that called it. A later upload of the same bytes in that context would
  otherwise fail with "Blob cannot be tracked".

**Rejected.** Recording the uploader of a document so that it can attach the document again: it needs an owner
column and a rule for a key that is revoked or whose reach changes. Letting any key that can search attach a
document that no corpus holds: a hash would then grant access to the content, against that rule. Keeping the
administrator's exception to attach an unheld document: it keeps unlisted bytes that only an administrator
reaches. A timer that deletes unheld documents after a delay: nothing needs the delay, and it keeps the unreachable
state for as long as it runs. An MCP tool to add a document: an agent that can call the upload endpoint already
adds one.

**Cost.** A detach of the last attachment cannot be undone by the service. Getting the document back means
uploading it and extracting it again. A script that attached an unheld document as an administrator is answered
`404`. The removal of an upload source or a corpus releases its documents one at a time (a delete, a check and a
file delete each) under the attachment lock, and for a corpus under the naming lock too, so attachments, detaches
and key creation wait for as long as that takes. It was not measured for a corpus of thousands of documents.

### D-44 The chunker version has a part for Markdown

**Status.** Accepted and implemented, 2026-10-21.

**Decision.** `CodeChunker.MarkdownVersion` enters the chunking fingerprint and the settle key of a Markdown file
(`.md`, `.markdown`) next to `CodeChunker.Version`, so the chunker part of its key reads `8.md1` where every other
file's reads `8`. A file that is not Markdown has the key it had before, and is not chunked again. A change that
alters only the chunks of Markdown files bumps `MarkdownVersion`. A change to any other format, or to all of them,
bumps `Version`. `CorpusIndexer.ChunkingFingerprint` takes the file's path to choose between them.

**Why.** `TextChunk.Section` was the heading the scan had reached when a chunk was emitted, not the heading in effect
on the chunk's first line, and 76% of the chunks of `docs/` carried the wrong one ([04](04-ingestion.md)). Correcting
it moves no chunk boundary and no vector. It changes one payload field of Markdown chunks. `Version` is in the key of
every file, so bumping it to 9 would re-chunk and re-embed every file of every corpus to correct that field on some
of them.

The live instance listed 240,659 chunks across its chunk sets on 2026-10-21, in five corpora. Its Markdown is the 16
files of one documentation corpus (257 chunks in one chunk set, 341 in another) and the 1,755 tracked Markdown files,
under 256 KB, of a code repository, which chunk to 4,004 at that corpus's settings (1,843 tokens, 230 overlap, an assumed
3.8 characters per token, `language-aware`): about 4,600 chunks, or 1.9%. At the 0.5 to 2 chunks per second that
[09](09-deployment.md) gives for CPU Ollama, that is 38 minutes to 2.6 hours against 33 to 134 hours for the bump. The
rate of the live host was not measured.

**Rejected.** Bumping `Version`: it costs 52 times as many chunks for the same correction. Leaving the version alone:
stored Markdown files keep their keys, so a refresh skips them and their chunks keep the old label until the file
changes or a full pass runs, and one corpus holds both labellings. A migration that resets the state of Markdown files,
as `ChunkSetEmbeddingProvider` did for a rename: it records `Pending` over chunks that still answer searches, and a
chunker change already has the version as its mechanism. A payload-only update of `section` on the stored points: the
point ids are deterministic, so it could work without embedding, but `IVectorStore` has no such call, and it would add
a store method, a test double and a one-off repair pass to save about 4,600 embeddings.

**Consequences.** The first pass after the upgrade re-chunks the Markdown files of every corpus, in every chunk set, and
nothing else. A Markdown file that an earlier pass settled as failed or empty is read and tried once more. A file's
chunks are deleted before its new ones are embedded, so each Markdown file is missing from search while it embeds.
Returning to an earlier build re-chunks the Markdown files again, with the earlier labels, because that build computes a
key without the Markdown part, and upgrading again repeats it: each switch in either direction costs the same pass. The
key now carries two chunker numbers. A third format that needs its own re-chunk is the point to replace both with a table
keyed by language.

### D-45 embeddinggemma-2 has a built-in framing and is not the default

**Status.** Accepted and implemented, 2026-11-10 (#306). Released in 0.7.0. Measured between 2026-10-07 and 2026-11-11 against Ollama 0.40.0,
0.40.4 and 0.40.15 on Linux with two NVIDIA GPUs.

**Decision.** `embeddinggemma-2` gets a built-in framing and `embeddinggemma` stays the default. The
framing is the first generation's: the model card's `config_sentence_transformers.json` gives
`title: none | text: ` for `Document` and `task: search result | query: ` for `SearchQuery`
([04](04-ingestion.md#task-framing-what-the-model-is-told-the-text-is-for)). Ollama's name is
hyphenated, which makes it a different family key from `embeddinggemma`. Before the entry existed the
Models screen offered the new tags with `origin=none`, so they would have been embedded raw.

**Existing sets.** A chunk set built on `embeddinggemma-2` before this entry holds raw document vectors. From this
version its queries are framed. The framing is part of the chunking fingerprint, so a refresh re-embeds the set's
files, but the upgrade queues no pass and `ScheduledRefreshService` is off by default (`RefreshMinutes = 0`). Such a
set answers with framed queries against raw vectors until a refresh or a full reindex of its corpus runs. A set on
`embeddinggemma` or any other model is unaffected, and a set built on `embeddinggemma-2` after this version is framed
from its first pass. The entry matches the name with its `:tag` removed, so a set on a Hugging Face path
(`hf.co/ggml-org/embeddinggemma-2-GGUF:Q8_0`) or on an `ollama cp` alias gets no built-in framing and needs a saved
profile for that name.

**Why it is not the default.**

- *No gain measured here.* On 107 of this repository's own queries, dense only, with the same chunks
  for every arm, `embeddinggemma-2` Q8_0 scored 0.666 and 0.660 MRR (docs, code) against 0.723 and
  0.674 for `embeddinggemma`. Every interval on the difference includes zero, so the result is "no
  evidence of a gain", not "worse": 55 and 52 queries resolve only gaps over about 0.1. With the file
  path as the title on both, the figures are 0.742 and 0.680 against 0.779 and 0.728, and the card's
  code-retrieval query prompt brings the second generation to 0.724 and 0.705. The card's MTEB gains
  (code 78.68 against 68.76) do not appear on file-level lookups
  ([benchmarks](benchmarks.md#comparing-models-directly-2026-11-09)).
- *Its longer context is not shown to help.* The second generation reads chunks of 8,000 and 16,000
  characters that the first cannot. Across chunk targets of 1,200 to 16,000 characters it scored 0.654 to
  0.779 on docs and 0.630 to 0.744 on code. At equal chunk size (1,200 to 3,500) every interval against
  `embeddinggemma` includes zero. At 16,000 characters on docs it gains +0.113 [+0.024, +0.200] over its own
  1,200 and +0.056 [-0.048, +0.156] over the first generation's best size, and its top three chunks then
  carry 41,210 characters; code does not gain (-0.029 [-0.147, +0.087]). No predictions were recorded for
  this round ([benchmarks](benchmarks.md#chunk-size-and-the-second-generations-context-2026-11-11)).
- *The cost is a re-embed of every corpus that follows it.* 258,000 chunks, the size of one deployed
  instance, would take 2 to 6 hours at the speeds measured for `embeddinggemma` and 3 to 10 for `embeddinggemma-2` (13 to 39 and
  7 to 25 chunks per second, on a GPU shared with a training workload).
- *Where it runs.* Ollama's `embeddinggemma-2:270m`, `:740m` and `:latest` resolve to GGUF builds, which
  Ollama 0.40.4 and later can run on llama.cpp on Linux; 0.40.0 to 0.40.3 bundle a llama.cpp older than
  the architecture's support (merged 2026-10-06). The `-bf16`, `-mxfp8` and `-nvfp4` tags are MLX. In
  0.40.0 the MLX tags would not load on Linux, because the bundled `libgfortran` needs a `libquadmath`
  the image lacked, and with that bypassed the runner failed on 1 to 5% of 300 embeds. The 0.40.15 image
  bundles the library and passed two 300-embed loops. The ggml-org GGUF build ran 600 embeds without a
  failure; the official build, a different file of 304 MB against 310 MB, has not been run here. Ollama
  closed [ollama/ollama#18825](https://github.com/ollama/ollama/issues/18825) on 2026-11-07 with the
  GGUF tags as the workaround.
- *Tags move.* Ollama repointed `latest` to a GGUF build on 2026-10-16
  ([#18971](https://github.com/ollama/ollama/issues/18971)), and `270m` was an nvfp4 build when pulled
  on 2026-10-08 and resolves to a GGUF build now. A chunk set records the model's name and
  dimensions, which do not identify the weights, so a pull can change them under an indexed
  corpus. D-46 adds a stored vector for a fixed sentence that reports a change of answer
  ([D-46](#d-46-a-chunk-set-records-what-its-model-answers-to-a-fixed-sentence)). A local alias made with
  `ollama cp` does not move until it is overwritten.

**Rejected.** Making it the default: no gain was measured and it costs a re-embed of every corpus.
Choosing it for code corpora on the card's code figure: the repository's code queries show -0.014
with the generic prompt and -0.023 with the code prompt, both intervals spanning zero. Leaving the
entry out because it is not the default: the model is installable on Linux and the Models screen lists
it, and without an entry it is embedded raw, which costs recall and raises nothing. An entry for
`laya`, which Ollama files in the same category: it is a decision model that answers questions about a
text and is not meant to produce retrieval vectors, so `ModelProfileCoverageTests` lists it as an exemption.
Queuing a rebuild at startup for the sets on a model whose built-in framing changed: it adds a startup mechanism for
the sets that someone built on `embeddinggemma-2` while it had no entry, where saving a profile already rebuilds in
place.

**Follow-ups, recorded and not decided.**

1. *A title in the framing.* `title: {file path}` lifted `embeddinggemma` by about 0.055 on both
   corpora. Ten draws of another file's path as the title scored 0.703 to 0.772 on docs and 0.634 to
   0.682 on code, below the true path (0.779, 0.728) in every draw and no better than no title on
   average (+0.008, -0.011), so the gain comes from the path text. One earlier draw, which the current
   script cannot reproduce, scored 0.744 on code and its cause is not known. A template carried
   `{text}` only when this was written. The measurement is file-level on descriptively named files, dense only, and untested
   in hybrid search. Decided in [D-60](#d-60-new-chunk-sets-embed-each-file-under-its-title).
2. *A framing change is not a build-beside-and-promote operation.* Saving a framing queues a rebuild of
   every chunk set on that model in place, and two sets on one model cannot hold different templates.
   Changing the model does not have this problem ([D-21](#d-21-chunk-sets-not-corpus-level-chunking)).
3. *The listing filter admits `laya`.* Its family is `modern-bert` and the filter accepts any family
   containing "bert". A decision model that answers `/api/embed` at all would pass the dimension probe.
4. *Model identity.* Decided in [D-46](#d-46-a-chunk-set-records-what-its-model-answers-to-a-fixed-sentence).
5. *The chunk size suggested for the alias.* The UI suggests 90% of the measured context: 7,335 tokens
   for `embeddinggemma-2:q8_0` against 1,805 for `embeddinggemma` (Test limits, 2026-11-11; its character
   budget for the alias is 31,232, two thirds of the 46,848 characters of prose measured). The largest arms
   measured are about 4,200 tokens and show no gain on code, so the suggestion for a long-context model is
   untested. Suggesting less than the model can take is a design change that is recorded here and not made.

**Cost.** The Models screen lists `embeddinggemma-2` tags that this record does not recommend. The
measurement is dense-only on one repository. Running `scripts/bench/sweep.py` with the official
`embeddinggemma-2:270m` build against `embeddinggemma` would answer the hybrid question.

**Revisit when** that sweep shows a mean MRR gain of at least 0.03 with a bootstrap interval above zero
on both corpora, or when re-embedding every corpus stops being a cost worth weighing.

### D-46 A chunk set records what its model answers to a fixed sentence

**Status.** Accepted and implemented, 2026-11-10 (#308). Released in 0.7.0.

**Decision.** Each chunk set stores the vector its model returns for one fixed sentence (`ModelCanary.Text`), embedded
without framing, in `chunk_sets.canary_vector`. A check embeds the sentence again and stores the cosine similarity
against the stored vector (`canary_similarity`, `canary_checked_utc`). A full or rebuild pass runs it at the start of
each set, a refresh before it first embeds into one, and `ModelCanaryService` for
every set every six hours, with its first check one minute after the process starts. A set
below 0.999 is listed in `/healthz` as `changedModels` and in the health panel, scoped to the corpora the caller reaches.
A set with no stored vector (every set that exists when this version first runs, and every new set) stores the model's
current answer at its first check, which precedes its first write. A full or rebuild pass replaces the stored vector with
the model's current answer when the vector store, read back after the pass, holds points only for files that pass
indexed: for each source it is asked which files hold points, and each has a catalogue row that is `Indexed` with a time
after the pass began. No file may have failed to embed, and no source may have been out of reach. A store that cannot
answer holds the record back. An answer that is all zeros,
or has a component that is not a number, cannot be compared with itself: it is not recorded, and the check counts as
unavailable. Against an existing record it reads as a similarity of 0.

The check is advisory. A pass runs, writes and succeeds whatever it finds, and a provider that does not answer leaves
the earlier state as it was. Whether a set counts as changed is computed from the stored similarity and the constant, so
no flag is stored.

**Why.** A chunk set pins a model by name. `ollama pull` on a tag that has moved replaces the weights under the name, and
a hosted model can be updated under a stable id. Vectors from two models do not share a space, so a set that keeps
indexing after the change holds a mixture: every search succeeds, and the files indexed since rank against the older
ones by a measure that means nothing. The catalogue held the name and the dimensionality, so a replacement of the same
dimensionality could not be seen.

The threshold comes from three measurements with Ollama on CPU, each as cosine similarity. One model embedded twice
agreed to within 3e-16 of 1 over 2,768 chunk vectors (0.40.15, 2026-11-09). The upgrade from 0.32.14 to 0.40.4 gave a
lowest similarity of 0.999997 over 23 vectors (2026-10-15). Another quantisation of one model (embeddinggemma-2 as Q8_0
GGUF against nvfp4 MLX, 0.40.15, 2026-11-09) gave a median of 0.988 and a minimum of 0.958, with 83% of the top ten
results shared. The first and third are the `agreement` entries of
`scripts/bench/results-models-2026-11-09.json` (pull request 306), `v1_framed` against `v1_framed_repeat` and `eg2_q8`
against `eg2_nvfp4`; the upgrade measurement is not kept in the repository. 0.999 sits between the first two and the
third.

**Rejected.** The digest Ollama reports for a model: a hosted provider reports none, and a digest stored per set needs
an action to accept a deliberate update, where the stored vector replaces itself when a full pass finishes. Stopping a pass
or refusing writes to a changed set: the threshold is measured for one engine on CPU, and a false report would then halt
the indexing of a corpus, where now it is a notice. Storing the vector when a set is created, from the dimension probe:
it adds two creation sites for a value the first check stores before the first write anyway, and sets that already exist
need that path regardless. Checking on the `/healthz` poll: it is requested every fifteen seconds per open tab, and an
embedding call on that path has timed out under indexing load before, which `EmbeddingService.ProbeDimensionsAsync` records.

**Consequences.**

- A set whose model changed before its first check is stored from the changed model and nothing reports it. This
  applies to every set that exists when this version first runs.
- A change that leaves the vector within 0.999 of the old one is not reported, whatever it does to retrieval.
- Not measured: the repeatability of a hosted provider, and one model on CPU against GPU. A false report there is a
  notice that a full reindex clears.
- Each set costs one short embedding every six hours, one in each refresh that embeds into it, and two in a full or
  rebuild pass that records the model (the check and the record). In the timer's check a model that does not
  answer is asked once, however many sets use it. Each check loads the set's model into the provider if it is not
  resident, which can evict another model, so a search soon after a check may wait for a model load.
- With the provider unreachable, a pass waits for the embedding service's retries (two, about two seconds of backoff
  in all) before each set's check returns.
- A refresh that embeds nothing does not check, so it leaves the model unloaded. A model replaced under a set that
  no refresh embeds into, and that no full or rebuild pass runs on, is reported by the timer alone, at its next
  six-hourly check that the provider answers. Before 2026-12-17 every pass checked each set at its start, which loaded
  the model on every scheduled refresh, with one embed request for each chunk set.
- A refresh after a change keeps writing vectors from the new model into the set. Only a full pass clears the report,
  which in the web UI is **Full reindex** on the corpus. A pass that leaves points of an earlier pass in the store does
  not, whatever left them: a file that failed to embed, a read that timed out, a file that became empty or excluded or
  vanished while a delete was refused, points with no catalogue row, or a store that could not be read. A file that can
  never be read has no points and does not hold the record back. A file that fails on every pass and still holds
  points of an earlier pass (a read that always times out, an extraction error other than an unreadable document, an
  upload whose cached text is gone) holds it back on every full pass, so **Full reindex** does not clear the notice
  until the file is repaired or removed. A source with 250,000 or more distinct file paths reaches the cap of the
  store's per-file count, which is an unanswered read (the largest source measured has 27,002 files). The rule reads
  the store and the catalogue after the pass and does not enumerate failure paths; it costs the per-file count call
  that a pass already makes at its start, once more per source after a full pass.
- The rule reads the sources the pass indexed. `RemoveSourceAsync` reads a source's file paths before it deletes their
  vectors, so points that a running pass writes for the source in between stay in the store under the id of a source
  that no longer exists (its code comment records this). The rule does not read them: the next pass over the corpus
  deletes them when it starts (from 0.14.0).
- A pass is one unit for the failure flags: once a file of one set fails to embed, or a source is out of reach, no later
  set of the same pass is recorded.
- A model replaced while a full pass runs leaves the files embedded before the replacement on the old model. The pass
  compares what the model answers at its end with what it answered at its start, and records nothing when they differ, so
  the next check reports the set (from the release after 0.14.0; before it, the pass recorded the new model). A model
  replaced and put back within one pass is not detected.
- Migration `ChunkSetsRecordAModelCanary` adds three nullable columns. A version without it ignores them.

### D-47 A chunk set records the document template it was embedded with

**Status.** Accepted and implemented, 2026-11-10 (#309). Released in 0.7.0.

**Decision.** Each chunk set records the document template its model's profile gave when its vectors were last all
embedded with one framing (`chunk_sets.FramingRecorded`, migration `ChunkSetsRecordTheirFraming`). `GET /healthz`
lists the sets whose record differs from the template the profile gives now as `changedFramings`, each with both
templates, scoped to the corpora the caller reaches, and the health panel shows a notice that names a full reindex of
the corpus as the way out. The report is advisory: no pass is failed or stopped by it.

**Why.** A set stores no framing. The template comes from the model's profile when a file is embedded and again when
a query is sent, so a change to the profile changes the queries of every set on the model while the stored vectors
stay as they were. Saving a profile queues a rebuild of the sets on it. A built-in entry added by an upgrade queues
nothing ([D-45](decisions.md#d-45-embeddinggemma-2-has-a-built-in-framing-and-is-not-the-default), existing sets), so
a set answers with framed queries against raw vectors, or the reverse, with nothing reporting it.

**What is recorded and when.**

- The document template only. It decides what the vectors are. The query template decides what a search sends, and
  changing it leaves every stored vector valid.
- At the first check of a set with no record: the indexer records before the set's first write, and the six-hourly
  tick of `ModelCanaryService` records for any set that still has none. Neither needs a provider to answer.
- When a full or rebuild pass replaces the model's record ([D-46](decisions.md#d-46-a-chunk-set-records-what-its-model-answers-to-a-fixed-sentence)): after the vector store
  holds points only for files that pass indexed, and the profile stayed what the pass resolved at the set's start:
  it gives the same document template when the pass ends and no template of the model's profile row was saved since
  the pass began (a save of the same templates, or of the notes alone, does not count). The embedding service reads
  the profile again for each batch, so a profile saved while the pass ran applies to the files embedded after it and
  the set holds two framings. The earlier record then stands, the report compares
  it with the profile, and the rebuild that save queued corrects the set.

The comparison is made when `/healthz` is read, with the profile lookup that `IModelProfiles` caches for thirty seconds
and a save evicts. A set therefore appears as soon as a profile is saved and clears when the rebuild it queues records
the new template.

**Rejected.**

- *Storing the templates on the set and embedding its queries with them.* It would end the problem, and it would let
  two sets on one model hold different framings (the build-beside-and-promote of
  [D-45](decisions.md#d-45-embeddinggemma-2-has-a-built-in-framing-and-is-not-the-default), follow-up 2). It changes the
  query path, what a profile save does, the Models screen and the existing sets, which would need a baseline. This
  record is the first step of it and does not preclude it.
- *A digest of both templates.* It could not show what changed, and a change to the query template alone would be
  reported although no vector is stale.
- *A flag written by the tick.* It would be as stale as the tick: up to six hours after a profile save. The live
  comparison costs one catalogue read and one cached lookup per model on a poll that arrives every fifteen seconds
  per open tab.
- *Embedding every batch of a pass with the template the pass resolved.* It would end mixed framings from a profile
  saved mid-pass, which the per-file fingerprints also cannot tell apart. It changes `IEmbeddingService.EmbedAsync`
  and its test doubles, and the saved profile's own rebuild already corrects the set, so it is a separate change.
- *Inferring a baseline for existing sets from the per-file fingerprints.* A fingerprint also covers the chunking and
  the content, so a mismatch is not evidence about the framing.

**Consequences.**

- An existing set records the profile as it is at its first check after the upgrade. A framing change made before
  then is not visible, including a set built raw before D-45's entry shipped.
- A refresh re-embeds the files whose fingerprint changed, which is every file when the document template changed,
  and does not replace the record. Only a full pass or a rebuild clears the report, under D-46's condition, so a file
  that keeps earlier vectors keeps the set listed.
- Migration `ChunkSetsRecordTheirFraming` adds one nullable column. A version without it ignores the column.

**Revisit when** a set has to keep its own framing: two sets on one model with different templates, or a framing
change that has to be built beside the live set and promoted.

---

### D-48 A history source can also index the repository's stashes

**Status.** Accepted and implemented, 2026-11-12 (#318). Released in 0.7.0.

**Decision.** A git-history source has a setting, `includeStashes` (default off), that adds two kinds of document to
the commits it already indexes: one per stash, and one per distinct version of an untracked file a stash holds. The
layout, the files left out and the settings that apply are in [04](04-ingestion.md#git-history-a-repositorys-commits).

**Why.** A search for the exact wording of a product decision found nothing, because the document that held it was an
untracked note kept in a stash. A history source follows one ref. A stash is on no ref, and the files `git stash -u`
records as untracked are in no branch's history. Reading them back took `git show` against each stash's
untracked-files commit by hand.

**Measured.** On git 2.31.1 (Windows) and 2.54.0 (the image's base) in a scratch repository:

- A stash commit has up to three parents: the commit it was made on, the index, and for `-u` or `-a` a root commit that
  holds only the untracked files. `git show --stat stash@{0}` lists the tracked change and not `notes.md`, which is
  under `stash@{0}^3`.
- `git log --no-merges refs/stash` returned the newest stash's index commit and untracked-files commit and the base
  commit. It did not return the stash commit, which is a merge, or any older stash.
- `git log -p` prints nothing for a stash, and `--diff-merges=first-parent` prints the tracked diff.
- The same untracked file in two stashes has one blob name, so the version of a file is its path and blob.
- `git check-ignore --no-index --stdin -z` exits 1 when no path is ignored, and prints the ignored paths otherwise.
- On the machine this was built on (2026-11-12), 31 stashes in 16 of 86 repositories held at most 71 untracked files
  each and no binary file. Counted with `git log -g --format=%P refs/stash` for the third parent of each stash, then
  `git ls-tree -r --name-only` and `git log --no-walk --root --numstat` on it. The limit of 500 paths per stash leaves
  room for that and bounds a stash made with `--all`; 71 does not determine it.

**Rejected.**

- *Following `refs/stash` as the source's ref.* It reaches the newest stash only, as measured, and the untracked files
  of that one are not in the diff of any commit the walk prints.
- *One document per stash holding the text of its untracked files.* A note unchanged across thirty stashes would be
  thirty copies in the results, and a search would return all of them for one wording.
- *Naming every stash that holds a file in the file's document.* The document would change whenever a stash holding the
  file was made or dropped, and each change re-embeds it. The oldest holder changes only when that stash is dropped,
  and the stash documents list their files for the other direction.
- *Indexing every untracked file whatever git's ignore rules say.* `git stash --all` records ignored files, `.env`
  among them. A source that indexes a repository's files already leaves out what `.gitignore` covers, and this follows
  the same rule, with the one difference that the rules are git's alone: a `.dexiconignore` is not read.
- *Reading the ignore rules as they were when the stash was made.* The files are in a commit and the rules are files
  in a tree, and git has no command that judges a path against another tree's ignore files. The check uses the rules
  on disk at the time of the pass, and the limit is stated in [04](04-ingestion.md#git-history-a-repositorys-commits).
- *Giving the source's exclude globs to git.* The history source passes no exclude to git for the commits, because
  git's exclude pathspec syntax is its own. The untracked files are files, and the walk's own rule set, which is the
  walk's pattern language with its precedence, is applied to them in this code and not by git.

**Consequences.**

- Stash documents come and go with the reflog. A `git stash pop` or `drop` removes the stash's documents on the next
  pass, and a file version held only by it. Dropped stashes are not kept: `keepIndexed` is about commits.
- Files a walk leaves out (build output, dependency folders, binaries, lock files, the source's exclude list) leave
  no row. Git's ignore rules are those on disk when the pass runs. A file recorded by `git stash --all` as ignored by
  a rule that is no longer on disk is indexed, which `git stash -u` avoids.
- At most 10,000 untracked file documents a source indexes from stashes, oldest holders first left out as skipped rows,
  because nothing else bounds them. A stash whose listing is over 64 MiB of git output is kept, and its document says
  its files are too many to list or index.
- With `includeStat` on, a stash's own document lists the names of the untracked files it holds (the first 500 that
  the include paths select), including ignored ones from `--all`, so that its text does not depend on the ignore rules
  in force when it is read. The contents of ignored files are not indexed.
- The contents of untracked files are indexed whatever `includeDiff` says. A source that wants stashes but not file
  contents has no setting for it; a path filter can leave directories out.
- No migration. The setting is a key in the source's stored settings, and a source without it reads as off.
- Each git call is a builtin (`for-each-ref`, `log`, `cat-file`, `check-ignore`), so a repository's aliases cannot
  stand in for one. An untracked file is read with one `git cat-file blob` per document, eight at a time, because the content
  of a blob cannot be split safely out of a decoded stream of several.

**Revisit when** other local refs, such as unmerged branches, are wanted in the same corpus: they would need a way to
name more than one ref, which the source does not have. Or when a stash holds enough untracked files that the limit of
500 paths per stash leaves out what people look for.

---

### D-49 A history document is cut in sections, and search can filter on them

**Status.** Accepted and implemented, 2026-11-13 (#323). Released in 0.7.0.

**Decision.** The reader names three sections in the document of a commit or a stash: `message` (the header lines and
the message), `stat` and `diff` (the patch, or the line saying it was left out). The chunker starts a chunk at the first
line of each section and carries no overlap across it, so every chunk is wholly one section, and a chunk's section name
is stored in the `section` payload field that Markdown headings already use. A search takes a `section` filter that
matches the field exactly: `POST /api/search`, `POST /api/context` and the `search_index` tool, and the search screen
shows a picker for it while a corpus in scope has a commit history. `section` has a keyword payload index. The key of a
commit carries `GitCommit.DocumentVersion`, and a stash's `GitStash.DocumentVersion` is raised, so the next pass after an
upgrade reads and chunks each commit and stash again. The layout is in
[04](04-ingestion.md#git-history-a-repositorys-commits), the filter in [05](05-search.md#shape-of-a-query).

**Why.** A question about why something changed and a code fragment to find in the changes are asked of different
parts of a commit, and the other part answers them badly: the words of a change appear in the message and in the patch
that makes it. A source that indexes diffs holds both in one chunk set, and the patch is most of the chunks (3,298 of
3,612 in one corpus). A filter on message or diff can be exact only if no chunk holds both.

**Measured.** On the three history sources of one installation, at their chunk settings (256 tokens, overlap 32, 3.8
characters per token, blank-line boundaries), reading every commit with the shipped reader and chunking each document
with the chunker as it was and as it is now. The chunker as it was reproduces the installation's chunk counts (3,510 and
1,290 against 3,509 and 1,290 stored; 1,513 against 1,513).

| | commits | chunks before | chunks after | chunks that held two sections | chunks of a message, stat, diff |
|---|---|---|---|---|---|
| a source with the diff on | 139 | 3,510 | 3,612 (+2.9%) | 243 (6.9%) | 171, 143, 3,298 |
| a second source with the diff on | 94 | 1,290 | 1,405 (+8.9%) | 148 (11.5%) | 102, 94, 1,209 |
| this repository, diff off | 396 | 1,513 | 1,721 (+13.7%) | 391 (25.8%) | 1,246, 475, none |

- Each new chunk lies in the section it names. An independent classification of the lines, which does not use the
  sections the reader returns (header lines up to the first blank line, message lines indented four spaces, the patch from
  its `diff --git` or `[diff of` line), agreed on all 6,738 chunks of 629 documents.
- A stat is small: the median stat chunk is 195 to 304 characters, and 32% to 54% are under 200. A message with a
  one-line subject is the same: the median message chunk of the second source is 171 characters, the header with the subject.
- Whether the embedding step reuses a vector for text it has embedded before: it does not. `EmbedAndUpsertAsync` embeds
  every chunk of a file that is chunked again, and the only caches in the embedding service are the dimensions of a model
  and the vector of a query. 4,973 of the 6,738 new chunks (74%) have the text of an old chunk of the same commit, so a
  store that kept vectors by text would embed 1,765.

Embedding the same three sources from nothing, in a throwaway instance with its own catalogue and Qdrant and this
installation's Ollama (embeddinggemma, 256 tokens, overlap 32; the instance had not measured the model, so it cut at 4
characters per token and its counts differ from the installation's):

| | chunks | wall time, three corpora at once |
|---|---|---|
| the build before | 6,005 | 156 s, and 542 s in a run that shared the host with a 54-minute test suite |
| this build | 6,451 (+7.4%) | 161 s |

Embedding this history again is a matter of minutes: 11 to 40 chunks per second on the installation's GPU, where D-44
priced the same step on a CPU at 0.5 to 2 chunks per second.

The 470 queries below quote text from the repositories' own commits and ask for the commit that holds it. 287 quote the
first long line of a commit message, and 183 an added line of a patch that the message does not repeat. The answer to
each is the commit's document, ranked among ten chunks, one result per chunk (`distinctTitles` off), hybrid mode.

| | before | after, no filter | after, `section` set to the kind quoted |
|---|---|---|---|
| message queries (287) | 274 found, 204 first, MRR 0.800 | 277, 201, 0.802 | 286, 257, 0.938 |
| diff queries (183) | 173 found, 104 first, MRR 0.704 | 172, 102, 0.696 | 171, 103, 0.699 |

- Cutting at the sections changes an unfiltered search little: 447 of 470 commits were found before and 449 after, and
  of the 470 the commit ranked higher for 36 and lower for 31.
- Without the filter, 89% of the ten results to a message query were diff chunks in the two corpora that index diffs
  (167 queries). With `section` set to `message` all were message chunks, the commit was found for 286 of 287 queries
  (277 without), ranked higher for 55 and lower for 4, and its mean rank, counting a miss as 11, was 1.16 in one corpus and 1.06 in the
  other against 2.24 and 2.19.
- A diff query already returns 96% diff chunks, because the line quoted is not in the message. The filter changes it
  little. The queries quote text, which a hybrid index finds in 95% of the cases without a filter; the gain from the filter
  is in what else the ten results hold.

The upgrade was rehearsed on the same three sources: indexed with the previous build, then the app replaced by this one on
the same data volume and the same Qdrant. Before the first pass the collection had no index on `section`. The first
refresh of each corpus read all 629 commits (396, 139 and 94, none skipped) and wrote 6,451 chunks, the count of an index
from nothing, in 61, 117 and 48 s one after another. After it the collection held the keyword index on `section` for all
6,451 points, and none lacked a section (message 1,458, stat 704, diff 4,289). A second refresh skipped all 629 commits in
2 s each and wrote nothing.

**Rejected.**

- *Labelling the chunks without cutting at the sections.* A chunk holding two sections takes the label of its first line,
  so 7% to 26% of the chunks a filter returned would hold the other kind of text, and a chunk holding the end of a message
  and the start of a diff would be missing from a search for either. A filter that is right for most chunks reads as exact.
- *A separate payload field for the part, beside `section`.* It would add a field to the point, the hit, the filter and the
  index for a value that `section` already stores and the result already prints. The cost of sharing is that the filter
  also matches a Markdown heading of the same text, in a search that spans more than one kind of corpus.
- *Two sections, the stat with the message.* The stat answers which files, the question that D-34 kept the stat for when
  the patch is off, and its words are paths. Folded into the message, a search for why something changed matches the list
  of files that contains the same names, which is the crowding the filter is for. The three sections are the three settings
  (`includeMessage`, `includeStat`, `includeDiff`). The cost is the small stat chunk above.
- *The header as a section of its own.* A chunk of four lines per commit.
- *Units for the sections.* An extraction unit has a number, which becomes the `#page=` anchor of a citation
  ([D-34](#d-34-a-commit-is-a-document) rejected a unit per file for this), and it forces a split only where the set has
  unit-aware boundaries on.
- *A setting on the source or the set to cut in sections.* A history source that did not set it would have a filter that
  matches nothing, and the labels would depend on a setting nobody knows to turn on.
- *A version in `CodeChunker.VersionFor`, chosen by path.* A workspace file under a folder named `commits` or `stashes`
  would take the history version. The content key of the unit is chosen by what the unit is, and it holds the version that
  its own pre-read check compares.
- *Bumping `CodeChunker.Version`.* It is in the key of every file of every corpus: 240,659 chunks on the installation
  (2026-10-21, [D-44](#d-44-the-chunker-version-has-a-part-for-markdown)) against 6,313 history chunks.
- *Keeping the vectors of the 74% of chunks whose text is unchanged.* The store has no call that reads a point back and
  writes it again under a new index, and the saving is about 5,000 embeddings, the size of the saving that D-44 judged
  too small for a store method, a test double and a repair pass.
- *A section value that is checked.* A value that no chunk carries matches nothing, as `language` and `symbol` do, and the
  Markdown headings, PDF and EPUB labels are values the server cannot list.

**Consequences.**

- The first pass after the upgrade reads and chunks each commit of every history source again, and embeds its chunks. A
  commit's chunks are deleted before the new ones are embedded, so a commit is missing from search while it embeds. Until
  the pass ends, the commits not yet redone have no section, and a search with `section` set returns only those that are.
  Returning to an earlier build chunks every commit again without sections, and upgrading again repeats it.
- The history corpora hold 3% to 14% more chunks.
- A stat or a short message is a chunk of a few hundred characters. The ranking of a search that sets no section changes
  with it, which the 470 queries above did not find to matter.
- A history source with the diff off has no `diff` chunks, and `section=diff` on it matches nothing with no message saying
  why. The tool description and [05](05-search.md#shape-of-a-query) say so.
- `section` is a payload field that every format can set, so it is indexed in every collection when a pass next creates its
  indexes. Markdown headings are many distinct values, and the labels of the other formats (`Page 3`, `Slide 3`,
  `Chapter 3`) are few. The size of the index in the collection of the installation has not been measured.
- The chunks that `neighbours` adds to `POST /api/context` are adjacent chunks whatever their section. A search for
  `message` with neighbours reads on into the stat and the patch.
- A stash's sections are `message`, `stat`, `diff` and `stat` again, because its list of untracked files follows its
  patch and is the stat's answer to which files. The document of an untracked file has none.

**Revisit when** a diff chunk, which holds no sha and no subject, ranks poorly in a search that sets no section: embedding
a chunk of the stat or the diff under the commit's subject, as heading context embeds a Markdown chunk under its heading,
would need the subject in each chunk's embedded text. Or when a search for everything but the diff is wanted, which a
filter taking a list of sections would give.

---

### D-50 A search can ask for a phrase, and Qdrant checks the stored text

**Status.** Accepted and implemented, 2026-11-14 (#326). Released in 0.7.0.

**Decision.** `POST /api/search`, `POST /api/context` and the `search_index` tool take a `phrase`: the words every hit
must contain, in that order. The request adds a `match.phrase` condition on the payload field `content` to the filter that
both prefetches and the final query use, so Qdrant reads the stored text of the chunks the query reaches and every chunk in
scope that holds the phrase is a candidate. `content` has no payload index and none is added. A blank `query` with a
`phrase` searches for the phrase. The returned window is centred on the phrase. A phrase with no letter or digit, or longer
than 500 characters, is refused (400 `Invalid phrase`, a tool error over MCP) because Qdrant matches the first against
nothing. What it matches and what it costs are in [05](05-search.md#exact-phrases).

**Why.** The sparse vector is a bag of terms with no positions, so the index cannot answer whether words follow each
other. The text of every chunk is stored, so the question can be asked of the text at query time, for the searches that ask
it, and index size, memory and indexing time stay as they were.

**Measured.** Against a live Qdrant 1.20.0 holding 261,135 chunks in 12 corpora, with phrases of 3 to 6 words taken from
random chunks.

The first design kept the hits of the usual candidate window whose text holds the phrase. 80 phrases per corpus were
searched for as the query in `hybrid` mode, and the chunk a phrase came from was inside a window of 400 for:

| | chunks | inside the window |
|---|---|---|
| docs | 297 | 100% (the window holds everything) |
| books | 28,535 | 75% |
| papers | 191,703 | 60% |
| code | 24,361 | 75% |

By the document frequency of the phrase's rarest word (estimated from 1,500 random chunks per corpus, the three larger
corpora): under 0.2% of chunks 93%, 0.2% to 2% 69%, 2% to 20% 53%. A window of 500 added 0 to 4 points. A short result
could not be told from a complete one.

The `match.phrase` condition, 12 phrases per corpus, `limit` 10, median milliseconds for one query (single runs on a
shared host):

| scope | chunks | `hybrid` without / with | `keyword` without / with |
|---|---|---|---|
| code | 24,361 | 79 / 900 | 27 / 363 |
| books | 28,535 | 90 / 770 | 24 / 294 |
| papers | 191,703 | 158 / 2,525 | 16 / 642 |
| every corpus | 261,135 | 129 / 2,646 | 18 / 417 |

The slowest query was a very common phrase over every corpus: 4.7 seconds in `hybrid`, 0.4 in `keyword`. The chunk a
phrase came from was returned for 35 of 36 phrases in that run and 59 of 60 in a second run on the papers corpus; the
second run's miss was a phrase in more chunks than the 160-candidate window holds. Qdrant selected the chunks that a
reference tokeniser (a word is a run of Unicode letters and digits) selected for all of 200 phrase variants on the docs
corpus. The condition was also run through the .NET client against a throwaway Qdrant 1.20.0 in `hybrid`, `semantic` and
`keyword` mode.

**Rejected.**

- *Keeping the hits of the candidate window that hold the phrase.* No added cost, and the recall above. It stays a
  possibility only for a caller who wants a substring match, which the by-word rule cannot give.
- *A full-text payload index on `content` with `phrase_matching`.* It makes the condition cheap and adds index size and
  memory to every collection, including those of corpora that never use a phrase. The largest corpus here has 191,703
  chunks. Not built and not measured.
- *Substring matching.* `refresh` would find `RefreshAsync`. Qdrant's unindexed condition is by word, and a substring test
  needs the text in the application, which is the first alternative.

**Consequences.**

- **Cost is paid at query time, by the searches that use `phrase`.** About 9 to 20 times a plain search on a large scope
  in `hybrid` mode, and 2.5 to 6.3 times less in `keyword` mode than in `hybrid`. The cost grows with the chunks in scope,
  which makes naming the corpus the first narrowing.
- **Matching is by word.** A run of letters and digits is a word, anything else separates words, case is ignored, the
  words are adjacent and in order. `chunk set id` finds `chunk_set_id`; `refresh` does not find `RefreshAsync`. There is no
  stemming and no folding of accents, ligatures or Unicode normalisation forms.
- **Phrase searches need Qdrant 1.15.0 or later**, where the condition was added. The bundled image is 1.20.0
  (1.20.1 as of 0.7.1). How an older external Qdrant answers one was not tested. A Qdrant release that changed how
  an unindexed phrase condition is evaluated would show as errors or empty results on phrase searches only.
- **Nothing limits how many phrase searches run at once.** Nothing limits searches in general either: no rate limit and no
  deadline on the Qdrant calls. A phrase search occupies Qdrant for the times above.
- **In `keyword` mode the candidates are the chunks that share a word with `query`**, and a query of only stop words and
  single characters has none. The result's note says so. With `hybrid` or `semantic` every chunk in scope that holds the
  phrase is a candidate, and a result shorter than `limit` is every match there is.
- **With the `section` filter ([D-49](#d-49-a-history-document-is-cut-in-sections-and-search-can-filter-on-them))** the two
  conditions both apply. They were not run together against a collection that has the `section` index.
- **No migration.** Nothing is chunked, embedded or indexed again, no fingerprint or extractor version changes, and the
  catalogue is as it was. `search_index` gains an optional argument, a result gains `phrase`, a request with neither a
  query nor a phrase is a 400 `Query or phrase is required` (was `Query is required`), and `ContextResult.query` is the
  query that ran.

**Revisit when** phrase searches are frequent enough that their cost shows: a full-text index on `content` with
`phrase_matching`, priced against index size per collection, or a limit on concurrent phrase searches. Or when a caller
needs matching inside a word.

---

### D-51 A Claude Code transcript is indexed as its conversation

**Status.** Accepted and implemented, 2026-11-14 (#327). Released in 0.7.0.

**Decision.** A `.jsonl` file whose first records have the shape of a Claude Code session transcript is read by an
extractor (`ClaudeTranscriptTextExtractor`) on any workspace source. Its document is the conversation: the user's and the
assistant's messages under a line naming the time and speaker, and one line for each tool call. Tool results, thinking,
compaction summaries, injected context and every bookkeeping record are left out. The walk gives such a file the document
cap and not the text cap. Any other `.jsonl` file is text, as it was. There is no new source kind and no setting. The layout,
the detection rule and the costs are in [04](04-ingestion.md#claude-code-session-transcripts).

**Why.** A list of suggestions asked for an assistant-conversation-log source, and the question was whether mounting the
folder already did it. It does not do it usefully. On one installation (2026-11-12) the folder held 1,066 transcripts
(4.95 GB, median 1.8 MB), 1,054 of them over the 256 KB text cap and recorded as skipped. User and assistant text is 1.4%
of the bytes, and a file has no blank lines for the chunker to split on, so with the cap raised the chunks are runs of JSON
records, most of them tool output.

**Measured.**

- **Detection.** A rule over the first 20 non-blank lines (a record with a string `sessionId` and a known `type`) matched
  all 1,066 transcripts and none of 2,204 other `.jsonl` files on the machine. The implemented rule takes a `user` or
  `assistant` record with a `message`, or a type only Claude Code writes, and took all of 1,121 transcripts and none of
  2,626 other files when run on 2026-11-14. A rule that needs a message missed 2 of the 1,121 within a 64 KB head, each
  opening with a pasted prompt over 100 KB; one that accepts any known type would take a log of another tool with a
  generic type and a session id.
- **Retrieval.** On 14 transcripts and 39 questions with a known answer, the conversation and tool-call lines answered a
  question about the conversation higher than the raw file did (a paired difference in reciprocal rank of +0.24 at 256
  tokens and +0.21 at 512, the intervals' lower bounds +0.001 and +0.048), from 175 chunks against 13,519. On the 14
  questions about a tool call the two did not differ by a margin the questions could resolve. The tables, the questions' construction and the limits are in
  [benchmarks](benchmarks.md#claude-code-transcripts-the-conversation-against-the-raw-file-2026-11-13).
- **Content.** Tool-call lines cost the conversation nothing measurable (+0.023, interval -0.041 to +0.105) and answer
  13 of 14 questions about a command or a file against 0 of 14 without them. Thinking blocks held text in 337 of 14,699
  (2.3%).
- **Appended files.** Of 11 files open for writing, 10 grew over 50 minutes and none was rewritten: the bytes before the
  growth were identical. Reading and extracting a 49 MB session took 0.65 s; 879 MB took 4.4 s at a peak working set of
  159 MB. A grown file's document grew by 4 to 21 KB in that time.
- **Secrets.** 355 of 1,067 transcripts held a secret-shaped string; 29 of the documents did
  ([10](10-security-secrets.md#what-a-transcript-corpus-holds)).

**Rejected.**

- *A source kind of its own.* The file walk, file identity, the settled key, cached text and re-indexing on change are what
  a workspace source with an extractor already does, and the measurements asked for nothing a source kind would add. It
  would have cost an API, a UI form, a migration and a second set of documents.
- *Indexing the raw file under a raised `max_file_bytes`.* 77 times the chunks for the same files and a lower rank for the
  conversation, as measured.
- *Registering the extractor for the extension alone.* Every `.jsonl` file would take the document cap (512 MB, not 256 KB):
  96 of the 2,234 other files on the machine are over 256 KB and are skipped today, and a training set would be read,
  hashed, cached and embedded. The check of the first records is what keeps those files as they were.
- *Keeping 200 characters of each tool result.* The conversation score moved by +0.051 (interval -0.025 to +0.158), 50% more
  chunks and about 51 MB more text over the 1,067 files.
- *Keeping the compaction summary.* It restates messages that stay in the file.
- *A "last activity" time in the header.* It moved with every record appended, tool output included, so every pass found
  the document changed and embedded the whole file. A test pins that a transcript that gained only tool output is not
  embedded again.
- *Reusing the chunks of a file that grew.* The indexer replaces all chunks of a changed file; a transcript is no different.
  The cost is in [04](04-ingestion.md#claude-code-session-transcripts).

**Consequences.**

- No migration, and `ExtractorVersions.Current` stays 6: the extractor has its own name in `file_texts` and no row exists
  under it. The version is one number for every extractor, so a later change to this extractor's output bumps it for
  all of them and extracts every cached document again.
- A transcript of 256 KB or less that an earlier version indexed as text (13 of 1,072 here) is read again on the first
  pass, because the settled key names an extractor that was chosen from the file's first bytes. The key of every other
  file is unchanged, so no other file is read again. A transcript over 256 KB was recorded as skipped and is read on
  the first pass. Each pass opens every `.jsonl` file of a source for its first 64 KB, settled or not (30 tracked in
  the largest repository on the maintainer's machine, 5 in the next).
- An uploaded `.jsonl` file is read by its first records as a workspace one is (from the release after 0.14.0; before it,
  it was stored as text). One already uploaded keeps its stored text until it is deleted from every corpus that holds it and uploaded again.
- The format is not documented and changed across the 27 Claude Code versions measured. The reader keeps what it
  recognises and skips the rest, so a change that renames `message` or `content` yields documents with less text and no
  error. A transcript with no message the reader keeps is recorded as empty ("no extractable text content").
- A message typed while the assistant works and never recorded again as delivered is retired by a later message of the same
  text, so a version that records only the typed copy shows "continue" once where it was sent twice.
- Other assistants' logs are not read. They are other formats; the rule for `.jsonl` leaves them as text.
- A session that is open is read again whenever it gains conversation, and embedded again whole.

**Revisit when** an open session's re-embedding is a cost people notice: chunks that a file keeps between versions would be
reused, which the indexer does not do for any format. Or when the shape of a transcript changes enough that the
reader's output loses messages, which the sniff would not report.

### D-52 Every search that ran is recorded, and an administrator can read the record

**Status.** Accepted and implemented, 2026-11-20 (#355). Released in 0.8.0.

**Decision.** `SearchService.SearchAsync` writes one row to a `search_log` table for each search that returns a result: the
key, the surface the search came in by (`mcp`, `api` or `context`), the corpora, the mode that ran, the query, the number of
hits, the first hit's score, the time taken, and whether the result was degraded or carried a note. A search refused before
it ran (an unknown corpus, an empty scope) is not a row. Rows wait in a bounded channel and a hosted service writes them in
batches, so a search never waits on the catalogue. A row that the full channel or the catalogue refuses is counted and
dropped. The Search history screen and `GET /api/searches` read the table. The endpoint needs the `admin` scope, lists newest
first, pages by row id, and filters by key, corpus, surface and "no results" in the query.

| Variable | Default | Effect |
|---|---|---|
| `DEXICON__SEARCHLOG__ENABLED` | `true` | `false` records nothing. Rows already written stay until retention removes them. |
| `DEXICON__SEARCHLOG__STOREQUERYTEXT` | `true` | `false` keeps each query's length and drops its text and the filters' text. |
| `DEXICON__SEARCHLOG__RETENTIONDAYS` | `30` | Rows older than this are deleted daily. `0`, or a negative number, keeps every row. A value above 36,500 counts as 36,500. |

**Why.** Nothing recorded what agents asked or whether the index could answer. A query that returns nothing leaves no trace
on the server, so a folder that was never indexed and the behaviour of the per-prompt hook on real prompts could only be
guessed. A one-off measurement of 2026-11-19 on the `docs` corpus, comparing the committed queries with prompts from other
projects' sessions, found no single similarity threshold that separated the two groups, so whether the index can abstain
on a prompt is a question for real traffic, which this table collects. That measurement is not yet a committed script, and
its figures are left out until it is.

**What it holds.** The query as it ran (for a phrase-only search, the phrase), cut at 500 characters, with its full length.
The context hook, once registered (it is opt-in), sends each prompt it handles in full, so rows hold prompts and anything
typed into one. Queries an agent sends over MCP are stored whether or not the hook is registered. The catalogue and every backup
of it carry them for the retention period ([10](10-security-secrets.md#what-the-search-log-holds)). The score is in the
units of the mode that ran, a cosine for `semantic`, the fused value for `hybrid`, so it is compared within a mode. The key
and the corpora are stored by the names they had then, with no foreign key, so a row outlives both.

**Filters, added 2026-12-26.** A row also holds the result limit, the path prefix, source, language, symbol, section and
phrase, each text cut at 500 characters, and whether every copy of a document was asked for, as one JSON value in `Filters`
(migration `SearchLogRecordsFilters`). Search history lists the filters, and Search again restores them and the limit. The characters returned per
hit are not recorded, because they do not change which hits are found. Rows written earlier hold NULL, which does not mean
that the search had no filter. Whether a caller then opened a result is not recorded: in 35 days of agent transcripts a
result was opened after 140 of 537 searches, and 10 of those reads went through Dexicon. The rest read the file from disk,
which the server cannot see.

**Consequences.**

- Migration `SearchesAreRecorded` adds the table and two indexes, and its down path drops the table. Rehearsed by hand on a
  copy of the 2026-11-15 backup catalogue (604 MB): applied at host start, then down and up again with
  `dotnet ef database update`. No script in the repository repeats it.
- Rolling back to an image without this change leaves the table, its rows and the migration history row in the catalogue.
  The older image ignores them and starts, and the rows keep their query text until they are deleted by hand.
- A write competes with indexing for the catalogue's single writer. One reader drains the channel (capacity 1,000). A batch
  the catalogue refuses is tried once more after 2 s, and a batch refused twice (each attempt waits up to the 30 s busy
  timeout) is dropped and counted. Rows still queued when the host stops are lost. `GET /api/searches` and the screen report the number dropped since start.
- The caller names its surface (`SearchRequest.Surface`). One that does not is recorded as `other` and shown as "Unnamed",
  and a test fails when a construction of `SearchRequest` under `src` leaves the property out.
- It records reads. Configuration writes stay in the log output (D-36), and the audit table listed in M5 stays unscheduled.
- A key cannot read the log, whatever its scopes: it holds what every key searched for.

**Revisit when** the table at the default retention is large enough to slow the screen, or when a key should see its own
searches.

### D-53 The configuration can be downloaded as a file

**Status.** Accepted and implemented, 2026-11-20 (#356). Released in 0.8.0.

**Decision.** `GET /api/config/export` (admin only) returns the configuration as one JSON document, and the Settings screen
downloads it. The document has `format` (`dexicon-config`), `version` (1), `exportedUtc`, `dexiconVersion` and four lists:

- `corpora`: each with its name, description, default filters, sources and chunk sets. A source is `workspace` or `githistory`,
  with its root path, the filters it sets for itself and, for history, its options. A chunk set has its provider, model, chunk
  size and overlap, boundary mode and pattern, the `unitAware`, `sentenceAware`, `headingContext` and `titleContext` flags (the last
  is null for a set made before that option) and whether it is the default.
- `modelProfiles`: provider, model, document and query templates, notes.
- `keys`: name, scopes, whether it reaches every corpus, the names of the corpora it reaches, and its expiry. A revoked key is
  not exported. An expired key is.
- `omitted`: one sentence for each corpus that holds uploaded documents, and for each stored setting that could not be read.
  A glob list that will not parse is written as unset, and a history source whose options will not parse is left out.

Everything is named and nothing is numbered. Corpora, chunk sets, profiles and keys are in name order ignoring case, sources are by kind (workspace first) and then root, and
rows that tie are ordered by how they are written. Properties are in a fixed order, every property is written (an unset one as `null`, which is what the OpenAPI
document says), and the text is indented, so two exports of one state differ only in `exportedUtc` and a diff of two files
shows what changed. The response is a download and carries `Cache-Control: no-store`.

**Why.** What is indexed, how it is cut and who may read it lived only in the catalogue, next to indexing state and uploaded
files. Rebuilding an instance on another machine, reviewing a configuration change in git and comparing two instances meant
reading the screens one by one. A file of names and settings can be read, diffed and kept.

**What it does not hold.** No id, count, state, job, file, vector, canary or framing record. No token hash, no key secret (a
secret exists only as a hash) and no admin password. No uploaded document: an upload source is left out of its corpus and
`omitted` says which corpus holds uploads. A test checks the written text for each of these.

**Consequences.**

- A property that is `null` means the source or corpus inherits; an empty list of globs is written as `[]` and selects or
  excludes nothing. The file keeps the two apart, as the catalogue does ([04](04-ingestion.md#sources): "Null and empty are different").
- The file names every key with its scopes and reach, the workspace paths of every source and the templates of every saved
  profile. Only an administrator can fetch it, and it is as sensitive as the Access page.
- Free text is written as typed: a description, a profile's notes and templates and a custom boundary pattern. A secret pasted
  into one is in the file.
- The file's names are its own, and a create request names some differently: a source's `rootPath` is `workspacePath`, its
  `kind` is the `gitHistory` flag, and a key's `expiresUtc` is `expiresInDays`. A reader of the file maps them.
- A change to the layout that a reader of version 1 would misread raises `version`. Adding a property does not.
- No migration and no schema change. The export reads corpora with their sources and chunk sets as split queries (one joined
  query would return each source once for every chunk set of its corpus), then the profiles, then the keys with the corpora
  they reach.

The file is read by the import ([D-54](decisions.md#d-54-a-configuration-file-can-be-read-into-an-instance-without-deleting-a-corpus-source-or-chunk-set)).

---

### D-54 A configuration file can be read into an instance without deleting a corpus, source or chunk set

**Status.** Accepted and implemented, 2026-11-20 (#357). Released in 0.8.0.

**Decision.** `POST /api/config/import` (admin only) takes a configuration file ([D-53](decisions.md#d-53-the-configuration-can-be-downloaded-as-a-file))
as its body. Without `apply=true` it is a dry run that changes nothing, and with it the file is applied. Both answer with the
same list: one item for each corpus, source, chunk set, model profile and key in the file, and one for each corpus or source here
that the file does not name. An item has a `kind`, a `name`, an `outcome` and a `detail`. The outcomes are `create`, `update`
(made, or with a dry run would be), `unchanged`, `not imported`, `extra`, `refused` and `failed`, and the answer counts them.

- A corpus is matched by name, ignoring case. One that is not here is made with `CorpusConfiguration.CreateCorpusAsync`, with
  the file's description and default filters and a default chunk set taken from the file's default set, or the first by name
  when none is marked (its provider, model, chunk size, overlap and boundary mode). The embedding model is probed, as for any
  corpus. A name is trimmed, as the create request trims it.
- A corpus that is here has its description, when the file has one, and its default filters updated with `UpdateCorpusAsync`.
  A file with no description leaves the one here alone. The update replaces all four default filters with the file's four, so a
  file that sets none clears them, and the item names the filters that differ.
- A source is matched by its kind and its root, compared in the spelling a source is stored in (`docs/.` and `x/../docs` are
  `docs`; case is ignored only where the filesystem ignores it). One that is here is updated with `UpdateSourceAsync`, and a value the file leaves
  unset that the source sets is cleared, so the source inherits as the file says. One that is not here is added with
  `AddSourceAsync`. A list that is `null` in the file inherits, and one that is `[]` selects or excludes nothing; both are kept.
- Each change goes through those methods, so it is judged by the rules the screens and the agents' tools are judged by. A change
  they refuse is reported as `refused` with their reason, and an error that is not a rule is reported as `failed`. Neither stops
  the rest of the file. A change queues the refresh that the same change from a screen queues.

**What it does not do.**

- It deletes no corpus, source or chunk set. A corpus or source here that the file does not name is reported as `extra` and left
  alone. Removal stays with the approval and `destroy` paths ([D-39](decisions.md#d-39-agents-ask-for-removals-and-a-person-decides),
  [D-40](decisions.md#d-40-detaching-a-document-has-a-scope-of-its-own)).
- It reads one chunk set, the default set of a corpus it makes. A set that is here is compared and reported `unchanged` or
  `not imported` when it differs. A set that is not here is `not imported`, because adding one starts a backfill. The boundary
  pattern and the `unitAware`, `sentenceAware` and `headingContext` flags of that default set are not applied, since a corpus is not
  made with them, and the item names the ones the file carries.
- It reads no model profile and no key. Each is `not imported`.
- A dry run applies none of the rules of a change and probes no embedding model, so a refusal is known when the file is applied.

**Why.** The file of D-53 had no reader, and rebuilding an instance from it meant making each corpus and source by hand. Going
through `CorpusConfiguration` keeps one set of rules for every way in, and refusing to delete keeps a file that is older or
smaller than the instance from removing what it does not mention.

**Consequences.**

- Applying a file to an instance that holds data queues a refresh for each source added or changed, and one for each corpus
  whose default filters change and that has sources. On a large instance that is hours of work. A filter that is narrower than
  the one it replaces removes the files it now excludes from the index when the refresh runs, as it does from a screen
  ([D-36](decisions.md#d-36-a-configure-scope-agents-set-up-what-is-indexed)); the items for a filter change say so.
- An apply cannot be undone as a whole. What it made is removed through the removal paths, and an update is changed back by
  applying the file that held the earlier values.
- Items follow the file: each corpus, then its sources in the file's order, its chunk sets by name and the sources of it that
  are here and not in the file; the corpora here that the file does not name come after the last corpus. A file written by the
  export is in name order. A file written by hand
  can leave out a list or a block of filters, and is read as having none of it.
- These refuse the whole file (400) before anything is made: another `format` or `version`, a null entry in any list (a glob included), a corpus
  with no name or named twice (ignoring case and surrounding space), a source with no `rootPath` or with a kind other than
  `workspace` or `githistory`, and a corpus that lists one source twice under spellings of one folder.
- A step that fails for a reason that is not a rule is reported `failed`, and the catalogue is read again before the next corpus, so
  what the failed step left tracked is not saved with it.

**Revisit when** keys or chunk sets are to be read: the first needs a way to make a key without a secret and give it one on the
Access page, and the second needs chunk set creation out of its endpoint.

---

### D-55 A corpus and a key can be renamed, by the administrator

**Decided 2026-12-17.** `PUT /api/corpora/{name}/name` and `PUT /api/tokens/{id}/name`, both admin only, with a
**Rename** control on the corpus page and in the key list.

A corpus is held by id everywhere it is stored: chunk payloads, chunk sets, sources, jobs and key mappings. Vector
collections are named for the model. A rename therefore re-embeds nothing: it updates the corpus row, and the
removals waiting on it. The new name passes the rules a new corpus's name does, and a change of case alone is
accepted.

**What stops finding it.** A name is how a corpus is addressed, so whatever holds the old one is told the corpus is
unknown, until the name is given to another corpus, which it then reaches without an error:
an agent's instructions, `DEXICON_CONTEXT_CORPUS` in a hook's settings, a script. A configuration export taken before
the rename matches by name, so importing it makes a second corpus under the old name. The dialog says this before it
saves. There is no alias for the old name, and it is not reserved.

**Records.** The search log and a decided removal keep the names they had then. A removal still waiting for a
decision is renamed with its corpus and with its key, so the approval screen names what it would act on and who asked.

**Not offered to keys.** `configure_corpus` does not rename: a rename breaks other agents' references, so an agent's
request for one belongs behind an approval.

### D-56 A key's configuration changes can wait for approval

**Status.** Accepted and implemented, 2026-12-17.

**Decision.** A key can hold `configure-with-approval` in place of `configure`. It is listed the configure tools and
`configure_status`. Each `configure_corpus` or `configure_source` call is checked and recorded in `config_requests`
with a one-line reason, and nothing changes until an administrator approves it
([06](06-mcp-surface.md#changes-that-wait-for-approval), [08](08-ui.md#approvals)). The API refuses a key both
configure scopes.

**Why.** `configure` reaches the whole workspace ([D-36](#d-36-a-configure-scope-agents-set-up-what-is-indexed)). An
administrator who wanted an agent to set things up, and to see each step first, could only grant all of it or none.

**A scope, so that** existing keys behave as before and the key list shows which keys ask.

**The request is the tool's arguments.** Filing, listing and approving run the method a `configure` key's call runs,
checking only for the first two. The rules an agent's change is held to therefore apply as they stand at approval:
`.gitignore` cannot be turned off, the folder must exist inside the workspace, the key must still reach the corpus.
A setting the request did not name is read at approval, so an administrator's change made in between stays. One sent at
the value it already had is dropped when the request is filed, for the same reason (`maxCommits` and
`keepIndexed` stay together, since the second applies only with the first). A setting the request keeps replaces
what is there, and the card shows the value being replaced.

**What the card shows is what is applied.** A character that displays as nothing, reorders text or passes for a space
is written as its code point, and a pattern, folder or new corpus name names its characters outside ASCII, since some
look like ASCII ones. An empty include list is shown as lifting the filter.

**Separate from removals** ([D-39](#d-39-agents-ask-for-removals-and-a-person-decides)): its own table, service and
endpoints. A removal is a kind and a target id, and its code treats every kind it knows as something to delete.

**One request for a corpus and its folder.** `configure_corpus` takes `folder` with `create`, for both scopes. A
folder can otherwise be asked for only after the corpus exists, which is two approvals.

**Limits.** `list_folders` answers without approval. Rename ([D-55](#d-55-a-corpus-and-a-key-can-be-renamed-by-the-administrator))
and removals are not among these requests. A request from a key that has since been revoked, has expired or holds
neither configure scope cannot be approved, only rejected.

**Rolling back.** An older build does not know the scope: its Access page sends it back with any change to such a key's
scopes and is refused. Take it off those keys first; a `PUT` of a list without it is also accepted.

---

### D-57 A migration grants no scope, and a release names the keys its scope changes affect

**Status.** Accepted, 2026-12-23. Applies to releases after 0.9.0.

**Decision.** Two rules, for what a release does to existing keys.

1. A migration, or code that runs at startup, does not add a scope to a key's stored list or widen the corpora a key
   reaches. When a release moves something a key could do into a scope the key does not hold, existing keys are left
   as they are and lose it.
2. A release that changes what an existing key can do through its scopes or reach says so under **Upgrading** in
   `CHANGELOG.md`. This covers a capability moved into another scope, a scope that allows more than it did, a new tool
   or endpoint under an existing scope, and a change to the corpora a key reaches. The entry says:
   - which keys are affected, as a condition on scopes or reach that an operator can check on the Access page or in
     `GET /api/tokens`, for example "a key that holds `ingest` without `destroy`" (revoked and expired keys are listed
     there too);
   - what those keys can no longer do, or can now do;
   - what to grant or take away to keep the earlier behaviour;
   - what changes for those keys if the release is rolled back.

The 0.9.0 entries on replacing a document and on rolling back to 0.8.4 have this form. The first names keys without
`destroy`, says they can no longer replace a document and says to grant `destroy` on the Access page; the second says
a rollback lets `ingest` keys replace documents again.

The first rule prevents a grant. The second only discloses: when a release widens what a scope allows, every key that
holds the scope gains the capability at the upgrade, and the entry is how the operator learns which keys those are.

**Why.** A grant by migration leaves no trace. After `GrantDestroyToIngestKeys` (0.6.7) appended `destroy` to every key
that held `ingest`, a key given the scope there cannot be told from one given it on the Access page, as the migration's
summary says, and its `Down` restores nothing. So an operator cannot find the keys that hold a scope nobody chose, and
cannot take it back from them alone. [D-43](#d-43-detaching-a-document-deletes-it-when-no-corpus-holds-it) (0.6.10) then
made a detach delete the document when no other corpus holds it. The keys given `destroy` at 0.6.7 to keep detaching
could delete documents from then on, and the 0.6.10 entry described the deletion without saying which keys could cause
it.

Leaving keys unchanged has a cost: a script or agent that relied on a moved capability is refused after the upgrade
until someone grants the scope. The Upgrading entry is what tells the operator to expect that.

**What it covers.** A key's scopes (`tokens.Scopes`) and its reach (`tokens.AllCorpora` and `token_corpora`). The first
rule is about what writes them at upgrade; the second is about the effect of a release, whatever code causes it,
including a change to request-time code such as the D-36 rule that adds a corpus a key creates to its mapping.
`Scopes.Bootstrap` is applied only to a key adopted from `DEXICON__BOOTSTRAP__TOKEN` for the first time: re-adopting an
id that exists sets its secret and clears its revocation and expiry, and leaves its scopes and reach as they were
(`TokenService.AdoptAsync`). Editing `Scopes.Bootstrap` therefore changes no existing key; the entry says what a key
adopted afterwards holds.

**Where it does not apply.** A migration that removes a scope from a key's stored list, or that renames a scope in every
key without changing what it allows, is outside the first rule. Its Upgrading entry names it, as for any migration that
cannot be undone, and says what an older release does with the stored names. `StripAdminFromExistingKeys` is the only
migration so far that removed a scope: it removed `admin` from keys, which `TokenService` already refused to honour for a key, so the stored
scopes came to match what each key could do. Clearing a revocation on re-adoption is documented under
[D-40](#d-40-detaching-a-document-has-a-scope-of-its-own) and is not a scope or reach change.

**Earlier migrations.** `GrantDestroyToIngestKeys` stays as it ran. `KeyReachIsExplicit` (0.6.10) kept every key's reach:
a key with no corpus rows reached every corpus before it ran, including one that a corpus removal had emptied, and
was set to reach every corpus. The 0.6.10 entry named that case and said how to find such keys with `GET /api/tokens`.

**Rejected.** Shipping every widening under a new scope, so that a key gains nothing at an upgrade. Scopes would
multiply with each release, and each new scope makes a rollback harder: an older build refuses a scope change that keeps
a scope it does not know, as 0.8.4 does with `configure-with-approval`.

**Revisit if.** A release has to move a capability that a key adopted from the environment uses by default, so that
every install relying on that key would stop indexing at the upgrade until someone opens the Access page.

---

## Resolved questions

| # | Question | Needed by | Current lean |
|---|---|---|---|
| ~~Q1~~ | ~~Licence — Apache-2.0 or MIT?~~ | — | **Resolved** — Apache-2.0, see [D-14](#d-14-licence) |
| ~~Q2~~ | ~~Repository name and GHCR namespace~~ | — | **Resolved** — see [D-17](#d-17-name) |
| ~~Q3~~ | ~~Default embedding model — `nomic-embed-text` or `embeddinggemma`?~~ | — | **Resolved** — `embeddinggemma`, which won both sweeps. See [benchmarks](benchmarks.md) |
| ~~Q4~~ | ~~Should `index_refresh` require the `ingest` scope, or be admin-only?~~ | — | **Resolved** — `ingest`, granted per key and off by default, with the tool hidden from keys that lack it. See [D-28](#d-28-an-admin-password-and-scoped-api-keys) |
| ~~Q5~~ | ~~Git history indexing in v1?~~ | — | **Resolved** — yes, as a source kind of its own. See [D-34](#d-34-a-commit-is-a-document) |

---

### D-58 The runtime moves from .NET 10 LTS to .NET 11 STS

**Status.** Accepted, 2026-12-23. Applies from 0.10.0. Supersedes the choice of .NET 10 and the rejection of .NET 11 in
[D-02](#d-02-net-10-lts).

**Decision.** The solution targets `net11.0`, `global.json` selects the 11.0 SDK, the image builds on
`mcr.microsoft.com/dotnet/sdk:11.0-alpine` and `aspnet:11.0-alpine`, and the packages versioned with the runtime
(`Microsoft.Extensions.*`, EF Core, `Microsoft.AspNetCore.*`, `Serilog.AspNetCore`) are at 11.x.

**Why.** D-02 rejected .NET 11 because it offered nothing and its support ends on the same date as .NET 10's
(2028-11-14). Two dependencies changed that:

- `ModelContextProtocol.AspNetCore` 2.5.0 requires `Microsoft.Extensions.*` and `System.*` 11.0.1 on every target
  framework, and its release notes say 2.4.x is no longer serviced. On `net10.0` those packages replace the 10.x
  assemblies of the shared framework (#394, #430).
- OllamaSharp 5.5.4 and later require `Microsoft.Extensions.AI` 11.1.0, which is held to a net11.0 app by the same
  reasoning.

Staying on .NET 10 meant either holding both packages at versions their authors no longer service, or running 11.x
assemblies beside a 10.x runtime.

**Order of releases.** The move was made in the middle of three releases so that a regression can be placed on the
framework or on the packages by comparing images: 0.9.2 (every package current on `net10.0`), 0.10.0 (the framework and
the packages it forces, with other packages unchanged), then a release that updates the remaining packages. The
dependency list of each release is kept with its release evidence.

**Consequence.** .NET 11 is STS. Support for it ends 2028-11-14. The OpenAPI document is generated as 3.2.0 instead of
3.1.1, and `SearchHit.location` is typed `string` where it was `["null","string"]`; the property is computed from the
file path and is never null.

**Rejected.** Staying on .NET 10 with the 11.x packages (the mixed state of #394); holding the MCP SDK at 2.4.1.

### D-59 Document keyword vectors store saturated term frequency

**Status.** Accepted, 2026-12-24. Revises the stored values of [D-07](#d-07-client-side-term-frequencies-with-modifier-idf); the
encoding of a query is unchanged.

**Decision.** A chunk's sparse vector stores each term count `tf` as `tf * (k1 + 1) / (tf + k1)` with `k1 = 1.2`, the
term-frequency curve of BM25 without its length normalisation (`SparseEncoder.EncodeDocument`). A query's sparse vector
keeps raw counts (`SparseEncoder.Encode`). IDF is still applied by Qdrant through the `idf` modifier. Every chunk point
carries `sparse_weighting: saturated`, and a start-up pass rewrites the sparse vectors of older points in place from
their stored counts and marks them ([04](04-ingestion.md#sparse-encoding)).

**Why.** Measured on 2026-12-24 over a copy of a live collection, with the rule fixed and hashed before any judgement
was made. 204 queries were taken from the search log of one instance: 126 and 30 on two code repositories, 21 on a
commit history, 17 on a book library and 10 on this documentation. Each arm returned its top 10 with the production
query (dense and sparse prefetch, DBSF fusion, distinct titles), run with exact search in Qdrant so that index
approximation did not differ between arms. The pooled results of all arms were graded 0, 1 or 2
without the arm's name by Claude (Sonnet 5.5); a second grader re-graded a seeded draw at 15% (586 items, 13.6% of the pool), with exact agreement
0.749 and quadratic-weighted kappa 0.772. The ideal ranking of each query is built from every graded result of the five
arms registered (4,317 results).

| | nDCG@10 | success@3 |
|---|---|---|
| raw counts (production before this change) | 0.565 | 0.637 |
| saturated, `k1 = 1.2` | 0.730 | 0.789 |

The paired difference in nDCG@10 is +0.165 (95% bootstrap interval +0.139 to +0.192). 153 queries improved by more than
0.01, 36 got worse by more than 0.01 and 15 changed by 0.01 or less. By corpus: +0.180 and +0.142 on the code repositories, +0.122 on the
commit history, +0.170 on the books and +0.138 on the documentation. The rule asked for at least +0.02 with an interval
above 0 and no corpus of 20 or more queries below -0.02. The registered prediction was -0.01 to +0.02. Of the 1,079 hits that
left a top 10, 693 were graded 0, and 272 of those were C# chunks. That they repeat a query term often was not checked.

**Not measured.** One value of `k1`; no length normalisation; the keyword-only search mode; chunk sets of other
embedding models; queries from other instances.

**Rejected.** Saturating the query as well (not measured, and a query rarely repeats a term); re-encoding older chunks
from their stored text (a set with heading context embeds text that the payload does not hold, so the stored counts
are the only exact source); bumping the chunker version to re-embed everything (it would re-embed every chunk to change
only the sparse values).

### D-60 New chunk sets embed each file under its title

**Status.** Accepted, 2026-12-25. Decides the first follow-up of
[D-45](#d-45-embeddinggemma-2-has-a-built-in-framing-and-is-not-the-default).

**Decision.** A document template can contain `{title}`, and the built-in templates of `embeddinggemma` and `embeddinggemma-2` are
`title: {title} | text: {text}`. A chunk set has a title context setting (`chunk_sets.TitleContext`). With it on, `{title}` is the
title of the file; with it off, it is the word `none`, which is what the template held before. A new corpus has it on, and a new set
in an existing corpus takes it from the default set, or has it on when the default set has no value. Existing sets hold null, which
embeds as off. Turning it on queues a refresh of the set.

**The title** is the file name without its extension for a PDF, DOCX, PPTX, EPUB or HTML file and the relative path for any other
file, up to 200 characters from the end. This is the rule that was measured, apart from the limit. A commit has no title; the
measurement gave it its subject line.

**Why.** Measured on 2026-12-24 on top of saturated keyword weights ([D-59](#d-59-document-keyword-vectors-store-saturated-term-frequency)):
nDCG@10 +0.023 (95% interval +0.013 to +0.034) over 204 queries, 105 better and 45 worse
([benchmarks](benchmarks.md#keyword-weighting-title-framing-and-a-reranker-2026-12-24)). Over the same queries success@3 was 0.779 with
titles and 0.789 without. On the 21 commit history queries, included in those figures, nDCG@10 was 0.022 lower with titles, so
history is left untitled.

**Existing sets are left alone** because the gain is small and the cost is an embedding of every chunk: about 15 hours for the
686,212 chunks measured. With the setting off, `{title}` is written out as `none` before the template enters a file's fingerprint
(`ModelTemplates.WithTitles`), so the fingerprints are the ones the set already has and an upgrade embeds nothing again. The exception is a set whose model has a
saved profile that already held the text `{title}`, which was sent as it stood: its files are embedded again with `none`, and `/healthz`
lists the set in `changedFramings` until a full reindex.

**The framing record leaves titles out.** `FramingRecorded` ([D-47](#d-47-a-chunk-set-records-the-document-template-it-was-embedded-with)) and the
comparison `/healthz` makes hold the template with `none`. The setting belongs to the set and not to the model's profile, and a
change to it reaches the vectors through the fingerprints, as heading context does. A profile edit that only replaces `none` with
`{title}`, or the reverse, is therefore not reported when the rebuild it queues fails; the next refresh of a set with titles finds its files changed.

**Consequences.**

- A set whose model has a saved profile without `{title}` gets no titles until the profile is edited, and saving the profile rebuilds
  every set on the model. The chunk set form says when the chosen model's template has no `{title}`.
- A search over a set with titles and one without compares vectors embedded with different framings. The effect was not measured.
- 0.11.0 and earlier ignore the column. After a rollback, a set with titles on that uses the built-in template of `embeddinggemma` or
  `embeddinggemma-2` is embedded again without them at its next refresh. A saved profile that holds `{title}` is sent with that text as
  it stands, so take it out of the profile before rolling back.
- An import makes a corpus with the title context the file gives, and with it on when the file gives none.

**Not measured.** `embeddinggemma-2` with titles in hybrid search, other embedding models, titles for commit history other than the
subject line, and the rule for HTML files that are source code, whose title is the file name alone.

**Rejected.** Turning titles on for existing sets (the cost above, without the owner's choice of when); a second pair of built-in
templates for titled sets (two strings to keep equal where one placeholder does it); the title in the embedded text in front of the
chunk, as heading context does it (not what was measured, and the model has a place for a title).

### D-62 Parts of the first design that are not built

**Context.** A review on 2026-12-30 compared the build with the first design, at commit `1dfc556`, and found features that
had been left out with no recorded decision. The ones that were then built are per-run lists of failed files, key expiry on the
Access page, a test that secrets stay out of the log and a backup restore test on pull requests.

**Decision.** The rest are not planned. Each can be reopened.

| First design | What the build does |
|---|---|
| Syntax highlighting in search results | A result is shown as plain text, with the words of the query marked. |
| `Ctrl/Cmd+K` opens a corpus switcher | `/` goes to the search box, and corpora are chosen there and on the Corpora page. |
| An estimate of the time a job has left | A running job shows its phase, current file and counts. |
| The backoff count and next retry time on a degraded job | The job shows as degraded with its reason. |
| A table comparing embedding models in the new corpus dialog | The dialog lists the installed models with their size and, once measured, their chunk size. |
| Deployment settings edited on screen | The default model, refresh interval, concurrency limits and upload sizes are set in the environment. |
| Qdrant version and collection count, and the model's residency and latency, in the header's status panel | The panel shows each service's address, whether it answers, and problems with chunk sets' models. |
| The UI says when it has fallen back from live events to polling | The header says `reconnecting`, and the Jobs tab polls whether or not the event stream is up. |
| A `media_type` search filter | Search has no media type filter. |
| `ttlMs` on MCP tool lists and resource reads | None is set. |
| A `Redact` helper over every log sink and error response | There is no such helper. A test checks that passwords, sessions and key secrets do not appear in the log. |
| Refusing to start when the configured embedding model is not the one Ollama reports | The server starts, and reports a missing or changed model in `/healthz` and the header. |

**Why the last one differs.** Each chunk set records its own model
([D-21](#d-21-chunk-sets-not-corpus-level-chunking)), so one missing model leaves the other sets searchable. Refusing to start
would stop search for all of them.

### D-63 Documents are read in a child process

**Status.** Accepted and implemented, 2026-12-30.

**Context.** PdfPig 0.1.16, the latest release, resolves a PDF's page tree by recursion with no limit, so a deeply nested
file overflows the stack. .NET cannot catch a stack overflow: the server ended, and ended again on every refresh of a
folder that held the file. The extraction budget also could not stop a parser that computed without reading, and nothing
bounded the memory one document could use.

**Decision.** PDF, DOCX, PPTX, EPUB and HTML files are read in a child process, one for each file. The child is the server
executable started with `--extract-document`. It runs the same extractor and writes one JSON reply to standard output. The
server gives it a heap limit (`DEXICON__INDEXING__EXTRACTIONMEMORYMB`, 2,048 MB by default), removes its `DEXICON*`
environment variables, and kills it 15 seconds after the extraction budget. A child that ends with "Stack overflow" on
standard error is a verdict on the file. Any other exit without a reply is retried on a later pass. Transcripts and text
files stay in the server, which reads them with its own code.

**Alternatives.**

- *Checking the page tree before PdfPig opens the file.* It needs a second PDF parser that agrees with the first about
  damaged files, and it covers one recursion of several.
- *Waiting for a PdfPig release.* Its main branch guards this recursion and several others, unreleased on 2026-12-30.

**Consequences.**

- Each extraction starts a .NET process. Text that was read is cached by content hash, so a later pass starts no
  process for it until the extractor version changes. A file that fails for a reason other than its content starts one on
  every pass.
- The memory limit is per process. With `MaxConcurrentExtractions` at 4, indexing and uploads can each have four.
- The child is not a sandbox. It runs as the same user with the same access to the filesystem.
- The largest real documents measured peaked at 1.34 GB (12.8 million characters of PDF text) and took up to 57 s.

### D-64 A tool that lists the files of a corpus

**Context.** An agent could search a corpus and read a file whose path it had, but not ask what
files the corpus holds. A question such as "which books are here on this subject?" was answered
from whichever files the searches happened to return.

**Decision.** `list_files(corpus, pathContains?, limit, offset)`, listed for a key with `search`.
It reads the catalogue through the query the web UI's file list uses.

**Rejected.** An argument on `list_corpora`, which would give one tool two replies of different
shapes, one of them paged. Adding the file list to the corpus resource, because not every client reads
resources.

### D-65 Results with identical text are one result

**Context.** A file copied into other folders has a different path in each, so the one-hit-per-title rule treated each
copy as a document. The copies score the same or nearly so and take consecutive places. A search aimed at one such group on a live
corpus returned four identical passages in eight results. On 2026-12-31 the indexed corpora held 121 byte-identical
extra copies among about 41,000 files, at most four of any one file.

**Decision.** With `distinctTitles` on, search compares the text of the candidate passages, ignoring line endings. A
hit that repeats the text of a kept hit is not returned, and the kept hit names its file in `sameTextAt`. The
comparison is made at query time, so no corpus is indexed again.

**Rejected.**

- *Comparing whole files by their content hash.* It needs a catalogue read for every candidate, and it misses a passage
  shared by two files that differ elsewhere, which a result list repeats in the same way.
- *Collapsing passages that are nearly the same.* It needs a threshold that has not been measured, and a reader
  sometimes wants both versions.
- *A separate switch.* **One hit per title** already means that a result list does not repeat itself, and turning it off
  returns every hit.

**Consequences.**

- A copy edited inside the matching passage, or cut into passages differently, is still returned on its own.
- `sameTextAt` names the copies found among the candidates of one search, which is not every copy in the index.
- A file that has the text of a kept hit is treated as a copy of it, so its other passages that the kept document also
  has are left out.
- `POST /api/context` includes the text once and does not name the other files.

### D-66 Similar passages are asked for by place, and compared by stored vector

**Context.** A result that is near what a reader needs often has neighbours that are nearer: another explanation, or
another implementation of the same thing. Finding them meant writing a new query from the text of the result.

**Decision.** `POST /api/similar`, a **More like this** button and a `find_similar` MCP tool take a passage that is
already indexed and query Qdrant with its stored vector. They return at most one passage for each other file, up to the
limit. The passage's own file is left out of the query, and so is any chunk with the same text as one of that file's
other chunks.

**Rejected.**

- *Searching with the passage's text as the query.* It embeds text that is already embedded, under the query template
  and not the document one, and its keyword half matches the passage's common words.
- *A parameter of `search_index`.* Every other argument of that tool describes a query. [D-11](#d-11-five-mcp-tools)
  counts each tool as a cost on every turn, and a short seventh tool was judged cheaper than a second mode of the first.
- *Passages from the same file.* Its neighbouring chunks overlap the passage and would fill the list. `get_context`
  reads them.

**Consequences.**

- Only corpora on the passage's embedding model are searched.
- A chunk set with title context compares vectors that include the file's path or title, so files with similar names
  can rank higher than their text alone would put them.
