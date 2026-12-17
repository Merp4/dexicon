# 12 — Connecting an agent

Dexicon is a **remote MCP server over streamable HTTP with bearer auth**, which is the
shape most clients now support natively:

```
url     http://localhost:8477/mcp
header  Authorization: Bearer dex_…
```

That one line is the whole integration. Everything below is the same fact written in each
client's own dialect, plus the two clients that need a bridge and the reasons why.

For a caller with no agent loop — a git hook, a CI step, a shell script — the same key
reaches an HTTP API instead, including one call that returns an assembled, cited passage
for a query. See [13](13-integration.md).

`./scripts/install-mcp.ps1` generates any of these; see [Installer](#installer).

> **Where the key comes from.** Issue it on the **Access** screen, which is also where
> you choose the corpora it may reach and copy the command below. Nothing is minted for you
> on first run: what is printed once is the admin password, which signs you in
> (`docker compose logs dexicon | grep -A 2 "admin password"`; it is the quoted value on the
> third line of that output, and the quotes are not part of it).
>
> For scripted setup with no browser, set `DEXICON_BOOTSTRAP_TOKEN` in `.env` to a value
> of your own and restart; it is adopted with `search` and `ingest`, and reaches every
> corpus because nothing has narrowed it. It can add and attach documents but not detach
> one, which needs `destroy`, granted on the Access screen. A key can never carry `admin`,
> so no agent configuration can delete a corpus.

---

## Key scopes

A key holds the scopes ticked for it on the **Access** screen, and a new key starts with
`search` alone. The scopes decide which tools the server lists to the key:

| Scope | Tools listed | Also permits |
|---|---|---|
| `search` | `search_index`, `get_context`, `index_status`, `list_corpora` | Reading the `dexicon://` resources |
| `ingest` | `index_refresh` | Uploading and attaching documents over the HTTP API |
| `configure` | `list_folders`, `configure_corpus`, `configure_source` | Creating corpora and adding sources and filters |
| `configure-with-approval` | the same three, and `configure_status` | Asking for the same changes, each applied when the administrator approves it. Held instead of `configure` |
| `propose` | `propose_removal`, `removal_status` | Asking for a removal, which the administrator approves or rejects |
| `destroy` | none | Detaching an uploaded document over the HTTP API, and, with `ingest`, replacing one by sending different content under its name |

A key with `configure` can add any mounted folder to a corpus, so the key's corpus mapping
does not limit what it can reach ([07](07-auth.md#what-a-key-reaches)). The key adopted from
`DEXICON_BOOTSTRAP_TOKEN` is adopted as `bootstrap (pinned)`, the name `list_corpora` prints
in its first line, with `search` and `ingest`. Other scopes are ticked for it on the **Access**
screen like any key's.

A scope removed is refused on the key's next call. A scope added reaches the agent's tool
list only when its client connects, because the server is stateless and sends no
`notifications/tools/list_changed` ([07](07-auth.md#the-mcp-tool-list-is-not-live)). After
ticking a scope, restart the client session; whether a reconnect command lists the tools
again depends on the client. Which corpora a key reaches is read on every call and needs no
restart. For a missing tool, see
[troubleshooting](troubleshooting.md#the-agent-lacks-index_refresh-or-the-configure-tools).

---

## Claude Code

No config file; the CLI writes it. Use `--scope user` so every project's session has it,
rather than only the one whose directory you happened to run this from:

```bash
claude mcp add --transport http dexicon http://localhost:8477/mcp \
  --header "Authorization: Bearer dex_…" --scope user
```

Verify with `claude mcp list`; Dexicon should report `✔ Connected`.

Claude Code's `project` and `local` scopes key the registration by the literal working
directory string, case and slash direction included, so a server added from one shell can be
invisible to a session launched from another that reports the same path differently. `user`
scope does not depend on where or how you ran the command. `--scope project` writes the
connection into `.mcp.json` in the directory the command runs from, so run it from inside
the repo it is for. That file holds the key in plain text: keep it out of version control,
since anyone who can read it can search with the key.

## Cursor

`.cursor/mcp.json` in the project, or `~/.cursor/mcp.json` for all of them.

```json
{
  "mcpServers": {
    "dexicon": {
      "url": "http://localhost:8477/mcp",
      "headers": { "Authorization": "Bearer dex_…" }
    }
  }
}
```

## VS Code (GitHub Copilot)

`.vscode/mcp.json`. Note the key is `servers`, not `mcpServers`, and the type is explicit.

```json
{
  "servers": {
    "dexicon": {
      "type": "http",
      "url": "http://localhost:8477/mcp",
      "headers": { "Authorization": "Bearer dex_…" }
    }
  }
}
```

VS Code can read the token from an input prompt instead of storing it in the file, which is
worth doing if the file is committed:

```json
{
  "inputs": [
    { "id": "dexicon-token", "type": "promptString", "description": "Dexicon API token", "password": true }
  ],
  "servers": {
    "dexicon": {
      "type": "http",
      "url": "http://localhost:8477/mcp",
      "headers": { "Authorization": "Bearer ${input:dexicon-token}" }
    }
  }
}
```

## Windsurf

`~/.codeium/windsurf/mcp_config.json`.

```json
{
  "mcpServers": {
    "dexicon": {
      "serverUrl": "http://localhost:8477/mcp",
      "headers": { "Authorization": "Bearer dex_…" }
    }
  }
}
```

The key is `serverUrl`, not `url`. Windsurf is the one client in this list that spells it
differently, and a `url` key there fails without a useful message.

## Cline / Roo

Edit through the MCP Servers panel, or the settings JSON directly:

```json
{
  "mcpServers": {
    "dexicon": {
      "type": "streamableHttp",
      "url": "http://localhost:8477/mcp",
      "headers": { "Authorization": "Bearer dex_…" }
    }
  }
}
```

---

## The two that need a bridge

### Claude Desktop

**`claude_desktop_config.json` only validates stdio servers.** A `url` field is silently
dropped, or causes the app to fail on startup, with nothing explaining why. A
configuration that appears correct and does nothing is difficult to diagnose.

**A custom connector does not reach a local Dexicon.** Settings → Connectors → Add custom
connector makes its calls from Anthropic's cloud, so the server has to be reachable from the
public internet over HTTPS on port 443
([Anthropic's help article](https://support.claude.com/en/articles/11175166-getting-started-with-custom-connectors-using-remote-mcp)).
`docker-compose.yml` publishes Dexicon on `127.0.0.1:8477` by default (`DEXICON_BIND`). A server in
`claude_desktop_config.json` runs on your machine, so it reaches that address.

**`mcp-remote` as a stdio bridge:**

```json
{
  "mcpServers": {
    "dexicon": {
      "command": "npx",
      "args": [
        "-y", "mcp-remote",
        "http://localhost:8477/mcp",
        "--header", "Authorization:Bearer dex_…"
      ]
    }
  }
}
```

`Authorization:Bearer dex_…` has **no space after the colon**. `mcp-remote` splits each
`--header` on the first colon, and a space ends up inside the header value, which the server
rejects as a malformed token.

`npx -y mcp-remote` runs the newest release of `mcp-remote` each time the app starts. To keep a
new release from changing the bridge, name a version, such as `mcp-remote@0.16.7`.

Config file location:

| OS | Path |
|---|---|
| macOS | `~/Library/Application Support/Claude/claude_desktop_config.json` |
| Windows | `%APPDATA%\Claude\claude_desktop_config.json` |
| Windows, Microsoft Store build | `%LOCALAPPDATA%\Claude-Data\claude_<id>\claude_desktop_config.json` |
| Linux | `~/.config/Claude/claude_desktop_config.json` |

The Microsoft Store build keeps only a marker file, `.user-data-left.claude_<id>`, in
`%APPDATA%\Claude`, and a config written there is not read. The installer follows the marker to
the folder it names when the id is `claude_` and letters or digits and the folder exists (the
folder written most recently, when several markers qualify), and otherwise writes to
`%APPDATA%\Claude`. Measured on the Store build 4.23118.

**Quit Claude Desktop before editing the file, and start it again afterwards.** The app reads the
file when it starts. On the Store build 4.23118 it also wrote the file back from its own copy
while running: an entry added at 23:50 was gone at 23:52, when the app saved two changed
preferences. One observation, on one machine, so treat any running app as able to do the same.
Claude Code does not read this file: its servers are in `~/.claude.json`.

### Zed

`settings.json`, under `context_servers`, and stdio only, so the same bridge applies:

```json
{
  "context_servers": {
    "dexicon": {
      "source": "custom",
      "command": "npx",
      "args": ["-y", "mcp-remote", "http://localhost:8477/mcp", "--header", "Authorization:Bearer dex_…"]
    }
  }
}
```

---

## Anything else

If a client accepts a URL and headers, it works; there is nothing Dexicon-specific to learn.
If it only speaks stdio, `mcp-remote` bridges it, as above.

Two things that trip people up with any client:

- **`localhost` from inside a container is that container.** An agent running in Docker
  needs `http://host.docker.internal:8477/mcp`, or a shared network and the service name.
- **2026-07-28 clients send no `initialize`.** That is correct and Dexicon supports it;
  older clients negotiate normally. A client reporting "no handshake" is not broken. See
  [06-mcp-surface.md](06-mcp-surface.md).

---

## Installer

```powershell
./scripts/install-mcp.ps1 -Client claude-code -Token dex_…
./scripts/install-mcp.ps1 -Client cursor -Scope user
./scripts/install-mcp.ps1 -Client vscode -Project .
./scripts/install-mcp.ps1 -List
```

It merges into an existing config rather than replacing it, backs the file up first, and
prints the file and URL it wrote with the key masked as `dex_***`. `-WhatIf` shows the
change (the entry it adds, or for Claude Code the command, key masked) without making it; the
file's other entries are not printed, since they can hold other servers' keys. For Claude
Desktop on Windows, while the app is running, it exits without writing, for the reason under
[Claude Desktop](#claude-desktop); with `-WhatIf` it warns and shows the entry.
`-Project` is the directory to write into for project scope, defaulting to the current one
rather than the Dexicon checkout. `-Url` replaces the default endpoint,
`http://localhost:8477/mcp`, for an agent that reaches Dexicon at another address (see
[Anything else](#anything-else)).

`-Client claude-code` defaults to `-Scope user`, for the reason under
[Claude Code](#claude-code) above, rather than the `project` default every other client
gets. `-Scope project` writes a per-repo `.mcp.json` into `-Project` instead, holding the
key in plain text, so keep it out of version control. `-What skill`, `-What hooks` and
`-Uninstall` default to `user` the same way, since they only touch Claude Code, and so does
`-What all` unless another client is named with it.

An install made before this default put the skill and hooks in the project's `.claude`, and
`-Uninstall -Scope project -Project <that repo>` removes those. `-Uninstall` does not touch
MCP registrations: the old one is at Claude Code's local scope, and
`claude mcp remove dexicon --scope local`, run in that repo, removes it and its key.

It will not invent a token: pass `-Token`, or let it read the one in `.env`
(`DEXICON_BOOTSTRAP_TOKEN`) when you have set one. There is no path where the installer
puts a credential somewhere you did not ask it to.

`-List` shows every client, where its config lives, and whether Dexicon is already in it.
Two entries in that list it will not write, and says so rather than writing something
ignored: **Cline**, whose servers live in extension storage, and **VS Code at user scope**,
which shares a `settings.json` with every other preference. Both take the JSON above by hand.

Needs PowerShell 7 (`pwsh`). On Windows PowerShell 5.1 it refuses by version rather than
failing with a syntax error.

## A skill for the agent

Connecting gives an agent the tools. It does not tell it *when* to reach for them, and an
agent that never searches is indistinguishable from one that cannot.

`skills/dexicon-search/SKILL.md` covers that: what the corpora are for, when semantic search
beats grep, how `corpus:set` addresses a chunking, and when to follow a hit with
`get_context`.

```powershell
./scripts/install-mcp.ps1 -What skill
```

That copies it to `~/.claude/skills/dexicon-search/`, or into a project with `-Scope
project`. Copying the directory by hand works just as well; the installer exists so that a
later version can replace it, and so `-Uninstall` knows what to take away.

It is invocable both ways. Claude reaches for it on its own, from the `description` in its
front matter, and `/dexicon-search how are refresh tokens revoked` runs that search
directly.

## Hooks for Claude Code

```powershell
./scripts/install-mcp.ps1 -What hooks                    # SessionStart only
./scripts/install-mcp.ps1 -What hooks -WithContextHook   # and the per-prompt one
```

Two read-only hooks, both optional: `dexicon-corpora.py` announces the reachable corpora once
per session, and `dexicon-context.py` retrieves one cited passage for each prompt (installed
either way, registered only with `-WithContextHook`, because it searches on every message).
The hooks are Python and read the connection and key from `dexicon-hooks.env` beside them,
a file that holds the key in plain text. [hooks/claude/README.md](../hooks/claude/README.md)
lists the settings.
