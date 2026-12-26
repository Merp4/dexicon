# Dexicon

[![Release](https://img.shields.io/github/v/tag/Merp4/dexicon?label=release&sort=semver)](CHANGELOG.md)
[![Licence](https://img.shields.io/badge/licence-Apache--2.0-blue)](LICENSE)
[![CI](https://github.com/Merp4/dexicon/actions/workflows/ci.yml/badge.svg)](https://github.com/Merp4/dexicon/actions/workflows/ci.yml)

Dexicon lets coding agents search your own files by meaning. It indexes source code, git
history, PDF, EPUB, Word and Markdown documents and Claude Code session transcripts, and
Claude Code or any other [MCP](https://modelcontextprotocol.io) client can then search them.

```
search_index("how does promotion work")      → 04-ingestion.md:228-265, and nine more
get_context("docs", "04-ingestion.md", 246)  → the passage around it, with line numbers
```

It runs on your own machine. By default a local Ollama instance generates the embeddings,
a local Qdrant instance stores them, and no data leaves the machine. You can use OpenAI or
Azure OpenAI for embeddings instead, if you configure one of them.

![The Dexicon search screen: a natural-language question answered from the project's own documentation, each result cited by file and line range.](docs/images/search.png)

## Quickstart

You need Docker.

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

If you would rather choose the password, set `DEXICON_ADMIN_PASSWORD` in `.env`. If other
programs share your GPU, `OLLAMA_KEEP_ALIVE=30s` frees the embedding model's memory when
Dexicon is idle (see [Sharing the GPU](docs/09-deployment.md#sharing-the-gpu)).

## Connect an agent

Open **Access** in the web UI and issue a key. Choose which corpora the key can reach and
what it can do with them. A new key can only search. You can also let it refresh indexes, or
create corpora and sources, with or without your approval for each change.
[Key scopes](docs/12-clients.md#key-scopes) lists every option.

For Claude Code:

```bash
claude mcp add --transport http dexicon http://localhost:8477/mcp \
  --header "Authorization: Bearer dex_…" --scope user
```

[Connecting an agent](docs/12-clients.md) covers Cursor, VS Code, Windsurf, Cline, Claude
Desktop and Zed, and `./scripts/install-mcp.ps1` can generate their configuration.

You can change which corpora a key reaches at any time. After adding a scope, restart the
agent's session so that it sees the new tools.

Claude Code may not think to search unless something prompts it. The install script can add
a skill that says when to search, and a hook that lists what is indexed when a session
starts:

```powershell
./scripts/install-mcp.ps1 -What all -Token dex_… -WhatIf   # show the plan
./scripts/install-mcp.ps1 -What all -Token dex_…           # skill, hooks and MCP
```

The script needs PowerShell 7 (`pwsh`) and a key. Without `-Token` it reads
`DEXICON_BOOTSTRAP_TOKEN` from `.env`, which is blank unless you set it. Run it with
`-Uninstall` to remove what it installed. The [hooks README](hooks/claude/README.md)
describes both hooks. The second one runs on every prompt and is installed switched off.

## Features

- Search matches both meaning and keywords. If the embedding service is down, you get
  keyword results and the response says so.
- Results from PDF files cite a page, EPUB a chapter and PowerPoint a slide.
- Git history is searchable one commit at a time, including stashes if you turn them on
  ([git history](docs/04-ingestion.md#git-history-a-repositorys-commits)). Claude Code
  transcripts are indexed as
  [conversations](docs/04-ingestion.md#claude-code-session-transcripts).
- You can change the embedding model without downtime. Dexicon builds a second index in the
  background while searches keep using the first, and you switch over when it is complete
  ([chunk sets](docs/04-ingestion.md#chunk-sets-a-corpus-can-be-cut-several-ways-at-once)).
- A refresh only re-embeds files that need it, such as those you have edited.
- A search can be narrowed by source, path, language, symbol, section of the git history or
  exact phrase ([Search](docs/05-search.md)).
- Only the admin password can administer Dexicon, and agents never need it. Each API key
  reaches all corpora or only the ones you tick.
- A half-built index, a skipped file or a folder that could not be read is reported as such,
  so it does not look like a search with no results.
- Scripts and CI jobs can ask for a single cited passage of limited length over HTTP
  ([integration API](docs/13-integration.md)).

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

No dependency, direct or indirect, is under GPL, LGPL, AGPL or SSPL. The
[licence review](docs/10-security-secrets.md#licence-review-of-the-dependency-tree) has the
details, and `scripts/licence-review.py` runs it again.
