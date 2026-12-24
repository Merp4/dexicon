"""Rerank the base arm's top 50 with a cross-encoder: python -I rerank.py <model dir> <queries> <base50> <out> [k]"""
import json
import sys
import time

import torch
from transformers import AutoModelForSequenceClassification, AutoTokenizer

model_dir, queries_path, base_path, out_path = sys.argv[1:5]
k = int(sys.argv[5]) if len(sys.argv) > 5 else 10
queries = {q["id"]: q["query"] for q in map(json.loads, open(queries_path, encoding="utf-8"))}

tok = AutoTokenizer.from_pretrained(model_dir)
model = AutoModelForSequenceClassification.from_pretrained(model_dir, torch_dtype=torch.float16).cuda().eval()

start = time.time()
pairs_total = 0
with open(out_path, "w", encoding="utf-8") as out:
    for row in map(json.loads, open(base_path, encoding="utf-8")):
        q = queries[row["id"]]
        hits = row["hits"]
        # The window is what an agent reads and the text the reranker sees; the file path goes first, as a heading.
        texts = [f"{h['filePath']}\n{h['window']}" for h in hits]
        scores = []
        with torch.inference_mode():
            for i in range(0, len(texts), 16):
                enc = tok([q] * len(texts[i:i + 16]), texts[i:i + 16], padding=True, truncation="only_second",
                          max_length=1024, return_tensors="pt").to("cuda")
                scores += model(**enc).logits.view(-1).float().tolist()
        pairs_total += len(texts)
        order = sorted(range(len(hits)), key=lambda i: -scores[i])[:k]
        ranked = [dict(hits[i], rank=r + 1, score=scores[i], baseRank=hits[i]["rank"]) for r, i in enumerate(order)]
        out.write(json.dumps({"id": row["id"], "arm": "rerank", "hits": ranked}) + "\n")
elapsed = time.time() - start
print(f"rerank: {len(queries)} queries, {pairs_total} pairs, {elapsed:.1f}s, {1000 * elapsed / max(pairs_total, 1):.1f} ms/pair")
