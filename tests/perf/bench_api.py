#!/usr/bin/env python3
"""A/B bench for a published Jogeoai.Api build: startup time, RSS and per-endpoint latency (Apache ab, keep-alive).

usage: python3 tests/perf/bench_api.py <label> <publish-dir> <port> [--token-file F] [--n N] [--c C] [--env K=V ...]
Starts `dotnet Jogeoai.Api.dll` from <publish-dir> in Development with the repository .env (values are never printed),
warms each endpoint up (300 requests, concurrency 4), then measures N requests (default 2000, concurrency 8).
--token-file holds a session token for the authenticated rows; results go to $TMPDIR/jogeoai-perf/<label>.json.
Methodology and the 2026-12-07 numbers: tests/perf/api-slim-perf-20261207.md.
"""
import json, os, re, subprocess, sys, threading, time, urllib.error, urllib.request

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
OUT = os.path.join(os.environ.get("TMPDIR", "/tmp"), "jogeoai-perf")


def env_value(key):
    for line in open(f"{REPO}/.env", encoding="utf-8"):
        if line.startswith(key + "="):
            return line.split("=", 1)[1].strip().strip('"').strip("'")
    return None


def get(url, headers=None, timeout=30):
    req = urllib.request.Request(url, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return r.status, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.read()
    except Exception:
        return 0, b""


def rss_mb(pid):
    out = subprocess.run(["ps", "-o", "rss=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
    return int(out) / 1024 if out else 0.0


def ab(url, headers, n, c):
    cmd = ["ab", "-q", "-k", "-n", str(n), "-c", str(c)]
    for k, v in headers.items():
        cmd += ["-H", f"{k}: {v}"]
    out = subprocess.run(cmd + [url], capture_output=True, text=True).stdout
    def f(pat, cast=float, default=0):
        m = re.search(pat, out)
        return cast(m.group(1)) if m else default
    return {
        "rps": f(r"Requests per second:\s+([\d.]+)"),
        "mean_ms": f(r"Time per request:\s+([\d.]+) \[ms\] \(mean\)"),
        "p50": f(r"\s50%\s+(\d+)", int), "p95": f(r"\s95%\s+(\d+)", int), "p99": f(r"\s99%\s+(\d+)", int),
        "non2xx": f(r"Non-2xx responses:\s+(\d+)", int), "failed": f(r"Failed requests:\s+(\d+)", int),
        "bytes": f(r"Document Length:\s+(\d+)", int),
    }


def main():
    label, pub, port = sys.argv[1], sys.argv[2], int(sys.argv[3])
    args = sys.argv[4:]
    opt = lambda name, d=None: args[args.index(name) + 1] if name in args else d
    n, c = int(opt("--n", "2000")), int(opt("--c", "8"))
    token_file = opt("--token-file")
    extra_env = " ".join(args[i + 1] for i, a in enumerate(args) if a == "--env")
    base = f"http://127.0.0.1:{port}"
    tenant = env_value("Collector__ChinaTenantIds__0")
    hdr = {"X-Tenant-Id": tenant}
    if token_file:
        hdr["Authorization"] = "Bearer " + open(token_file).read().strip()

    os.makedirs(OUT, exist_ok=True)
    log = open(f"{OUT}/{label}.log", "w")
    t0 = time.time()
    proc = subprocess.Popen(
        ["bash", "-c", f"set -a; . {REPO}/.env; set +a; export ASPNETCORE_URLS={base} ASPNETCORE_ENVIRONMENT=Development {extra_env}; "
                       f"cd {pub} && exec dotnet Jogeoai.Api.dll"], stdout=log, stderr=subprocess.STDOUT)
    result = {"label": label, "endpoints": {}}
    peak = [0.0]
    stop = threading.Event()

    def sample():
        while not stop.is_set():
            peak[0] = max(peak[0], rss_mb(proc.pid))
            time.sleep(0.25)

    try:
        while time.time() - t0 < 90:
            if get(base + "/health/ready", timeout=2)[0] == 200:
                break
            if proc.poll() is not None:
                raise SystemExit(f"{label}: process exited early, see {OUT}/{label}.log")
            time.sleep(0.05)
        else:
            raise SystemExit(f"{label}: not ready in 90s")
        result["startup_s"] = round(time.time() - t0, 2)
        threading.Thread(target=sample, daemon=True).start()
        time.sleep(3)
        result["rss_idle_mb"] = round(rss_mb(proc.pid), 1)

        status, body = get(base + "/api/v1/sites", hdr)
        sites = json.loads(body) if status == 200 else []
        items = sites if isinstance(sites, list) else sites.get("items", sites.get("sites", []))
        site = (items[0].get("id") or items[0].get("siteId")) if items else None
        endpoints = [
            ("health/live", "/health/live", {}, n),
            ("health/ready", "/health/ready", {}, n),
            ("public/blog-articles", "/api/v1/public/blog-articles", {}, n),
            ("blog (SSR)", "/blog", {}, n),
            ("sites", "/api/v1/sites", hdr, n),
            ("credits", "/api/v1/credits", hdr, n),
        ]
        if token_file:
            endpoints.append(("auth/me", "/api/v1/auth/me", hdr, n))
        if site:
            endpoints += [
                ("site prompts", f"/api/v1/sites/{site}/prompts", hdr, n),
                ("site targets", f"/api/v1/sites/{site}/targets", hdr, n),
                ("analytics/overview", f"/api/v1/sites/{site}/analytics/overview", hdr, max(200, n // 10)),
            ]
        for name, path, h, count in endpoints:
            first_status, first_body = get(base + path, h)
            ab(base + path, h, min(300, count), 4)  # warm-up (JIT tiering, pools)
            r = ab(base + path, h, count, c)
            r["status"] = first_status
            result["endpoints"][name] = r
        result["rss_after_load_mb"] = round(rss_mb(proc.pid), 1)
        time.sleep(8)
        result["rss_settled_mb"] = round(rss_mb(proc.pid), 1)
        result["rss_peak_mb"] = round(peak[0], 1)
    finally:
        stop.set()
        proc.terminate()
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            proc.kill()
    json.dump(result, open(f"{OUT}/{label}.json", "w"), indent=1)
    print(f"== {label}: startup {result.get('startup_s')}s | RSS idle {result.get('rss_idle_mb')} / after-load "
          f"{result.get('rss_after_load_mb')} / settled {result.get('rss_settled_mb')} / peak {result.get('rss_peak_mb')} MB")
    print(f"{'endpoint':22}{'st':>4}{'bytes':>8}{'rps':>9}{'mean':>8}{'p50':>6}{'p95':>6}{'p99':>6}{'non2xx':>8}")
    for name, r in result["endpoints"].items():
        print(f"{name:22}{r['status']:>4}{r['bytes']:>8}{r['rps']:>9.0f}{r['mean_ms']:>8.2f}{r['p50']:>6}{r['p95']:>6}{r['p99']:>6}{r['non2xx']:>8}")


main()
