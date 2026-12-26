---
# dexicon-skill-version: 13
name: dexicon-search
description: Search indexed code and documents by meaning using the Dexicon MCP server. Use when looking for where something is implemented, how a concept is handled, or what a document says about a topic. Use it whenever you know the idea but not the term. Also covers reading an indexed file back, diagnosing an empty result, and changing what is indexed, including adding folders and corpora, and asking for a removal, when the key allows it.
---

# Dexicon

Semantic and keyword search over corpora someone has chosen to index: source trees, specs,
manuals, books. Dexicon is a **remote MCP server**; if its tools are not present, it is not
connected, and nothing in this file applies.

A tool listed by name only, as deferred, is present but its schema is not loaded, and a call
made before loading it can fail or go out with missing arguments. Load the tools the task needs in one
`ToolSearch` call before the first of them, for example
`select:mcp__dexicon__list_corpora,mcp__dexicon__search_index,mcp__dexicon__get_context`. The
prefix carries the name the server was registered under: `dexicon` from `install-mcp.ps1` and
the documented `claude mcp add` command, or another given with `-Name` or by hand. Copy the
names as the deferred list shows them. Which tools are listed depends on the key's scopes.

## Invoked directly

A slash invocation is a request to search now, not to read guidance. Take the text after the
command as the query, run `search_index`, and report the hits with their paths and line
numbers. If the text names a corpus, search that one. Otherwise, when more than one is
indexed, search the one or two whose `list_corpora` descriptions fit the query, and widen to
all of them only when none fits or that search comes back empty or thin. With nothing after the
command, run `list_corpora` and say what is indexed.

The rest of this file is for deciding when to search without being asked, and does not need
repeating back.

## The tools

Start with `list_corpora`. It returns the names you are allowed to pass, their sizes, their
state and what each holds, and those names are the only legal values for `search_index`'s
`corpus`. Guessing one wastes a call.

## When to search instead of grep

Reach for `search_index` when you know **what you mean** but not what it is **called**:

- "where do we decide a token is expired": the code may say `NotAfter`, `ttl`, `lease`.
- "what does the manual say about torque on the rear hub": the manual may never write
  "torque" in that section.
- code that is *about* a thing without naming it: retry loops, cache invalidation, the
  place two subsystems agree on a format.

Reach for grep/glob instead when you know **the exact string**: a symbol name, an error
message, a config key, an import. Grep is faster, exact, and complete. Dexicon returns the
best-ranked matches and grep returns every match, so when you need *every* occurrence, use grep.

The two work well together: search to find the right part of the tree, then grep to find every
occurrence in it.

A corpus can hold documents that exist nowhere on disk: uploaded PDFs, EPUBs, scraped
pages. For those there is no grep to fall back to, so search is not the faster option, it
is the only one.

## Searching

```
search_index(query, corpus?, mode?, limit?, pathPrefix?, source?, language?, symbol?, section?, phrase?, maxCharsPerHit?, distinctTitles?)
```

Write the query as a **question or a description**, not keywords. "how are refresh tokens
revoked" outperforms "refresh token revoke", because the embedding model was trained on prose.

`mode` is `hybrid` by default, which blends meaning with exact terms and is the right
choice almost always. Use `semantic` when the wording in the source is certainly different
from yours; `keyword` when you want exact-match behaviour, or when embeddings are down.

Add `phrase` when the words themselves are what you need, such as an error message or a
term of art. Only chunks that hold those words in that order come back, ignoring case and
punctuation: `refresh token` finds `refresh_token` but not `RefreshAsync`, because a
run of letters and digits is one word. Every chunk in scope that holds the phrase is
considered, so a short result is a complete one. That is read from the text of every chunk
in scope, which takes seconds on a large corpus: name the corpus first. `mode: keyword` is
cheaper but only considers chunks that share a word with `query`, so use it with the phrase
alone or with a query that has the phrase's distinctive word in it. Send `query` as an empty
string to search for the phrase alone (the argument is still required), or give both to rank
the chunks that hold the phrase by a question.

Narrow with `pathPrefix`, `source`, `language` or `symbol` before raising `limit`. Twenty
results across the whole index is usually worse than eight from `src/Auth/`. `pathPrefix` is
relative to a source's root, so it cannot select a folder that is itself a source's root;
`source` does that. `pathPrefix` takes a folder or a file, matched at whole path segments
and ignoring case, from the source's root: `src/Auth` finds `src/Auth/a.cs` and not
`lib/src/Auth/b.cs` or `src/Authorization/c.cs`, and a bare `Auth` finds only a root-level `Auth`. A result names its source's root (`· in books/manuals/Architecture` after
the path) when the results span several sources, and a source that matches nothing is
refused with an error that lists them, up to 1,500 characters and then how many more.
A `source` that names a parent folder covers every source beneath it:
`books/manuals` covers each topic folder under it.

A corpus of git history holds one document per commit, cut in three sections that `section`
selects: `message` (the commit's sha, author, date and message), `stat` (the files it touched)
and `diff` (the patch). Ask `section: "message"` why something changed and `section: "diff"`
for a code fragment in the changes, so that one kind of text does not crowd out the other. A
corpus whose source leaves the diff out has no `diff` chunks. A source with its `stashes` setting on also
holds one document per stash, cut in the same sections, and one per distinct version of an untracked file
a stash holds (under `stashes/`). Each result of such a corpus names its section after the location.

Omitting `corpus` searches everything visible to you, and with several corpora of different
kinds that is noisy: asked of five corpora, a question about one project's design drew 6 of
its top 10 hits from the four that did not hold the answer. Pick the one or two whose
descriptions fit and name them. A targeted search ranks better, because every result it ranks
comes from a corpus that could hold the answer. Search everything when no description fits,
or when a targeted search came back empty or thin and you need to know whether the answer is
elsewhere.

### Chunk sets: `corpus:set`

A corpus can hold the **same documents chunked several different ways**: a different chunk
size, or a different embedding model. Each chunking is a *set*, and any of them is
addressable as `corpus:set`:

```
search_index(query: "...", corpus: ["handbook"])        # the default set
search_index(query: "...", corpus: ["handbook:large"])  # a specific one
```

`list_corpora` marks the default with `*`. You almost always want the default; a named set
is for comparing two chunkings deliberately, or for reaching one that is still backfilling.

## Reading around a hit

Results are chunks, so a hit is a fragment with a file path and line numbers. When the
fragment is not enough:

```
get_context(corpus, filePath, aroundLine, before?, after?)
```

Pass `filePath` as `search_index` printed it, without the `:start-end` range (or `:line`, for a hit of one line) or the `#page=`,
`#chapter=` or `#slide=` anchor after it: the lookup matches the stored path exactly, so a
path with its anchor finds nothing. For a hit in a book, `aroundLine` is one integer taken
from the `lines 120-160` span the hit prints: `120` for the hit itself, `160` to read on past
it. This returns the surrounding lines and reports any gap in them.

If the corpus indexes a local source tree you can also just read the file directly. That
is usually better, because it is the live file and Dexicon's copy is as old as the last
index. Use `get_context` when the file is not on your disk (an uploaded document), or when
you want the same view the index has.

To read a whole indexed file, the resource is:

```
dexicon://corpus/{name}/file/{path}
dexicon://corpus/{name}              # the corpus's config and counts, as JSON
```

Both are exact lookups, not relevance searches, so a file comes back whole rather than as its
best-matching chunks.

## When search comes back empty

Do not conclude the content is absent. There are five common reasons for an empty result, and
`index_status(corpus?)` shows three of them (still indexing, never indexed, left out):

- **Still indexing.** A large corpus takes a while; counts climb as it goes.
- **Never indexed.** The corpus exists, the files were never walked.
- **Indexed, but the query missed.** Try `keyword` mode with a term you are sure appears.
  If keyword finds it and hybrid did not, your phrasing was too far from the source.
- **Degraded.** A `! DEGRADED:` line after the result header means embeddings were
  unavailable and you got **keyword-only** results. They are real, but they are not semantic, so do not report
  "nothing found" from a degraded search without saying it was degraded.
- **Left out.** A filter excluded the file, it was over the size limit, it failed to
  extract or held no text (a scanned PDF), or no source covers its folder. `index_status`
  with a corpus **named** lists each source with its filters, and the files skipped, failed
  or found empty with the reason for each. Files excluded by a filter or an ignore file are
  not listed.

If you know files changed on disk and the index is behind, `index_refresh(corpus)` queues a
reindex and returns immediately; it does not block, and results will not improve in this
turn. `full: true` re-embeds everything and is slow. Use it only for a corpus you believe is
corrupt.

## When a call fails with a connection error

A connection error such as `ECONNRESET` means no reply arrived, which is different from a
refusal: the call may or may not have run on the server.

- **Read tools** (`list_corpora`, `search_index`, `get_context`, `index_status`,
  `list_folders`, `removal_status`, `configure_status`) and the `dexicon://` resources change no index or
  configuration (a search adds a row to the search history), so retry once. If the retry fails
  as well, tell the user rather than retrying further.
- **`propose_removal`** can be repeated: a second proposal returns the request already waiting. So can a
  configuration change that waits for approval (a key listed `configure_status`).
- **`index_refresh`**: a repeat of the same call returns the earlier job while it is still
  queued. Once that job has started, a repeat queues another pass, and with `full: true` that is
  another full re-embed. If `index_status` is listed for your key and shows a latest job still
  `queued`, a repeat returns that job's id and queues nothing new.
- **`configure_corpus` and `configure_source`** may have saved the change.
  - A failed change to a corpus or source that already existed can be sent again: values that
    are already applied get a reply that nothing changed.
  - A failed `create` may have saved. `list_corpora` (a corpus and its description) and
    `index_status(corpus)` (its sources) need the search scope. A key with only the configure
    tools has `list_folders`, which shows which corpus reads a folder and as which kind, and,
    where its changes wait for approval, `configure_status`, and nothing else.
  - To check without writing, send `configure_corpus(corpus)` with no other argument, which
    replies `Nothing to change ...` for a corpus that exists and is refused for one that does
    not exist or that the key does not reach. Or send `configure_source` with only `corpus`,
    `folder` and the source's own `kind`, which replies `Nothing changed ...` for a source
    that exists (`Nothing to change ...` for a key whose changes need approval) and is refused for
    one that does not. Neither reply says who made it.
  - Do not resend the original arguments of a `create` without `create` as the check: that
    applies them to a corpus of that name that someone else made. A repeated `create` for a
    corpus or source that was saved is refused as already existing.

## Changing what is indexed

When results are cluttered by files that should not be there (build output, generated code,
vendored dependencies) and the corpus indexes a tree you can edit, add gitignore-style
patterns to a `.dexiconignore` file in that tree: at its root, or in any folder below it.
Dexicon honours it for every file source, whether or not the source respects `.gitignore`,
and the next pass drops what it matches. `index_refresh(corpus)` starts that pass now, if
your key lists the tool; otherwise the next scheduled refresh does. It takes the same rules
as `.gitignore`, including `!` to re-include, and is read after it, so a `!` line can bring
back a file `.gitignore` excludes. It cannot bring back one that a source's exclude filter,
include filter or size limit leaves out: those apply after it.

Write it as UTF-8 text (a UTF-16 or UTF-32 byte order mark is also read), with lines of at most 500 characters, and a
class such as `[a-z]` with its range the right way round. A `.dexiconignore` with a line that cannot be read (`[z-a]`,
`[]`, or a POSIX class such as `[[:alpha:]]`), a line over 500 characters, a file over 1 MiB, more than 5,000 rules in
all the ignore files of the source or 16 MiB of ignore files read, invalid UTF-8, a NUL, a carriage return inside a
line, two files in one folder whose names differ only in case, or a link or pipe in place of the file stops that source
from being indexed until it is fixed, so that nothing the file meant to exclude gets in. `index_status` shows the corpus
as unavailable, with an `error:` line that names the source, the file and the line (lines count from 1), and what was
already indexed stays. A `.gitignore` is git's file, so a line in it that cannot be read, or is over 500 characters, is
skipped and logged, and the rest of the file applies; one over 1 MiB, or past the same rule limit, stops the source as
well, and so does a total over the limit for the source's ignore files (5,000 rules, or 60,000 pattern parts, where a
class counts 16 and one for each member and every other character, wildcard or `?` counts 1; the message names the
three files that used most). Patterns follow
git, with a few differences (`**` that is not a whole path segment crosses `/`, case is always ignored, a backslash
outside a class is a plain character): the list is in `docs/04-ingestion.md`.

If your key lists `configure_corpus` and `configure_source`, you can make the other changes
yourself, or, where it also lists `configure_status`, ask for them (see below). `list_folders` shows what is mounted, which folders are git repositories, and
which of your corpora read each one. `configure_source(corpus, folder, create: true)` adds a
folder, and without `create` changes that folder's source: `exclude`, `include`,
`gitignore`, `maxFileKb`, or for a history source (`kind: "history"`) the `history`
settings. `configure_corpus(corpus, create: true, description: ...)` makes a corpus, and
without `create` changes its description or the filters its sources inherit. A `description`
is one line of at most 500 characters, counted as UTF-16 code units (a character outside the Basic Multilingual Plane, such as most
emoji, counts two), with
no line break or other control character; a longer one is refused with a message ending
`description is at most 500 characters; this one is <n>.` Settings you
leave out keep their value; `reset` returns one to its default. A new or widened source
starts indexing when the change is applied, which for a large tree takes a long time, so tell
the user what you added. These tools cannot remove a corpus or a source, though narrowing a filter removes
the files it no longer selects from the index at the next refresh, and widening it again
indexes them again. `gitignore` can be set to true but not turned off. Prefer a
`.dexiconignore` for files that should never be indexed from a repository, since the file is
stored in the tree itself, and a source's filters for files that only this corpus leaves out.

If your key lists `propose_removal`, you can ask for something to be removed: a source, a
chunk set, an uploaded document or a whole corpus. Nothing is removed by the call. It records
the request and whoever runs Dexicon approves or rejects it, so ask only when you can give
the reason in one line, and say in your reply that you asked and that it is waiting.
`propose_removal(kind, corpus, reason, target?)` takes `kind` as `source`, `chunk_set`,
`document` or `corpus`. The `target` for a source is its folder as `index_status` shows it
(`files:repos/app`, or `history:repos/app` when both read the folder), for a chunk set its
name, for a document its path; for a `corpus` leave `target` out. The default chunk set and a
corpus's only chunk set cannot be removed, so they are refused when asked. Ask once: asking
again returns the request that is already waiting. `removal_status` lists the requests your
key has made and how each was decided: waiting, approved (it has been removed), rejected (it
stays), or could not be done, with the reason. Check it before asking again. It still lists a
request after the corpus it named has been removed.

If your key lists `configure_status` as well as the configure tools, `configure_corpus` and
`configure_source` change nothing themselves. Each call is checked and recorded, and whoever runs
Dexicon approves or rejects it. Give `reason`, one line of at most 300 characters. A new corpus
and its first folder are one request: `configure_corpus(corpus, create: true, folder: ...)`; a
second folder can be asked for only once the corpus exists. Say in your reply that you asked and
that it is waiting, and do not search for what it would add until `configure_status` shows it
approved. A key may have ten changes waiting.

Without those tools, anything else (a new corpus or source, a source's filters or size
limit, a corpus description) is set in the Dexicon UI by whoever runs it, as are chunk sets
and removals in any case. Say exactly what to change there: which corpus, which source,
which field, and the value, with the current one from `index_status`.

## Reporting what you find

Cite the path and line from the hit, so it can be checked. Dexicon returns ranked
approximate matches: a top result is the best match, not a correct answer. Read it before
you rely on it, especially in a prose corpus, where a confidently-worded passage may be
answering a different question from the one you asked.
