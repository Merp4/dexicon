# Contributing

This is a small project with firm conventions in a few areas and no position on most
others. This page covers the former, since those are the parts not evident from the
code.

## Getting it running

```bash
git clone https://github.com/Merp4/dexicon && cd dexicon
cp .env.example .env
docker compose up -d
docker compose logs dexicon | grep -A 2 "admin password"
```

The admin password is printed once on first start, in double quotes, two lines below a box
headed `Dexicon admin password`. Copy it without the quotes and sign in at
http://127.0.0.1:8477, then create an API key under Access. On PowerShell:
`docker compose logs dexicon | Select-String "admin password" -Context 0,2`.

Toolchain: .NET SDK 11 (CI installs `11.0.x`) and, for the web UI in `clients/web-ui`, Node 26
(the version CI uses). `global.json` makes `dotnet` use the newest 11.0 SDK installed. A
newer SDK on the machine is not used, because the solution's warnings-as-errors build rejects
the analyzers of a later release, and a machine with only a newer SDK fails with "A compatible
.NET SDK was not found": install an 11.0 SDK.

For a UI change, run what CI runs from `clients/web-ui`:

```bash
npm ci && npm run generate && npm run typecheck && npm test && npm run build
```

`typecheck` is `tsc -b`. The root `tsconfig` is a solution file, so `tsc --noEmit` compiles
nothing and exits 0 on code that does not type-check.

For the inner loop, run the app on the host against the containerised dependencies:

```bash
./scripts/dev.ps1 up        # dependencies, build, run
./scripts/dev.ps1 test      # stop, test, restart if it was running
./scripts/dev.ps1 restart   # after a code change
```

`dev.ps1 test` exists because the test project references the host, so `dotnet test`
rebuilds it, and that fails while the detached dev instance holds its own DLLs. The script
performs the stop, test and restart sequence.

Enable the pre-commit hook once:

```bash
git config core.hooksPath .githooks
```

## What a good change looks like

**Record why in the code, not only what.** The codebase carries comments explaining
decisions that would otherwise look arbitrary: why `corpus_id` carries Qdrant's
`is_tenant` index, why the embedding model is a per-call argument, why a unit
boundary forces a split when nothing else does. Each of those followed a defect or a
design discussion. If a change encodes a decision, record the alternative that was
rejected.

**Tests should state their reasoning.** Several tests here begin with a note on the defect
they prevent, typically one that produced no error in production, such as an embedding
model truncating an over-long chunk and reporting success. A test named `ShouldWork` that
asserts a value gives no context when it fails later.

**A failing test is more useful than a bug report.** If you have found a defect, a test
that reproduces it is the most useful form in which to report it.

## Things this project will push back on

Each of these has been decided, with the reasoning recorded in
[docs/decisions.md](docs/decisions.md):

- **New MCP tools.** There are eleven: four read tools for `search`, `index_refresh` for
  `ingest`, three for `configure`, one more for `configure-with-approval` and two for `propose`. Every tool definition is context an
  agent pays for on every turn ([D-11](docs/decisions.md#d-11-five-mcp-tools)). New
  capability usually belongs as an argument to an existing tool, as `corpus:set` does.
- **Unreported fallbacks.** If the embedding service is unavailable, search degrades to
  keyword **and reports this in the response**. A result that is worse than the caller
  expects, without saying so, is the failure mode this project is designed to avoid.
- **Configuration nothing reads.** There is a test that fails the build for it. Two real
  settings had been configured, documented and passed by compose while nothing read them.
- **The caller's token after a catalogue write.** Once a change is saved, what makes it take
  effect or reports it (the job, the collection, the audit line, the reply) runs on
  `CancellationToken.None`, or goes into the same save. A cancel between the two left saved
  changes with no job, and review raised it on four PRs. `RequestTokenAfterCommitTests`
  fails on a use of the request's token that a write can reach (the parameter, a copy of it or a
  source linked to it, a lambda or local function that captures it or a copy of one,
  `HttpContext.RequestAborted`). Catching `OperationCanceledException` around the use does not
  clear it, because swallowing the cancellation is how the follow-up is skipped. A function or type
  the rule does not fit, such as a background pass whose writes are each safe to stop after, carries
  `[SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification = "...")]`. On a type
  it covers every member, including one added later. `MessageId` limits it to findings with that
  target (usually the method the token is passed to; a failure prints it) and covers every such
  finding in the function, not one call. The test does not see everything: its summary lists the
  shapes it misses, among them a token held in a field, a `catch` reached after a write and a lambda
  that writes, passed to a call that runs it.
- **A migration or startup code that grants a scope or widens a key's reach.** Existing keys stay as
  they are. A release that changes what a key can do through its scopes or reach (a capability moved
  to another scope, a scope that allows more, a new tool or endpoint under an existing scope, a change
  to the corpora a key reaches) says under **Upgrading** in `CHANGELOG.md` which keys are affected,
  what to grant or take away, and what a rollback does to them
  ([D-57](docs/decisions.md#d-57-a-migration-grants-no-scope-and-a-release-names-the-keys-its-scope-changes-affect)).
- **A number without a measurement.** Chunk sizes, overlaps and model choices are
  estimates until `scripts/retrieval-bench.py` establishes otherwise, and the documentation
  labels them as such. Changes are welcome; changes accompanied by the measurements are
  preferred.

## Style

- C# with `TreatWarningsAsErrors`. `dotnet format` before you commit. CI fails on
  `dotnet format --verify-no-changes`, and the pre-commit hook runs it once enabled.
- Insert a C# member above the next member's `///` block, never between that block and its
  signature. CI fails on a `/// <summary>` stacked under another `///` block
  (`scripts/check-doc-comments.py`). It cannot see an inserted member with no `///` block of
  its own, which takes the next member's summary and leaves nothing stacked.
- Comments explain *why*; the code states what.
- C# test methods are named as one PascalCase sentence with no underscores, giving the
  subject, the outcome and the condition: `AKeyWithoutConfigureIsRefusedByEveryConfigureTool`.
  Name the method under test only when it is the subject (`ChunkNeverSplitsALine`). The name
  has to make sense alone in a list of failures, so it does not open with `So`, `Nor` or `Or`
  to continue the test above it. Acronyms are cased as words (`Pdf`, `Nul`, `Mcp`), and a
  possessive is reworded rather than left as a lone `S` (`ALinkTargetIsNotReturnedToTheKey`,
  not `ALinkSTargetIsNotReturnedToTheKey`). `Method_State_Expected` and `snake_case_sentence`
  names are not used.
- A C# test class is named for the unit or behaviour it covers, as a noun phrase ending in
  `Tests`: `CorpusLeaseTests`, `FailedFileSizeTests`. The build rejects an underscore in a
  test name (`CA1707` is an error for tests in `.editorconfig`); review checks the rest of
  both rules.
- Timestamps are UTC everywhere: stored, returned, logged. The browser is the only thing
  that converts, because it is the only component that knows which clock applies. Any
  property holding one is named `…Utc`, and a test enforces this.
- Errors are written for whoever has to act on them. `Unknown corpus 'api'. Corpora
  this key can reach: api-repo, rfc-library.` is actionable; a stack trace is not.

## Secrets

Never commit one. `.env` is gitignored, and `.env.example` is the only tracked template:
it ships every secret empty (blank or commented out). `gitleaks` runs as a pre-commit hook and as a CI job over
full history with rules for the `dex_` token format and provider API keys.

If you believe you have committed a secret, report it immediately rather than force
pushing: a secret that has reached a remote must be rotated, not concealed.

## What you index is not yours to publish

Everything here is public. What Dexicon indexes usually is not: a private library, a
third-party repository, someone's source tree. None of that belongs in a commit, a
comment, a test fixture, a changelog entry or a pull request.

Measurements from a real index are worth having, and the rule is about names rather than
numbers. Keep the figure, drop what identifies the content:

- **Yes.** "a 1,834-document corpus", "a 27,000-file repository", "an intact 84 MB PDF at
  13.4s", "the matched line was absent from 43 of 55 queries".
- **No.** Document titles, author names, publishers, the name of a third-party repository
  or project, directory layouts from a real mount, the corpus names on your own machine.

Examples in comments, docs and fixtures should be invented. Naming a real book to
illustrate two sources sharing a filename works just as well with a made-up one, and a
made-up one cannot be read as an endorsement or an association.

`IndexedContentNameScanTests` fails the build when a name that has been found once
reappears. It holds each name as a hash of its words, not the name itself, so adding one
publishes nothing; its class comment says how to compute one.

This applies most easily to the place it is easiest to forget: pasting a probe's output
into a pull request, which is exactly where raw evidence is most valuable and least
reviewed. Anonymise it there before it is published, not afterwards — an edit removes a
PR body from view, not from anyone's inbox.

## Reporting a vulnerability

Privately, through the process in [SECURITY.md](SECURITY.md), not a public issue.
