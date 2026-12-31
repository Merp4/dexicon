# Contributing

This is a small project. It has firm conventions in a few areas and no position on most others. This
page covers those conventions, because they are not evident from the code.

## Getting it running

Clone, configure and start:

```bash
git clone https://github.com/Merp4/dexicon && cd dexicon
cp .env.example .env
docker compose up -d
docker compose logs dexicon | grep -A 2 "admin password"
```

Dexicon prints the admin password once, on first start. It appears in double quotes, two lines below
a box headed `Dexicon admin password`. Copy it without the quotes and sign in at
http://127.0.0.1:8477. Then create an API key under Access. On PowerShell, find the password with
`docker compose logs dexicon | Select-String "admin password" -Context 0,2`.

You need .NET SDK 11 (CI installs `11.0.x`), and Node 26 for the web UI in `clients/web-ui`.
`global.json` selects the newest installed 11.0 SDK. A newer SDK is not used, because the solution
treats warnings as errors and a later release brings analyzer warnings that would fail the build.
With only a newer SDK installed, `dotnet` fails with "A compatible .NET SDK was not found".

For a UI change, run what CI runs, from `clients/web-ui`:

```bash
npm ci && npm run generate && npm run typecheck && npm test && npm run build
```

The `typecheck` script is `tsc -b`. The root `tsconfig` is a solution file, which lists other
projects and no source files of its own, so `tsc --noEmit` compiles nothing and exits 0 on code that
does not type-check.

While you are developing, run the app on your machine and its dependencies in containers:

```bash
./scripts/dev.ps1 up        # dependencies, build, run
./scripts/dev.ps1 test      # stop, test, restart if it was running
./scripts/dev.ps1 restart   # after a code change
```

Use `dev.ps1 test` instead of `dotnet test` while the development instance is running. The test
project references the app project, so `dotnet test` rebuilds the app, and that build fails while the
running instance holds its DLLs.

Enable the pre-commit hook once:

```bash
git config core.hooksPath .githooks
```

## What a good change looks like

Explain in comments why the code does something. Comments here explain decisions that would otherwise
look arbitrary, for example why `corpus_id` carries Qdrant's `is_tenant` index, why the embedding
model is an argument on each call, and why a unit boundary (the start of a new page, slide or
chapter) forces a split when nothing else does. If your change encodes a decision, record the
alternative that you rejected.

Tests should state their reasoning. Several here begin with a note on the defect that they prevent,
often one that raised no error in production, such as an embedding model that truncated an over-long
chunk (a passage of a file) and reported success. A test named `ShouldWork` gives no context when it
fails.

If you have found a defect, a test that reproduces it is the most useful report.

## Things this project will push back on

These are already decided. The [Decisions](docs/decisions.md) page records the project's design
decisions and their reasoning.

- A new MCP tool needs a good reason. MCP (Model Context Protocol) is how an agent calls Dexicon.
  There are thirteen tools: six read tools for the `search` scope (a permission that an API key
  carries), `index_refresh` for `ingest`, three for `configure`, one more for
  `configure-with-approval` and two for `propose`. An agent pays for every tool definition in its
  context on every turn ([decision D-11](docs/decisions.md#d-11-five-mcp-tools)). A new capability
  usually belongs in an argument to an existing tool. For example, `corpus:set` lets the corpus
  argument also name a chunk set (one of the corpus's separately built indexes).
- Every fallback has to be reported. If the embedding service is unavailable, search falls back to
  keyword search and says so in the response.
- Every configuration setting needs code that reads it, and a test fails the build otherwise. Two
  settings were once configured, documented and passed by Docker Compose while nothing read them.
- Do not use the caller's request token (the `CancellationToken` that is cancelled when the caller
  abandons a request) after a write to the catalogue, Dexicon's database, has been saved.

  The work that follows a save, such as creating the job and the collection, writing the audit line
  and sending the reply, must run with `CancellationToken.None` or be part of the same save.
  Otherwise a cancellation can leave a saved change with no job.

  `RequestTokenAfterCommitTests` fails if the request's token is used where a write may already have
  happened. This covers the token parameter, a copy of it, a source linked to it, a lambda or local
  function that captures the token or a copy, and `HttpContext.RequestAborted`. Catching
  `OperationCanceledException` around the use does not satisfy the test, because the follow-up work
  is still skipped.

  Some code is exempt, for example a background pass whose writes are each safe to stop after. Mark
  such a function or type with
  `[SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification = "...")]`. On a type,
  the attribute covers every member, including members added later. Set `MessageId` to suppress only
  the findings for one target, usually the method that receives the token (the test failure message
  prints the value). The suppression covers every call to that target in the function.

  The test does not detect every case. Its summary comment lists what it misses, including a token
  stored in a field, a `catch` block reached after a write, and a lambda that writes and is passed to
  a call that runs it.
- A migration or startup code must not grant a scope or widen what a key can reach. A release can
  still change what an existing key can do:
  - a capability moves to another scope,
  - a scope allows more,
  - a new tool or endpoint appears under an existing scope, or
  - the corpora that a key reaches change.

  Such a release says under **Upgrading** in `CHANGELOG.md` which keys are affected, what to grant or
  take away, and what a rollback does to them
  ([decision D-57](docs/decisions.md#d-57-a-migration-grants-no-scope-and-a-release-names-the-keys-its-scope-changes-affect)).
- Measure tuning values. Chunk sizes, overlaps (the text that neighbouring chunks share) and model
  choices are estimates until `scripts/retrieval-bench.py` establishes otherwise, and the
  documentation labels them as estimates. Changes are welcome, preferably with measurements.

## Style

- The code is C# with `TreatWarningsAsErrors`. Run `dotnet format` before you commit. CI fails on
  `dotnet format --verify-no-changes`, and the pre-commit hook runs that check once you have enabled
  the hook.
- Insert a C# member above the next member's `///` block (its documentation comment), never between
  that block and its signature. CI fails on a `/// <summary>` stacked under another `///` block
  (`scripts/check-doc-comments.py`). The script does not detect an inserted member that has no `///`
  block of its own: that member takes the next member's summary.
- Name a C# test method as one PascalCase sentence with no underscores. The name gives the subject,
  the outcome and the condition, as in `AKeyWithoutConfigureIsRefusedByEveryConfigureTool`. Name the
  method under test only when it is the subject (`ChunkNeverSplitsALine`). The name has to make sense
  on its own in a list of failures, so it does not open with `So`, `Nor` or `Or` to continue the test
  above it. Write acronyms as words (`Pdf`, `Nul`, `Mcp`). Reword a possessive so that it does not
  leave a lone `S`: write `ALinkTargetIsNotReturnedToTheKey`, not
  `ALinkSTargetIsNotReturnedToTheKey`. Do not use `Method_State_Expected` or `snake_case_sentence`
  names.
- Name a C# test class for the unit or behaviour that it covers, as a noun phrase ending in `Tests`,
  such as `CorpusLeaseTests` or `FailedFileSizeTests`. The build rejects an underscore in a test name
  (`.editorconfig` makes `CA1707` an error for tests). Review checks the rest of the method and class
  naming rules.
- Timestamps are UTC everywhere: stored, returned and logged. Only the browser converts them, because
  it is the only component that knows which local time applies. Name any property that holds a
  timestamp with the suffix `…Utc`. A test enforces the suffix for the `DateTime` properties of the
  catalogue's entity classes.
- Write error messages for the person who has to act on them.
  `Unknown corpus 'api'. Corpora this key can reach: api-repo, rfc-library.` tells the reader what to
  do next, and a stack trace does not.
- Write CHANGELOG sections, release notes, PR descriptions and documentation in clear, concise,
  neutral, professional English. A release note gives upgrade actions first, then one or two
  sentences for each change.

## Secrets

Never commit a secret. `.gitignore` excludes `.env`, and `.env.example`, the only tracked template,
ships every secret empty (blank or commented out). `gitleaks`, a secret scanner, runs as a CI job
over the full history, with rules for the `dex_` token format and provider API keys. The pre-commit
hook also runs it if `gitleaks` is installed on your machine.

If you believe you have committed a secret, report it immediately instead of force pushing. A secret
that has reached a remote must be rotated (replaced with a new one).

## Keep indexed content out of the repository

This repository is public, and what Dexicon indexes usually is not: a private library, a third-party
repository or someone's source tree. Keep all of it out of commits, comments, test fixtures,
changelog entries and pull requests.

You may publish measurements from a real index if you remove anything that identifies the content.

- You can publish figures such as "a 1,834-document corpus", "a 27,000-file repository", "an intact
  84 MB PDF at 13.4s" or "the matched line was absent from 43 of 55 queries".
- Do not publish document titles, author names, publishers, the name of a third-party repository or
  project, directory layouts from a real mount, or the corpus names on your own machine.

Invent the examples that you use in comments, docs and fixtures. A made-up book title illustrates two
sources sharing a filename as well as a real one does, and implies no endorsement or association.

`IndexedContentNameScanTests` fails the build when a name that has been found once appears again. It
holds each name as a hash of its words, so adding one publishes nothing. Its class comment says how
to compute the hash.

Take particular care when you paste a probe's output into a pull request, and anonymise it before you
publish it. Editing the PR later does not remove the text from notification emails already sent.

## Reporting a vulnerability

Report a vulnerability privately, through the process in the [security policy](SECURITY.md). Do not
open a public issue.
