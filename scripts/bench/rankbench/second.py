"""Write a seeded 15% sample of the judged pool for a second judge: python -I second.py <rankbench dir> <size> <phase>"""
import glob
import json
import os
import random
import sys

root, size, phase = sys.argv[1], int(sys.argv[2]), sys.argv[3]
sys.argv = [sys.argv[0]]
queries = {q["id"]: q for q in map(json.loads, open(os.path.join(root, "queries.jsonl"), encoding="utf-8"))}
about = json.load(open(os.path.join(root, "corpora.json"), encoding="utf-8"))  # corpus name -> description for the judge

graded = set()
for path in glob.glob(os.path.join(root, "judge", "grades-*.json")):
    if "second" in os.path.basename(path):
        continue
    try:
        graded |= {g["item"] for g in json.load(open(path, encoding="utf-8"))}
    except (OSError, ValueError, KeyError, TypeError) as e:
        print(f"{path}: cannot read the grades ({type(e).__name__}: {e})", file=sys.stderr)
        sys.exit(1)
pool = [json.loads(l) for l in open(os.path.join(root, "pool.jsonl"), encoding="utf-8")]
random.seed(f"20261224-{phase}")
todo = [it for it in pool if it["item"] in graded and random.random() < 0.15]
by_query = {}
for it in todo:
    by_query.setdefault(it["query"], []).append(it)
order = list(by_query)
random.shuffle(order)
batches, current = [], []
for qid in order:
    group = by_query[qid][:]
    random.shuffle(group)
    while group:
        room = size - len(current)
        current += group[:room]
        group = group[room:]
        if len(current) >= size:
            batches.append(current)
            current = []
if current:
    batches.append(current)
for b, batch in enumerate(batches):
    with open(os.path.join(root, "judge", f"{phase}-batch{b:02d}.md"), "w", encoding="utf-8") as f:
        f.write(f"This batch has {len(batch)} ITEM entries.\n")
        last = None
        for it in batch:
            q = queries[it["query"]]
            if it["query"] != last:
                f.write(f"\n\n# QUERY {it['query']}\nSearched corpus: {about[q['corpus']]}\nQuery: {q['query']}\n")
                last = it["query"]
            sec = f" (section: {it['section']})" if it.get("section") else ""
            f.write(f"\n## ITEM {it['item']} | {it['filePath']}{sec}\n~~~~~\n{it['window']}\n~~~~~\n")
print(f"{len(todo)} sampled of {len(pool)}; {len(batches)} batches of up to {size}")
