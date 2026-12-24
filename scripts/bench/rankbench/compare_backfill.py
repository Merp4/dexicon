"""Compare the backfilled `sparse` of every chunk on one Qdrant with `sparse_sat` on another, value for value:
python -I compare_backfill.py <backfilled REST url> <bench REST url> <collection>. Exit 1 on any difference."""
import json
import struct
import sys
import urllib.request

new, ref, coll = sys.argv[1], sys.argv[2], sys.argv[3]


def post(base, path, body):
    req = urllib.request.Request(f"{base}/collections/{coll}{path}", json.dumps(body).encode(), {"content-type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        return json.load(r)["result"]


f32 = lambda v: struct.unpack("f", struct.pack("f", v))[0]
pairs = lambda s: {} if not s else {i: f32(v) for i, v in zip(s["indices"], s["values"])}
same = differ = unmarked = neither = missing = 0
offset = None
while True:
    body = {"limit": 1000, "with_payload": ["sparse_weighting"], "with_vector": ["sparse"],
            "filter": {"must": [{"key": "kind", "match": {"value": "chunk"}}]}}
    if offset is not None:
        body["offset"] = offset
    page = post(new, "/points/scroll", body)
    pts = page["points"]
    if not pts:
        break
    other = {p["id"]: p for p in post(ref, "/points", {"ids": [p["id"] for p in pts], "with_vector": ["sparse_sat"], "with_payload": False})}
    for p in pts:
        if (p.get("payload") or {}).get("sparse_weighting") != "saturated":
            unmarked += 1
        if p["id"] not in other:
            missing += 1
            continue
        a = pairs((p.get("vector") or {}).get("sparse"))
        b = pairs((other[p["id"]].get("vector") or {}).get("sparse_sat"))
        if not a and not b:
            neither += 1
        elif a == b:
            same += 1
        else:
            differ += 1
            if differ <= 5:
                print("differs", p["id"], len(a), len(b))
    offset = page.get("next_page_offset")
    if offset is None:
        break
print(f"equal {same:,}  different {differ:,}  neither {neither:,}  not on the bench copy {missing:,}  unmarked {unmarked:,}")
sys.exit(0 if same > 0 and differ == 0 and unmarked == 0 and missing == 0 else 1)
