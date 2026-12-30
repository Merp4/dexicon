# Security and secrets

The project is intended to be published. Secret hygiene that is retrofitted before a first
public push has already failed, because the history is what gets scanned. These rules apply from
commit one.

## The secrets model

**One tracked template, no tracked values.**

| File | Tracked | Contains |
|---|---|---|
| `.env.example` | **yes** | Every variable, documented, all secret values blank |
| `.env` | no, gitignored | Real values. Read by Compose, substituted into the container environment. |
| `secrets/` | no, gitignored | Key material for anyone who needs file-based secrets |
| `appsettings.json` | yes | Non-secret defaults **only** |
| `appsettings.Development.json` | no, gitignored | Local overrides |

Configuration precedence, highest first:

1. `/run/secrets/*`: Docker/Swarm/K8s secret files, read as `DEXICON__SECTION__KEY`
2. Environment variables
3. `appsettings.{Environment}.json`
4. `appsettings.json`

A secret that appears in the last two is a bug, and there is a test that says so (below).

### `.gitignore`, from the first commit

```gitignore
.env
.env.*
!.env.example
secrets/
*.local.json
appsettings.Development.json
appsettings.*.local.json
*.pfx
*.p12
*.key
*.pem
.dexicon/
data/
```

## Handling of specific secrets

| Secret | Storage | Notes |
|---|---|---|
| Dexicon API tokens | PBKDF2-HMAC-SHA256, 600 000 iterations, 32-byte per-token salt, in SQLite | Shown once at creation. No retrieval path exists. Constant-time comparison. |
| Admin password | PBKDF2-HMAC-SHA256, as for tokens, in SQLite | Set from `DEXICON__ADMIN__PASSWORD` (`DEXICON_ADMIN_PASSWORD` in `.env`) on every start. If unset, a generated password is printed to the container log **once**, on first run only. Nothing in the UI or API changes it. A log line is an acceptable delivery channel for a value shown once; a config file is not. |
| Bootstrap token | `DEXICON__BOOTSTRAP__TOKEN`, adopted as a key holding `search` and `ingest` | Never generated. A blank value creates no key. A set value must read `dex_<id>_<secret>`. It lives in `.env`. |
| `QDRANT_API_KEY` | Environment / `/run/secrets` | Never persisted by Dexicon. |
| Qdrant / Ollama endpoints | Environment | Not secret, but shown read-only in the UI so nobody is tempted to make them editable-and-therefore-stored. |

### Logs and errors

The one credential written to a log is the generated admin password, printed once on the
first start (see the table above). A presented credential is not logged. The console
template renders values as JSON (`LogOutput.ConsoleTemplate`), so a request path cannot
start a new log line. That holds for the characters the template escapes, and the sink wrapped
around the console (`LogOutput.OneLineConsole`, built into the logger by `LogOutput.Configuration`)
covers the rest. `OneLineLogSink` is what an operator sees:

- A logged string is written as `{Message:j}` writes it: quoted, with `"`, `\` and U+0000 to
  U+001F escaped, so a value `a`, line feed, `b` reads `"a\nb"`.
- The sink first replaces, in every string a log call passes and in those nested in a sequence,
  structure or dictionary to a depth of eight, each code point the template leaves alone with
  U+FFFD: DEL, the C1 controls (which include NEL and CSI), the line and paragraph separators
  U+2028 and U+2029, the bidirectional controls, and the other format characters (zero-width
  characters, the byte order mark, the soft hyphen, the tag characters), and a lone surrogate.
  A string is cut at 8,000 characters, with `...` after it. Dictionary keys that become equal after this get a counter (`a#2`), and an entry that cannot be made safe is replaced by a line saying it was withheld, with the exception type. The same replacement applies to the
  text of the message template, which is the code's and not a caller's: a call that interpolates a
  caller's value into the template fails the build (CA2254 is an error here), and the sink repeats
  that protection for the console. A template line after the first that does not start with a space
  gets four spaces in front of it. A value nested deeper than eight levels is written as `"..."`.
  Known effect: a zero-width joiner or non-joiner is replaced like the rest, so a family emoji or
  a Persian word written with a ZWNJ appears with U+FFFD in the console log and in a caller's value
  echoed in a tool error (`OneLine` shares the rule). The stored value is unchanged.
- An exception is written from its own `ToString`, a line at a time. Every kind of line break ends
  a line, and a line is cut at 4,000 characters, `...` after it. A line is left as it is only when
  the runtime wrote it: the first line starts with the type name, a frame or the `   --- ` line of
  an inner trace is a line of the `StackTrace` of an exception in the chain, the end of an inner
  trace is that exact line, and an inner exception starts with ` ---> ` and the type of an
  exception in the chain. Any other line gets four spaces in front of it, a blank line becoming
  four spaces. Tab and every other control or format character in it, and a separator, becomes
  U+FFFD. So a message, a stack frame or what a type adds to `ToString` (the file name of a
  `FileNotFoundException`) cannot begin a log line, including by imitating a frame. A message that
  repeats a frame of the exception's own stack, or names the type of a real inner exception after
  ` ---> `, is not told apart. The lines after the one that crosses 64,000 characters are cut, with a note, so an exception is written to about 64,000 characters. An `AggregateException` whose chain is too deep or too wide to be read is written with a fixed message, because its `Message` joins the messages of everything under it.
- The chain is read first without recursion. Past 100 levels or 1,000 exceptions only the outermost
  type and message are written, with a note. An exception whose text cannot be read, or a
  property whose `ToString` throws, is written as a note naming its type.

The scope errors quote the corpus name or path a caller sent, and `ScopeExceptionHandler` logs
them at Debug. Call sites that put a caller's value in a log argument still pass it through
`DexiconAuthMiddleware.OneLine`, which writes U+FFFD for each line break (one for a CRLF) and for
every code point the sink replaces, a tab included. The sink and `OneLine` share their rules in
`LogText`.
A rejected request logs a 32-bit digest of the presented credential
(`CallerDigest`), which tells one caller from several. It is not a secret: whoever can read
the logs can compute the digest of a candidate credential and compare, and a match is a
1 in 2^32 coincidence for a wrong guess, so 32 bits limits what the digest reveals and does
not make a guess impossible to test. The principal cache and the admin session store are
keyed on a SHA-256 of the credential, never on the credential.

Exception messages from the Qdrant and Ollama clients do not reach a search caller. A search
whose query embedding fails returns keyword-only results with a fixed reason. In Production
the MCP SDK replaces any exception other than `McpException` with a generic message, and the
default exception handler returns a problem response with a trace id to REST callers (see
"What an error is allowed to say"). Admin endpoints return provider errors in full, because
an operator debugging a provider needs the endpoint in the message.

## Guards

Prose does not hold a line. Each of these is a test or a hook, landing in the same commit
as the rule it protects.

| Guard | Mechanism |
|---|---|
| No secret in tracked config | `NoSecretValuesInTrackedConfiguration` scans `appsettings*.json` (excluding `.local`) for keys matching `password|secret|apikey|api_key|token|credential` with a non-empty value. Fails the build. |
| No secret committed, ever | `gitleaks` as a pre-commit hook **and** a CI job over full history, with a custom rule for the `dex_` prefix. |
| `.env.example` stays complete | `EnvExampleDocumentsEveryVariableComposeUses` asserts every variable `docker-compose.yml` references appears in `.env.example`, `EveryDocumentedEnvironmentVariableBindsToARealOption` asserts every `DEXICON__` variable compose sets binds to an option, and `EverySettingComposePassesIsInTheDeploymentGuide` asserts each one appears in [09](09-deployment.md#configuration). A variable newly forwarded by `docker-compose.yml` without an entry in `.env.example` or the guide fails CI, and so does one that binds to no option. An option never wired into compose is invisible to these three tests. |
| Every option is read | `EveryOptionPropertyIsReadSomewhere` asserts every property of the options classes is read by code under `src`. |
| No credential in a derived key or digest, no forged log line | `PrincipalCacheKeyNeverContainsTheToken` asserts the principal cache key does not contain the token's secret; `CallerDigestNeverContainsTheCredential` asserts the caller digest holds neither the secret nor the id and is hex; `LogForgingTests` asserts a request path carrying a newline cannot start a log line; `ExceptionLogForgingTests` asserts the same for an exception (message, inner exception, aggregate member, stack frame, `ToString`) and for a logged value, through the console sink; `McpEchoTests` and `EchoSiteTests` assert a tool error repeats a hostile value on one line and cut, at each site they can drive, and `EchoSiteTests` reads the source of the tools to hold the rest. No test scans log calls for credentials. |
| Every endpoint checks a scope | `EveryEndpointRefusesAKeyWithNoScope` calls each mapped endpoint that needs authentication with a key that holds no scope and expects a 403. The routes that need no scope are listed in the test with the reason. |
| No unfiltered vector query | `VectorStoreRefusesAQueryWithNoCorpusFilter` asserts that `SearchAsync` throws on an empty scope. The other read methods take a chunk set and are reached from a request only after scope resolution; the indexer and the start-up passes (`PurgeUnsetChunksAsync`, the path-prefix backfill) also read without a corpus filter and answer no request. |
| Key scoping | `KeyScopingTests` and `AdminPasswordTests`; see [07](07-auth.md). |

Each guard is verified by **breaking the value and watching it go red**, then restoring it.
A guard that has never failed has not been shown to work. The failure mode is a check
that matches the wrong thing and is mistaken for coverage.

## Signing in without handling the password (development only)

Testing the UI end to end means being signed in, and the two obvious ways there are both
bad. A person types the password into the form every session; or whatever is driving the
browser reads it out of `.env` and types it, which puts a live credential into a
transcript, a shell history and a log.

`scripts/dev-token.py` is the third way. It reads `DEXICON_ADMIN_PASSWORD` from the
environment, or else from `.env`, exchanges it for a session at `/api/session` **inside the
script**, and hands only that session to the page. The password never leaves the process, and what does reach the browser
expires on its own and can be revoked. Nothing in between renders either value; the
operator sees a nonce and a byte count.

```bash
python scripts/dev-token.py
```

It proves the session carries `admin` before handing it over, by calling an admin-only
endpoint. That check is the point: an API key authenticates but can never hold `admin`
([D-28](decisions.md#d-28-an-admin-password-and-scoped-api-keys)), so a browser holding one
loads the shell and then 403s on every screen worth testing, which reads as a bug in the
app rather than a wrong credential. It then prints a one-line snippet to run in the console
of a Dexicon tab, and the page stores the session exactly where the sign-in form would:
`sessionStorage['dexicon.token']`.

A wrong password is answered slowly, because the endpoint throttles by a doubling delay:
up to 30 seconds is the guard working, not the script hanging. While other attempts are
being checked, the request waits for its turn, and the endpoint answers 429 if the wait runs out
(35 seconds by default). The two add up, to about 65 seconds.

What constrains it:

| Property | Why |
|---|---|
| Binds `127.0.0.1` | Nothing off the machine can reach it. `--bind` widens it, for the case where the browser is in another network namespace (WSL, a container) and cannot reach loopback on this host. It says so on stderr when you do, because the loopback bind is most of what makes this safe. |
| Single-use nonce in the path, compared in constant time | A page that guesses the port gets a 404, and a replay gets a 404. |
| `Access-Control-Allow-Origin` names one origin | A wildcard would let every page the browser has open read the token while it listens. |
| Serves once, then exits; `--timeout` bounds the wait | The window is seconds, not a session. |
| Refuses to share a port | `http.server` sets `SO_REUSEADDR`, and on Windows that lets a second instance bind the same port: two nonces, one socket, and a handover that silently lands nowhere. |

**This is a development tool and must not become a login mechanism.** It is not in the
image, it reads a file that only exists on a developer's machine, and production signs in
through the form on purpose.

## What an error is allowed to say

An MCP tool result is read by a model and often shown to a person, and a model may repeat
it. That makes it an API boundary like any other: a stack trace, an internal hostname or a
connection string crossing it is a disclosure, and one that can end up pasted into a
conversation elsewhere.

Audited 2026-09-17 by provoking each failure against the running stack.

| Probe | What comes back |
|---|---|
| Unknown corpus | `Unknown corpus 'x'. Corpora this key can reach: books, docs.`, naming only what this key reaches |
| Unknown file, `get_context` | The path and the corpus, nothing else. A value the caller sent is shown on one line and cut at 200 characters, with `...` after it: line breaks become spaces and other control characters become U+FFFD. The cut is made first, so a long value is not read in full. |
| Resolver errors (`Unknown corpus`, `No corpus named`, `has no chunk set`, `No source at`) | The caller's name is quoted up to 200 characters, as above, and only the first three of the names a caller asked for are quoted, then `(and N more)`. A list of corpora, sets or roots names up to 1,500 characters of them (each name cut at 200), ending at a whole name, then `(and N more)`. The tools hold the whole message to one line and 4,000 characters, plus `...` when it is cut, which a message built this way does not reach. A REST caller gets the same message as the `detail` of a 400. |
| Stored text a tool shows | A degraded reason, a search note, a corpus or source description, a file warning and a job error are held to one line and cut at 4,000 characters, with `...` after it. A caller's name, path or glob in an error is cut at 200 (above), and a list of names at 1,500. |
| Failure after `configure_corpus` saved the corpus | `Corpus 'x' was created, but preparing its index failed. Dexicon's log has the cause. …` The exception is logged and not repeated, because its message is the client's or the database's own text (the Qdrant client's reads `Status(StatusCode="Unavailable", Detail="Error connecting to subchannel.", DebugException="System.Net.Sockets.SocketException: …")`). |
| Embedding service down, `configure_corpus` creating a corpus | `The embedding service did not answer a probe of 'ollama/model'. The corpus was not created. Whoever runs Dexicon can see why in its log.` The provider's message goes to the log under the key's name. `POST /api/corpora` is an admin endpoint and returns it in full. The same goes for a path the workspace resolver refuses, which names where a link leads. |
| Line outside the file | `…has no content around line -9999; it spans lines 1-197.` |
| Unknown source filter | `No source at '../../etc' in the corpora searched.` |
| **Vector store down** (`search_index`) | `An error occurred invoking 'search_index'.`, with no message, no type, no host |
| **Vector store down** (REST) | RFC 9457 problem: `An error occurred while processing your request.` + a traceId |
| No `Authorization` header | 401 `Missing credentials` |
| Malformed token | 401 `Invalid credentials` |
| Well-formed unknown token | 401 `Invalid credentials`, **identical** in each case, so nothing says whether a token exists, is revoked or has expired |
| `POST /mcp` unauthenticated | 401 before any tool listing; the tool surface is not enumerable |
| A path that does not exist, or a method an endpoint does not take, with a credential | 404 or 405 with that endpoint's `Allow` (`Allow: POST` for `/mcp`), never the web UI page. Without a credential, any path outside the anonymous list is 401 ([07](07-auth.md#paths-served-without-a-credential)). |

Two properties this depends on, both of which should be re-checked:

- **Unhandled exceptions are redacted by the MCP SDK.** Only `McpException` has its message
  surfaced; anything else becomes `An error occurred invoking '<tool>'.` Every message a
  caller can read is therefore one this repository wrote for callers to read. That is the SDK's
  behaviour rather than a setting here, so **re-run the probes after upgrading
  `ModelContextProtocol`**, because the day it starts forwarding `ex.Message` is the day a
  Qdrant connection failure starts naming `dexicon-qdrant:6334` to a model.
- **The environment is Production.** `ASPNETCORE_ENVIRONMENT` is unset in the image and in
  compose, so the developer exception page is never added. Setting it to `Development` to
  debug something also turns stack traces on for every REST caller.

The detailed health endpoint (internal endpoints, model, dimensions, the count of corpora the key
reaches and the running job in one of them) is behind auth. The anonymous ones answer `{"status":"ok"}` and
`{"status":"ready","qdrant":true,"catalogue":true}`: enough for a container healthcheck and
a load balancer, and nothing about what is inside.

Errors that name a real internal address, such as `Could not list models from provider
'ollama': …`, reach any caller with `search`, through `/healthz` and `/api/embedding-models`.
`/healthz` already gives that caller the default provider's endpoint, and
`/api/embedding-models?provider=` can show the address of another configured one. That is where the
line sits on purpose: an operator debugging a provider needs the endpoint in the message.

## Container and network posture

Covered operationally in [09](09-deployment.md); the security-relevant points:

- Non-root (UID 10001), read-only rootfs, `cap_drop: ALL`, `no-new-privileges`.
- `/workspaces` mounted **read-only**, so Dexicon cannot write to source trees.
- No Docker socket. Ever. There is no feature that needs it.
- Qdrant and Ollama are not published to the host in the default compose file. Qdrant with
  no API key on an exposed port bypasses per-corpus scoping entirely.
- No outbound network calls at runtime other than Qdrant, Ollama, and an OpenAI or Azure
  OpenAI embedding provider where the operator has configured one
  ([04](04-ingestion.md#embedding-providers)). No telemetry and no update check. Models
  download in the Ollama container: the configured embedding model on first start
  (`scripts/provision-models.sh`), and any model an administrator pulls from the Embedding
  models screen.

## Input handling

| Risk | Mitigation |
|---|---|
| Path traversal via a workspace source path | Canonicalise, then assert the result is under `/workspaces`. A source path through a link is refused. The walk follows no links, and records each as `skipped` with the reason ([D-35](decisions.md#d-35-links-are-not-followed)). |
| Zip-bomb EPUB / OOXML | Partial. A file over `DEXICON__INDEXING__DOCUMENTMAXBYTES` (512 MB, compressed) is skipped, and a file that keeps reading is abandoned after `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS` (300 s). The XML entries of a DOCX, PPTX or EPUB are held to 256 MiB inflated in total (a 1 GiB deflate entry and a 1 GiB stored entry are refused at that), and an entry that is not XML is not read past its first buffer. Nothing bounds the number of entries, and the library's own load of a part that is not XML is unchanged, so a highly compressed non-XML part the library reads is not bounded. |
| Claude Code transcript with a very large number of messages, or hostile content | Partial. The file is read as a stream and a line over 16 MiB is skipped as it is read, but the document and one entry for each message are held in memory until the file ends. The bound is the document cap (512 MB) and the extraction clock (300 s), which is checked between reads. Measured on 100 MB files of the two shapes that hold most per byte, in a release build: 699,300 one-character messages that alternate between speakers (a header for every message), 21.3 million characters, 2.8 s, a peak working set of 228 MB; and 700,000 distinct queued messages that are never delivered, 15.3 million characters, 2.7 s, 290 MB. A file at the cap would peak at about 1.5 GB, and up to four extractions run at once (`MaxConcurrentExtractions`). Tag removal from a message is one pass (100,000 spans in one message took 71 s when each removal copied the text). A string that is not valid Unicode (a lone surrogate escape, bytes that are not UTF-8) drops the block that holds it and not the file. Any `.jsonl` file whose first records have the shape is taken as a transcript, and so has the document cap and no binary check. A file with no length (a named pipe, a device) is skipped as empty before it is opened. The 879 MB session measured is over the cap and is skipped; the same size read in 4.4 s at 159 MB ([04](04-ingestion.md#claude-code-session-transcripts)). |
| Malicious PDF | PdfPig is managed code. Extraction is abandoned after 300 s of reading (`DeadlineStream`). The clock is checked between reads, so a read that never returns, or a long computation between reads, is not bounded ([09](09-deployment.md)). |
| Deeply nested documents | Partial. A stack overflow ends the process and cannot be caught, so an upload that causes one leaves its bytes in `/data/blobs` until the next start deletes them, and ends the process again each time it is sent, and a workspace file ends it on every pass. **XML parts of a DOCX, PPTX and EPUB:** the Open XML SDK and VersOne.Epub recurse and ended the process at a few thousand nested elements, navigation points or lists. Every entry of the package is tried as XML by a streaming reader before either library sees the package, whatever the entry is called (a relationship or manifest can name a part `document.dat` or `toc.txt`), and nesting past 512 is refused. The XML is also held to 256 MiB inflated in total, because a 5.7 MB package was measured inflating to 1 GiB in an unreferenced entry and the reader scans about 60 MB/s, and to the extraction clock. **HTML**, a file or an EPUB chapter: the text walk keeps an explicit stack, AngleSharp 1.11.1 nests elements at most 512 deep, and the parse runs under a token that the extraction clock cancels. It stopped within 10 ms of the cancellation on markup opening 100,000 and 1,000,000 divs and on a 21 MB flat document (loaded machine); parsing the 1,000,000 divs to the end peaked at 562 MB of working set. The time bound is the clock. A document is limited to 1,000,000 tags, which does not bound memory for all markup. Parsing 1,000,000 tags of flat paragraphs, spans, list items and anchors with four attributes peaked at 0.65 to 0.72 GB of working set (markup included), 100 MB of paragraphs reached 10 GB on an earlier AngleSharp before the clock ended it, and a real 12 MB single-page specification holds about 300,000 tags. The limit is unmeasured on a corpus of real HTML. With a budget of 0 the parse is not bounded in time. The parse is awaited on the calling thread, so a starved thread pool could delay the cancellation (none was seen). The XML scan holds a single attribute value or text node in memory whole, about 4 to 5 times its inflated size (436 MB for a 100 MB value, about 1.1 GB at the byte budget); the budget, not a character limit, stops it, because a limit that raised an XML error would hand the part to the library unchecked. **PDF is not bounded.** A PDF whose page tree is nested deeply enough ends the process when the document is opened. The cause is a stack overflow in the PDF library, which cannot be caught, and the extraction clock does not stop it. The depth that does it depends on the file and the platform and is a few thousand levels. A crafted file can do this, on every upload of it and on every pass over a workspace folder that holds it. Only opening PDFs in a separate process would bound it. Until then, index and upload PDFs only from sources you trust, and keep the restart policy of the shipped compose file (`restart: unless-stopped`). Probed and fine at 100,000 levels or characters: the chunker on braces, an indented list 3,000 levels deep, headings, unclosed fences, nested brackets and a single 100,000-character line, in Markdown, C#, Python, JSON and plain text. A line of an ignore file or a glob over 500 characters is refused or skipped before it is parsed ([04](04-ingestion.md)). The workspace walk keeps its own stack. |
| Oversized upload | Partial. The upload endpoint reads the multipart body with a `MultipartReader` and streams each file to the blob store, which applies `DEXICON__UPLOAD__MAXFILEBYTES` (200 MB per file) as the bytes arrive, so nothing is buffered in `/tmp` (a tmpfs in the compose file). A 400 MB file measured an empty `/tmp` throughout, then a 400 response. The request as a whole is bounded at ten files at the cap plus 1 MiB of framing (2,098,200,576 bytes at the default): a larger body gets a `413` naming the bound, before it is read when `Content-Length` is declared and otherwise when it reaches the bound. A request is also read for at most ten file parts and one hundred multipart sections (form fields included); past either the application reads no more and answers with a request-level failure. A probe against Kestrel with the body-size limit unset, as `UploadAsync` sets it, found that the server reads and discards the unread rest of a request after the handler returns (2,500 MB accepted, above the 2,098,200,576 byte bound, and the connection was reused), and the same for a `413` answered from the declared `Content-Length` before any body byte was read (2,500 MB accepted). No cap on the discard was found up to 2,500 MB, so the bytes of such a request cross the network in full. A file refused for its size is read off the connection and discarded as well. Extraction of an uploaded file is abandoned after `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS` (300 s) of reading, and no document record is created for it; its bytes stay in the blob store until the next start deletes them. Each upload in flight holds one temp copy of its current file, at most the cap, under `/data/blobs`, and concurrent uploads are not limited. The caller needs `ingest` or the admin session. |
| Regex denial of service (custom boundary patterns) | Compiled with a 500 ms `matchTimeout`; timeout fails the job explicitly rather than falling back. |
| Stored content echoed into the UI | React escapes by default; syntax highlighting operates on text nodes, never `dangerouslySetInnerHTML`. |
| SSRF via configured endpoints | Endpoints come from the environment only, never from a request body or the UI. |

## Supply chain

- Central package management (`Directory.Packages.props`); one version per dependency.
- Dependabot for NuGet, npm, Docker base images, and GitHub Actions. It skips major versions
  of the packages and images that move with the target framework (`Microsoft.Extensions.*`,
  `Microsoft.EntityFrameworkCore*`, `Microsoft.AspNetCore.*`, `Serilog.AspNetCore`, `dotnet/sdk`,
  `dotnet/aspnet`)
  and of `node`, minor and major versions of `Microsoft.CodeAnalysis.CSharp`, and TypeScript 7
  and later, each with the reason in `.github/dependabot.yml`; those move by hand.
- `global.json` holds the build to the newest installed 11.0 SDK, and the CI build job fails
  when `dotnet --version` is not 11.
- A Dependabot pull request with a patch or minor update, or a Docker digest refresh, gets
  GitHub auto-merge from `.github/workflows/dependabot-automerge.yml` and merges when the
  required checks pass. A major update, or a bump of an action that workflow uses, stays
  open for review. The workflow reads only the structured output of
  `dependabot/fetch-metadata`, never pull request text. It enables auto-merge with a GitHub
  App token (the `AUTOMERGE_APP_CLIENT_ID` and `AUTOMERGE_APP_PRIVATE_KEY` Dependabot
  secrets), because a merge made on behalf of `GITHUB_TOKEN` starts no push-triggered
  workflows. The key sits in a second job that runs no code a Dependabot branch can change.
- CI: `dotnet list package --vulnerable --include-transitive` and `npm audit`, both failing
  the build on high severity. `npm audit --omit=dev` runs first, then `npm audit` over all npm
  dependencies. `Dexicon.Core` takes `Microsoft.Extensions.Caching.Memory`,
  `DependencyInjection.Abstractions`, `Hosting.Abstractions`, `Http` and `Logging.Abstractions`
  from the ASP.NET Core shared framework, so `dotnet list package` does not report them; they
  update with the digest of the `aspnet` base image.
- CodeQL for C# and TypeScript on pull requests, on `main`, and weekly.
- Release builds publish an SBOM (BuildKit, `sbom: true`) and pin base images by digest.
- Every third-party extraction library is permissively licensed and listed with its licence
  in [04](04-ingestion.md#extraction).

### Licence review of the dependency tree

Reviewed 2026-12-29, with the npm counts retaken on 2026-12-30, over the whole transitive graph, from each package's own metadata: the `.nuspec` for NuGet and
`package.json` for npm. Where a package declares a licence file, the file was read. `scripts/licence-review.py` produces
the counts and fails when a list is empty or a licence cannot be identified. A package counts once for each version.

| NuGet licence | Restored, all projects | Ships in the server |
|---|---:|---:|
| MIT | 81 | 25 |
| Apache-2.0 | 31 | 21 |
| BSD-3-Clause | 2 | 1 |
| Public domain (`SQLite`) | 1 | 1 |
| Unlicense (`VersOne.Epub`) | 1 | 1 |
| Total | 116 | 49 |

"Ships" means named in the published `Dexicon.deps.json`. `OllamaSharp` and `SQLite` declare a licence file in place of
an SPDX expression: `OllamaSharp`'s is MIT, and `SQLite`'s says it is public domain.

| npm licence | In `package-lock.json`, all platforms | Installed on Windows x64 | `npm ls --omit=dev` | Bundled into the web UI |
|---|---:|---:|---:|---:|
| MIT | 257 | 231 | 83 | 46 |
| MPL-2.0 | 12 | 2 | 0 | 0 |
| ISC | 8 | 8 | 1 | 1 |
| Apache-2.0 | 6 | 6 | 1 | 1 |
| BSD-2-Clause | 3 | 3 | 0 | 0 |
| BSD-3-Clause | 2 | 2 | 0 | 0 |
| 0BSD (`tslib`) | 2 | 2 | 1 | 1 |
| BlueOak-1.0.0 (`lru-cache`) | 1 | 1 | 0 | 0 |
| Python-2.0 (`argparse`) | 1 | 1 | 0 | 0 |
| Total | 292 | 256 | 86 | 49 |

"Bundled" is Vite's own list of the packages in the JavaScript it wrote. The CSS also holds styles from `tailwindcss` and
`tw-animate-css` (both MIT), and the components under `clients/web-ui/src/components/ui` were generated from shadcn/ui
(MIT).

No package in either graph is under GPL, LGPL, AGPL, SSPL or the Commons Clause. The one copyleft licence is MPL-2.0, on
`lightningcss` and its builds for each platform, which transform CSS at build time and are not shipped. No package that
was also present at the previous review (2026-09-17, commit `742f69cd`) has changed its licence.

These statements cover the NuGet and npm graphs. The container image holds more than that.

### What the container image contains

`ghcr.io/merp4/dexicon` is built on Microsoft's ASP.NET runtime image for Alpine, and the Dockerfile adds `git`. The
published 0.13.0 image for `linux/amd64` holds 30 Alpine packages (the `arm64` image was not read):

| Declared licence | Packages |
|---|---|
| GPL-2.0-only | `alpine-baselayout`, `alpine-baselayout-data`, `apk-tools`, `libapk`, `busybox`, `busybox-binsh`, `ssl_client`, `git`, `git-init-template`, `scanelf` |
| Includes a GPL or LGPL part | `libgcc`, `libstdc++` (GPL-2.0-or-later and LGPL-2.1-or-later), `musl-utils` (MIT, BSD-2-Clause and GPL-2.0-or-later) |
| A choice that includes GPL | `libidn2`, `libunistring` (GPL-2.0-or-later or LGPL-3.0-or-later), `zstd-libs` (BSD-3-Clause or GPL-2.0-or-later) |
| MPL-2.0 and MIT | `ca-certificates-bundle` |
| MIT, Apache-2.0, BSD, curl or Zlib | `alpine-keys`, `alpine-release`, `brotli-libs`, `c-ares`, `libexpat`, `libpsl`, `musl`, `nghttp2-libs`, `libcrypto3`, `libssl3`, `libcurl`, `pcre2`, `zlib` |

These are the licences in Alpine's package database. Dexicon runs `git` as a separate program and links none of these GPL
packages into its own code, and GPL-2.0 section 2 says that putting separate works on one distribution medium does not
bring them under the GPL. The .NET runtime does load `libgcc` and `libstdc++`, which GCC distributes under the GPL with
the [Runtime Library Exception](https://www.gnu.org/licenses/gcc-exception-3.1.html); Alpine's licence string does not
mention it. Dexicon stays Apache-2.0. The GPL's conditions still apply to whoever distributes the image.

The image also holds the .NET runtime (MIT), with its notices in `/usr/share/dotnet`. It holds no embedding model.

Images built from this review onwards also hold:

| Path | Contents |
|---|---|
| `/app/LICENSE`, `/app/NOTICE` | Dexicon's licence and copyright notice |
| `/app/third-party/nuget.txt` | Each shipped NuGet package with its copyright or authors and its licence, the notice files from the package, notices copied from some projects' repositories, and the licence texts |
| `/app/wwwroot/third-party-licenses.txt` | The licence text of each bundled npm package, written by Vite. The server serves it at `/third-party-licenses.txt` |
| `/app/wwwroot/third-party-licenses-other.txt` | The notices for the CSS packages and the shadcn/ui components |
| `/app/third-party/alpine-packages.txt` | Each Alpine package in that build, its version, declared licence and the commit of its build recipe |
| `/app/third-party/licences/` | The GPL-2.0, GPL-3.0, LGPL-2.1, LGPL-3.0 and MPL-2.0 texts |
| `/app/third-party/SOURCE-OFFER.txt` | The written offer of the source of the GPL, LGPL and MPL packages, and directions to the source of `libgcc` and `libstdc++` |

The images up to and including 0.13.0 hold none of these. They carry the .NET runtime's notices and, at the top of the
CSS file, a one-line Tailwind banner.

GPL-2.0 section 3 asks a distributor of binaries to supply the source with them, or to make a written offer, valid for
at least three years, to supply it. `SOURCE-OFFER.txt` is that offer, and every image built from this repository carries
it. `libidn2` and `libunistring` are taken under GPL-2.0, so the offer serves them.

`libgcc` and `libstdc++` need something else. GCC distributes them under GPL-3.0-or-later with the Runtime Library
Exception, and for a download GPL-3.0 section 6(d) asks for directions to source that can be fetched now, where a
written offer is not enough. `SOURCE-OFFER.txt` gives those directions.

A request arrives as an issue naming an image and some packages. To answer it, read each package's source package and
build recipe commit from that image's `alpine-packages.txt`, take the recipe and its patches from Alpine's
[aports](https://gitlab.alpinelinux.org/alpine/aports) at that commit, download the source archives the recipe names,
and send all of it. The project keeps no copy of the sources, so this depends on aports and the upstream archives still
being available.

Two things are not done:

- **The offer in older images.** Images published before the offer was added do not carry it.
- **Copyright notices of the Alpine packages.** Alpine's binary packages do not include them, and the MIT and BSD
  licences ask for them to accompany copies. The image lists each package and its project, without the notices.

This is a reading of the licence texts, not legal advice.

### Embedding models

Dexicon distributes no model: Ollama downloads the one configured. Its terms apply to whoever runs it. A hosted model,
such as `text-embedding-3-small`, is under its provider's service terms. For the models Ollama runs, these are the
licences each model's Hugging Face page declared on 2026-12-29:

| Model | Terms |
|---|---|
| `embeddinggemma` (the default) | [Gemma Terms of Use](https://ai.google.dev/gemma/terms), which are not an open-source licence: they restrict some uses and set conditions on passing the model on |
| `embeddinggemma-2`, `nomic-embed-text`, `nomic-embed-text-v2-moe`, `mxbai-embed-large`, `all-minilm`, `snowflake-arctic-embed`, `qwen3-embedding`, `granite-embedding` | Apache-2.0 |
| `bge-m3`, `bge-large` | MIT |

For a family with several sizes, one of them was read. Check the page of the model you pull.

### Running the review again

After a dependency change that adds a package, run `scripts/licence-review.py`; its first lines give the commands.

Each image build generates `nuget.txt`, `third-party-licenses.txt` and `alpine-packages.txt` from what it ships. A new
licence among the NuGet packages, or a licence file the script does not recognise, fails the build until
`scripts/third-party-notices.py` is updated.

Three sets of files are written by hand and copied into the image, and nothing detects that one is missing: the notices
from projects' repositories (`scripts/notices/upstream/`), `third-party-licenses-other.txt` for CSS packages and
shadcn/ui, and the licence texts in `scripts/notices/image-licences/`. Check them when you add a dependency.

The Alpine table above is a record of one image: `alpine-packages.txt` in an image is the list for that image.

## What a history corpus holds

A key that reaches a history corpus reads the repository's history, not its current tree.
With `includeDiff` on, that can include the content of files committed and later removed,
a credential committed by mistake and deleted in the next commit among them: wherever the
include globs reach, and in every commit whose patch is within `maxDiffBytes` (64 KiB
unless set). With the diff off, what remains is what `includeMessage` and
`includeStat` keep, which by default is every commit message and every changed path.
`.gitignore` only ever kept out what it listed at the time, and a history source takes no
exclude globs for its commits, so its include globs are the only narrowing ([04](04-ingestion.md#git-history-a-repositorys-commits)). Scan a
repository's full history before indexing it with the diff on; this repository's CI runs
gitleaks over its own for the same reason.

With `includeStashes` on (off by default), the source also indexes each stash and each
distinct version of an untracked file a stash holds (`git stash -u`), which no commit
contains: an untracked credential file that git's ignore rules did not cover when it was
stashed becomes searchable. An untracked file is left out when git's ignore rules, read from
disk when the pass runs, cover its path (`git stash --all` records ignored files such as
`.env`), when the exclude globs the source follows cover it, and when it is empty, over the
size cap or binary. At most 500 untracked paths per stash and 10,000 file documents per source are read.
Removing the source removes its stash documents and their vectors.

## What a transcript corpus holds

A Claude Code transcript records a session as the harness saw it: what the user typed, what the assistant answered,
every tool call with its input and its output, and the files the tools read. What a person pasted into the session, and
what a command printed, is in the file. The index keeps the conversation and one line for each tool call
([04](04-ingestion.md#claude-code-session-transcripts)), and a key that reaches the corpus reads those with the
file's path, which carries the directory name Claude Code derived from the working directory (such as
`C--Users-name-source-repos-app`). The corpus's key scopes decide who reads it, as for any corpus ([07](07-auth.md)).

Measured over 1,067 transcripts with nine patterns (GitHub tokens, AWS access key ids, `sk-` style keys, private key
blocks, JWTs, bearer tokens, Slack tokens, Google API keys, and `password`, `secret` or `api_key` followed by `:` or
`=` and a value of eight characters or more):

| | files with a match | password-like | AWS key id | `sk-` style | private key block | bearer |
|---|---:|---:|---:|---:|---:|---:|
| the transcripts as written | 355 | 3,869 | 25 | 22 | 5 | 49 |
| the documents the extractor writes | 29 | 70 | 0 | 0 | 2 | 3 |

These are pattern matches. Some are not secrets, such as code that discusses a setting, and none of the matches was
opened. The extractor leaves out tool results and attachments, which is where most were, and not what a person or the
assistant wrote, so a pasted credential in a message is indexed. No GitHub token, JWT, Slack token or Google API key
matched in either. Scan the folder before mounting it; this repository's CI runs gitleaks over its own history for
the same reason.

Two things limit what a transcript corpus exposes. A source can leave a project out with an exclude glob on its
directory name, and removing the source removes its documents and vectors. Neither changes a transcript on disk, which
Dexicon reads and never writes.

## What the search log holds

The catalogue keeps a row for each search that ran ([D-52](decisions.md#d-52-every-search-that-ran-is-recorded-and-an-administrator-can-read-the-record)):
who asked, by which surface, the query text and the text of each filter (path, source, language, symbol, section and phrase), each cut at
500 characters, the result limit, how many hits came back and how long it took. The
per-prompt hook ([12](12-clients.md#hooks-for-claude-code)), where it is registered, sends every prompt it handles, in
full, as the query, and an agent's own MCP queries are stored whether or not the hook is there, so rows hold what was typed
into a prompt or a query, a pasted credential included. Only an administrator can read them, through the Search history
screen or `GET /api/searches`, and a key cannot, whatever its scopes.

The rows are in `catalog.db` and in every backup of it, for `DEXICON__SEARCHLOG__RETENTIONDAYS` days (30 by default; `0` or
fewer keeps them without limit). `DEXICON__SEARCHLOG__STOREQUERYTEXT=false` keeps each query's length and drops its text and the filters' text, and
`DEXICON__SEARCHLOG__ENABLED=false` records nothing. Neither removes rows already written: those leave with retention, or
by deleting rows from `search_log`. Scrub a backup before it leaves this machine, as for any file that holds what was
indexed.

The web UI keeps the search it shows in the address ([08](08-ui.md#shell)), so the browser's history holds the query and filter
text of searches run there, whatever `DEXICON__SEARCHLOG__STOREQUERYTEXT` says. The text is in the URL's fragment, which the browser
does not send to the server. Signing out leaves earlier history entries as they were; clearing the browser's history removes them.

## What the configuration file holds

`GET /api/config/export` and the Settings button write the configuration as one JSON file
([D-53](decisions.md#d-53-the-configuration-can-be-downloaded-as-a-file)). It holds the name, scopes, reach and expiry of every key
that is not revoked, the path of every workspace and history source (an upload source is left out, and so is a history source whose stored options cannot be read), the filters and options of each, and the templates and notes of every
saved model profile. It holds no key secret and no hash (a secret exists only as a hash in the catalogue), no admin password, no id
and no indexed content. Text typed into a description, a note, a template or a boundary pattern is written as typed, so a secret
pasted into one is in the file. Only an administrator can fetch it, and the response is marked `Cache-Control: no-store`. Treat a
saved copy as you treat the Access page.

## Repository files, present at first push

`SECURITY.md` (how to report, expected response time, supported versions) ·
`LICENSE` ([D-14](decisions.md#d-14-licence)) · `CONTRIBUTING.md` ·
`CODE_OF_CONDUCT.md` · `.github/workflows/ci.yml` · `.github/dependabot.yml` ·
`.gitleaks.toml` · `.githooks/pre-commit`.

## Threat model

Dexicon is a local developer tool with per-key scoping. It is not a multi-tenant SaaS
boundary, and describing it as one would invite uses it cannot carry.

What is and is not defended is listed in
[SECURITY.md](../SECURITY.md#what-dexicon-defends-against), next to how to report a
problem. Everything above is how those lines are enforced.
