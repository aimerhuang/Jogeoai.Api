#!/usr/bin/env python3
"""Compare two Worker AnalyticsHistory audit JSONL inventories without printing answer content.

Optional --unrecoverable takes the JSONL printed by `--AnalyticsHistory unrecoverable` (checkId + reasonCode from
analytics_history_batch_items): those answers are reported as "unrecoverable_<reason>" instead of unexplained differences.
"""
import argparse
import json
import sqlite3
import sys

STAGES = ("arrival", "analysis", "detail", "queries", "sources", "queryFacts", "citationFacts", "reputation")
READY = {
    "arrival": {"ready"}, "analysis": {"ready"}, "detail": {"ready"},
    "queries": {"available", "empty"}, "sources": {"linked", "unlinked", "absent"},
    "reputation": {"positive", "neutral", "negative", "not_mentioned"},
}
READY["queryFacts"] = READY["queries"]
READY["citationFacts"] = READY["sources"]
UNAVAILABLE = {"no_answer", "missing_configuration", "unknown", "unreadable", "not_exposed", "not_declared", "filtered_or_partial"}


COUNTERS = {"queryFacts": "queryEvents", "citationFacts": "storedExternalCitationEvents", "analysis": "brandMentioned"}


def ingest(db, table, filename):
    db.execute(f"CREATE TABLE {table}(id TEXT PRIMARY KEY, data TEXT NOT NULL)")
    with open(filename, encoding="utf-8") as stream:
        for line_num, line in enumerate(stream, 1):
            if not line.strip():
                continue
            row = json.loads(line)
            for key in ("checkId", "siteId", "tenantId", "localDay", "channel", *STAGES, *COUNTERS.values()):
                if key not in row:
                    raise ValueError(f"{filename}:{line_num} missing {key}")
            db.execute(f"INSERT INTO {table} VALUES (?, ?)", (row["checkId"], line))


def compare(before, after, unrecoverable=None):
    unrecoverable = unrecoverable or {}
    groups = {}
    with sqlite3.connect("") as db:  # SQLite manages a temporary database for large inventories.
        ingest(db, "old_rows", before)
        ingest(db, "new_rows", after)
        for old_json, new_json in db.execute("""
            SELECT o.data,n.data FROM old_rows o LEFT JOIN new_rows n ON n.id=o.id
            UNION ALL SELECT NULL,n.data FROM new_rows n WHERE NOT EXISTS
                (SELECT 1 FROM old_rows o WHERE o.id=n.id)
        """):
            old = json.loads(old_json) if old_json else None
            new = json.loads(new_json) if new_json else None
            row = old or new
            identity = ("tenantId", "siteId", "localDay", "channel")
            group = tuple(row[k] for k in identity)
            counts = groups.setdefault(group, {**dict(zip(identity, group)), "candidates": 0, "late": 0,
                                                "unexplained": 0, "stages": {}, "contributions": {}})
            if old is None:
                counts["late"] += 1
                continue
            counts["candidates"] += 1
            if new is None or group != tuple(new[k] for k in identity):
                counts["unexplained"] += 1
                continue
            reason = unrecoverable.get(row["checkId"])
            for stage in STAGES:
                state = new[stage]
                if stage in COUNTERS:
                    key = COUNTERS[stage]
                    summary = counts["contributions"].setdefault(key, {"before": 0, "after": 0})
                    summary["before"] += old[key]
                    summary["after"] += new[key]
                unexplained = False
                if stage in COUNTERS and old[stage] in READY[stage] and old[COUNTERS[stage]] > new[COUNTERS[stage]]:
                    bucket, unexplained = "regressed_events", True
                elif old[stage] in READY[stage] and state in READY[stage] and (
                        stage == "reputation" and old[stage] != state
                        or stage in ("queries", "queryFacts") and old[stage] == "available" and state == "empty"
                        or stage in ("sources", "citationFacts") and old[stage] == "linked" and state != "linked"):
                    bucket, unexplained = "changed_existing_fact", True
                elif state in READY[stage]:
                    bucket = "alreadyReady" if old[stage] in READY[stage] else "repaired"
                elif old[stage] in READY[stage]:
                    bucket, unexplained = "regressed", True
                elif reason is not None:
                    bucket = "unrecoverable_" + reason
                elif state in UNAVAILABLE:
                    bucket = "unavailable_" + state
                elif state == "not_eligible" and new["analysis"] in UNAVAILABLE:
                    bucket = "notApplicable_" + new["analysis"]
                else:
                    bucket = "pending_" + state
                if unexplained and reason is not None:
                    # The batch recorded why this answer could not be rebuilt; the previous facts were kept or stay failed.
                    bucket, unexplained = "unrecoverable_" + reason, False
                if unexplained:
                    counts["unexplained"] += 1
                totals = counts["stages"].setdefault(stage, {})
                totals[bucket] = totals.get(bucket, 0) + 1
    return list(groups.values())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before")
    parser.add_argument("after")
    parser.add_argument("--unrecoverable", help="JSONL from --AnalyticsHistory unrecoverable (checkId, reasonCode)")
    args = parser.parse_args()
    unrecoverable = {}
    if args.unrecoverable:
        with open(args.unrecoverable, encoding="utf-8") as stream:
            for line in stream:
                if line.strip():
                    item = json.loads(line)
                    unrecoverable[item["checkId"]] = item["reasonCode"]
    rows = compare(args.before, args.after, unrecoverable)
    pending = any(any(k.startswith("pending_") for k in stage) for r in rows for stage in r["stages"].values())
    for row in rows:
        print(json.dumps(row, ensure_ascii=False))
    return 2 if any(r["unexplained"] for r in rows) else 1 if pending or any(r["late"] for r in rows) else 0


if __name__ == "__main__":
    sys.exit(main())
