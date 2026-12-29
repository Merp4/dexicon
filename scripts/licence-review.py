#!/usr/bin/env python3
"""Count every dependency, direct and indirect, by licence.

    dotnet restore Dexicon.slnx
    cd clients/web-ui && npm ci && npm run build && cd ../..
    python scripts/licence-review.py

NuGet licences are read from each package's `.nuspec`, npm licences from each `package.json`, and
a licence declared as a file is read from the file. "Ships" means: named in the published
`Dexicon.deps.json` for NuGet, and bundled by Vite into the web UI for npm.

It fails when a list comes back empty, when a licence cannot be identified, and when a shipped
package is under a copyleft licence. The written result is in docs/10-security-secrets.md. It
covers these two package graphs only: the container image also holds Alpine packages, which the
same document describes.
"""

from __future__ import annotations

import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections import defaultdict

REPO = pathlib.Path(__file__).resolve().parent.parent
UI = REPO / "clients" / "web-ui"
CACHE = pathlib.Path(os.environ.get("NUGET_PACKAGES") or pathlib.Path.home() / ".nuget" / "packages")

PERMISSIVE = {"MIT", "MIT-0", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "ISC", "0BSD",
              "Unlicense", "BlueOak-1.0.0", "Python-2.0", "CC0-1.0", "Public domain"}
COPYLEFT = re.compile(r"GPL|SSPL|Commons Clause|CC-BY-SA|EPL|CDDL|MPL|EUPL|OSL", re.I)


def must(items, what: str):
    if not items:
        sys.exit(f"found no {what}: the review read nothing")
    return items


def identify(text: str) -> str | None:
    """Name the licence of a licence file, for the texts this graph has."""
    flat = " ".join(text.split())
    if "Apache License" in flat and "Version 2.0" in flat:
        return "Apache-2.0"
    if "Permission is hereby granted, free of charge" in flat:
        return "MIT"
    if "SQLite is Public Domain" in flat:
        return "Public domain"
    return None


def nuget_restored() -> set[tuple[str, str]]:
    found = set()
    for assets in [*REPO.glob("src/*/obj/project.assets.json"), *REPO.glob("tests/*/obj/project.assets.json")]:
        data = json.loads(assets.read_text(encoding="utf-8"))
        for key, meta in data.get("libraries", {}).items():
            if meta.get("type") == "package":
                found.add(tuple(key.split("/", 1)))
    return must(found, "restored NuGet packages (run dotnet restore Dexicon.slnx)")


def nuget_shipped() -> set[tuple[str, str]]:
    with tempfile.TemporaryDirectory() as out:
        subprocess.run(["dotnet", "publish", str(REPO / "src/Dexicon/Dexicon.csproj"), "-c", "Release",
                        "-o", out, "-p:UseAppHost=false"], check=True, capture_output=True)
        libraries = json.loads((pathlib.Path(out) / "Dexicon.deps.json").read_text(encoding="utf-8-sig"))["libraries"]
    return must({tuple(k.split("/", 1)) for k, m in libraries.items() if m["type"] == "package"},
                "published NuGet packages")


def nuget_licence(name: str, version: str) -> str:
    directory = CACHE / name.lower() / version.lower()
    nuspec = next(directory.glob("*.nuspec"), None)
    if nuspec is None:
        return f"UNREAD: no .nuspec in {directory}"
    metadata = {child.tag.split("}")[-1]: child for child in ET.parse(nuspec).getroot()[0]}
    declared = metadata.get("license")
    if declared is not None and declared.get("type") == "expression":
        return declared.text.strip()
    if declared is not None:
        file = directory / declared.text.strip()
        found = identify(file.read_text(encoding="utf-8", errors="replace")) if file.is_file() else None
        return found or f"UNREAD: licence file {declared.text}"
    url = metadata.get("licenseUrl")
    return f"UNREAD: licence URL {url.text if url is not None else '(none)'}"


def npm_installed() -> dict[str, str]:
    """name@version to licence, for every package npm put in node_modules."""
    record = UI / "node_modules" / ".package-lock.json"
    if not record.is_file():
        sys.exit("clients/web-ui/node_modules is missing: run npm ci")
    packages = {}
    for path in json.loads(record.read_text(encoding="utf-8"))["packages"]:
        data = json.loads((UI / path / "package.json").read_text(encoding="utf-8"))
        licence = data.get("license")
        if isinstance(licence, dict):
            licence = licence.get("type")
        packages[f"{data['name']}@{data['version']}"] = licence or "UNREAD: no license field"
    return must(packages, "installed npm packages")


def npm_locked() -> dict[str, str]:
    """Every package in the lockfile, including the builds for other platforms."""
    lock = json.loads((UI / "package-lock.json").read_text(encoding="utf-8"))["packages"]
    return must({f"{path.rsplit('node_modules/', 1)[1]}@{meta['version']}":
                 meta.get("license") or "UNREAD: no license in the lockfile"
                 for path, meta in lock.items() if "node_modules/" in path}, "packages in package-lock.json")


def npm_production() -> set[str]:
    npm = shutil.which("npm") or sys.exit("npm is not on PATH")
    out = subprocess.run([npm, "ls", "--omit=dev", "--all", "--parseable", "--long"],
                         cwd=UI, capture_output=True, text=True, check=True).stdout
    found = set()
    for line in out.splitlines():
        match = re.search(r":((?:@[^/:@]+/)?[^/:@]+@[^:]+)", line[3:])
        if match and not match.group(1).startswith("dexicon-web-ui@"):
            found.add(match.group(1))
    return must(found, "production npm packages")


def npm_bundled() -> set[str]:
    listing = UI / "dist" / "third-party-licenses.txt"
    if not listing.is_file():
        sys.exit("clients/web-ui/dist/third-party-licenses.txt is missing: run npm run build")
    found = re.findall(r"^## (\S+) - (\S+) \(", listing.read_text(encoding="utf-8"), re.M)
    return must({f"{name}@{version}" for name, version in found}, "bundled npm packages")


def report(title: str, packages: dict[str, str], shipped: bool, problems: list[str]) -> None:
    groups: dict[str, list[str]] = defaultdict(list)
    for package, licence in packages.items():
        groups[licence].append(package)
    assert sum(map(len, groups.values())) == len(packages)

    print(f"\n{title}: {len(packages)}")
    for licence, names in sorted(groups.items(), key=lambda g: (-len(g[1]), g[0])):
        print(f"   {licence}  ({len(names)})")
        if licence not in {"MIT", "Apache-2.0", "ISC"}:
            for name in sorted(names):
                print(f"       {name}")
        if licence.startswith("UNREAD"):
            problems += [f"{title}: {n}: {licence}" for n in names]
        elif shipped and (COPYLEFT.search(licence) or licence not in PERMISSIVE):
            problems += [f"{title}: {n} ships under {licence}" for n in names]


def main() -> int:
    problems: list[str] = []

    restored = {f"{n}@{v}": nuget_licence(n, v) for n, v in nuget_restored()}
    shipped = {f"{n}@{v}" for n, v in nuget_shipped()}
    missing = shipped - restored.keys()
    if missing:
        sys.exit(f"published but not in the restored graph: {sorted(missing)}")
    report("NuGet, restored (all projects)", restored, False, problems)
    report("NuGet, ships in the server", {k: restored[k] for k in shipped}, True, problems)

    installed = npm_installed()
    report("npm, installed on this machine", installed, False, problems)
    report("npm, in package-lock.json (all platforms)", npm_locked(), False, problems)
    production = npm_production()
    report("npm, production (npm ls --omit=dev)", {k: installed[k] for k in production}, True, problems)
    bundled = npm_bundled()
    report("npm, bundled into the web UI", {k: installed[k] for k in bundled}, True, problems)

    if problems:
        print("\nResolve before releasing:")
        for problem in problems:
            print(f"   {problem}")
        return 1
    print("\nEvery licence was identified, and nothing that ships is copyleft.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
