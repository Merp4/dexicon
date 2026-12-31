# Security

Dexicon indexes files so that people and agents can search them. Each API key can be limited to
particular corpora (named sets of files).

## Reporting a vulnerability

Report a vulnerability privately, through GitHub's
**[Report a vulnerability](https://github.com/Merp4/dexicon/security/advisories/new)** form. Please do
not open a public issue for a security problem.

Say what you did, what happened and what you expected. A clear description of the problem is enough,
and a proof of concept is welcome but not required.

You can expect an acknowledgement within 3 working days and an assessment within 10. If it is a real
issue, you will get a fix or a dated plan, and credit in the advisory unless you would rather not be
named. If it is not, you will get an explanation.

This is a small project maintained by one person. These response times are a commitment, though not a
service level agreement.

## Supported versions

Security support covers the latest released tag and `main`. There are no long-term support branches,
so a fix may require upgrading.

## What Dexicon defends against

[Security and secrets](docs/10-security-secrets.md) explains how each defence is enforced.

Dexicon defends against:

- A key reading a corpus that it is not mapped to, through the API, MCP (the protocol that agents
  use), the UI or a guessed identifier.
- Guessing the admin password. Each attempt costs 600k PBKDF2 iterations (a deliberately slow way of
  checking a password). Attempts are checked one at a time, and a doubling delay throttles repeated
  failures ([how it works and what it costs](docs/07-auth.md#the-admin-password)).
- Secrets reaching the repository, the logs or an error response. The exception is a generated admin
  password, which is logged once on first start.
- Dexicon writing to your source tree. With Docker Compose, workspace mounts (the folders
  that Dexicon reads) are read-only. A native run has your account's access to them.
- A malformed document taking the service down.

Dexicon does not defend against:

- Anyone with access to the Docker socket, the data volume or a published port of Qdrant (the
  database that holds the search index).
- Anyone holding the admin password. That password reaches every corpus by design.
- Secrets inside indexed content. A git history can hold a credential that was committed and later
  removed, and a Claude Code transcript can hold what a person pasted or a command printed. Any key
  that reaches that corpus can search it. For details, see
  [what a history corpus holds](docs/10-security-secrets.md#what-a-history-corpus-holds) and
  [what a transcript corpus holds](docs/10-security-secrets.md#what-a-transcript-corpus-holds).
- Side channels that might reveal that content exists without revealing what it is, such as timing or
  per-corpus chunk counts. A chunk is a passage of a file.

Dexicon is a local developer tool with per-key scoping. It is not a multi-tenant SaaS boundary: it is
not built to keep the customers of a hosted service apart. Take that into account before you expose
it to untrusted users.

## Deployment expectations

Dexicon assumes that only people you trust can reach it.

- The app binds to `127.0.0.1` by default.
- In `docker-compose.yml`, Qdrant and Ollama (the program that runs the embedding model) publish
  **no ports at all**. If you publish Qdrant's port `6333` without setting your own `QDRANT_API_KEY`,
  anyone who can reach it can read and write every corpus, whatever the application enforces. Qdrant
  has no authentication by default, and the default key that `docker-compose.yml` sets is public in
  this repository.
- The debug overlay (`docker-compose.debug.yml`), which `scripts/dev.ps1` uses during development,
  does publish Qdrant and Ollama. It binds them to `127.0.0.1` only, on ports 16333, 16334 and 21434.
- The admin password and every API key are stored as PBKDF2-HMAC-SHA256 hashes with a per-credential
  salt. A key's secret is shown once, when the key is created, and cannot be retrieved afterwards.
- A lost key is replaced with a new one, or put back through `DEXICON_BOOTSTRAP_TOKEN` (see
  [Deployment](docs/09-deployment.md)). A value with a new key id becomes a `search` and `ingest` key
  that reaches every corpus. A value with an existing key's id gives that key the new secret, keeps
  its scopes and corpora, and clears any revocation or expiry.
- API keys for embedding providers (the services that turn text into the numbers used for search by
  meaning) are never stored in the catalogue, which is Dexicon's database. Configuration names the
  environment variable that holds such a key (`ApiKeyEnvVar`). A deployment that injects
  configuration from a secret store can set `ApiKey` directly instead.

If you put Dexicon behind a reverse proxy on a shared network, note that the only request header
Dexicon trusts for identity is the bearer token in `Authorization`. No other header, including one
that a proxy adds, can change who a caller is. You remain responsible for securing the deployment.
The admin session is the credential most worth protecting, because it reaches everything.

## Things that are not vulnerabilities

Please do not report the following.

- The default Qdrant API key in `docker-compose.yml`. It is public and is not intended to be secret.
  A default is needed because an *empty* `QDRANT__SERVICE__API_KEY` turns authentication on with a
  key that no client can send. `docker-compose.yml` never publishes the port, and the debug overlay
  publishes it on `127.0.0.1` only.
- Search results revealing that content exists. Within what a key reaches, showing that is the
  purpose of the product.
- Actions that require the admin password. No API key can carry `admin`: it belongs to the session
  that the admin password is exchanged for. Scopes limit what keys can do, and they are not a defence
  against the holder of the admin password.
