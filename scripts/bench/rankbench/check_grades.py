"""Check each grades file against its batch: python -I check_grades.py <judge dir>"""
import collections
import glob
import json
import os
import re
import sys

judge = sys.argv[1]
bad = 0
for batch in sorted(glob.glob(os.path.join(judge, "*-batch*.md"))):
    name = os.path.basename(batch)[:-3]
    ids = re.findall(r"^## ITEM (i\d{5}) ", open(batch, encoding="utf-8").read(), re.M)
    for prefix in ("grades", "grades-second"):
        out = os.path.join(judge, f"{prefix}-{name}.json")
        if not os.path.exists(out):
            continue
        try:
            grades = json.load(open(out, encoding="utf-8"))
        except Exception as e:
            print(f"{prefix}-{name}: unreadable ({e})"); bad += 1; continue
        got = [g["item"] for g in grades]
        missing = set(ids) - set(got)
        extra = set(got) - set(ids)
        dup = [i for i, c in collections.Counter(got).items() if c > 1]
        badgrade = [g for g in grades if g.get("grade") not in (0, 1, 2)]
        ok = not (missing or extra or dup or badgrade)
        bad += not ok
        print(f"{prefix}-{name}: {len(ids)} items, {len(got)} graded, missing {len(missing)}, extra {len(extra)}, "
              f"dup {len(dup)}, bad grade {len(badgrade)}, dist {dict(collections.Counter(g.get('grade') for g in grades))}"
              + ("" if ok else "  <-- FAIL"))
sys.exit(1 if bad else 0)
