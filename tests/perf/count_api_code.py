#!/usr/bin/env python3
"""Count C# lines of a project directory by kind (code / xmldoc / comment / using / brace / blank) and characters.

usage: python3 tests/perf/count_api_code.py [dir]   (default: src/Jogeoai.Api)
"""
import collections
import os
import sys

root = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "..", "..", "src", "Jogeoai.Api")
kinds, chars, files = collections.Counter(), 0, 0
for directory, dirs, names in os.walk(root):
    dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
    for name in names:
        if not name.endswith(".cs"):
            continue
        files += 1
        text = open(os.path.join(directory, name), encoding="utf-8").read()
        chars += len(text)
        for line in text.splitlines():
            s = line.strip()
            kinds["blank" if not s else "xmldoc" if s.startswith("///") else "comment" if s.startswith("//")
                  else "brace" if s in ("{", "}", "};", ");") else "using" if s.startswith(("using ", "global using "))
                  and s.endswith(";") else "code"] += 1
print(f"files={files} lines={sum(kinds.values())} chars={chars} " + " ".join(f"{k}={v}" for k, v in sorted(kinds.items())))
