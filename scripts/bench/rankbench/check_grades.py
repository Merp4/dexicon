"""Check each grades file against its batch: python -I check_grades.py <judge dir>

Exit 1 when the folder holds no batch, a batch has no grades file, a grades file matches no batch (score.py reads every
grades*.json), or a grades file does not cover its batch exactly once with every grade the integer 0, 1 or 2."""
import collections
import glob
import json
import os
import re
import sys

judge = sys.argv[1]
bad = 0
checked = set()
batches = sorted(glob.glob(os.path.join(judge, "*-batch*.md")))
if not batches:
    print(f"{judge}: no batch files (*-batch*.md)")
    sys.exit(1)
for batch in batches:
    name = os.path.basename(batch)[:-3]
    ids = re.findall(r"^## ITEM (i\d{5}) ", open(batch, encoding="utf-8").read(), re.M)
    found = 0
    for prefix in ("grades", "grades-second"):
        out = os.path.join(judge, f"{prefix}-{name}.json")
        if not os.path.exists(out):
            continue
        found += 1
        checked.add(os.path.normcase(os.path.abspath(out)))
        try:
            grades = json.load(open(out, encoding="utf-8"))
            got = [g["item"] for g in grades]
        except (OSError, ValueError, KeyError, TypeError) as e:
            print(f"{prefix}-{name}: unreadable ({type(e).__name__}: {e})  <-- FAIL")
            bad += 1
            continue
        missing = set(ids) - set(got)
        extra = set(got) - set(ids)
        dup = [i for i, c in collections.Counter(got).items() if c > 1]
        badgrade = [g for g in grades if not (type(g.get("grade")) is int and g["grade"] in (0, 1, 2))]
        ok = not (missing or extra or dup or badgrade)
        bad += not ok
        print(f"{prefix}-{name}: {len(ids)} items, {len(got)} graded, missing {len(missing)}, extra {len(extra)}, "
              f"dup {len(dup)}, bad grade {len(badgrade)}, dist {dict(collections.Counter(json.dumps(g.get('grade')) for g in grades))}"
              + ("" if ok else "  <-- FAIL"))
    if not found:
        print(f"{name}: no grades file  <-- MISSING")
        bad += 1
for out in sorted(glob.glob(os.path.join(judge, "grades*.json"))):
    if os.path.normcase(os.path.abspath(out)) not in checked:
        print(f"{os.path.basename(out)}: matches no batch  <-- FAIL")
        bad += 1
sys.exit(1 if bad else 0)
