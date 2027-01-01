# Changelog

Notable changes per release. Format loosely follows [Keep a Changelog]; versions follow
[Semantic Versioning], with the caveat that this is 0.x and the minor number carries what
the major one will once it stabilises.

Every version is a git tag (`v0.2.2`) and the container image carries the same number. See
[docs/09](docs/09-deployment.md) for how versions are derived and what the image tags
mean.

From `0.2.3`, each section below is also the body of that version's GitHub Release. A tag
with no section here fails its release rather than publishing an undescribed one.

[Keep a Changelog]: https://keepachangelog.com/en/1.1.0/
[Semantic Versioning]: https://semver.org/

---

## 0.16.2 — 2027-01-01

Fixes for selection, search hits and progress bars in Windows contrast themes.

### ⚠️ Upgrading

- There are no database migrations, and nothing is re-chunked or embedded again.
- The skill stays at `dexicon-skill-version: 16` and `dexicon-corpora.py` at `dexicon-hook-version: 3`.

### Fixed

- **Selection and progress in Windows contrast themes.** Contrast themes remove background colours and shadows and
  draw every border in the text colour, so some controls showed nothing in them:
  - In the Source and File type search filters, and the Key contains and Corpus contains filters on the Search history
    tab, the suggestion that Enter will choose now has an outline.
  - In option buttons, such as Mode and Density in Settings and Search mode on the Search screen, the chosen option now
    has a border in the theme's selection colour.
  - In the tabs of the Activity and Settings screens, only the selected tab is underlined, in the theme's selection
    colour.
  - In the file viewer, the lines of a search hit have a bar in the selection colour down their left edge.
  - Progress bars draw their fill in the selection colour inside an outline.

## 0.16.1 — 2026-12-31

Fixes for embedding servers that refuse empty input and for native Windows runs, instructions for running without Docker,
and printing in light colours.

### ⚠️ Upgrading

- There are no database migrations, and nothing is re-chunked or embedded again. Files that failed over a blank chunk are
  indexed at the next refresh.
- A native Windows run that read settings from `\run\secrets` on the current drive must set them as environment variables.
  Container deployments are not affected.
- The skill stays at `dexicon-skill-version: 16` and `dexicon-corpora.py` at `dexicon-hook-version: 3`.

### Added

- `docs/09-deployment.md` describes how to run Dexicon without Docker, from source with a native Qdrant.

### Changed

- A printed page is black on white whatever theme or mode is on screen, and accent and status colours print with their
  light-mode values.
- Date fields show the pointer cursor, and disabled buttons in the workspace picker show the not-allowed cursor.
- The web UI's colour tokens and base styles now come from a design system shared with other applications. Nothing else
  on screen changes.

### Fixed

- OpenAI and Text Embeddings Inference no longer refuse files over a blank chunk. A run of blank lines could be a chunk of
  its own, and those servers reject an empty input, so the whole file failed.
- On Windows, Dexicon no longer reads settings from `\run\secrets` on the current drive, a folder that other accounts on
  the machine can create.

---

## 0.16.0 — 2026-12-31

Jupyter notebook indexing, OpenAI-compatible embedding servers, a **More like this** search and file previews on the
Approvals screen. Search results show copied text once.

### ⚠️ Upgrading

- **No database migrations.** No key's scopes or corpora change.
- **Check this if an `OpenAI` provider has an `ENDPOINT` set.** Earlier releases ignored it. Text and the API key now go
  to that address.
- **Jupyter notebooks already indexed are embedded again** at the next refresh. A workspace notebook is read from disk
  again, and an uploaded one is embedded from the text it was stored with. A workspace or newly uploaded notebook in
  format 3 or earlier now fails with a message to save it as format 4. `.ipynb_checkpoints` folders are now excluded, so
  a refresh removes any that were indexed. Nothing else is re-chunked or embedded again.
- **Notebooks have the document size limit.** `DEXICON__INDEXING__DOCUMENTMAXBYTES` (512 MB) applies to them in place of
  the source's file size limit, so notebooks skipped as too large are indexed at the next refresh.
- **Search returns identical text once.** A caller that relied on getting each copy as its own result can turn off
  `distinctTitles`, which also allows several results from one file. With it on, a notebook and another document of the
  same name in one folder, such as `analysis.ipynb` and `analysis.pdf`, now return one result.
- **The skill is at `dexicon-skill-version: 16`.** It describes `find_similar`, which every key with the `search` scope
  gets on upgrade. To update the skill, run `scripts/install-mcp.ps1 -What skill`, adding `-Scope project -Project <dir>`
  for a project install. `dexicon-corpora.py` stays at `dexicon-hook-version: 3`.

### Added

- **Jupyter notebooks are indexed by their cells.** `.ipynb` files are read as cell sources, without outputs, and cited
  by cell number.
- **OpenAI-compatible embedding servers.** An `OpenAI` provider now uses its `ENDPOINT`. With one set, it needs no key
  unless one is named, and is given `DEXICON__OLLAMA__TIMEOUT` to answer. `docker-compose.no-ollama.yml` starts the stack
  without Ollama.
- **More like this.** A search result in the web UI has a **More like this** button that lists up to five passages of
  other files closest in meaning to it, from the corpora the search looked in. It compares stored vectors, so nothing is
  embedded or indexed again. It does not search corpora on a different embedding model, and it is not recorded in the
  search history. The web UI uses `POST /api/similar`, which is not part of the integration API.
- **A `find_similar` MCP tool**, listed for keys with the `search` scope. It looks in every corpus the key can read
  unless it is given `searchCorpora`.
- **File preview on the Approvals screen.** A waiting request that adds a folder of files has a **Preview files** button,
  which lists what approving it would index.

### Changed

- **New installs refresh every ten minutes.** `.env.example` sets `DEXICON_INDEXING_REFRESHMINUTES=10`. An existing
  `.env` keeps its value, and an install without the setting stays manual. No file watcher was added. A file whose
  extraction times out is tried again on every refresh, once for each chunk set.
- **Search returns identical text once.** When a file has been copied into other folders, search returns one result for
  its text and names the other files: `sameTextAt` in the API, a `Same text also in:` line in `search_index`, and a list
  on the result in the web UI. The same applies to a passage that different files share, such as a licence header. The
  list covers the files the search looked at, which may not be every copy. `POST /api/context` and **Copy all as
  context** include the text once; `/api/context` does not name the other files. It follows **One hit per title**
  (`distinctTitles`); turn that off to have copies returned as separate results, up to `limit`. Passages that differ by
  more than their line endings are returned separately. Nothing is indexed again.

### Fixed

- **One focus indicator per control.** Segmented choices, tabs, corpus tiles, the multiple-choice selector's button, the
  Chunk sets and Filters toggles, file names on a corpus page and the selected file-type chips in Search showed an accent
  outline and their own focus ring at once when reached with the keyboard. They now show only the ring, and those with
  rounded corners keep them while they have focus. Options in the multiple-choice selector show a ring in place of the
  outline. Links in text keep the outline. In a Windows contrast theme, which hides focus rings, every control shows a
  system-coloured outline when it has keyboard focus.

---

## 0.15.0 — 2026-12-31

A preview of what a source would index, a `list_files` MCP tool, and fixes to cases where a refresh removed files that
still existed and where a page that failed to load looked empty.

### ⚠️ Upgrading

- **No database migrations.** Nothing is re-chunked, no key's scopes or corpora change, and there are no new settings.
- **The skill is at `dexicon-skill-version: 15`.** It describes `list_files`, which every key with the `search` scope
  gets on upgrade. To update the skill, run `scripts/install-mcp.ps1 -What skill`, adding `-Scope project -Project <dir>`
  for a project install. `dexicon-corpora.py` stays at `dexicon-hook-version: 3`.
- **A `.gitignore` or `.git/info/exclude` that the server cannot open is now reported on the job.** The job finishes `degraded` and the corpus reads `unavailable` until the server can open the file. For a file in a subfolder, excluding the folder also clears it. At the source's root, turning off `use_gitignore` does. Earlier releases logged a warning and applied the other rules without it.

### Added

- **Preview files before saving a source.** The **Add source** and **Edit source** dialogs have a **Preview files** button that lists what the settings would index, and what is skipped and why. It also says which files would be added to and removed from the ones indexed now. The counts cover every file, and each list shows the first ones. Nothing is saved. Commit history sources have no preview. The button calls `POST /api/corpora/{name}/sources/preview`, which needs an administrator.
- **Agents can list the files in a corpus** with the new `list_files` MCP tool. Keys with the `search` scope have it.
  It lists each file's path, by source folder, and marks a file that is not fully indexed. The `dexicon-search` skill
  is at `dexicon-skill-version: 15`.

### Fixed

- A `.gitignore` or `.git/info/exclude` that cannot be opened no longer makes a refresh remove files that its `!` lines had included, or index files that it excluded. The refresh leaves its folder as it was, which for `.git/info/exclude` or a `.gitignore` at the source's root is the whole source.
- Adding a source over a folder or file that the server cannot read no longer removes it from the index. The source above keeps its copy until the new source can read the file. The same applies where the new source's ignore files cannot be opened or used. While a pass moves files to a new source, a search can find them twice.
- The Jobs, Documents and Access pages say when their list could not be loaded and offer another try, where they
  showed it as empty.
- The New key dialog and the corpus choice on Documents no longer say there are no corpora when the corpus list has
  not loaded.
- The page of a deleted or renamed corpus says that there is no corpus of that name and links back to Corpora. It
  stayed on "Loading..." under an error.
- The corpus, Search history, Approvals and Embedding models pages offer another try when their first load fails,
  where they stayed on "Loading...".
- The **Choose file** button for importing a configuration has a pointer cursor and a hover state. The text beside a
  checkbox has a pointer cursor.
- On the Embedding models page, the list of a provider's models stays on screen when reading it again fails.
- **The error for an unknown file in a `dexicon://` resource no longer sends the agent to the corpus summary for a
  list of files.** The summary holds counts and sources.
- **`get_context` and the `dexicon://` file resource say when a file has no text, failed, was skipped or is waiting to
  be indexed.** They used to answer that there was no such file, except that the resource already reported a file with
  no text.
- **The notice about adding a folder twice.** The **Add source** dialog said that a second source on an indexed folder would index everything twice. It indexes no files, and the dialog now says so.

## 0.14.1 — 2026-12-31

Fixes to limits listed as known in earlier releases, and to cases where a refresh removed files that still existed.

### ⚠️ Upgrading

- **No database migrations.** Nothing is re-chunked, and no key's scopes or reach change.
- **One new setting.** `DEXICON_INDEXING_EXTRACTIONMEMORYMB` (2048) limits the memory for reading one document. Compose files from this release pass it through, so update the checkout with the image.
- **The skill and hooks are unchanged.** The skill stays at `dexicon-skill-version: 14` and `dexicon-corpora.py` at `dexicon-hook-version: 3`.
- **A folder the server cannot read now shows.** A job that reaches one finishes `degraded` and the corpus reads `unavailable` until the server can read it or the folder is excluded with a pattern such as `/private/`. Until then a chunk set cannot be made the default, the last-indexed time does not move, and each refresh is listed under Activity. Earlier releases treated a folder they could not list as empty.

### Fixed

- **A deeply nested PDF no longer ends the server.** PDF, DOCX, PPTX, EPUB and HTML files are read in a child process. A file that crashes its reader, or needs more memory than the limit, fails on its own. A reader still running 15 s after the extraction timeout is stopped.
- **An uploaded Claude Code transcript is read as a conversation.** It used to be stored as raw JSON. One already uploaded keeps its text until you delete it from every corpus that holds it and upload it again.
- **A model replaced during a full reindex is now reported.** The pass used to record the new model, although earlier files were embedded with the old one.
- **Two sources on the workspace root.** Each left the folder to the other, so neither indexed anything and a refresh removed the files already indexed. The older source now indexes them, as with two sources on any other folder.
- **Files under a folder that could not be listed were removed.** A refresh treated the folder as empty, for example when its permissions or its mount stopped a read. What was indexed there is now kept, and the job names the folder.
- **A file that could not be opened lost its indexed text.** It was recorded as binary content or, for a large transcript, as over the size cap. It now keeps what was indexed, and the job records the failure if the pass reads the file.
- **A folder that could be listed but not entered failed the whole indexing job.** It is now reported like a folder that cannot be listed.

## 0.14.0 — 2026-12-30

Links to searches and files, themes, a list of the files a job could not index, licence notices in the container image, and fixes to how folders are walked.

### ⚠️ Upgrading

- **One migration.** `RecordJobFileFailures` adds a `job_failures` table. No key's scopes or reach change, and nothing is re-chunked. On a copy of a catalogue that 0.14.0 had upgraded and written to, 0.13.0 signed in, listed the corpora and keys, and searched without errors.
- **The next refresh can change what is indexed.** UTF-16 files with a byte order mark are now indexed, which embeds them. A `.dexiconignore` inside a folder that a refresh now skips is no longer read, so files that its `!` lines brought back leave the index.
- **A search with an unknown `language` is now refused.** It used to return no results. Check any script or agent instructions that pass one.

### Added

- **Links to searches, files and filtered lists.** The address now holds the search on screen with its filters, an open file or document, the filters of the Corpora list, of a corpus's file list and of Search history, and the Approvals tab. Reloading, bookmarking or sending the address shows the same thing, and Back returns to the search before or closes the open file. Search text is therefore kept in the browser's history, also when `DEXICON_SEARCHLOG_STOREQUERYTEXT=false`. The web UI now routes with react-router, and existing addresses are unchanged.
- **Each job on the Jobs tab lists the files it could not index**, with the reason for each, when you choose its failed count. A job records at most 100. Without "Show routine refreshes", a corpus's newest job is listed when it has such files, even if it indexed nothing. A job that succeeded and indexed nothing is still deleted, with its list, after seven days, unless it is the newest job of its corpus. `GET /api/jobs/{id}/failures` returns the same list. Upgrading adds a `job_failures` table, and earlier jobs have no list.
- **A new key can be given an expiry on the Access page:** 7, 30 or 90 days, or one year. A key with an expiry shows the date.
- **The container image carries licence notices.** `/app/LICENSE` and `/app/NOTICE`, the NuGet notices and the GPL, LGPL and MPL texts under `/app/third-party`, and the web UI's notices at `/third-party-licenses.txt`. `/app/third-party/alpine-packages.txt` lists each Alpine package and where to find its source. The images up to 0.13.0 have none of them. The [licence review](docs/10-security-secrets.md#licence-review-of-the-dependency-tree) is redone, and now describes the Alpine packages in the image and the embedding model terms.
- **Settings, General has a theme, an accent colour and a density choice.** The themes are default, slate, midnight, blue, teal, green, red, plum, sepia and contrast, each with a light and a dark form. The eight accent colours (blue, indigo, violet, pink, teal, brown, slate and ink) colour buttons and selections. Compact density puts less space between and inside controls. The light or dark choice is now labelled Mode, and all four are remembered in the browser.

### Changed

- The sign-in page shows where to find the password behind **Where do I find the password?**, and after a wrong password.
- **Returning to the browser tab reloads health, corpora, jobs, approvals and keys**, and the health, Jobs and Approvals polls stop while the tab is hidden. Going back to Jobs, Approvals or Access within five minutes shows what it last loaded while it reloads. On Access, **Edit scopes** and **Edit corpora** wait for the reload. Search history still waits for **Refresh**.
- The current section in the top bar is underlined instead of filled with the accent colour.
- The dependency health panel scrolls when it is taller than the room below its button, and closes when focus moves elsewhere.
- The top bar stays on one row in a window 1,024 pixels wide.
- The warning for fewer results than asked for no longer names the `distinctTitles` parameter. It says to turn off "one hit per title".
- Times such as **finished 3h ago** on jobs, sources and the revoke dialog show the date and time when you hover over them.
- **Access shows each key as a card and puts revoked keys under Revoked keys**, closed until you open it. **Rename**, **Edit scopes**, **Edit corpora** and **Revoke** are in the same place on every card.
- **A search refuses a language that it does not know.** `language` in `POST /api/search`, `POST /api/context` and `search_index` returned no results for an unknown name, such as `C#`. It now answers with an error and the list of names (a 400 over REST). The argument also ignores case and takes several names separated by commas, such as `csharp,typescript`.
- **The Language filter on the Search screen is named File type and lists the programming languages and file formats in the scope**, with the number of files in each, and takes several. PDF, Word, PowerPoint and EPUB files and commits are listed as `text`. The API parameter is still `language`. The **Source** filter suggests the folders of the corpora in scope, and **Path prefix** and **Symbol** say what to type.
- `GET /api/languages` is new. It lists the languages of the files in the corpora the caller can search.
- **The reason a chunk set cannot be promoted is written under its buttons.** It was in the tooltip of a disabled button, which is not shown.
- A corpus that is unavailable or degraded says what that means and where to find the reason.
- Approvals name each setting in words, for example **Size limit (KB)** in place of `maxFileKb`.
- Search history suggests key and corpus names in its filters. The Jobs tab names the chunk set that a job is limited to, and describes its phase in words.
- **The MCP tool descriptions, the server's error messages and the `dexicon-search` skill are rewritten in plain words.** No argument, default or limit changed. The degraded reason (`degradedReason` over REST, the `! DEGRADED:` line over MCP) is now `the embedding service is unavailable, so only keyword results are shown`, and the title of the 503 that a git failure returns is `Could not run git`. A client that compares these texts exactly needs the new ones.
- The error for a `source` that matches nothing lists a source at the workspace root as `/`. It was listed as an empty name.
- In MCP search results and in context passages, a source at the workspace root is labelled `in /` when the results come from several source folders. It had no label, and results from that source and one other folder had no labels at all. The **Source** filter on the Search screen suggests it as `/ (source at the workspace root)`.
- **The skill is at `dexicon-skill-version: 14` and `dexicon-corpora.py` at `dexicon-hook-version: 3`**, with wording changes only, so updating is optional. To update, run `scripts/install-mcp.ps1 -What skill` and `scripts/install-mcp.ps1 -What hooks`.
- Hints and labels are corrected on the Search, corpus, chunk set, access and dependencies screens. Among them, the **Default filters** dialog says that saving rescans the corpus, and the new corpus form always says that the embedding model cannot be changed later.
- **Hints, warnings and messages across the web UI are rewritten in plain words.** Each hint says what the field does. The **Explain** button of a search is named **Search details**, and **Read on** in the file viewer is named **Show more**.
- Dialogs no longer scroll sideways on a phone when a model name or an option is long.
- **The Corpora list has a Sort by menu:** name, recently indexed, recently added, or most files, chunks, sources, chunk sets or failed files. The browser remembers the choice.
- The text filter on the Corpora list puts matches in the name first, then matches in the description. It also finds a corpus by its source folders, and a corpus found only that way shows the folder on its card.
- Settings has one **Configuration** panel, with an **Export** part and an **Import** part. They were two panels.
- **`/app` in the container image is about 50 MB smaller.** It held SQLite's native library for every platform and now holds the one for the image's own architecture, as `/app/libe_sqlite3.so`. The `/app/runtimes` folder is gone. Earlier images also held a second copy of `/app`, because a build step changed its owner. That copy is gone too: `/app` now belongs to root, and the service user only reads it.

### Fixed

- **A file indexed through two overlapping sources is one result** when `distinctTitles` is on. It was returned once
  for each source.
- **The OpenAPI documents list a member that can be null as optional.** The API leaves a null out of its JSON, and the
  documents listed those members as required, so generated clients typed them as always present.
  `ExportedSource.rootPath` is now listed as a required string. Import already refused a source without it.
- **The `search_index` description of `maxCharsPerHit` says that 1 lists where something is found,** with almost
  none of each result's text.
- **A job no longer reads 100% while its next source is being listed.** The progress bar and `index_status` show
  the files done so far, without a percentage, until that source's files are counted.
- **A refresh skips the folders that a source's exclude globs match, whatever `!` lines the `.gitignore` holds.** A pattern such as `!*.[Cc]ache/`, from the stock Visual Studio `.gitignore`, made the walk read every excluded folder, including `node_modules`, to find files to bring back. It now enters an excluded folder only for a `!` line that comes after the rule excluding it, and the exclude globs are the last rules. A folder excluded only by an earlier rule, such as the built-in exclusion of `bin`, is still read when a later `!` line could apply to a file inside it. A `.dexiconignore` inside a folder that is now skipped is no longer read, so files that its `!` lines brought back leave the index.
- **UTF-16 files with a byte order mark in a folder are indexed.** A file with a UTF-16 byte order mark was skipped as binary. SQL Server writes its generated scripts this way. The next refresh picks such files up. The size cap counts bytes, which in UTF-16 are about two for each character. An upload beginning `FF FE 00 00`, the UTF-32 byte order mark, is now refused as binary.
- A screen that fails to draw shows the error and a **Reload** button. Before, the whole app went blank.
- **The `claude mcp add` command for a new key uses the address you opened Dexicon at.** It always said `http://localhost:8477`, so it did not connect when the port, host or scheme was different. It is now one line, which also runs in PowerShell. `mcpAddCommand` from `POST /api/tokens` follows the request's `Origin` header, or its `Host` header.
- Revoking, renaming or changing the scopes of a key no longer empties the server's cache of model details and query embeddings.
- **Removing a source while it was being indexed could leave some of its content in search results.** Each pass now starts by deleting the points of sources that no longer exist, and a removal made while a job is working queues a refresh.
- **Uploaded files are extracted a few at a time,** as many as `DEXICON__INDEXING__MAXCONCURRENTEXTRACTIONS` (4 by default), separately from indexing. Before, every upload in flight was parsed at once.
- Detaching the last copy of a document while the same file was being uploaded could delete the uploaded bytes.

## 0.13.0 — 2026-12-26

A security fix for the admin sign-in, a daily cleanup of old job records, and search filters in the search history.

### ⚠️ Upgrading

- **The first start deletes old job records, and there is no setting to turn this off.** A job is deleted if it succeeded, indexed no file, wrote no chunk and was queued more than seven days ago, unless it is the newest job of its corpus. That includes a job that listed files it could not extract; the files keep their failed status. On a copy of a catalogue with 148,977 jobs, 130,988 were deleted in 12 seconds. Rolling back does not restore them, so back up the data volume first if you want to keep them. The catalogue file stays the same size.
- **One migration.** `SearchLogRecordsFilters` adds a nullable column to `search_log`. Nothing is reindexed, no key's scopes or reach change, and no dependency changed. 0.12.0 opened a copy of an upgraded catalogue without errors.
- **If you keep your own compose file** and want to change the new sign-in wait, add `DEXICON__ADMIN__SIGNINWAITSECONDS: ${DEXICON_ADMIN_SIGNINWAITSECONDS:-35}` to the `dexicon` service. Without it the default of 35 seconds applies.
- **The `dexicon-search` skill is at `dexicon-skill-version: 13`**, with wording changes only, so updating is optional. To update, run `scripts/install-mcp.ps1 -What skill`, adding `-Scope project -Project <dir>` for a project install. The hook scripts are unchanged.

### Security

- **The admin sign-in delay now applies to attempts sent at the same time.** Before, parallel wrong passwords waited the same delay together and were all checked. One password is now checked at a time. Another attempt waits for its turn and is refused with 429 when the wait runs out. `DEXICON_ADMIN_SIGNINWAITSECONDS` in `.env` sets the wait, from 1 to 300 seconds, default 35.
- A caller who keeps sending attempts can cause yours to be refused for as long as they continue. Signed-in sessions and API keys are not affected.

### Changed

- **Old job records are deleted daily** (#466). Most are scheduled refreshes, which add a job for each corpus. A refresh that only removed files is deleted too.
- **The search log records the result limit and the filters of each search** (#467): path, source, language, symbol, section, phrase, and whether every copy of a document was asked for. Search history lists the filters under the query, and **Search again** restores them with the limit. If part of the scope or the section filter cannot be restored (a section filter needs a commit history in the scope, for example), it fills the form, does not run the search and says why.
- `GET /api/searches` returns the limit and the filters as `filters`. With `DEXICON_SEARCHLOG_STOREQUERYTEXT=false` in `.env`, the text of the filters is dropped with the text of the query. Filters were not recorded for earlier searches.
- **The README, the overview and seven other pages are rewritten in plainer English**, and several claims in them are corrected (#462, #465). Page titles in `docs/` no longer carry numbers or dashes, and several headings were renamed, so some section links have changed.

## 0.12.0 — 2026-12-26

### ⚠️ Upgrading

- **New corpora embed each file's chunks under its title (D-60, #456).** Every corpus created after the upgrade has title context on, through the web UI, the API, MCP or an import file that does not say otherwise. It has an effect where the model's document template has `{title}`: the built-in templates of `embeddinggemma` and `embeddinggemma-2` do, and a saved model profile without it gives no titles until it is edited. A new chunk set in an existing corpus takes the setting from the corpus's default set, and has it on when that set was made before the option existed. To embed as 0.11.0 did, create the corpus through the API or an import file with `titleContext: false`, or turn title context off in the chunk set form afterwards, which embeds the set's files again.
- **Existing chunk sets keep embedding as they did, and nothing is reindexed.** Their title context is unset, which embeds without titles and gives the same file fingerprints as before. The exception is a model whose saved profile already held the text `{title}` in its document template: that text was sent as it stood and is now a placeholder, so the files of the sets on that model are embedded again at their next refresh, and `/healthz` lists those sets in `changedFramings` until a full reindex.
- **Turning title context on for an existing set embeds every file of it again**, except commit history, where the model's document template has `{title}`. To compare first, add a second chunk set with it on, use **Compare** (#458), and promote the set if it is better. A search over sets with and without titles compares vectors embedded with different framings; the effect was not measured.
- **Three migrations.** `ChunkSetsCanEmbedTitles` and `ChunkSetsRecordCoveredSources` each add a nullable column to `chunk_sets`, and `JobsHaveAStateIndex` adds an index to `jobs`. No chunker version or extractor version changed. The hooks and the skill (`dexicon-skill-version: 12`) are unchanged, no key's scopes or reach change, no dependency changed, and the image runs the same .NET 11.0.1 as 0.11.0.
- **API.** `titleContext` is an optional field when a corpus or chunk set is created and when a set is changed, and a field of the chunk set in responses, where it can be null; a configuration export carries it. The export of a set made before the option existed gives no value, so importing it as a new corpus turns title context on; set `titleContext` to `false` in the file to keep it off. A chunk set in responses also has `promoteBlocker`, the reason promoting it would be refused, when it would be. `/healthz` gains `version`. `GET /api/searches` accepts `surface` more than once, and a request with one value works as before; the OpenAPI type of the parameter is now an array, which changes a generated client. The OpenAPI documents are stamped 0.12, and the integration document gains `titleContext` and `promoteBlocker` on a chunk set.
- **Coming from 0.10.1 or earlier**, the first start also rewrites the keyword vectors as the 0.11.0 notes describe.
- **Rolling back to 0.11.0** needs nothing undone in the catalogue; 0.11.0 ignores the new columns and the index. A set with title context on that uses a built-in template is embedded again without titles at its next refresh, and with them after the next upgrade. 0.11.0 sends the text `{title}` in a saved model profile as it stands, so take it out of the profile before rolling back. Saving the profile rebuilds every chunk set on that model; let the rebuild finish first. Those sets get no titles after the next upgrade until `{title}` is put back, which rebuilds them again.

### Changes

- **Title context (D-60, #456).** A model's document template can contain `{title}`, and the built-in templates of `embeddinggemma` and `embeddinggemma-2` are now `title: {title} | text: {text}`. The title is the file name without its extension for a PDF, DOCX, PPTX, EPUB or HTML file and the path for any other file, at most 200 characters; commit history has none and is embedded with `none`, as before. With a template that has no `{title}` the option changes nothing. Measured with `embeddinggemma` on 204 logged queries, on top of the keyword weighting of 0.11.0: nDCG@10 +0.023 (95% interval +0.013 to +0.034), 105 queries better and 45 worse, and success@3 0.779 with titles against 0.789 without ([docs/benchmarks.md](docs/benchmarks.md)). The measured vectors also titled commits with their subject lines, which scored lower on the 21 commit history queries and is left out here. A query template that contains `{title}` is refused with a 400.
- **Compare a chunk set with the default (#458).** **Compare**, on every chunk set that holds chunks except the default, runs one query against both sets and lists the two answers side by side, 10 results each, with the place each document held in the default set's list. Each list shows its own warnings, such as a set that answered by keyword alone, and a notice says when either set still has files to index.
- **Search scope as a multi-select dropdown (#450).** It lists the corpora and their other chunk sets, stays open while items are ticked, and replaces the tick boxes that were under Filters. The notices shown when a corpus in the scope no longer exists say in plain terms what was removed, and **Search again** in Search history is an icon button.
- **Search history filters by several interfaces (#451)**, and below 1024 px shows each search as a block instead of a table that scrolls sideways (#457).
- **The Corpora list filters by text and state (#452).** The text matches names and descriptions.
- **Settings has a Dependencies tab, and Models is named Embedding models (#454).** The address of Embedding models is still `#/models`. The health popover links to the Dependencies tab.
- **The running version is in a footer (#455)**, "Dexicon v" and the version, and the header no longer shows the application's name.

### Fixes

- **An error from one screen no longer stays on the others (#457).** The page banner clears when another screen or corpus is opened. A failed search is kept with the search and shown on return to Search. A failed read of the corpus list stays until a read succeeds or it is dismissed, and Corpora then says that the list did not load; it said "No corpora yet" before.
- **A chunk set can no longer be promoted before it has been built (#461).** The check counted files waiting to be indexed, and a pass lists them one source at a time, so before the first list and between two sources an empty or partly built set was accepted, and searches of the corpus returned nothing or incomplete results. `promote` now also answers `409` until a pass over every source has finished for the set, until one has started and finished since the newest source was added (for a set last indexed by 0.11.0 or earlier, finished without embedding failures), and when files failed and the set's chunk count is zero. A set with some failed files can still be promoted. The **Promote** button is disabled in the same cases and gives the reason. A set that has only ever had passes with embedding failures needs one more pass after the upgrade before it can be promoted.
- **A search over two chunk sets of one corpus answered `500` (#461).** Naming both, such as `books` and `books:fine`, failed in search and in `/api/context`. Each hit is now named for the set it came from, and the text around it is read from that set.
- **Open** on a search result from a chunk set other than the default showed the default set's copy of the file, or `Not indexed` when that set did not hold it. It now opens the file from the set the result names (#461).
- The Corpora screens show **indexing** when a job starts, where they kept the previous state and counts until it ended (#461).
- **A chunk set could be named `.` or `..`, and deleting the set `..` deleted its corpus (#463).** Clients remove `..` from a URL path before sending it, so the request reached the corpus. Creating a chunk set, and creating or renaming a corpus, now refuses both names with a `400`, and names that contain `%2F`, and the web UI addresses a chunk set by its id. A chunk set name also gets the limits a corpus name has: 200 characters, no control character. An existing set with such a name keeps working; through the API, use its id.
- A corpus or chunk set with `/` in its name was not found when a request named it in the URL, so its page did not open in the web UI and the set could not be edited, promoted or deleted (#463).
- **Search kept a scope such as `docs:fine` only until `fine` was promoted (#463).** The entry was then removed with a notice that no chunk set had that name, and the next search covered every corpus if it was the only entry. Search again on a logged search of that set did not run. Both now read the default set's name as its corpus.
- The Corpora filter could hide a corpus just created; creating one now clears it. **Clear the filters** moves the focus to the filter, and a long name wraps in the scope menu (#463).
- An address with a `%` that starts no escape, such as `#/corpora/100%`, showed a blank page (#463).
- **Search said "still indexing; results are incomplete" during every scheduled refresh (#464).** In one catalogue's log, 44 of the 53 searches with that note ran during a refresh that changed nothing. The note now appears while a corpus is indexed for the first time or with a new source. During any other refresh there is no note until the refresh reaches a file it has to index, and then it says that files it has not finished can be missing. A job also no longer hides the note that the last pass could not read a source or embed some files.
- Every search and every `/healthz` poll read the whole job history to find the running jobs. An index on the state and corpus of a job replaces that: 161 ms before and under 0.1 ms after over 20 corpora, on a catalogue of 148,977 jobs (#464).
- Two form fields side by side, such as **Chunk size** and **Overlap**, no longer sit at different heights when one has the longer hint (#461).
- A file that failed to embed after its old vectors were deleted kept its old chunk count. It now counts none (#461).
- Two source files held raw NUL bytes inside string literals, which made grep treat them as binary. They are written as escapes, with no change in behaviour (#459).

### Documentation

- docs/04 describes title context and `{title}` in model templates, D-60 records the decision, and docs/08 covers the changed screens.
- A prose pass over README, CONTRIBUTING and `docs/`, with two diagram borders corrected (#453), and a new README screenshot (#457).

### Verified against 0.11.0

The rollback test and the rehearsal ran on an image built from the branch of #464 at `17a0c8a`, which has the three migrations. The later commits of #464 change the search note, what a kept chunk set records, tests and texts, and add no migration.

- **Tests.** CI on main at `19adef5`, before #461: 4,152 .NET tests (4,150 passed, 2 skipped, 0 failed) and 824 web UI tests in 35 files passed. The release commit's own CI run covers #461, #463 and #464.
- **Rollback.** The image opened a copy of the live catalogue taken before the 0.11.0 deploy, stored and indexed an upload, searched it and created a key (0 failures, 0 ERR/FTL lines); the 0.11.0 image then opened the same volume, listed the corpora and the 11 keys including the new one, found the document, and `integrity_check` was ok.
- **Titles across a rollback.** On corpora made by the previous build, a refresh after the upgrade skipped 16 of 16 and 2 of 2 files and wrote no chunks. Rolled back and forward again on the same data, sets without titles were skipped and a set with titles was embedded again each way. This ran on a build of #456 before it was merged.
- **Upgrade rehearsal.** The same image on that catalogue copy, Qdrant v1.21.0, with the smoke, sweep, detach and restart steps: three migrations added, `integrity_check` ok, 0 smoke failures, no 5xx in the sweep, 0 evidence failures and 0 detach smoke failures. The application log has the same 3 ERR lines as the 0.11.0 rehearsal and 29 warning lines against 33; the restart log has 3 ERR lines in both. The rehearsal leaves the embedding service unreachable and starts with empty collections, so it embeds nothing.
- **Web UI and API.** On a throwaway instance with nine of this repository's documents: a new corpus and a set added to it had title context on, and a set created with `titleContext: false` had it off; `surface=api&surface=mcp` was accepted and an unknown value refused with a 400; the footer showed the version; Compare listed 8 documents from each set with their places and reported no console errors.
- **Promotion.** On an image built from `39c9151`: while a second chunk set was built over two sources (27 files, 1,164 chunks), `promote` was called continuously. Every request was refused with `409` until the set was ready, including between the two sources, and the next was accepted (1,504 requests).
- **Web UI after #461.** On the image from `39c9151`: Open from a set other than the default, and again after renaming the corpus, and an exact phrase. On images from earlier commits of the branch: Promote disabled with its reason during a build and enabled after it, a promotion, one search over both sets of a corpus, Compare, the corpora filter, Settings, Activity and Search history.
- **Names and scopes (#463).** On an image from `675dfd1`: a corpus and a chunk set with `/` in their names were read and edited by name, `.`, `..`, a line break, 201 characters and a colon were each refused with a `400`, the corpus page opened, the set was promoted, and the kept scope that named it became its corpus with no notice. A corpus name of 188 characters wrapped in the scope menu at 375 px.
- **The search note (#464).** On an image built from `8cb392e`, one corpus of this repository's documents was searched continuously while jobs ran. All 834 searches during the first build and all 153 during the pass after a source was added said the results are incomplete. None of the 30 during five refreshes with nothing changed had a note. During a refresh with 60 new files, 720 of 830 said that files can be missing, from the first file indexed, 5 s after the start.

## 0.11.0 — 2026-12-24

### ⚠️ Upgrading

- **Keyword ranking changes.** A chunk's keyword (sparse) vector now stores saturated term frequency, `tf × (k1 + 1) / (tf + k1)` with `k1 = 1.2`, the BM25 term-frequency curve with no length normalisation (`b = 0`). Queries keep raw counts and Qdrant still applies IDF (D-59, #444). On 204 logged queries replayed against a copy of one instance's data and graded blind, nDCG@10 went from 0.565 to 0.730 (+0.165, 95% interval +0.139 to +0.192) and success@3 from 0.637 to 0.789; every corpus gained between +0.122 and +0.180. The method and the three arms that were measured and not built are in [docs/benchmarks.md](docs/benchmarks.md).
- **The first start after the upgrade rewrites the keyword vector of every chunk in place** from the counts already stored. No file is read and nothing is embedded. On a restored copy of the maintainer's data (686,212 chunks in two collections, Qdrant v1.21.0) it took 50.2 minutes, about 13,700 chunks a minute; the comparison afterwards found every one of the 683,420 chunks with a keyword vector holding the measured values and none left unmarked (the other 2,792 have no keyword vector). The rewrite runs as a background service, so the app serves requests while it runs (search during the rehearsed rewrite was not measured). Until it finishes, a chunk not yet rewritten can score higher on the keyword side than one that was. Each collection it rewrote logs `Marked sparse_weighting on N point(s) of <collection>, saturating the sparse vector of M`, and the whole rewrite `Set the keyword weighting of N point(s) written before it was recorded`. The total in the second message counts points selected, and on that copy it was 688,523, 2,311 more than the points it held, for a reason not yet found. If Qdrant cannot be reached, the rewrite makes up to 10 attempts 1 minute apart, then logs a warning, and the next start finishes it. A chunk indexed during the rewrite is written saturated, and the update filter leaves it alone; that was tested against a scripted Qdrant client, not with a running indexer.
- **Nothing is reindexed.** No migration, chunker version or extractor version changed. The OpenAPI documents, the hooks and the skill (`dexicon-skill-version: 12`) are unchanged, no key's scopes or reach change, no dependency changed, and the image runs the same .NET 11.0.1 as 0.10.1.
- **Rolling back to 0.10.1** needs nothing undone in the catalogue. The saturated vectors and the `sparse_weighting` payload and its index stay in Qdrant; 0.10.1 searches them as before and writes raw counts, without the marker, for any chunk it indexes, so rankings mix the two weightings until the next upgrade, whose start rewrites the unmarked chunks again.

### Changes

- **Keyword vectors store saturated term frequency (#444).** `SparseEncoder.EncodeDocument` saturates a chunk's counts and `Encode` (queries) is unchanged. Every chunk point is written with `sparse_weighting: saturated`, each collection gets a keyword index on that field at start, and the start-up rewrite (`SparseWeightingBackfillService`) converts the chunks written before it, 256 points per batch, with an update filter on the missing marker so a chunk the indexer rewrote in the meantime is left alone; a batch that Qdrant answers with NotFound (a point deleted since the scroll) is sent again for the points that remain, up to three sends. The retry loop it shares with the `pathPrefix` backfill moved to `StartupBackfill`.
- **Search screen in the web UI (#445).** No server change: every filter is a parameter `POST /api/search` already accepts.
  - A **Filters** disclosure with path prefix, source, language, symbol, exact phrase, characters per hit (a whole number from 0 to 100,000), one hit per title, and a choice of several corpora or a corpus's non-default chunk set (`name:set`). Collapsed, it shows how many are set. A phrase alone is enough to search.
  - The query, filters, results and Explain are **kept when another screen is opened**, so returning to Search shows the last search without running it again. A reload or sign-out clears them. A kept scope entry whose corpus was deleted is dropped and named in a notice. Opening Search or Search history reads the corpus list again, so a corpus deleted through MCP, the API or another tab is dropped too.
  - **Search again** on Search history rows whose whole query text is stored opens Search with the logged query, scope and mode (the default mode for a degraded row) and runs it once. The click reads the corpus list and decides from that answer. It does not run, and shows a notice instead, when the log cut the scope, an entry names no listed corpus, or the corpus list could not be read. Filters the log does not record (including `phrase`) reset to their defaults.
  - Hit cards show the chunk index and the hit's symbols, and a hit with no `location` is cited by the server's rule (`file:N`, `file:start-end`, or a page, chapter or slide anchor). **Copy all as context** copies the hits on screen as one Markdown block, a heading and a code fence per hit.
  - The `/` shortcut no longer fires from a field, while a dialog, listbox or menu is open, or with Ctrl, Meta or Alt held.

### Documentation

- docs/04 describes the keyword weights as the BM25 term-frequency curve with `b = 0` and the start-up rewrite, replacing the 0.10.1 description of raw term counts with no saturation; docs/05 gives the formula, the rewrite and its effect on rankings until it finishes. D-06 refers to that text, D-07 carries a revision note and D-59 records the decision.
- docs/benchmarks.md has the measurement of 2026-12-24 (keyword weighting, title framing, a symbol boost and a reranker), and docs/08 the Search screen.
- `scripts/bench/rankbench` (#446) holds the tool and grading scripts the measurement used, with a README on rerunning it.

### Verified against 0.10.1

The rollback test and the rehearsal ran on an image built from main at `adbe1cd`, which holds #444, #445 and #446.

- **Tests.** CI on main at `adbe1cd`: 4,103 .NET tests (4,101 passed, 2 skipped, 0 failed) and 34 web UI test files passed. The web UI suite also passed 777 tests in 34 files locally on the last commit of #445, and `npm run typecheck` and `npm run build` succeeded.
- **Rollback.** The rollback test opened a copy of the live catalogue, stored and indexed an upload, searched it and created a key (0 failures, 0 ERR/FTL lines); the 0.10.1 image then opened the same volume, listed the corpora and the 11 keys including the new one, found the document, and `integrity_check` was ok.
- **Upgrade rehearsal.** The same image on the backup taken before the 0.10.1 deploy (2026-12-24 12:48Z), Qdrant v1.21.0, with the smoke, sweep, detach and restart steps: 0 evidence failures and 0 detach smoke failures. The application log has the same 3 ERR lines as the 0.10.1 rehearsal, 70 lines that are ERR or FTL or mention an exception against 50, and 33 warning lines against 28. The extra lines are embedding attempts against the embedding service, which the rehearsal leaves unreachable by design: 14 `HttpRequestException` lines against 9, and 3 warnings for `nomic-embed-text`, a second model that appears only in this run's log. The restart log has 3 ERR lines in both. This rehearsal starts with empty collections, so the keyword rewrite had nothing to do there.
- **Keyword rewrite.** Rehearsed on a restored copy of the vector store (the figures under Upgrading), with a comparison of every rewritten chunk against the measured vectors.
- **Web UI.** An image built from #445 on a throwaway instance with three small corpora: filters and their validation, a two-corpus scope, Copy all as context, the kept state and busy state across screens, the `/` shortcut, a degraded search, and Search again from an ordinary row and from a row naming a corpus deleted through the API (notice shown, no request sent).

### Not run

- A search load during the keyword rewrite, and the rewrite alongside a running indexer.

## 0.10.1 — 2026-12-24

### ⚠️ Upgrading

- **Search results change where one folder holds files of different formats with one name.** With `distinctTitles` (default on), hits no longer merge for `run.ps1` and `run.sh`, `Button.tsx` and `Button.css`, or `Setup.pdf` and `Setup.md`. Nothing is
  reindexed; see Fixes (#439).
- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed. The OpenAPI documents, the hooks and the skill (`dexicon-skill-version: 12`) are
  unchanged, no key's scopes or reach change, and the image runs the same .NET 11.0.1 as 0.10.0.
- **The Ollama default moves from 0.40.23 to 0.40.25** in `docker-compose.yml`, `.env.example` and [docs/09](docs/09-deployment.md). **An install with no `OLLAMA_TAG` in `.env` has its Ollama
  recreated on 0.40.25 by the `docker compose pull` and `docker compose up -d` of the ordinary upgrade;** the models are in the Ollama volume and stay. A `.env` copied from an earlier
  `.env.example` pins the tag it named and does not move; to choose when, set `OLLAMA_TAG=0.40.23` before upgrading. The move was made on the maintainer's install (RTX 5070 Ti) on 2026-12-23
  and compared: 9 fixed texts embedded by both models gave cosine 1.0 on both versions (component difference 0), and of 25 queries, 23 returned the same top 10 in the same order and 24 the
  same set (one query swapped its tenth hit with another whose score was 1.028 as well, to three decimals); the largest score difference was 0.0002. The comparison script is maintainer tooling outside this repository. Other GPUs and other models were not compared.
- **Ulid 1.4.1 to 2.0.1.** The code calls `Ulid.NewUlid()` at 14 sites in 10 source files and uses nothing else of the library; it does not parse an id, read one from JSON, or pass a timestamp, which are the calls the
  2.0 notes list as changed. A new id is still 26 characters of Crockford base32 that sort in creation order (checked with one id and a second one 5 ms later; the assembly version is 2.0.1.0).
- **Rolling back to 0.10.0** needs nothing undone in the catalogue: no migration changed. An install on the Ollama default is recreated on 0.40.23 by `docker compose up -d` with the 0.10.0 compose file; the models stay in the volume.

### Fixes

- **The 0.10.0 notes said the configuration export and import could answer 500 under concurrent writes.** That was not reproduced. Two tests (`ConfigExportQueryTests`) delete a corpus, and add one,
  between the statements of the export's split query on SQLite, and the export returns the catalogue as it was when the query began, with no exception. The tests pin that behaviour, which the split
  queries of the export and import depend on under Entity Framework Core 11; the 0.10.0 section is corrected. The import's query has no such test.

- **`distinctTitles` no longer merges files of different formats that share a folder and a name (#439).** Two hits were one result when they came from the same source and folder and their names
  were equal once the extension was removed, so `run.ps1` and `run.sh`, or `Button.tsx` and `Button.css`, came back as one result. The extension is now removed only for the formats whose extractor
  claims a file by its extension (`.pdf`, `.docx`, `.pptx`, `.epub`, `.html`, `.htm`), the case the setting exists for: one title held in two document formats. A library of code therefore has fewer hits
  merged into one result than before. In one instance's catalogue of 36,254 files (measured with maintainer tooling outside this repository), 137 groups shared a source, folder and stem on 2026-12-24: 99 held no document format and are now separate
  results, 38 held only document formats and still collapse, and none mixed the two. Stored data does not change.

### Dependencies

- OllamaSharp 5.5.3 to 5.5.7. The upstream notes list: `/api/tags` capabilities deserialized (5.5.5), cached prompt token counts exposed (5.5.5), tool call ids round-tripped through the
  Microsoft.Extensions.AI mapping (5.5.6), `ResponseError` thrown for error lines in chat and generate streams (5.5.7), and an `IDecisionClient` adapter for System One (5.5.4). The application calls the embedding,
  model list, model pull and model delete methods only.
- Ulid 1.4.1 to 2.0.1 (above). The upstream notes list stricter `Parse`, `TryParse` and JSON handling, the comparison operators, and a fix to the assembly version of the 2.0.0 packages.
- Web UI: lucide-react 1.95.0 to 1.96.0, vite 8.4.5 to 8.4.6 (with rolldown 1.5.1 to 1.6.0 and its 16 platform bindings, and @oxc-project/types 0.163.0 to 0.164.0; no other package in the lock file changed version).
- `actions/create-github-app-token` 3.4.0 to 3.5.0 in the Dependabot auto-merge workflow. The upstream notes list optional GitHub Actions OIDC authentication and two dependency bumps. The pinned
  commit `acaece7` is the `v3.5.0` tag.
- Held: Microsoft.CodeAnalysis 5.13.0 (Entity Framework Core Design 11.0.1 needs 5.9.0) and TypeScript 7.1.2 (a major version, not evaluated).

### Documentation

- docs/09 names Ollama 0.40.25 as the default and records the 0.40.23 to 0.40.25 comparison under the Ollama upgrade procedure. Its measurements on 0.40.23 and 0.40.16 are unchanged.
- docs/05 states the `distinctTitles` rule. docs/04 says the sparse score is TF-IDF, not BM25: the sparse vectors hold raw term counts and Qdrant applies IDF on the query side, with no saturation or
  length normalisation. D-06 refers to that text (#439).

### Verified against 0.10.0

The tests, the rollback test and the first rehearsal ran on the tree of commit `7db2733`. Main then took #439 (`distinctTitles`, in `src/Dexicon.Core/Search/SearchPresentation.cs`, with its docs and tests).
The rollback test and the rehearsal were run again on an image built from main with #439 (`a32a067`), and the CI run on that commit ran the whole suite. Main then took #440, which changes `docs/11-roadmap.md` only.

- **Tests.** The .NET suite in a container (SDK 11.0.101, invariant globalization): 4,063 passed, 5 skipped (3 permission tests, which the container user bypasses, and 2 that run on Windows only), 0 failed, 7 min 41 s.
  The web UI built (`npm run build`) and type-checked, and `npm audit` reported 0 vulnerabilities. The web UI tests did not give a result in a container on a host at full CPU load (workers timed out starting), so the CI run on the pull request is their run.
- **Rollback.** On an image built from that commit, the rollback test opened a copy of the live catalogue, stored and indexed an upload, searched it and created a key (0 failures, 0 ERR/FTL lines); the 0.10.0 image then opened the
  same volume, listed the corpora and the new key, found the document, and `integrity_check` was ok.
- **Upgrade rehearsal.** The same image on a restored backup, with the smoke, sweep, detach and restart steps: 0 evidence failures and 0 detach smoke failures. The run logged 30 warning lines in the application log. The rehearsal of the 0.10.0 tag commit logged 35, an earlier 0.10.0 build 58, and the 0.9.2 control 32. The restart log of each run has the same 3 ERR/FTL lines.
- **Main with #439 (`a32a067`).** CI: 4,072 .NET tests (4,070 passed, 2 skipped, 0 failed) and 27 web UI test files passed. The CI run does not skip the 3 permission tests that the container run skips, and skips the same 2 Windows-only tests. Rollback test to the 0.10.0 image: 0 failures, 0 ERR/FTL lines on both images, `integrity_check` ok.
  Rehearsal: 0 evidence failures and 0 detach smoke failures, 28 warning lines in the application log and the same 3 ERR/FTL lines in the restart log.
- **Published image, after the tag.** The MCP wire probe (maintainer tooling outside this repository, 42 entries) matches the 0.10.0 recording on the same backup, apart from `serverInfo.version`, the echoed request text and two trace ids. A web UI walk on the 0.10.1 image signed in, created a corpus, uploaded and indexed a document, searched it (1 result, highlighted) and opened Jobs, Search history, Documents, Access, Settings and Approvals, with no console errors. The first corpus create took over 2 minutes while the shared Ollama was indexing other corpora; the 0.10.0 image took 65 s on the same call.
- **Not run.** The Ollama move on hardware other than the maintainer's.

## 0.10.0 — 2026-12-23

The runtime moves from .NET 10 LTS to .NET 11 STS ([D-58](docs/decisions.md#d-58-the-runtime-moves-from-net-10-lts-to-net-11-sts)), with the packages that need it. 0.9.2 is the same
application on .NET 10 with every package current, so the two releases differ in the runtime and the packages that follow it.

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed. The Qdrant default (v1.21.0), the Ollama default (0.40.23) and the skill
  (`dexicon-skill-version: 12`) are unchanged, and no key's scopes or reach change. Qdrant and Ollama containers are not recreated by the upgrade.
- **The image runs .NET 11.0.1** (`mcr.microsoft.com/dotnet/aspnet:11.0-alpine`, built on SDK 11.0.101). .NET 11 is a Standard Term Support release, supported until 2028-11-14. An
  installation built from source needs the .NET 11 SDK (`global.json` pins 11.0.100).
- **The OpenAPI documents are version 3.2.0** (3.1.1 before), generated by ASP.NET Core 11, and `SearchHit.location` is typed as a string in them. The service already returned a string there;
  a client generated from the old document typed it as nullable. Schemas are listed in a different order. `info.version` is `0.10`.
- **Case folding is unchanged under the shipped settings.** The projects, the container image and CI run with invariant globalization, and there the .NET 11.0.1 case table has the same 2,366 code points with a case in the Basic Multilingual Plane as .NET 10, and the matcher and the regular expression it is compared against agree on every pair. With ICU (invariant globalization off) the table has 2,373, and the matcher folds U+A7CE and U+A7CF, U+A7D2 and U+A7D3, and U+A7D4 and U+A7D5, which the regular expression does not match; a path that differs only by one of these letters in case then matches an ignore pattern written in the other case. Code points above the plane were not compared. A later runtime can add pairs again.
- **A job reads its corpus by one statement.** `CorpusIndexer` loads a corpus with its sources and chunk sets by a single query. EF Core 11 throws `DbQueryConcurrencyException`
  when the rows of a split query cannot be correlated because data changed between its statements. On SQLite the statements of one split query read a single snapshot:
  `ConfigExportQueryTests` deletes a corpus, and adds one, between the statements of the export's query, and the export returns the catalogue as it was when the query began.
  The exception was not reproduced, and the single query does not depend on that snapshot. The configuration export and import still use split queries.
- **Rolling back to 0.9.2** needs nothing undone in the catalogue: no migration changed. The backup in step 2 of the upgrade procedure in [docs/09](docs/09-deployment.md) is the way back
  for anything else. The rollback was run (below): the new image wrote to a copy of the live catalogue, and the 0.9.2 image opened it.

### Dependencies

Differences between the resolved graphs of 0.9.2 (`dotnet list package --include-transitive`, net10.0) and this release (net11.0): 86 of 127 packages differ.

- Microsoft.EntityFrameworkCore.Sqlite and Design 10.0.16 to 11.0.1. Microsoft.Data.Sqlite 11 uses SQLitePCLRaw 3.0.5 (2.1.14 before), which bundles SQLite 3.53.4.
- Microsoft.AspNetCore.OpenApi, Microsoft.Extensions.ApiDescription.Server and Microsoft.AspNetCore.Mvc.Testing 10.0.16 to 11.0.1. Microsoft.OpenApi 2.13.0 to 3.11.0 comes with them.
- Microsoft.Extensions.AI, .Abstractions and .OpenAI 10.11.1 to 11.1.0. The `Microsoft.Extensions.*` hosting, logging and configuration packages follow at 11.0.1.
- ModelContextProtocol.AspNetCore 2.4.1 to 2.5.0 (the update that #430 proposed; this release replaces that pull request).
- Serilog.AspNetCore 10.0.0 to 11.0.1, and the Serilog packages it pulls (Serilog 4.3.0 to 4.4.2).
- Microsoft.CodeAnalysis.CSharp 5.0.0 to 5.9.0, the version Microsoft.EntityFrameworkCore.Design 11.0.1 requires exactly. 5.13.0 fails restore (NU1608, NU1107), so
  Dependabot ignores Roslyn 5.10 and later until EF Core Design allows it.
- Build and CI: `global.json`, `Directory.Build.props` and the project files target net11.0; the CI and CodeQL workflows install .NET 11.0.x; the Dockerfile uses the 11.0 Alpine SDK and
  runtime images, pinned by digest.
- Code: `SearchPhrase` appends a rune to a `StringBuilder` directly (CA1830), and five `JsonDocument` locals in three test files are disposed (CA2026), both from analyzers new in SDK 11.

### Documentation

- docs/02, docs/06, docs/09, docs/10 and CONTRIBUTING.md name .NET 11, ASP.NET Core 11, the image names and MCP SDK 2.5.0.
- [D-58](docs/decisions.md#d-58-the-runtime-moves-from-net-10-lts-to-net-11-sts) records the decision, the order of the three releases (0.9.2 on .NET 10, this release, then a
  package update on .NET 11), the support dates and the rejected alternatives. D-02 is marked as superseded.
- docs/04 states that the case-fold table is the runtime's, and names the three pairs .NET 11.0.1 adds under ICU.

### Verified against 0.9.2

Run on the branch commits `37fb374` and `c551843`, in containers on SDK 11.0.101 unless stated. The commits after them change the changelog, two documents, a code comment and a test comment.

- **Build and format.** Strict build (warnings as errors): 0 warnings, 0 errors. `dotnet format --verify-no-changes` exited 0. `dotnet list package --vulnerable --include-transitive` and
  `--deprecated` reported nothing.
- **Tests.** The full .NET suite ran twice. The first run (4,066 tests, 10 min 14 s) had one failure, the case-fold test, which was updated. The second run, after the indexer change,
  had 4,060 passed, 5 skipped and one failure, `ConfigExportQueryTests`, which pins the split query of the export; the export and import queries were restored and the 229 tests of the
  export, import, query-warning, glob, case-fold and indexer classes then passed. The suite was not run whole on the final commit; the CI run on the pull request is that run. Web UI:
  `npm ci` reported 0 vulnerabilities, `npm run typecheck` passed, and 646 tests in 27 files passed.
- **Upgrade rehearsal** on a copy of the live catalogue, with the candidate image and the 0.9.2 image as the control: both exited 0 with 0 failed checks, `integrity_check` ok,
  0 foreign-key violations, and the same migration count; the outputs differ in image ids, a job count (116,538 against 116,536 after the run), the wording of one network error (Ollama
  unreachable: "Resource temporarily unavailable" against "Name does not resolve"), log sizes (635 lines against 585, 62 ERR or exception lines against 66, 159 restart log lines
  against 147) and WRN lines (58 against 32 in the first log; 5 in both restart logs). The extra WRN lines in the candidate's first log were not classified.
- **Rollback.** On a scratch copy of the live catalogue (20 corpora, 10 keys, empty throwaway Qdrant v1.21.0, the running Ollama) the new image signed in, listed the 20 corpora,
  stored an uploaded file in a new corpus, indexed it, found it by a search by meaning, created a key and reported `/healthz/ready` 200, with 0 ERR or FTL lines. The 0.9.2 image
  then opened the same volume and Qdrant, signed in, listed 21 corpora and 11 keys, including the corpus and the key the new image created, found the same document by the same search, and reported
  `/healthz` status ok, with 0 ERR or FTL lines. `integrity_check` was ok, `foreign_key_check` was empty and 27 migrations were recorded afterwards. A refresh of an existing
  corpus and WAL checkpoints under load were not part of it.
- **MCP wire answers.** 42 requests to `/mcp` (initialize at 2025-06-18, ping, `tools/list` for each key scope and for an admin session, resources, prompts, `tools/call` for `list_corpora`, `index_status`, `search_index`, `get_context`, `list_folders`, `removal_status` and `propose_removal`, some of them with missing, wrongly typed or unknown arguments, an unknown tool, a
  hidden tool (`configure_corpus`) and an `index_refresh` without the scope, malformed bodies, an unsupported protocol version header, GET and DELETE) were sent to the 0.9.2 image (SDK 2.4.1) and to the new image (SDK 2.5.0) on copies of
  the same catalogue. The status, headers and JSON-RPC messages are identical except for the server version (0.9.2 and 0.10.0) and the trace ids in the two problem documents (GET and DELETE). No response
  carries `Mcp-Session-Id`. The negotiation of the other three protocol revisions and a `2026-07-28` call without `initialize` were not sent.
- **Case folding.** The first CI run on the branch failed `FoldPairsEveryCharacterAsTheRegularExpressionDoes` (2,366 code points with a case where the test expected 2,373). A count on `mcr.microsoft.com/dotnet/sdk:11.0` and `sdk:11.0-alpine` (runtime 11.0.1) gave 2,366 with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and 2,373 without it, on both images. The earlier local runs used the SDK image, which sets `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false` and so overrides the project's setting. The Kelvin sign and the accented Latin pairs match as before.
- **Not run.** The published image (smoke test, embedding and search through it) before the tag; the web UI walk; a search against the populated live Qdrant through the new image; the
  concurrent-write case of the export and import split queries; `scripts/bench/chunkjson` beyond its build.

---

## 0.9.2 — 2026-12-23

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed, and no file under `src/` changed. The OpenAPI documents, the hooks, the Ollama
  default (0.40.23) and the skill (`dexicon-skill-version: 12`) are unchanged, and no key's scopes or reach change.
- **The Qdrant default moves from v1.20.4 to v1.21.0** in `docker-compose.yml`, `.env.example`, the CI service container and the release verification.
  **An install with no `QDRANT_TAG` in `.env` has its Qdrant recreated on v1.21.0 by the `docker compose pull` and `docker compose up -d` of the ordinary upgrade,** and the data
  directory is then upgraded in place. The backup in step 2 of the upgrade procedure in [docs/09](docs/09-deployment.md) (`./scripts/backup.sh backup`, which stops the app and
  Qdrant while it archives the volumes) is the way back; the point-count comparison of the one-minor-version Qdrant procedure is not part of `up -d`. To choose when the server
  moves, set `QDRANT_TAG=v1.20.4` in `.env` before upgrading, and later follow that procedure. A `.env` copied from an earlier `.env.example` pins the tag that template named
  (v1.20.4 in 0.9.0 and 0.9.1) and does not move.
- **The new client was run against both servers in one smoke test.** It passed against a throwaway v1.20.4 and a throwaway v1.21.0 (below). The release 0.9.1 app (client 1.20.1)
  against a server moved to v1.21.0, and the new client against an external Qdrant older than 1.20.4, were not run.
- **The image runs .NET 10.0.16,** as 0.9.1 does.
- **Rolling back the app to 0.9.1** needs nothing undone in the catalogue: no migration changed. The 0.9.1 compose file defaults to Qdrant v1.20.4, so on an install that
  followed the default, the rollback also recreates Qdrant on v1.20.4 over the volume v1.21.0 has used. v1.20.4 started on a volume written by v1.21.0 in a throwaway test with one
  collection of 500 points and returned the same count; a collection with a built HNSW index of Dexicon's size was not tried. The backup from step 2 restores the volume
  (`./scripts/backup.sh restore`), and `QDRANT_TAG=v1.21.0` in `.env` keeps the server where it is.

### Dependencies

- Qdrant.Client 1.20.1 to 1.21.0. The upstream note reads "Support for Qdrant v1.21.x".
- AngleSharp 1.11.2 to 1.11.3, which parses HTML documents and EPUB chapters. The upstream notes list faster CSS selector parsing and faster parsing from streams and bytes, lower memory for
  elements without attributes, fixes to parsing differences between streams, strings and bytes, and fixes to `:scope` and nested `:not()` selectors.
- Web UI build and icons: vite 8.4.4 to 8.4.5, @vitejs/plugin-react 6.3.1 to 6.4.0, lucide-react 1.94.0 to 1.95.0.
- Qdrant server image v1.20.4 to v1.21.0 as the default (above). The upstream notes list, among others, a new default HNSW build algorithm (PiPNN), per-shard rescoring, and one upgrade
  note: storage from before Qdrant 0.6.0 is no longer migrated. The effect of the new index algorithm on Dexicon's collections was not measured beyond the rehearsal below.

### Documentation

- docs/02 and docs/06 name `ModelContextProtocol.AspNetCore` 2.4.1, the version the code has used since 0.8.3; they said 2.4.0. docs/02 names Qdrant.Client 1.21.0.
- docs/09 records the 1.20.4 to 1.21.0 rehearsal under the Qdrant upgrade procedure.

### Verified against 0.9.1

The tests, the extraction comparison and the image below were run on the commit that bumps the packages (`1446540`). The commit after it changes the Qdrant default in
`docker-compose.yml`, `.env.example` and two workflows, the documents above, and this file; the CI run on the pull request exercises the new default.

- **Tests.** .NET suite on SDK 10.0.405 in a container: 4,061 passed, 5 skipped (3 permission tests, which the container user bypasses, and 2 that run on Windows only), 0 failed (5 min 41 s).
  `dotnet format --verify-no-changes` printed nothing, and `dotnet list package --vulnerable --include-transitive` and `npm audit` reported no vulnerability. Web UI: `npm run typecheck`
  passed, and 646 tests in 27 files passed.
- **HTML and EPUB extraction.** 116 files through the production extractor with AngleSharp 1.11.2 and with 1.11.3: 39 EPUBs and 10 HTML pages from a document shelf, 46 generated
  cases from earlier releases, and 21 generated for parser areas. 36.0 million characters of text, the chapter units, the titles and the statuses are identical, and so are two repeat
  runs of each version. All 116 extracted. Extraction took 19.5 s and 20.9 s on 1.11.3 against 27.1 s and 37.1 s on 1.11.2 (one run each on a shared host).
- **Smoke test of the built image** (sign-in, upload, search by meaning, vector stored, no ERR or FTL line, a pull of a missing model reports an error): 0 failures against a throwaway
  Qdrant v1.20.4 and 0 failures against v1.21.0, each with the Qdrant.Client 1.21.0 image.
- **Qdrant 1.20.4 to 1.21.0 rehearsal** on a copy of the live volume (2 collections, 684,916 points, 6.1 GB; the live server was not touched): v1.21.0 was ready in 2.1 s and both collections
  were green with the same point counts, configuration and payload indexes. 18 recorded queries returned the same top-10 ids on v1.21.0 as on v1.20.4 on the same copy, and the
  approximate-search overlap was 10 of 10 for every dense, tenant-filtered and sparse query.
- **Not run.** The upgrade rehearsal of the catalogue and the web UI walk of 0.9.1: no migration or `src/` file changed, and the UI changes are build tool and icon patch versions. A search
  against a populated Qdrant through the published image before the tag, including phrase and hybrid searches with client 1.21.0 against a v1.20.x server. The HTML parser memory figures in docs/04 and docs/10 on 1.11.3. A move of the live Qdrant server to v1.21.0, and a v1.20.4 start on a v1.21.0 volume holding a built index.

## 0.9.1 — 2026-12-23

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed, and no file under `src/` changed: the release is two dependency
  updates and a design record with the two documents that link to it. The OpenAPI documents, the hooks, the Qdrant default (v1.20.4), the Ollama default (0.40.23) and the skill (`dexicon-skill-version: 12`)
  are unchanged, and no key's scopes or reach change.
- **The image runs .NET 10.0.16,** as 0.9.0 does.
- **Rolling back the app to 0.9.0** needs nothing undone in the catalogue: both images held the same 27 migrations in the rehearsal below.

### Dependencies

- AngleSharp 1.11.1 to 1.11.2 (#429), which parses HTML documents and EPUB chapters. The upstream notes list faster parsing of several markup patterns, fixes to
  exceptions when parsing certain fragments, and fixes to CSS selector and tokenizer overflows. Extraction results are identical on the files measured below.
- radix-ui 1.9.0 to 1.9.1 in the web UI bundle (#428). The upstream notes list fixes to `Collapsible`, `DismissableLayer` and `Popover`, to nested modal layers, to
  `aria-hidden` handling and to `Presence` refs. The UI imports `Checkbox`, `Dialog`, `Label`, `Select` and `Slot`, and neither `Collapsible` nor `Popover`.

### Documentation

- **D-57 in [docs/decisions.md](docs/decisions.md) (#431), linked from CONTRIBUTING and docs/07-auth.md.** A migration, or code that runs at startup, does not add a scope to a key or widen the corpora it reaches. A
  release that changes what a key can do names the affected keys under **Upgrading**, with what to grant or take away and what a rollback does to them.

### Verified against 0.9.0

On the image built for `3bb76c7`, the code of this release; the release commit changes only this file. No file under `src/` or `clients/web-ui/src` differs from v0.9.0.

- **Tests.** CI on `3bb76c7` (CI, CodeQL and Release) succeeded: 4,066 .NET tests (4,064 passed, 2 skipped) and 646 web UI tests in 27 files, with no failure. The same .NET suite on SDK 10.0.405 in a
  container: 4,061 passed, 5 skipped (3 permission tests, which the container user bypasses, and 2 that run on Windows only), 0 failed (4 min 10 s). In the CI run the format check passed, and `npm audit` and
  `dotnet list package --vulnerable --include-transitive` reported no vulnerability.
- **Upgrade rehearsal** on a copy of the catalogue taken on 2026-12-18 at the 0.9.0 deploy (26 migrations): 166 checks passed and none failed for this image (the
  authenticated smoke test, the detach probes, the checks after a restart with seeded stray files, and the evidence checks). The catalogue held 27 migrations afterwards,
  with `PRAGMA integrity_check` ok and no foreign key violations. 36 probes sent `{}` and `null` to 18 JSON-body operations, and none returned a 5xx. The 0.9.0 image on
  the same copy gave the same 166 results and the same count of probes. Each logged the same three error-level entries (the unreachable embedder, and one
  `UNIQUE constraint failed: blobs.Sha256` logged twice by Entity Framework) and, in the restart log, the same three (the embedder, and one cancelled job logged twice).
- **HTML and EPUB extraction.** 116 files through the production extractor with AngleSharp 1.11.1 and with 1.11.2: 39 EPUBs and 10 HTML pages from a document shelf, 46
  generated cases from earlier releases, and 21 generated for the parser areas the 1.11.2 notes list. 36.0 million characters of text, the chapter units, the titles and
  the statuses are identical, and so are two repeat runs of each version. All 116 extracted.
- **Web UI walk** on a throwaway instance of this image, signed in. Each of the seven views at the pane's 1024 px width and at 375 px (Search history, under Activity, at 1024 px only): no horizontal overflow, no uncaught error. In the
  New corpus dialog, focus moved inside on opening, `Escape` and a click on the overlay closed it, focus returned to the button that opened it, and the page was left
  with no `aria-hidden` siblings and no `pointer-events` lock. The Search view's corpus `Select` opened, listed its option, and `Escape` closed it with focus back on its
  trigger. The instance had no Ollama, so the four requests it answered with 503 were the model list (three) and the create-corpus POST, and no search result was drawn.
- **Not run.** A search against a populated Qdrant before the tag: the rehearsal's embedder is unreachable, so it wrote and searched no vectors. An MCP comparison with
  0.9.0 was not run, because `ModelContextProtocol.AspNetCore` did not change. The HTML figures in docs/04 and docs/10 (the nesting depth of 512 stated for
  AngleSharp 1.11.1, the 10 ms cancellation, the parse times and the working set) were not re-measured with 1.11.2.

## 0.9.0 — 2026-12-17

### ⚠️ Upgrading

- **A key without `destroy` can no longer replace a document.** Uploading or attaching a file under an existing document's name with different content takes the
  old document out of the corpus, so it now needs `destroy` as well as `ingest`. An upload that stores other files lists the refused file under
  `failed`. One that stores nothing answers 403 `Insufficient scope` when this refusal is all that went wrong. An attach answers 403. New files and identical re-uploads still need only `ingest`. Keys that held `ingest` when 0.6.7
  was installed were given `destroy` then and are not affected. Keys issued since without it are, including a bootstrap key adopted since, which holds `search` and
  `ingest`. To keep replacing documents, grant `destroy` on the Access page. Nothing in `hooks/`, `scripts/` or `skills/` uploads documents.
- **The Qdrant default is v1.20.4,** where it was v1.20.3, in `docker-compose.yml` and `.env.example`. A deployment with no `QDRANT_TAG` in `.env` pulls it at the
  next `docker compose up -d`, and Qdrant restarts once. A deployment with a `QDRANT_TAG` line keeps it until the line is edited. Archiving both volumes first is the
  way back ([docs/09](docs/09-deployment.md)).
- **The Ollama default is 0.40.23,** where it was 0.40.16, on the same terms for `OLLAMA_TAG`. Vectors are not bit-identical across the two: on one NVIDIA GPU the
  lowest cosine over 9 texts was 0.999664 for `embeddinggemma` and 0.999997 for `nomic-embed-text`, both above the model canary's 0.999. CPU-only, other GPUs and code
  files were not measured. Ollama 0.40.18 removed JetPack 5 support ([ollama/ollama#19865](https://github.com/ollama/ollama/pull/19865)), so a JetPack 5 host that does
  not set `OLLAMA_TAG` gets an image without its GPU libraries; this was read from the upstream change and not run on such a host.
- **One migration, `AddConfigRequests`,** adds a table. Nothing is read or embedded again: no chunker or extractor version changed. The `dexicon-search` skill is at `dexicon-skill-version: 12`,
  where it was 11, so update installed copies. The hooks are unchanged.
- **The in-stack Ollama container is recreated once** at the next `docker compose up -d` with the new compose file, even with `OLLAMA_TAG` set, because its environment
  gained `OLLAMA_KEEP_ALIVE`. Run it while nothing is indexing.
- **Before rolling back to 0.8.4,** take `configure-with-approval` off any key that holds it. 0.8.4 does not know the scope, and its Access page sends it back with a scope
  change and is refused. A rollback also lets `ingest` keys replace documents again.

### Added

- **A key scope whose configuration changes wait for approval, `configure-with-approval` (#423).** The key has the configure tools. A call to `configure_corpus` or
  `configure_source` is checked, recorded with a required `reason`, and applied when the administrator approves it on the Approvals screen. `configure_status` reports the
  requests, and the admin endpoints are under `/api/config-requests`. A key holds `configure` or `configure-with-approval`, not both (400 `Conflicting scopes`), and the
  bootstrap key is not given the new one. For both scopes, `configure_corpus` now takes `folder` with `create`.
- **Renaming a corpus or an API key (#415),** by the administrator: `PUT /api/corpora/{name}/name`, `PUT /api/tokens/{id}/name`, and **Rename** in the web UI. Nothing is
  embedded again. There is no alias, so anything that addresses a corpus by its old name stops finding it: agent instructions, `DEXICON_CONTEXT_CORPUS`, scripts, and a
  configuration export taken before the rename, which imports as a second corpus. Renaming is not offered over MCP.
- **`OLLAMA_KEEP_ALIVE` (#419)** sets how long the in-stack Ollama keeps the embedding model loaded after its last request. The default is `5m`, which is Ollama's own.
  A shorter time returns GPU memory to other work on the same card, and the first request after an unload waits while the model loads: 4 to 15 seconds over six
  measurements with Ollama 0.40.23 on an RTX 5070 Ti that another job was using. A scheduled refresh with nothing to embed does not load it (#421). The Claude Code
  per-prompt hook waits 10 seconds by default (`DEXICON_TIMEOUT`), which a load can exceed. If your shell exports `OLLAMA_KEEP_ALIVE` for a native Ollama, the stack now reads it.
  See [docs/09](docs/09-deployment.md#sharing-the-gpu).
- **A corpus's description can be edited on its page (#414).** The create and edit dialogs take up to 500 characters on one line, the limit `configure_corpus` applies.

### Changed

- **Replacing a document needs `destroy` (#414),** as under Upgrading. The `destroy` scope text covers replacement, and the `configure` scope and the
  `configure_corpus` and `configure_source` descriptions now say that a narrower filter, limit or history setting drops content from the index.
- **For Ollama, `/healthz` reports `reachable` when Ollama answers and lists the default model (#424).** It no longer embeds to find out. A listed model that fails to load
  shows as reachable; search reports it as degraded and indexing records the failure. The answer is cached for 15 seconds, so **Check connectivity** can be that old.
  Listing models is limited to 5 seconds, and `/api/embedding-models` answers 503 past that.
- **Key names, new or changed, are limited to 200 characters with no control characters (#415).** Names already issued are kept.

### Fixed

- **An open web UI tab no longer loads the embedding model about once an hour (#424).** The page polls `/healthz`, which embedded a probe whenever its one-hour cache had
  expired.
- **A scheduled refresh no longer loads the embedding model when there is nothing to embed (#421).** The model check embedded a sentence at the start of every chunk set in
  every pass. A refresh now checks a set before it first embeds into it; a full or rebuild pass still checks at the start. A model replaced under a set that no refresh embeds
  into is now reported by the six-hourly check, unless a full or rebuild pass runs first.
- **A failed model pull says why (#422).** A model Ollama does not have, or an Ollama out of reach, ended the response early, and the web UI showed no reason even when
  the server sent one. A pull whose stream ends before reporting success is now an error too.
- **A cancelled model pull is reported as cancelled (#418),** including while Ollama is sending nothing.
- **A cancelled Qdrant call is treated as cancelled (#425, #421).** A job cancelled during a vector store call was recorded as `Failed`, a file whose upsert was cancelled
  was counted as failed, and stopping the app while it created a collection's payload indexes logged `Payload index ... was not created` for each.
- **Model names such as `library/embeddinggemma` match the short name Ollama lists (#424),** in the health check, the missing-model check, the in-use flag and both delete
  guards.
- **A chunk set naming a provider that is no longer configured no longer makes `/healthz` fail (#424),** and deleting a model from an unknown provider answers 400, where
  it answered 500.
- **Building no longer starts the background services (#416).** Generating the OpenAPI document started the workers and scheduled jobs, which could fail the build
  with `unable to open database file`.

### Dependencies

- The runtime image upgrades busybox to Alpine's fixed packages (CVE-2026-140044, CVE-2026-38754, CVE-2026-38753), and the image that builds the UI moves to Node 26.15.0 (#418).
- OllamaSharp 5.5.2 to 5.5.3 (#418).
- In the web UI bundle: lucide-react 1.89.0 to 1.94.0, radix-ui 1.8.4 to 1.9.0, tw-animate-css 1.4.0 to 1.5.0, built with vite 8.4.4 (#417).
- Test and build tooling: jsdom 31.3.0, @types/react 19.3.4, and `semver` 7.8.6 under `@hey-api/shared`, which clears three moderate `npm audit` findings (#417).

### Verified against 0.8.4

On the source at `8561b40`, and on an image built from it with the OpenAPI version set to 0.9.

- **Tests.** `dotnet test --configuration Release`: 4,055 passed, 11 skipped, 0 failed (7 min 6 s). The web UI: 646 tests in 27 files passed, and the typecheck is clean.
- **Upgrade rehearsal** on a copy of the catalogue taken on 2026-12-15, when live ran 0.8.3: 166 checks passed and none failed. The catalogue went from 26 migrations to 27,
  with `PRAGMA integrity_check` ok and 0 foreign key violations. 36 probes sent `{}` and `null` to 18 JSON-body operations, and none returned a 5xx. It logged three
  error-level entries at restart, as 0.8.4 did on the same copy.
- **Rollback.** 0.8.4 started on the catalogue this image had migrated, signed in, reported ready and listed the same corpora. A key holding `configure-with-approval` could
  still read. A scope change that kept that scope answered 400, and one that dropped it was accepted.
- **With Qdrant v1.20.4 and Ollama 0.40.23 on CPU:** an uploaded file was found by a search by meaning and its vector read back from Qdrant. A refresh with nothing changed
  made no embedding request, counted at a proxy in front of Ollama, and a refresh with one new file made the model check and then embedded the file. A pull of a model that
  does not exist ended in an error event and wrote no error in the log.
- **Approvals and rename.** A key with `configure-with-approval` asked over MCP to create a corpus, and nothing changed until it was approved on the Approvals screen. The
  corpus was renamed from its page. An indexed corpus renamed through the API was found by search under its new name, and its old name answered 400.
- **Web UI walk:** the seven views and a corpus page at 1024 x 768 and at 375 x 812, with no uncaught error, no failed request and no horizontal overflow.
- **Replacing a document:** a key with `ingest` alone got 202 for a new file and for the identical file again, and 403 `Insufficient scope` for changed content under the
  same name. A key with `destroy` as well got 202.
- **The compose healthcheck command** exits 0 in the image.
- **Not run.** Embedding on a GPU, and the MCP wire and HTML extraction comparisons of 0.8.3.

## 0.8.4 — 2026-12-15

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed, and no file under `src/` changed: the
  release is dependency updates. The OpenAPI documents, the hooks, the Qdrant default (v1.20.3) and the skill (`dexicon-skill-version: 11`) are unchanged.
- **The image runs .NET 10.0.16,** as 0.8.3 does.
- **Rolling back the app to 0.8.3** needs nothing undone in the catalogue: both images held the same 26 migrations in the rehearsal below.

### Dependencies

- Qdrant.Client 1.20.0 to 1.20.1 (#411). The client release adds support for Qdrant Serverless; Dexicon's Qdrant settings are unchanged.
- lucide-react 1.88.0 to 1.89.0 in the web UI bundle (#408). The release changes the formatting of the camera icons, and the UI imports none of them.
- radix-ui 1.8.2 to 1.8.4 in the web UI bundle (#409). The upstream changelog lists a faster mount of `Checkbox`, `RadioGroup` and `Switch` outside forms and a
  focus fix in a trapped `FocusScope` (1.8.3), and two `Toast` fixes (1.8.4). The UI imports `Checkbox`, `Dialog`, `Label`, `Select` and `Slot`, and no `Toast`.
- vite 8.4.1 to 8.4.2, which builds the bundle (#406).
- Test tooling only: @testing-library/user-event 14.6.15 (#407), jsdom 31.1.0 (#410).

### Verified against 0.8.3

On the image built for `fd5d9e6`, the code of this release; the release commit changes only this file. No file under `src/` or `clients/web-ui/src` differs from v0.8.3.

- **Tests on a clean checkout of `fd5d9e6`.** `dotnet test --configuration Release`: 3,933 passed, 11 skipped, 0 failed (6 min 41 s). The web UI: 601 tests in 26 files passed,
  and the type check and the build succeeded. `dotnet format --verify-no-changes` reported nothing, and both committed OpenAPI documents match the build (44 and 7 paths).
  `npm audit` on the production dependencies and on all of them found 0 vulnerabilities, and `dotnet list package --vulnerable --include-transitive` listed none.
- **Upgrade rehearsal** on a copy of the catalogue taken on 2026-12-09, when live ran 0.8.2: 166 checks passed and none failed (the authenticated smoke test, the detach
  probes, the checks after a restart with seeded stray files, and the evidence checks). The catalogue held 26 migrations before and after, with `PRAGMA integrity_check` ok and 0
  foreign key violations. 32 probes sent `{}` and `null` to 16 JSON-body operations, and none returned a 5xx. The 0.8.3 image on the same copy gave the same 166 results. Both
  logged the same three error-level entries (the probes' unreachable embedder, and one `UNIQUE constraint failed: blobs.Sha256` logged twice by Entity Framework) and 92 warnings in 22 classes.
- **Web UI walk** on a throwaway instance: each of the seven views at 1024 x 768 and at 375 x 812. 0 uncaught errors, 0 requests answered 400 or more, no horizontal overflow past
  the window, and the same count of drawn icons per view as in the 0.8.3 walk (12, 9, 29, 8, 8, 9 and 10 for Search, Corpora, Documents, Activity, Approvals, Access and Settings).
  The instance had no Ollama, so no search result was drawn.
- **Not run.** A search against a populated Qdrant with the new client before the tag: the rehearsal's embedder is unreachable, so it wrote and searched no vectors. The MCP wire and HTML extraction
  comparisons of 0.8.3 were not repeated, because ModelContextProtocol.AspNetCore and AngleSharp did not change.

## 0.8.3 — 2026-12-09

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed, and no file under `src/` changed: the
  release is dependency updates, a skill update and repository configuration. The OpenAPI documents and the hooks are unchanged.
- **The image runs .NET 10.0.16,** where 0.8.2 ran 10.0.15. The base image digests moved (#400, #401), with Microsoft.EntityFrameworkCore.Sqlite and
  .Design, Microsoft.AspNetCore.OpenApi and Microsoft.Extensions.ApiDescription.Server 10.0.16 (#403). The
  [.NET 10.0.16 release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md) (2026-12-08) list 23 vulnerabilities fixed across the runtime, ASP.NET Core, the SDK and QUIC.
- **The Qdrant default is v1.20.3,** where it was v1.20.1, in `docker-compose.yml` and `.env.example` (#397). A deployment with no `QDRANT_TAG`
  in `.env` pulls it at the next `docker compose up -d`, and Qdrant restarts once. A deployment with a `QDRANT_TAG` line keeps it until the
  line is edited, and one whose `.env` was copied from the 0.8.2 `.env.example` has `v1.20.1`; [docs/09](docs/09-deployment.md) describes the upgrade, and
  archiving both volumes first is the way back. Going back to v1.20.1 after v1.20.3 has written to the volume was not tried.
- **The skill is version 11** (`dexicon-skill-version: 11`). `scripts/install-mcp.ps1` replaces an installed version 10 with it.
- **Rolling back the app to 0.8.2** needs nothing undone in the catalogue, and 0.8.2 has run against Qdrant v1.20.3 on the live stack since 2026-12-09.

### Changed

- **The `dexicon-search` skill (#395)** covers three cases it did not: tools listed by name only, as deferred, are loaded in one `ToolSearch` call
  before the first of them is used; a `configure_corpus` `description` is one line of at most 500 characters, counted as UTF-16 code units;
  and after a connection error such as `ECONNRESET` it says which calls can be repeated and how to check whether a `configure_corpus` or
  `configure_source` call saved without writing.
- **Qdrant v1.20.3 is the default (#397).** It fixes a memory regression in v1.20.1 (filtered search with broad conditions on cold on-disk
  payload indexes) and has nine items in its security section, among them a stack overflow on deeply nested REST filters, a size limit on
  unauthenticated gRPC health checks, and no payloads or vectors in its logs. In the default stack Dexicon's Qdrant publishes no port, so only the app reaches it.

### Dependencies

- AngleSharp 1.10.5 to 1.11.1 (#387, #392), which parses HTML documents and EPUB chapters.
- ModelContextProtocol.AspNetCore 2.4.0 to 2.4.1 (#393).
- lucide-react 1.76.0 to 1.88.0 in the web UI bundle (#386, #390), and vite 8.3.8 to 8.4.1 with @vitejs/plugin-react 6.3.0 to 6.3.1, which
  build it (#384, #388).
- radix-ui 1.8.1 to 1.8.2 in the web UI bundle (#402).
- Test tooling only: Microsoft.NET.Test.Sdk 18.13.0 (#404), Microsoft.AspNetCore.Mvc.Testing 10.0.16 (#403), xunit.v3.mtp-off 4.0.4 and xunit.runner.visualstudio 4.0.2 (#391), @testing-library/jest-dom 8.0.0 (#373),
  @testing-library/user-event (#389), @types/react (#383), the vitest group (#385).
- CI only: actions/create-github-app-token 3.4.0 (#371).

### Repository

- **cross-spawn is overridden to 7.1.x (#396).** `npm audit` reported three advisories on cross-spawn 7.0.6 (GHSA-ghv9-86vm-4v8m, critical;
  GHSA-m6qr-m48x-3xhh and GHSA-w3gc-668g-rf8f, high), published 2026-12-01 and 2026-12-04, and the required `Dependencies` check failed on
  every pull request from 2026-12-07. cross-spawn is a development dependency of the OpenAPI generator, which calls it at build time on
  Windows; the image ships the built bundle. The override comes out when `@hey-api/shared` depends on cross-spawn 7.1.1 or later.
- **The npm audit exception file is gone (#398).** Its one entry, GHSA-fc5q-39xc-vjpf (picomatch), was withdrawn on 2026-11-18, and the
  step is `npm audit --audit-level=high` again.
- **Dependabot skips Serilog.AspNetCore majors (#399).** 11.0.1 requires Microsoft.Extensions.* 11.0.0 for net10.0 as well. #394 is closed
  for that reason; the entry comes out with the move to net11.0.

### Verified against 0.8.2

On the image built for `872d3f0`, the code of this release; the release commit changes only this file. No file under `src/` or `clients/web-ui/src` differs from v0.8.2.

- **Upgrade rehearsal** on a copy of the live catalogue taken on 2026-12-09, when live ran 0.8.2: 166 checks passed and none failed (the authenticated smoke test, the detach
  probes, the checks after a restart with seeded stray files, and the evidence checks). The catalogue held 26 migrations before and after, with `PRAGMA integrity_check` ok and 0
  foreign key violations. 32 probes sent `{}` and `null` to 16 JSON-body operations, and none returned a 5xx. The 0.8.2 image on the same copy gave the same 166 results and
  logged the same three error-level entries: the probes' unreachable embedder, and one `UNIQUE constraint failed: blobs.Sha256` logged twice by Entity Framework. Its warning counts
  differ with timing (embedding attempts against the unreachable Ollama, and index passes over a corpus whose folder is not mounted).
- **MCP over the wire.** 42 requests to fresh instances of this image and of 0.8.2 (`tools/list` for six callers, `tools/call` valid, malformed, unknown and refused,
  resources, and framing cases such as a batch, a notification and an unsupported protocol version): the answers are identical once the server version string, the ETag and
  trace ids are normalised. A tampered copy of one answer was detected by the comparison.
- **HTML and EPUB extraction.** 153 files through the production extractor with AngleSharp 1.10.5 and with 1.11.1: 39 EPUBs, 50 HTML pages, and 64 generated cases (among them
  5,000 nested formatting elements, 20,000 unclosed `div` elements, `xlink:` attributes in SVG and MathML, and tables with foster-parented content). 36.2 million characters of
  text, the chapter units, the titles and the statuses are identical, and so are two repeat runs of each version. The file of 20,000 open `div` elements took 2.9 to 6.2 s with
  1.10.5 and 16 to 123 ms with 1.11.1 in the two runs.
- **Web UI.** On a throwaway instance of this image, signed in at 1024 and 375 px, the seven views drew their icons, had no horizontal overflow beyond the window, made no request
  answered with 400 or more, and raised no uncaught error. No UI source changed; the bundle's dependencies did.
- **Qdrant v1.20.3 on the live stack,** moved from v1.20.1 on 2026-12-09 with a backup of both volumes (the Qdrant archive restores to a scratch volume with the same bytes
  and file count): 592,848 points in the two collections before and after, and a live search working afterwards. 18 point queries (dense, dense with a tenant filter, and sparse,
  six of each) returned the same ids in the same order; dense scores were unchanged and sparse scores moved by up to 0.11 percent. Of 25 recorded live searches, 23 returned the
  same hits in the same order, with scores moved by at most 0.08 percent. The other two are queries on one corpus of PDFs (one differs in order only, the other swaps the tenth hit between two
  printings of the same book).
- **Tests.** CI's build and test job, CodeQL and the main-branch image build passed on `872d3f0`.
- **Not run:** the embedding probe and the passes over real documents. No embedding, chunker or extractor version changed, and Ollama is unchanged.

## 0.8.2 — 2026-11-23

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed. The OpenAPI documents, the skill
  (`dexicon-skill-version: 10`) and the hooks are unchanged.
- **Fewer error-level log entries.** A tool call that Dexicon refuses (an unknown corpus or source, a missing scope, an argument of the wrong
  shape) is logged at Debug in the category `Dexicon.Mcp`, and the SDK adds `"search_index" completed. IsError = true.` at Information. It
  was logged at Error with a stack trace, as `"search_index" threw an unhandled exception.` An alert on error entries no longer fires on a
  client's mistake. The caller receives the same text as before. A refused resource read is still logged at Error, as
  `ReadResource "<uri>" threw an unhandled exception.`
- **The truncated-PDF message** for a file of 4,096 bytes or fewer reads "(Not parsed: its 343 bytes do not hold both startxref and %%EOF.)",
  where it read "the last 343 of its 343 bytes". Stored messages keep the earlier text.
- **`install-mcp.ps1 -Client claude-desktop` on Windows** exits 1 without writing while the Microsoft Store build of Claude Desktop runs; with
  `-WhatIf` it warns and continues. On the Store build it writes `%LOCALAPPDATA%\Claude-Data\claude_<id>\claude_desktop_config.json`. An entry the
  0.8.1 installer wrote to `%APPDATA%\Claude\claude_desktop_config.json` is not in the file that build reads, and can be removed.
- **Rolling back to 0.8.1** needs nothing undone.

### Fixed

- **MCP refusals (#380, #381).** A call-tool filter answers a tool's `McpException` with the SDK's own error text and logs it at Debug, as the
  REST surface logs its refusals. Any other exception, apart from a cancelled call, still reaches the SDK and is logged at Error. See
  [docs/06](docs/06-mcp-surface.md).
- **The Files tab's "Searched all N files" hint (#380)**, shown when the name filter matches no file, counts every file of the corpus's
  sources. It counted the indexed files only, and said 6 for a corpus of 13 files of which 6 were indexed.
- **An Entity Framework Core warning (#380)**, "The query uses a row limiting operator ('Skip'/'Take') without an 'OrderBy' operator", is
  no longer logged on the first `get_context` after a start.
- **Claude Desktop setup (#380).**
  - [docs/12](docs/12-clients.md) and `scripts/install-mcp.ps1` no longer recommend a custom connector. Anthropic calls one from its cloud,
    so it cannot reach a Dexicon on `127.0.0.1`.
  - The installer writes the Microsoft Store build's config, in `%LOCALAPPDATA%\Claude-Data\claude_<id>\`. It follows the
    `.user-data-left.claude_<id>` marker in `%APPDATA%\Claude` when its folder exists, the newest when there are several, and otherwise
    writes `%APPDATA%\Claude`.
  - On Windows the installer stops while Claude Desktop is running. The running app wrote its config back from memory and dropped an entry
    added meanwhile. The check was measured on the Store build; the installer build's process path was not.
  - The installer writes the config to depth 100, the most `ConvertTo-Json` takes, where it wrote to depth 10. Past that depth a nested
    object is written as its type name, and the app's own preferences in that file were 8 levels deep.
  - `-WhatIf` prints only the entry it adds, without the other servers' credentials.
  - docs/12 recommends pinning `mcp-remote` to a version, such as `mcp-remote@0.16.7`; `npx -y mcp-remote` runs the newest release at each
    app start.

### Dependencies

- AngleSharp 1.10.3 to 1.10.5 (#378), which parses HTML documents and EPUB chapters.
- Microsoft.Extensions.AI, .Abstractions and .OpenAI 10.11.0 to 10.11.1 (#377).
- lucide-react 1.72.0 to 1.76.0 in the web UI (#375).
- Test tooling only: the vitest group (#372), @testing-library/user-event (#374), jsdom 31.0.1 (#376).

### Verified against 0.8.1

On the image built for `621182d`, the code of this release; the release commit changes only this file.

- **Upgrade rehearsal** on a copy of the live catalogue taken at the 0.8.1 deploy: 166 checks passed and none failed (the authenticated smoke test, the detach probes,
  the checks after a restart with seeded stray files, and the evidence checks). The catalogue held 26 migrations before and after, with `PRAGMA integrity_check` ok and 0
  foreign key violations. 32 probes sent `{}` and `null` to 16 JSON-body operations, and none returned a 5xx. The 0.8.1 image on the same copy gave the same results and
  logged the same error-level entries: the probes' unreachable embedder, one `UNIQUE constraint failed: blobs.Sha256` logged twice by Entity Framework, and two entries for
  an index job cancelled by the stop before the restart.
- **MCP refusals in a running container.** On fresh instances of this image and of 0.8.1, a `search_index` call with the corpus `nosuch` and one with the corpus `7`
  returned the same text from both. 0.8.1 logged `"search_index" threw an unhandled exception.` at Error for each; this image logged
  `"search_index" completed. IsError = true.` at Information and no error entry for either.
- **Tests.** CI's build and test job (the .NET suite, the web UI tests and the typecheck) and CodeQL passed on `621182d`. CI failed on `addab27` (#380) in a test that read
  the SDK's log lines from the console; #381 replaced it.
- **Review.** #380 had an independent review by critic agents, and their findings were fixed before merge.
- **Not run:** the embedding probe and the passes over real documents. No embedding, chunker or extractor version changed.

## 0.8.1 — 2026-11-22

### ⚠️ Upgrading

- **Nothing is read or embedded again.** No migration, chunker version or extractor version changed. The OpenAPI documents, the skill (`dexicon-skill-version: 10`) and
  the hooks are unchanged.
- **Stored messages keep the 0.8.0 wording.** A document's reason is stored when it is first extracted, and a settled workspace file keeps its status detail until the file
  changes, so documents and settled files already in the catalogue show the old text. An unsettled failure (a timeout or an I/O error) is retried, and the file gets the
  new text at its next refresh. New uploads and changed files get it too. `ExtractorVersions.Current` is unchanged,
  because raising it would read every file in every corpus again.
- **The status value `empty` is unchanged** in the API, in MCP answers and in the Files filter request (`status=empty`). Only the web UI shows it differently, as "no text".
- **Wording changes visible to scripts and log alerts:**
  - The `index_status` coverage-gap line (`NOT INDEXED: …`) reads "N files in X are in no source, although its subfolders are. Search cannot return them." It read
    "N file(s) in X are covered by no source, though its subfolders are. Searching will never return them."
  - The upload problem detail for a read that timed out starts "Reading the file took longer than the N s limit"; it started "Extraction did not finish within". The one for
    a failure on the server starts "The server could not read the file because of"; it started "Extraction failed on the server, from". Both end "No document was
    stored, so uploading the file again reads it again."; they ended "No document record was created, and sending the file again extracts it again."
  - The reason for a PDF with no text layer, in a document's `emptyReason` and a file's status detail, reads "no text layer (probably a scanned PDF), and OCR is not
    supported". It read "no text layer: this is a scanned PDF, and OCR is not supported".
  - The timeout message in the log and in a file's status detail reads "Reading 'x' was stopped after N s, the time limit for one file
    (DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS)." It read "'x' was still being read after Ns and was abandoned."
  - The XML limit messages: "nests XML elements more than 512 levels deep, which is over the limit." (was "more than 512 deep, which is too deep to read."), "holds XML
    that decompresses to more than N MiB, which is over the limit." (was "inflates to more than N MiB, which is too much to read.") and "has more than N tags, which is
    over the limit for one document or chapter." (was "contains more than N tags, which is more than can be read.").
  - The note returned when a model profile's framing changes reads "N chunk sets are re-indexing, because a change of framing changes their vectors." It read "N chunk
    set(s) are re-indexing: framing changes the vectors."
  - The promote refusal and the `index_status` coverage-gap line use the singular or the plural, where they said "file(s)".
- **Rolling back to 0.8.0** needs nothing undone.

### Changed

- **Extraction failure messages (#368).** A message gives the problem, then what to do, then the PDF, DOCX, PPTX, EPUB, HTML or transcript reader's own message with a
  label, such as `(PDF reader: …)`. The advice is given only for an `UnreadableDocumentException`, where the file's content is at fault. An I/O error, a refused permission, a
  shortage of memory or a timeout gets the problem and the reader's message, because downloading or saving a good file again does not fix those. Three examples:
  - A truncated PDF: "'a.pdf' is incomplete or damaged: the end of the PDF is missing, which usually means a download or copy was cut short. Download or copy it again.
    (Not parsed: the last 4,096 of its 1,048,576 bytes do not hold both startxref and %%EOF.)" It began "'a.pdf' has no PDF trailer (startxref and %%EOF) in its last
    4,096 bytes" and explained the cost of scanning a PDF backwards a byte at a time.
  - A binary upload: "'x.png' is a binary file, so it cannot be read as text. Text files and PDF, DOCX, PPTX, EPUB and HTML documents can be read. (It has a NUL byte in its
    first 8,192 bytes.)" It began "'x.png' is binary (a NUL byte in its first 8,192 bytes)."
  - A damaged Word document: "'a.docx' could not be read as a Word document. It may be damaged or in another format. Open it and save it again as .docx. (DOCX reader: …)"
    It read "'a.docx' is not a readable .docx:" followed by the library's message.

  The PowerPoint and EPUB messages have the same three parts. The HTML and transcript messages have the problem and the reader's message, with no advice. The
  password-protected PDF and the encrypted EPUB messages have the problem and the advice, with no reader's message. A failure outside the readers is labelled
  `(cause: …)`. The 4,096-byte trailer check,
  the reason a PDF without a trailer is not parsed, and what the extraction timeout catches are described in [docs/04](docs/04-ingestion.md).
- **The `empty` status reads "no text" (#369)** on the Documents attachment badge, the Files badge and the Files status filter. The status covers every file that produced no
  text, including a scanned PDF and a refused upload, and the label "empty" read as a file of zero bytes. The filter's empty states read "No files without text" and "No
  file without text matches that", with the corpus's own word for files where it has one.
- **Two notices (#369).** A failed branch list reads "The branches could not be listed. Type a ref instead. Reason: …"; the server's reason ran into the next sentence. The
  commit limit hint names the checkbox: "With **Keep commits once indexed** unticked, commits past the newest N leave the index on the refresh."

### Verified against 0.8.0

On the image built for `f7c3844`, the code of this release; the release commit changes only this file.

- **Upgrade rehearsal** on a copy of the live catalogue taken at the 0.8.0 deploy: 166 checks passed and none failed (the authenticated smoke test, the detach probes,
  the checks after a restart with seeded stray files, and the evidence checks). The catalogue held 26 migrations before and after, with `PRAGMA integrity_check` ok and 0
  foreign key violations. 32 probes sent `{}` and `null` to 16 JSON-body operations, and none returned a 5xx. The 0.8.0 image on the same copy gave the same results and
  logged the same three error-level entries: the probes' unreachable embedder, and one `UNIQUE constraint failed: blobs.Sha256` logged twice by Entity Framework.
- **Tests.** CI's build and test job (the .NET suite, the web UI tests and the typecheck) and CodeQL passed on `f7c3844`.
- **The new text in a running build.** A build of #369 before its merge (`763718f`), run on its own port, showed the new messages on the Documents screen for five uploaded
  fixtures, and the "no text" badge and filter on the Files tab of a restored corpus.
- **Review.** #368 and #369 each had an independent review by critic agents, and their findings were fixed before merge.
- **Not run:** the MCP request probe, the embedding probe and the passes over real documents. No tool schema, embedding, chunker or extraction result changed; only
  message text did.

## 0.8.0 — 2026-11-22

### ⚠️ Upgrading

- **The catalogue gains a `search_log` table.** The migration `20261120141807_SearchesAreRecorded` runs at the first start and adds the table and its indexes; no existing row
  changes. Rolling back to 0.7.2 leaves the table in place, and 0.7.2 does not read it.
- **Searches are recorded by default, with their text, for 30 days** ([D-52](docs/decisions.md#d-52-every-search-that-ran-is-recorded-and-an-administrator-can-read-the-record)).
  Each search that ran, including one with no hits, writes one row: the key, the interface (MCP tool, API or context hook), the corpora and the query, each cut at 500
  characters, the mode, the hit count, the top score and the time taken. A search refused for an unknown corpus or an empty scope writes none. A row is dropped, and
  counted, when the write queue (1,000 rows) is full or the catalogue refuses it twice. With the defaults the catalogue and its backups hold query text, including each prompt the per-prompt context hook sends, for 30
  days. `DEXICON_SEARCHLOG_ENABLED=false` records nothing, `DEXICON_SEARCHLOG_STOREQUERYTEXT=false` keeps the length and drops the text, and
  `DEXICON_SEARCHLOG_RETENTIONDAYS` sets the days kept (0 or fewer keeps every row). The variables are in `.env.example` and `docker-compose.yml`.
- **An upload with no document format and binary content is stored with no text.** A file other than PDF, DOCX, PPTX, EPUB and HTML whose first 8 KB hold a NUL byte, and
  that has no UTF-16 byte order mark, is stored with the reason and indexes nothing; until 0.7.2 it was decoded as text. A document stored earlier keeps its text: the test
  applies when an upload is first extracted. UTF-16 text with a byte order mark is now decoded as UTF-16 (it was read as Latin-1).
- **No chunker or extractor version changed**, so nothing is read or embedded again. The skill is unchanged (`dexicon-skill-version: 10`), and the hooks behave as
  before (one comment in `dexicon-context.py` was reworded).

### Added

- **Search history (D-52, #355).** The searches recorded above, newest first, under Activity → Search history and at `GET /api/searches` (admin only). They can be
  filtered by key and corpus (part of the name, ignoring case), by interface, and to those with no results.
- **Configuration download (D-53, #356).** Settings → Download configuration, or `GET /api/config/export` (admin only), returns the corpora, their sources, filters and chunk
  sets, the model profiles and the keys (by name, scopes and reach, without secrets) as one JSON file.
- **Configuration import (D-54, #357).** Settings → Import configuration, or `POST /api/config/import` (admin only), reads such a file. A check changes nothing and lists what
  applying would do. Applying adds the corpora and sources that are missing and updates the filters of those that are there. It deletes no corpus, source or chunk set; a
  narrower filter removes the files it excludes at the next refresh. Chunk sets other than a new corpus's default, keys and model profiles are listed as not imported.

### Changed

- **Navigation (#358).** Jobs and Search history are tabs of Activity; Models is a tab of Settings.
- **Documents (#361).** Dropped or chosen files wait in a list, with Remove and Clear, beside the corpus they go into (the last one used, or the only one), and upload
  when Upload is pressed. The list shows how each chunk set of that corpus will chunk them.
- **Plainer text in the web UI (#362, #364, #365).** About 65 strings in #362, and more in #364 and #365, were rewritten as statements of state and action. Among them: a refresh's job card counts "unchanged
  or skipped" files, a model with no measured limit reads "no limit found up to the largest size tested", and the text viewer names the format it read.
- **Uploads (#365).** The upload result says when two names had the same content and which name the corpus keeps; a document's row shows the corpus's name for it when it
  differs. Attach to another corpus no longer preselects the first of several corpora, and Detach names the corpora that keep the document. An encrypted PDF says it is
  encrypted.

### Fixed

- **Loading states (#360).** Search, Corpora, Documents, Jobs and Access show "Loading…" until their data arrives, where they showed "no corpora" or an empty list.
- **No Entity Framework warning at the first refresh after a start (#353).** The query that loads a corpus with its sources and chunk sets runs as split queries.

### Verified against 0.7.2

On the code of this release (`cec9a33`; the release commit changes only this file and the release state in docs/11 and docs/decisions.md) unless a line says otherwise.

- **Upgrade rehearsal** on a copy of the live catalogue of 2026-11-15 (taken at the 0.7.2 deploy), with the image built for `cec9a33`: the start added one migration
  (`20261120141807_SearchesAreRecorded`, 25 to 26), integrity `ok` and 0 foreign-key violations after; 166 checks passed and none failed (the API smoke, the detach smoke,
  the blob-root evidence across a restart). An empty-body and null-body sweep of every JSON operation answered no `5xx`. The same run on the 0.7.2 image gave the same three
  error classes in the app log; the warnings matched apart from Entity Framework's split-query warning, which 0.8.0 no longer logs.
- **Dogfooding.** The live instance ran builds of `main` from `9ff3b95` to `cec9a33` from 2026-11-21, with the migration applied, real MCP and context-hook traffic recorded
  in the search log, and each screen walked signed in. An import was checked and applied, and a batch of 13 synthetic files covering every format and the unreadable cases
  was uploaded, attached, searched and detached; what that found is #360, #361, #364 and #365.
- **Tests.** CI's build and test job (the .NET suite, the web UI tests and the typecheck) passed on `cec9a33`. Locally, on a commit of #365 before its UTF-16 and
  re-read change, the .NET suite passed 3,907 tests and skipped 11 and the web UI passed 597 tests.
- **Rollback.** The 0.7.2 image, started on the catalogue the rehearsal had upgraded, answered `/healthz/ready` with `ready`; the catalogue still held 26 migrations and
  the `search_log` table, and its integrity check was `ok`.
- **Not run:** the MCP request probe (the tools' schemas are unchanged; each search now records its interface) and the embedding probe (no embedding or chunking code
  changed).

## 0.7.2 — 2026-11-15

### ⚠️ Upgrading

- **`pathPrefix` selects the files under a path, so existing values narrow.** It takes a folder or a file, matched at whole path segments and ignoring case, relative to
  the source root. Until 0.7.1 it matched the words of the value anywhere in the path, so `src/Auth` also found `lib/src/Auth/b.cs` and `src/Auth.Tests/t.cs`; it now finds
  `src/Auth/a.cs` and `src/Auth/deep/b.cs` only. A bare name such as `Auth` or `README.md` matches only at the source root, and a value that is only an extension (`cs`) no
  longer selects files by extension. A backslash counts as a slash, and a value that names no segment (`/`, `./`) adds no condition. The `pathPrefix` description in the MCP
  `tools/list` answer changed with it. A client that sent a bare name or a deeper fragment has to send the path from the source root.
- **The first start writes one payload field on every chunk point.** Each chunk now carries `path_prefixes` (the folders above its file, and the file, lower-cased), with a
  keyword index next to the one on `file_path`. `PathPrefixBackfillService` sets the field in place on chunks stored earlier, at host start, in pages of 1,000 points; it reads no
  vector and embeds nothing again. On a copy of the live index (266,563 chunk points in two collections, restored from the 2026-11-14 backup into Qdrant v1.20.1, the app on an
  empty catalogue) the first run set 2,952 points before a container restart interrupted it, and the second run set the other 263,611 in 11.8 minutes while probe stacks of this
  release's test battery shared the host. All 266,563 points were then read back and each carried the prefixes of its own file (0 differences), and a third start set nothing.
  Unfiltered vector searches against the same Qdrant kept a median of 15.8 ms while the backfill ran (12.2 ms after it). Until a chunk has the field, `pathPrefix` also matches it by the old word match on `file_path`, so a search during the migration returns
  every file under the path plus the word match's extra hits among the chunks not yet converted. If Qdrant cannot be reached at start, the service tries again every minute,
  ten times, and logs one warning at the end; a later start finishes the job.
- **Nothing is read again.** No migration, chunker version or extractor version changed. In a rehearsal of the upgrade from 0.7.1 over a workspace of 86 files (real Claude Code transcripts, 40 real documents, edge files, a Markdown folder,
  a history source holding a stash, and 24 copies of one PDF), a refresh of each of the 6 corpora read 0 files and wrote 0 chunks, every catalogue row kept its
  status, chunks and extracted characters, the catalogue still equalled Qdrant (6,561 points before and after), and `/healthz` reported 0 changed models and 0 changed
  framings. Run on a copy of the 2026-11-15 live catalogue, the candidate added no migration (25 before and after).
- **Rolling back to 0.7.1** leaves the new field and index in place. 0.7.1 does not read them, the chunks it writes have no `path_prefixes`, and the next start of 0.7.2
  or later sets it.
- **The skill changes (`dexicon-skill-version: 10`).** Running `scripts/install-mcp.ps1` again upgrades installed copies; the hooks are unchanged.

### Fixed

- **`pathPrefix` is a path prefix (#348).** Qdrant evaluated the argument as a text condition on `file_path`, which matches the words of the value as whole words in any
  order anywhere in the path, while the tool description said "under this path" (#347 described the real behaviour in the documents and the description first). The argument is
  now compared with `path_prefixes` by equality, so `src/Auth` finds `src/Auth/a.cs` and does not find `lib/src/Auth/b.cs`, `src/Auth.Tests/t.cs` or `src/Authorization/c.cs`,
  and `src/Au` finds nothing. On the 266,563-point copy, after the backfill, a `pathPrefix` search took a median of 6.4 ms (95th percentile 11.1 ms) against 829 ms (916 ms)
  for the 0.7.1 word match on the same 12 sampled folders, 24 queries each, with a test battery running on the host; an unfiltered search took 12.2 ms. During the backfill the new filter
  cost what the old one did (median 407 ms against 462 ms), because a chunk without the field is matched by the word match. A stored path and an argument are read by the same
  rules (a backslash is a slash, segments are trimmed, `.` and empty segments are dropped), so a document uploaded as `docs\guide.pdf` is found by `docs`.
- **A saved model profile applies to the next search (#346).** The query-embedding cache (five minutes) was keyed by the model target and the query text alone. A profile
  saved with a different query template kept answering with the embedding made under the old template until the entry expired. The key now includes the template.

### Verified against 0.7.1

On the code of this release (`2e5ee8d`; the release commit changes only this file) unless a line says otherwise. 654 expectations over fourteen probe phases passed and none
failed: the thirteen phases of the 0.7.1 release (628) and one for `pathPrefix` (26).

- CI on `2e5ee8d`: 3,748 tests, 3,746 passed, 2 skipped, 0 build warnings.
- `pathPrefix`, end to end on real images and a real Qdrant: a workspace of seven files whose paths tell a word match from a prefix match was indexed by the 0.7.1 image,
  and this build then replaced it on the same data. Its backfill set `path_prefixes` on all 7 points and logged the count; 12 values (`src/Auth`, `src`, `SRC/auth/`, `src/Au`,
  `src/Auth/a.txt`, `lib`, `Auth`, `Readme.txt`, `src\Auth`, `src/Authorization`, `/` and none) returned the files under the path and no others; a file added afterwards
  was stored with its folders; and a file whose chunks had the field removed through Qdrant's API was still found by the word match until a restart set it again.
- The backfill at the size of the live index (see Upgrading): 266,563 chunk points read back, 0 with prefixes different from their file's, and `pathPrefix` searches on the
  copy took a median of 6.4 ms against 829 ms for the 0.7.1 word match.
- An upgrade rehearsal on a copy of the 2026-11-15 live catalogue: 25 migrations and none added, `PRAGMA integrity_check` ok, 0 foreign key violations; the authenticated smoke test
  and the detach probes reported 0 failures, 30 probes of 15 JSON-body operations returned no 5xx, and the checks after a restart with seeded stray files reported 0 failures.
- The same three text files embedded with `embeddinggemma` by 0.7.1 and by this build into separate stores gave byte-identical vectors (3 chunks, 2,405 components, largest
  difference 0.0), and nine searches in the three modes returned the same hits with the same scores.
- 42 MCP requests went to both builds on the same catalogue: 38 answers were identical, and the 4 `tools/list` answers differed in one field each, the `pathPrefix`
  description; no other field of any answer differed.
- The probe stacks of this battery logged the same 22 warning and error classes as those of the 0.7.1 battery (83 lines against 84).
- Not run for this release, because nothing they cover changed: the passes over 40 real documents (no extractor or chunker file changed) and the web UI walk (nothing under
  `clients` changed since 0.7.1).

### Known issues

- A PDF first extracted by 0.7.0 or earlier keeps the cached text it was given, which may differ from what 0.7.1 and later would extract. A later extractor version bump
  re-extracts and re-embeds every PDF.

### Changed

- The `dexicon-search` skill, `docs/03`, `docs/05`, `docs/06` and `docs/13` describe `pathPrefix` as a path prefix and the `path_prefixes` payload field and its index.

## 0.7.1 — 2026-11-15

### ⚠️ Upgrading

- **The default Qdrant and Ollama images moved.** `docker-compose.yml` and `.env.example` default `QDRANT_TAG` to `v1.20.1` (it was `v1.20.0`) and
  `OLLAMA_TAG` to `0.40.16` (it was `0.40.12`). A `.env` that sets either variable keeps the image it names, and an `.env` copied from the previous
  `.env.example` still names the old tags. An install that sets neither is moved the next time `docker compose up` recreates the container.
  Both were applied to the live stack on 2026-11-14, before this release. Qdrant v1.20.1: both data volumes were archived and the Qdrant archive restored into a
  scratch volume of the same size (3,852,602,228 bytes in 1,191 files); both collections kept their points (266,563 in all); 17 of 18 probe queries and 23 of 25
  live answers were identical, and the others differed only in the order or choice among hits of equal score (largest score difference 0); the log of v1.20.1
  held 0 warnings and 0 errors. Ollama 0.40.16: 25 live queries returned the same hits, 24 in the same order (largest score difference 0), and the log held 0 errors.
- **Nothing is read again and there is no migration.** No migration, chunker version or extractor version changed. In a rehearsal of the upgrade from 0.7.0 over a
  workspace of 86 files (real Claude Code transcripts, 40 real documents, edge files, a Markdown folder, a history source holding a stash, and 24 copies of one PDF),
  a refresh of each of the 6 corpora read 0 files and wrote 0 chunks, every catalogue row kept its status, chunks and extracted characters, and the catalogue still
  equalled Qdrant (6,240 points before and after).
- **A PDF keeps the text it was first given.** Extracted text is cached by file hash and extractor version, and the extractor version stays 6, so a PDF indexed
  before this release keeps its cached text and its chunks. A PDF extracted for the first time by 0.7.1 gets the text of the new, fixed grouping order (see Fixed),
  which is not the text 0.7.0 most often produced: one 13-page PDF of 76,088 characters made 123 chunks in 0.7.0 and makes 136 in 0.7.1, and 40 real documents
  indexed from empty made 2,897 chunks in 0.7.1 against 2,888 to 2,898 in 0.7.0. Two catalogues indexed before and after this release can therefore differ in chunk
  counts for the same PDFs.

### Fixed

- **PDF text is extracted in the same order every time (#339).** PdfPig groups a page's letters into words once per text orientation (horizontal and the three
  rotations) on a parallel loop, and appended each orientation's words to one list as the iterations finished. A page with both horizontal and rotated text (a margin
  label, an axis title) came back with its blocks in a different order from one extraction to the next, with the same characters. The word extractor now runs with one
  degree of parallelism. In 0.7.0, 24 copies of one PDF extracted together gave 3 distinct chunk lists; in 0.7.1, 24 gave 1. Serial grouping costs about 15% more
  time on a generated 300-page PDF.
- **The Documents list updates while an attachment is pending (#341).** The row read "pending" until the page was left and entered again. The list is now read
  again every 3 seconds while any attachment is pending, and not at all otherwise; a read that fails is tried again on the next tick.
- **A source at the workspace root is named in its job messages (#341).** A source whose path is empty showed as `''` in "Workspace path ... is not available",
  "Source ... was not indexed because", and "Source ... is not a git repository"; they now read "(workspace root)".
- **A payload index that cannot be created is a warning, and is tried again (#343).** The failure was logged at Debug and the collection was recorded as set up, so no
  index was tried again until a restart. It is now a warning naming the field, and the next use of the collection after one minute tries every index again. Searches that filter on the field return the same results without the index, more slowly.

### Verified against 0.7.0

On the code of this release (`277aca2`; the commits after it change documentation and the skill, and the release commit changes only this file) unless a line says otherwise. 628 expectations over thirteen probe phases passed and none
failed: the twelve phases of the 0.7.0 release (606) and one for this upgrade (22).

- CI on `277aca2`: 3,685 tests, 3,683 passed, 2 skipped, 0 build warnings.
- 10 full passes over 40 real documents from an empty catalogue for each build, 5 idle and 5 with the host's CPU and embedding service loaded. 0.7.0 made 2,888 chunks in 8
  passes, 2,893 in one and 2,898 in one, and the chunks of 5 documents (all PDFs) differed between passes. 0.7.1 made 2,897 in all 10, and no document differed. The chunks
  of 8 of the 40 documents (all PDFs) differ from the ones 0.7.0 most often made, in 3 of them by count (+13, -5 and +1; the extracted characters are equal); the other 32 are
  identical, down to the SHA-1 of every chunk's content.
- An upgrade rehearsal on a copy of the 2026-11-10 live catalogue: 23 to 25 migrations, `PRAGMA integrity_check` ok, 0 foreign key violations; the authenticated smoke test and
  the detach probes reported 0 failures, 30 probes of 15 JSON-body operations returned no 5xx, and a restart with seeded stray files removed the unheld document and the strays and
  kept the three held ones.
- The same three text files embedded with `embeddinggemma` by 0.7.0 and by this build into separate stores gave byte-identical vectors (3 chunks, 2,405 components, largest
  difference 0.0), and nine searches in the three modes returned the same hits with the same scores.
- 42 MCP requests went to both builds on the same catalogue and all 42 answers were identical (0 differing fields); no tool changed.
- The web UI, signed in, on a throwaway instance with a history source holding a stash, a Markdown corpus, a corpus whose folder is gone and a pending approval: all eight views at
  1440 and 375 px answered no request with 400 or more, overflowed no page, raised no error and drew their icons, since lucide-react and the build tools moved. A text file attached on
  the Documents screen read "pending" at 0.2 s and "indexed" with 5 chunks at 3.3 s without leaving the screen, and the list was not read again afterwards.
- The logs of the 20 full passes held the same warnings for both builds (the first-start migration notes and one query-compilation note), and no probe stack of this release logged a
  warning or error class that the 0.7.0 probe stacks did not, including no payload index warning, on Qdrant v1.20.1 and on v1.20.0.
- AngleSharp 1.10.0 and 1.10.3 extracted the same text from 153 files (39 EPUB, 52 HTML, 46 generated edge cases and 16 saved pages): 0 different, 0 not extracted.

### Known issues

- A PDF first extracted by 0.7.0 or earlier keeps the cached text it was given, which may differ from what 0.7.1 would extract. A later extractor version bump
  re-extracts and re-embeds every PDF.
- `pathPrefix` is a word match on the path, not a prefix: Qdrant matches each word of the value (split at characters that are not letters or digits) as a whole word
  anywhere in the path, in any order and ignoring case, so `src/Auth` also finds `lib/src/Auth/b.cs` and `src/Auth.Tests/t.cs` and does not find `src/Authorization/c.cs`.
  The documents and the skill now say so; the tool's description still reads "Restrict to files under this path".

### Changed

- The skill changes (`dexicon-skill-version: 9`). One sentence says that a history source with its `stashes` setting on also holds a document per stash and per
  distinct untracked file a stash holds; another says that `pathPrefix` matches by whole words, not by prefix. An installed copy of the skill at version 8 does not
  have them; running `scripts/install-mcp.ps1` again upgrades installed copies. The hooks are unchanged.
- The documentation was read against the code and corrected where they differed: the README, `SECURITY.md`, the 16 documents under `docs/` and the hooks README. Statements the
  code contradicts are corrected (which files a chunker or extractor version change reprocesses, the admin sign-in throttle, the paths served without a key, the status of D-45 to D-51), and
  the 0.7.0 features (git history and stashes, transcripts, the search notes, the health notices) are covered where a reader would look for them.
- The .NET 10.0.15 patch packages: EF Core Design and Sqlite, AspNetCore.OpenApi, AspNetCore.Mvc.Testing and Extensions.ApiDescription.Server (#340); AngleSharp
  1.10.0 to 1.10.3; Microsoft.NET.Test.Sdk 18.11.0 to 18.12.0 (tests only); the base image digests of `dotnet/sdk` and `dotnet/aspnet`.
- The web UI is rebuilt with lucide-react 1.69.0 to 1.72.0 (its icons are in the bundle the image ships), vite 8.3.6 to 8.3.8, `@vitejs/plugin-react` 6.2.1 to 6.3.0
  and `@tailwindcss/vite` 4.3.4 to 4.3.5 (`tailwindcss` moved with it in the lockfile; `package.json` keeps `^4.1.13`); `@testing-library/user-event` 14.6.8 to 14.6.9
  is for tests only.
- The CI and release workflows start Qdrant `v1.20.1`.
- Dependabot ignores major versions of the packages and images that move with the target framework (`Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore*`,
  `Microsoft.AspNetCore.*`, `dotnet/sdk`, `dotnet/aspnet`) and minor and major versions of `Microsoft.CodeAnalysis.CSharp`; configuration only (#325, #340).

## 0.7.0 — 2026-11-14

### ⚠️ Upgrading

- **Two migrations.** `ChunkSetsRecordAModelCanary` adds three nullable columns to `chunk_sets` and
  `ChunkSetsRecordTheirFraming` adds one. Both were applied to a copy of the 2026-11-10 live catalogue:
  23 to 25 migrations, `PRAGMA integrity_check` ok, 0 foreign key violations, and the four columns present;
  the same on the release code. The authenticated smoke test and the detach probes reported 0 failures,
  30 probes of 15 JSON-body operations returned no 5xx, and a restart with seeded stray files removed the
  unheld document and the strays and kept the three held ones. Existing sets hold no record until their
  first check, one minute after start (12 of 12 sets recorded a canary and a framing on the copy), so a
  model or framing change made before the upgrade is not reported (that includes the `embeddinggemma-2` entry under Added). The migrations index nothing again;
  the next two items say what the first pass after the upgrade does read again.
- **Every history corpus is read and embedded again once.** The key of a commit carries
  `GitCommit.DocumentVersion`, now 2 (a stash, new in this version, carries `GitStash.DocumentVersion`, also 2), so the first pass after the upgrade
  reads and chunks each commit again and embeds its chunks. `CodeChunker.Version` and `MarkdownVersion` are
  unchanged: no other document is chunked again (a Markdown file in the same rehearsal wrote 0 chunks). A
  commit's chunks are deleted before the new ones are embedded, so a commit is missing from search while it
  is redone, and until the pass ends a search with `section` set returns only the commits already redone.
  Measured on a clone of this repository (401 commits, this host's embedding model on a GPU shared with
  training jobs): 401 of 401 commits read again and 1,437 chunks became 1,673 (+16.4%) in 53.7 s with the
  diff off; with the diff on and `maxCommits` 100, 1,301 became 1,385 (+6.5%) in 37.3 s. A second refresh
  then skipped every commit.
- **A Claude Code transcript of 256 KB or less that was indexed as text is read again once, and a larger
  one is indexed.** There is no migration and `ExtractorVersions.Current` stays 6. The settled key of a file
  names an extractor only when the walk chose a content-gated one, so the key of every other file is
  unchanged and no other file is read again. Each pass opens every `.jsonl` file of a source for its first
  64 KB. A source with many large transcripts costs more on its first pass: docs/09 ("Indexing Claude Code transcripts") sizes 1,066 transcripts
  at about 76,000 chunks and 1.9 hours of embedding. In a rehearsal (the release code replacing the previous main on the same catalogue and Qdrant; real
  transcripts from one machine, three under the cap and three over it, plus a synthetic transcript, a
  transcript with no message to keep and a JSONL log) the first pass read 8 of 9 files again (its job counted 7 done and 2 skipped) and wrote 130
  chunks in 20 s. The three small transcripts went from 259, 37 and 261 chunks to 6, 1 and 3, the three
  over the cap (skipped before) became 66, 11 and 42 chunks, the synthetic transcript went from 2 chunks to 1,
  the transcript with no message became an empty document ("no extractable text content", which the job counts
  as skipped), and the log was unchanged. 40 other documents and 11 edge files
  (empty, oversize, `.md`, `.json`, `.cs`, `.csv`, other JSONL) were not read again and kept their status,
  chunks, extracted characters and status text. A JSONL log that becomes a transcript by an append is read
  again, only it, and then holds the conversation (its log lines are no longer searchable).
- **Rolling back to 0.6.14 is safe.** 0.6.14 started on the migrated catalogue, answered `/healthz` with the
  same 11 corpora, left the new columns alone, and 0.7.0 read the records back afterwards (`changedModels`
  and `changedFramings` both empty). A history source with `includeStashes` on loses its stash documents on the first pass under 0.6.14, which does not know the setting (in a rehearsal on a small synthetic
  repository, 2 stash documents and their 3 points went; the next 0.7.0 pass read all 5 documents again, wrote 9 chunks and restored them, with the stored setting unchanged).
  The history corpora are chunked again without sections on the way back
  (in the rehearsal, 0.6.14 read the 8 documents of an 8-commit history source again, wrote 8 chunks in 9.6 s, and none carried a section). A corpus of
  Claude Code transcripts read 5 of 9 files again on the way back and wrote 560 chunks in 56 s. Upgrading again repeats the figures above.
- **A path other than `/` and `/index.html` is a 404.** The host answered every GET that no endpoint
  claimed with the web UI page and a 200, for a signed-in caller: `/api/nope`, `/healthz/nope`,
  `/assets/nope` and `/corpora/e2e` all returned `index.html`. The UI keeps its screen in the URL
  fragment (`/#/models`) and never requests a path, so bookmarks of that form are unaffected; a
  bookmark of the form `/corpora/e2e` now gets a 404.
- **`/mcp` takes POST only.** `GET`, `HEAD`, `PUT` and `DELETE` answer 405 with `Allow: POST`.
  `GET /mcp` returned 200 and the UI page, and `DELETE /mcp` returned 405 with `Allow: GET, HEAD, POST`.
  A client that probes `/mcp` with GET to check that the server is up now needs `/healthz` or a POST.
- **A POST to an unknown `/api` path is a 404.** It was a 405 that named GET and HEAD.
- **A search with neither a query nor a phrase answers `Query or phrase is required`** (it was
  `Query is required`), and the `query` of a context result is the query that ran, which is the phrase when
  none was given.

### Added

- **A built-in framing for `embeddinggemma-2` (D-45).** The model gets the strings the first
  generation uses (`title: none | text: {text}` and `task: search result | query: {text}`), which
  are the `Document` and `SearchQuery` prompts in the model card's `config_sentence_transformers.json`. `embeddinggemma`
  stays the default. On 107 queries from this repository (55 docs, 52 code), dense only, the same
  chunks for every arm, file-level MRR over the top ten chunks was 0.723 and 0.674 for `embeddinggemma`
  and 0.666 and 0.660 for `embeddinggemma-2` Q8_0. Every interval on the difference includes zero.
  Chunk size and the second generation's longer context were measured separately, at 1,200 to 16,000
  characters: at equal chunk size the second generation is not shown to be better, and its one gain, on docs at
  16,000 characters, is +0.056 [-0.048, +0.156] over the first generation's best size, with 16 times the text in
  the top three chunks; code does not gain. The Models screen's Test limits suggests 1,805 tokens as the chunk size
  for `embeddinggemma` and 7,335 for `embeddinggemma-2:q8_0` (31,232 characters), which is outside what was
  measured ([benchmarks](docs/benchmarks.md#chunk-size-and-the-second-generations-context-2026-11-11)).
  A chunk set already built on `embeddinggemma-2` holds raw document vectors, and its queries are framed from this version. The upgrade queues no
  pass and `changedFramings` does not list the set (it has no framing record yet, and the record is made from the template the profile gives after
  the upgrade), so a Full reindex of its corpus, or a refresh, which re-embeds because the template is part of the chunking fingerprint, brings it
  level. A Hugging Face path (`hf.co/...`) or an `ollama cp` alias gets no built-in framing.
- **Model check (D-46).** A chunk set stores the vector its model returns for one fixed sentence.
  A check embeds the sentence again before a pass writes to the set and every six hours, and a set whose
  answer has a cosine similarity below 0.999 to the stored one is listed in `GET /healthz` as
  `changedModels`, with a notice in the health panel that names **Full reindex** on the corpus. A name does
  not identify weights: a tag that moved under `ollama pull`, or a hosted model updated under a stable id,
  changes what the name answers, and vectors from two models do not share a space. The check is
  advisory: it never fails or stops a pass, and a provider that does not answer leaves the earlier state.
- **Framing record (D-47).** A chunk set records the document template it was embedded with.
  `GET /healthz` lists the sets whose record differs from the template the model's profile gives now as
  `changedFramings`, with both templates, and the health panel shows a notice. A built-in entry added by an
  upgrade changes the queries of every set on the model and queues no pass, so such a set otherwise
  answers framed queries against raw vectors until it is reindexed. This holds for a set that already has a record; a set with none (every set at the first
  upgrade) is recorded with the template the profile gives after the upgrade. Only a full pass or a rebuild clears
  the report. The record is made without a provider answering, and like the model check it is advisory.
- **Stash indexing (D-48).** A git-history source has a setting, `includeStashes` (default off), that adds one
  document per stash (`stashes/<date>-<sha12>`) and one per distinct version of an untracked file a stash holds
  (`stashes/untracked/<blob12>/<path>`, named for the oldest stash that holds it). A history source follows one ref
  and a stash is on no ref, so the files `git stash -u` records as untracked were in no search. Untracked files are
  left out when the source's exclude globs or git's ignore rules cover them. The ignore rules are read from disk
  when the pass runs, so a file that `git stash --all` recorded and a rule since removed would have ignored is
  indexed. Limits: 500 paths per stash, 10,000 file documents per source, 64 MiB for one listing call. The setting
  is off for every existing source, so no existing corpus changes ([04](docs/04-ingestion.md), D-48).
- **History documents are cut in sections, and a search can filter on them (D-49).** A commit's document is cut into `message`
  (the header lines and the message), `stat` and `diff` (the patch); a stash adds a second `stat` for its untracked files. The chunker starts a
  chunk at the first line of each section and carries no overlap across it, so a chunk is wholly one section, and the chunk's section is stored
  in the `section` field that Markdown headings already use. `POST /api/search`, `POST /api/context` and the `search_index` tool take an optional
  `section` that matches the stored value exactly; the search screen shows a "Commit section" select while a corpus in scope has a history source.
  A blank value is no filter (as for `language` and `symbol`), a value no chunk carries matches nothing (`diff` on a source with the diff off, a
  different case), and for a Markdown file the section is its heading, so the filter also matches a heading of that text. `section` has a keyword
  index, created by the first pass after the upgrade. On 470 queries quoting commit text in three history corpora, a search for a commit by
  its message with `section` set to `message` found it in 286 of 287 queries (277 unfiltered) and ranked it higher for 55 and lower for 4; a diff
  query changed little. The three history corpora hold 3% to 14% more chunks (16.4% on the clone measured under Upgrading).
- **A search can ask for a phrase (D-50).** `POST /api/search`, `POST /api/context` and the `search_index` tool take an optional `phrase`: words every hit must contain,
  in that order, ignoring case and punctuation. The index holds no word positions, so Qdrant checks the stored text of the chunks the query reaches (a `match.phrase`
  condition on `content`). No index is added, nothing is chunked or embedded again and there is no migration; the cost is paid by the searches that use a phrase. Measured on a live
  Qdrant 1.20.0 (median of one query, `hybrid`): 90 ms without a phrase and 770 ms with one in a 28,535-chunk corpus, 158 and 2,525 ms in a 191,703-chunk one, 4.7 s for a very common phrase over every corpus;
  `keyword` mode is 2.5 to 6.3 times cheaper. Matching is by word: `chunk set id` finds `chunk_set_id`, and `refresh` does not find `RefreshAsync`. A blank `query` with a phrase searches
  for the phrase, and the returned window is centred on it. A phrase with no letter or digit, or over 500 characters, answers 400 `Invalid phrase` (a tool error over MCP). Over MCP
  `query` stays required, so a phrase-only search sends an empty string. It needs Qdrant 1.15.0 or later (the bundled image is 1.20.0), and nothing limits how many phrase searches run at
  once. With `section` the two conditions both apply.
- **A Claude Code transcript is indexed as its conversation (D-51).** A `.jsonl` file whose first records have the shape of a Claude Code session transcript is read by an extractor on any
  workspace source: the document is the user's and the assistant's messages under a line naming the time and the speaker, and one line for each tool call. Tool results, thinking, compaction
  summaries, injected context and bookkeeping records are left out, and a transcript is held to the 512 MB document cap, not the 256 KB text cap. Any other `.jsonl` file is text, as before.
  There is no new source kind and no setting. On 14 transcripts and 39 questions with a known answer the conversation ranked the answer higher than the raw file did (+0.24 in reciprocal rank at
  256 tokens, +0.21 at 512), from 175 chunks against 13,519. 355 of 1,067 transcripts held a secret-shaped string and 29 of the extracted documents did, which
  [docs/10](docs/10-security-secrets.md) says. An uploaded `.jsonl` is still stored as text, and an open session is read again and embedded whole whenever it gains conversation.

### Fixed

- **A search says when a corpus could not read its source (#319).** A corpus whose last pass could not read its
  source (a mount that is away, a folder that is not a repository, an ignore file past its limit) kept answering from
  the index it had, and search printed nothing about it, so results a month old read as current. A set in the
  Unavailable state now adds a note naming it with the time of its last completed pass, or "never"; a set in the
  Degraded state says files that failed to embed are missing. The note is the one that already carries "still
  indexing", so the REST response, the MCP text and the search screen show it.
- The approval card for removing a history source counted "commits"; with `includeStashes` the source also holds stashes
  and their untracked files, so it now counts "documents" (#320).
- The browser kept a copy of `index.html` after a deploy and ran the previous release's bundle
  (measured on the last real deploy, 0.6.13 to 0.6.14: the navigation was answered from the
  cache, transfer size 0). `index.html` and every file that is not a hashed bundle file now carry
  `Cache-Control: no-cache` and the ETag revalidates them (304 while unchanged); a bundle file under
  `/assets` whose name carries an eight-character hash carries `public, max-age=31536000, immutable`.
  A browser that loaded 0.6.14 or earlier may keep its copy of `index.html` until its heuristic freshness
  runs out.
- The dependency health panel was 84 px off the left edge of the screen at a 375 px viewport (since 0.6.12). Below
  640 px it is now placed against the header and is 343 px wide at 375; from 640 px up it is unchanged.
- Saving a model's framing templates unchanged (`PUT /api/embedding-models/profile`) queued a full rebuild of
  every chunk set on the model each time. A save that changes neither template now queues nothing and answers
  with a note saying so. A change to either template, and a new row, still queue a rebuild. The Framing dialog
  on the Models screen shows that note ("Saved. The templates are unchanged: no chunk set was re-indexed.") until
  Done, where it used to close without a message, and its confirmation reads "1 chunk set is re-indexing" for a
  single set.

### Verified against 0.6.14

On the code of this release (`4937bce`; the release commit changes only this file and the two OpenAPI documents) unless a line says otherwise. 606 expectations over twelve probe phases passed and none failed (the count includes the checks made on the control build before the candidate replaces it).

- CI on `4937bce`: 3,673 tests, 3,671 passed, 2 skipped, 0 build warnings.
- Three text files embedded with `embeddinggemma` by 0.6.14 and by this build into separate stores gave byte-identical vectors (largest difference 0.0), and nine
  searches in the three modes returned the same hits with the same scores.
- 42 MCP requests went to both builds on the same catalogue and 37 answers were identical. The five that differ are four `tools/list` answers (`search_index` gains
  `section` and `phrase` and a new description of `query`; the corpus configuration tool gains `history.stashes` and longer descriptions of `history` and `since`) and
  `GET /mcp`, now 405 `application/problem+json` with `Allow: POST` (it was 200 `text/html`).
- Seven searches without a phrase returned the same hits with the same scores as the previous build on the same data. A phrase in `hybrid`, `semantic` and `keyword`
  mode over REST search, REST context and MCP returned only chunks holding the words in order; 119 probes of matching, refusals and `section` with `phrase` passed on this build.
- Every history chunk has one section and none holds the text of another; the keyword index on `section` appears during the first pass and is absent before it; the
  catalogue and Qdrant agree after each step, including a return to 0.6.14 and back. 87 probes of `section` values a client should not send (wrong JSON types, 100,000
  characters, NUL, a lone surrogate, every other filter alongside) over REST search, REST context and MCP answered 200 or 400, never 5xx.
- 40 real documents indexed from an empty catalogue and vector store: the catalogue's chunk counts equal the points in the store (0 mismatched, 0 orphaned), hybrid
  searches during the pass all answered 200, a process kill during a full pass replaced no record, and one refresh and then a full pass repaired the set. (Chunk totals: see Known issues.)
- Web UI, signed in, on throwaway instances at 1440 and 375 px, on the commit before the last two features (they changed one line of web UI source, checked below): all eight
  views with an empty catalogue, a copy of the live catalogue and a catalogue of history, stash and Markdown corpora showed no response of 400 or more, no page overflow and no
  console error. Every data-changing action was taken with counts in the catalogue, in Qdrant and in blob storage before and after: approving the removal of a folder source,
  of a history source holding a stash (the card said 8 documents and 23 chunks, and 8 rows and 23 points went), of a chunk set, of a document and of a corpus; recording a request
  whose target was already gone as failed; revoking a key (REST and MCP answered 401 at once); deleting a corpus; a full reindex (228 searches around it all answered 200);
  attaching and detaching a document; and signing out (the old token answered 401). The changed line is the size-limit hint in the file source dialogs. On this build the add and
  edit dialogs read "PDF, DOCX, PPTX, EPUB, HTML and Claude Code transcript files have their own limit, 512.0 MB, set by the server" at 1440 px, and at 375 px they fit the
  viewport (dialog right edge 350 px) with no horizontal page scroll.

### Known issues

- PDF text extraction is not deterministic. PdfPig 0.1.16 extracts words in parallel and can return the blocks of a page in a different order from one
  extraction to the next, so the same PDF can produce different chunks (the characters are the same, so the extracted length does not change). Extracted text is cached by
  file hash and extractor version, so a file keeps the text of its first extraction and 0.7.0 re-extracts none (`ExtractorVersions.Current` is 6, as in 0.6.14). It shows when
  a PDF is extracted for the first time on more than one catalogue, and more often with concurrent extractions: indexing the same 40 documents from an empty catalogue gave
  2,888 chunks in 21 of 24 passes (8 each of the 0.6.14 image, an earlier build of this release and its final code, half of them with the host under load), 2,889 in two and
  2,892 in one; earlier passes of the final code on a busy host gave 2,887 to 2,898. One 13-page PDF extracted 200 times, four at a time, gave 26 different texts of identical length. The extraction code is the same as in 0.6.14 and earlier; 0.7.0 does
  not change it.
- The Documents list does not refresh while it is open: after an upload the row reads "pending" until the page is left and entered again.
- A history source whose root is the workspace root has an empty path, so its job message reads "Source '' is not a git repository, so it has no history to index."

### Changed

- The web UI page is served as `/` and `/index.html` only; the catch-all that answered other paths is
  removed (see Upgrading). A host without a built UI keeps its notice at `/`.
- A `global.json` pins the build to the newest installed 10.0 SDK, and the CI build job prints the SDK and fails if
  it is not 10. Without it `dotnet` built with the newest SDK of any version, and on a runner image carrying SDK
  11.0.100 its analyzers (CA2026, CA2027) failed the warnings-as-errors build at seven places in five test files.
  A machine with only a newer SDK now stops with "A compatible .NET SDK was not found".
- The skill changes (`dexicon-skill-version: 8`). `search_index(...)` gains `section?` and `phrase?`. One paragraph says a git-history
  corpus is cut in `message`, `stat` and `diff` sections that `section` selects; another says when to add `phrase`, that it matches by
  word (`refresh token` finds `refresh_token`, not `RefreshAsync`), that it takes seconds on a large corpus so the corpus should be named
  first, and that a phrase-only search sends `query` as an empty string. An installed copy of the skill at version 7 does not know
  `section` or `phrase`, so its agent does not use them; running `scripts/install-mcp.ps1` again upgrades installed copies. The hooks
  are unchanged.
- The size-limit hint in the source dialogs and the document size cap in the settings docs now name Claude Code transcript files
  among the formats (PDF, DOCX, PPTX, EPUB, HTML) that have a limit of their own.

## 0.6.14 — 2026-11-10

### ⚠️ Upgrading

- **No migration, no re-index and no re-extraction.** The HTML parser under HTML and EPUB
  extraction moves to a new version (below) and extracts the same text. Over 149 documents
  (46 EPUBs, 57 HTML files and 46 edge-case documents; 40,523,037 characters in 1,322 chapter
  units), the text, line count, chapter units and title were identical under AngleSharp 1.9.0
  and 1.10.0. `ExtractorVersions.Current` stays 6 and cached text is kept.
- **An MCP request must spell its property names as the protocol does.** The MCP server SDK
  (below) matches protocol property names case-sensitively. A `tools/call` that carried `Name`
  and `Arguments` was answered by 0.6.13; it now gets JSON-RPC error -32603, "An error
  occurred." Requests with `name` and `arguments`, as clients that follow the protocol send
  them, are answered as before.

### Changed

- `ModelContextProtocol.AspNetCore`, the MCP server SDK, moves from 2.3.0 to 2.4.0. 42 requests
  went to 0.6.13 and to this build on the same catalogue: `tools/list` for five kinds of caller
  (search, ingest and propose keys, a key with every scope, an admin session), `tools/call`
  (valid, malformed, unknown, and refused for lack of a scope), resources, prompts, ping, and
  malformed JSON and header cases. 41 answers were identical; the other is the property-name
  case above.
- `OllamaSharp`, the Ollama client, moves from 5.5.0 to 5.5.2. Three fixed text files were
  embedded with `embeddinggemma` through one Ollama server by 0.6.13 and by this build, into
  separate vector stores. The stored vectors were identical (largest difference 0.0) and nine
  searches (semantic, hybrid and keyword) returned the same hits in the same order with the
  same scores.
- AngleSharp, the HTML parser, moves from 1.9.0 to 1.10.0 (extraction results above).
- Web UI: `vite` 8.3.5 to 8.3.6, `tailwindcss` and `@tailwindcss/vite` 4.3.3 to 4.3.4,
  `@vitejs/plugin-react` 6.1.2 to 6.2.1, `lucide-react` 1.64.0 to 1.69.0, `cn` 0.5.0 to 0.5.2.
  The built bundle differs from 0.6.13 in 7 of 4,739 JavaScript statements and holds the same
  698 CSS rules. Tailwind writes the selectors for `group-data-*` and `peer-disabled:` in a
  different form, and the stylesheet applied them to test elements as before. lucide renamed
  two icons (`circle-alert` is now `circle-exclamation-point`, `triangle-alert` is now
  `triangle-exclamation-point`), which changes the class on their SVG; nothing in the UI source
  refers to those classes. The eight pages were opened signed in: every icon was drawn and the
  console log was empty.
- Build and test tooling, not shipped: `vitest` and `@vitest/coverage-v8` 5.0.5 to 5.1.0,
  `jsdom` 30.1.3 to 31.0.0 (a major release; the web UI tests pass under it) and
  `xunit.v3.mtp-off` 4.0.2 to 4.0.3. The web UI lockfile resolves 66 other packages to new
  versions, adds 8 and drops 30 (311 packages to 289).
- The digests of the two base images advance: `mcr.microsoft.com/dotnet/sdk:10.0-alpine` to
  `5562fd6` and `mcr.microsoft.com/dotnet/aspnet:10.0-alpine` to `486297a`.
- The skill is unchanged (`dexicon-skill-version: 7`).

## 0.6.13 — 2026-11-05

### ⚠️ Upgrading

- **No migration, no re-index and no re-extraction.** The HTML parser under HTML and EPUB
  extraction moves to a new version (below) and extracts the same text. Over 39 EPUBs (34,971,758
  characters in 1,146 chapters), 22 HTML files and 46 edge-case documents, the text, line count,
  chapter units and title were identical under AngleSharp 1.8.6 and 1.9.0. `ExtractorVersions.Current`
  stays 6 and cached text is kept.

### Changed

- The web UI is built on Node 26 (LTS from 2026-10-28, npm 11); it was Node 24. The image's UI
  stage is `node:26-alpine`, and contributors need Node 26 for `clients/web-ui`. The built files
  are identical to those of a Node 24 build of the same source.
- AngleSharp, the HTML parser behind HTML and EPUB extraction, moves from 1.8.6 to 1.9.0. It parses
  a hostile document about four times faster: a table of 20,000 rows, each preceded by text that
  belongs to no cell, took 1,138 to 1,395 ms in three runs and now takes 277 to 317 ms. The 39
  EPUBs took 9.9 s to extract under both versions.
- lucide-react, the icon set of the web UI, moves from 1.61.0 to 1.64.0.
- The skill is unchanged (`dexicon-skill-version: 7`).

## 0.6.12 — 2026-10-29

### ⚠️ Upgrading

- **No migration and no re-index.** Nothing in the catalogue or the vector store changes.
- **The default Qdrant and Ollama images move to `v1.20.0` and `0.40.12`** (from `v1.16.3` and
  `0.32.14`) in `docker-compose.yml` and `.env.example`. A deployment that pins `QDRANT_TAG` or
  `OLLAMA_TAG` in `.env`, as a copy of `.env.example` does, keeps its pin. A deployment with no
  pin takes the new images at its next `docker compose up -d`, which moves Qdrant four minor
  versions in one step. Set `QDRANT_TAG` to the version you run before updating the checkout,
  then move Qdrant one minor version at a time as "Upgrading" in
  [docs/09](docs/09-deployment.md#upgrading) describes: archive the volumes, step to the latest
  patch of each minor, and compare the point count of every collection after each step.

### Changed

- The web UI is built on Node 24 (npm 11) and TypeScript 6.0.3; it was Node 22 and TypeScript
  5.9. The image's UI stage is `node:24-alpine`, and contributors need Node 24 for
  `clients/web-ui`.
- The tests run on xunit.v3. The count is unchanged: 3,206 tests, 3,198 passed and 8 skipped.
- The Qdrant client (1.20.0) and the default Qdrant server (`v1.20.0`) are the same version.
- `docs/09` "Upgrading" describes how to upgrade Qdrant and Ollama, with the measurements from
  moving a live deployment from Qdrant 1.16.3 to 1.20.0 and Ollama 0.40.4 to 0.40.12. After the
  Qdrant move, 23 of 25 test queries returned the same top ten in the same order; the other two,
  both in the largest corpus, shared nine of ten hits, and the largest score difference was
  0.0003. Ollama
  0.40.12 returns vectors that differ from 0.40.4 by a cosine similarity of at least 0.99997 for
  the same model files; stored vectors are not re-made.
- Dependabot ignores TypeScript 7 and later. It used to ignore every TypeScript major.
- The version stamped on an untagged build of `main`, and so on the `edge` image, is
  `0.0.0-edge.g<hash>`; it was `0.0.0-edge.<hash>`. A commit whose seven-character hash is all
  digits and starts with 0 gave an invalid version, NuGet failed the restore without a message,
  and the `Release` workflow failed on that commit. Tagged releases were not affected.
- The skill is unchanged (`dexicon-skill-version: 7`).

## 0.6.11 — 2026-10-29

### ⚠️ Upgrading

- **No migration.** The next refresh of each corpus re-chunks and re-embeds its Markdown files
  (`.md` and `.markdown`) in every chunk set. Other files keep their chunks. On the maintainer's
  catalogue that is about 4,600 of 240,659 chunks, roughly 2% of the work that a bump of
  `CodeChunker.Version` costs. The embedding provider has to be reachable for it. Going back to
  0.6.10 re-chunks Markdown again
  ([D-44](docs/decisions.md#d-44-the-chunker-version-has-a-part-for-markdown)).

### Fixed

- **A Markdown chunk carried the wrong section heading.** The section was read from a running
  heading position that had already passed the end of the chunk, so a chunk that ended before a
  heading carried that heading, a chunk that straddled one carried the later heading, and the
  overlap rewind could invert the state of a code fence. On the 267 chunks of this repository's
  `docs/` at 768 tokens with 100 overlap, the share with the right section went from 24.0% to
  100%, with the same line ranges. The section is now the heading in effect on the chunk's first
  line.

### Changed

- The skill is unchanged (`dexicon-skill-version: 7`).
- The image builds its web UI on Node 22, the line CI tests with. Every release from 0.6.0 to
  0.6.10 built it on Node 25.
- `Microsoft.Extensions.Caching.Memory`, `DependencyInjection.Abstractions`,
  `Hosting.Abstractions`, `Http` and `Logging.Abstractions` come from the ASP.NET Core runtime in
  the `aspnet` base image (10.0.14) and are no longer shipped in the app folder. They update with
  that image's digest, and `dotnet list package` no longer reports them.
- Dependency updates: Entity Framework Core and the ASP.NET Core packages 10.0.14; the `aspnet`
  base image (ASP.NET Core 10.0.14) and the `sdk` base image (SDK 10.0.403); `Qdrant.Client`
  1.20.0; `ModelContextProtocol.AspNetCore` 2.3.0;
  `Microsoft.Extensions.AI` 10.11.0; AngleSharp 1.8.6; and in the web UI react 19.3.1, radix-ui
  1.8.1, lucide-react 1.61.0, cn 0.5.0, vite 8.3.5 and the test tooling.
- The client guide lists the key scopes and the tool each one unlocks, and troubleshooting covers
  an agent that lacks `index_refresh` or the `configure` tools. The unit-aware split description
  (PDF pages, PPTX slides, EPUB chapters) and the units of `maxFileKb` (kilobytes) and of the UI
  size limit (megabytes) are corrected.

### Known limits

- The Qdrant client is 1.20.0 and the server pinned in `docker-compose.yml` and `.env.example` is
  v1.16.3. That is the server 0.6.9 and 0.6.10 ran against with client 1.19.0. The server pin has
  not moved.

## 0.6.10 — 2026-10-15

### ⚠️ Upgrading

- **One migration, `KeyReachIsExplicit`, adds `tokens.AllCorpora`.** Whether a key reaches every
  corpus is now a setting on the key. The migration sets it for every key that has no corpus rows
  at that moment, which is what those keys reached, and leaves a key that has rows restricted to
  them. A key that the removal of its only corpus had already emptied, in an earlier version, has
  no rows either and becomes a key that reaches every corpus: the catalogue does not record that
  it was restricted. Before upgrading, read `GET /api/tokens` and look for a key with an empty
  `corpusIds` that should not reach every corpus; restrict it again with
  `PUT /api/tokens/{id}/corpora` (`{"allCorpora": false, "corpusIds": [...]}`) or revoke it.
  Going back to 0.6.9 without restoring the backup taken before the upgrade makes a key
  restricted to nothing reach every corpus again, and upgrading a second time does not repeat the
  backfill ([D-42](docs/decisions.md#d-42-whether-a-key-reaches-every-corpus-is-a-setting-on-the-key)).
- **Key requests that answered `200` or `500` are refused.** `PUT /api/tokens/{id}/corpora` with
  `{"corpusIds": []}` is `400` (it was a `200` that lifted the restriction), and so is `POST
  /api/tokens` with an empty `corpusIds` and no `allCorpora`; send `allCorpora: true` or leave the
  field out. `PUT` with `{}` is `400` titled `Say which corpora` (it was `Corpus ids are
  required`). A request that names more than 1,000 distinct corpora is `400` (a very long list was
  a `500`). `corpusIds` is empty both for a key that reaches every corpus and for one restricted
  to nothing, so a client reads `allCorpora`. An Access page opened before the upgrade sends the
  old request and gets `400` until it is reloaded.
- **Detaching the last attachment of an uploaded document deletes the document**
  ([D-43](docs/decisions.md#d-43-detaching-a-document-deletes-it-when-no-corpus-holds-it)): its
  blob row, its extracted text and its bytes under `/data/blobs`. The same happens when a
  replacement by name, the removal of an upload source or the removal of a corpus takes the last
  reference. Uploading the same bytes again stores and extracts them again. The first start after
  the upgrade also deletes every stored document that no corpus holds (what 0.6.9 and earlier left
  after a detach), and then the files under the blob root that no document names: the bytes of an
  upload whose extraction failed or timed out, which 0.6.9 listed as kept and listed nowhere, the
  temporary file of an upload that a crash cut short, and bytes whose delete failed. Going back to 0.6.9
  does not restore them. Count the documents nothing holds before upgrading:
  `SELECT COUNT(*) FROM blobs b WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.BlobSha256 = b.Sha256)`.
  Restore the catalogue and `/data/blobs` together: a catalogue restored alone, older than the
  files beside it, makes the newer files look stray, and the sweep deletes them.
- **Attaching a stored document by its hash needs a corpus the caller reaches that holds it.**
  `POST /api/corpora/{x}/documents/attach` answers `404 No such document` otherwise, for a key and
  for an administrator, since a document that no corpus holds no longer exists. A key could attach
  any stored document by its hash before; it now sees only the documents of corpora it reaches.
- A key that is revoked or has expired, and an administrator session that has signed out, stop
  receiving progress events from the next heartbeat. `/healthz` counts the corpora a key reaches
  and reports a running job only in one of them (it counted every corpus for any key).

### Fixed

- **A key restricted to a corpus reached every corpus once that corpus was removed.** Removing a
  corpus deleted the key's rows, and a key with no rows reached every corpus. That held for an
  administrator's delete and for an approved removal, and a key holding `propose` could then ask
  for the removal of any corpus it could name. It dates from the first scoped keys. A key restricted
  to a removed corpus now reaches nothing. The Access page offers **Every corpus** and **Only
  these**, and does not read nothing ticked as every corpus.
- **Removing a corpus while a key was being created for it, or while its reach was being
  replaced, answered `500`** on a foreign key. The removal and those two requests now wait for each
  other.
- **Removing a corpus, a source, a chunk set or a document answered `500` when the Qdrant
  collection holding its vectors did not exist**, as after a lost or replaced Qdrant volume or a
  catalogue restored beside an empty Qdrant. A delete in a missing collection has nothing to do and
  succeeds, and the log says the collection was not there. Any other failure of the vector store
  still stops the removal.
- A dialog whose title names a file with no space to break at no longer scrolls sideways at phone
  width.
- The message for an upload whose extraction failed on the server no longer says the bytes stay in
  the blob store. They stay until the next start, which deletes them.

### Changed

- The Documents page asks before a detach and says whether another corpus holds the document. The
  Approvals dialog for a document or a corpus, the confirmation for deleting a corpus and for
  removing the uploaded-documents source, and the `destroy` scope description say that documents
  no other corpus holds are deleted.
- The 409 answer for a corpus name that is taken, or that is another corpus's id, no longer repeats
  the stored name of the corpus that holds it. That a name is taken is still told, since names are
  global.
- The skill is unchanged (`dexicon-skill-version: 7`).
- Dependency updates: AngleSharp 1.8.4, radix-ui 1.7.0, lucide-react 1.55.0, and two groups of
  build and test dependencies.
- The PDF limit in `docs/10-security-secrets.md` no longer gives the per-platform depths measured
  in probes, and advises indexing and uploading PDFs only from sources you trust.

### Known limits

- An upload of bytes at the moment the last holder of the same bytes detaches them can fail once,
  with a `404` from attach, or with an extraction failure when the bytes were deleted while it read
  them; uploading again works. A blob row stored between the release's check and its byte delete
  keeps its text and loses its bytes, so it searches as any other document and is not extracted
  again after an extractor change.
- The sweep of `/data/blobs` assumes one process owns the data folder. A catalogue with no document
  at all leaves hash-named files in place and logs a warning, so a catalogue emptied by detaching
  every document keeps any leaked bytes until a document is stored.
- The removal of an upload source or a corpus releases its documents one at a time, under the
  attachment lock and, for a corpus, the naming lock. The time for a corpus of thousands of
  uploaded documents was not measured.
- An upload of bytes that a key already has still answers `deduplicated: true` and the title of a
  document that another corpus holds, so it tells the key that those bytes are stored there. It
  needs the bytes.

## 0.6.9 — 2026-10-10

### ⚠️ Upgrading

- No migration, no new setting and no change to `docker-compose.yml`. Data written by 0.6.9 reads in
  0.6.8, except that a history source that stored `/docs` fails again there.
- **Uploads are bounded in more ways, and some answers change.**
  - A request is read for at most ten file parts and 100 multipart sections, form fields included.
    Past either limit the application reads no more and answers `202` with a request-level `failed`
    entry (`file` is `null`); parts it did not read are in neither `stored` nor `failed`, so a script
    reads `failed`. When none of the first ten files was stored the answer is `400` "No files could be
    stored", or `400` "No files in the request" (its detail repeats the text only when the section
    limit was hit), or `503` when at least one failure was server-side. The transfer is not stopped,
    so no bandwidth is saved.
  - A file name is refused on upload (listed under `failed`) and on attach (`400` "Invalid file
    name") when it holds a control character (line breaks, U+2028 and U+2029 included), a
    bidirectional override or isolate (U+202A to U+202E, U+2066 to U+2069), or is longer than 260
    UTF-16 units. U+200E, U+200F and U+061C pass. Attaching with a blank `fileName` answers `400`;
    leaving it out keeps the name the document was uploaded under, and `400` follows if that name
    breaks the rule, so a script that attaches by hash alone gets `400` for such an older document.
  - `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS` (300; 0 disables) applies to uploads as well. An
    upload that exceeds it, or fails for a reason that is not a verdict on the file (an I/O error,
    a refused permission, a shortage of memory, a `TimeoutException`, a library cancellation), is
    listed under `failed` and no document record is created; the bytes stay in `/data/blobs`, up to
    `DEXICON__UPLOAD__MAXFILEBYTES` each, listed nowhere. Sending the file again extracts it again
    for the full budget, with no `Retry-After`. A concurrent upload of the same bytes is reported as
    stored.
  - A `blob_texts` row written by 0.6.8 or earlier for one of those failures keeps its message as
    the document's empty reason. It is at the current extractor version, so no pass extracts it
    again, and uploading the same bytes returns it as already stored. Nothing in the product clears
    such a row; a later extractor version extracts it again. `GET /api/documents` lists the reason
    of each document that has no text.
  - A DOCX, PPTX or EPUB package with an XML part nested deeper than 512 levels, or XML that
    inflates to more than 256 MiB in total, is an unreadable document. An HTML file or EPUB chapter
    with more than 1,000,000 `<` characters is too. The same limits apply to workspace files: a new
    or changed file over them is an unreadable document, and a file already read is not read again.
    HTML has no nesting limit: its parse is cancelled when the extraction clock runs out, so a
    document too deep to parse within the budget is a timeout, and with a budget of 0 the HTML parse
    is unbounded in time.
- **Creating a corpus checks its chunk settings.** A client that posted a size outside 64 to 8,192,
  an overlap that is negative or not below the size, or an unknown boundary mode to
  `POST /api/corpora` and relied on `201` gets `400`, and `custom` cannot be set at creation. A
  server that sets `DEXICON__INDEXING__CHUNKSIZE`, `CHUNKOVERLAP` or `BOUNDARYMODE` outside those
  rules logs an error at startup and answers `503` to a creation that does not send its own value
  for the setting that is out of range. A size under 64 or over 8,192, an overlap equal to the size
  and a negative overlap used to create corpora that indexed; an unknown mode used to create a
  corpus whose code and text files all failed. `docker-compose.yml` does not forward `BOUNDARYMODE`;
  set it in `docker-compose.override.yml`. A chunk set added from a template inherits the template's
  size and overlap as stored, even when the current rules would refuse them.
- **Glob lists are capped, and git pathspecs are checked at save.** A list holds at most 200
  elements and an element at most 500 characters. A history source's include list, and a corpus
  default include list (which history sources inherit), are refused when an element makes `git log`
  fail on every pass: an empty element, an element holding a null character, malformed pathspec
  magic, a path that climbs out of the repository, a rooted path, or an element starting with `/:`;
  the rules are those of git 2.54.0 on Linux. The web UI forms and `configure_corpus` send stored
  lists back, so a stored list that fails a rule blocks any save that sends it until it is edited or
  reset (`reset` in `configure_corpus`). That includes a default over the caps and one stored with
  an empty element, `//x`, `/:x`, a climbing path, a rooted path or malformed magic, all of which a
  file source read without error. No stored row changes. A history source that stored `/docs` fails
  again on an older version.
- **Ignore files are read with limits, and a breach fails the source.** A walk reads at most 5,000
  rules and 60,000 pattern parts across all ignore files, a file of 1 MiB, and 16 MiB of ignore
  files. A stored list is held to 1,000 rules and 20,000 parts. Passing any of these fails that
  source's walk, for `.gitignore` and `.git/info/exclude` as well as `.dexiconignore`: the source's
  files are not indexed or removed, the corpus reads unavailable and the reason is in
  `index_status`, naming the files that used most of the budget and, when a `.gitignore` used some
  of it, offering to turn off `useGitignore` for the source (in the web UI and over REST; MCP keeps
  it on). A line or list entry over 500 characters fails the walk in a `.dexiconignore` and in a
  list, and is skipped with a warning in a `.gitignore` or `.git/info/exclude`. A stored list with
  an entry over 500 characters, a POSIX class, more than 1,000 rules or a weight over 20,000 makes
  its source unavailable on the first pass after the upgrade, until the list is edited. A
  `.dexiconignore` that has an unusable line, a carriage return inside a line, a link, a pipe, an
  unreadable file, a NUL, bytes invalid in its encoding or a twin differing only in case fails the
  walk. Before, a link was skipped, a NUL or an invalid byte was read as a character that matched
  nothing, and a lone carriage return ended a line, so a file with old Mac line endings applied and
  now fails the walk; lines end at a line feed, as in git. A `.gitignore` or `.git/info/exclude`
  with CR-only line endings is read as one line, matches nothing and raises no warning; one that
  holds a NUL is skipped whole with a warning, where only the NUL line was inert before. Files they
  excluded are indexed on the first pass. Ignore files are found by name without regard to case on
  every platform: on Linux a `.GitIgnore` or `.DexiconIgnore` that was ignored before is now read.
  Byte-order-marked UTF-16 and UTF-32 files are still decoded.
- **Bracket classes and some patterns are read as git reads them.** A class written with a leading
  `!`, such as `[!a]*.md`, matches any character except those listed. No class matches `/`; a
  positive class that spanned it, such as `[+-9]`, matched it before. A backslash inside a class
  escapes the next character (`[\d]` is the letter `d`, not a digit), and `[a-z-[b]]` is the
  members `a-z`, `-`, `[` and `b` followed by a literal `]`, where it was class subtraction. A
  leading `]`, a `[` and a trailing `-` are members.
  POSIX classes, any other name between `[:` and `:]`, empty classes and reversed ranges (`[z-a]`)
  are refused as unusable lines. Three or more stars forming a whole segment are one `**`. Lines
  are split at line feeds. On the first pass after the
  upgrade, a source whose patterns change meaning indexes the files it now selects and drops the
  ones it no longer does. Differences from git remain and are listed in `docs/04-ingestion.md`.
- **Removal, attach and promote answer differently.** The second of two simultaneous removals of one
  source, chunk set or corpus answers `404` ("removed while this request waited"). A later `DELETE`
  of a source or a chunk set answers `404`, and a later `DELETE` of a corpus answers `400` from the
  scope resolver. An upload or attach that waited behind the removal of its corpus answers `400` as
  an unknown corpus. A chunk set that became the default or the only set while its vectors were
  being deleted is kept and the removal answers `409`; a refresh of the set is queued, and a
  proposal to remove it stays waiting.
- **The embedding model probe needs the admin session.** `POST /api/embedding-models/probe` answers
  `403` to a key, whatever its scopes; 0.6.8 accepted a key with `search`.
- **Log lines and tool replies change.** Characters the console template leaves alone are replaced
  with U+FFFD in logged values: DEL, C1 controls, line and paragraph separators, bidirectional and
  other format characters, and a zero-width joiner or non-joiner, so a family emoji or a Persian
  word written with a ZWNJ shows the marker. A line break in a logged value shows as `\n` inside
  quotes. An exception is written a line at a time: each line is cut at 4,000 characters, the rest
  after the line that crosses 64,000 (about 64,000 in all) and a string property at 8,000, and a
  line the runtime did not write is indented by four spaces. MCP tool errors show a caller's value
  on one line cut at 200 characters, stored text on one line cut at 4,000, only three unknown corpus
  names and a corpus list cut at a whole name within 1,500 characters; the `detail` of the REST
  `400` for an unknown corpus is cut the same way. An agent no longer sees a provider's message or a
  path the workspace resolver refuses; the log has them.
- The skill changes (`dexicon-skill-version: 7`). It tells the agent that `index_status` shows three of
  the five common reasons for an empty result (still indexing, never indexed, left out) and describes
  the ignore-file failures. The tools and hooks are unchanged. Running `scripts/install-mcp.ps1`
  again upgrades installed copies.

### Fixed

- **Uploads.** Extraction of an uploaded file has a time limit. A stored document whose
  re-extraction fails keeps its previous text and is tried again once per job, then chunked again
  after a later success even when another job rewrote the row meanwhile. A damaged EPUB entry, an
  I/O error reading an upload and a fault inside an extractor end in a stored document with a
  reason or an entry under `failed`; they ended in "The multipart body could not be read" and lost
  the files after them, or replaced a stored document's text. Deeply nested HTML, DOCX, PPTX and
  EPUB documents no longer end the process. A workspace extractor that caught the timeout and
  returned partial text has that text discarded, not cached. Attaching a stored document with a
  blank `fileName` stored the blank as the document's path.
- **Attach, detach and removal.**
  - Removing a source, a chunk set or a corpus takes the attachment lock for its catalogue delete,
    after its vector calls, and reads its target again under it, so an attachment is saved against
    rows that are there; an attachment reads the corpus's chunk sets under the lock and its
    response lists those sets. Promoting a chunk set takes the same lock, so a removal cannot delete
    a set that has just become the default. The lock does not cover adding a source or a chunk set;
    a removal of the corpus at the same moment fails their save with a foreign-key error.
  - A document detached while an indexing pass runs is left out of the pass's saves, so the pass
    completes and the job is recorded. The saves that insert chunk states, claim a document, flush
    after one and end the source delete the vectors the pass wrote for it and count it as skipped;
    the count reconcile and the save that records the outcome only leave it out, and a later pass
    of the same chunk set removes its points. When rows a pass holds are deleted the job is
    recorded: a document or an upload source gives `Succeeded` with the documents skipped; a folder
    source, a chunk set or a chunk state gives `Failed` with "A chunk set, source or document was
    removed while the pass ran."; a deleted corpus leaves nothing to record and logs two warnings.
    A job whose own row is gone is not recorded and its save is not retried.
  - Detaching a document deletes its vectors again after its row. That delete is best effort with
    a 30 s limit of its own and a failure is logged; a later pass removes the points. Points a
    running pass writes for a source after a removal's vector deletes stay in the vector store.
  - Two simultaneous refresh requests for one corpus queue one job.
- **Glob and ignore patterns.** A glob list with a null element, or a pattern that does not
  compile, was stored as sent and failed every pass of every source that read it; saving refuses
  it, with `400` naming the list and position (`includeGlobs[1]`) and the same text from
  `configure_corpus` and `configure_source`. `PATCH` on a source with `"clear": [null]` answers
  `400` "Unknown filter" instead of clearing nothing. A history source's include `/docs` selects
  the same commits as `docs` and is not re-read when one is edited into the other. Git's matching
  differs from the file walk's: an unglobbed name is anchored at the root, `*` crosses `/`, and
  `**/*.md` needs a `/` unless it is written `:(glob)**/*.md`; the `configure_corpus` and
  `configure_source` descriptions say so. Git calls no longer inherit any `GIT_` variable except
  the two the code sets. The web UI forms split a path list at commas and newlines except inside
  the parentheses of pathspec magic, and the history editor sends its paths only after they are
  edited.
- **A chunk set that could not walk a source is not promoted.** Promoting a set whose last pass
  could not walk a source (an unusable `.dexiconignore`, a limit passed, a missing root) answers
  `409` "Chunk set is unavailable". Only pending files were counted before, so the set became the
  default and search lost that source's files.
- **`index_status` names the directories its coverage check could not read.** A directory whose
  ignore file is unusable is listed as `COVERAGE NOT CHECKED: <directory>, because <reason>`, up to
  five and then a count, where it was left out of the "NOT INDEXED" advisory without a word. The check
  applies a `.dexiconignore` in the directory as well as a `.gitignore`. The web UI's coverage endpoint
  still leaves such a directory out, and logs the reason at Information.
- **Ignore matching.** Ignore patterns are matched by tokens over bit sets of path positions, with
  no regular expression and no match timeout. A match takes at most
  `(tokens + 1) × words + classes × (length + 1) + length` steps and the longest literal run of a
  pattern is searched in linear time, so a pattern such as `*a*a*a*a*b` or ten `**/` in a row
  cannot stall a pass. A `.gitignore` line that cannot be used is skipped with a warning; after
  1,000 skipped lines nothing later in that file applies and the log says so. At most 20 warnings
  and 20 of those notices are kept and the rest are counted, once per pass. The message for a walk
  past its rule budget offers `use_gitignore: false` only when a `.gitignore` or
  `.git/info/exclude` has used part of the budget. A `.gitignore` in a directory the rules already
  ignore is not read, so a vendored tree does not use up the rule budget; a `.dexiconignore` there
  is read, and so is any ignore file in a directory a negation brings back. On Linux and macOS ignore files are opened non-blocking and refused if the
  handle cannot seek, so a pipe cannot hang the walk. A message that quotes an ignore-file line is
  cleaned of control, format and separator characters.
- **Chunk settings, logs and tool replies.** `POST /api/corpora` applies the chunk-set rules to
  the corpus's first set: a bad request value answers `400` before the embedding probe and saves
  nothing, and a request value that fails only beside a usable server default names the default.
  Editing a chunk set judges each setting the edit changes, and size and overlap together when
  either changes; a value sent unchanged is not a change. The corpus dialogs do not suggest a chunk
  size over 8,192 tokens or under 64, and the edit dialog sends only the settings that were
  edited. A log line cannot be forged with a corpus name, a path, an exception or a message
  template; a chain deeper than 100 levels or longer than 1,000 exceptions is written as its
  outermost type and message with a note, dictionary keys that collide get a counter and an entry
  that cannot be made safe is replaced by a line saying it was withheld. A failure in
  `InitialiseAsync` or while running is logged through the same sink. After `configure_corpus` has
  saved a corpus, a later failure is logged and the agent is told only that the corpus was created.
  A null entry in `reset` is refused with a message.
- The web UI sends a drop of more than ten files as consecutive requests of ten, and stops at the first
  request that fails with a `401`, `403`, `5xx` or no answer, listing the rest as not sent.
  `recommendedChunkTokens` in `/api/embedding-models` and in the probe result is limited to 64 to 8,192.
- Detaching a document while the same document is being attached does not fail the attachment's
  save, and a later file of an upload batch that failed with an unexpected error leaves the earlier
  files with an indexing job. `configure_source` with a folder holding a null character answers
  with a message naming the character. The unknown search mode echoed in an error is cut to 40 characters, with line breaks shown as a space
  and any other control character replaced by U+FFFD.

### Known limits

- A PDF whose page tree is nested a few thousand levels deep (3,000 to 7,000 in probes, by file
  layout and platform) ends the process when it is opened. A real bound needs PDFs opened in a
  separate process.
- An HTML or EPUB parse is bounded in time by the extraction clock and in tags by the 1,000,000
  limit; its memory per tag was measured at 290 to 560 bytes.
- A kept chunk set whose follow-up refresh is lost to a cancellation or a failed jobs insert stays
  empty until the next refresh; `DEXICON__INDEXING__REFRESHMINUTES` is 0 by default.
- A directory that cannot be listed reads as empty during an ignore-file walk, and a hard link to an
  ignore file is read as the file it links to.
- A request refused with `413`, or past the file or section limits, is still read off the connection to
  its end: no cap was found up to 2,500 MB, so the request bound does not limit bandwidth. The XML scan
  holds one attribute value or text node whole, about 4 to 5 times its inflated size (about 1.1 GB at
  the 256 MiB budget).
- A chunk set promoted before its first pass has run has no pending files, so it is promoted and
  search finds nothing in it until the pass finishes. Promotion is refused while files are pending
  and when the set is unavailable.
- A `.gitignore` of 1,000 unusable lines costs about 1.6 ms to read, so a tree of thousands of such
  files makes each pass spend seconds in the walk (300 files: about 0.5 s).
- A `.dexiconignore` line that holds a zero-width space (U+200B) or a byte order mark (U+FEFF)
  inside the line matches nothing and does not fail the walk. A directory named `.dexiconignore`
  applies no rules and does not fail the walk, as before this release.

## 0.6.8 — 2026-10-09

### ⚠️ Upgrading

- One migration, `FoldTaggedModelNames`, applied at startup. Data only: it renames a saved framing
  or a measurement whose model is spelled with a `:latest` tag (in any letter case) or with capital
  letters to the lower-case name without the tag, which is the name the indexer reads. Where several
  spellings of one model have a row it keeps the newest (`UpdatedUtc` for a framing, `MeasuredUtc`
  for a measurement) and drops the others. A chunk set whose framing was saved from the tagged
  Models row picks it up on its next pass and re-embeds, which is what saving the framing already
  said it would do. A measurement stored under the tagged name now applies to a set that records
  the untagged one: the set's chunk budget follows the measured characters per token instead of the
  default of 4, so that set re-chunks on its next pass. A 16-file set on `nomic-embed-text`, which
  measures 2.82, went from 217 to 303 chunks. The migration cannot be undone.
- A document upload is bounded as a request: ten files at `DEXICON__UPLOAD__MAXFILEBYTES` plus
  1 MiB of multipart framing, which is 2,098,200,576 bytes at the default. A body that declares a
  larger length, or that crosses the bound before any file is stored, answers `413` "Upload too
  large" with a message that names the bound. When files were stored before the bound was
  crossed they stay stored and the answer is `202`, with the overrun listed under `failed` with a
  `null` `file`, so a script checks `failed` and does not treat every `202` as a full success.
  `failed[].file` is `null` for any failure of the request as a whole and a file's name otherwise.
  Only the per-file cap applied before. A script that posts a batch beyond the bound needs to
  split it.
- Three requests are refused that were accepted or answered `500`. `POST /api/corpora/{x}/sources`
  without `workspacePath` is `400`: it was read as the workspace root, and an empty string still is
  the root. `PUT /api/tokens/{id}/corpora` without `corpusIds` is `400`, and an empty list still
  lifts the restriction. `POST /api/tokens` with an `expiresInDays` below 0 or above 36,500 is
  `400`; a negative number made a key that never expired.
- The skill changes (`dexicon-skill-version: 6`). Running `scripts/install-mcp.ps1` again
  upgrades installed copies. The hooks are unchanged.

### Changed

- **An upload is streamed into the blob store.** The endpoint read the whole multipart form into
  `/tmp`, a tmpfs in the compose file, before the per-file cap applied: a 400 MB file, sent with
  `DEXICON__UPLOAD__MAXFILEBYTES` raised above its default of 209,715,200 bytes, held 400 MiB for
  about 8 seconds. Each file now goes from the connection into the store under the cap, and the peak in
  `/tmp` measured in the container was 0 for that file, a 50 MB file and a mixed batch. A file
  over the cap or an empty one is listed in the response's `failed` array and the files beside
  it are stored.
- **The OpenAPI documents declare the status each operation returns.** Twelve operations answered
  201, 202 or 204 while declaring 200, so a generated client typed the wrong response. The
  committed documents and the typed web client are regenerated.
- **The documentation was checked against the code and corrected.** Statements that no longer
  matched the code were found in the setup, install and upgrade procedures (`README.md`,
  `docs/09-deployment.md`), the MCP, auth and integration references, the data model and the UI
  guide, and were corrected. `docs/09-deployment.md` has an Upgrading section and a configuration
  table keyed by the `.env` names. The README quickstart was followed step by step on a fresh
  clone, and the steps that failed were corrected.
- **The first-start log and the sign-in screen say how to read the admin password.** It is the
  quoted value on the third line after `admin password`, so the commands read
  `grep -A 2 "admin password"`. The banner no longer says the password can be changed in the UI;
  a value set in `DEXICON_ADMIN_PASSWORD` is applied on every start and nothing else changes it.
  The error logged when an embedding provider cannot embed names the provider and model it tried.
- **`scripts/backup.sh` stops Qdrant as well as Dexicon during the backup,** restarts what it
  stopped even when the archive fails, exits nonzero if that restart fails, and takes the Compose
  project name from `.env`. It had archived an empty volume under a project name set there.
- **The Documents screen names each file the server refused.** A drop of several files showed
  only "N files stored", so a file over the size cap or an empty one vanished without a reason.
  Each is listed with its reason under the count, and a failure of the whole request is listed
  without a file name.
- **A test rejects the request's token after a catalogue write.** `RequestTokenAfterCommitTests`
  compiles `src/` and fails on a use of the request's `CancellationToken` that a catalogue write can
  reach, whether named, copied, linked, captured by a lambda or local function, or read from
  `HttpContext.RequestAborted`, so a job, audit line or reply that follows a save on that token
  is found where it is written. Catching `OperationCanceledException` around the use does not clear
  it. A function or type exempted by a `[SuppressMessage]` with a non-blank justification is skipped,
  and a `MessageId` limits it to findings with that target. The test's summary lists what it does
  not see, among them a token held in a field and a `catch` reached after a write, and the test
  fails when `src/` gains a project it does not read or code under `#if` (`CONTRIBUTING.md`).
- **Stacked doc comments fail CI.** `scripts/check-doc-comments.py`, a step of the required
  `Build and test` job, fails on a `/// <summary>` line whose previous non-blank line is also
  `///`. Inserting a member between another member's doc block and its signature leaves that
  shape, and a documentation build does not report it. The script reads every tracked `*.cs`
  file and fails when it reads none. Its one hit, a stale summary stacked on
  `CodeChunker.IsFenceDelimiter`'s, is removed.

### Fixed

- **A framing saved from the tagged Models row never reached a set recorded without the tag.**
  Ollama lists `embeddinggemma:latest` and a set records `embeddinggemma`; a saved framing and a
  measurement were stored under the name they were sent with, so the indexer read a different
  row and saving answered `reindexing: []`. Both are now stored and read under the lower-case
  name without `:latest`, saving rebuilds every set on the model whichever spelling it records,
  and the rebuilds are not cancelled once the framing is committed. The **default for new
  corpora** badge also requires the default provider. See Upgrading for the migration.
- **Two sources holding the same file path were read as one text.** `GET /api/corpora/{x}/file`
  and the `dexicon://` file resource stitched the chunks of both into one text with no warning.
  They read the source with the most chunks and say how many sources hold the path, as
  `get_context` already did, counting a source whose copy is empty.
- **A body that ends before its closing boundary answered 500.** Files completed before the cut
  stay stored and are now indexed, the cause is listed under `failed`, and with nothing stored
  the answer is `400` "Malformed multipart upload".
- **A client that disconnected after documents were attached left them waiting for the next
  refresh.** The job that indexes an upload, an attach to another corpus, a new corpus created
  with a folder, a new chunk set, or a chunk-set change that re-chunks was queued on the request's
  token, so a cancel between the save and the job left the saved change with nothing queued. A new
  chunk set stayed marked as degraded, and a change was not re-applied by sending it again. The job
  is no longer cancellable once the change is saved, and an upload cut off partway keeps and
  indexes the files completed before it. The file being attached at the moment of the cut is
  discarded, not saved without being reported.
- **A key issued for chosen corpora could be saved reaching every corpus.** The key and its
  corpora were two saves: an unknown corpus id was refused with `400` after the key was saved,
  and a cancel between the saves left it unmapped. A key with no mapping reaches every corpus,
  and its secret had not been shown. The corpora are checked first and saved with the key. A key
  an earlier version already left unmapped is not repaired: `GET /api/tokens` lists it with an
  empty `corpusIds`, nobody holds its secret, and it can be revoked.
- **Requests that answered `500`, or were read as something else.** Each was found by sending every
  JSON-body operation an empty object and `null`, by reading the attach path for a taken name, or by
  an independent review of the request paths, and each was reproduced against a running build. A
  refused request changes nothing.
  - `PUT /api/tokens/{id}/corpora` without `corpusIds` threw on the missing list. It answers `400`
    and keeps the mapping.
  - `POST /api/tokens` with `expiresInDays` of 2147483647 threw in `DateTime.AddDays`, and a
    negative value made a key that never expires. Values below 0 or above 36,500 days answer `400`
    "Invalid expiry".
  - `POST /api/corpora/{x}/sources` without `workspacePath` added a source over the workspace root,
    so a misspelt field indexed everything mounted. It answers `400`.
  - Sending a document whose bytes are already attached to a corpus under the name of another
    document in it renamed the first onto a path the source already held, and the save failed on the
    unique key. An upload lists the file under `failed` and stores the files beside it; an attach
    answers `409` "Name already used". Bytes that are not attached to the corpus yet, sent under a
    name it holds, still replace that document.
  - `POST /api/search` and `/api/context`, and the MCP `search_index` tool, with a `mode` other than
    `hybrid`, `semantic` or `keyword` (in any letter case; an empty one is `hybrid`) threw an
    `ArgumentException` that nothing caught. REST answers `400` "Unknown search mode". The value is
    shown on one line and cut at 40 characters, with `...` after it, because the exception is logged
    with its message at the Debug level.
  - A `null` among the names in `corpus` of those two requests threw on splitting it. It answers `400`.
  - Creating a chunk set, or queuing a sweep, for a corpus or chunk set whose name holds a letter
    outside ASCII saved the change and then answered `500`, because the name was written unescaped
    into the `Location` header. Each name is escaped as a path segment.
  - A `workspacePath` holding a null character threw in `Path.GetFullPath` when a source or a corpus
    folder was added. It answers `400`.
- **Attaching the first document to a corpus could leave an empty upload source.** The source
  was saved before the document, so a cancel between them left a source with no files. It is
  saved with the document.
- **Two documents attached to one corpus at the same moment could create two upload sources, and
  one document attached to one corpus twice at the same moment could be attached twice.** The
  upload source, and the document's existing attachment to the corpus, were looked for and then
  added with no lock between, so two requests passed the check together. Nothing failed: the
  corpus listed two upload sources, and a document attached under both was chunked, embedded and
  returned twice. Attaching is now serialised in the process, as the corpus name and the proposal
  decisions are. A catalogue that already holds two upload sources for one corpus is not repaired,
  and a second process writing the same catalogue is not covered.
- **Uploading the same new file twice at the same moment answered 500.** Each upload looked for the
  file's hash, found none, extracted the text and saved. The second save failed on the blob's primary
  key (`UNIQUE constraint failed: blobs.Sha256`), or its move onto the file the first had stored
  failed before that, so the request ended in `500` with the file in no corpus and no job queued.
  In a probe of six rounds of four simultaneous uploads of one file, each to its own corpus, 17 of 24
  requests answered `500` on 0.6.7 and 18 of 24 on main at `f691e4b`, and none did with this change.
  The probe is not in the repository; `ConcurrentStoreOfOneDocumentTests` reproduces the failure on
  the old code. The upload that loses now reports the stored file with `deduplicated: true`, as one
  that arrived later does, and its own extraction is dropped. A duplicate key on the save, with the
  blob's row found, is treated as the other upload having won, and a failed move onto a file that is
  already there as the same bytes being stored; any other failure still answers `500`.
- **A refused empty file read `(Parameter 'content')`.** The empty-file and blank-file-name refusals of
  an upload passed the argument name to `ArgumentException`, so `failed[].error` and the Documents
  screen that lists it ended in a name the sender did not pass. They read `'x.txt' is empty.` and
  `A file name is required.`
- **Stale developer scripts.** `scripts/screenshot.mjs` signs in with an admin session instead of
  an API key, which never carries `admin`; `scripts/retrieval-bench.py` queries files and content
  that exist; `scripts/bench/sweep.py` signs in as admin; `scripts/dev.ps1 password` returns the
  password. The unused Markdig package is removed from `Dexicon.Core`.

## 0.6.7 — 2026-10-08

### ⚠️ Upgrading

- One migration, `GrantDestroyToIngestKeys`, applied at startup. Data only: it appends `destroy`
  once to every key that holds `ingest` when it runs, so none of them stops being able to detach
  a document. That includes the key adopted from `DEXICON__BOOTSTRAP__TOKEN` if its row already
  exists. A token value adopted for the first time after the upgrade is a new key, holds `search`
  and `ingest` only, and needs `destroy` added to detach. The migration cannot be undone, and a
  0.6.6 started afterwards ignores the extra word.
- `DELETE /api/corpora/{id}/documents/{fileId}` needs `destroy` and no longer `ingest`. A key
  issued from now on is given what is ticked, and `destroy` is never ticked for a new key, so a
  script that detaches documents with a new key needs `destroy` added, on the Access page or with
  `PUT /api/tokens/{id}/scopes`. On a fresh install the key adopted from the environment holds
  `search` and `ingest` only.
- Detaching applies to uploaded documents only. An id from a source that reads a folder or a
  repository's commits answers 404; it used to remove that file's vectors and row while the
  source still listed it.

### Added

- **A `destroy` scope lets a key detach an uploaded document**
  ([D-40](docs/decisions.md#d-40-detaching-a-document-has-a-scope-of-its-own)). It is independent
  of `ingest`, so a key can add documents without being able to remove them, and the other way
  round. The Access page lists it, never ticks it for a new key, and warns that nothing asks
  first. Sources, chunk sets and corpora stay out of every key's reach and are asked for with
  `propose`.

### Changed

- **The 403 for a missing scope says who can grant it.** Every scope check over HTTP told the
  caller to sign in to the UI, which is true only of `admin`. The other scopes now say that
  whoever runs Dexicon can grant them on the Access page, as the MCP tools do.
- **`dotnet format` and test names are checked in CI.** `dotnet format Dexicon.slnx
  --verify-no-changes` is a step of the required `Build and test` job, and 13 files were
  reformatted to pass it. An underscore in the name of a C# test method or class is a build error
  (`CA1707`). Neither was enforced before (`CONTRIBUTING.md`).

### Fixed

- **The detach endpoint reached files a source had read.** It took any file id in the corpus, so a
  key holding the scope it needed (`ingest` until now) could remove a workspace or history file's
  vectors and catalogue row by giving an id that `GET /api/corpora/{id}/files` lists to a key that
  can search. Only an uploaded document is detached now, in the cleanup and in
  `DocumentService.DetachAsync`, which the approved removal of a document uses too.

## 0.6.6 — 2026-10-08

### ⚠️ Upgrading

- Two migrations, applied at startup, both additive. `FilesSettleBySizeAndModifiedTime` adds a
  nullable column to `file_chunk_states`. `AddProposals` creates the `proposals` table. Neither
  changes an existing row.
- The first pass over each chunk set after upgrading reads every workspace file once and writes
  the settle keys (below), so a corpus with several chunk sets reads its files once per set.
  Uploaded documents and git-history sources are unchanged. Nothing is re-chunked or re-embedded
  for that.
- A PDF whose cached text was cut short is extracted again and re-indexed on the next pass that
  reads it. Nothing needs triggering by hand. On the library this was measured on, 164 files
  were affected, which is about 60,000 more chunks to embed.
- A key can hold a new scope, `propose`, which no existing key has. The key adopted from
  `DEXICON__BOOTSTRAP__TOKEN` is not given it, and an administrator can add it to any key with
  `PUT /api/tokens/{id}/scopes`. `GET /api/proposals` and
  `POST /api/proposals/{id}/approve` and `/reject` are new, and take the administrator's session.
  `/healthz` gains `pendingProposals` in the administrator's reply. Additive.
- The skill changes (`dexicon-skill-version: 5`). Running `scripts/install-mcp.ps1` again
  upgrades installed copies. The hooks are unchanged.

### Added

- **A `propose` scope lets an agent ask for a removal, and the administrator decides**
  ([D-39](docs/decisions.md#d-39-agents-ask-for-removals-and-a-person-decides)). Two more MCP
  tools are listed for a key holding it. `propose_removal` asks for a source, chunk set, uploaded
  document or corpus to go, with a one-line reason, and removes nothing. `removal_status` lists
  the key's own requests and how each was decided, and needs no other scope and no corpus that
  still exists. `propose` is independent of every other scope: a key can hold it alone, and
  holding `configure` does not carry it.
- **An Approvals screen lists what agents have asked for.** Each request says what would go and
  how much (files or commits, chunks, chunk sets), who asked and why. Approving asks first, runs
  the code the admin's delete runs, and records the approval in the same save. Rejecting leaves
  everything as it is. The nav link carries how many are waiting.

### Changed

- **A settle key skips unchanged files on reindex**
  ([D-38](docs/decisions.md#d-38-a-file-the-last-pass-finished-with-is-not-read-again)).
  `file_chunk_states.settled_for` holds a hash of the file's size, modified time and chunking
  settings, and a pass that finds the same key does not open the file. A document (PDF, DOCX,
  PPTX, EPUB, HTML) is not opened at all; other files are still opened for the 8 KB check for a
  NUL byte. `Full` and `Rebuild` jobs ignore the key.
- **Corpus and chunk-set removal live in one service.** The admin's `DELETE` endpoints and
  approving a request run the same code, so the two cannot drift.
- **Dependencies:** lucide-react 1.52.0 and jsdom 30.1.2.
- Test methods are named as PascalCase sentences and test classes for the behaviour they cover
  (`CONTRIBUTING.md`).

### Fixed

- **The cached text of a PDF could be cut at its first U+0000, and the document indexed from the
  head of it.** SQLite ends a text value there while the row recorded the full length. A cache row
  is now a hit only when what it reads back is as long as what was written; otherwise the text is
  extracted again, replaced and logged. An upload's repaired text also clears the chunk state of
  every attachment of that blob, so the repaired text is chunked and embedded.
- **U+0000 is removed from every format's text where it is stored**, not only a PDF's, with the
  offsets of its units moved to match. A plain-text upload holding one was otherwise repaired,
  and chunked and embedded again, on every pass.

## 0.6.5 — 2026-10-07

### ⚠️ Upgrading

- One migration, `IndexingIsNotStored`, applied at startup. Data only: a corpus or chunk set
  stored as `indexing` becomes `degraded`, once, and the next pass records what it finds.
  It cannot be undone. Nothing re-chunks or re-embeds.
- Whether a corpus is indexing is read from its jobs and no longer stored
  ([D-37](docs/decisions.md#d-37-indexing-is-read-not-stored)). Everything that reports it
  says the same as before, but a restart no longer marks an interrupted corpus `degraded`:
  it keeps the outcome of its last pass, and the job that was running reads `failed` with
  *Interrupted*. A chunk set is stored `degraded` until its first pass finishes and reads
  `indexing` while that pass is queued or running.
- The skill changes (`dexicon-skill-version: 4`). Running `scripts/install-mcp.ps1` again
  upgrades installed copies. The hooks are unchanged.
- A key can hold a new scope, `configure`, which no existing key has and the key adopted from
  `DEXICON__BOOTSTRAP__TOKEN` never does. `PUT /api/tokens/{id}/scopes` is new. Additive.
- Refused where it was accepted before: a size cap of zero, which indexes nothing, when adding
  a source or setting a corpus default; and a corpus name that matches another's ignoring case,
  contains a colon or a control character, or is longer than 200 characters.

### Added

- **A `configure` scope lets an agent set up what is indexed**
  ([D-36](docs/decisions.md#d-36-a-configure-scope-agents-set-up-what-is-indexed)). Three more
  MCP tools are listed for a key holding it: `list_folders`, `configure_corpus` and
  `configure_source`. With them an agent lists the mounted folders, creates a corpus, changes a
  corpus's description and the filters its sources inherit, and adds or changes a files or
  history source. Nothing over MCP removes a corpus, source, chunk set, document or key. Each
  change goes through the service the UI uses and is logged with the key's name. A narrower
  filter drops what it stops selecting when the refresh runs, as in the UI, and the replies
  say so. `.gitignore` can be pinned on but not turned off over MCP, which is what keeps
  Dexicon's own `.env` out of the index where the workspace root is its checkout.
- **A key's scopes can be changed in place**, on the Access page or with
  `PUT /api/tokens/{id}/scopes`, without issuing another key. A scope removed, or a key
  revoked, is refused from the next request.
- **`index_status` with a corpus named says why files are missing.** Each source shows what it
  reads and its effective filters, with which come from the corpus defaults. A history source
  shows the ref it follows, how far behind its upstream it was, and its newest commit. The
  failed, skipped and empty files of the default chunk set follow, ten per status with the
  recorded reason on one line. Without a corpus named it keeps to counts.

### Changed

- **Corpus and source changes are judged in one service**, which the UI and the agent tools
  both call, so one cannot accept what the other refuses.
- **A corpus change is audited when it is saved**, not after the request returns, so a failure
  in between leaves an entry under the key's name.
- **A chunk set cannot be deleted while a job is working on it** (409). Deleting the row
  turned a job scoped to the set into one for the whole corpus.
- **Dependencies:** vite 8.3.2, vitest and `@vitest/coverage-v8` 5.0.3, lucide-react 1.51.0,
  OllamaSharp 5.5.0, AngleSharp 1.8.3, and `source-map-js` 1.2.2 for GHSA-68fv-2mgg-jv7q.

### Fixed

- **A corpus could stay `indexing`, and be skipped by the scheduled refresh, until a restart.**
  A full data disk refused every write for about four minutes. The jobs in flight could not
  save their outcome, and the corpora they had marked `indexing` stayed so for six hours. A
  job now tries that save up to five times, and since the state is read from the jobs and the
  corpus lease it cannot be left set: a job that stopped stops counting once its lease lapses,
  and the corpus is refreshed again with nothing to repair.
- **A job whose lease claim failed was left `queued` and absorbed every later refresh.** The
  failure was dropped with the corpus's own state, so the row read `queued` with no error,
  `index_refresh` returned that job, and nothing ran it. It is now recorded `failed` with the
  reason. A job that loses its lease while running records its outcome too, and leaves the
  corpus to whoever holds it.
- **A name typed with different capitals or spaces made two corpora one name could reach**, or
  failed on the unique index as a 500. It is now refused as a conflict.

---

## 0.6.4 — 2026-09-30

### ⚠️ Upgrading

- No migrations, and nothing re-chunks or re-embeds.
- A source added from now on, including one named when its corpus is created, follows the
  corpus's `.gitignore` setting and size cap until it sets its own. Sources that already
  exist keep the values they hold: the UI and corpus creation stored both on every source,
  so a corpus default for either reached none of them. To have one follow the corpus, open
  **Edit source** and tick **Corpus default** or **Server default** beside the field.
- `CorpusSummary` gains `configured`: the server's `.gitignore` setting, its size cap, and
  the separate cap for PDF, DOCX, PPTX, EPUB and HTML files. Additive.

### Changed

- **Adding a source asks what to index first.** **Files** or **Commit history** opens the
  dialog, and each shows only its own settings: *Which files* (Include, Exclude,
  .gitignore, Size limit), or *Which commits* and *Each commit's document holds*. It was a
  checkbox after the folder picker that switched half the form's fields out. The add, edit
  and default-filter dialogs share one set of fields. Each filter has a **Corpus default**
  or **Server default** tick naming where its default comes from, and while ticked the
  field shows that value. The size limit says it is for code and text files, and gives the
  separate document limit.

- **A corpus's sources line up in columns**: name, count, settings and buttons, from the
  `sm` breakpoint up. With thirteen sources, each row's buttons sat wherever its text
  ended. A file source's row reads `.gitignore respected · code and text ≤ 64.0 MB`; the
  bare `≤ 64.0 MB` said nothing true about the PDFs on a shelf of books.

- **A run that re-indexed nothing says so.** A refresh over an unchanged tree read
  `Succeeded · 37/37 documents · 0 chunks` on the corpus page; it now reads `Succeeded ·
  no documents re-indexed, 37 checked`.

- **Dependencies:** vite 8.3.1, jsdom 30.1.1, lucide-react 1.48.0, cn 0.4.0,
  Microsoft.Extensions.AI.Abstractions and .OpenAI 10.10.1, coverlet.collector 10.1.0.

### Fixed

- **A corpus created after the page loaded gets live progress.** `/api/events` read which
  corpora the caller can see once per connection, so a new corpus's first index showed
  nothing, and its page never re-read the counts when a run ended: a chunk set that had
  built 102 chunks stayed at "indexing · 0 chunks", and **Promote** offered it as holding
  0. What the caller can see is now read again on every heartbeat and on the first report
  for a corpus outside it, and the newest report of such a corpus is written once it
  becomes visible. A key whose mapping is narrowed stops receiving the corpus it lost
  within a heartbeat, where it used to keep receiving it until it reconnected.

- **The edit dialog's default for a size cap was the source's own value.** A source
  pinned at 64 MB offered "corpus default (64.0 MB)", where following the default gave the
  configured 256 KB.

- **A long source path wraps** instead of widening the corpus page past the window, and an
  uploaded-documents source is named as one rather than described with the file settings
  (`code and text ≤ 2.0 GB`, from its stored cap).

---

## 0.6.3 — 2026-09-26

### ⚠️ Upgrading

- One migration, `GitHistoryTracking`, applied at startup. Widening only: one nullable
  column on `sources`, filled by the next pass over each history source. Nothing re-chunks
  or re-embeds.
- The skill (`dexicon-skill-version: 2`), the SessionStart hook and the hook library
  (`dexicon-hook-version: 2`) change. Running `scripts/install-mcp.ps1` again upgrades
  installed copies. A copy whose version marker was removed is left alone; one edited with
  its marker in place is replaced.
- `install-mcp.ps1` now registers Claude Code at user scope unless `-Scope` is passed. An
  install made under the old default put the skill and hooks in a project's `.claude`,
  which `-Uninstall -Scope project -Project <that repo>` removes, and registered the MCP
  server at Claude Code's local scope, which `claude mcp remove dexicon --scope local`, run
  in that repo, removes.

### Added

- **Choose what a history source follows from the repository's own refs.** The history
  editor's Ref box becomes **Follow**: the checked-out branch, a branch picked from the
  repository's local, remote-tracking and prefetched refs, or another ref typed in for a
  tag or a commit. Local branches say how far they are from their upstream as of the last
  fetch ("52 behind origin/main"), the remote-tracking group says when `git fetch` last
  ran, and a branch that is behind offers its upstream instead. A pick stores the full
  name, so a tag of the same name cannot take its place; a stored short name shows as
  picked as git resolves it, and one that resolves to a tag hiding a branch says so. The
  refs come from `GET /api/workspaces/git?path=&ref=`, which reads refs and FETCH_HEAD's
  time and nothing else: no remote URL and no configuration.

- **A history source's row says how current its ref was.** Each pass records the branch
  the ref resolved to, its upstream and the distance, and when a fetch last ran, in
  `sources.git_tracking`, returned as `SourceSummary.tracking` for the ref it was observed
  for. The row reads `HEAD (main)`, "52 behind origin/main as of the fetch 3d ago" in the
  warning colour, or "fetched 3d ago" for a remote-tracking ref. A read that fails keeps
  the last record and changes nothing else about the pass.

- **Keeping a mounted repository current is the host's job, and docs/04 says how.**
  Dexicon does not fetch, and holds no credential for a remote. "Following a remote
  without Dexicon fetching" covers `git maintenance start`, whose hourly prefetch writes `refs/prefetch/`
  and never moves `origin/main`, and a scheduled `git fetch`, both with the host's own
  login.

### Changed

- **Agents are told to name the corpus that fits.** With several corpora of different
  kinds, a search across all of them lets hits from the corpora that cannot hold the
  answer take the places of the one that can: a question about one project's design,
  asked of five corpora, drew 6 of its top 10 hits from the four that did not hold it.
  The skill has a direct `/dexicon-search` search the one or two corpora whose
  descriptions fit and widen only when that comes back empty or thin; the SessionStart
  hook says the same when more than one corpus is listed; and `search_index`'s `corpus`
  description says so to every MCP client.

- **Claude Code is registered at user scope.** Its project and local scopes are keyed by
  the literal working-directory string, so a server added from one shell could be missing
  from a session started in another. The Access dialog's ready-to-paste command and every
  documented copy end in `--scope user`; the installer defaults to it for anything that
  only touches Claude Code, and honours `-Scope project`, which it used to drop. A
  project-scope `.mcp.json` or `dexicon-hooks.env` holds the key in plain text, and the
  docs and the installer say to keep it out of version control.

- **The header wraps in reading order.** Narrower than about 1,056px, its chips wrapped
  inside the bar into two ragged rows; the nav and then the status group now take rows of
  their own, in the order they are read and tabbed through. A chunk set's description
  wraps beside its buttons instead of pushing them onto a row of their own.

### Fixed

- **Hooks installed into a project read that project's configuration.** The installer
  wrote `dexicon-hooks.env` into the project's `.claude`, and the hooks read
  `~/.claude/dexicon-hooks.env` alone, so they read the user's file or none, and did
  nothing without error. They now read the file beside their `hooks` directory first.

- **Adding a history source when git cannot be asked is a 503 with git's reason.** A
  missing git or a timeout came out as a 500.

- **git runs in the C locale.** Where git has translations, the `--stat` summary line
  that goes into each commit's document was translated. Neither the image's git 2.54.0
  nor Git for Windows 2.31.1 translates, so nothing changes there.

---

## 0.6.2 — 2026-09-25

### ⚠️ Upgrading

- No migrations, and nothing re-chunks or re-embeds.

### Security

- **Signing out ends the session on the server.** The UI cleared its token before the
  sign-out request went out, so the request carried none, the server had nothing to revoke
  and answered 204, and the session stayed usable until it expired. The request now names
  the session it ends. A 401 for a session that is no longer the stored one does not sign
  the page out, so a refusal that arrives late for an old session cannot end a newer one.

### Added

- **A commit limit can keep what it indexed.** `maxCommits` alone is a window: each new
  commit pushes the oldest out of the corpus on the next pass. `keepIndexed`, off by
  default and refused without `maxCommits`, makes the limit a starting point: a commit
  once indexed stays while the ref reaches it and the other settings still select it. A
  source with `keepIndexed` on lists the whole reachable history on every pass. The history editor
  offers it beside a commit limit and warns before a save that turns it off, since every
  held commit past the limit then leaves on the refresh.

- **Each search hit shows its score, and Explain says how it was made**: DBSF over the
  dense and sparse lists for hybrid, cosine similarity for semantic, an IDF-weighted term
  match for keyword. Explain said reciprocal rank fusion for all three, which hybrid
  stopped using in 0.3.0.

### Changed

- **Promote and Revoke ask first.** Each acted on one click. Promote now names the set
  search moves to and the one it leaves, with both models; Revoke says a revoked key cannot
  be restored from the page.

- **A passage marks what the keyword index matched.** The terms are each word of the query
  and the parts of a compound identifier, with the index's term lengths and stopwords, and
  the passage is read token by token the same way. It marked whole query words as
  substrings, so most keyword hits for an identifier had nothing marked, and a part could be
  marked inside an unrelated word. Common words the query has on their own are still left
  unmarked.

- **Opening a hit marks all of it, wherever it is.** The viewer marked only the first line,
  and loaded only the first 400,000 characters of a file, so a hit further into a book was
  neither marked nor scrolled to. It now reads on until the hit's last line is in.

- Chunk sizes on Documents carry their units, Access shows one badge per scope, an empty
  status tab says "No failed files", and an inherited filter field is named on its line.
  docs/08 describes the Search screen as it is; it listed controls the page never had.

### Fixed

- **Live progress keeps arriving on a page left open.** The progress stream lost one event
  for every 20-second idle ping it had sent, so a page open for 20 minutes lost the next 60
  or so: bars froze and a finished refresh never reloaded the corpus. The connection stayed
  open, so nothing reconnected.

- **Deleting a corpus counts every chunk set it deletes.** It gave the default set's count.

- **The corpus page no longer says "Run a refresh" while its files load.** It drew the
  page with an empty list for one round trip on every visit. The corpus now also draws when
  the file list fails, and a listing that answers after a newer one no longer replaces it.

- **A source can be added at the workspace root.** Its path is empty and the submit was
  disabled for an empty path, so the coverage notice's button for a gap at the root opened
  a form that could not be sent. A file source there now warns that it takes everything no
  deeper source claims.

- "1 chunk", not "1 chunks", and the chunk-set summary's accessible name has spaces
  between its parts.

---

## 0.6.1 — 2026-09-24

### ⚠️ Upgrading

- One migration, `GitHistoryNewestCommit`, applied at startup. Widening only: two nullable
  columns on `sources`, filled by the next pass over each history source.

### Added

- **A history source shows where its ref had got to.** Each pass records the newest commit
  it found, and the source's row reads `newest 9d2ef06, 3d ago`, with the full sha and date
  on hover; `SourceSummary.newestCommit` carries both. A source following `HEAD` in a
  checkout whose local branch nobody pulled indexed the same 174 commits for three days
  while `origin/main` gained 52, with every count on screen correct and nothing to say the
  history had stopped. It records where the ref points, not how far indexing got, which
  the counts and the source's state report. An inventory that fails leaves the last
  record; one whose settings select no commits clears it.

- **A history source's settings can be edited.** Its row had no editor, so changing the
  ref meant the API, or removing the source and re-reading every commit. The editor holds
  the ref, the message, stat and diff with its cap, merges, a commit limit, a date and the
  include paths, and the add dialog now shows the same fields from the same component, so
  a ref such as `origin/main` can be chosen when the source is added. The editor says
  which kind of change it is about to save: the ref, limit, date and merges choose which
  commits are indexed and keep the documents already there, while the message, stat, diff
  and paths change every document and re-read the history.

### Changed

- **History settings git cannot be asked with are refused when a source is added or
  edited.** A malformed ref, a commit limit below one or a diff cap past the read ceiling
  was stored as sent, answered 200, and found on the next pass as the source being
  unavailable. It is now a 400 carrying the same reason the inventory gives, and the
  add and edit dialogs show it, staying open. None of the checks runs git; a well-formed ref that names
  nothing still shows on the corpus after the refresh.

### Fixed

- **A dialog shows its own failures.** Eleven dialogs sent a failure to the page's error
  banner, which sits under the dialog's overlay and inside the part of the page Radix
  hides from assistive tech, so a refused save left the dialog open with nothing in it to
  say why. Measured with New corpus and a name already taken: the 409's message rendered
  behind the overlay. The file and extracted-text viewers, on a load that failed, went on
  saying "Reading…" for ever. Each now shows the server's message at its top, scrolled
  into view if the dialog had scrolled past it, and stays open. A test that parses the
  source holds every dialog to it.

- **A source at the workspace root has a name.** Its path is empty, and `rootPath ?? kind`
  passed the empty string through, so the row showed no name and its buttons were
  labelled "Remove source " with nothing after it. It is now `workspace root`.

---

## 0.6.0 — 2026-09-23

### ⚠️ Upgrading

- Three migrations, applied at startup, all widening: `CorpusLease` adds two nullable
  columns to `corpora`, `ExtractedTextPerFile` adds the `file_texts` table and a nullable
  column to `file_chunk_states`, and `GitHistorySource` adds a nullable column to
  `sources`.

- The chunker version moves 7 to 8, so **every file re-chunks and re-embeds on the next
  index run**. Existing chunk sets keep their size and overlap; the 256-token default
  applies to corpora created after the upgrade.

- The catalogue now holds the extracted text of every document on a mount. On one
  deployment, 1,996 documents added 526 MB, most of a 554 MB catalogue. Plain text and code
  are not stored.

- Files can leave the index on the first refresh. A file reached only through a symbolic
  link or junction is no longer read, and `.git/info/exclude` and ignore files in
  subdirectories now apply. A source whose path passes through a link is refused when added,
  and an existing one reports its corpus unavailable with the reason.

- `docker-compose.yml` gains `OLLAMA_NUM_PARALLEL` and seven indexing settings, each with a
  default, so an existing `.env` needs nothing. A deployment running its own compose file
  should take the new one: without `OLLAMA_NUM_PARALLEL`, Ollama admits one request at a
  time.

### Added

- **A repository's history is a source.** Point a source at a folder holding a `.git` and
  tick "index its history", and every commit becomes a searchable document laid out the
  way `git show` lays one out. A repository whose files and history are both wanted takes
  two sources over the same root: a commit and a file are different units, and one source
  meaning both would mix 27,000 files with 5,000 commits under one set of counts.

  What each document holds is per source, because a repository whose commit messages are
  the record wants different settings from one where the diff is: the message, the stat,
  the patch, whether merges count, a cap on the patch per commit, and the ref, count or
  date that bounds the walk. The source's include globs become git pathspecs, so they mean
  whose history and narrow the diff at the same time.

  The patch is off by default and the stat is on. Measured over 201 commits of this
  repository: with patches the history is 5.99 MB and the median commit 11,393 characters;
  with the message and the stat it is 449 KB and the median 1,939, which fits in one chunk.
  A patch over the limit is reported in UTF-8 bytes rather than cut, because a diff
  truncated mid-hunk reads as a complete change that did something else.

  A refresh over a tip that has not moved reads nothing. The inventory is a `git log` of
  shas and dates; everything else is fetched only for commits the catalogue does not hold. A
  commit cannot change, so its fingerprint is its sha and what the settings say a document
  contains, which is knowable without asking git for the body. 77ms to enumerate 201
  commits against 1,069ms to read all of them with their patches.

  The image now carries `git`. See [D-34](docs/decisions.md).

- **Discovery is its own pass, on its own lane.** A corpus added while another was indexing
  read as empty: its job sat behind a reindex of ~1,800 PDFs on a queue that ran one job
  at a time, and nothing said so. A sweep now walks a corpus, applies its filters and
  shadowing, and records what is there, without extracting, chunking or embedding any of
  it. Statting that library takes about two seconds against 773ms to extract one ordinary
  PDF from it, so the cheap half no longer waits for the expensive one.

  It runs when a source is added, and on demand at `POST /api/corpora/{name}/sweep`. A
  corpus reports what it found as `pendingCount`, beside the file count rather than folded
  into it, since that one counts what is searchable.

  The sweep only ever adds. Removing a vanished file means removing its vectors from every
  set's collection, and the shared row only once the last set has let go, which a sweep
  cannot do; indexing remains the only pass that removes anything. There is no exemption
  for rows that look empty either, because `Pending` is not evidence that a file has no
  vectors: the upsert runs before the status is written. See [D-32](docs/decisions.md).

- **A corpus lease, so the two lanes exclude each other.** Taken as one conditional update
  whose row count is the answer, because reading the corpus state cannot exclude anything:
  it is set inside the indexer once a job is already running, leaving a gap for the other
  pass to start in. The expiry is renewed while the holder works rather than set to a guess
  at how long the work takes, so nothing has to predict that indexing a library runs for
  hours, while a holder that dies stops renewing and the corpus falls free.

- **Extracted text for files on a mount is cached, as it already was for uploads.** A
  refresh over a tree nothing had touched still re-opened and re-parsed every PDF in it,
  and threw the text away again after chunking. The staleness check could not prevent it:
  the fingerprint it compares is a hash of the *extracted* text, so deciding a file was
  unchanged meant extracting it first. `file_texts` is keyed on a hash of the file's own
  bytes instead, which is computable without the work it exists to avoid.

  Uploads have had this since `blob_texts`, and the new table follows it: same columns,
  an `ExtractorVersions.Current` gate so an extractor fix reaches files indexed before it,
  and "produced no text" cached with its reason so a scanned PDF is not re-parsed on every
  pass forever. Two corpora indexing the same file share one row. Plain text and code are
  not cached, since reading the file is the extraction.

  Keyed on the extractor as well as the bytes, because which extractor runs is decided by
  extension and DOCX, PPTX and EPUB are all zip containers a rename moves between. Both
  come from one open, so the bytes hashed are the bytes parsed.

  This is also the first place a workspace document exists whole. Chunks carry their own
  text and nothing else did, so the content survived only as pieces.

- **Reading one file returns the document, not its chunks glued back together.** The file
  viewer, `GET /api/corpora/{name}/file` and the `dexicon://corpus/{name}/file/{path}` MCP
  resource all reconstructed a file by stitching its stored chunk payloads and marking the
  lines they could not account for, because those payloads were the only copy of the text.
  They now read `blob_texts` or `file_texts`, which cannot have holes and does not vary by
  which chunk set is being looked at. The response says which of the three it used.

  The stitch remains for a code file on a mount, where no text is stored because reading
  the file is the extraction.

  Reaching the document needs the hash recorded: `file_chunk_states.source_sha256` holds
  the bytes each set last read a file from, so `file_texts` can be looked up by path.
  Without it the cache saves the indexer work and gives a reader nothing. Per set, not per
  file, because a job can target one set while the others keep serving, and each set
  should be handed the text its own chunks were cut from. Written by the next index pass
  over the file, including the pass that skips it as unchanged; until then that file
  reports no document and falls back to the stitch.

  A file with no chunks now says which of the two it is. "Indexed, and the format yielded
  nothing" was reported as "no indexed file at that path", which sends the reader to check
  a path that is right.

- **`get_context` windows the document, not the chunks around the line.** It selected the
  chunks overlapping the requested range and stitched them, so the passage was bounded by
  chunk edges and could carry a gap marker where the index was missing lines. It now takes
  the range out of the extracted text, which has neither. A path two sources share still
  goes the old way, with the warning that says which file it chose.

### Changed

- **Links are not followed.** A symbolic link or junction in a source is listed as skipped
  ("a link; links are not followed") rather than read or entered, and a source path that
  passes through one is refused. On Linux, a link whose target used `..` after another
  link (`link -> alias/../dir`) read files from outside the workspace, through the walk and
  through a source rooted at it. A link back to the root indexed a tree 41 times over.

  The directory a link points at is still indexed under its own path wherever a source
  covers it. A `.gitignore` that is a link is not applied, which is what git does. Measured
  on one deployment's workspace, 218 links, all to files and none to directories. See
  [D-35](docs/decisions.md#d-35-links-are-not-followed).

- **The file list pages, filters and sorts on the server.** Disclosing that a list was
  truncated was the first fix and the wrong one: a client can only filter and order the
  rows it fetched, so on a corpus larger than one page a name that IS in the corpus still
  came back as no match.

  `GET /api/corpora/{name}/files` gains `name` and `sort` beside the `status`, `limit` and
  `offset` it already had, and the page steps through with Previous and Next rather than
  stopping at a cap. `sort` takes `path`, `size`, `chunks` or `status`, each on a second
  key, because every one of those has ties in a real corpus and paging an unstable order
  repeats one row and skips another.

  The name is a plain substring matched without case, with `%` and `_` escaped: they are
  characters a caller typed, and unescaped the first matches every file and reads as the
  filter doing nothing.

- **The Files list shows every file, and says so when it cannot.** A 190-file corpus
  showed 100 rows with nothing indicating the rest existed, so a file added that morning
  was indexed, searchable, returned by the API, and absent from the screen.

  Three limits disagreed. `GET /api/corpora/{name}/files` pages at 100 when asked for no
  limit, and the web client asked for none. The list renders at most 300 of what it
  holds. The notice fired above 300 of the FETCHED rows, which could not happen, because
  only 100 ever arrived — a guard that cannot fire is the same as no guard.

  The page now asks for the endpoint's maximum and states what it is showing against the
  `total` the response has carried all along, including that the name filter only
  searches the rows it loaded.

- **Several corpora index at once.** The queue had one reader for the life of the
  process, so a corpus that takes hours owned the machine: measured on a 1,834-file PDF
  library, 6 files and 6,113 chunks in five minutes, which is 13.7 hours for the rest of
  it, and a sixteen-file corpus queued behind that waited all of them. There is one
  worker per `DEXICON_INDEXING_MAXCONCURRENTCORPORA` (default 4), each with its own
  catalogue connection.

  Two jobs on ONE corpus are still excluded, by the lease rather than by the queue, which
  is where that exclusion belongs. The scheduler below does not hand out work for a corpus
  that already has some running, so a worker never waits on another worker.

- **One queue for every kind of background work, with a concurrency per kind.** Sweeps ran
  on their own queue with their own reader, so the two sets of limits could not see each
  other, and a job whose corpus was busy was taken, refused by the lease and put back on a
  fifteen-second timer. Retrying a scheduling decision is how a worker comes to hold a slot
  for work that cannot run.

  There is now one queue and one pool. An item carries its type, its corpus and the key its
  handler needs, and dispatch has one rule: take the first pending item whose type has a
  free slot and whose corpus has nothing running. A corpus busy in this process is skipped
  rather than attempted, and an item that is not eligible costs nothing to leave where it
  is. A corpus held by ANOTHER process stays on the timer: the lease is the only thing that
  can see that hold, so the only way to learn of it is to be refused.

  Each type has its own limit, because the work is not comparable: `MAXCONCURRENTSWEEPS`
  (2) for walking a tree, `MAXCONCURRENTCORPORA` (4) for an incremental pass where most
  files are unchanged, and `MAXCONCURRENTREBUILDS` (1) for a pass that re-embeds everything
  it walks. Adding a kind of work is an enum value and a limit beside it.

  Fairness comes out of the corpus rule rather than a rotation: a corpus with five queued
  jobs runs one, its second is ineligible while the first holds the corpus, and the next
  corpus is taken instead. Measured with all four corpora queued at once against 7 slots,
  all four finished, the peak was 2 running together and none was starved.

  **A source added while a job was queued is walked by that job.** Queuing a refresh for
  a corpus that already has one pending returns the pending job, which is a promise that
  it covers what the caller asked for. The pass read its source list before it took the
  lease and before the row said `Running`, so a source added in that window was never
  walked and the request that added it was reported as covered by a pass that could not
  have seen it. The sources are read after the claim, where nothing can coalesce onto the
  job any more.

  A sweep refused the lease comes back the same way a deferred index job does. It did
  not: the pool discarded the sweep's result and only ever re-queued jobs, so a sweep lost
  to another process's hold was lost outright. A sweep for a corpus that no longer exists
  is terminal instead of retried, which is why the two are separate outcomes rather than
  one "skipped" flag.

  A slot is released by ticket. `TryTake` hands out a lease and `Completed` takes it back,
  so a release that arrives late finds nothing to free: the same key may legitimately be
  queued again while the first is running, and keying the release on it would free the
  replacement's slot. See [D-33](docs/decisions.md).

- **The embedding concurrency limit describes the endpoint, not the caller.** It was a
  semaphore constructed inside each call, so it bounded one embed and nothing else: with
  two corpora indexing at once, `DEXICON_EMBEDDING_MAXCONCURRENCY=4` would have sent
  eight. It is now counted per provider across every job, so raising the number of
  concurrent corpora does not multiply the load on Ollama, and a corpus indexing alone
  still gets all of it.

  Per provider rather than globally, because the number describes an endpoint: a local
  Ollama admitting four sequences says nothing about what a hosted deployment will take.

- **One corpus indexing alone uses the whole extraction budget.** A job read one file at
  a time, so the shared parsing limit only ever did anything when several corpora were
  indexing together. A source's files are now read concurrently and recorded one at a
  time: reading is the slow half and needs nothing shared, recording touches the pass's
  catalogue connection, its dictionaries and its counters, and is not what makes indexing
  slow.

  Order is no longer the walk's order. Nothing depended on it — every file's outcome is
  its own row — but a job's log now interleaves files.

- **Extraction is bounded across jobs.** `DEXICON_INDEXING_MAXCONCURRENTEXTRACTIONS`
  (default 4) caps how many files are being parsed at once. Parsing is CPU-bound, so the
  limit is the machine's rather than a corpus's; the permit is taken after the extracted
  text cache has been consulted, so a cache hit is not queued behind other corpora's
  parsing.

- **A new corpus is chunked at 256 tokens rather than 768.** Measured, not chosen:
  scored on whether the text handed back contains the answer rather than on which file
  ranked first, 256-token chunks answered 0.527 of 55 questions against 0.291 for 768 at a
  1,500-character budget, converging at 6,000 (0.600 against 0.582). The retrieval sweep
  found this twice before and set it aside, because a file split finer has more chances to
  land one chunk in the top ten and that flatters a file-rank metric. It is only flattery
  if the chunk is what the caller receives.

  **This costs no reindex.** An existing chunk set stores its own size, so the default
  applies to newly created corpora only; add a set on the new size, or rebuild, to apply it
  to content already indexed. Overlap moves with it to 32, the same eighth of the chunk the
  old default was, so the size changed and the ratio did not. Both are now settable:
  `DEXICON_INDEXING_CHUNKSIZE` and `DEXICON_INDEXING_CHUNKOVERLAP` in `.env`, which
  compose maps onto the `DEXICON__INDEXING__CHUNKSIZE` and
  `DEXICON__INDEXING__CHUNKOVERLAP` the app binds. A deployment not using compose sets
  the double-underscore form directly.

  See [D-31](docs/decisions.md#d-31-a-chunk-is-an-index-entry-and-the-model-decides-how-big-it-can-be)
  and its amendment.

- **Adding a chunk set honours the configured defaults.** Size, overlap and boundary mode
  fell back to a literal `768`/`100`/`language-aware` when the corpus had no set to inherit
  from, so `DEXICON__INDEXING__CHUNKSIZE` decided the shape of a new corpus and nothing
  about a set added to one.

- **A chunk too long for the model is split, not truncated.** The provider is asked not to
  truncate, so it refuses an over-long input. That refusal used to be answered by embedding
  the chunk truncated: a vector for the opening of the chunk, stored under the whole
  chunk's id, so its tail was unreachable by meaning and nothing downstream could tell. One
  index run produced 212 of those across 74 files.

  The refusal is now reported to the indexer, which halves the batch to find the chunk
  responsible and splits that chunk in two, repeating until the model accepts what it is
  given. A line boundary is preferred; a word boundary and then the midpoint are used where
  there is no line to cut on, which is what a minified file or a PDF page extracted as one
  line looks like. No vector is stored for less text than its chunk claims.

- **Per-file token density measurement is gone.** `TextDensity` embedded three
  3,000-character windows per file to estimate a characters-per-token ratio, about six
  seconds a file, to predict what the refusal states exactly for about 350 ms. The refusal
  is flat in input size, so rejecting a whole book costs less than embedding one chunk of
  it. Chunk sizing now uses the set's configured size, and the refusal corrects it.

  See [D-31](docs/decisions.md#d-31-a-chunk-is-an-index-entry-and-the-model-decides-how-big-it-can-be).

- **The chunking version goes to 8, so every corpus re-chunks once.** The per-file ratio
  narrowed a file's cut but was computed after the staleness key and never entered it, so
  removing it changed what a file produces while leaving the key identical. Files measured
  denser than their model's average, which was most of them, would otherwise have been
  skipped as unchanged and kept chunks no code path can produce.

- **The catalogue's journal mode and busy timeout are set by Dexicon, not inherited from
  whatever the database file carries.** Neither was established anywhere: a catalogue
  created by the connection string reports `journal_mode=delete` and `busy_timeout=0`,
  while a long-lived one is in WAL because journal mode is persistent in the file. A fresh
  install and an existing one therefore behaved differently under concurrent access, with
  nothing in the code to say which you had. WAL is now asked for explicitly and checked; if
  the filesystem refuses it, which happens on network shares, that is logged rather than
  passing as success.

  `Cache=Shared` is gone with it. It arrived with the first walking skeleton and nothing
  depended on it, and it decides how a blocked write fails: measured against a lock held
  longer than the caller would wait, a shared-cache connection fails with `SQLITE_LOCKED`,
  which no busy timeout can serve, where a private-cache one fails with `SQLITE_BUSY`,
  which one can. Ordinary contention is unaffected either way, since a lock held for 500ms
  is waited out in about 600ms.

  Prerequisite for [D-32](docs/decisions.md). `DEXICON__STORAGE__BUSYTIMEOUTSECONDS`,
  default 30, matching the provider's own command timeout so neither gives up first.

- **Ollama is told how many requests to admit at once.** `OLLAMA_NUM_PARALLEL` was not
  settable anywhere: not in `docker-compose.yml`, not in `.env.example`. Unset, Ollama
  admits one request and the embedder waits between them. Measured A/B/A/B against a
  running index, from the runner's own slot log: 49.8% and 50.4% busy unset, against
  78.0% and 80.3% at 4 — about 63% more embed calls in the same window.

  Not parallel decoding. The runner reports `n_seq_max = 1` either way, because Ollama
  pins an embedding model to one sequence, so this costs no VRAM and leaves the
  2,048-token context per request alone. It removes the gap between requests, which
  matters because one embed averages 25-27 ms. Defaults to 4, matching
  `DEXICON_EMBEDDING_MAXCONCURRENCY`, since sending more than Ollama admits only queues
  the difference.

- **The walk skips excluded directories instead of reading them.** It descended into every
  directory and filtered the files afterwards, so `.git`, `node_modules` and a database's
  data directory were enumerated in full and then discarded. On the repository that
  prompted this, 240,704 files were stat'd to keep 27,001; the walk now takes 13.9s where
  it took 99.4s, for an identical result on both counts. Indexing gains the same, because
  it shares the walk with discovery.

  Conditional on negation, and deliberately conservative about it. A rule set that
  re-includes something beneath an excluded directory makes skipping that directory a
  silent loss rather than an optimisation: the same repository keeps `!.vscode/launch.json`
  under an always-excluded `.vscode/`. A directory is skipped only where no negation can
  reach into it, so one narrow exception does not disable pruning for its siblings.

- **A rejected credential says which caller, not just which path.** The line was the path
  and nothing else, so a browser tab left open on an expired session and someone working
  through a list of guesses wrote the identical warning, and a log full of them answered
  neither how many callers there were nor whether it was always the same one. Found on a
  live instance: two clients polling `/api/jobs` about a minute apart, both refused, with
  no way to tell what either of them was.

  It now carries the remote address, the caller's user agent and eight hex characters of a
  SHA-256 of what was presented. The digest is 32 bits deliberately: wide enough to
  recognise one caller repeating, narrow enough that it confirms no guess for anyone
  reading the logs. The user agent is the one field an unauthenticated caller writes, so
  it is capped at 120 characters and goes in as a property, which the console template
  escapes as it already does the path.

- **An ignore file in a subdirectory is read.** Only the root's `.gitignore` and
  `.dexiconignore` applied, so a file excluded two levels down was indexed. A nested file's
  patterns are anchored to its own directory, and a deeper file outranks a shallower one,
  as in git. A source's `exclude_globs` still outrank all of them. An ignore file inside a
  directory that is already excluded is not read, which is also git's rule. The walk costs
  the same: 1,445 to 1,489 ms on a 10,021-file tree, against 1,462 to 1,484 ms before.

- **Chunk sets sit under the corpus summary, collapsed to one line.** They were below the
  file list: 1,082 px down on a 16-file corpus, and 5,286 px, 5.8 screens, on one listing
  100 of 1,834 files. The collapsed line names the set search uses, with its model,
  dimensions, chunk size, overlap and chunk count, and any set that is building, pending
  or failed appears beside it. Whether the section is open is remembered per browser.

- **Full reindex says what it is about to re-embed.** It queued on the click, one button
  from Refresh. The dialog now gives the number of chunks the catalogue holds, summed
  across chunk sets because the job runs every set, and each set's model, size and
  overlap. It says search keeps working while it runs, offers Refresh in its place, and
  points to Chunk sets for a change of embedding model, which needs a new set rather than
  a reindex.

- **The Jobs list shows the runs that did something.** Routine refreshes were collapsed in
  the client, which can only collapse what it fetched: of the last 200 jobs on one
  instance, spanning 449 minutes, 48 did real work and none of them was among the most
  recent thirty. `GET /api/jobs?activity=true` drops quiet runs in the query, and a failed
  or degraded run is never counted as quiet. "Show routine refreshes" asks for all of
  them. The list polls every 30 seconds at idle, where it polled every 4 throughout, and
  every 4 while a job runs.

### Fixed

- **A git-history source's `since` is 00:00 UTC on that date.** It was passed to git as a
  bare date, which git reads as that date at the current time of day in its own zone. The
  boundary moved with every refresh: measured at 08:56 UTC, `since: 2026-01-02` left out
  that day's commits from 00:30 and 06:00, so commits dropped out of the inventory as the
  day went on and came back after midnight.

- **Points the catalogue has no row for are removed.** An interrupted pass can store a
  file's vectors before its row, and if a filter then takes the file out of scope nothing
  looks at that path again, so its chunks stayed searchable. Each pass now deletes the
  points in its chunk set and source for any path with no catalogue row, before it writes
  anything. A comparison of one live index against its catalogue found 11 such points, for
  one path, among 217,157.

- **A file a nested source skips is reported once.** With sources at `outer` and
  `outer/inner`, a file `inner` skipped was also reported by `outer`, so it was counted
  twice and listed as two files. The first refresh after upgrading removes the duplicate
  rows.

- **A degraded job keeps every reason.** `job.Error` held one reason and each new one
  replaced it, so a job with two missing sources named one of them, and a missing source
  was hidden by a later embedding failure. Reasons are now joined as sentences, each once.
  An unreachable source also outranks failed embeddings in the corpus state, which reads
  `unavailable` rather than `degraded`.

- **Closing a dialog returns focus to what opened it.** Focus went to the page body, so a
  keyboard user started again from the top of the page after every dialog. All sixteen
  dialogs share the fix, including one opened from a button that the same update removes.

- **`.git/info/exclude` is honoured, and a worktree's `.git` file is not indexed.** Git's
  per-clone ignore file is where `git worktree`, and tools that make worktrees inside a
  checkout, record them, so their copies were indexed and search returned documents at
  older commits. Reported on a checkout with four worktrees: 22,004 files walked for 5,463
  tracked. It is read when `use_gitignore` is on, before `.gitignore`, which outranks it.
  Separately, `.git/` in the always-excluded list matched directories only, so the `.git`
  file in a linked worktree or submodule was indexed, and it holds an absolute host path.

- **`search_index` takes one corpus name as well as a list.** `"corpus": "docs"` failed
  while the arguments were bound, before the tool ran, and the caller saw only "An error
  occurred invoking 'search_index'." Every other filter on the tool is a scalar, so it is
  the form a client reaches for. The advertised schema is unchanged, and a value that is
  neither a name nor a list of names is refused with a message that says so.

- **Adding a source checks the request before starting git.** A request with a bad path
  and a setting that cannot apply was answered about the path, after a git process had
  been started to probe it, and the setting was reported only on the resend. Both checks
  that need no git now run first.

- **git being unavailable makes the source unavailable rather than failing the job.** The
  repository probe ran outside the handler that the enumeration after it ran inside, so a
  missing `git` binary or a timeout failed the whole job from one call and marked the
  source unavailable from the other.

- **A caller's own text is made safe before it is logged.** A request path arrives
  URL-decoded, so `%0A` in one was a newline in the rejection line, and the user agent and
  a key's name are also set by the caller. Control characters in all three are replaced
  with U+FFFD before logging, where the console template's escaping had been the only
  guard. Closes CodeQL alert `cs/log-forging`.

- **A file that fails to read keeps its size.** It was recorded as 0 bytes although the
  walk had measured it, so the largest files in a corpus, the likeliest to fail, showed as
  empty. Observed: 8 failed files at `sizeBytes: 0`, one of them 71,303,168 bytes. A file
  skipped for exceeding the size cap records its size as well.

- **`POST /api/context` reads its passage from the document, as `get_context` does.** It
  joined the chunks either side of the hit, so text the chunker did not keep, such as a
  heading a boundary rule skipped, was missing from a passage that read as continuous.
  The chunks still decide where the window is, so `neighbours` keeps its meaning. Code and
  plain text on a mount, which have no stored document, are read from the chunks as
  before.

- **Every file sort ends on a unique key.** Three of the four ended on the path, which two
  overlapping sources can both hold, so paging could repeat one file and skip another.
  Measured on one corpus: 6 rows the size sort could not separate. All four now end on the
  file id.

- **A source still being walked says so.** A folder mid-walk showed "no files" in the
  warning colour and then climbed to its real count. It now reads "counting…", or "22 so
  far", while the walk runs. A source that finishes with nothing still shows the warning,
  since that is how a mistyped path appears.

- **Turning a page of the file list no longer loses it to the filter's timer.** The name
  filter waits 250ms before it queries, and the pause was armed by the first render and by
  any keystroke, then reset the offset when it fired whether or not the query had changed.
  A page turned inside that window went back to the first one, with nothing on screen
  saying why, and a trailing space in the filter box was enough to do it.

  The pause is armed only when the typed value differs from the one in force. This is also
  what made the paging test fail on a slow runner: the click landed before the timer armed
  at mount, and the reset arrived between the click and the assertion.

- **A file the catalogue records with no chunks no longer keeps the vectors it had.** Four
  early exits wrote a zero-chunk row and returned before the success path's delete:
  extraction producing nothing, the chunker producing nothing, the walk excluding the file,
  and the same empty case for an uploaded document. The reconcile pass only removes files a
  walk stopped seeing, and all four leave the file in that walk, so nothing collected them.

  The stale vectors stayed searchable while the row reported zero chunks, so a hit pointed
  at text the file no longer contains and the Files list gave no way to tell. Measured on
  the index this was found in: 8 files holding 1,243 points between them, one of them 792.

  The delete is unconditional rather than conditional on the recorded count, which is what
  lets an existing deployment repair itself — where the two disagree, the count is the
  thing that is wrong. A delete that fails no longer writes a settled outcome over live
  chunks: the empty branches record `Failed`, and an excluded file keeps its chunk count as
  the only remaining record that those chunks exist. Both are retried next refresh.

- **A job's counters add up to its total.** `FilesTotal` counted only the files a source
  owns, while `FilesSkipped` also counts everything the walk excluded — binaries, oversize
  files, zero-byte files, unreadable ones — which never entered the total. A completed
  refresh reported 27,011 total against 27,031 skipped, and any progress reading
  `(done + skipped + failed) / total` went past 1.0.

  `FilesTotal` now means every file the pass will record, which is also the number the
  Files list shows for the corpus, so the two agree. Shadowing applies to the owned term
  only, so a file an exclusion catches under a nested source is counted by every source
  above it — in both terms, which is what keeps the invariant.

- **A file cannot be recorded as indexed while its vectors are missing.** The success path
  deletes a file's vectors before embedding the replacements and writes its row only after.
  A pass that died in between — a restart, a lost lease, a cancel — left a row reading
  `Indexed`, with a hash and a chunk count, over vectors that were already gone. The hash
  still matched, so the staleness check short-circuited the file on every later refresh: it
  was unsearchable, reported healthy, and no refresh would ever repair it. Found on a
  1,834-file corpus as 3 files short by 13,016 points, two of them reporting thousands of
  chunks while holding none.

  The row is now claimed before the delete and the claim made durable, so the same
  interruption leaves the file looking stale and the next pass indexes it. The two records
  are also compared: at the start of each source's pass, per-file point counts come back in
  one call and any file whose recorded count is not backed has its hash cleared, which the
  existing staleness check acts on. Both apply to workspace sources and to uploads.

  The comparison only ever clears a hash — it deletes nothing and writes no count — and is
  skipped entirely when the count cannot be read or comes back at its cap, because absent
  and zero are the same shape in that answer. `chunk_set_id` gains the payload index that
  every per-file filter already needed.

- **A cut context block kept the chunk before the hit, not the hit.** A block too large
  for the remaining budget is reduced to one piece; it took the lowest chunk index, which
  with `neighbours` is the chunk furthest before the match. A top hit at lines 122-165 came
  back as lines 1-30. Measured over 55 queries at a 1,500-character budget, the matched
  line was absent from 43 at two neighbours and from none at zero; afterwards it is absent
  from none at any width, and neighbours score what no neighbours scores.

  Nothing failed and the budget was full, which is why it lasted. It is the failure
  [05](docs/05-search.md) records for the search window — head truncation loses the answer
  — one layer up. Selection and rendering each chose a piece independently, so both were
  corrected: otherwise a block admitted on one chunk's behaviour could be cut on another's
  and vanish after the budget had been spent on it.

- **Context expansion reads the chunk set the caller asked for.** `get_context` and
  `POST /api/context` re-resolve the scope to find the collection a file's chunks live in,
  and they resolved the hits' corpus ids, which drops the `corpus:set` qualification. A
  bare corpus resolves to its default set, so asking for `books:fine` with `neighbours`
  above zero read its neighbours out of `books` instead.

  Nothing failed, which is why it went unnoticed: a chunk index means different things in
  two chunkings, so the window either pulled unrelated text or missed the hit's own index
  and fell back to the hit alone, which reads as expansion doing nothing. It bites in the
  case chunk sets exist for ([D-21](docs/decisions.md)) — a replacement backfilling on a
  new model while the live set keeps serving — where context for the set being evaluated
  came from the other one.

- **A split chunk is numbered in file order.** `ChunkIndex` is the ordering and neighbour
  key, not only part of the point identity: `ContextService` selects neighbours by the
  distance between indices, and four sites order by it. A split took the next index above
  every chunk in the file, which sorted the tail to the end of its own document and put it
  outside its own neighbourhood. Chunks are now numbered as they are written.

- **A split on a line no longer loses that line.** The head claimed the line the tail
  opens, and `Passage.Stitch` drops the lines a chunk shares with the one before it, so
  the tail's first line was missing from every assembled passage. A cut inside a line
  still leaves both halves on it, because that is where they are.

- **Each half keeps only the symbols it holds.** `symbols` is an exact filter, so copying
  the parent's list made a search for a symbol declared at the top of a chunk return its
  bottom as well.

- **A file's chunk count is what was stored.** It was the pre-split list, so a file that
  split reported fewer chunks in the UI than Qdrant held.

- **Heading context reaches a stored vector.** `EmbedText` was never copied out of the
  chunker into an indexed chunk, so a set with heading context embedded plain content and
  the setting did nothing. Longstanding, found reviewing the split path, which re-applies
  a prefix that was always empty.

- **A refusal reaches the code that already handled an embed not happening.**
  `EmbeddingInputTooLongException` was a sibling of `EmbeddingUnavailableException`, and
  three callers written against the base type silently stopped covering the refusal:
  search returned 500 on an over-long query instead of falling back to keyword, the model
  probe aborted on exactly the models that refuse rather than truncate, and the indexer
  failed the whole job instead of skipping a file whose chunk could not be divided. It is
  a subtype now, caught ahead of the base by anyone who can act on the difference.

- **A split on a line no longer inserts a blank one.** A chunk's content holds its lines
  newline-separated and never newline-terminated: measured over the chunker, no piece
  begins or ends with one, and `Passage.Stitch` supplies the terminator. Keeping the
  separator on the head made that chunk the only one carrying its own, which stitched as a
  blank line numbered the same as the tail's first real line. The separator now belongs to
  neither half, and a round-trip through `Stitch` holds it.

- **A truncated PDF is refused instead of being searched byte by byte.** A conforming PDF
  ends with `%%EOF`. One cut short by an interrupted download does not, and has no
  cross-reference table, so PdfPig rebuilds one by scanning the file backwards for object
  markers, re-reading a 4 KB block to advance a single byte. Over a bind mount each of
  those is a round trip: measured at about 6,000 a second against a 68 MiB file, which is
  3.3 hours for that file alone with the index job and its queue stopped behind it.

  The last 4 KB is now checked for the trailer, `startxref` and `%%EOF`, before the file
  is opened. The same file is refused in 2 ms and recorded as failed with its size. Both
  keywords rather than the marker alone, because those five bytes can appear inside a
  stream or a comment: run over the 1,983 PDFs to hand, the check rejects exactly the two
  truncated downloads and not one other file carries `%%EOF` without `startxref`. An
  84 MB PDF that is intact still extracts, in 13 s.

- **Extraction has a time budget, so one file can no longer hold a corpus.** `Extract` is
  synchronous and the libraries beneath it take no cancellation token, so an index job's
  own token could not interrupt one. A single file held a corpus for over two hours with
  two refresh jobs queued behind it, and only restarting the container ended it.

  Reads now pass through a deadline and throw once it is reached, so the stack unwinds and
  the thread is returned rather than left running until the process ends. The file is
  recorded as failed with no content hash, so a later refresh retries it. Set by
  `DEXICON_INDEXING_EXTRACTIONTIMEOUTSECONDS`, default 300, 0 to disable.

  The clock is read between operations on the file, so this bounds a file that keeps
  reading rather than wall-clock time in extraction. A single read that never returns, or
  a long stretch of computation inside the library, passes unchecked; bounding those needs
  process isolation, and the option says so where it is declared.

---

## 0.5.1 — 2026-09-19

### Fixed

- **The hooks' default timeout was below the cost of the query they exist to run.** The
  installed configuration set `DEXICON_TIMEOUT=5`, and a query the embedder has not seen
  was measured at about 5.4 seconds on a 15,213-chunk index, so the `UserPromptSubmit`
  hook timed out on exactly the case it is for. The default is now 10 seconds.

  A server that is down is still caught by the two-second connect timeout, so the longer
  value is only paid when one is answering slowly. The figure was already in
  `hooks/claude/README.md` as the reason the per-prompt hook ships switched off; it had
  not been carried into the timeout beside it.

  An existing installation keeps the file it has. Change `DEXICON_TIMEOUT` in
  `~/.claude/dexicon-hooks.env`, or delete the file and re-run
  `install-mcp.ps1 -What hooks` to regenerate it.

---

## 0.5.0 — 2026-09-19

### Added

- **The skill and two hooks install with the client.** `scripts/install-mcp.ps1` gains
  `-What skill|hooks|mcp|all` and `-Uninstall`, so the agent skill is no longer a file to
  copy by hand. It merges into `settings.json` rather than replacing it, backs it up first,
  and removes only entries it can name.

  `dexicon-corpora.py` runs on `SessionStart` and says what is indexed, which answers the
  failure where an agent does not search because it does not know anything is there. It
  costs one catalogue read.

  `dexicon-context.py` runs on `UserPromptSubmit` and retrieves one cited passage through
  `POST /api/context`. It is installed but **not** registered unless `-WithContextHook` is
  passed: it searches on every message, and measured against 15,213 chunks, a query the
  embedder has not seen costs about 5.4 seconds against 300 to 470 milliseconds for a
  repeat.

  Both are configured from one file, `~/.claude/dexicon-hooks.env`, which also holds the
  key. Its keys are named after the `POST /api/context` fields they set, and an unset one is
  not sent, so the server's default applies rather than the hook carrying a copy of it.

  Both exit 0 on every path and report faults on stderr. On `UserPromptSubmit` an exit code
  of 2 blocks the prompt and erases it, so a hook failing because the index was unreachable
  would delete what had just been typed. A missing dependency and a genuine empty result are
  reported differently, because a hook silent for both is one nobody can debug.

  See [D-30](docs/decisions.md#d-30-skills-and-hooks-install-with-the-client-under-a-dexicon-prefix).

### Changed
- **`POST /api/context` cuts its last block to fit rather than returning nothing.** Whole
  chunks only meant a budget below the smallest matching chunk came back empty with hits
  behind it, which reads as "nothing matched". Measured on a book corpus, one query's
  smallest chunk was 2,109 characters, so budgets of 1,500 and 2,000 both returned nothing.
  It also left the tail of every budget unspent, when the opening of the next result is the
  cheapest way to see that a variant exists.

  At most one block is cut, always the last, and only when at least 300 characters of it
  would show. The passage says `… N characters of this chunk not shown …`, and the
  citation reports the lines actually present rather than the chunk's full span, so a
  citation is never a claim about text the caller was not given.

  Where the cut falls depends on whether line numbers were asked for. With them it is a
  line boundary, because half a line carries the wrong number. Without them it is a word
  boundary when a line boundary would waste more than half the budget: a chunk of a book
  is often one paragraph, and on a real index that kept 243 characters of a 1,500
  character budget. The budget is measured against the header actually written rather
  than an estimate of it, so a request is answered within what it asked for.

  `partialBlocks` on the response, and `partial` with `omittedChars` on each citation, carry
  it as data. They are separate from `truncated`, which goes on meaning hits were dropped: a
  budget that lost results and one that shortened them are different things to know. A chunk
  with no line break inside the budget cannot be cut, so it is dropped as before and the note
  names the figure that would have fitted.

  The `UserPromptSubmit` hook's default budget drops from 4,000 to 2,000, since it no longer
  has to clear a whole chunk. See
  [D-29](docs/decisions.md#d-29-an-integration-document-and-retrieval-in-one-call).

- **The skill is `dexicon-search`, and answers a direct invocation.** It moves to
  `skills/dexicon-search/`, so the slash command moves from `/dexicon` to
  `/dexicon-search`. `~/.claude/skills/` is a namespace the user owns, and a bare `dexicon`
  is unambiguous only until a second tool wants the same name.

  Invoked directly it used to load guidance written for the model and stop. It now takes the
  text after the command as a query and searches, and lists the corpora when given nothing.

---

## 0.4.0 — 2026-09-19

### Added

- **An HTTP API for scripts, and `POST /api/context`.** The REST surface already took the
  same keys and the same per-corpus scoping as MCP; what it lacked was a shape for a
  caller with no agent loop. Search returns ranked hits with a preview of each, so
  assembling something worth putting in a prompt meant a call per hit and joining the
  overlapping chunks afterwards. `POST /api/context` runs the search, takes whole chunks,
  joins the ones belonging to the same file, and stops at a stated budget, returning the
  passage and a citation per block of it.

  The budget is characters. No tokenizer ships, and the model reading the passage is not
  the model that embedded it, so a token figure would be an estimate presented as a
  budget. `truncated`, `droppedHits` and `degraded` say what the passage is missing and
  why, which matters when nothing reads it before it reaches a prompt.

  The endpoints meant for other software are now described by their own OpenAPI document,
  `clients/web-ui/Dexicon_integration.json`, generated beside the full one. The full
  document also describes the workspace browser, the model probe and the sign-in
  endpoint, so publishing it whole as an integration contract would have committed the
  project to the shape of the UI. See [docs/13](docs/13-integration.md) and D-29.

  A running instance serves that document at `/openapi/integration.json`, behind the same
  bearer as the endpoints it describes, so a client can be generated against the version
  actually answering rather than against a checkout that may be ahead of it. No other
  document name is served.

  There is no outbound webhook, deliberately.

- **A search result marks the terms that matched it.** A hit is up to 1,500 characters and
  nothing on the card said which part answered the query. Terms of three characters or more
  are marked, minus a stopword list: `chunking strategy and overlap size` over a shelf of
  books produced 133 marks, 47 of them the word "and". Amber rather than the accent blue,
  which already means "default" and "in use" elsewhere in this UI.

- **The file list of a corpus can be filtered by name.** It was 96 alphabetical titles, each
  present twice as PDF and EPUB, and the status tabs do not narrow that when every file is
  indexed. Filtering is client-side over the list already on the page, which is capped at
  300 rows; the cap now counts the filtered list rather than the whole one.

- **A skeleton while a search runs.** A search over roughly 15,000 chunks measured 5,028 ms
  with no sign of progress but a spinner inside the button, which at that length reads as a
  hung page.

### Changed

- **Nothing is minted on first run, and the password is what gets printed.** The
  generated bootstrap key existed because a token was the only credential: it was how you
  reached the UI, so one had to exist before you could do anything. The admin password is
  that now, and printing a second secret beside it invited pasting the wrong one into the
  sign-in form.

  Creating the key in the UI is also the only way to choose what it reaches. At first run
  there is no corpus to choose, so a minted key could only ever reach everything.

  `DEXICON_BOOTSTRAP_TOKEN` still works when set: a pinned key for scripted setup and CI,
  adopted with `search` and `ingest`. `scripts/dev.ps1` gains a `password` command, and
  its `token` command now says where keys come from instead of reporting nothing found.

- **Keys issued before D-28 stored a scope they could not use.** `TokenService` strips
  `admin` when it builds a principal, so such a key was already refused every admin
  endpoint, but the row kept the value and the Access page reads the raw column. Found by
  migrating a real catalogue and asking the running server: `GET /api/tokens` returned 403
  "This token has [search, ingest] and needs admin" while the row said
  `search,ingest,admin`. A data-only migration strips it wherever it appears.

- **An admin password and API keys scoped to corpora, replacing tenancy.** The tenant was
  built so several agents could share one endpoint and see different material, chosen by
  `X-Dexicon-Tenant`. It never could: a token was bound to exactly one tenant, so the header
  could only agree with it or return 400. `Tenant`, `CorpusVisibility`, `CorpusGrant`, the
  header and the write-only `tenant_id` Qdrant payload field are all gone.

  Administration is now one password, the only route to the `admin` scope, exchanged at
  `POST /api/session` for a short-lived bearer held in memory. Nothing durable carries
  `admin`, so no credential in an agent's configuration can delete a corpus. Failed
  sign-ins are throttled by a delay that doubles and caps at 30 seconds, counted globally
  because there is one password and one thing to guess; a delay rather than a lockout,
  because with a shared credential a lockout is a denial of service anyone able to reach
  the port could inflict on the owner.

  An agent's key maps to corpora in the UI, read per request rather than cached on the
  principal, so ticking a corpus reaches the agent on its next call rather than after the
  60-second principal TTL or a client restart. No rows means every corpus; a key that
  should reach nothing is revoked. Corpus names are now unique across the install, which
  is what an agent passing `corpus: ["books"]` already assumed: previously a tenant that
  owned `books` and was also granted someone else's `books` reached only its own, and the
  other had no name that addressed it.

  `index_refresh` is filtered out of `tools/list` for a key without `ingest` rather than
  refused when called, because an agent that can see a tool will call it and spend a turn
  on the error. Document upload, attach and detach move from `ingest` to `admin`, leaving
  `ingest` meaning reindexing alone, which closes Q4.

  Migrating an existing catalogue renames colliding corpus names, keeping the oldest and
  suffixing the rest. See [D-28](docs/decisions.md#d-28-an-admin-password-and-scoped-api-keys)
  for what was rejected, including a corpus-selecting header, an identity header the UI
  maps, and a named mapping several keys share.

---

- **Prose is set in the body face, and only code keeps the monospace.** Every passage
  rendered in 12px monospace, including book text, which is slower to read than the same
  page set anywhere else. A chunk whose language is a programming language keeps it, because
  alignment and character distinction are the point there.

  Scheduled refreshes that indexed nothing now collapse into one line naming the corpora and
  the span. `DEXICON__INDEXING__REFRESHMINUTES` runs one per corpus per interval, so an
  unchanged tree fills the Jobs screen with identical "0 indexed, 0 chunks" cards and pushes
  the run that did something below the fold. A run that indexed anything, a failed run, and
  a lone quiet run each keep their own card: nothing indexed and nothing written is also
  what a failure looks like.

  Smaller corrections in the same pass. A document title wraps as a sentence rather than
  mid-word, while a path keeps monospace and breaks anywhere. `book.pdf#page=198` no longer
  sits beside a `Page 198` badge saying the same thing, though the full citation stays in
  Copy path. "All visible corpora" reads "All corpora", visibility having gone with tenancy.
  File counts pluralise.

## 0.3.0 — 2026-09-19

### ⚠️ Upgrading

- One migration, `ModelContextTokens`, applied at startup. Widening only: one nullable
  column on the measurements table. It is empty until each model is probed again, and an
  empty value means the chunk size is not capped, which is the behaviour before this change.
  **Re-probe each embedding model from the Models screen** to get the cap.

- The chunker version moves 4 to 7 and the extractor version 5 to 6, so **every file
  re-extracts, re-chunks and re-embeds on the next index run**.

- The extractor version moves 4 to 5, so **every PDF re-extracts, re-chunks and re-embeds on
  the next index run**. Other formats are untouched and their cached text still matches.

- One migration, `SourceFilterInheritance`, applied at startup. Widening only: a source's
  filter columns become nullable and a corpus gains four default columns. Every existing
  source keeps the value it had, so it stays an explicit override and indexes exactly as
  before. Nothing re-indexes on upgrade.

### Added

- **The screen is in the URL.** `#/corpora`, `#/corpora/books`, `#/settings`. Reload,
  bookmark and the back button all work from it; before, a reload landed on Search whatever
  you were reading, and the back button did nothing.

  A fragment rather than a path, because the app is served by the same origin as the API and
  every path but `/` needs a token: a real path would 401 on exactly the reload this fixes.
  An unrecognised fragment lands on Search and rewrites itself rather than showing a blank
  page.

- **A source's filters can be changed after it was added, and a corpus can set defaults
  they inherit.** They were write-once: set when the folder was added and unreachable
  afterwards, so changing one glob meant deleting the source, which drops its files from
  every chunk set, then re-adding it and re-embedding the folder from scratch. Nobody
  iterates on a filter at that price. Ten folders under one parent also carried ten copies
  of the same two globs, set one at a time.

  Filters now resolve through three layers, narrowest first: the source's own value, the
  corpus default, then the configured value. Each field resolves on its own, and
  inheritance is live, so changing a corpus default moves every source that has not
  overridden that field.

  An unset field inherits; an empty glob list is a decision, meaning "none, whatever the
  corpus says". The difference is what lets a source under a corpus that excludes
  `**/*.pdf` say it wants those PDFs after all. `PATCH /api/corpora/{name}/sources/{id}`
  leaves omitted fields alone and takes a `clear` list to return one to the default, named
  rather than inferred from a null, because JSON cannot distinguish an absent property from
  an explicit null. `PATCH /api/corpora/{name}` takes the defaults. Both queue a refresh,
  and only when something actually moved.

### Changed

- **A search result is a window onto the matching passage, not the whole chunk.** Measured
  over eight questions against a 95-book library, five results each, a search returned a
  mean of 40,797 characters, about 10,200 tokens: the chunk is sized for retrieval, at
  2,065 tokens, and was being handed back whole. An agent with a 200k window could afford
  twenty searches.

  The window is **centred on what matched**, not taken from the head, and that is the whole
  of the design. Head truncation was the obvious implementation and loses the answer: at
  1,500 characters, 12% of real hits had their first matching term already past the cut, and
  only 25% had all of them inside it. Matched terms sit at 0.10 of the chunk at the median
  and 0.56 at the 90th percentile. Cut on line boundaries, and an elision is marked.

  `search_index` takes `max_chars_per_hit`, default 1,500; `0` returns whole chunks. On the
  same eight queries: **40,715 → 6,532 characters per call, 10,178 → 1,633 tokens.**

- **One result per document, where a library holds the same title twice.** The measured
  corpus returned 3.0 distinct books per 5 results, because most titles are held as both
  PDF and EPUB. Collapsing them is a quality fix and is counted as one: dropping a duplicate
  saved 0.2% of the tokens, because it only promotes another chunk of the same size. It
  raised distinct books per 5 results to **4.8**, and the text not already returned earlier
  in the same response from 85% to **100%**.

  `distinct_titles`, default on. Off returns every copy, which is what comparing two
  extractions of one title needs. Collapsing can return fewer results than were asked for,
  and says so rather than being quietly short.

- **Hybrid search fuses on normalised scores rather than on rank.** Reciprocal rank fusion
  has no weight to mis-set, which reads as a virtue until the two lists differ in quality: a
  lexical match at rank 3 counts for as much as a semantic match at rank 3, however much
  worse it is. Asking when to use an event-driven architecture returned a chapter on C#
  delegates third, because the word "event" is in all of them.

  Distribution-based fusion normalises each list's scores before combining, so a weak lexical
  match contributes in proportion to how weak it is. It carries no weight either, so the
  objection that ruled out a client-side weighted merge does not apply. Measured over the
  96-book library and this repository's own documentation:

  | | RRF | DBSF | semantic only |
  |---|---|---|---|
  | conceptual question, precision@3 | 0.62 | **0.88** | 0.92 |
  | verbatim passage, found in top 5 | 0.94 | **0.97** | 1.00 |
  | exact identifier, MRR | 0.69 | **0.70** | 0.46 |

  Better on all three, and the last row is why hybrid exists at all: semantic search cannot
  find `DEXICON__INDEXING__DOCUMENTMAXBYTES` at any rank. `D-06` is revised with the
  measurement, having previously rejected this on reasoning alone.

### Fixed

- **The truncation warning named no file.** Over-long input is embedded shortened rather
  than failing the file, which is the right trade and useless to act on if the log will not
  say whose text it was. One run reported 123 of them: 123 chunks with their tails dropped
  and no way to find out which documents they came from. Every batch is one file's chunks,
  so the warning now names the file and the range within it.

- **Shortening a chunk was spent from the retry budget.** The degraded attempt ran inside
  the loop meant for a struggling embedder, so a caller with retries turned off had nowhere
  to make it and the file failed instead: the opposite of what the path exists for. It also
  waited out a backoff first, half a second in front of a call certain to be made and
  certain to differ. The attempt is now its own, and immediate. A transient failure still
  gets exactly its configured retries and no more.

- **A chunk aimed at the model's whole context, leaving its size estimate nowhere to be
  wrong.** Capping the size at the context and then measuring each file's own density took
  truncation warnings from 235 to 220 to 199 over a 96-book library. Both corrections were
  right and neither addressed this: the budget is `contextTokens * ratio`, so a full chunk
  is sized to land exactly on the ceiling, and the ratio is an estimate sampled from three
  windows. A chunk denser than its file's sample goes over, and slicing the narrowed files
  showed them still doing it at the reduced budgets their density had earned.

  A chunk now aims at 90% of the context. The figure is not a guess: on the same library a
  chunk size of 1,870 tokens retrieved indistinguishably from 2,065, so the flat region
  reaches about 91% of this model's context and the margin costs nothing measurable. Two
  thirds, the previous answer, is not free: 1,365 tokens retrieved measurably worse.

  The cap and the probe's recommendation read the same number, so taking the advice cannot
  produce a set the indexer then quietly narrows.

- **An overlap could equal the chunk size and stop the file indexing.** Found by testing the
  cap against a one-token context: the overlap was clamped to at least one, which is not
  smaller than a size of one, and the chunker rejects that rather than chunking. The floor
  is zero.

- **A file denser than its model's average had its chunks truncated.** Capping the chunk
  size at the model's context took truncation warnings from 235 to 220 over a 96-book
  library, which is most of the defect left standing. The cap fixed the budget; it did not
  fix the assumption under it, that one characters-per-token ratio describes a whole
  library. Measured, that ratio runs from 2.93 in the code-heavy chapters of a programming
  book to 5.94 in plain prose, a factor of two. The model's own measured 3.80 is an average
  over prose, code and JSON, so it sits above the dense end and those files overflowed.

  No single budget solves this. Sizing the library for its densest content means 5,997
  characters, and 5,460 retrieved measurably worse than 7,480, so it would trade a loss
  across every chunk to protect about 1.7% of them.

  The ratio is now measured per file as well as per model: three windows spread through a
  file, the densest wins, and the file is chunked at `min(model, file)`. A file at or above
  the model's ratio is untouched, so the cost falls only where it buys something. Measured
  only for a file about to be chunked, never for one the fingerprint says is unchanged, so
  an incremental refresh that finds nothing to do still costs zero embedding calls.

- **The recommended chunk size pointed below a configuration already measured as worse.**
  The probe suggested two thirds of the model's context, and the UI puts that number
  straight into the chunk size field of every new corpus. The two thirds was headroom
  against a chunker that converted tokens to characters with a flat 4 and had nothing
  checking the result. That conversion now uses the measured ratio and the size is capped at
  the context, so the headroom is enforced; recommending it as well charged for it twice.

  On this model two thirds is 1,365 tokens, which the measured ratio makes 5,187 characters.
  Measured over a 96-book library, a run at 5,460 characters retrieved much worse than one
  at 7,480, while 7,480 and 8,260 were indistinguishable. The recommendation is now the
  context itself. A provider that reports no token counts has no context to cap against, and
  its character estimate keeps the two thirds.

- **Chunks were larger than the model that had to read them.** A chunk size is set in
  tokens and enforced in characters, and two conversions between the two were wrong in the
  same direction. The size was not capped at the model's context, so this library ran 2,065
  tokens against a model that reads 2,048. The character conversion used a flat 4 where the
  probe had measured 3.8 for that model, asking for 5% more characters than the token budget
  it claimed to enforce. Together, 8,260 characters of a model whose context is nearer 7,780
  of them: Ollama returns a vector for the part it read, so the tail of every full-size chunk
  was embedded by nothing. One re-index logged 235 truncation warnings.

  The chunk size is now capped at the model's measured context, and the conversion uses the
  ratio measured for that model. A set already inside both, which includes the 768-token
  default on every model here, is unchanged. An unmeasured model keeps the configured size
  and the flat 4. The effective budget is part of the chunking fingerprint, so re-probing a
  model into a different budget re-chunks the corpus instead of leaving chunks sized for a
  number no longer in force.

  The probe measured the model's context on every run and then discarded it; it is now
  stored on the measurement, which is what the cap reads.

- **A code listing in an EPUB or HTML file was extracted as a single line.** The walker
  collapses source whitespace, which is right everywhere except inside `<pre>`, where the
  whitespace is what the author was preserving. `if (a) {` / four spaces / `b();` / `}` came
  out as `if (a) { b(); }`. The listing stayed findable, which is why it went unnoticed, but
  it was unreadable in a search result, and the chunker splits on lines, so a long listing
  was one line it could not split at all.

- **A PDF's page numbers were being indexed as text.** Counted across this corpus, PDFs
  produced 99 bare numbers per 1,000 extracted blocks against 13 from the EPUBs of the same
  titles, so roughly one extracted block in ten was a page number. Each becomes a line of
  its own, so a passage carried over a page break was embedded as "...the section ends here.
  247 Chapter 9 opens with...", a sentence in no edition of the book.

  Position decides, not the digits: only a bare arabic or lowercase-roman number whose block
  sits in the top or bottom 8% of the page is dropped. The same digits in the body are a
  table cell, a numbered list item or a line of code. The pattern is anchored, so a running
  foot carrying a chapter title and a footnote opening with a marker both survive.

  Re-measured after re-indexing the 96-book corpus: bare numbers fell from 99.0 to 5.8 per
  1,000 lines, below the 22.9 the EPUBs of the same titles carry. In paired ranking
  comparisons, where one query matches both formats of a title, EPUB ranked higher in 29 of
  42 pairs before (69%, exact binomial p = 0.0195) and 22 of 43 after (51%, p = 1.0): the
  two formats now retrieve equally well.

  A second measurement was reported here as an unexplained asymmetry: a passage taken from
  an EPUB found the PDF of the same title 88% of the time, where a passage from a PDF found
  the EPUB 64% of the time. That was the measurement, not the extraction. It drew its probes
  from whatever the queries returned without requiring the other format to exist, and 19 of
  the 55 PDF titles in the library have no EPUB at all, so those probes could not succeed
  however good the text was. The 64% sat one point under the 65% ceiling composition
  imposed.

  Restricted to the 36 titles held in both formats, the two directions are the same:
  **EPUB finds the PDF 15 of 16 times, PDF finds the EPUB 15 of 16 times, 94% either way.**
  There is no fidelity asymmetry between the formats and there was nothing left to explain.

- **Probing one model by two names took the models list to a 500.** A measurement is stored
  under the name it was requested with, and the table is keyed on (provider, model), so
  `embeddinggemma` and `embeddinggemma:latest` are two legal rows for one model. Listing them
  normalised both to a single key and then keyed a dictionary on it, which threw. Reachable
  by doing nothing stranger than probing the same model twice by its two names. The listing
  now groups instead, and the most recent measurement wins, because a re-probe is a
  correction.

- **Collapsing duplicate documents returned fewer results than were asked for.** Search
  over-fetches so that dropping a near-duplicate can promote the next distinct document, and
  two ceilings quietly threw that away. The vector store clamped every request to 50 — a
  bound that belongs on what a *caller* may ask for, and which the search endpoint and the
  MCP tool already apply — and the over-fetch itself was a fixed four times the limit,
  which is too few when a document has many chunks.

  How far it has to reach depends on the chunk size. Measured on one corpus held two ways,
  asking for ten: at 2,065 tokens it returned **6.5**, and the same books at 1,365 tokens
  returned **3.7**. With both ceilings lifted, the first returns **10 of 10**.

- **Each source's indexing summary reported the whole job's counts.** The log line took the
  job's running totals, which accumulate across every source and every chunk set, so each
  source in turn was credited with all the work done so far: `books/manuals` owns one file and
  its line read `96 indexed`. It now reports the difference either side of its own pass.

- **`docker-compose.external.yml` was documented but did not exist.** `docs/09` listed it in
  the overlays table and set out its contents in full. Written from that description, so the
  documentation and the repository agree: it drops `dexicon-ollama` and points at one you
  already run, with `--profile in-stack` to bring the local one back. The table's claim that
  it drops *both* dependencies is corrected to match what it does.

- **The chunk-size recommendation overshot the model's context.** `Test limits` measures the
  character ceiling with its own filler — four repeated words, which tokenizes about as well
  as text ever does — and measures characters-per-token separately, averaged over prose,
  code and JSON. It then divided the first by the second, which applies a density correction
  twice in opposite directions and cancels out the third it had deliberately left spare.

  Against `embeddinggemma` it recommended **2,065 tokens for a 2,048-token context**, and
  about 4% of real embeds were clamped by a number that was supposed to have headroom. The
  token figure is now counted in tokens, from the same text the ceiling was measured on:
  **1,365**, which is two thirds of the context. The character budget is unchanged.

  A chunk budget is in tokens and the limit is in tokens, so the conversion had no business
  being in the middle of it.

- **Over-long input was embedded truncated, and recorded as fully indexed.** Ollama's
  `/api/embed` shortens anything past the model's context and returns a vector, with no
  field in the response to say it happened
  ([ollama/ollama#14259](https://github.com/ollama/ollama/issues/14259)). The end of the
  chunk was then missing from its vector while the file was reported as indexed, search
  could never match it, and nothing anywhere was red. Measured on the real library: about
  4% of embed calls, because `embeddinggemma` has a 2,048-token context and the chunk set
  was cut at 2,065.

  The request now asks the provider to refuse instead. A refusal is handled rather than
  retried — the same input fails identically every time, so the backoff loop has nothing to
  offer it — by embedding once with truncation allowed and logging a warning that names the
  model, the length and the fix. A worse vector for one chunk rather than a failed file,
  and no longer silent. The chunk set form already warns about the size beforehand.

- **A model probe could spin forever with nothing to show for it.** The probe embeds two
  dozen inputs one after another, and the embedding service answers indexing first, so
  during a reindex it can run for the better part of an hour. It had no deadline and the
  button had no feedback: a spinner that never ends is indistinguishable from a hang, and
  the only way out was to reload the page.

  The endpoint now gives up after 90 seconds with an error that says why and what to do
  about it, since the probe has no partial answer and grinding on is only a slower way to
  fail. The button shows how long it has been running and can be stopped, and stopping is
  not reported back as a failure.

- **A file reachable from two sources was indexed twice.** A source covers its whole tree,
  so adding one above an existing source made everything beneath reachable from both, and
  file identity is (source, relative path), so each copy was a separate row, chunking and
  set of vectors. The corpus silently doubled, every search returned the same passage twice,
  and the second copy was paid for in embedding time. Nothing failed and no count said which
  files were affected.

  The inventory is now made distinct across sources before anything is indexed: a file
  belongs to the most specific source that covers it, and a source higher up keeps what the
  deeper ones do not claim. That is what makes "index the loose files in this folder" work
  without anybody maintaining exclusions that go stale as soon as a source is added.

- **Adding a source did not update the corpus you added it to.** Every other dialog reloaded
  the corpus; this one refreshed only the list behind it, so adding a folder looked like it
  had done nothing until the page was reloaded by hand.

- The Add source form defaults to a 20 MB size cap rather than 2 MB. It caps ordinary files
  only — PDFs, EPUBs and the other document formats are measured against
  `DEXICON__INDEXING__DOCUMENTMAXBYTES` instead — so the old default excluded nothing but
  large text.

- **A size cap that was not a round number of megabytes could not be saved.** The Add
  source form set `step` on its size input, which makes the browser reject anything off
  that grid and then refuse to submit the form without saying so. A cap is a free value,
  not one on a grid.

- **The UI reports files no source covers.** `0.2.3` gave this to agents through
  `index_status` and left the web UI silent about it, which is the wrong way round: the
  corpus page is where sources are added. A `Notice` above the sources names the directory,
  up to five of the files in it and how many more, and its button opens the source picker
  already pointed at that directory, because a path read off a warning and retyped is where
  this goes wrong.

  New endpoint `GET /api/corpora/{name}/coverage`, additive. It is its own call rather than
  a field on the corpus summary because answering it reads the filesystem, and the summary
  is drawn on every navigation. The UI reads it defensively: a coverage report that cannot
  be fetched is a missing warning, not a broken page, and an older container has no such
  endpoint at all.

## 0.2.3 — 2026-09-18

### ⚠️ Upgrading

- **Every PDF re-extracts and re-chunks itself** on the next ordinary refresh, because the
  extractor version is part of the content fingerprint. Nothing to run by hand.
- `/healthz` gains a `missingModels` array. Additive, and a client that ignores it is
  unaffected; the UI reads it defensively, because an older container returns a response
  without the field.

### Fixed

- **Files no source covered were invisible rather than reported.** A file outside every
  source root is not skipped and not failed: it has no row in any count, and a search for
  it returns other documents, which is indistinguishable from a ranking result. A library
  of 138 files indexed 95 of them; one book sat directly in `manuals/` while every source was
  `manuals/<topic>/`, and a keyword search on its exact title returned four other books.

  `index_status` now reports a directory when two or more of the corpus's sources share it
  as their parent, which is where the children were enumerated deliberately and a file left
  loose among them was passed over. One source under a directory says nothing about that
  directory and is not reported, so a corpus that indexes a single folder stays silent.
  Only files that would have been indexed are listed: the always-exclude list, a
  `.gitignore` in the directory, the size caps and binary sniffing all still apply.

- **PDFs were read in content-stream order, not in reading order.** A producer writes the
  content stream in whatever order it likes, which on a two-column page is often left line,
  right line, left line. Read that way the columns interleave into text that is grammatical
  nonsense but looks like prose, so nothing downstream detects it: it embeds, it chunks and
  it comes back as a search hit. A table is worse, every cell being its own column.

  The quieter half affected every PDF. Content order ends a line where the text met the
  right margin, so a paragraph arrived as ten fragments. Over a 424-page book, against the
  EPUB of the same title: 14,954 lines averaging 43 characters became 5,559 averaging 118,
  where the EPUB gives 5,727 averaging 109. Character counts barely move, so this is not
  about gaining or losing text. It costs 1.2x the extraction time, 5.8 ms a page.

  Measured and not claimed: this does **not** improve chunk parity between a title's PDF
  and its EPUB. Parity was already close and is marginally worse at the smallest chunk
  size, because chunks are budgeted in characters and the character count is what did not
  change.

- **`get_context` returned the chunks holding the lines, not the lines.** Asking for three
  lines of context returned forty: the stitcher emitted every chunk that overlapped the
  window rather than trimming to it, so a request was answered with whatever the chunk
  boundaries happened to be. ([#12](https://github.com/Merp4/dexicon/pull/12))

- **The audit trail could be forged by an unauthenticated caller.** A request path is
  decoded before it is logged, so `%0A` arrived as a real newline, and the console output
  template rendered string values literally. A request to
  `/x%0A[19:05:31Z INF] DELETE /api/corpora/books -> 200 (token bootstrap)` wrote that
  second line into the log as an entry of its own. No valid token was needed: the
  rejection is logged before the 401 is returned. `docs/07` names the container logs as
  the audit trail, so the trail itself was forgeable.

  Fixed in the output template rather than at the call sites, which cannot be forgotten
  by a later log statement: `{Message:j}` instead of `{Message:lj}`, dropping the
  "literal" flag so Serilog renders string values as JSON and escapes the newline. String
  values in the log are now quoted.

- **The secret scan covered one push, not the history it claimed.** The job was named and
  commented for full history; the action scans the commits in the push it runs on, so
  `fetch-depth: 0` fetched a history nothing then read. It also fired on
  `SecretHygieneTests.cs`, whose fabricated token is token-shaped on purpose: the test
  asserts a principal cache key never contains the credential it came from. Allowlisted as
  that exact literal rather than by path, because a path in the global allowlist is exempt
  from every rule, which would stop the file being scanned for AWS keys and private keys
  too. ([#8](https://github.com/Merp4/dexicon/pull/8))

- **A UI assertion passed only on an English runner.** `Documents.test.tsx` asserted on the
  literal `2,940 chunks` beside a `.replace(',', ',')`: a comma replaced by a comma.
  The component renders the count with `toLocaleString()`, whose thousands separator is
  `2.940` under `de-DE` and `2 940` under `fr-FR`, so the no-op left an assertion that
  fails anywhere but an English locale. It now formats the expected value the same way the
  component does. ([#11](https://github.com/Merp4/dexicon/pull/11))

- **Every button in the app drew the wrong cursor.** Tailwind v3's preflight set
  `cursor: pointer` on buttons; v4 dropped the rule without replacing it, and the component
  library does not put one back. Three call sites had hand-added it, which is how a fix ends
  up covering only the controls someone happened to look at.

- **Every badge failed text contrast, in both themes.** A token tuned for a 12% fill and a
  40% border is the wrong value for the words sitting on that fill: `--warn` as text
  measured 2.95:1 on the light surface against the 4.5:1 needed at 12px, `--ok` 3.31:1, and
  dark ran 3.63:1 to 4.24:1. The palette is now two values per meaning, one for fills and
  borders and one that can carry text. Fills and borders are byte-identical; only what is
  read moved.

- **`color-scheme` followed the operating system rather than the chosen theme**, so an OS on
  light with the app on dark gave pale scrollbars down every code block. The tokens colour
  only what this stylesheet draws; scrollbars, the caret, the reveal button in the token
  field and autofill are the browser's, and it picks those from `color-scheme`.

- **`prefers-reduced-motion` was read nowhere** while the app animated. It now collapses
  durations rather than setting `animation: none`, because a `data-[state=closed]` exit
  animation that never runs leaves the element on screen, and a dismissed dialog would
  simply stay.

- **The one line saying results could not be trusted read as decoration.** "Corpus 'books'
  is still indexing; results are incomplete." was drawn in the accent blue, the same blue
  that badges the default chunk set and the corpus a hit came from. It is a warning, and it
  is now announced as one.

- **A book title pushed the page past the viewport.** A result header's min-content is a
  whole title plus an unshrinkable section label, and a grid item will not let its track be
  narrower than its own min-content, so the citation truncated only after widening the track
  past the screen: a horizontal scrollbar under the whole page, with the search box and
  results count pushed off the right edge. At phone width the result actions sat 80px beyond
  it, and on Models the Delete button sat outside the card's `overflow-hidden`, where
  nothing could reach it.

- **The health panel's reachability badge carried the model name**, so the panel never
  plainly answered the question it exists for, and colour-coded a model by whether the
  backend was up. It now reports reachability the way Qdrant does and names the provider
  instead of assuming Ollama.

- **The workspace picker named a folder that does not exist.** It joined a parent path on
  `''` rather than `/`, so the button above `books/manuals/Architecture` was labelled
  `booksmanuals`. Navigation was correct; only the label was wrong.

- **A deduplicated upload reported itself to `console.info`.** That is the case that looks
  most like nothing happened, and it was written where nobody is looking.

- **Progress bars announced nothing**, being a pair of divs, so an index running was
  invisible to a screen reader.

- **The file list stopped at 300 rows in silence**, so a corpus of 4,000 files looked like a
  corpus of 300.

### Added

- **`/healthz` reports a model a chunk set can no longer reach.** The failure is silent
  until someone searches: the set's vectors are still in Qdrant and its row still says
  `ready`, but the query cannot be embedded, so the set answers nothing and a re-index of
  it cannot start. Deleting a model is already refused while a set uses it, so what this
  catches is a model pulled out from under the catalogue, or a volume restored without it.
  Only providers whose models can be listed are checked: a hosted provider cannot be asked
  what it has, and a guess there would be a false alarm on a working deployment. Reported
  per `corpus:set`, because the fix is per set, and surfaced in the health panel.

- **`Notice`, one warning component.** Nine of these were hand-written: `text-[var(--warn)]`
  on a paragraph in one place, a card with a warn border in another, a `⚠` typed into the
  sentence in four more. No two matched and one was the wrong colour outright. Tones are
  Badge's five, the icon follows from the tone rather than from a character in the string,
  and `role="status"` by default, so a message that appears in response to something the
  reader just did also reaches anyone driving by keyboard and screen reader. Polite rather
  than `alert`, which interrupts; `ErrorBanner` keeps `alert`, because a failed request
  should.

- **CodeQL for C# and TypeScript**, on pull requests, on `main` and weekly. `docs/10`
  listed this among the supply-chain controls while no such workflow existed, and code
  scanning needs Advanced Security on a private repository, so the line was false for as
  long as it had been written. Advanced setup rather than GitHub's default: C# here needs
  a .NET 10 SDK the runner does not ship, which the default setup cannot install.

- **A tag now cuts a GitHub Release**, with that version's CHANGELOG section as the body,
  plus the pull command and the digest actually published. The workflow previously pushed
  an image, an SBOM and an attestation and left the Releases page empty. The notes are read
  at the top of the job, so a tag with no CHANGELOG section stops the release before
  anything reaches the registry. Releases start at `0.2.3`; the five earlier tags have
  none. Questions now route to Discussions rather than the issue tracker.

### Changed

- **`/healthz` names the endpoint of the provider actually in use.** It reported
  `Ollama.Endpoint` unconditionally, so a deployment defaulting to OpenAI showed
  `http://dexicon-ollama:11434`, an address it never calls, beside a reachability badge for
  a backend on the other side of the internet. A default naming a provider that is not
  configured now says so rather than having an address invented for it.

- **Deleting a corpus or a chunk set asks in the app's own dialog.** Both used
  `window.confirm`, which the page has no say over: it ignores the theme, places the
  destructive action wherever the browser likes, and after the second one a browser offers
  to suppress further dialogs for the session, at which point deleting a chunk set stops
  asking at all.

- **A neutral professional register across the docs and the code comments**, 102 files.
  The pass removes the authorial voice: em-dashes where a colon, comma, full stop or
  parentheses were what the sentence wanted, editorialising asides, sentences admiring the
  previous sentence, and headings that were phrases rather than labels. Quoted system
  messages, facts, figures and links are unchanged. The README drops a fifteen-row table of
  contents that restated the filenames beside it, 22 lines to 11.
  ([#9](https://github.com/Merp4/dexicon/pull/9))

- **`docs/09` documents the release order**, numbered, because each step exists to stop the
  next one failing: CHANGELOG, then the regenerated OpenAPI document, then the tag.

## 0.2.2 — 2026-09-17

Documentation, bar one word of shipped text: the `path_prefix` tool description said
`SOURCE` in capitals at a model. The API surface is otherwise identical to `0.2.1`.

- The docs no longer reference a separate, non-public project of the same author's. Two
  sections existed only to describe it and are gone; the design decisions they pointed at
  stand where they are. `NOTICE` drops an attribution that was never required.
- A prose pass across the whole set: roughly 90 lines of narrative removed with no facts
  lost. Gone are the editorialising adverbs, the passages where a document narrated its own
  edit history rather than describing the software, and the habit of defining a thing by
  what it is not, kept only where the rejected alternative is real, which was 187 of the
  200 places it appeared.
- Four corrections found while reading, none of them editorial: `decisions.md` still
  recommended `nomic-embed-text` after the benchmark sweep moved the default to
  `embeddinggemma`; M3 was marked complete while still carrying the interim note that
  superseded it; two M4 items were unticked for work that shipped in `0.2.1`; and a
  `{#custom-id}` heading attribute, which GitHub does not support, left `SECURITY.md`
  linking to an anchor that did not exist.
- Duplicated passages removed, including the same EPUB-truncation story told twice in one
  file and a threat model restated almost verbatim in two.
- Shouting caps removed from prose, one instance of which was in a shipped MCP tool
  description.

## 0.2.1 — 2026-09-17

Security fixes. Two of these are real vulnerabilities and affect every release
before this one; nobody but the author has run any of them, which is the only
reason this is a changelog entry rather than an advisory.

### Fixed

- **A cache collision returned somebody else's authenticated principal.** The
  verified-principal cache was keyed on a 32-bit `string.GetHashCode` plus the token's
  length. A collision there does not return a stale value; it returns a different caller's
  principal, with verification skipped, because the cache records the token as having
  already been checked. The key is now SHA-256 over the whole token, and the token itself
  is still not the key: cache keys turn up in dumps and diagnostics.
  *.NET randomises string hashing per process, so the pairs could not be found offline.
  That made it hard to exploit; it did not make it sound.*
- **The workspace boundary was a string prefix, not a directory.** `StartsWith(root)`
  refuses `../etc/passwd` and accepts `../workspaces-secret`, a sibling that merely begins
  with the root's name. The escape never needed to traverse anywhere. Symlink
  targets in the directory walk were checked the same way, and are now checked properly
  too. The comparison is case-insensitive only where the filesystem is.
- **The 200 MB upload limit was unreachable** behind Kestrel's 30 MB request cap, so a
  40 MB PDF died on a bare 413 with no reason given and a configured limit that was a
  fiction. The cap is lifted per request on the upload endpoint only, and the real limit
  is enforced while streaming to disk, stopping at the cap rather than buffering the whole
  request to determine its size.
- **The secret scanner matched code rather than secrets.** All four findings over full
  history were the bootstrap-token rule firing on scripts that name the variable and hold
  no value. A scanner that cries wolf on source is one people learn to wave through.

### Changed

- The README leads with what the tool does rather than eleven lines of prose, and its
  screenshot is of this project's own documentation. The first one was of a corpus of
  published books and carried several hundred legible words of two of them; the script that
  takes it now names its corpus and says that overriding it means content you hold the
  rights to distribute.
- `docs/10` records a licence review of the whole transitive dependency tree, and an audit
  of what an error is allowed to say across the MCP and REST boundaries, both with the
  scripts and probes that produced them.

## 0.2.0 — 2026-09-17

The result of indexing a real collection of 95 books rather than fixtures. Six defects
surfaced, four of which produced no error and no log line, leaving a system that appeared
healthy.

### ⚠️ Upgrading

- **A corpus with more than one source needs one full reindex**
  (`POST /api/corpora/{name}/reindex?full=true`). Vector point ids now include the source,
  and an incremental refresh will not rewrite ids for files it considers unchanged.
- **Everything else re-chunks and re-extracts itself** on the next ordinary refresh. The
  chunker and extractor versions are part of the content fingerprint for exactly this
  reason.
- The default embedding model is now `embeddinggemma`. This affects **new** corpora only;
  a chunk set records the model it was built with and retains it.

### Fixed

- **Every EPUB from one publisher was unreadable, and the error blamed DRM.** Its toolchain lists
  the cover image twice in the manifest; the strict parser refuses the book. Six of the
  first nineteen books. An unparseable manifest is now salvaged from the archive, and DRM
  is asserted from `META-INF/encryption.xml` rather than guessed from any parse failure.
- **A file path did not uniquely name a file.** `file_path` is relative to its *source*
  root, so two sources of one corpus holding the same filename are two files with one path.
  Three consequences, all fixed: deletion removed both copies; `get_context` interleaved
  them into a single passage with line numbers on it; and the vector point id, derived from
  (set, path, index), let the second source's write overwrite the first without error.
- **A running index job absorbed work it had already passed.** Adding sources to a corpus
  mid-index left them unindexed while the corpus reported `ready` with no job pending.
  Coalescing now happens only onto a *queued* job.
- **Chunking collapsed on prose interleaved with code.** A boundary far behind the fill
  point produced a chunk smaller than the overlap, which made the splitter advance one line
  and repeat. One book produced 1,051 chunks averaging 388 characters where 73 of ~8,000
  were intended. A boundary is now only used when it leaves a chunk of at least twice the
  overlap.
- **`snowflake-arctic-embed2` was sent unframed queries**, on the belief that Arctic trains
  without a task prefix. Its model card specifies `query_prefix = 'query: '`.
- **`:latest` created a second collection for the same model.** `embeddinggemma:latest` and
  `embeddinggemma` are one model and one vector space; slugged raw they became two
  collections, reachable from the UI's own model picker.
- **A corpus created with a workspace path never queued an index.** Found because a
  benchmark scored 0.000 everywhere.
- **The GPU overlay could never have started** — `device_ids` was a scalar where Compose
  requires a list.
- **A shell script with CRLF endings is not a shell script.** `scripts/provision-models.sh`
  acquired them and brought down Ollama, and with it the whole stack. CI now rejects any
  `*.sh` containing a carriage return.

### Added

- **Sources can be removed** via `DELETE /api/corpora/{name}/sources/{id}` and a control in
  the UI. Previously the only way to undo a mistyped path was deleting the whole corpus.
- **Search can be scoped to one source** (`source` on `search_index` and `POST /api/search`),
  and results say which source they came from when that disambiguates. `pathPrefix` cannot
  do this: it matches a path relative to a source root.
- **A whole book can be read in the UI.** The file viewer pages through with `start` /
  `nextOffset` and a "Read on" control, instead of stopping at 400,000 characters.
- **The document size cap is configurable** — `DEXICON__INDEXING__DOCUMENTMAXBYTES`,
  default 512 MB, raised from a hard-coded 64 MB. PDF extraction streams rather than
  copying the file twice, so a 128 MB book costs a fraction of what it used to.
- **The folder picker browses**, at any depth. `GET /api/workspaces` always took a path;
  nothing ever passed one, so a corpus could only be pointed at a top-level directory.
- **New corpora choose their embedding model**, sized from what that model was measured to
  accept. It is the one property of a corpus that cannot be changed afterwards.
- **Built-in task framing for every model in Ollama's embedding category**: all twelve,
  each read from its model card and pinned by a test so that none can be dropped unnoticed.
- `scripts/dev-token.py`: hands the bootstrap token from `.env` to a browser over loopback,
  behind a single-use nonce, so the UI can be driven signed-in without the token passing
  through a transcript or a shell history.

### Changed

- **`embeddinggemma` is the default embedding model.** It led both retrieval sweeps, by
  0.025 mean MRR on documents and 0.075 on code, the widest margin any single variable
  produced.
  See [benchmarks](docs/benchmarks.md).
- **`list_corpora` leads with what a corpus is *for*.** The description used to come last,
  under the state, counts, chunk sets, dimensions and overlap. An empty corpus is now
  marked `NOT SEARCHABLE` rather than listed as a plausible place to look.
- Chunk size is measured: a model's real character ceiling and its chars-per-token ratio
  are both read from its own tokenizer.
- One-of-N choices in the UI are a segmented control: one tab stop with arrow keys, rather
  than three separate tab stops with none.
- The `docs/` corpus sweep gained a code corpus: 81 configurations over each, 162 in total.

---

## 0.1.1 — 2026-09-17

- The version is derived from the git tag by MinVer rather than written in a file.
  `AssemblyInformationalVersion` is the one to read; MinVer pins `AssemblyVersion` to
  `major.0.0.0`, which reports `0.0.0` for any 0.x project.
- Base images are pinned by digest, and the release publishes an SBOM and build provenance.
- CI type-checks and tests the UI, and generates the API client first. The previous
  pipeline compiled a tree with no client in it, so `npx tsc --noEmit` was a no-op.

## 0.1.0 — 2026-09-16

First tagged release. Indexing, hybrid search, chunk sets, the MCP surface, the web UI and
the container.
