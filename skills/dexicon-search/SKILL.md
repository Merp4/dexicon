---
# dexicon-skill-version: 16
name: dexicon-search
description: Search indexed code and documents by meaning using the Dexicon MCP server. Use when looking for where something is implemented, how a concept is handled, or what a document says about a topic. Use it whenever you know the idea but not the term. Also covers reading an indexed file back, diagnosing an empty result, and changing what is indexed, including adding folders and corpora, and asking for a removal, when the key allows it.
---

# Dexicon

Dexicon searches source trees, specs, manuals and books by meaning and by keyword. They are grouped into
corpora (named sets of indexed files). It is a remote MCP server. If its tools are not present, it is not
connected and you cannot use it.

A tool listed by name only, as deferred, is present but its schema is not loaded, and a call
made before loading it can fail or go out with missing arguments. Load the tools the task needs in one
`ToolSearch` call before the first of them, for example
`select:mcp__dexicon__list_corpora,mcp__dexicon__search_index,mcp__dexicon__list_files,mcp__dexicon__get_context`. The
prefix contains the name that the server was registered with: `dexicon` from `install-mcp.ps1` and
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

Start with `list_corpora`. It returns the name, size, state and description of each corpus you can
access. The `corpus` argument of `search_index` accepts only these names, or `name:set` for
one chunk set, so do not guess one.

`list_files(corpus, pathContains?, limit?, offset?)` lists the files in a corpus. Use it to see what a corpus
holds, such as which books or folders it has, or to get a path for `get_context`. `pathContains` matches the
path only, so use `search_index` to find files by what they say.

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

A corpus can also contain documents that are not on your disk, such as uploaded PDFs and EPUBs. You
cannot use grep on those, so search for them with Dexicon.

## Searching

```
search_index(query, corpus?, mode?, limit?, pathPrefix?, source?, language?, symbol?, section?, phrase?, maxCharsPerHit?, distinctTitles?)
```

Write the query as a **question or a description**, not keywords. "how are refresh tokens
revoked" outperforms "refresh token revoke", because the embedding model was trained on prose.

`mode` is `hybrid` by default, which uses both the meaning and the words of the query. Use it unless
you have a reason not to. Use `semantic` when the source certainly uses different words from yours. Use
`keyword` when you want results that share words with your query, or when embeddings are unavailable.

Add `phrase` when you need exact words, such as an error message or a technical term. Search then returns only
chunks that contain those words next to each other, in that order. Case and punctuation are ignored: `refresh token`
finds `refresh_token` but not `RefreshAsync`, because letters and digits without a gap count as one word.

- To search for the phrase alone, send `query` as an empty string. The argument is still required.
- To rank the matching chunks by a question, send both.
- In `hybrid` and `semantic` mode every matching chunk is considered. If you also set `distinctTitles: false` and
  get fewer results than `limit`, there are no others. By default you get one result per file.
- In those two modes a phrase search reads the text of every chunk in scope. That takes seconds on a large corpus, so
  name the corpus.
- `mode: keyword` is faster, but only considers chunks that share a word with `query`. Use it with the phrase
  alone, or with a query that contains the most distinctive word of the phrase.

Use `pathPrefix`, `source`, `language` or `symbol` to narrow a search before you raise `limit`. Eight results
from `src/Auth/` are usually more useful than twenty from the whole index.

- `pathPrefix` searches only one folder or file. Give the path from the root of its source, with full folder
  names. Case is ignored. `src/Auth` finds `src/Auth/a.cs`, but not `lib/src/Auth/b.cs` or
  `src/Authorization/c.cs`, and `Auth` finds only an `Auth` folder at the root.
- `source` searches only one source folder, such as `books/manuals/Architecture`. Use it instead of `pathPrefix`
  when the folder is itself the root of a source. To search several sources at once, give the folder that contains
  them, such as `books/manuals`. When results come from several sources, each one names its source after
  the path (`· in books/manuals/Architecture`). If no source matches, the error lists the available ones, cut
  off after 1,500 characters.

A corpus of git history contains one document per commit. Each has three sections, and `section` searches
one of them: `message` (the commit's sha, author, date and message), `stat` (the files it touched)
and `diff` (the patch). Ask `section: "message"` why something changed and `section: "diff"`
for a code fragment in the changes, so that you do not get results of the other kind. If the source does
not index diffs, there are no `diff` chunks. A source with its `stashes` setting on also has one document per stash, with the same sections, and one for each different version of an untracked file in
a stash (under `stashes/`). Each result of such a corpus names its section after the location.

If you leave out `corpus`, every corpus you can access is searched, and unrelated ones can fill the results. In one test
over five corpora, 6 of the top 10 results for a question about one project came from the four corpora that did not
have the answer. Name the one or two corpora whose descriptions fit. Search all of them only when no description fits,
or when the first search found little and you need to know whether the answer is somewhere else.

### Chunk sets: `corpus:set`

A corpus can hold the **same documents chunked several different ways**: a different chunk
size, or a different embedding model. Each version is a *chunk set*. To search one,
use `corpus:set`:

```
search_index(query: "...", corpus: ["handbook"])        # the default set
search_index(query: "...", corpus: ["handbook:large"])  # a specific one
```

`list_corpora` marks the default with `*`. Use the default unless you want to compare two sets, or to
search a new set that is still being built.

## More like a hit

```
find_similar(corpus, filePath, line, limit?, source?, searchCorpora?)
```

Use it when a result is close to what you need, to find another explanation or another implementation of the same
thing. Give the corpus, the file path and the first line number of the result. It returns passages of other files,
closest in meaning first, with a similarity score for each. It needs no query. It can only look in corpora that use
the same embedding model, and it names any it left out.

## Reading around a hit

Results are chunks, so a hit is a fragment with a file path and line numbers. When the
fragment is not enough:

```
get_context(corpus, filePath, aroundLine, before?, after?)
```

Pass `filePath` as `search_index` or `list_files` printed it, without the `:start-end` range (or `:line`, for a hit of one line) or the `#page=`,
`#chapter=` or `#slide=` anchor after it: the lookup matches the stored path exactly, so a
path with its anchor finds nothing. For a hit in a book, `aroundLine` is one integer taken
from the `lines 120-160` span the hit prints: `120` for the hit itself, `160` to read on past
it. This returns the surrounding lines and reports any gap in them.

If the corpus indexes a local source tree you can also just read the file directly. That
is usually better, because Dexicon's copy is only as recent as the last time the corpus was indexed. Use `get_context` when the file is not on your disk (an uploaded document), or when
you want the same view the index has.

To read a whole indexed file, the resource is:

```
dexicon://corpus/{name}/file/{path}
dexicon://corpus/{name}              # the corpus's config and counts, as JSON
```

The first returns the whole file. Its path is the one `get_context` takes, without a line range or anchor.

## When search comes back empty

Do not conclude the content is absent. There are five common reasons for an empty result, and
`index_status(corpus?)` shows three of them (still indexing, never indexed, left out):

- **Still indexing.** A large corpus takes a while, and its counts rise until it is done.
- **Never indexed.** The corpus exists, but its files have not been indexed yet.
- **Indexed, but the query missed.** Try `keyword` mode with a term you are sure appears.
  If keyword finds it and hybrid did not, your phrasing was too far from the source.
- **Degraded.** A `! DEGRADED:` line after the result header means embeddings were
  unavailable and you got **keyword-only** results. If
  such a search finds nothing, say in your reply that it was keyword-only.
- **Left out.** A filter excluded the file, it was over the size limit, it failed to
  extract or held no text (a scanned PDF), or no source covers its folder. `index_status`
  with a corpus **named** lists each source with its filters, and the files skipped, failed
  or found empty with the reason for each. Files excluded by a filter or an ignore file are
  not listed.

If you know files changed on disk and the index is out of date, `index_refresh(corpus)` queues a
refresh and returns at once. Indexing runs in the background, so search may still return the old text in this turn. `full: true` re-embeds everything and is slow. Use it only for a corpus you believe is
corrupt.

## When a call fails with a connection error

A connection error such as `ECONNRESET` means no reply arrived, which is different from a
refusal: the call may or may not have run on the server.

- **Read tools** (`list_corpora`, `search_index`, `find_similar`, `list_files`, `get_context`, `index_status`,
  `list_folders`, `removal_status`, `configure_status`) and the `dexicon://` resources change no index or
  configuration (a search adds a row to the search history), so retry once. If the retry fails
  as well, tell the user rather than retrying further.
- **`propose_removal`** can be repeated: a second proposal returns the request already waiting. So can a
  configuration change, if changes from your key need approval (your key then lists `configure_status`).
- **`index_refresh`**: a repeat of the same call returns the earlier job while it is still
  queued. Once that job has started, a repeat queues another pass, and with `full: true` that is
  another full re-embed. If `index_status` is listed for your key and shows a latest job still
  `queued`, a repeat returns that job's id and queues nothing new.
- **`configure_corpus` and `configure_source`** may have saved the change.
  - A failed change to a corpus or source that already existed can be sent again: values that
    are already applied get a reply that nothing changed.
  - A failed `create` may have saved. `list_corpora` (a corpus and its description) and
    `index_status(corpus)` (its sources) need the search scope. A key without that scope can use
    `list_folders`, which shows which corpus reads a folder and as which kind. If its changes need approval, it can
    also use `configure_status`.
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

Save it as UTF-8 text (UTF-16 or UTF-32 with a byte order mark also works). If Dexicon cannot read a
`.dexiconignore`, it stops indexing that source until the file is fixed, so that files you meant to exclude are not
indexed. What was already indexed stays. `index_status` then shows the corpus as unavailable, with an `error:` line that
names the source, the file and the line. Any of these stops it:

- a pattern that is not valid, such as `[z-a]`, `[]` or a POSIX class such as `[[:alpha:]]`;
- a line over 500 characters, a carriage return inside a line, a NUL character or invalid UTF-8;
- a file over 1 MiB;
- more than 5,000 rules, 60,000 pattern parts or 16 MiB in all the ignore files of the source. A class counts as 16
  parts plus one for each member, and every other character or wildcard as one;
- two files in one folder whose names differ only in case, or a link or pipe in place of the file.

A line in a `.gitignore` that is not valid, or is over 500 characters, is skipped and logged, and the rest of the file
applies. A `.gitignore` over 1 MiB, or one that takes the source past the limits for all its ignore files, stops the source in
the same way. If the limit was the one on rules or pattern parts,
the message names the three files that used most.

Patterns work as they do in git, with three main differences: `**` that is not a whole path segment also matches `/`,
case is always ignored, and a backslash outside a class is an ordinary character. `docs/04-ingestion.md` has the
full list.

If your key lists `configure_corpus` and `configure_source`, you can make the other changes
yourself, or, where it also lists `configure_status`, ask for them (see below). `list_folders` shows what is mounted, which folders are git repositories, and
which of your corpora read each one. `configure_source(corpus, folder, create: true)` adds a
folder, and without `create` changes that folder's source: `exclude`, `include`,
`gitignore`, `maxFileKb`, or for a history source (`kind: "history"`) the `history`
settings. `configure_corpus(corpus, create: true, description: ...)` makes a corpus, and
without `create` changes its description or the filters its sources inherit. A `description`
is one line of at most 500 characters, with no control characters. Most emoji count as two. Settings that you
leave out do not change, and `reset` sets one back to its default. A new or widened source
starts indexing when the change is applied, which for a large tree takes a long time, so tell
the user what you added. These tools cannot remove a corpus or a source, though narrowing a filter removes
the files it no longer selects from the index at the next refresh, and widening it again
indexes them again. `gitignore` can be set to true but not turned off. Use a
`.dexiconignore` file for files that no corpus should index, and the filters of a source for files that only this
corpus should leave out.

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
approved. At most ten changes from one key can wait at a time.

Without those tools, anything else (a new corpus or source, a source's filters or size
limit, a corpus description) is set in the Dexicon UI by whoever runs it, as are chunk sets
and removals in any case. Say exactly what to change there: which corpus, which source,
which field, and the value, with the current one from `index_status`.

## Reporting what you find

Cite the path and line from the hit, so it can be checked. The first result is the
closest match, but it may not answer the question. Read it before you rely on it, especially in books and
other prose, where a passage can be about a different question.
