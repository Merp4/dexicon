# Connecting an agent

Dexicon is an MCP (Model Context Protocol) server. An agent reaches it over the MCP transport called streamable HTTP, and sends a key
with each request in a bearer `Authorization` header. Most clients now support this kind of server
directly. They need two settings:

```
url     http://localhost:8477/mcp
header  Authorization: Bearer dex_…
```

The sections below show where each client takes these settings. The
configurations for Claude Desktop and Zed go through a
[bridge](#clients-that-connect-through-a-bridge), a small program that forwards requests to Dexicon.

A program that is not an AI agent, such as a git hook, a CI step or a shell script, can use the same
key with Dexicon's HTTP API. That API includes one call that takes a query and returns an assembled
passage with citations. [The integration API](13-integration.md) describes it.

The script `./scripts/install-mcp.ps1` writes these configurations for you, with two exceptions
that are listed under [Installer](#installer).

> **Where the key comes from.** Issue a key on the **Access** screen of the web UI. On that screen
> you also choose which corpora the key can reach (a corpus is a named set of files that you can
> search), and you can copy the `claude mcp add` command for the key. Dexicon does not create a key
> for you on first run. The one secret that it prints, once, is the admin password, which signs you
> in to the web UI. To find it, run `docker compose logs dexicon | grep -A 2 "admin password"`. The
> password is the quoted value on the third line of the output, and the quotes are not part of it.
>
> To set up from a script, without a browser, set `DEXICON_BOOTSTRAP_TOKEN` in `.env` to a value of
> your own, in the form `dex_<id>_<secret>`, and recreate the container with `docker compose up -d`.
> Dexicon adopts the value as a key named `bootstrap (pinned)`, with the `search` and `ingest` scopes
> (a scope is a permission that a key holds). The key reaches every corpus. It can add and attach
> documents, but detaching one needs the `destroy` scope, which you grant on the Access screen. No
> key can carry `admin`, so no agent configuration can delete a corpus.

---

## Key scopes

A key holds the scopes that are ticked for it on the **Access** screen. A new key starts with
`search` alone. The scopes decide which tools the server lists to the key:

| Scope | Tools listed | What else the scope allows |
|---|---|---|
| `search` | `search_index`, `find_similar`, `list_files`, `get_context`, `index_status`, `list_corpora` | The key can read the `dexicon://` resources. |
| `ingest` | `index_refresh` | The key can upload and attach documents over the HTTP API. |
| `configure` | `list_folders`, `configure_corpus`, `configure_source` | The key can create corpora, and can add sources (the folders and repositories that a corpus reads) and filters. |
| `configure-with-approval` | the same three, and `configure_status` | The key can ask for the same changes, and each one is applied when the administrator approves it. A key holds this scope instead of `configure`. |
| `propose` | `propose_removal`, `removal_status` | The key can ask for a removal, which the administrator approves or rejects. |
| `destroy` | none | The key can detach an uploaded document over the HTTP API. With `ingest` as well, it can replace a document by sending different content under the same name. |

A key with `configure` can add any mounted folder to a corpus. The list of corpora that the key is
mapped to therefore does not limit which files it can reach ([Auth](07-auth.md#what-a-key-reaches)).

`list_corpora` prints the key's name in its first line, and you can tick other scopes for any key,
including the bootstrap key, on the **Access** screen.

When you remove a scope, the server refuses it from the key's next call. A scope that you add
appears in the agent's tool list only when the client connects. This is because the server is
stateless (it keeps no session with the client) and sends no `notifications/tools/list_changed`
message ([Auth](07-auth.md#the-mcp-tool-list-is-not-live)). After you tick a scope, restart the
client session. Whether a reconnect command lists the tools again depends on the client. The
server reads which corpora a key reaches on every call, so a change to them needs no restart. If a
tool is missing, see
[Troubleshooting](troubleshooting.md#the-agent-lacks-index_refresh-or-the-configure-tools).

---

## Claude Code

The `claude` command writes Claude Code's configuration, so you do not edit a file. Use
`--scope user`, so that sessions in every project have Dexicon and not only sessions in the
directory where you ran the command:

```bash
claude mcp add --transport http dexicon http://localhost:8477/mcp --header "Authorization: Bearer dex_…" --scope user
```

To check the connection, run `claude mcp list`. Dexicon should report `✔ Connected`.

For its `project` and `local` scopes, Claude Code records the registration against the exact text
of the working directory, including letter case and slash direction. So a server added from one
shell can be missing in another shell that writes the path differently. The `user` scope does not depend on where or how you ran the
command.

With `--scope project`, the command writes the connection into `.mcp.json` in the directory where
it runs, so run it from inside the repository that the connection is for. That file holds the key in
plain text. Keep it out of version control, because anyone who can read it can search with the key.

## Cursor

Put this in `.cursor/mcp.json` in the project, or in `~/.cursor/mcp.json` to use it in all
projects.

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

The file is `.vscode/mcp.json`. Its top-level key is `servers`, not `mcpServers`, and each server
states its `type`.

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

VS Code can ask you for the token in an input prompt, so that the token is not stored in the file.
This is worth doing if you commit the file:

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

The file is `~/.codeium/windsurf/mcp_config.json`.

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

Use `serverUrl`, as Windsurf's own example does. Its documentation also accepts `url`, which the
Cursor, VS Code and Cline examples use.

## Cline / Roo

Edit the configuration through the MCP Servers panel, or edit the settings JSON directly:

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

## Clients that connect through a bridge

The bridge in each configuration below is `mcp-remote`, a local program that the client starts (a
stdio server) and that forwards each request to Dexicon over HTTP.

### Claude Desktop

The file `claude_desktop_config.json` accepts only stdio servers. If you add a `url` field, the app
either ignores it or fails on startup, without an error message.

A custom connector (Settings → Connectors → Add custom connector) does not reach a local Dexicon
either. Its calls come from Anthropic's cloud, so the server has to be reachable from the public
internet over HTTPS on port 443
([Anthropic's help article](https://support.claude.com/en/articles/11175166-getting-started-with-custom-connectors-using-remote-mcp)).
By default, `docker-compose.yml` publishes Dexicon on `127.0.0.1:8477`. `DEXICON_BIND` sets that
address and `DEXICON_PORT` sets the port. A server listed in `claude_desktop_config.json` runs on
your machine, so it can reach a Dexicon published there.

Use `mcp-remote` as a stdio bridge:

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

There is **no space after the colon** in `Authorization:Bearer dex_…`. `mcp-remote` splits each
`--header` value on the first colon. A space after that colon becomes part of the header value, and
the server then rejects the value as a malformed token.

`npx -y mcp-remote` runs the newest release of `mcp-remote` each time the app starts. If you do not
want a new release to change the bridge, name a version, such as `mcp-remote@0.16.7`.

The location of the config file depends on the operating system:

| OS | Path |
|---|---|
| macOS | `~/Library/Application Support/Claude/claude_desktop_config.json` |
| Windows | `%APPDATA%\Claude\claude_desktop_config.json` |
| Windows, Microsoft Store build | `%LOCALAPPDATA%\Claude-Data\claude_<id>\claude_desktop_config.json` |
| Linux | `~/.config/Claude/claude_desktop_config.json` |

The Microsoft Store build does not read a config file in `%APPDATA%\Claude`, where it keeps only a
marker file, `.user-data-left.claude_<id>`. The installer follows the marker to the right folder,
using the most recently written folder if there are several, and writes to `%APPDATA%\Claude` if
there is none. This was checked on Store build 4.23118.

Quit Claude Desktop before you edit the file, and start it again afterwards. The app reads the file
when it starts, and a running app can overwrite your edit (observed once, with Store build
4.23118). Claude Code does not read this file, because it keeps its servers in `~/.claude.json`.

### Zed

Zed reads MCP servers from the `context_servers` section of `settings.json`.
Zed also accepts a `url` entry with optional `headers`
([Zed's documentation](https://zed.dev/docs/ai/mcp)). The Dexicon installer writes a bridge entry
that runs `mcp-remote`, like the Claude Desktop entry:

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

Any client that accepts a URL and headers works with the two settings above. If a client only speaks stdio, use `mcp-remote` as a bridge, as shown above.

Two things can cause trouble with any client:

- Inside a container, `localhost` means the container itself. An agent that runs in Docker needs
  `http://host.docker.internal:8477/mcp`, or a shared network and the service name.
- A client on the 2026-07-28 revision of MCP may report "no handshake". This is expected, because
  that revision has no `initialize` request. Dexicon supports old and new clients
  ([MCP surface](06-mcp-surface.md)).

---

## Installer

```powershell
./scripts/install-mcp.ps1 -Client claude-code -Token dex_…
./scripts/install-mcp.ps1 -Client cursor -Scope user
./scripts/install-mcp.ps1 -Client vscode -Project .
./scripts/install-mcp.ps1 -List
```

For a client that keeps its servers in a JSON file, the installer
merges into an existing config rather than replacing it. It backs the file up first, and prints the
file and URL that it wrote, with the key masked as `dex_***`. For Claude Code it runs
`claude mcp add` instead.

`-WhatIf` shows the change without making it. It shows the entry that the installer would add, or,
for Claude Code, the command that it would run, with the key masked. It does not print the file's
other entries, because they can hold other servers' keys. On Windows, if Claude Desktop is running,
the installer exits without writing its config, for the reason given under
[Claude Desktop](#claude-desktop). With `-WhatIf` it warns and shows the entry.

`-Project` is the directory that the installer writes into at project scope. It defaults to the
current directory, not to the Dexicon checkout that holds the script. `-Url` replaces the default
address, `http://localhost:8477/mcp`, for an agent that reaches Dexicon at another address (see
[Anything else](#anything-else)).

`-Client claude-code` defaults to `-Scope user`, and every other client to `project`. With
`-Scope project`, Claude Code gets a `.mcp.json` that holds the key in plain text, as described under
[Claude Code](#claude-code). `-What skill`, `-What hooks` and `-Uninstall` also
default to `user`, because they only touch Claude Code. `-What all` does the same, unless you name
another client with it.

An install that was made before `user` became the default put the skill and hooks in the project's
`.claude` directory. `-Uninstall -Scope project -Project <that repo>` removes them. `-Uninstall`
does not remove MCP registrations. The old registration is at Claude Code's local scope, and
`claude mcp remove dexicon --scope local`, run in that repository, removes it together with its key.

The installer does not create tokens. Pass one with `-Token`, or set `DEXICON_BOOTSTRAP_TOKEN` in
`.env`. It puts a credential only where you ask it to.

`-List` shows every client, and its config file where the installer knows one. For a client whose config is a file that
the installer can write, it also shows whether Dexicon is already in that file. The installer does
not write two of the entries in that list. **Cline** keeps its servers in extension storage. **VS Code at user
scope** keeps them in a `settings.json` that also holds every other preference. For both, add the
JSON above by hand.

The installer needs PowerShell 7 (`pwsh`).

## A skill for the agent

A skill is a set of instructions that Claude Code loads for a task.
Connecting an agent gives it the tools but no guidance on when to use them, so it may not search
at all.

The skill in `skills/dexicon-search/SKILL.md` gives that guidance. It covers what the corpora are
for, when semantic search (search by meaning) does better than grep, how the `corpus:set` form
selects a chunk set (one way of cutting a corpus's files into pieces), and when to follow a search
hit with `get_context`.

```powershell
./scripts/install-mcp.ps1 -What skill
```

The command copies the skill to `~/.claude/skills/dexicon-search/`, or into a project with
`-Scope project`. You can also copy the directory by hand. `-Uninstall` removes that directory however it
was made.

Claude uses the skill on its own when a task matches the `description` in the header at the top of
the skill file. You can also run a search directly, for example with
`/dexicon-search how are refresh tokens revoked`.

## Hooks for Claude Code

```powershell
./scripts/install-mcp.ps1 -What hooks                    # SessionStart only
./scripts/install-mcp.ps1 -What hooks -WithContextHook   # and the per-prompt one
```

A hook is a script that Claude Code runs at a set point in a session. Dexicon has two hooks. Both
are optional and read-only.

- `dexicon-corpora.py` announces the corpora that the key can reach when a session starts, if at
  least one is `ready`. It also runs when a session resumes, after `/clear` and after Claude Code
  compacts the conversation.
- `dexicon-context.py` retrieves one cited passage for a prompt. `-What hooks` installs it with or
  without `-WithContextHook`, but registers it only with that option, because a registered hook
  searches on every message that it does not skip. It skips a prompt that is shorter than 25
  characters (the default) or that starts with `/`.

The hooks are written in Python. They read the connection and key from `dexicon-hooks.env` in the
`.claude` directory that contains their `hooks` folder, or from `~/.claude/dexicon-hooks.env` if
that file does not exist. `DEXICON_HOOKS_ENV` names another file, and `DEXICON_*` environment
variables override it. The file holds the key in plain text.
[Claude Code hooks](../hooks/claude/README.md) lists the settings.
