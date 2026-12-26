# Overview

## The problem

A coding agent working in a local repository finds files by searching for text or by path.
That fails when the question is about an idea, such as *"where do we handle token
refresh?"* or *"what does the spec say about retention?"*. The answer may use words the
agent would not guess, sit in a file it has no reason to open, or be inside a PDF that grep
cannot read.

Searching by meaning needs a vector index, and running one usually means putting together a
vector store, an embedding service, an ingestion pipeline, a schema and an adapter for the
agent. Dexicon supplies all of these, started with one command.

## What Dexicon is

A single service that:

1. **Indexes** folders of source code and documents, uploaded files (PDF, DOCX, PPTX, EPUB,
   HTML, Markdown, text), a git repository's history and Claude Code session transcripts.
   It stores them in Qdrant, using Ollama for embeddings unless you configure OpenAI or
   Azure OpenAI.
2. **Searches** them by meaning and keyword together, and returns each result with its
   `file:line` location.
3. **Offers** that search to agents over MCP (streamable HTTP) and to people through a small
   web UI.
4. **Limits** each API key to the corpora you give it (all of them, or the ones you tick),
   so agents or people sharing one deployment see only what their key allows.

## Who it is for

- Mainly, a developer using Claude Code on local repositories who wants to search code,
  documentation and reference PDFs by meaning, on their own hardware, with nothing leaving
  the machine.
- Also a small team sharing one Dexicon, with a key for each agent and some reference
  material that all of them can read.

## Scope

**In scope**

- Indexing folders from read-only bind mounts, respecting `.gitignore`, with refreshes that
  re-embed changed content.
- File upload and ingestion for the document formats listed above.
- Git history as documents (one per commit, and with `includeStashes` one per stash) and
  Claude Code session transcripts read as conversations ([Ingestion](04-ingestion.md)).
- Semantic and keyword search, limited to what the calling key can reach.
- An MCP server (streamable HTTP) with search and catalogue tools.
- A web UI for corpora, API keys and what each one reaches, indexing, and trying searches.
- A Docker Compose file that starts Dexicon, Qdrant and Ollama.

**Out of scope**

There are no plans to add these.

| Not doing | Why |
|---|---|
| Chat, agents, LLM orchestration | Dexicon retrieves text. The agent that calls it does the reasoning. |
| Reranking models, query rewriting, HyDE | Each adds another model and more latency, and a caller can often get better results by writing a better query. To be reconsidered only with measurements. |
| OCR of scanned PDFs | Needs a vision model and GPU capacity. Only PDFs with a text layer are supported, and Dexicon reports when a PDF yields no text. |
| Graph or AST-level code analysis | Search works on chunks of text. Symbol names are extracted as metadata, and there is no call graph. |
| Fetching content over the network (an issue tracker, a wiki, a remote repository) | Rejected in [D-34](decisions.md#d-34-a-commit-is-a-document). Clone into the workspace mount and keep the clone up to date from the host ([how](04-ingestion.md#following-a-remote-without-dexicon-fetching)). |
| Hosted embedding as the default | Dexicon is meant to run locally. OpenAI and Azure OpenAI are available as [options](04-ingestion.md#embedding-providers), and nothing leaves the machine unless you configure and use one. |
| SSO, OIDC, user accounts | Authentication is an admin password and API keys ([Auth](07-auth.md)). |
| Horizontal scaling, high availability, sharding | Dexicon runs as one container with one Qdrant instance. A larger deployment needs a different tool. |

## Design principles

Later design choices have to respect these.

1. **A search that ends up with no corpus is an error.** It does not return an empty result
   or search everything. A search that names no corpus covers the corpora its key reaches,
   and every query sent to the vector store filters on `corpus_id`. See
   [Search](05-search.md) and [Auth](07-auth.md).
2. **The embedding model is part of a collection's identity.** Changing the model or its
   dimensions requires a new collection and a rebuild, so vectors from different models are
   never mixed.
3. **Every fallback is reported.** When Dexicon falls back to keyword search, finds no text
   in a PDF or skips an oversized file, it logs a warning and shows it in the UI. Without
   that, a broken feature looks the same as one that is turned off.
4. **One bad file does not stop a scan.** A file that cannot be embedded is recorded and
   skipped.
5. **Secrets are handled from the start of the project.** See
   [Security and secrets](10-security-secrets.md).

## Success criteria

Dexicon v1 is done when, on a clean machine:

- `docker compose up` gives a working UI, API and MCP endpoint, with no manual step beyond
  copying `.env.example` to `.env`.
- `claude mcp add --transport http dexicon http://localhost:8477/mcp --header ...` connects,
  and `search_index` returns relevant chunks from a repository indexed through the UI.
- A repository of tens of thousands of files indexes without manual intervention, and a
  later refresh re-embeds only what changed. This was measured on a repository of 27,001
  files: 26,992 files and 63,540 chunks were indexed in one unattended pass, and a later
  refresh that found one changed file re-embedded only that file, as 11 chunks.

  The requirement is that a repository of this size indexes unattended and that the cost of
  a refresh is in proportion to what changed. The number of files is not a target in itself.
- A key cannot read content from a corpus it does not reach, through any interface, and a
  test checks this.
