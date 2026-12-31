# Dexicon

[![Release](https://img.shields.io/github/v/tag/Merp4/dexicon?label=release&sort=semver)](CHANGELOG.md)
[![Licence](https://img.shields.io/badge/licence-Apache--2.0-blue)](LICENSE)
[![CI](https://github.com/Merp4/dexicon/actions/workflows/ci.yml/badge.svg)](https://github.com/Merp4/dexicon/actions/workflows/ci.yml)

Dexicon lets coding agents search your own files by meaning. It indexes source code, git
history, documents (PDF, EPUB, Word, PowerPoint, HTML, Markdown, Jupyter notebooks) and Claude Code session
transcripts, and Claude Code or any other [MCP](https://modelcontextprotocol.io) client can
then search them.

```
search_index("how does promotion work")      → 04-ingestion.md:228-265, and nine more
get_context("docs", "04-ingestion.md", 246)  → the passage around it, with line numbers
```

It runs on your own machine. By default a local Ollama instance turns your text into
embeddings (the numbers that make search by meaning possible), a local Qdrant instance
stores them, and no data leaves the machine. You can use OpenAI, Azure OpenAI or an
OpenAI-compatible server for embeddings instead, if you configure one;
[`docker-compose.no-ollama.yml`](docker-compose.no-ollama.yml) starts Dexicon without Ollama.

![The Dexicon search screen: a natural-language question answered from the project's own documentation, each result cited by file and line range.](docs/images/search.png)

## Quickstart

You need Docker. To run from source without it, see
[Running without Docker](docs/09-deployment.md#running-without-docker).

```bash
git clone https://github.com/Merp4/dexicon.git && cd dexicon
cp .env.example .env
docker compose up -d
```

The first start downloads an embedding model of a few hundred megabytes, so
`docker compose up -d` can take several minutes to return. Dexicon also generates an admin
password and prints it once, in double quotes, two lines below a box headed
`Dexicon admin password`:

```bash
docker compose logs dexicon | grep -A 2 "admin password"
```

In PowerShell:

```powershell
docker compose logs dexicon | Select-String "admin password" -Context 0,2
```

Open <http://127.0.0.1:8477> and sign in with the password, without the quotes. Then create
a corpus (a named set of files you can search) pointing at a directory under `./workspaces`.
To index files from somewhere else, set `WORKSPACE_ROOT` in `.env`. Dexicon mounts it
read-only at `/workspaces`.

If you would rather choose the password, set `DEXICON_ADMIN_PASSWORD` in `.env`. Dexicon
applies it on every start. If other programs share your GPU, `OLLAMA_KEEP_ALIVE=30s` frees
the embedding model's memory when Dexicon is idle (see
[Sharing the GPU](docs/09-deployment.md#sharing-the-gpu)).

## Connect an agent

Open **Access** in the web UI and issue a key. Choose which corpora the key can reach and
what it can do with them. A new key can only search. You can also allow it to refresh
indexes, or to create corpora and add or change their sources. If you let it create, you also choose
whether each change waits for your approval. [Key scopes](docs/12-clients.md#key-scopes) lists every option.

For Claude Code:

```bash
claude mcp add --transport http dexicon http://localhost:8477/mcp --header "Authorization: Bearer dex_…" --scope user
```

[Connecting an agent](docs/12-clients.md) covers Cursor, VS Code, Windsurf, Cline, Claude
Desktop and Zed. `./scripts/install-mcp.ps1` can generate the configuration for most of
them.

You can change which corpora a key reaches at any time. After adding a scope, restart the
agent's session so that it sees the new tools.

Claude Code does not always search without being prompted. The install script can add
a skill that says when to search, and a hook that lists what is indexed when a session
starts:

```powershell
./scripts/install-mcp.ps1 -What all -Token dex_… -WhatIf   # show the plan
./scripts/install-mcp.ps1 -What all -Token dex_…           # skill, hooks and MCP
```

The script needs PowerShell 7 (`pwsh`) and a key. Without `-Token` it reads
`DEXICON_BOOTSTRAP_TOKEN` from `.env`, which is blank unless you set it. `-Uninstall`
removes the skill and hooks. To remove the MCP server entry as well, run
`claude mcp remove dexicon`.

A second hook can add a matching passage from the index to your prompts. It stays off unless
you pass `-WithContextHook`. The [hooks README](hooks/claude/README.md) describes both.

## Features

### Searching

Search matches both meaning and keywords. If the embedding service is down, you get keyword
results and the response says so. You can narrow a search, for example to a path, a language
or an exact phrase ([Search](docs/05-search.md) lists every filter). Results cite the page
for a PDF, the chapter for an EPUB and the slide for a PowerPoint file.

Scripts and CI jobs can ask for a single cited passage of limited length over HTTP
([integration API](docs/13-integration.md)).

### Indexing

A new install refreshes every ten minutes (`DEXICON_INDEXING_REFRESHMINUTES` in `.env`). A refresh
skips a file whose content and index settings are unchanged. If you change a chunk
set's settings or a model's templates, or upgrade to a version that reads or splits
files differently, the next refresh re-embeds the files affected.

Git history is searchable one commit at a time, including stashes if you turn them on
([git history](docs/04-ingestion.md#git-history-a-repositorys-commits)). Claude Code
transcripts in a workspace folder are indexed as
[conversations](docs/04-ingestion.md#claude-code-session-transcripts).

You can change the embedding model without downtime. Dexicon builds a second index in the
background while searches keep using the first, and you switch over when it is complete
([chunk sets](docs/04-ingestion.md#chunk-sets-a-corpus-can-be-cut-several-ways-at-once)).

A search can come back empty because the index is half built, the corpus has nothing in it,
or files were skipped or could not be read. Dexicon reports each of these.

### Access

Administering Dexicon takes the admin password. Agents use API keys instead, and you choose
whether each key reaches all corpora or only the ones you tick.

## Status

Dexicon has not reached 1.0. Releases are published as `ghcr.io/merp4/dexicon`, and
[CHANGELOG.md](CHANGELOG.md) describes each one.

The default settings come from testing 81 retrieval configurations on a set of documents and
again on a set of code, both taken from this repository. [Benchmarks](docs/benchmarks.md)
has the results. The [roadmap](docs/11-roadmap.md) lists what is left to do.

## Architecture

```mermaid
flowchart LR
    agents["Claude Code and other agents"] -->|MCP over HTTP| dexicon
    browser["Browser"] -->|HTTP| dexicon
    files["/workspaces, read-only"] --> dexicon
    dexicon["Dexicon: web UI, API, MCP server, indexer"] --> qdrant[("Qdrant")]
    dexicon --> ollama["Ollama"]
```

Dexicon itself is one container, running next to containers for Qdrant and Ollama.
[Architecture](docs/02-architecture.md) explains why it is a single process.

## Documentation

New to Dexicon? Read the [overview](docs/01-overview.md). To set up a client, see
[Connecting an agent](docs/12-clients.md). If something is not working, try
[Troubleshooting](docs/troubleshooting.md).

The [docs folder](docs/) has a page on each part of the system, and
[Decisions](docs/decisions.md) records why it was designed this way.

## Contributing

[CONTRIBUTING.md](CONTRIBUTING.md) explains how to set up locally and what review expects.
Please report security problems as described in [SECURITY.md](SECURITY.md), not in the public
issue tracker.

## Licence

Dexicon is licensed under [Apache-2.0](LICENSE). Copyright 2026 Martyn Mcvay. The licence was
chosen for its patent grant and trademark clause ([D-14](docs/decisions.md#d-14-licence)).

No NuGet or npm dependency, direct or indirect, is under GPL, LGPL, AGPL or SSPL. The container image also holds
Alpine packages, including `git` and BusyBox under GPL-2.0. The default embedding model, `embeddinggemma`, is downloaded
by Ollama under the [Gemma Terms of Use](https://ai.google.dev/gemma/terms). The
[licence review](docs/10-security-secrets.md#licence-review-of-the-dependency-tree) has the details.
