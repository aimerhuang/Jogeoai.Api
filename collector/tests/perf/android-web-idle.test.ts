// Per-VM idle cost through serve(), including its normal poll interval and cleanup.
// node node_modules/vitest/vitest.mjs run tests/perf/android-web-idle.test.ts
import type * as ChildProcess from "node:child_process";
import type * as Fs from "node:fs/promises";
import { basename } from "node:path";
import type * as Timers from "node:timers/promises";
import { afterEach, expect, it, vi } from "vitest";
import { sites, type Config } from "../../apps/collector/src/android-web/contracts.ts";
import { LocalDiagnostics } from "../../apps/collector/src/android-web/diagnostics.ts";
import { serve } from "../../apps/collector/src/android-web/node.ts";

const fake = vi.hoisted(() => ({
  exec: vi.fn<(file: string, args: string[]) => Promise<{ stdout: string }>>(),
  read: vi.fn<(path: string) => Promise<string>>(),
  wait: vi.fn<(ms: number) => Promise<void>>(),
  connect: vi.fn(),
  lock: vi.fn<(name: string) => Promise<() => Promise<void>>>(),
}));
vi.mock("node:child_process", async (original) => ({
  ...(await original<typeof ChildProcess>()),
  execFile: Object.assign(
    () => {
      throw new Error("unexpected raw exec");
    },
    {
      [Symbol.for("nodejs.util.promisify.custom")]: fake.exec,
    },
  ),
}));
vi.mock("node:fs/promises", async (original) => ({
  ...(await original<typeof Fs>()),
  readFile: fake.read,
}));
vi.mock("node:timers/promises", async (original) => ({
  ...(await original<typeof Timers>()),
  setTimeout: fake.wait,
}));
vi.mock("playwright", () => ({ chromium: { connectOverCDP: fake.connect } }));
vi.mock("../../apps/collector/src/device-foreground.ts", () => ({ lockDevice: fake.lock }));

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

const WINDOW_MS = 60_000;
// Each simulated external operation costs 90 ms. The healthy idle visit then takes
// about 1.5 s before the default 1 s inter-binding pause (the runbook's reference case).
const IO_MS = 90;
const instanceUuid = "10000000-0000-4000-8000-000000000001";
const platforms = Object.keys(sites) as Array<keyof typeof sites>;
const bindings = platforms.map((platformCode, index) => ({
  bindingId: `10000000-0000-4000-8000-${String(index + 10).padStart(12, "0")}`,
  tenantId: "10000000-0000-4000-8000-000000000003",
  siteId: "10000000-0000-4000-8000-000000000004",
  platformCode,
  contract: platformCode + ".json",
}));
const contract = {
  platformCode: "kimi",
  browserVersion: "9",
  version: "synthetic",
  reviewedAt: "2026-01-01T00:00:00Z",
  selectors: {
    signedIn: ".account",
    login: ".login",
    challenge: ".challenge",
    rateLimited: ".limit",
    mode: ".mode",
    composer: ".input",
    send: ".send",
    user: ".user",
    assistant: ".assistant",
    body: ".body",
    complete: ".done",
    generating: ".generating",
  },
};

it.each(["declared", "synced"] as const)(
  "counts one ready idle VM over 60 seconds (%s binding)",
  async (mode) => {
    const start = Date.parse(contract.reviewedAt);
    const end = start + WINDOW_MS;
    vi.useFakeTimers({ toFake: ["Date"], now: start });
    const stop = new AbortController();
    // Concurrent I/O due at the same instant overlaps. No host clock or real timers are measured.
    async function elapse(ms: number) {
      const due = Date.now() + ms;
      await Promise.resolve();
      if (due > Date.now()) vi.setSystemTime(due);
    }
    fake.wait.mockImplementation(async (ms) => {
      await elapse(ms);
      if (Date.now() >= end) stop.abort();
    });
    const counts = {
      probes: 0,
      leases: 0,
      bindingSyncs: 0,
      adb: 0,
      ldconsole: 0,
      forwardsOpened: 0,
      forwardsRemoved: 0,
      cdpOpened: 0,
      cdpClosed: 0,
      pageReads: 0,
      foregroundLocks: 0,
      lockHeldMs: 0,
    };
    const count = (key: keyof typeof counts) => {
      if (Date.now() < end) counts[key]++;
    };
    const device = {
      deviceId: "synthetic-vm",
      index: 0,
      instanceUuid,
      browserPackage: "com.android.browser" as const,
      synced: mode === "synced",
      bindings: mode === "synced" ? [] : bindings,
    };
    const config: Config = {
      api: "http://127.0.0.1/",
      nodeId: "synthetic",
      adb: "fake-adb",
      ldconsole: "fake-ldconsole",
      vmRoot: "fixture",
      spool: "fixture",
      contractDir: "fixture",
      pageReads: "sequential",
      devices: [device],
    };
    vi.spyOn(LocalDiagnostics.prototype, "expire").mockResolvedValue(undefined);
    const warning = vi.spyOn(console, "warn").mockImplementation(() => {});
    fake.read.mockImplementation(async (path) => {
      if (basename(path) === "leidian.vbox") return `<Machine uuid="{${instanceUuid}}"/>`;
      const binding = bindings.find((b) => b.contract === basename(path));
      if (binding) return JSON.stringify({ ...contract, platformCode: binding.platformCode });
      if (path.endsWith(".web.enc")) throw Object.assign(new Error("missing"), { code: "ENOENT" });
      throw new Error("unexpected synthetic path");
    });
    const serial = "emulator-5556";
    let foregroundHeld = false;
    fake.lock.mockImplementation(async (name) => {
      if (name.startsWith("android-web-journal/")) return async () => {};
      expect(name).toBe(serial);
      expect(foregroundHeld).toBe(false);
      foregroundHeld = true;
      count("foregroundLocks");
      const acquiredAt = Date.now();
      return async () => {
        counts.lockHeldMs += Math.max(0, Math.min(Date.now(), end) - acquiredAt);
        foregroundHeld = false;
      };
    });
    const pkg = device.browserPackage;
    const stdout = new Map([
      ["get-state", "device"],
      ["shell getprop sys.boot_completed", "1"],
      [`shell dumpsys package ${pkg}`, "versionName=9"],
      ["shell ps -A -o NAME", pkg],
      [`shell pidof ${pkg}`, "123"],
      ["shell cat /proc/net/unix", "socket @webview_devtools_remote_123"],
      ["forward tcp:0 localabstract:webview_devtools_remote_123", "9876"],
      ["forward --remove tcp:9876", ""],
    ]);
    fake.exec.mockImplementation(async (file, args) => {
      if (file === config.ldconsole) {
        expect(args).toEqual(["adb", "--index", "0", "--command", "get-serialno"]);
        count("ldconsole");
        await elapse(IO_MS);
        return { stdout: serial };
      }
      expect(file).toBe(config.adb);
      expect(args.slice(0, 2)).toEqual(["-s", serial]);
      const command = args.slice(2).join(" ");
      expect(stdout.has(command)).toBe(true);
      count("adb");
      if (args[2] === "forward")
        count(args[3] === "--remove" ? "forwardsRemoved" : "forwardsOpened");
      await elapse(IO_MS);
      return { stdout: stdout.get(command)! };
    });
    const context = {
      pages: () =>
        platforms.map((platformCode, index) => ({
          context: () => context,
          url: () => sites[platformCode],
          evaluate: async () => {
            count("pageReads");
            await elapse(IO_MS);
            return index === 0;
          },
          locator(selector: string) {
            const locator = {
              filter: () => locator,
              first: () => locator,
              isVisible: async () => {
                count("pageReads");
                await elapse(IO_MS);
                return (
                  selector === contract.selectors.signedIn || selector === contract.selectors.mode
                );
              },
            };
            return locator;
          },
        })),
    };
    fake.connect.mockImplementation(async (address: string) => {
      expect(address).toBe("http://127.0.0.1:9876");
      count("cdpOpened");
      await elapse(IO_MS);
      return {
        contexts: () => [context],
        close: async () => {
          count("cdpClosed");
          await elapse(IO_MS);
        },
      };
    });
    vi.stubGlobal("fetch", async (url: URL, init: RequestInit) => {
      const route = url.pathname.split("/").at(-1);
      let response;
      if (route === "bindings") {
        count("bindingSyncs");
        response = {
          bindings: bindings.map((b) => ({ ...b, deviceId: device.deviceId, enabled: true })),
        };
      } else if (route === "probe") {
        expect(JSON.parse(init.body as string).state).toBe("ready");
        count("probes");
        response = { disposition: "accepted" };
      } else {
        expect(route).toBe("leases");
        expect(foregroundHeld).toBe(true);
        count("leases");
        response = { task: null };
      }
      await elapse(IO_MS);
      return Response.json(response);
    });
    await serve(config, "synthetic", Buffer.alloc(32), stop.signal);
    expect(warning).not.toHaveBeenCalled();
    expect(counts.leases).toBeGreaterThan(0);
    expect(counts.probes).toBe(counts.leases);
    expect(counts.cdpOpened).toBe(counts.cdpClosed);
    expect(counts.forwardsOpened).toBe(counts.forwardsRemoved);
    expect(foregroundHeld).toBe(false);
    expect(counts.bindingSyncs).toBe(mode === "synced" ? 1 : 0);
    expect(counts.lockHeldMs).toBeGreaterThan(0);
    expect(counts.lockHeldMs).toBeLessThanOrEqual(WINDOW_MS);
    console.log(
      JSON.stringify({
        mode,
        vmCount: 1,
        enabledBindings: bindings.length,
        windowMs: WINDOW_MS,
        syntheticIoMs: IO_MS,
        apiRequests: counts.probes + counts.leases + counts.bindingSyncs,
        ...counts,
        lockHeldPercent: Number(((100 * counts.lockHeldMs) / WINDOW_MS).toFixed(2)),
      }),
    );
  },
);
