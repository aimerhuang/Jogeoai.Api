// Per-VM idle cost through serve(), including its normal poll interval and cleanup. The fake
// control plane predates the online heartbeat (404), so serve() behaves as before that route
// existed; the heartbeat itself is covered by apps/collector/src/android-web/heartbeat.test.ts.
// node node_modules/vitest/vitest.mjs run tests/perf/android-web-idle.test.ts
import type * as ChildProcess from "node:child_process";
import type * as Fs from "node:fs/promises";
import { basename } from "node:path";
import type * as Timers from "node:timers/promises";
import type * as Devices from "../../apps/collector/src/android-web/device.ts";
import { afterEach, expect, it, vi } from "vitest";
import { hash, sites, type Config } from "../../apps/collector/src/android-web/contracts.ts";
import { LocalDiagnostics } from "../../apps/collector/src/android-web/diagnostics.ts";
import { Journal } from "../../apps/collector/src/android-web/journal.ts";
import { serve } from "../../apps/collector/src/android-web/node.ts";

const fake = vi.hoisted(() => ({
  exec: vi.fn<(file: string, args: string[]) => Promise<{ stdout: string }>>(),
  read: vi.fn<(path: string) => Promise<string>>(),
  wait: vi.fn<(ms: number) => Promise<void>>(),
  connect: vi.fn(),
  lock: vi.fn<(name: string) => Promise<() => Promise<void>>>(),
  watch: vi.fn(),
  observe: vi.fn(),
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
// The heartbeat's device observation is not part of a binding visit.
vi.mock("../../apps/collector/src/android-web/device.ts", async (original) => ({
  ...(await original<typeof Devices>()),
  observeDevice: fake.observe,
}));
vi.mock("../../apps/collector/src/device-foreground.ts", () => ({ lockDevice: fake.lock }));
vi.mock("../../apps/collector/src/android-web/transport-watch.ts", () => ({
  watchAdbTransports: fake.watch,
}));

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

type Mode = "declared" | "synced";
type Options = {
  mode: Mode;
  duration?: number;
  ioMs?: number;
  switches?: Partial<Config>;
  // The control plane can already know this binding is ready when the node starts.
  queued?: { bindingId: string; enqueued: number };
};

async function simulate({
  mode,
  duration = WINDOW_MS,
  switches = {},
  queued,
  ioMs = IO_MS,
}: Options) {
  const start = Date.parse(contract.reviewedAt);
  const end = start + duration;
  vi.useFakeTimers({ toFake: ["Date"], now: start });
  vi.setSystemTime(start);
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
  const emptyCounts = {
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
  const minutes = Array.from({ length: Math.ceil(duration / WINDOW_MS) }, () => ({
    ...emptyCounts,
  }));
  const count = (key: keyof typeof emptyCounts) => {
    const bucket = minutes[Math.floor((Date.now() - start) / WINDOW_MS)];
    if (bucket) bucket[key]++;
  };
  const visits: { bindingId: string; events: string[] }[] = [];
  const leases: { bindingId: string; at: number }[] = [];
  const probes: { bindingId: string; at: number }[] = [];
  let visit: (typeof visits)[number] | undefined;
  let claimed: number | undefined,
    finished = false;
  const note = (event: string) => visit?.events.push(event);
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
    ...switches,
  };
  vi.spyOn(LocalDiagnostics.prototype, "expire").mockResolvedValue(undefined);
  vi.spyOn(Journal.prototype, "recordTimes").mockResolvedValue(undefined);
  const warning = vi.spyOn(console, "warn").mockImplementation(() => {});
  fake.observe.mockResolvedValue({ state: "ready" });
  let heartbeats = 0;
  fake.read.mockImplementation(async (path) => {
    if (basename(path) === "leidian.vbox") return `<Machine uuid="{${instanceUuid}}"/>`;
    const binding = bindings.find((b) => b.contract === basename(path));
    if (binding) return JSON.stringify({ ...contract, platformCode: binding.platformCode });
    if (path.endsWith(".web.enc")) throw Object.assign(new Error("missing"), { code: "ENOENT" });
    throw new Error("unexpected synthetic path");
  });
  const serial = "emulator-5556";
  const transports = new Map([[serial, "1"]]);
  const closeWatch = vi.fn();
  fake.watch.mockClear().mockReturnValue({ snapshot: () => transports, close: closeWatch });
  let foregroundHeld = false;
  fake.lock.mockImplementation(async (name) => {
    if (name.startsWith("android-web-journal/")) {
      expect(visit).toBeUndefined();
      visit = { bindingId: name.split("/").at(-1)!, events: [] };
      visits.push(visit);
      return async () => {
        visit = undefined;
      };
    }
    expect(name).toBe(serial);
    expect(foregroundHeld).toBe(false);
    foregroundHeld = true;
    note("lock");
    count("foregroundLocks");
    const acquiredAt = Date.now();
    return async () => {
      for (const [i, counts] of minutes.entries()) {
        const from = Math.max(acquiredAt, start + i * WINDOW_MS);
        const until = Math.min(Date.now(), start + (i + 1) * WINDOW_MS, end);
        counts.lockHeldMs += Math.max(0, until - from);
      }
      note("unlock");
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
      note("ldconsole");
      count("ldconsole");
      await elapse(ioMs);
      return { stdout: serial };
    }
    expect(file).toBe(config.adb);
    expect(args.slice(0, 2)).toEqual(["-s", serial]);
    const command = args.slice(2).join(" ");
    note(command);
    if (claimed !== undefined && command === `shell dumpsys package ${pkg}`) {
      expect(foregroundHeld).toBe(true);
    }
    expect(stdout.has(command)).toBe(true);
    count("adb");
    if (args[2] === "forward") count(args[3] === "--remove" ? "forwardsRemoved" : "forwardsOpened");
    await elapse(ioMs);
    return { stdout: stdout.get(command)! };
  });
  const context = {
    pages: () =>
      platforms.map((platformCode, index) => ({
        context: () => context,
        url: () => sites[platformCode],
        evaluate: async () => {
          note("visibility");
          count("pageReads");
          await elapse(ioMs);
          return index === 0;
        },
        locator(selector: string) {
          const locator = {
            filter: () => locator,
            first: () => locator,
            isVisible: async () => {
              note(selector);
              count("pageReads");
              await elapse(ioMs);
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
    note("connect");
    expect(address).toBe("http://127.0.0.1:9876");
    count("cdpOpened");
    await elapse(ioMs);
    return {
      contexts: () => [context],
      close: async () => {
        note("close");
        count("cdpClosed");
        await elapse(ioMs);
      },
    };
  });
  vi.stubGlobal("fetch", async (url: URL, init: RequestInit) => {
    const route = url.pathname.split("/").at(-1);
    let response;
    if (route === "heartbeat") {
      heartbeats++;
      return new Response("", { status: 404 });
    }
    if (route === "bindings") {
      count("bindingSyncs");
      response = {
        bindings: bindings.map((b) => ({ ...b, deviceId: device.deviceId, enabled: true })),
      };
    } else if (route === "probe") {
      const body = JSON.parse(init.body as string) as { state: string; bindingId: string };
      expect(body.state).toBe(claimed === undefined ? "ready" : "contract_invalid");
      if (Date.now() < end) probes.push({ bindingId: body.bindingId, at: Date.now() - start });
      note("probe");
      count("probes");
      response = { disposition: "accepted" };
    } else if (route === "fail") {
      expect(claimed).toBeDefined();
      expect(JSON.parse(init.body as string)).toMatchObject({
        code: "contract_invalid",
        sendState: "not_sent",
        clickObserved: false,
      });
      finished = true;
      stop.abort();
      response = { disposition: "accepted", attemptEnded: true };
    } else {
      expect(route).toBe("leases");
      expect(foregroundHeld).toBe(true);
      note("lease");
      count("leases");
      const { bindingId } = JSON.parse(init.body as string) as { bindingId: string };
      const at = Date.now() - start;
      if (Date.now() < end) leases.push({ bindingId, at });
      if (
        queued &&
        queued.bindingId === bindingId &&
        at >= queued.enqueued &&
        claimed === undefined
      ) {
        claimed = at;
        // The synthetic installed version changes after this task becomes claimable. Its
        // normal pre-send failure also proves the physical identity was read under this lock.
        stdout.set(`shell dumpsys package ${pkg}`, "versionName=10");
        const b = bindings.find((binding) => binding.bindingId === bindingId)!;
        response = {
          task: {
            ...b,
            deviceId: device.deviceId,
            browserPackage: pkg,
            taskId: instanceUuid,
            checkId: instanceUuid,
            runId: instanceUuid,
            promptId: instanceUuid,
            promptText: "合成问题",
            promptSha256: hash("合成问题"),
            entryCode: b.platformCode + ".consumer_web",
            contractVersion: contract.version,
            leaseVersion: 1,
            recoveryOnly: false,
            leaseUntil: new Date(Date.now() + 180_000).toISOString(),
            queueDeadlineAt: new Date(end + 180_000).toISOString(),
            executionDeadlineAt: new Date(end + 180_000).toISOString(),
          },
        };
      } else response = { task: null };
    }
    await elapse(ioMs);
    return Response.json(response);
  });
  await serve(config, "synthetic", Buffer.alloc(32), stop.signal);
  // Tried once at start; an API without the route is not asked again before a restart.
  expect(heartbeats).toBe(1);
  if (queued) {
    expect(claimed).toBeDefined();
    expect(finished).toBe(true);
  } else expect(warning).not.toHaveBeenCalled();
  if (switches.idleLeaseFirst || switches.cacheIdleIdentity) {
    expect(fake.watch).toHaveBeenCalledOnce();
    expect(closeWatch).toHaveBeenCalledOnce();
  } else expect(fake.watch).not.toHaveBeenCalled();
  expect(foregroundHeld).toBe(false);
  return { minutes, visits, leases, probes, claimed };
}

const baseline = [
  "ldconsole",
  "get-state",
  "shell getprop sys.boot_completed",
  "shell dumpsys package com.android.browser",
  "lock",
  "shell ps -A -o NAME",
  "shell pidof com.android.browser",
  "shell cat /proc/net/unix",
  "forward tcp:0 localabstract:webview_devtools_remote_123",
  "connect",
  "visibility",
  ".challenge",
  ".login",
  ".limit",
  ".account",
  ".mode",
  "probe",
  "lease",
  "close",
  "forward --remove tcp:9876",
  "unlock",
];
const disabled = {
  idleLeaseFirst: false,
  periodicProbes: false,
  pacedIdlePolling: false,
  cacheIdleIdentity: false,
};
const enabled = {
  idleLeaseFirst: true,
  periodicProbes: true,
  pacedIdlePolling: true,
  cacheIdleIdentity: true,
};

function summary(counts: Awaited<ReturnType<typeof simulate>>["minutes"][number]) {
  return {
    ...counts,
    apiRequests: counts.probes + counts.leases + counts.bindingSyncs,
    lockHeldPercent: (100 * counts.lockHeldMs) / WINDOW_MS,
  };
}

it.each(["declared", "synced"] as const)(
  "preserves the W0 idle command sequence and one-minute budget (%s)",
  async (mode) => {
    for (const switches of [{}, disabled]) {
      const { minutes, visits } = await simulate({ mode, switches });
      const result = summary(minutes[0]!);
      expect(result).toMatchObject({
        probes: 24,
        leases: 24,
        bindingSyncs: mode === "synced" ? 1 : 0,
        apiRequests: mode === "synced" ? 49 : 48,
        adb: 192,
        ldconsole: 24,
        forwardsOpened: 24,
        forwardsRemoved: 24,
        cdpOpened: 24,
        cdpClosed: 24,
        foregroundLocks: 24,
        lockHeldMs: 32_400,
        lockHeldPercent: 54,
      });
      for (const [i, visit] of visits.entries()) {
        expect(visit.bindingId).toBe(bindings[i % bindings.length]!.bindingId);
        expect(visit.events).toEqual(baseline);
      }
      if (switches === disabled) console.log(JSON.stringify({ mode, features: "off", ...result }));
    }
  },
);

function pollGaps(run: Awaited<ReturnType<typeof simulate>>) {
  const lastVisit = new Map<string, number>();
  return run.leases.map(({ bindingId, at }) => {
    const previous = lastVisit.get(bindingId) ?? 0;
    lastVisit.set(bindingId, at);
    return { bindingId, previous, gap: at - previous };
  });
}

it.each([false, true])(
  "opens the browser only on renewal and respects idleLeaseFirst=%s when pacing and caching are off",
  async (idleLeaseFirst) => {
    const { visits } = await simulate({
      mode: "declared",
      duration: 4 * WINDOW_MS,
      switches: { periodicProbes: true, idleLeaseFirst },
    });
    const debugSession = [
      "forward tcp:0 localabstract:webview_devtools_remote_123",
      "connect",
      "close",
      "forward --remove tcp:9876",
      "probe",
    ];
    for (const binding of bindings) {
      const own = visits.filter((visit) => visit.bindingId === binding.bindingId);
      const renewed = own.filter((visit) => visit.events.includes("probe"));
      expect(renewed.length).toBeGreaterThanOrEqual(2);
      expect(own.length).toBeGreaterThan(renewed.length);
      for (const { events } of own) {
        const observed = events.filter((e) => e === "lease" || debugSession.includes(e));
        if (events.includes("probe")) {
          expect(observed).toEqual(
            idleLeaseFirst ? ["lease", ...debugSession] : [...debugSession, "lease"],
          );
        } else {
          expect(observed).toEqual(["lease"]);
        }
      }
    }
  },
);

async function verifyCadence(
  options: Options,
  run: Awaited<ReturnType<typeof simulate>>,
  legacyLap: number,
) {
  const worst = pollGaps(run).reduce((a, b) => (a.gap >= b.gap ? a : b));
  expect(worst.gap).toBeLessThanOrEqual(legacyLap);
  // Queue immediately after this binding's empty poll at the worst phase of the measured
  // schedule. Repeat the actual serve loop and return the task from the fake control plane.
  const queued = { bindingId: worst.bindingId, enqueued: worst.previous + 1 };
  const delivery = await simulate({ ...options, switches: enabled, queued });
  expect(delivery.claimed! - queued.enqueued).toBeLessThanOrEqual(legacyLap);
  return { maxPollGapMs: worst.gap, queueDelayMs: delivery.claimed! - queued.enqueued };
}

it.each(["declared", "synced"] as const)(
  "bounds ten idle minutes including cold start and leases a newly queued task (%s)",
  async (mode) => {
    const duration = 10 * WINDOW_MS;
    const legacy = await simulate({ mode, duration });
    const legacyLap = Math.max(...pollGaps(legacy).map((poll) => poll.gap));
    const run = await simulate({ mode, duration, switches: enabled });
    for (const b of bindings) {
      const probes = run.probes.filter((p) => p.bindingId === b.bindingId);
      expect(probes.length).toBeGreaterThanOrEqual(5);
      expect(probes.length).toBeLessThanOrEqual(6);
      expect(probes[0]!.at).toBeLessThanOrEqual(120_000);
      for (let i = 1; i < probes.length; i++) {
        const gap = probes[i]!.at - probes[i - 1]!.at;
        expect(gap).toBeLessThanOrEqual(120_000 + legacyLap);
        expect(gap).toBeGreaterThanOrEqual(120_000 - legacyLap);
      }
    }
    for (const visit of run.visits) {
      if (!visit.events.includes("probe")) {
        expect(visit.events.every((e) => ["lock", "lease", "unlock"].includes(e))).toBe(true);
      } else {
        expect(visit.events.filter((e) => e === "connect")).toHaveLength(1);
        expect(visit.events.filter((e) => e === "close")).toHaveLength(1);
        expect(visit.events.filter((e) => e === "forward --remove tcp:9876")).toHaveLength(1);
      }
    }
    const metrics = run.minutes.map(summary);
    for (const [index, minute] of metrics.entries()) {
      expect(minute.apiRequests).toBeLessThanOrEqual(mode === "synced" ? 49 : 48);
      expect(minute.apiRequests).toBeLessThanOrEqual(summary(legacy.minutes[index]!).apiRequests);
      expect(minute.adb + minute.ldconsole).toBeLessThanOrEqual(43);
      expect(minute.cdpOpened).toBeLessThanOrEqual(4);
      expect(minute.lockHeldMs).toBeLessThanOrEqual(6_480);
    }
    const { maxPollGapMs, queueDelayMs } = await verifyCadence({ mode, duration }, run, legacyLap);
    // An already-ready binding can be assigned during staggered cold start, before this node
    // renews its probe. The old control-plane observation still has a five-minute lifetime.
    const last = bindings.at(-1)!.bindingId;
    const cold = await simulate({
      mode,
      duration,
      switches: enabled,
      queued: { bindingId: last, enqueued: 0 },
    });
    expect(cold.claimed!).toBeLessThanOrEqual(legacyLap);
    expect(cold.claimed!).toBeLessThan(run.probes.find((p) => p.bindingId === last)!.at);
    console.log(
      JSON.stringify({
        mode,
        features: "on",
        apiRequestsPerMinute: metrics.map((m) => m.apiRequests),
        adbPerMinute: metrics.map((m) => m.adb),
        ldconsolePerMinute: metrics.map((m) => m.ldconsole),
        cdpOpenedPerMinute: metrics.map((m) => m.cdpOpened),
        lockHeldMsPerMinute: metrics.map((m) => m.lockHeldMs),
        perBindingProbes: bindings.map(
          (b) => run.probes.filter((p) => p.bindingId === b.bindingId).length,
        ),
        legacyLapMs: legacyLap,
        maxPollGapMs,
        queueDelayMs,
        coldQueueDelayMs: cold.claimed,
      }),
    );
  },
);

it.each([10, 300])(
  "adapts to %i ms I/O without increasing queue delay or API requests",
  async (ioMs) => {
    const options: Options = { mode: "declared", ioMs, duration: 5 * WINDOW_MS };
    const legacy = await simulate(options);
    const run = await simulate({ ...options, switches: enabled });
    const legacyLap = Math.max(...pollGaps(legacy).map((poll) => poll.gap));
    const apiPerMinute = run.minutes.map((m) => summary(m).apiRequests);
    const legacyApi = legacy.minutes.map((m) => summary(m).apiRequests);
    for (const [i, requests] of apiPerMinute.entries()) {
      expect(requests).toBeLessThanOrEqual(legacyApi[i]!);
    }
    const timing = await verifyCadence(options, run, legacyLap);
    console.log(
      JSON.stringify({
        ioMs: options.ioMs,
        legacyLapMs: legacyLap,
        ...timing,
        apiPerMinute,
        legacyApi,
      }),
    );
  },
);
