#!/usr/bin/env python3
"""Index and search a small generated corpus against one embedding provider, without Docker.

Starts a native Qdrant and a published Dexicon (see "Running without Docker" in docs/09-deployment.md)
on ports 8497, 16533 and 16534, using fresh data folders under --work. The documents are generated,
so nothing of yours is sent to the provider. Exits with an error if indexing or search fails, if
Dexicon logs an error, or if the key appears in its log.

  python scripts/provider-test.py --publish publish --qdrant path/to/qdrant.exe \\
      --model text-embedding-3-small --big-chunk 4000

  python scripts/provider-test.py --publish publish --qdrant path/to/qdrant.exe \\
      --endpoint http://127.0.0.1:8601/v1 --model nomic-embed-text --big-chunk 2000

How to name a provider:

  OpenAI                      --model text-embedding-3-small (no --endpoint)
  llama.cpp server            --endpoint http://HOST:PORT/v1, started with --embedding
  Text Embeddings Inference   --endpoint http://HOST:PORT/v1

The API key is read from OPENAI_API_KEY, or from --key-file. Keep a key file outside the repository.
"""
import argparse, json, os, random, re, secrets, shutil, socket, subprocess, sys, tempfile, time, urllib.request, urllib.error

args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
args.add_argument("--publish", required=True, help="folder holding the published Dexicon")
args.add_argument("--qdrant", required=True, help="the qdrant executable")
args.add_argument("--model", required=True)
args.add_argument("--endpoint", help="an OpenAI-compatible /v1 address; leave out for OpenAI")
args.add_argument("--big-chunk", type=int, default=2000, help="chunk size, in tokens, for a second corpus that tries long inputs")
args.add_argument("--key-file", help="read the API key from this file instead of OPENAI_API_KEY")
args.add_argument("--work", default=os.path.join(tempfile.gettempdir(), "dxpt"),
                  help="scratch folder, empty or made by this script; keep it short, Qdrant's paths are long")
a = args.parse_args()

# A key is only read for OpenAI or when a file is named, so it is never sent to another server by accident.
key = ""
if a.key_file:
    key = open(a.key_file, encoding="utf-8-sig").read().strip()
elif not a.endpoint:
    key = os.environ.get("OPENAI_API_KEY", "")
    if not key:
        sys.exit("set OPENAI_API_KEY or pass --key-file")

for port in (8497, 16533, 16534):
    with socket.socket() as s:
        if s.connect_ex(("127.0.0.1", port)) == 0:
            sys.exit(f"port {port} is in use")

# Only the folders this script makes are deleted, and only under a folder that holds its marker.
if not a.work.strip():
    sys.exit("--work is empty")
R = os.path.abspath(a.work)
MARK, MAGIC = f"{R}/.provider-test", "made by scripts/provider-test.py\n"
ours = os.path.isfile(MARK) and open(MARK).read() == MAGIC
if os.path.isdir(R) and os.listdir(R) and not ours:
    sys.exit(f"{R} is not empty and was not made by this script")
os.makedirs(R, exist_ok=True)
with open(MARK, "w") as f:
    f.write(MAGIC)
for d in ("q", "data", "ws"):
    if os.path.exists(f"{R}/{d}"):
        shutil.rmtree(f"{R}/{d}")
for d in ("q", "data", "ws/manual", "ws/big"):
    os.makedirs(f"{R}/{d}")

# Made-up text only: this is what a hosted provider receives.
random.seed(1)
words = "valve rotor gasket flange bearing coolant sensor relay spindle filter pulley clutch".split()
def filler(n):
    return " ".join(random.choice(words) for _ in range(n)) + "."
sections = [f"## Part {i}\n\n{filler(150)}\n" for i in range(60)]
sections[17] = "## Bleeding the pump\n\nPrime the coolant pump by opening the bleed valve before starting the motor.\n"
open(f"{R}/ws/manual/manual.md", "w").write("# Manual\n\n" + "\n".join(sections))
open(f"{R}/ws/big/long.txt", "w").write("\n".join(filler(20) for _ in range(600)))

# Settings left in the shell could point the provider, and so the key, somewhere else.
base = {k: v for k, v in os.environ.items() if not k.upper().startswith(("DEXICON", "QDRANT__"))}
# Both guard only the throwaway servers this script starts.
qdrant_secret, password = secrets.token_hex(16), secrets.token_hex(16)
qenv = dict(base, QDRANT__SERVICE__HOST="127.0.0.1", QDRANT__SERVICE__HTTP_PORT="16533",
            QDRANT__SERVICE__GRPC_PORT="16534", QDRANT__SERVICE__API_KEY=qdrant_secret,
            QDRANT__TELEMETRY_DISABLED="true")
P = "DEXICON__EMBEDDING__PROVIDERS__external__"
env = dict(base, ASPNETCORE_URLS="http://127.0.0.1:8497", DEXICON__QDRANT__ENDPOINT="http://127.0.0.1:16534",
           DEXICON__QDRANT__APIKEY=qdrant_secret, DEXICON__STORAGE__DATAPATH=f"{R}/data",
           DEXICON__INDEXING__WORKSPACEROOT=f"{R}/ws", DEXICON__ADMIN__PASSWORD=password,
           DEXICON__EMBEDDING__PROVIDER="external", DEXICON__EMBEDDING__MODEL=a.model)
env[P + "KIND"], env[P + "MODELS__0"] = "OpenAI", a.model
if a.endpoint:
    env[P + "ENDPOINT"] = a.endpoint
if key:
    env[P + "APIKEY"] = key

def clean(text):
    return text.replace(key, "<key>") if key else text

failures = []
def check(ok, what):
    if not ok:
        failures.append(what)

qlog, dlog = open(f"{R}/qdrant.log", "w"), open(f"{R}/dexicon.log", "w")
q = subprocess.Popen([os.path.abspath(a.qdrant)], cwd=f"{R}/q", env=qenv, stdout=qlog, stderr=qlog)
d = None
try:
    time.sleep(3)
    pub = os.path.abspath(a.publish)
    d = subprocess.Popen(["dotnet", "Dexicon.dll"], cwd=pub, env=env, stdout=dlog, stderr=dlog)
    token = ""
    def call(method, path, body=None):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        req = urllib.request.Request("http://127.0.0.1:8497" + path, method=method, headers=headers,
                                     data=None if body is None else json.dumps(body).encode())
        try:
            with urllib.request.urlopen(req, timeout=120) as r:
                return r.status, json.loads(r.read() or "null")
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read() or "null")
    for _ in range(60):
        time.sleep(1)
        if d.poll() is not None:
            sys.exit("Dexicon exited:\n" + clean(open(f"{R}/dexicon.log").read())[-2000:])
        try:
            urllib.request.urlopen("http://127.0.0.1:8497/healthz/live", timeout=2)
            break
        except OSError:
            pass
    token = call("POST", "/api/session", {"password": password})[1]["token"]
    h = call("GET", "/healthz")[1]
    print("health:", h["status"], h["ollama"].get("reachable"), "dims", h["ollama"].get("dimensions"),
          "missing", h["missingModels"])
    check(h["status"] == "ok" and h["ollama"].get("reachable") and h["ollama"].get("dimensions"), "health")

    def index(corpus, chunk=None):
        body = {"name": corpus}
        if chunk:
            body.update(chunkSize=chunk, chunkOverlap=0)
        status, reply = call("POST", "/api/corpora", body)
        if status >= 300:
            check(False, f"{corpus}: create")
            return print(corpus, "create refused:", status, clean(json.dumps(reply))[:300])
        status, reply = call("POST", f"/api/corpora/{corpus}/sources", {"workspacePath": corpus})
        if status >= 300:
            check(False, f"{corpus}: add source")
            return print(corpus, "source refused:", status, clean(json.dumps(reply))[:300])
        for _ in range(90):
            time.sleep(2)
            c = call("GET", f"/api/corpora/{corpus}")[1]
            if (c["fileCount"] or c["failedCount"]) and c["pendingCount"] == 0 and c["state"] != "indexing":
                break
        else:
            check(False, f"{corpus}: not finished after three minutes")
        check(c["chunkCount"] and not c["failedCount"], f"{corpus}: indexing")
        print(f"{corpus}: chunkSize={chunk or 'default'}",
              {k: c.get(k) for k in ("state", "fileCount", "chunkCount", "failedCount")})
        for f in (call("GET", f"/api/corpora/{corpus}/files?status=failed")[1] or {}).get("files", [])[:2]:
            print("  failed:", clean(str(f.get("statusDetail")))[:300])
    index("manual")
    # Semantic only, and in none of the section's words, so that only the vectors can find it.
    status, r = call("POST", "/api/search", {"query": "removing trapped air from a water circulator prior to powering up",
                                             "corpus": ["manual"], "mode": "semantic", "limit": 3})
    found = any("bleed valve" in h.get("content", "") for h in r.get("hits") or [])
    print("semantic search:", status, "degraded", r.get("degraded"), "found bleed section:", found)
    check(status == 200 and not r.get("degraded") and found, "search")
    index("big", a.big_chunk)
    status, r = call("POST", "/api/search", {"query": "gasket " * 3000, "corpus": ["manual"], "limit": 1})
    # Keyword-only is an acceptable answer to a query longer than the model takes; an error is not.
    print("very long query:", status, "degraded", r.get("degraded"),
          clean(str(r.get("degradedReason") or r.get("detail") or ""))[:200])
    check(status == 200, "very long query")
finally:
    running = [p for p in (d, q) if p is not None]
    for p in running:
        p.terminate()
    for p in running:
        try:
            p.wait(30)
        except subprocess.TimeoutExpired:
            p.kill()
    qlog.close(); dlog.close()
    seen = {}
    for line in clean(open(f"{R}/dexicon.log", errors="replace").read()).splitlines():
        m = re.match(r"\[[^ ]+ (WRN|ERR|FTL)\] (.*)", line)
        if m and m.group(1) != "WRN":
            check(False, "Dexicon logged an error")
        # Database migrations warn on a fresh data folder, which every run has.
        if m and (m.group(1) != "WRN" or ("migration" not in line.lower() and "rebuild of table" not in line)):
            k = re.sub(r"\d+|'[^']*'|\"[^\"]*\"", "#", m.group(2))[:120]
            seen.setdefault(k, [0, f"{m.group(1)} {m.group(2)[:260]}"])[0] += 1
    for count, sample in list(seen.values())[:6]:
        print(f"  log x{count}: {sample}")
    if key:
        leaked = key in open(f"{R}/dexicon.log", errors="replace").read()
        print("key appears in Dexicon log:", leaked)
        check(not leaked, "the key is in the log")

if failures:
    sys.exit("FAILED: " + "; ".join(failures))
print("passed")
