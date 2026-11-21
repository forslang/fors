import json


def record(i):
    return {
        "id": i,
        "name": f"user {i}",
        "active": i % 3 == 0,
        "score": (i % 40) / 4.0,
        "tags": [f"t{i % 7}", f"t{i % 11}"],
        "address": {"city": f"city {i % 50}", "zip": 10000 + i},
        "note": "line\n\"quoted\" é" if i % 5 == 0 else None,
    }


text = json.dumps([record(i) for i in range(5000)], sort_keys=True, separators=(",", ":"), ensure_ascii=False)

total = 0
for _ in range(3):
    parsed = json.loads(text)
    total += sum(r["id"] for r in parsed)

print(len(text))
print(total)
