#!/usr/bin/env python3
"""Count TypeScript lines of the collector app by kind (code / doc / comment / import / brace / blank) and characters.

usage: python3 tests/perf/count_collector_code.py [dir]   (default: collector/apps/collector/src)
Test files (*.test.ts) and test fixtures are reported separately from shipped source.
"""
import collections
import os
import sys

root = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "..", "..", "collector", "apps", "collector", "src")


def is_test(name):
    return name.endswith(".test.ts") or name in ("test-fixtures.ts", "mock-driver.ts")


def count(pick):
    kinds, chars, files, block = collections.Counter(), 0, 0, False
    for directory, dirs, names in os.walk(root):
        dirs[:] = [d for d in dirs if d not in ("node_modules", "dist")]
        for name in sorted(names):
            if not name.endswith(".ts") or not pick(name):
                continue
            files += 1
            text = open(os.path.join(directory, name), encoding="utf-8").read().replace("\r\n", "\n")
            chars += len(text)
            for line in text.splitlines():
                s = line.strip()
                if block or s.startswith("/*"):
                    kinds["doc"] += 1
                    block = "*/" not in s
                    continue
                kinds["blank" if not s else "comment" if s.startswith("//")
                      else "brace" if s in ("{", "}", "};", ");", "});", "},", "]", "];", "],", ")", "),")
                      else "import" if s.startswith(("import ", "export * from", "export {")) and s.endswith(";") else "code"] += 1
    return f"files={files} lines={sum(kinds.values())} chars={chars} " + " ".join(f"{k}={v}" for k, v in sorted(kinds.items()))


print("source: " + count(lambda n: not is_test(n)))
print("tests:  " + count(is_test))
