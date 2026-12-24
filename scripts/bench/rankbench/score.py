"""Score the arms against pooled judgments: python -I score.py <rankbench dir>"""
import glob
import json
import math
import os
import random
import sys

root = sys.argv[1]
arms = sys.argv[2:] or ["base", "sat", "title", "symbol", "rerank"]
queries = {q["id"]: q for q in map(json.loads, open(os.path.join(root, "queries.jsonl"), encoding="utf-8"))}
pool = {it["item"]: it for it in map(json.loads, open(os.path.join(root, "pool.jsonl"), encoding="utf-8"))}
grades = {}
grade_file = {}
for path in sorted(glob.glob(os.path.join(root, "judge", "grades*.json"))):
    if "second" in os.path.basename(path):
        continue
    for g in json.load(open(path, encoding="utf-8")):
        if type(g["grade"]) is not int or g["grade"] not in (0, 1, 2):
            sys.exit(f"{os.path.basename(path)}: {g['item']} has grade {g['grade']!r}, not 0, 1 or 2")
        if g["item"] in grades:
            sys.exit(f"{os.path.basename(path)}: {g['item']} is graded in {grade_file[g['item']]} as well")
        grades[g["item"]] = g["grade"]
        grade_file[g["item"]] = os.path.basename(path)
missing = [i for i in pool if i not in grades]
print(f"judged {len(grades)} of {len(pool)} pooled items; missing {len(missing)}")
if missing:
    sys.exit("refusing to score with unjudged pooled items")

corpora = sorted({q["corpus"] for q in queries.values()}, key=lambda c: -sum(q["corpus"] == c for q in queries.values()))
key_grade = {(it["query"], it["corpusId"], it["filePath"], it["chunkIndex"]): grades[i] for i, it in pool.items()}
for arm in arms:
    for r in map(json.loads, open(os.path.join(root, "runs", f"{arm}.jsonl"), encoding="utf-8")):
        for h in r["hits"][:10]:
            if (r["id"], h["corpusId"], h["filePath"], h["chunkIndex"]) not in key_grade:
                sys.exit(f"{arm} {r['id']}: a top-10 hit is not in the pool")
ideal = {}
for (qid, *_), g in key_grade.items():
    ideal.setdefault(qid, []).append(g)


def dcg(gs):
    return sum((2 ** g - 1) / math.log2(r + 2) for r, g in enumerate(gs))


def metrics(row):
    gs = [key_grade[(row["id"], h["corpusId"], h["filePath"], h["chunkIndex"])] for h in row["hits"][:10]]
    best = dcg(sorted(ideal[row["id"]], reverse=True)[:10])
    return {"ndcg": dcg(gs) / best if best else 0.0, "s3": float(any(g == 2 for g in gs[:3]))}


per = {}
for arm in arms:
    per[arm] = {r["id"]: metrics(r) for r in map(json.loads, open(os.path.join(root, "runs", f"{arm}.jsonl"), encoding="utf-8"))}


def boot(d, n=10000):
    rnd = random.Random(7)
    means = sorted(sum(rnd.choice(d) for _ in d) / len(d) for _ in range(n))
    return means[int(0.025 * n)], means[int(0.975 * n)]


ident = set()
sys.path.insert(0, os.path.dirname(__file__))
import re
for qid, q in queries.items():
    toks = set(re.findall(r"[A-Za-z_][A-Za-z0-9_]*", q["query"]))
    if any(len(t) >= 4 and ("_" in t or any(c.isdigit() for c in t) or any(c.isupper() for c in t[1:])) for t in toks):
        ident.add(qid)

ids = sorted(queries)
print(f"queries {len(ids)}; with an identifier {len(ident)}")
print(f"{'arm':8} {'nDCG@10':>8} {'s@3':>6} {'dNDCG':>7} {'95% CI':>17} " + " ".join(f"{c[:8]:>9}" for c in corpora))
for arm in arms:
    nd = sum(per[arm][q]["ndcg"] for q in ids) / len(ids)
    s3 = sum(per[arm][q]["s3"] for q in ids) / len(ids)
    d = [per[arm][q]["ndcg"] - per["base"][q]["ndcg"] for q in ids]
    lo, hi = boot(d) if arm != "base" else (0, 0)
    cols = []
    for c in corpora:
        qs = [q for q in ids if queries[q]["corpus"] == c]
        cols.append(f"{sum(per[arm][q]['ndcg'] - per['base'][q]['ndcg'] for q in qs) / len(qs):+9.3f}")
    print(f"{arm:8} {nd:8.3f} {s3:6.3f} {sum(d) / len(d):+7.3f} [{lo:+.3f}, {hi:+.3f}] " + " ".join(cols))
for arm in [a for a in ["symbol"] if a in arms]:
    qs = sorted(ident)
    d = [per[arm][q]["ndcg"] - per["base"][q]["ndcg"] for q in qs]
    lo, hi = boot(d)
    print(f"{arm} on identifier queries (n={len(qs)}): d {sum(d) / len(d):+.3f} [{lo:+.3f}, {hi:+.3f}]")
json.dump({a: per[a] for a in arms}, open(os.path.join(root, "scores.json"), "w"), indent=1)
