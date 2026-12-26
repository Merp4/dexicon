# Overview

## The problem

A coding agent working in a local repository finds files by searching for text or by path.
That fails when the question is about an idea, such as *"where do we handle token
refresh?"* or *"what does the spec say about retention?"*. The answer may use words the
agent would not guess, or be in a PDF that grep cannot read, or in a file the agent has no
reason to open.

Searching by meaning normally means setting up and connecting several components, including
a vector store and an embedding service. Dexicon includes them and starts with one command.

## What Dexicon is

Dexicon is a single service. It indexes folders of source code and documents, uploaded files
(PDF, DOCX, PPTX, EPUB, HTML, Markdown and plain text), the history of a git repository and
Claude Code session transcripts. The index is held in Qdrant, and the embeddings come from
Ollama unless you configure OpenAI or Azure OpenAI.

A search matches both meaning and keywords. Each result names the file and, where the format
allows, the line, page, chapter or slide. Agents search over MCP (streamable HTTP), and
people can use a small web UI.

Files are grouped into corpora, which are named sets that can be searched. Each API key
reaches either every corpus or the ones you tick, so agents or people sharing one deployment
see only what their key allows.

## Who it is for

Dexicon is mainly for a developer who uses Claude Code on local repositories and wants to
search code, documentation and reference PDFs by meaning, on their own hardware, without
data leaving the machine. It also suits a small team that shares one instance, with a key
for each agent and some reference material that all of them can read.

## Scope

### In scope

- Indexing folders that are mounted read-only. Indexing follows `.gitignore`, and a refresh
  re-embeds content that has changed.
- Uploading and indexing files in the document formats listed above.
- Indexing git history, with one document for each commit (and one for each stash if
  `includeStashes` is set).
- Reading Claude Code session transcripts as conversations ([Ingestion](04-ingestion.md)).
- Searching by meaning and keyword, limited to what the calling key can reach.
- An MCP server (streamable HTTP) with tools for searching and for listing what is indexed.
- A web UI where you manage corpora and API keys, run indexing and try searches.
- A Docker Compose file that starts Dexicon, Qdrant and Ollama.

### Out of scope

Dexicon will not add these unless someone makes a new case for them.

| Feature | Reason it is left out |
|---|---|
| Chat, agents, LLM orchestration | Dexicon only returns text, and leaves the reasoning to the agent that calls it. |
| Reranking models, query rewriting, HyDE (searching with a model-written answer) | Each adds another model and more latency, and a caller can often get better results by writing a better query. We would reconsider if measurements showed a benefit. |
| OCR of scanned PDFs | OCR would need a vision model and GPU capacity. Only PDFs with a text layer are supported, and Dexicon reports when a PDF yields no text. |
| Graph or AST-level code analysis | Dexicon searches chunks of text. It records symbol names as metadata but builds no call graph. |
| Fetching content over the network (an issue tracker, a wiki, a remote repository) | [D-34](decisions.md#d-34-a-commit-is-a-document) rejected this. Instead, clone the repository into the workspace folder and keep the clone up to date from the host ([how](04-ingestion.md#following-a-remote-without-dexicon-fetching)). |
| Hosted embedding as the default | Dexicon is meant to run locally. OpenAI and Azure OpenAI are available as [options](04-ingestion.md#embedding-providers), and nothing leaves the machine unless you configure and use one. |
| SSO, OIDC, user accounts | Authentication is an admin password and API keys ([Auth](07-auth.md)). |
| Horizontal scaling, high availability, sharding | Dexicon runs as one container with one Qdrant instance, so it does not suit deployments that need more than that. |

## Design principles

New features follow these rules.

1. If a search resolves to no corpus, Dexicon returns an error, so that a scoping mistake
   cannot widen the search or pass as an empty result. A search that names no corpus covers
   the corpora its key reaches, and every query sent to Qdrant filters on `corpus_id`. See
   [Search](05-search.md) and [Auth](07-auth.md).
2. Changing the embedding model's name or dimensions requires a new Qdrant collection and a
   rebuild, so that vectors from the two are not mixed. If a model changes under the same
   name, Dexicon can only report it.
3. Fallbacks and skipped files are reported. When Dexicon falls back to keyword search, it
   logs a warning and says so in the response. A PDF with no text layer or an oversized file
   is recorded as such and shown in the UI.
4. If a file cannot be embedded, the scan records it, skips it and continues.
5. Secrets come from environment variables or secret files and are never committed to the
   repository. See [Security and secrets](10-security-secrets.md).

## Success criteria

Dexicon v1 is done when, on a clean machine:

- `docker compose up` gives a working UI, API and MCP endpoint, with no manual step beyond
  copying `.env.example` to `.env`.
- `claude mcp add --transport http dexicon http://localhost:8477/mcp --header ...` connects,
  and `search_index` returns relevant chunks from a repository indexed through the UI.
- A repository of tens of thousands of files indexes without manual intervention, and the
  cost of a later refresh is in proportion to what changed. On a repository of 27,001 files,
  26,992 files and 63,540 chunks were indexed in one unattended pass. A later refresh found
  one changed file and re-embedded only that file, as 11 chunks.
- A key cannot read content from a corpus it does not reach, through any interface, and a
  test checks this.
