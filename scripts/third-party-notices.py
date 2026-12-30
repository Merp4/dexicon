#!/usr/bin/env python3
"""Write the notices file for the NuGet packages in a published build.

The Dockerfile runs this after `dotnet publish`, so the list is read from the build it ships with:

    python3 scripts/third-party-notices.py <publish>/Dexicon.deps.json <output file>

It fails when it finds no packages, when a package declares a licence it has no text for or a licence
file it does not recognise, and when a file under scripts/notices/upstream/ belongs to no published package.
"""

from __future__ import annotations

import json
import os
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

REPO = pathlib.Path(__file__).resolve().parent.parent
NOTICES = REPO / "scripts" / "notices"
CACHE = pathlib.Path(os.environ.get("NUGET_PACKAGES") or pathlib.Path.home() / ".nuget" / "packages")
TEXTS = {
    "MIT": NOTICES / "licences" / "MIT.txt",
    "Apache-2.0": REPO / "LICENSE",
    "BSD-3-Clause": NOTICES / "licences" / "BSD-3-Clause.txt",
    "Unlicense": NOTICES / "licences" / "Unlicense.txt",
}
# A licence declared as a file is accepted when the file holds this text. A new one is read by a person first.
FILE_LICENCES = ("Permission is hereby granted, free of charge", "SQLite is Public Domain")
# Matched against each part of a file's path inside the package, so notices in subfolders are found.
PACKAGED = re.compile(r"^(licen[cs]e|notice|third[-_ ]?party|copying)", re.I)
# A folder such as lib/Licensing matches too, and these are what it would hold.
NOT_NOTICES = (".dll", ".exe", ".pdb", ".xml", ".json", ".props", ".targets")
RULE = "=" * 100


def read(path: pathlib.Path) -> str:
    return path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").strip()


def packaged(directory: pathlib.Path) -> list[pathlib.Path]:
    """The licence and notice files of a package, at any depth."""
    found = []
    for path in directory.rglob("*"):
        parts = path.relative_to(directory).parts
        if path.is_file() and path.suffix.lower() not in NOT_NOTICES and any(PACKAGED.match(part) for part in parts):
            found.append(path)
    return sorted(found, key=lambda f: f.relative_to(directory).as_posix())


def published(deps: pathlib.Path) -> list[tuple[str, str]]:
    libraries = json.loads(deps.read_text(encoding="utf-8-sig"))["libraries"]
    return sorted((tuple(key.split("/", 1)) for key, meta in libraries.items() if meta["type"] == "package"),
                  key=lambda p: p[0].lower())


def section(name: str, version: str, used: set[str]) -> str:
    directory = CACHE / name.lower() / version.lower()
    nuspec = next(directory.glob("*.nuspec"), None)
    if nuspec is None:
        sys.exit(f"{name} {version}: no .nuspec under {directory}")

    metadata = {child.tag.split("}")[-1]: child for child in ET.parse(nuspec).getroot()[0]}

    def value(tag: str) -> str:
        element = metadata.get(tag)
        return (element.text or "").strip() if element is not None else ""

    declared = metadata.get("license")
    files = packaged(directory)

    if declared is not None and declared.get("type") == "expression":
        licence = value("license")
        if licence not in TEXTS:
            sys.exit(f"{name} {version}: no licence text for '{licence}'. Add it to scripts/third-party-notices.py.")
        used.add(licence)
    elif declared is not None and (directory / value("license")).is_file():
        licence = f"see {value('license')} below"
        text = " ".join(read(directory / value("license")).split())
        if not any(known in text for known in FILE_LICENCES):
            sys.exit(f"{name} {version}: unrecognised licence in {value('license')}. Read it, then add it to "
                     "scripts/third-party-notices.py.")
        if directory / value("license") not in files:
            files.append(directory / value("license"))
    else:
        sys.exit(f"{name} {version}: declares neither a licence expression nor a licence file")

    lines = [RULE, f"{name} {version}", f"Licence: {licence}"]
    for label, tag in (("Copyright", "copyright"), ("Authors", "authors"), ("Project", "projectUrl")):
        if value(tag):
            lines.append(f"{label}: {value(tag)}")
    for file in files:
        lines += ["", f"--- {file.relative_to(directory).as_posix()}, from the package ---", "", read(file)]
    return "\n".join(lines)


def main() -> int:
    if len(sys.argv) != 3:
        sys.exit(__doc__)

    packages = published(pathlib.Path(sys.argv[1]))
    if not packages:
        sys.exit(f"no packages found in {sys.argv[1]}")

    used: set[str] = set()
    parts = [
        "Third-party software in the Dexicon server (the .dll and .so files in /app).\n"
        f"{len(packages)} NuGet packages. The licence texts named by the packages follow the list.\n"
        "The .NET runtime's own notices are in /usr/share/dotnet.",
    ]
    parts += [section(name, version, used) for name, version in packages]

    for upstream in sorted((NOTICES / "upstream").glob("*.txt")):
        owner = upstream.stem.removesuffix(".third-party")
        if not any(name == owner or name.startswith(owner + ".") for name, _ in packages):
            sys.exit(f"{upstream.name} belongs to no published package. Remove it or rename it.")
        parts.append(f"{RULE}\n{owner}: from the project's repository ({upstream.name})\n\n{read(upstream)}")

    parts += [f"{RULE}\nLicence text: {licence}\n\n{read(TEXTS[licence])}" for licence in sorted(used)]

    output = pathlib.Path(sys.argv[2])
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text("\n\n".join(parts) + "\n", encoding="utf-8", newline="\n")
    print(f"{output}: {len(packages)} packages, licence texts: {', '.join(sorted(used))}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
