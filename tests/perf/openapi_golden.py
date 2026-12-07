#!/usr/bin/env python3
"""Export or compare the generated OpenAPI documents of a running Development API.

usage:
  python3 tests/perf/openapi_golden.py export  --port 5290 --dir /tmp/golden
  python3 tests/perf/openapi_golden.py compare --port 5291 --dir /tmp/golden
Both /swagger/v1/swagger.json and /openapi/v1.json are normalised (sorted keys) before comparison; compare prints the first
differing JSON paths and exits 1 on any difference.
"""
import argparse
import json
import os
import sys
import urllib.request

DOCS = {"swagger": "/swagger/v1/swagger.json", "openapi": "/openapi/v1.json"}


def fetch(port, path):
    with urllib.request.urlopen(f"http://127.0.0.1:{port}{path}", timeout=60) as response:
        doc = json.loads(response.read())
    doc.pop("servers", None)  # contains the listening port
    return doc


def diff(a, b, path="$", out=None):
    out = [] if out is None else out
    if len(out) >= 20:
        return out
    if type(a) is not type(b):
        out.append(f"{path}: type {type(a).__name__} != {type(b).__name__}")
    elif isinstance(a, dict):
        for key in sorted(set(a) | set(b)):
            if key not in a or key not in b:
                out.append(f"{path}.{key}: {'missing in new' if key not in b else 'added in new'}")
            else:
                diff(a[key], b[key], f"{path}.{key}", out)
    elif isinstance(a, list):
        if len(a) != len(b):
            out.append(f"{path}: length {len(a)} != {len(b)}")
        for i, (x, y) in enumerate(zip(a, b)):
            diff(x, y, f"{path}[{i}]", out)
    elif a != b:
        out.append(f"{path}: {str(a)[:120]!r} != {str(b)[:120]!r}")
    return out


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["export", "compare"])
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--dir", required=True)
    args = parser.parse_args()
    os.makedirs(args.dir, exist_ok=True)
    failed = False
    for name, path in DOCS.items():
        doc = fetch(args.port, path)
        target = os.path.join(args.dir, f"{name}.json")
        if args.mode == "export":
            json.dump(doc, open(target, "w", encoding="utf-8"), ensure_ascii=False, sort_keys=True, indent=1)
            print(f"{name}: {len(doc['paths'])} paths exported")
            continue
        differences = diff(json.load(open(target, encoding="utf-8")), doc)
        print(f"{name}: {'identical' if not differences else f'{len(differences)}+ differences'}")
        for line in differences:
            print("  " + line)
        failed |= bool(differences)
    sys.exit(1 if failed else 0)


main()
