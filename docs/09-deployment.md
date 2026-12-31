# Deployment

## Getting started

```bash
git clone https://github.com/Merp4/dexicon && cd dexicon
cp .env.example .env          # edit WORKSPACE_ROOT to point at your code
docker compose up -d
docker compose logs dexicon | grep -A 2 "admin password"
```

The first `up -d` waits for Ollama to pull the embedding model (a few hundred megabytes;
the health check allows about ten minutes). The password is generated on the first start
and printed once, in double quotes, two lines below a box headed `Dexicon admin password`.
In PowerShell: `docker compose logs dexicon | Select-String "admin password" -Context 0,2`.

Open http://localhost:8477, sign in with the password (without the quotes), add a corpus
pointing at a folder under `/workspaces`, and wait for the first index. Then issue a key
under **Access**, choosing the corpora it may reach. The dialog hands you the command:

```bash
claude mcp add --transport http dexicon http://localhost:8477/mcp --header "Authorization: Bearer dex_..." --scope user
```

Nothing else. If a first run needs more steps than that, the first run is the bug.

## Compose

`docker-compose.yml` defines the complete deployment. Abridged below: the file also passes
every setting listed under [Configuration](#configuration), and comments most lines.

```yaml
name: dexicon          # sets the network (dexicon_default), volume, and container prefixes

# Defined once and referenced by the server and the client, so they cannot drift apart.
# Never empty: see "The Qdrant API key must never be blank" below.
x-qdrant-api-key: &qdrant-api-key ${QDRANT_API_KEY:-dexicon-local-dev-key}

services:
  dexicon:
    image: ghcr.io/${DEXICON_OWNER:-merp4}/dexicon:${DEXICON_TAG:-latest}
    build: { context: ., dockerfile: Dockerfile }
    restart: unless-stopped
    ports:
      # The ONLY published port in the stack, and loopback-bound by default.
      - "${DEXICON_BIND:-127.0.0.1}:${DEXICON_PORT:-8477}:8477"
    environment:
      # Service names are namespaced so these resolve unambiguously even if this
      # stack is ever attached to a shared network. See "Routing" below.
      DEXICON__QDRANT__ENDPOINT: http://dexicon-qdrant:6334
      DEXICON__QDRANT__APIKEY: *qdrant-api-key
      DEXICON__OLLAMA__ENDPOINT: http://dexicon-ollama:11434
      DEXICON__EMBEDDING__MODEL: ${DEXICON_EMBEDDING_MODEL:-embeddinggemma}
      # ... embedding, indexing, upload and log settings: see "Configuration"
      DEXICON__ADMIN__PASSWORD: ${DEXICON_ADMIN_PASSWORD:-}
      DEXICON__BOOTSTRAP__TOKEN: ${DEXICON_BOOTSTRAP_TOKEN:-}
    volumes:
      - dexicon_data:/data
      - ${WORKSPACE_ROOT:-./workspaces}:/workspaces:ro
    depends_on:
      dexicon-qdrant: { condition: service_healthy }
      dexicon-ollama: { condition: service_healthy }
    healthcheck:
      # busybox wget, present in the alpine runtime image. Deliberately not curl
      # (not installed) and not a custom /app/healthcheck binary (nothing builds one).
      test: ["CMD-SHELL", "wget -qO- http://127.0.0.1:8477/healthz/live || exit 1"]
      interval: 15s
      timeout: 3s
      retries: 5
      start_period: 20s
    read_only: true
    tmpfs: [/tmp]
    security_opt: ["no-new-privileges:true"]
    cap_drop: [ALL]

  dexicon-qdrant:
    image: qdrant/qdrant:${QDRANT_TAG:-v1.21.0}     # pinned, not :latest
    restart: unless-stopped
    volumes:
      - qdrant_data:/qdrant/storage
    environment:
      QDRANT__SERVICE__API_KEY: *qdrant-api-key
      QDRANT__SERVICE__GRPC_PORT: "6334"
    healthcheck:
      test: ["CMD-SHELL", "bash -c ':> /dev/tcp/127.0.0.1/6333' || exit 1"]
      interval: 10s
      timeout: 3s
      retries: 10
    # no ports: container-network only. Never publish; see "Exposure".

  dexicon-ollama:
    image: ollama/ollama:${OLLAMA_TAG:-0.40.25}
    restart: unless-stopped
    volumes:
      - ollama_data:/root/.ollama
      - ./scripts/provision-models.sh:/provision.sh:ro
    entrypoint: ["/bin/sh", "/provision.sh"]   # pulls the embedding model, then serves
    environment:
      OLLAMA_HOST: 0.0.0.0
      DEXICON_EMBEDDING_MODEL: ${DEXICON_EMBEDDING_MODEL:-embeddinggemma}
      OLLAMA_NUM_PARALLEL: ${OLLAMA_NUM_PARALLEL:-4}   # see "Configuration"
      OLLAMA_KEEP_ALIVE: ${OLLAMA_KEEP_ALIVE:-5m}      # see "Sharing the GPU"
    healthcheck:
      # Readiness means the MODEL is present, not merely that the daemon answers.
      # Without this, Dexicon starts indexing against a model still downloading and
      # its first files fail to embed, which reads as a bug.
      test: ["CMD-SHELL", "ollama list | grep -q \"${DEXICON_EMBEDDING_MODEL:-embeddinggemma}\" || exit 1"]
      interval: 15s
      timeout: 5s
      retries: 40          # first run pulls the model; allow ~10 minutes
      start_period: 30s
    # no ports: container-network only.

volumes:          # left unnamed: Compose prefixes them with the project name (dexicon)
  dexicon_data: {}
  qdrant_data:  {}
  ollama_data:  {}
```

The project name comes from `name:` in the file, unless `COMPOSE_PROJECT_NAME` (in `.env` or
the shell) or `-p` overrides it. A second checkout on the same machine needs its own
`COMPOSE_PROJECT_NAME`; otherwise it shares the first one's volumes and container names.

### Overlays

| File | Purpose |
|---|---|
| `docker-compose.gpu.yml` | Adds `deploy.resources.reservations.devices` for NVIDIA to `dexicon-ollama`. Opt-in: `docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d`. |
| `docker-compose.debug.yml` | Publishes Qdrant on **16333** (HTTP) and **16334** (gRPC) and Ollama on **21434**: deliberately not their standard ports, so it cannot collide with a stock Qdrant or Ollama already running on the host. Loopback-bound. Never part of the default up. |
| `docker-compose.external.yml` | Drops `dexicon-ollama` and points at an instance you already run. `DEXICON_QDRANT_ENDPOINT` redirects the vector store too, though the in-stack Qdrant is left running by default. |
| `docker-compose.no-ollama.yml` | Does not start `dexicon-ollama` (stop one that is already running) and configures one OpenAI-compatible provider, or OpenAI, from `.env`. See [ingestion](04-ingestion.md#moving-an-existing-install-off-ollama). |

The base file stays boring and complete. Overlays carry everything that is a choice.

### Sharing the GPU

Ollama keeps the embedding model loaded for five minutes after its last request. If other
work on the machine needs that memory, set a shorter time in `.env` and run
`docker compose up -d`:

```
OLLAMA_KEEP_ALIVE=30s
```

Searches, uploads, an indexing pass with something to embed and a full reindex load the model,
as do setting up a corpus or chunk set and testing a model's limits. Dexicon also loads it by
itself: at start-up and at its six-hourly model check. A scheduled refresh with nothing to embed
does not, and neither does `/healthz`, which the web UI polls: for Ollama it asks for the model
list. The model is unloaded once the set time passes with no request. The
first request after that waits while the model loads again. Dexicon allows Ollama two minutes
per request (`DEXICON__OLLAMA__TIMEOUT`).

Measured with `embeddinggemma` and Ollama 0.40.23 on an RTX 5070 Ti that another job was also
using: unloading freed about 500 MiB, and six embedding requests to the unloaded model took 4 to 15 seconds,
four of them under 5, against about 10 ms loaded. CPU-only was not measured.

With a refresh interval (`DEXICON_INDEXING_REFRESHMINUTES`) above `0` and shorter than the
keep-alive, refreshes alone keep the model loaded only while those with something to embed come
less than the keep-alive apart. `0` for the keep-alive
unloads as soon as a request is answered, so later requests load it again; `-1` never unloads.

The Claude Code per-prompt hook waits 10 seconds by default (`DEXICON_TIMEOUT`, see
[hooks/claude](../hooks/claude/README.md)), so a prompt whose search has to load the model can
get no context. Raise it if you shorten the keep-alive.

The setting reaches the in-stack Ollama only: with `docker-compose.external.yml`, set
`OLLAMA_KEEP_ALIVE` on your own instance. Compose takes a value exported in the shell over
the one in `.env`, which applies if you have one set for a native Ollama.

## Running without Docker

Dexicon can run from source, with Qdrant as a native program and embeddings from a server you
already have or from OpenAI. Compose remains the recommended setup: it pins versions, provisions
the model, restarts services, confines the process and mounts your files read-only. Natively,
nothing makes them read-only: Dexicon runs with your account's access.

These steps have been tried on Windows, with embeddings from OpenAI and from Ollama, a llama.cpp
server and Text Embeddings Inference, the last two running in containers. Linux and macOS have not
been tried.

You need the .NET 11 SDK, Node 26, `git`, and Qdrant v1.21.0 from
[its releases](https://github.com/qdrant/qdrant/releases/tag/v1.21.0).

Check out the newest release (`git checkout v<version>`), then build from the repository root:

```powershell
cd clients/web-ui
npm ci
npm run build
cd ../..
dotnet publish src/Dexicon -c Release -o publish /p:OpenApiGenerateDocumentsOnBuild=false
Copy-Item clients/web-ui/dist/* publish/wwwroot -Recurse -Force
```

Start Qdrant in its own terminal. It keeps its data in `storage` under the folder it is started
from. On Windows, keep that path short, for example `$env:USERPROFILE\qdrant`: Qdrant creates
deeply nested folders, and creating a corpus fails when the full path is too long. Bind it to
loopback and give it a key:

```powershell
$env:QDRANT__SERVICE__HOST = '127.0.0.1'
$env:QDRANT__SERVICE__API_KEY = '<a long random value>'
./qdrant.exe
```

These settings last only as long as the terminal. Set them again before starting Qdrant in a new
one: without them it listens on every network interface and asks for no key.

Start Dexicon in a second terminal, from the `publish` folder. Its settings also last only as long
as the terminal, so set them again before each start: without them it looks for its data in `\data`
on the current drive. Keep `ASPNETCORE_URLS` and `DEXICON__QDRANT__ENDPOINT` on `127.0.0.1` unless
you have read [Exposure](#exposure):

```powershell
$env:ASPNETCORE_URLS = 'http://127.0.0.1:8477'
$env:DEXICON__QDRANT__ENDPOINT = 'http://127.0.0.1:6334'
$env:DEXICON__QDRANT__APIKEY = '<the same value>'
$env:DEXICON__STORAGE__DATAPATH = "$env:LOCALAPPDATA/dexicon/data"
$env:DEXICON__INDEXING__WORKSPACEROOT = '<the folder that holds what you want indexed>'
$env:DEXICON__EMBEDDING__PROVIDER = 'external'
$env:DEXICON__EMBEDDING__MODEL = '<model name>'
$env:DEXICON__EMBEDDING__PROVIDERS__external__KIND = 'OpenAI'
$env:DEXICON__EMBEDDING__PROVIDERS__external__ENDPOINT = 'http://127.0.0.1:8080/v1'
$env:DEXICON__EMBEDDING__PROVIDERS__external__MODELS__0 = '<model name>'
./Dexicon.exe
```

- Only folders under `WORKSPACEROOT` can be indexed, and links and junctions inside it are not
  followed. Where the app says `WORKSPACE_ROOT`, change this variable.
- Keep the data folder inside your user profile. A new folder directly under `C:\` can be changed by
  other accounts on the machine.
- For OpenAI, leave `ENDPOINT` unset and set
  `DEXICON__EMBEDDING__PROVIDERS__external__APIKEY`.
- For an Ollama you run yourself, leave out the five `EMBEDDING` lines, set
  `DEXICON__OLLAMA__ENDPOINT` to it, and pull `embeddinggemma`.
- The admin password is printed once on first run. Set `DEXICON__ADMIN__PASSWORD` to choose it. The
  advice in the log and on the sign-in page about Docker and `.env` applies to Compose.
- Folders are not re-read on a timer unless `DEXICON__INDEXING__REFRESHMINUTES` is set.
- Compose reads `.env`; a native run does not. Set each setting as an environment variable, using
  the names in the second column under [Configuration](#configuration). Set the port with
  `ASPNETCORE_URLS`.

To upgrade, read the first step of [Upgrading](#upgrading). Stop Dexicon and then Qdrant, and copy
both the data folder and Qdrant's `storage`; restoring means putting both copies back together, with the
release and Qdrant version they were made with. Migrations run at startup and do not reverse. Check out the new release, delete `publish` and build
again. If the release uses a newer Qdrant, replace `qdrant.exe` too, one minor version at a time.

## Exposure

**`dexicon` is the only service that publishes a port, and it binds to `127.0.0.1` by
default.** Qdrant and Ollama have no `ports:` mapping at all; they are reachable only on
the project's own bridge network.

This is not fastidiousness. Qdrant's stock configuration has **no authentication**, so a
published 6333 is an open read/write door to every corpus, and no amount of
application-layer key scoping ([07](07-auth.md)) survives it. `QDRANT_API_KEY` is
supported and recommended for anything beyond one trusted machine.

It also avoids a collision that will otherwise happen on any developer machine: 6333, 6334
and 11434 are the standard ports for Qdrant and Ollama, and anyone likely to want Dexicon
is likely to already be running one of them. Two stacks both claiming 11434 fail at
`docker compose up` with a port-in-use error; worse, if the other stack started first,
the port belongs to it without any indication. Publishing nothing avoids the question. The
debug overlay uses non-standard host ports for the same reason.

The default host port is **8477** rather than 8080, on the same principle: 8080 is the
most contended port on a development machine, and the resulting failure is hard to
diagnose.

### The Qdrant API key must never be blank

Found in the M0 spike, and it would have broken every first run.

**Qdrant enables authentication on the *presence* of `QDRANT__SERVICE__API_KEY`, not on it
having a value.** Setting it to an empty string, the natural result of
`${QDRANT_API_KEY:-}` with a blank `.env`, turns auth **on** with a key nothing can
present, and every request gets a 401, including Qdrant's own dashboard:

```
$ curl http://127.0.0.1:16333/collections
401 Unauthorized: "Must provide an API key or an Authorization bearer token"
```

`docker-compose.yml` therefore defines the key once as a YAML anchor with a non-empty
development default, referenced by both the server and Dexicon's client so the two cannot
drift:

```yaml
x-qdrant-api-key: &qdrant-api-key ${QDRANT_API_KEY:-dexicon-local-dev-key}
```

`.env.example` ships the `QDRANT_API_KEY` line **commented out** rather than blank, for the
same reason. Override it with a real key (`openssl rand -base64 32`) for anything beyond
one trusted machine. The default is not a secret and is not treated as one; it is defence
in depth behind a port that is never published.

## Routing: ensuring the endpoint reaches the intended container

The dependency services are named `dexicon-qdrant` and `dexicon-ollama`, not `qdrant` and
`ollama`, and the endpoints use those names.

Within a single Compose project this is belt-and-braces: service DNS is scoped to the
project's own network, so bare `qdrant` would resolve correctly. It stops being
belt-and-braces once the stack touches a shared network, which happens when joining an
`external:` network to reuse a GPU Ollama. On a
shared network a generic service name can resolve to somebody else's container, and the
failure is quiet: embeddings succeed, come from a different model, and land in a collection
whose dimensions no longer mean what the catalogue says they mean.

Two properties keep that from mattering:

1. **Namespaced service names.** `dexicon-ollama` is unambiguous on any network.
2. **Namespaced Qdrant collections.** Everything Dexicon creates is prefixed `dexicon__`
   ([03](03-data-model.md)), so even pointing at a Qdrant shared with another product
   cannot collide with another application's collections.

A startup probe also calls both endpoints and logs what answered:
`Qdrant reachable at <endpoint>` and
`Embedding provider '<name>' reachable, model <model> (<n>d)`, where the dimension count is
what the model returned for a test input. A failure of either is logged as an error and
startup continues. While Qdrant does not answer, search fails. While the embedding endpoint
does not answer, search falls back to keyword matching and files fail to embed (after two
retries) until it recovers.

### Reusing an Ollama you already run

`docker-compose.external.yml` drops `dexicon-ollama` and points at an existing instance.
This is useful when models are already pulled and a GPU is configured, since the in-stack
Ollama would otherwise re-download them into its own volume.

`--profile in-stack` brings the local Ollama back without editing anything, which is the
quickest way to tell a configuration problem from a reachability one.

```yaml
services:
  dexicon:
    environment:
      DEXICON__OLLAMA__ENDPOINT: ${DEXICON_OLLAMA_ENDPOINT:-http://host.docker.internal:11434}
    extra_hosts:
      - "host.docker.internal:host-gateway"   # required on Linux; a no-op elsewhere
    depends_on: !reset []                      # nothing local to wait for
```

`!reset` is a Compose tag that older releases do not recognise. The overlay also reads
`DEXICON_QDRANT_ENDPOINT` to redirect the vector store, which defaults to the in-stack Qdrant.

Pointing at another Compose stack's Ollama (`http://other-stack-ollama:11434`)
additionally requires that stack's network to be declared `external: true` here. Use the
container's real name, never a bare service alias, for the reason above.

## Indexing a tree outside the workspace root

A git-history source over a repository in the mount follows what the host's git leaves
there, since the mount is read-only and Dexicon does not fetch. To follow a remote, keep
the checkout current from the host; [04](04-ingestion.md#following-a-remote-without-dexicon-fetching)
shows two ways.

`WORKSPACE_ROOT` is the only thing the indexer can see, and it is one directory. To index
a second tree, such as a folder of documents or another checkout, mount it
*underneath* the root:

```yaml
# docker-compose.override.yml: NOT committed; see .gitignore
services:
  dexicon:
    volumes:
      - /path/to/books:/workspaces/books:ro
```

Compose applies `docker-compose.override.yml` automatically, with no `-f` flags. That is
what makes it convenient locally and wrong to commit: it names paths that exist on one
machine. The committed overlays, `docker-compose.gpu.yml`, `docker-compose.debug.yml` and
`docker-compose.external.yml`, are opt-in by name for the same reason.

**The automatic override stops being automatic the moment you pass `-f`.** Compose loads
it only when you name no files at all, so combining it with the GPU overlay means naming
all three:

```bash
docker compose -f docker-compose.yml -f docker-compose.gpu.yml -f docker-compose.override.yml up -d
```

If this is wrong the container starts normally with the mount absent, because the
empty mountpoint directory is still there, so the path exists and lists as empty rather
than erroring.

Two things that are not obvious:

- **The mountpoint must already exist on the host.** `/workspaces` is bind-mounted
  read-only, so Docker cannot create `/workspaces/books` inside it and the container
  fails to start with `read-only file system`. Create the empty directory under
  `WORKSPACE_ROOT` first.
- **Order is by depth, not by declaration.** Docker mounts `/workspaces` before
  `/workspaces/books`, so the nested mount lands on top of the parent rather than being
  hidden by it.

Read-only is not decoration. Dexicon reads your files and is structurally incapable of
writing to them; keep the `:ro` when you add a mount.

### Indexing Claude Code transcripts

Claude Code keeps a transcript of every session and every subagent under `~/.claude/projects`
(`%USERPROFILE%\.claude\projects` on Windows). Mounted under the workspace root, the folder is
searchable as conversations ([04](04-ingestion.md#claude-code-session-transcripts)):

```yaml
# docker-compose.override.yml
services:
  dexicon:
    volumes:
      - /path/to/home/.claude/projects:/workspaces/claude-projects:ro
```

Create the empty `claude-projects` directory under `WORKSPACE_ROOT` first, as above, then add a workspace source
at `claude-projects` to a corpus of its own. A `.jsonl` file is recognised as a transcript by its first records, so the
source needs no setting for it.

- **The size cap is the document cap.** `DEXICON__INDEXING__DOCUMENTMAXBYTES` (512 MB) decides which transcripts are
  skipped, where a text file has the 256 KB cap. The 1,067 files measured had one over it (879 MB, a session that was
  still open), recorded as skipped with that reason.
- **The folder holds other files.** Beside the transcripts Claude Code writes small `.json` files for each subagent (a
  `meta.json` and a `prefix.json`), saved tool output under `tool-results/` (`.txt`) and memory notes under `memory/`
  (`.md`). They are indexed as the text they are, under the 256 KB cap: in the folder measured, 1,608 `.json`, 281
  `.txt` and 324 `.md` files. An exclude glob such as `**/*.json` leaves a kind out of the source.
- **What it costs.** The 1,066 transcripts under the default cap (4,097 MB) become 67.3 MB of text, which at the median chunk of the
  retrieval measurement (885 characters) is about 76,000 chunks and about 1.9 hours of embedding at 11 chunks per second
  on the machine measured. After the first pass only a transcript that gained conversation is embedded again, and it is
  embedded whole ([04](04-ingestion.md#claude-code-session-transcripts) gives the cost for an open session).
  `DEXICON__INDEXING__REFRESHMINUTES` (off by default) decides how often an open session is picked up.
- **Who can read it.** A transcript holds what passed through the session, pasted files and credentials among it, and a key
  that reaches the corpus reads it all. Give the corpus its own name and key
  ([10](10-security-secrets.md#what-a-transcript-corpus-holds)).

A transcript written on one machine and mounted on another reads the same: the path of each file under the source is
the project directory name Claude Code derived from the working directory, such as `C--Users-name-source-repos-app`.

## Configuration

Settings are made in `.env` by the `DEXICON_*` name in the first column. `docker-compose.yml`
passes each to the container in the form ASP.NET Core binds, `DEXICON__SECTION__KEY`, in the
second column. Compose forwards only the variables it lists, so a `DEXICON__*` name written
in `.env` has no effect. Every setting has a working default; `WORKSPACE_ROOT` defaults to
`./workspaces`.

| `.env` variable | Container setting | Default | Meaning |
|---|---|---|---|
| `DEXICON_PORT` | | `8477` | Host port. Not 8080, which is the most contended port on a development machine. |
| `DEXICON_BIND` | | `127.0.0.1` | Bind address. Set to `0.0.0.0` only to reach it from another machine. |
| `WORKSPACE_ROOT` | | `./workspaces` | Host directory bind-mounted read-only at `/workspaces`. |
| | `DEXICON__QDRANT__ENDPOINT` | `http://dexicon-qdrant:6334` | gRPC endpoint. Namespaced service name, see "Routing". `docker-compose.external.yml` reads `DEXICON_QDRANT_ENDPOINT` for it. |
| `QDRANT_API_KEY` | `DEXICON__QDRANT__APIKEY` | `dexicon-local-dev-key` | Used by both Qdrant and Dexicon. Never blank: see "The Qdrant API key must never be blank". The default is published in this repository, so set your own for anything not on a single trusted machine. |
| | `DEXICON__OLLAMA__ENDPOINT` | `http://dexicon-ollama:11434` | Namespaced service name, see "Routing". `docker-compose.external.yml` reads `DEXICON_OLLAMA_ENDPOINT` for it. |
| `DEXICON_EMBEDDING_MODEL` | `DEXICON__EMBEDDING__MODEL` | `embeddinggemma` | Default for new corpora. Pinned per chunk set at creation, so changing it migrates nothing. The Ollama service pulls this model on start. |
| `DEXICON_EMBEDDING_MAXCONCURRENCY` | `DEXICON__EMBEDDING__MAXCONCURRENCY` | `4` | Parallel embedding requests Dexicon issues, counted per provider across every indexing job. Keep it equal to `OLLAMA_NUM_PARALLEL`: sending more than Ollama admits only queues the difference. Raising `MAXCONCURRENTCORPORA` does not multiply it, and a corpus indexing alone still gets all of it. |
| `OLLAMA_NUM_PARALLEL` | | `4` | How many requests Ollama admits at once. Reaches the in-stack Ollama container only: with `docker-compose.external.yml` that service is not started, so set it on your own Ollama instead. Measured against a live index, 50% embedder busy unset against 79% at 4, about 63% more embed calls in the same window. It is not parallel decoding: Ollama pins an embedding model to one sequence either way, so it costs no VRAM and does not change the context each request gets. |
| `OLLAMA_KEEP_ALIVE` | | `5m` | How long Ollama keeps the embedding model loaded after its last request. Reaches the in-stack Ollama container only, as `OLLAMA_NUM_PARALLEL` does. See [Sharing the GPU](#sharing-the-gpu). |
| `DEXICON_INDEXING_CHUNKSIZE` | `DEXICON__INDEXING__CHUNKSIZE` | `256` | Chunk size in tokens for a new corpus, from 64 to 8192. An existing chunk set stores its own, so this migrates nothing and costs no reindex. Measured; see D-31's amendment. A value outside the range is logged as an error at startup, and a corpus created without a size of its own is then refused with 503. |
| `DEXICON_INDEXING_CHUNKOVERLAP` | `DEXICON__INDEXING__CHUNKOVERLAP` | `32` | Overlap in tokens, an eighth of the size, from 0 to one less than the size. Sweeping it found nothing to gain from more. Checked at startup like the size. |
| `DEXICON_INDEXING_MAXFILEBYTES` | `DEXICON__INDEXING__MAXFILEBYTES` | `262144` | Default per-source size cap, for text and code. |
| `DEXICON_INDEXING_DOCUMENTMAXBYTES` | `DEXICON__INDEXING__DOCUMENTMAXBYTES` | `536870912` | Size cap for extracted formats (PDF, EPUB, DOCX, PPTX, HTML, Jupyter notebooks) and Claude Code transcripts. 512 MB. A memory limit, because extraction holds the document's text. |
| `DEXICON_INDEXING_EXTRACTIONTIMEOUTSECONDS` | `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS` | `300` | How long a file may go on reading itself during extraction before it is abandoned. `0` disables it. A workspace file is recorded as failed and retried on a later refresh. An uploaded file is listed under `failed` in the upload response and no document record is created for it (its bytes stay in the blob store until the next start deletes them), so sending it again extracts it again, for the full budget each time; a stored document whose re-extraction times out or fails on the server keeps its previous text and is retried on a later pass. Bounds a file that keeps reading, and the parse of HTML (a file or an EPUB chapter), which is cancelled when the budget passes; PDF, DOCX, PPTX, EPUB and HTML files are read in a child process, which is also ended 15 seconds after the budget if it has not replied. |
| `DEXICON_INDEXING_EXTRACTIONMEMORYMB` | `DEXICON__INDEXING__EXTRACTIONMEMORYMB` | `2048` | The most managed memory, in MB, for the process that reads one PDF, DOCX, PPTX, EPUB, HTML or notebook file. A file that needs more fails with a message naming this setting. `0` sets no limit of its own. The largest measured real document, a PDF with 12.8 million characters of text, peaked at 1.34 GB. Each extraction in progress has its own process. |
| `DEXICON_INDEXING_REFRESHMINUTES` | `DEXICON__INDEXING__REFRESHMINUTES` | `0` (`10` in `.env.example`) | Automatic refresh interval in minutes. `0` = manual only. A corpus a job is working on is skipped ([04](04-ingestion.md#when-the-catalogue-cannot-be-written)). |
| `DEXICON_INDEXING_MAXCONCURRENTCORPORA` | `DEXICON__INDEXING__MAXCONCURRENTCORPORA` | `4` | How many corpora may be indexed at once. Two jobs on one corpus are still excluded, by the lease. Costs a catalogue connection and the memory of the documents in flight per worker; the embedding endpoint and the parser are bounded separately, so raising this does not multiply either. |
| `DEXICON_INDEXING_MAXCONCURRENTEXTRACTIONS` | `DEXICON__INDEXING__MAXCONCURRENTEXTRACTIONS` | `4` | How many files may be parsed at once, across every job, and how many a single job reads ahead. Parsing is CPU-bound, so the limit is the machine's rather than a corpus's. Uploaded files have the same number again, separate from indexing. |
| `DEXICON_INDEXING_MAXCONCURRENTSWEEPS` | `DEXICON__INDEXING__MAXCONCURRENTSWEEPS` | `2` | How many discovery passes may run at once. A sweep has its own slots so it never waits behind indexing, which is what stops a corpus added mid-index reading as empty until that index finishes. More than a couple contend for the catalogue's single writer to finish a two-second walk marginally sooner. |
| `DEXICON_INDEXING_MAXCONCURRENTREBUILDS` | `DEXICON__INDEXING__MAXCONCURRENTREBUILDS` | `1` | How many full or rebuild passes may run at once, as against incremental ones. Below `MAXCONCURRENTCORPORA` on purpose: a rebuild re-embeds every file it walks, so several together saturate the embedding endpoint and slow each other without finishing any sooner. Incremental passes keep their own slots while one runs. |
| `DEXICON_UPLOAD_MAXFILEBYTES` | `DEXICON__UPLOAD__MAXFILEBYTES` | `209715200` | 200 MB per file. One upload request may carry ten files at this size plus 1 MiB of framing ([04](04-ingestion.md#upload-files-pushed-through-the-ui-or-api)). |
| `DEXICON_ADMIN_PASSWORD` | `DEXICON__ADMIN__PASSWORD` | _(generated)_ | The admin password. Blank generates one on the first start and prints it to the log once. Set, it is applied on every start, which is the way back in after a forgotten one. Nothing in the UI or API changes it. |
| `DEXICON_ADMIN_SIGNINWAITSECONDS` | `DEXICON__ADMIN__SIGNINWAITSECONDS` | `35` | Password attempts are checked one at a time. This is how long another attempt waits for its turn before it is refused with 429, from 1 to 300. A value outside that range is brought into it and logged. The default is longer than the 30-second maximum delay, so one attempt ahead does not get another refused. The repository's scripts give up after 90 seconds or more, so keep it under 60 if you use them ([07](07-auth.md#the-admin-password)). |
| `DEXICON_BOOTSTRAP_TOKEN` | `DEXICON__BOOTSTRAP__TOKEN` | *(empty)* | Blank mints nothing; keys are created under Access. Set, it must read `dex_<id>_<secret>` and is adopted as a key holding `search` and `ingest`. A malformed value fails the start (`A bootstrap token must start with 'dex_'.`) and the container restarts in a loop. |
| `DEXICON_LOG_LEVEL` | `DEXICON__LOG__LEVEL` | `Information` | `Trace` (also spelled `Verbose`), `Debug`, `Information`, `Warning` or `Error`, case-sensitive. Any other value logs at `Information`. |
| `DEXICON_SEARCHLOG_ENABLED` | `DEXICON__SEARCHLOG__ENABLED` | `true` | `false` records no search. Rows already written stay until retention removes them ([D-52](decisions.md#d-52-every-search-that-ran-is-recorded-and-an-administrator-can-read-the-record)). |
| `DEXICON_SEARCHLOG_STOREQUERYTEXT` | `DEXICON__SEARCHLOG__STOREQUERYTEXT` | `true` | `false` keeps each query's length and drops its text and the filters' text. The per-prompt hook, when installed, sends every prompt it handles in full, and an agent's MCP queries are stored too, so with `true` the catalogue and its backups hold them ([10](10-security-secrets.md#what-the-search-log-holds)). |
| `DEXICON_SEARCHLOG_RETENTIONDAYS` | `DEXICON__SEARCHLOG__RETENTIONDAYS` | `30` | Days a row is kept, deleted daily. `0`, or a negative number, keeps every row, and the table then grows without bound. A value above 36,500 counts as 36,500. |
| `DEXICON_TAG`, `DEXICON_OWNER` | | `latest`, `merp4` | Which Dexicon image: `ghcr.io/<owner>/dexicon:<tag>`. See "Image tags". |
| `QDRANT_TAG`, `OLLAMA_TAG` | | `v1.21.0`, `0.40.25` | Which Qdrant and Ollama images. |
| `DEXICON_GPU_DEVICE_IDS` | | `0` | Which GPU the embedder uses, as `nvidia-smi -L` numbers them. Read only when `docker-compose.gpu.yml` is applied. |

The table lists what `docker-compose.yml` and its overlays pass. Any other option binds the
same way once added to the service's `environment` in `docker-compose.override.yml`, under
its `DEXICON__SECTION__KEY` name, and `DexiconOptions.cs` has them all. The ones likely to be
wanted:

- `DEXICON__EMBEDDING__PROVIDER` (default `ollama`): which configured provider new chunk sets
  use. Hosted providers are declared the same way, in `docker-compose.override.yml` under
  the `dexicon` service's `environment`; `.env.example` shows the OpenAI entries under
  "Embedding providers", and [04](04-ingestion.md#embedding-providers) describes the settings.
- `DEXICON__EMBEDDING__BATCHSIZE` (`32`): chunks per embedding request.
- `DEXICON__INDEXING__BOUNDARYMODE` (`language-aware`): how code is split. One of `none`, `blank-line` or `language-aware`. `docker-compose.yml` does not forward it, so set it in `docker-compose.override.yml`. A value that is not one of these, or `custom`, which needs a pattern that creating a corpus cannot carry, is logged as an error at startup, and a corpus created without a mode of its own is refused with 503.
- `DEXICON__OLLAMA__TIMEOUT` (`00:02:00`) and `DEXICON__OLLAMA__MAXRETRIES` (`2`).
- `DEXICON__STORAGE__BUSYTIMEOUTSECONDS` (`30`): how long a catalogue write waits on a lock
  held by another connection before it fails, matching the SQLite provider's own command
  timeout so neither gives up first.

`DEXICON__STORAGE__DATAPATH` (`/data`) and `DEXICON__INDEXING__WORKSPACEROOT` (`/workspaces`)
are set by the image to match the volumes and are not meant to change in a container. The catalogue is
`catalog.db` under the data path (`DEXICON__STORAGE__CATALOGFILENAME`), and
[backup](#backup-and-recovery) copies the whole volume.

No secret has a default value except `QDRANT_API_KEY`, whose default exists so that a blank
`.env` cannot turn Qdrant's authentication on with an unusable key. No secret is ever read
from `appsettings.json`. See [10](10-security-secrets.md).

## Image

Multi-stage, two builders:

```dockerfile
FROM node:26-alpine AS ui
# npm ci && npm run build -> /ui/dist

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
# dotnet publish -c Release

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine AS runtime
RUN apk add --no-cache git                 # history sources shell out to git
RUN addgroup -g 10001 dexicon && adduser -u 10001 -G dexicon -s /bin/false -D dexicon
COPY --from=build /app/publish .
COPY --from=ui    /ui/dist ./wwwroot
USER dexicon:dexicon
EXPOSE 8477
ENTRYPOINT ["dotnet", "Dexicon.dll"]
```

Hardening, matching the compose file:

- Non-root UID 10001.
- `read_only: true` rootfs; `/tmp` is tmpfs; `/data` is the only writable mount.
- `cap_drop: ALL`, `no-new-privileges`.
- `/workspaces` mounted **read-only**. Dexicon reads your source; it must be structurally
  incapable of writing to it.
- Base images pinned by **digest** as well as tag. A tag moves, so two builds of one
  commit could produce different images and neither would be wrong. Dependabot raises a
  pull request when a digest changes, which is how a base image update should arrive.
- Every published image carries an **SBOM** and build provenance as registry attestations:

  ```bash
  docker buildx imagetools inspect ghcr.io/<owner>/dexicon:0.6.1 --format '{{ json .SBOM }}'
  ```
- Published multi-arch (`linux/amd64`, `linux/arm64`) so it runs on Apple silicon. Both
  builder stages run on the build platform, so no SDK is emulated. The server stage
  publishes once for each architecture, and each image holds only its own native libraries.

## Image tags

`.github/workflows/release.yml` publishes to `ghcr.io/<owner>/dexicon`.

| Tag | Means | Use it for |
|---|---|---|
| `0.6.1` | That release, forever | Deployments |
| `0.6` | Newest patch of that minor | Deployments that accept patches |
| `latest` | Newest release | Trying it out |
| `edge` | Tip of `main` | Following development |
| `sha-abc1234` | One commit | Reproducing a report |

No bare major tag. Before 1.0 the minor IS the breaking change, so a `0` tag would
promise a compatibility that does not exist.

`latest` and `edge` move. A deployment pins `DEXICON_TAG` to a version:

```bash
DEXICON_TAG=0.6.1 docker compose up -d
```

A digest, which holds even if a tag is re-pushed, cannot go through `DEXICON_TAG`: Compose
writes the tag after a colon, giving `dexicon:sha256:…`. Set `image:` on the `dexicon`
service in `docker-compose.override.yml` instead:

```yaml
services:
  dexicon:
    image: ghcr.io/merp4/dexicon@sha256:…
```

**Cutting a release, in order.**

1. **Write the version's `CHANGELOG.md` section**, headed `## <version>` (for example
   `## 0.6.8 — 2026-10-20`). The tag push reads it for the GitHub Release body, and a tag
   with no section fails the release before anything reaches the registry, which is the
   last point at which stopping costs nothing.
2. **Build, and commit the regenerated `clients/web-ui/Dexicon.json` and
   `clients/web-ui/Dexicon_integration.json`.** Both carry the release's `major.minor` and
   CI checks the committed copies against the code. Build last: a later `dotnet build` or
   `dotnet test` without the override writes the previous version back. MinVer takes
   the version from the tag, so tagging first produces a tag whose own release build fails
   on a document still naming the previous version. This applies once per minor version;
   every `0.6.x` after the first produces the same `0.6` and nothing changes.

   On a minor bump the build has to be told the version. MinVer auto-increments the PATCH,
   so a plain build after `v0.5.1` reports `0.5.2-alpha…` and writes the `0.5` being moved
   away from:

   ```bash
   dotnet build -p:MinVerVersionOverride=0.6.0
   ```

3. **Tag and push.** That publishes the image and creates the GitHub Release.

`main` accepts changes through a pull request only, so steps 1 and 2 are one commit in one
pull request, and the tag goes on the commit that merge creates on `main`.

Between step 2 and step 3 the committed document names the new minor while an untagged
build of the same commit produces the old one. CI compares the two with `info.version`
set aside for exactly that reason, so the release commit passes its own checks; the
comparison still covers the paths and schemas the generated client is typed against. It
did not always: comparing the stamped version deadlocked `0.3.0`, because the check could
not pass until the tag existed and the tag could not exist until a merge that a required
status check refuses.

Releases on GitHub start at `0.2.3`. `0.1.0` through `0.2.2` predate the step that creates
them and exist as tags, images and `CHANGELOG.md` entries only.

The version in the tag is the version in the image, because the tag is where the version
comes from at all (D-26). MinVer derives it from the nearest `v*` tag; nothing is written
down, so nothing can be stale. The image build cannot do this, because `.dockerignore`
excludes `.git`, so the workflow passes the tag in and then checks what the built image
contains, refusing to publish a mismatch. An image built by
hand with no argument reports `0.0.0-dev` rather than impersonating a release. Each image carries a provenance attestation
recording the commit and the workflow that produced it:

```bash
gh attestation verify oci://ghcr.io/<owner>/dexicon:0.6.1 --owner <owner>
```

## Health

| Endpoint | Meaning |
|---|---|
| `/healthz/live` | The process is up. Used by the container healthcheck. |
| `/healthz/ready` | Qdrant answers and the catalogue accepts a connection: 200 `ready`, otherwise 503 `not-ready`, each with both results. Ollama being down does **not** make the service unready: keyword search still works, and taking the whole service down because embeddings are unavailable would be a worse outage than the one being reported. |
| `/healthz` | Needs a key with `search`. Returns the status (`ok`, or `degraded` when Qdrant is unreachable), the running version, Qdrant reachability and endpoint, the embedding provider, model, dimensions, endpoint and error (under the field name `ollama`; see [Embedding health](#embedding-health)), the number of corpora the key reaches, the running job in one of them, the chunk sets whose model the provider no longer lists, the chunk sets whose model answers differently from when they were recorded (`changedModels`, each with its similarity and when it was checked), the chunk sets embedded under another document template than the model's profile gives now (`changedFramings`, each with the recorded and the current template), and, for the administrator, the number of pending proposals. |

### Embedding health

`/healthz` reports the default provider and model. How it checks them depends on the provider:

- **Ollama:** it asks for the model list, which loads nothing, and reports an error when Ollama does
  not answer within 5 seconds or does not list the model. A listed model that fails to load (too
  little GPU memory, a damaged file) is not reported here. A search reports it as degraded, and an
  indexing pass records the failure.
- **`openai` and `azureopenai`:** it embeds a short probe, and reuses a success for an hour. If the
  provider's endpoint is a local server that loads models on demand, this loads the model.

The answer is cached for 15 seconds and shared by every caller. The check for chunk sets whose model
is missing is cached for a minute when every listing answered; while one fails, each request lists
again. `dimensions` comes from a cached
probe or a chunk set on the model, and is 0 when there is neither.

## Backup and recovery

- **`dexicon_data`**: the catalogue and uploaded blobs. This is the one that matters: it
  is the only thing that is not reconstructible. `docker compose stop dexicon`, copy the
  volume, restart. SQLite in WAL mode; the stop is what makes the copy consistent.
- **`qdrant_data`**: reconstructible by reindexing. Back it up to save time, not data.
- **`ollama_data`**: model weights. Re-downloadable.

`scripts/backup.sh` archives `dexicon_data` and the in-stack `qdrant_data`; `WITH_MODELS=1`
adds `ollama_data`. Run it from the repository root, where it acts on the Compose project and
files that `docker compose` resolves there: `COMPOSE_PROJECT_NAME` in the shell or `.env`, or
else the `name:` in the file, and `COMPOSE_FILE` in the shell or `.env`, or else
`docker-compose.yml` with `docker-compose.override.yml`. A stack started with
`docker compose -p <name>` or `-f <file>` flags needs `COMPOSE_PROJECT_NAME=<name>` and
`COMPOSE_FILE=<files>` on the script, because those flags on an earlier command do not carry
over; without `COMPOSE_FILE`, `restore` and `verify` recreate the base stack. A Qdrant outside
the stack (`DEXICON_QDRANT_ENDPOINT`) is not archived: it needs its own snapshot procedure, or
restoring the catalogue means a full reindex:

```bash
./scripts/backup.sh backup   [dir]   # stops the app and Qdrant, archives the volumes, restarts them
./scripts/backup.sh restore  <dir>
./scripts/backup.sh verify   [dir]   # backup, DESTROY, restore, wait for liveness
```

The app and Qdrant are stopped for the duration, because a copy of Qdrant's storage taken
while it runs can catch a flush or compaction part-way; Ollama keeps running. The script
refuses to archive if either is still running after the stop, starts again the ones it
stopped (Qdrant first) even when an archive fails, and leaves alone any that were stopped
before. SQLite in WAL mode will happily hand you a copy
mid-write that restores into a database missing its last transactions, and a backup you
cannot trust is worse than none, because you stop taking the other kind.

`verify` is the rehearsal, and it is destructive by design: a backup procedure that has
never been restored is untested. It asks for the project name, takes a backup, deletes all
three volumes (the model volume included, so the model downloads again unless `WITH_MODELS=1`
archived it), restores from the tarballs and waits for `/healthz/live` inside the container.
Liveness is all it checks. A restored catalogue with no vectors reports healthy and answers
every query with nothing, so run a search afterwards to confirm the vectors came back. Removing a corpus
from such a catalogue works: a collection that does not exist has no vectors to delete
([04](04-ingestion.md)), and a reindex creates the collection again.

Every pull request runs `verify` on the image built from that change, and checks that a key and a vector
collection made before the backup are there after the restore.

### The warnings on first run

A first start on a new catalogue applies every migration in turn, and EF Core's migration
runner logs a warning for each of six operations (as of 0.7.1). The log quotes each value, so
the text reads as follows, with the end of each line cut:

```
[WRN] The migration operation '"PRAGMA foreign_keys = 0;\n"' from migration '"DocumentLibrary"' cannot be executed in a transaction. If the app is terminated or an unrecoverable error occurs ...
[WRN] The migration operation '"PRAGMA foreign_keys = 0;\n"' from migration '"ChunkSets"' cannot be executed in a transaction. ...
[WRN] The migration operation '"PRAGMA foreign_keys = 0;\n"' from migration '"SourceFilterInheritance"' cannot be executed in a transaction. ...
[WRN] An operation of type '"SqlOperation"' will be attempted while a rebuild of table '"corpora"' is pending. The database may not be in an expected state. ...
[WRN] An operation of type '"SqlOperation"' will be attempted while a rebuild of table '"tokens"' is pending. ...
[WRN] The migration operation '"PRAGMA foreign_keys = OFF;\n"' from migration '"AdminPasswordAndScopedKeys"' cannot be executed in a transaction. ...
```

They are expected, and they are not suppressed. SQLite cannot drop or retype a column in
place, so EF rebuilds the table, and the rebuild has to disable foreign keys outside the
transaction. EF's own advice, to put that operation in its own migration, does not apply to
the first three: the PRAGMA is generated by the provider rather than written in the
migration. `AdminPasswordAndScopedKeys` writes its own `PRAGMA foreign_keys = OFF` outside the
transaction so that the pragma takes effect, and runs its data statements while two table
rebuilds are pending, which accounts for the other three. An upgrade logs only the warnings
of the migrations it applies.

The same first start also logs two warnings that are not about migrations: the box that
carries the admin password (logged at warning level), and
`Overriding HTTP_PORTS '"8080"' and HTTPS_PORTS '""'. Binding to values defined by URLS
instead '"http://0.0.0.0:8477"'.`, from ASP.NET Core noticing that the base image sets a
port and Dexicon sets another.

The practical consequence: if the process is killed *during* a schema migration, the
catalogue can be left part-migrated and requires manual repair. Two things limit the cost:

- on a **fresh install** there is nothing to lose. Remove the `dexicon_data` volume and
  start again
- on an **existing install**, the catalogue is the one volume worth backing up, and the
  copy above takes seconds

The warnings are left in the log because they describe a real, if unlikely, failure.

## The configuration as a file

The **Configuration** panel of the Settings screen has a **Download configuration** button, and `GET /api/config/export` returns the same document to an
administrator session. It is one indented JSON file: the corpora with their filters, sources and chunk sets, the saved model
profiles, and each key's name, scopes and reach, with no key secret, no id and no indexed content. Uploaded documents are not in
it, and its `omitted` list names the corpora that hold them and any stored setting that could not be read. The layout and the reasons are in
[D-53](decisions.md#d-53-the-configuration-can-be-downloaded-as-a-file). Keep the file with the backups: the volume holds the same
settings, but the file can be read, diffed and edited, and it is not tied to one catalogue.

`POST /api/config/import` reads such a file into an instance ([D-54](decisions.md#d-54-a-configuration-file-can-be-read-into-an-instance-without-deleting-a-corpus-source-or-chunk-set)). It adds corpora and sources that are missing and
updates the filters and descriptions of those that are there. It deletes no corpus, source or chunk set, but a filter that is
narrower than the one it replaces removes the files it now excludes from the index when the queued refresh runs. It reads one chunk set
(for a new corpus, the file's default set, or the first by name when none is marked) and no key or model profile. The **Import** part of the same panel does the
same, checking the file first. Without `apply=true` the endpoint only reports what it would do:

```bash
TOKEN=$(curl -s -X POST http://localhost:8477/api/session -H 'content-type: application/json' -d '{"password":"<admin password>"}' | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
curl -s -X POST http://localhost:8477/api/config/import -H "Authorization: Bearer $TOKEN" -H 'content-type: application/json' --data-binary @dexicon-config.json
curl -s -X POST 'http://localhost:8477/api/config/import?apply=true' -H "Authorization: Bearer $TOKEN" -H 'content-type: application/json' --data-binary @dexicon-config.json
```

An apply queues the same refresh jobs as making the changes by hand, so read the dry run first on an instance that holds data. A file that
is refused as a whole (400) is another format or version, holds a null entry (a glob included), a corpus with no name or named twice, a source with no
`rootPath` or a kind other than `workspace` or `githistory`, or lists one source twice under spellings of one folder.

## Upgrading

1. Read the `CHANGELOG.md` section of every version between yours and the target. An
   **Upgrading** block names the migrations that cannot be undone and anything to do by hand.
2. Take a backup: `./scripts/backup.sh backup`. Migrations run at startup and do not
   reverse; the backup is the way back.
3. Update the checkout: `git pull`, or `git checkout v<version>` to follow a release. The
   compose file, overlays and scripts ship with each release and the image tag does not carry
   them. `.env` and `docker-compose.override.yml` are ignored by git and stay as they are.
4. Pull and recreate. With a pinned tag, set `DEXICON_TAG` in `.env` to the new version
   first:

   ```bash
   docker compose pull
   docker compose up -d
   ```

`docker compose up -d` does not fetch an image that is already on the machine, so a moved
`latest` or `edge` is not picked up without the `pull`. Compose recreates only the services
whose image or configuration changed, and the volumes are kept: corpora, keys, documents and
the admin password carry over. The first start of a new version can mark files `pending`
when an extractor, chunker or framing version changed. The next refresh reprocesses those files.

A browser picks up a new web UI on its next page load: the host serves `index.html` with
`Cache-Control: no-cache` and the hashed bundle files as immutable
([08](08-ui.md#stack)). A browser that loaded a release before this header was sent may keep the old
`index.html` until its own freshness runs out or it is reloaded with the cache bypassed. A reverse proxy in front of the host
applies its own policy, and one that caches `/` without regard to these headers shows the old UI
until its entry expires.

Qdrant and Ollama are upgraded on their own. A Dexicon release changes the defaults in
`docker-compose.yml` and `.env.example`; a deployment that pins `QDRANT_TAG` or `OLLAMA_TAG` in
`.env` keeps what it pins until the pin is edited. `.env.example` sets both, so an `.env` copied
from it pins the tags the template named at the time.

- **Qdrant:** move one minor version at a time (for example 1.17, 1.18, 1.19, 1.20, 1.21),
  each time to the latest patch of that minor. Archive the `qdrant_data` volume and the Dexicon
  data volume together first, stop the app, edit `QDRANT_TAG`, run
  `docker compose up -d --no-deps dexicon-qdrant`, wait for the container to be healthy and
  compare the point count of every collection before the next hop. The archive is the way back.
  Measured on 2026-10-29 on 2 collections holding 253,101 points (3.7 GB): the hops to 1.17.1,
  1.18.3, 1.19.2 and 1.20.0 each became healthy within about 10 s, and every collection kept its
  point count, vector configuration and payload indexes. The data directory did not change in
  size. The hop from 1.20.4 to 1.21.0 was rehearsed on 2026-12-23 on a copy of a live volume
  (2 collections, 684,916 points, 6.1 GB): 1.21.0 was ready in 2.1 s, every collection kept its
  point count, configuration and payload indexes, and 18 recorded queries returned the same top
  10 ids as 1.20.4 on the same copy. The upstream notes for 1.21.0 list one upgrade note, that
  storage from before Qdrant 0.6.0 is no longer migrated.
- **Ollama:** edit `OLLAMA_TAG` and run `docker compose up -d --no-deps dexicon-ollama` while no
  index job runs, because an embed call during the restart fails. For the same model files,
  0.40.12 returns vectors that differ from 0.40.4 by a cosine similarity of at least 0.99997
  over 24 texts, so a query vector and a stored vector made by different versions are close but
  not identical. From 0.40.16 to 0.40.23 the figure is at least 0.99966 for `embeddinggemma` and
  0.999997 for `nomic-embed-text`, over 9 texts on one NVIDIA GPU. From 0.40.23 to 0.40.25 the same 9 texts
  gave identical vectors for both models (component difference 0), and 25 recorded queries returned the same
  top 10 in the same order for 23 and the same set for 24, with a largest score difference of 0.0002.

## Sizing

| Deployment | RAM | Disk | Notes |
|---|---|---|---|
| One repo, CPU-only | 4 GB | 5 GB | `embeddinggemma` on CPU: roughly 0.5 to 2 chunks/s (batches of 32 chunks of about 1,000 characters took 15 to 81 s on a CPU-only desktop). |
| Several repos + docs, CPU | 8 GB | 20 GB | |
| Large monorepo, GPU | 8 GB + 4 GB VRAM | 30 GB | GPU embedding is faster; the win is on first index, not on search. |

First index time is the chunk count divided by the embedding rate. At the CPU rate above, a
medium repository of about 40 000 chunks ([03](03-data-model.md)) takes hours, which is what
`docker-compose.gpu.yml` is for. The UI shows the running job's phase, file counts, chunks
written and current file, so a slow job reads as progress.
