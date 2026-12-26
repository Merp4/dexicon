# Claude Code hooks

Dexicon provides two Claude Code hooks. Both only read from Dexicon, and both are optional.
[Decision D-30](../../docs/decisions.md#d-30-skills-and-hooks-install-with-the-client-under-a-dexicon-prefix)
explains why they are designed this way.

| Hook | Event | Default | What it does |
|---|---|---|---|
| `dexicon-corpora.py` | `SessionStart` | on | It announces your corpora (named sets of files), with their sizes, states and descriptions. |
| `dexicon-context.py` | `UserPromptSubmit` | off | It retrieves one passage that matches your prompt, with citations. |

`SessionStart` also runs again at points such as after compaction, so the first hook runs each time.

`dexicon_hook_lib.py` holds what both hooks need: reading the config file, one HTTP call, and a way to
print warnings. The installer puts it beside them.

## Installing

```powershell
./scripts/install-mcp.ps1 -What hooks                    # SessionStart only
./scripts/install-mcp.ps1 -What hooks -WithContextHook   # and the per-prompt one
./scripts/install-mcp.ps1 -Uninstall                     # take it all back out
```

Add `-WhatIf` to see what the installer would do without writing anything. The installer backs up
`settings.json` and merges its entries into it instead of replacing the file. When it uninstalls, it
removes only its own entries.

Copying the files by hand also works. The installer exists so that a later version can replace the
files and so that `-Uninstall` knows which files are its own.

## Configuration

The connection, the key and every setting are in one file, `dexicon-hooks.env`. The installer writes
it into the `.claude` directory where it installs the hooks: `~/.claude` at user scope, and the
project's `.claude` at project scope. The hooks read it from there. If there is no file beside them,
they read `~/.claude/dexicon-hooks.env`. `DEXICON_HOOKS_ENV` names another file.

The file holds the key in plain text. A project-scope install therefore puts a key inside the
project, so keep `.claude/dexicon-hooks.env` out of version control there.

Several settings are named after the fields that they set in the `POST /api/context` request, which
asks the server for a passage that matches a query. When `limit`, `mode`, `neighbours` or `corpus` is
unset, the hook does not send it, and the server's default applies. The hook always sends `maxChars`.

| Key | Sets |
|---|---|
| `DEXICON_URL` | The address of the server. Use the base address of the REST API, not the `/mcp` endpoint. The default is `http://localhost:8477`. |
| `DEXICON_TOKEN` | The API key. Use a key with the `search` scope (permission to search). Never use the admin password. |
| `DEXICON_TIMEOUT` | The time limit in seconds, for both connecting and reading. The default is 10, which is longer than an uncached query takes. |
| `DEXICON_CONTEXT_MAX_CHARS` | `maxChars`, the character budget for the passage. The hook sends 2,000 when this is unset. The server's own default is 8,000. |
| `DEXICON_CONTEXT_LIMIT` | `limit`, the number of search hits to consider. |
| `DEXICON_CONTEXT_MODE` | `mode`, the kind of search. |
| `DEXICON_CONTEXT_NEIGHBOURS` | `neighbours`, the number of chunks to include on each side of each hit. A chunk is a short passage of a file. |
| `DEXICON_CONTEXT_CORPUS` | `corpus`. Separate several names with commas. |
| `DEXICON_CONTEXT_MIN_PROMPT_CHARS` | The minimum prompt length in characters. The hook runs no search for a shorter prompt. The default is 25. |
| `DEXICON_CORPORA_DESCRIPTION_CHARS` | How many characters of each corpus description the `SessionStart` hook announces. The default is 180, and 0 leaves descriptions out. |

`DEXICON_CONTEXT_CORPUS` narrows what the per-prompt hook searches without narrowing the key. The
agent's own `search_index` calls still reach everything that the key reaches.

A `DEXICON_` variable that is already in the environment overrides the same key in the file, so you
can point a single run elsewhere without editing the file.

## Passage size limit

The server builds the passage from whole chunks, up to the `maxChars` budget. It may cut the last
chunk to fit, when at least 300 characters of it fit and the passage has nothing else from that file.
For this hook, the cut falls on a line boundary. If the last line break is in the first half of the
remaining space, the server cuts at a space between words instead.

A cut passage says `… N characters of this chunk not shown …`, and its citation gives only the lines
included. The response carries `partialBlocks`, and the citation carries `partial` and
`omittedChars`. A separate field, `truncated`, means that hits were dropped.

The hook defaults to 2,000 characters instead of the server's 8,000. With 8,000, one query here
returned 6,963 characters, which is too much to put in front of every prompt.

Below about 380 characters, the server returns nothing unless a whole chunk fits, and a long file
path raises that threshold. The server then says which budget would have been enough. The hook prints
that message on stderr, so it does not become model context. Run `claude --debug` to read it.

## Why the per-prompt hook is off by default

When it is on, the hook runs a hybrid search (by meaning and by keywords together) on each prompt
that you send. It skips slash commands and prompts shorter than the minimum length, and it does
nothing if there is no key.

In a measurement against 15,213 chunks, an uncached query took about 5.4 seconds and a repeated query
took 300 to 470 milliseconds. Most of the difference is the time to embed the query, so the first
prompt of a session is usually slow.

## Graceful degradation

If something goes wrong, the hooks let your session continue: every path exits with code 0. On
`UserPromptSubmit` this is required, because exit code 2 blocks the prompt **and erases it**.

Most faults produce a warning on stderr. A few are silent. Both hooks exit without a message if their
shared library cannot be imported, if an unexpected error occurs or if the server returns JSON of an
unexpected shape. `UserPromptSubmit` is also silent if it cannot read its input. The table shows the
other situations.

| Situation | Result |
|---|---|
| There is no config file. | The hook warns and names the path. `DEXICON_` variables in the environment still apply, so the hook can still work if they supply the key. Without a key from there, it produces no output. |
| There is no `DEXICON_TOKEN`. | `SessionStart` warns, and `UserPromptSubmit` stays silent. Neither produces output. |
| The server is unreachable or times out. | The hook warns with the reason and produces no output. |
| The server returns 401 or 403. | The hook warns, saying which one, and produces no output. |
| The server returns another HTTP status, or a response that is not JSON. | The hook warns, naming the path and the status or the parse error, and produces no output. |
| The budget is too small for any result. | The hook prints the server's note on stderr and produces no output. |
| Nothing matched, or no corpus is `ready` (`SessionStart`). | The hook produces no output, because this is a real answer and not a fault. If the server attaches a note to an empty result, the per-prompt hook prints the note on stderr. |
| The prompt is shorter than the minimum length, or is a slash command. | The hook is silent and sends no request. |

The warnings let you tell an unreachable server from an empty result.

## Testing

```bash
python hooks/claude/test-hooks.py
```

This runs both hooks against a fake server, so you do not need a running Dexicon. The tests cover the
corpus announcement, how the config file is found, the returned passage, short prompts, slash
commands, unreadable input, a missing config file, a 401, an unreachable server, the budget note,
degraded (keyword-only) results and empty results. With `--live`, the script runs those tests and
then checks the hooks against a real instance, using `~/.claude/dexicon-hooks.env`.
