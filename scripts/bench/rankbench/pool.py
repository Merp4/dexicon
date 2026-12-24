"""Pool the arms' top 10 into blind, shuffled judging batches: python -I pool.py <rankbench dir> <batch size> <phase> <arm>...

Items already in pool.jsonl keep their ids; only new items are written to the phase's batches."""
import json
import os
import random
import sys

root, size, phase = sys.argv[1], int(sys.argv[2]), sys.argv[3]
arms = sys.argv[4:]
queries = {q["id"]: q for q in map(json.loads, open(os.path.join(root, "queries.jsonl"), encoding="utf-8"))}
about = json.load(open(os.path.join(root, "corpora.json"), encoding="utf-8"))  # corpus name -> description for the judge

items = {}   # (query id, corpus, file, chunk) -> item
pool_path = os.path.join(root, "pool.jsonl")
old = [json.loads(l) for l in open(pool_path, encoding="utf-8")] if os.path.exists(pool_path) else []
for it in old:
    items[(it["query"], it["corpusId"], it["filePath"], it["chunkIndex"])] = it
for arm in arms:
    for row in map(json.loads, open(os.path.join(root, "runs", f"{arm}.jsonl"), encoding="utf-8")):
        for h in row["hits"][:10]:
            key = (row["id"], h["corpusId"], h["filePath"], h["chunkIndex"])
            if key not in items:
                items[key] = {"query": row["id"], "corpusId": h["corpusId"], "filePath": h["filePath"],
                              "chunkIndex": h["chunkIndex"], "section": h.get("section"), "window": h["window"]}

random.seed(f"20261224-{phase}")
new = [it for it in items.values() if "item" not in it]
for n, it in enumerate(new, start=len(old)):
    it["item"] = f"i{n:05d}"
with open(pool_path, "w", encoding="utf-8") as f:
    for it in old + new:
        f.write(json.dumps(it) + "\n")
keyed = new

# Batches keep a query's items together (shuffled within it) so a judge reads each query once; queries are shuffled.
by_query = {}
for it in keyed:
    by_query.setdefault(it["query"], []).append(it)
order = list(by_query)
random.shuffle(order)
batches, current = [], []
for qid in order:
    group = by_query[qid][:]
    random.shuffle(group)
    if current and len(current) + len(group) > size:
        batches.append(current)
        current = []
    current += group
if current:
    batches.append(current)

os.makedirs(os.path.join(root, "judge"), exist_ok=True)
for b, batch in enumerate(batches):
    with open(os.path.join(root, "judge", f"{phase}-batch{b:02d}.md"), "w", encoding="utf-8") as f:
        last = None
        for it in batch:
            q = queries[it["query"]]
            if it["query"] != last:
                f.write(f"\n\n# QUERY {it['query']}\nSearched corpus: {about[q['corpus']]}\nQuery: {q['query']}\n")
                last = it["query"]
            sec = f" (section: {it['section']})" if it.get("section") else ""
            f.write(f"\n## ITEM {it['item']} | {it['filePath']}{sec}\n~~~~~\n{it['window']}\n~~~~~\n")
print(f"{len(keyed)} items over {len(by_query)} queries in {len(batches)} batches")
