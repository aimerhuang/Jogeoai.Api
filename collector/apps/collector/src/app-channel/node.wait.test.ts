import type { AppDeviceDetailState, AppLeasedTask } from "@aivc/contracts";
import { randomUUID } from "node:crypto";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { AttemptOutcome, AttemptRequest } from "./adapter.ts";
import { parseBindings, resolveBindings, type ResolvedBinding } from "./bindings.ts";
import {
  AppControlPlaneError,
  type AppControlPlane,
  type TaskWaitRequest,
  type TaskWaitResponse,
  type TerminalHeartbeatRequest,
} from "./control-plane.ts";
import type { TaskState } from "./evidence.ts";
import {
  controlPlaneFailureCode,
  failureDetailFor,
  inventoryRevision,
  runNode,
  type NodeOptions,
} from "./node.ts";
import type { Preflight } from "./preflight.ts";
import { DEVICE_A, DEVICE_B, bindingsFixture } from "./test-fixtures.ts";

// Wait mode of the resident node (task 12-12-app-idle-dispatch-collector, prd C2–C7), on fake
// timers against a fake control plane and fake devices. No device, Appium or real control plane.

// The foreground lock is a local socket; here it is only counted.
const locks = vi.hoisted(() => ({ calls: [] as string[] }));
vi.mock("../device-foreground.ts", () => ({
  lockDevice: async (serial: string) => {
    locks.calls.push(serial);
    return async () => {};
  },
}));

const NODE = "mac-local";
const WAIT_CAPABILITIES = ["candidate-wait-v1", "terminal-heartbeat-v1"];
const ALL_CAPABILITIES = [...WAIT_CAPABILITIES, "failure-detail-v1"];
const MINUTE = 60_000;
const bindingIdOf = (binding: ResolvedBinding) =>
  `00000000-0000-4000-8000-0000000000${binding.device.id === DEVICE_A ? "a" : "b"}${
    binding.platformCode === "doubao" ? "1" : "2"
  }`;
const resolved = () => resolveBindings(parseBindings(bindingsFixture()));
const bindingOf = (device: string, platform: string) =>
  resolved().find((binding) => binding.device.id === device && binding.platformCode === platform)!;

function taskFor(binding: ResolvedBinding): AppLeasedTask {
  return {
    id: randomUUID(),
    tenantId: "11111111-1111-4111-8111-111111111111",
    runId: "22222222-2222-4222-8222-222222222222",
    checkId: "33333333-3333-4333-8333-333333333333",
    brandProjectId: "44444444-4444-4444-8444-444444444444",
    platformCode: binding.platformCode as AppLeasedTask["platformCode"],
    platformEntryCode: `${binding.platformCode}.consumer_app`,
    questionVersionId: "55555555-5555-4555-8555-555555555555",
    questionText: "合成租户提问",
    region: "cn",
    language: "zh-CN",
    channel: "consumer_app",
    promptRuleVersion: 1,
    deadlineAt: "2027-11-23T15:59:59.000Z",
    leaseVersion: 1,
    leaseExpiresAt: new Date(Date.now() + 180_000).toISOString(),
    bindingId: bindingIdOf(binding),
  };
}
type Candidate = TaskWaitResponse["candidates"][number];
const hint = (
  binding: ResolvedBinding,
  kind = "lease",
  extra: Partial<Candidate> = {},
): Candidate => ({
  bindingId: bindingIdOf(binding),
  deviceId: binding.device.id,
  platformCode: binding.platformCode,
  kind,
  expiresInSeconds: 20,
  ...extra,
});

// A control plane with the wait-mode routes. Every call is recorded with its (fake) time.
class FakeControlPlane implements AppControlPlane {
  readonly calls: { route: string; body: unknown; at: number }[] = [];
  readonly queue: AppLeasedTask[] = [];
  capabilities: string[] | undefined = ALL_CAPABILITIES;
  reportRuntime: unknown;
  heartbeatRuntime: unknown;
  resyncOnce = false;
  heartbeatError?: () => AppControlPlaneError | undefined;
  waitError?: () => AppControlPlaneError | undefined;
  failureError?: () => AppControlPlaneError | undefined;
  // Answered to every wait as a real server does while the hint holds: minus what the wait
  // names unavailable.
  repeat: Candidate[] = [];
  leaseReason?: "binding_stopped";
  inFlightWaits = 0;
  peakWaits = 0;
  private readonly offered: Candidate[][] = [];
  private pending?: (candidates: Candidate[]) => void;
  constructor(private readonly bindings: ResolvedBinding[]) {}

  private record(route: string, body: unknown) {
    this.calls.push({ route, body, at: Date.now() });
  }
  routes<T = unknown>(route: string): T[] {
    return this.calls.filter((call) => call.route === route).map((call) => call.body as T);
  }
  times(route: string) {
    return this.calls.filter((call) => call.route === route).map((call) => call.at);
  }
  // Answers the wait in flight with these hints, or the next one.
  offer(...candidates: Candidate[]) {
    if (this.pending) this.pending(candidates);
    else this.offered.push(candidates);
  }

  reportBindings: AppControlPlane["reportBindings"] = async (body) => {
    this.record("bindings/report", body);
    return {
      dispatchProtocol: "device-v1",
      bindings: body.bindings.map((item) => {
        const binding = this.bindings.find(
          (candidate) =>
            candidate.device.id === item.deviceId && candidate.platformCode === item.platformCode,
        )!;
        const stopped = item.health !== "ok";
        return {
          deviceId: item.deviceId,
          platformCode: item.platformCode,
          bindingId: bindingIdOf(binding),
          status: stopped ? ("stopped" as const) : ("active" as const),
          stopReason: stopped ? (item.health as "device_offline") : null,
          cooldownUntil: null,
          minIntervalSeconds: 100,
          dailyQuota: null,
        };
      }),
      rejected: [],
      ...(this.capabilities ? { capabilities: this.capabilities } : {}),
      ...(this.reportRuntime === undefined ? {} : { runtime: this.reportRuntime }),
    };
  };
  terminalHeartbeat: NonNullable<AppControlPlane["terminalHeartbeat"]> = async (body) => {
    this.record("terminal/heartbeat", body);
    const error = this.heartbeatError?.();
    if (error) throw error;
    const resync = this.resyncOnce;
    this.resyncOnce = false;
    return { runtime: this.heartbeatRuntime, resync };
  };
  waitForCandidates: NonNullable<AppControlPlane["waitForCandidates"]> = async (body, signal) => {
    this.record("tasks/wait", body);
    this.peakWaits = Math.max(this.peakWaits, ++this.inFlightWaits);
    try {
      const error = this.waitError?.();
      if (error) throw error;
      if (signal.aborted) throw new AppControlPlaneError("unavailable");
      const repeated = this.repeat.filter(
        (candidate) =>
          !body.unavailable.some(
            (item) =>
              item.deviceId === candidate.deviceId &&
              (item.platformCode === null || item.platformCode === candidate.platformCode),
          ),
      );
      const ready = this.offered.shift() ?? (repeated.length ? repeated : undefined);
      if (ready) return { candidates: ready };
      const candidates = await new Promise<Candidate[]>((resolve, reject) => {
        const timer = setTimeout(() => resolve([]), body.waitSeconds * 1000);
        this.pending = (offered) => {
          clearTimeout(timer);
          resolve(offered);
        };
        signal.addEventListener(
          "abort",
          () => {
            clearTimeout(timer);
            reject(new AppControlPlaneError("unavailable"));
          },
          { once: true },
        );
      });
      return { candidates };
    } finally {
      this.pending = undefined;
      this.inFlightWaits--;
    }
  };
  lease: AppControlPlane["lease"] = async (body) => {
    this.record("leases", body);
    if (this.leaseReason) return { task: null, reason: this.leaseReason, retryAfterSeconds: 60 };
    const index = this.queue.findIndex((task) => task.bindingId === body.bindingId);
    if (index < 0) return { task: null, reason: "no_task", retryAfterSeconds: 1 };
    const task = this.queue.splice(index, 1)[0]!;
    return {
      task,
      deadlineMs: performance.now() + 180_000,
      reason: null,
      retryAfterSeconds: null,
    };
  };
  heartbeat: AppControlPlane["heartbeat"] = async (body) => {
    this.record("heartbeats", body);
    return {
      leaseExpiresAt: new Date(Date.now() + 180_000).toISOString(),
      deadlineMs: performance.now() + 180_000,
    };
  };
  reportSent: AppControlPlane["reportSent"] = async (body) => {
    this.record("sent", body);
    return { disposition: "accepted" };
  };
  reportFailure: AppControlPlane["reportFailure"] = async (body) => {
    this.record("failures", body);
    const error = this.failureError?.();
    if (error) throw error;
    return {
      bindingStatus: "active",
      stopReason: null,
      cooldownUntil: null,
      taskDisposition: "requeued",
      platformPaused: false,
      platformUnavailable: false,
    };
  };
  submitResult: AppControlPlane["submitResult"] = async (body) => {
    this.record("results", body);
    return { disposition: "accepted", sampleId: randomUUID() };
  };
}

function memoryStore(
  initial: TaskState[] = [],
): NodeOptions["store"] & { states: Map<string, TaskState> } {
  const states = new Map<string, TaskState>(
    initial.map((state) => [`${state.taskId}.${state.leaseVersion}`, state]),
  );
  return {
    states,
    readRecord: async () => undefined,
    readLedger: async () => [],
    readTaskState: async (taskId, leaseVersion) =>
      [...states.values()].find(
        (state) =>
          state.taskId === taskId &&
          (leaseVersion === undefined || state.leaseVersion === leaseVersion),
      ),
    writeTaskState: async (state) => {
      states.set(`${state.taskId}.${state.leaseVersion}`, state);
    },
    pendingTaskStates: async () =>
      [...states.values()].filter(
        (state) =>
          state.state === "started" ||
          state.pendingSubmit ||
          state.pendingSent ||
          state.failure?.pending,
      ),
    taskAttempts: async (taskId) => [...states.values()].filter((state) => state.taskId === taskId),
  };
}

// Devices that answer as `online` says; every call is counted.
function devices(bindings: ResolvedBinding[]) {
  const ids = [...new Set(bindings.map((binding) => binding.device.id))];
  const world = {
    offline: new Set<string>(),
    scans: 0,
    online: [] as (string | undefined)[],
    inspector: {
      async scanDevices(): Promise<Map<string, AppDeviceDetailState>> {
        world.scans++;
        return new Map(ids.map((id) => [id, world.offline.has(id) ? "not_running" : "ready"]));
      },
      async onlineDevices(deviceId?: string) {
        world.online.push(deviceId);
        return new Map(
          ids
            .filter((id) => (!deviceId || id === deviceId) && !world.offline.has(id))
            .map((id) => [id, `serial-${id}`]),
        );
      },
    },
  };
  return world;
}

const failed = (failureCode: AttemptOutcome["failureCode"]): AttemptOutcome => ({
  answerId: null,
  status: "failed",
  failureCode,
  phase: "pre_send",
});

interface Started {
  cp: FakeControlPlane;
  world: ReturnType<typeof devices>;
  store: ReturnType<typeof memoryStore>;
  logs: Record<string, unknown>[];
  attempts: AttemptRequest[];
  preflights: { device: string; platform: string; serial: string }[];
  events(event: string): Record<string, unknown>[];
  waits(): TaskWaitRequest[];
  advance(ms: number): Promise<void>;
  stop(): Promise<void>;
}
let running: Started | undefined;
afterEach(async () => {
  await running?.stop();
  running = undefined;
  locks.calls.length = 0;
  vi.useRealTimers();
});

async function start(
  options: {
    bindings?: ResolvedBinding[];
    cp?: (cp: FakeControlPlane) => void;
    attempt?: NodeOptions["attempt"];
    preflight?: (binding: ResolvedBinding) => Awaited<ReturnType<Preflight>>;
    store?: ReturnType<typeof memoryStore>;
    offline?: string[];
  } & Partial<Pick<NodeOptions, "dispatchMode" | "reportIntervalMs">> = {},
): Promise<Started> {
  vi.useFakeTimers();
  const bindings = options.bindings ?? resolved();
  const cp = new FakeControlPlane(bindings);
  options.cp?.(cp);
  const world = devices(bindings);
  for (const id of options.offline ?? []) world.offline.add(id);
  const store = options.store ?? memoryStore();
  const logs: Record<string, unknown>[] = [];
  const attempts: AttemptRequest[] = [];
  const preflights: Started["preflights"] = [];
  const preflight: Preflight = async (binding, serial) => {
    preflights.push({ device: binding.device.id, platform: binding.platformCode, serial });
    return options.preflight?.(binding) ?? { ok: true };
  };
  const stop = new AbortController();
  const node = runNode({
    nodeId: NODE,
    bindings,
    inspector: world.inspector,
    revision: "test-revision",
    controlPlane: cp,
    store,
    stop: stop.signal,
    graceMs: 1_000,
    dispatchMode: options.dispatchMode ?? "wait",
    reportIntervalMs: options.reportIntervalMs,
    preflight,
    attempt: async (request) => {
      attempts.push(request);
      return options.attempt ? options.attempt(request) : failed("collection_timeout");
    },
    log: (line) => logs.push(line),
  });
  const started: Started = {
    cp,
    world,
    store,
    logs,
    attempts,
    preflights,
    events: (event) => logs.filter((line) => line.event === event),
    waits: () => cp.routes<TaskWaitRequest>("tasks/wait"),
    advance: (ms) => vi.advanceTimersByTimeAsync(ms).then(() => undefined),
    stop: async () => {
      stop.abort();
      await vi.advanceTimersByTimeAsync(2_000);
      await node;
    },
  };
  running = started;
  await started.advance(0);
  return started;
}

describe("wait mode: idle (prd C2)", () => {
  it("only sends heartbeats and one wait at a time for an hour: no scan, lock or lease", async () => {
    const node = await start({
      cp: (cp) => {
        cp.reportRuntime = { heartbeatIntervalSeconds: 180, webProbeIntervalSeconds: 120 };
        cp.heartbeatRuntime = cp.reportRuntime;
      },
    });
    expect(node.events("app_dispatch_mode")).toEqual([
      { event: "app_dispatch_mode", mode: "wait", reason: "negotiated" },
    ]);
    await node.advance(60 * MINUTE);
    expect(node.world.scans).toBe(1);
    expect(node.world.online).toEqual([]);
    expect(node.cp.routes("bindings/report")).toHaveLength(1);
    expect(node.cp.routes("leases")).toHaveLength(0);
    expect(locks.calls).toHaveLength(0);
    expect(node.preflights).toHaveLength(0);
    const heartbeats = node.cp.routes<TerminalHeartbeatRequest>("terminal/heartbeat");
    expect(heartbeats.length).toBeGreaterThanOrEqual(19);
    expect(heartbeats.length).toBeLessThanOrEqual(21);
    expect(heartbeats[0]).toEqual({
      nodeId: NODE,
      runId: expect.stringMatching(/^[A-Za-z0-9_-]{16,64}$/u),
      collectorBuildRevision: "test-revision",
      uptimeSeconds: 180,
      heartbeatIntervalSeconds: 180,
      // The same digest the control plane computes from the report (see the vector below).
      inventoryRevision: "4dd0e2be7ec922b3",
    });
    // Back to back, each held 25 s by the server, never two at once.
    expect(node.cp.peakWaits).toBe(1);
    expect(node.waits().length).toBeGreaterThanOrEqual(140);
    expect(node.waits().length).toBeLessThanOrEqual(145);
    expect(node.waits()[0]).toEqual({
      nodeId: NODE,
      runId: heartbeats[0]!.runId,
      capabilityVersion: "candidate-wait-v1",
      waitSeconds: 25,
      capacity: 2,
      unavailable: [],
    });
  });
  it("computes the inventory digest of the shared contract", () => {
    const rows = resolved().map((binding) => ({
      deviceId: binding.device.id,
      platformCode: binding.platformCode,
      accountLabel: binding.accountLabel,
      appPackage: binding.package,
      reviewedAppVersion: binding.reviewedAppVersion,
    }));
    // Vectors from an independent implementation of the agreed algorithm.
    expect(inventoryRevision(rows)).toBe("4dd0e2be7ec922b3");
    expect(inventoryRevision([...rows].reverse())).toBe("4dd0e2be7ec922b3");
    expect(
      inventoryRevision([
        {
          deviceId: "设备",
          platformCode: "doubao",
          accountLabel: "账号",
          appPackage: "com.larus.nova",
          reviewedAppVersion: null,
        },
        {
          deviceId: "AI",
          platformCode: "kimi",
          accountLabel: "a",
          appPackage: "p",
          reviewedAppVersion: "1",
        },
      ]),
    ).toBe("2284dd97b339d4c7");
  });
});

describe("wait mode: hints (prd C3)", () => {
  it("checks only the hinted device and leases nothing when its preflight fails, pausing the binding 1, 5, then 15 minutes", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    const node = await start({
      preflight: () => ({ ok: false, code: "app_contract_unverified" }),
    });
    const pausedIn = (body: unknown) =>
      (body as TaskWaitRequest).unavailable.some(
        (item) => item.deviceId === DEVICE_A && item.platformCode === "doubao",
      );
    for (const pause of [1, 5, 15]) {
      node.cp.offer(hint(target));
      await node.advance(0);
      const failedAt = Date.now();
      expect(node.events("app_preflight_failed").at(-1)).toEqual({
        event: "app_preflight_failed",
        device: DEVICE_A,
        platform: "doubao",
        code: "app_contract_unverified",
        retryInSeconds: pause * 60,
      });
      await node.advance(pause * MINUTE + 25_000);
      // The wait sent at the hint itself still had the whole device busy. Every later one names
      // the binding until the pause is over, and none after.
      const later = node.cp.calls.filter(
        (call) => call.route === "tasks/wait" && call.at > failedAt,
      );
      const during = later.filter((call) => call.at < failedAt + pause * MINUTE);
      const after = later.filter((call) => call.at >= failedAt + pause * MINUTE);
      expect(during.length).toBeGreaterThanOrEqual(2);
      expect(during.every((call) => pausedIn(call.body))).toBe(true);
      expect(after.length).toBeGreaterThanOrEqual(1);
      expect(after.some((call) => pausedIn(call.body))).toBe(false);
    }
    expect(node.world.online).toEqual([DEVICE_A, DEVICE_A, DEVICE_A]);
    expect(node.preflights).toEqual(
      Array(3).fill({ device: DEVICE_A, platform: "doubao", serial: `serial-${DEVICE_A}` }),
    );
    expect(node.cp.routes("leases")).toHaveLength(0);
    expect(locks.calls).toHaveLength(0);
    expect(node.world.scans).toBe(1);
  });
  it("leases the hinted binding after its checks and runs the task", async () => {
    const target = bindingOf(DEVICE_B, "kimi");
    const node = await start();
    node.cp.queue.push(taskFor(target));
    node.cp.offer(hint(target));
    await node.advance(0);
    expect(node.world.online).toEqual([DEVICE_B]);
    expect(node.preflights).toEqual([
      { device: DEVICE_B, platform: "kimi", serial: `serial-${DEVICE_B}` },
    ]);
    expect(node.cp.routes("leases")).toEqual([
      {
        nodeId: NODE,
        bindingId: bindingIdOf(target),
        leaseSeconds: 180,
        dispatchProtocol: "device-v1",
        deviceOnline: true,
      },
    ]);
    expect(locks.calls).toEqual([`serial-${DEVICE_B}`]);
    expect(node.attempts).toHaveLength(1);
    expect(node.attempts[0]!.binding.key).toBe(target.key);
    expect(node.cp.routes("failures")).toHaveLength(1);
    // The wait sent while the hint was worked on offered only the other device.
    expect(node.waits()[1]).toMatchObject({
      capacity: 1,
      unavailable: [{ deviceId: DEVICE_B, platformCode: null }],
    });
    expect(node.world.scans).toBe(1);
  });
  it("only checks the device for a recheck hint and reports it without a scan or a lease", async () => {
    const target = bindingOf(DEVICE_A, "kimi");
    const node = await start();
    node.cp.offer(hint(target, "recheck"));
    await node.advance(0);
    expect(node.world.online).toEqual([DEVICE_A]);
    expect(node.preflights).toEqual([]);
    expect(node.cp.routes("leases")).toHaveLength(0);
    expect(node.cp.routes("bindings/report")).toHaveLength(2);
    expect(node.world.scans).toBe(1);
  });
  it("reports a hinted device that is offline, pauses it, and leases nothing", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    const node = await start();
    node.world.offline.add(DEVICE_A);
    node.cp.offer(hint(target));
    await node.advance(0);
    expect(node.preflights).toEqual([]);
    expect(node.cp.routes("leases")).toHaveLength(0);
    type Report = { bindings: { deviceId: string; health: string }[] };
    const reports = node.cp.routes<Report>("bindings/report");
    expect(reports).toHaveLength(2);
    for (const item of reports[1]!.bindings)
      expect(item.health).toBe(item.deviceId === DEVICE_A ? "device_offline" : "ok");
    expect(node.waits().at(-1)).toMatchObject({
      capacity: 1,
      unavailable: [{ deviceId: DEVICE_A, platformCode: null }],
    });
    expect(node.world.scans).toBe(1);
  });
  it("rests and reports a hinted binding it no longer knows instead of asking again every second", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    const node = await start({ cp: (cp) => (cp.leaseReason = "binding_stopped") });
    node.cp.offer(hint(target));
    node.cp.repeat = [hint(target)];
    await node.advance(0);
    // The lease says the binding is stopped: the node forgets it until the next report.
    expect(node.cp.routes("leases")).toHaveLength(1);
    // The wait sent meanwhile had the device busy; the one after it gets the hint again.
    await node.advance(30_000);
    expect(node.events("app_candidate_ignored")).toEqual([
      { event: "app_candidate_ignored", binding: bindingIdOf(target), reason: "binding_unknown" },
    ]);
    // One report from the samples at hand, and the binding named unavailable meanwhile.
    expect(node.cp.routes("bindings/report")).toHaveLength(2);
    expect(node.world.scans).toBe(1);
    expect(node.waits().length).toBeLessThanOrEqual(4);
    expect(node.cp.peakWaits).toBe(1);
    expect(node.waits().at(-1)!.unavailable).toEqual([
      { deviceId: DEVICE_A, platformCode: "doubao" },
    ]);
    // Confirmed again by that report: the next hint after the rest is leased.
    node.cp.leaseReason = undefined;
    node.cp.queue.push(taskFor(target));
    await node.advance(60_000);
    expect(node.cp.routes("leases")).toHaveLength(2);
    expect(node.attempts).toHaveLength(1);
  });
  it("rests a hint for a device it has no binding for instead of asking again every second", async () => {
    const stranger = { ...hint(bindingOf(DEVICE_A, "doubao")), deviceId: "NOT_MINE" };
    const node = await start();
    node.cp.offer(stranger);
    node.cp.repeat = [stranger];
    await node.advance(20_000);
    expect(node.events("app_candidate_ignored")).toEqual([
      { event: "app_candidate_ignored", binding: stranger.bindingId, reason: "binding_unknown" },
    ]);
    expect(node.waits().at(-1)!.unavailable).toContainEqual({
      deviceId: "NOT_MINE",
      platformCode: "doubao",
    });
    expect(node.world.online).toEqual([]);
    expect(node.cp.routes("leases")).toHaveLength(0);
  });
  it("drops hints of an unknown kind, an unknown binding or an expired lifetime", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    const node = await start();
    node.cp.offer(
      hint(target, "future"),
      hint(target, "lease", { bindingId: "99999999-9999-4999-8999-999999999999" }),
      hint(target, "lease", { expiresInSeconds: 0 }),
    );
    await node.advance(0);
    expect(node.events("app_candidate_ignored").map((line) => line.reason)).toEqual([
      "unknown_kind",
      "binding_unknown",
      "expired",
    ]);
    expect(node.world.online).toEqual([]);
    expect(node.cp.routes("leases")).toHaveLength(0);
  });
});

describe("wait mode: errors (prd C4)", () => {
  it("backs off from 1 to 60 seconds while the control plane is unreachable, without leasing", async () => {
    const node = await start({
      cp: (cp) => {
        cp.waitError = () => new AppControlPlaneError("unavailable");
      },
    });
    await node.advance(10 * MINUTE);
    const times = node.cp.times("tasks/wait");
    const gaps = times.slice(1).map((time, index) => (time - times[index]!) / 1000);
    expect(gaps.slice(0, 8)).toEqual([1, 2, 4, 8, 16, 32, 60, 60]);
    expect(Math.max(...gaps)).toBe(60);
    expect(times.length).toBeLessThanOrEqual(16);
    expect(node.cp.routes("leases")).toHaveLength(0);
    expect(node.world.online).toEqual([]);
    // Back again: the next wait follows the last pause, the streak starts over.
    node.cp.waitError = undefined;
    await node.advance(60_000);
    expect(node.cp.peakWaits).toBe(1);
  });
  it("waits as long as Retry-After asks after a 429", async () => {
    let refuse = true;
    const node = await start({
      cp: (cp) => {
        cp.waitError = () => {
          if (!refuse) return undefined;
          refuse = false;
          return new AppControlPlaneError("rejected", 429, "RATE_LIMITED", 120_000);
        };
      },
    });
    const first = node.cp.times("tasks/wait")[0]!;
    await node.advance(119_999);
    expect(node.cp.routes("tasks/wait")).toHaveLength(1);
    await node.advance(1);
    expect(node.cp.times("tasks/wait")[1]! - first).toBe(120_000);
    expect(node.cp.routes("leases")).toHaveLength(0);
  });
});

describe("wait mode: capabilities (prd C5)", () => {
  it.each([
    [
      "the control plane does not offer it",
      { cp: (cp: FakeControlPlane) => (cp.capabilities = undefined) },
    ],
    [
      "only one of the two words is offered",
      { cp: (cp: FakeControlPlane) => (cp.capabilities = ["candidate-wait-v1"]) },
    ],
    ["it is switched off locally", { dispatchMode: "legacy" as const }],
  ])("keeps the legacy mode when %s", async (_case, options) => {
    const node = await start(options);
    await node.advance(30_000);
    expect(node.waits()).toHaveLength(0);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(0);
    // Every binding asks for a lease in turn, and the devices are scanned every 15 s.
    expect(node.cp.routes("leases").length).toBeGreaterThanOrEqual(4);
    expect(node.world.scans).toBeGreaterThanOrEqual(3);
    expect(node.events("app_dispatch_mode")).toEqual(
      "dispatchMode" in options
        ? []
        : [{ event: "app_dispatch_mode", mode: "legacy", reason: "capability_missing" }],
    );
  });
  it("stops taking work but keeps delivering when the heartbeat route disappears", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    let pendingFailure = true;
    const node = await start({
      reportIntervalMs: 60_000,
      cp: (cp) => {
        cp.failureError = () =>
          pendingFailure ? new AppControlPlaneError("unavailable") : undefined;
      },
    });
    // A task whose failure report is lost: it stays in the outbox.
    node.cp.queue.push(taskFor(target));
    node.cp.offer(hint(target));
    await node.advance(0);
    expect(node.cp.routes("failures")).toHaveLength(1);
    node.cp.heartbeatError = () => new AppControlPlaneError("rejected", 404, null);
    pendingFailure = false;
    await node.advance(60_000);
    expect(node.events("app_dispatch_mode_downgrade_required")).toEqual([
      expect.objectContaining({ reason: "heartbeat_not_found" }),
    ]);
    const waits = node.waits().length;
    node.cp.offer(hint(target));
    await node.advance(5 * MINUTE);
    // No new wait, no lease, no scan; the node keeps reporting and delivers the outbox.
    expect(node.waits()).toHaveLength(waits);
    expect(node.cp.routes("leases")).toHaveLength(1);
    expect(node.world.scans).toBe(1);
    expect(node.cp.routes("failures").length).toBeGreaterThanOrEqual(2);
    expect([...node.store.states.values()][0]!.failure?.pending).toBe(false);
    expect(node.cp.routes("bindings/report").length).toBeGreaterThanOrEqual(5);
  });
  it("stops taking work when a later report no longer offers wait mode", async () => {
    const node = await start({ cp: (cp) => (cp.resyncOnce = false) });
    node.cp.capabilities = undefined;
    node.cp.resyncOnce = true;
    await node.advance(60_000);
    expect(node.events("app_dispatch_mode_downgrade_required")).toEqual([
      expect.objectContaining({ reason: "capability_withdrawn" }),
    ]);
    const waits = node.waits().length;
    await node.advance(5 * MINUTE);
    expect(node.waits()).toHaveLength(waits);
    expect(node.cp.routes("leases")).toHaveLength(0);
  });
  it("delivers an outbox from before the restart without a hint and holds its binding until then", async () => {
    const target = bindingOf(DEVICE_A, "kimi");
    const taskId = randomUUID();
    const store = memoryStore([
      {
        version: 1,
        nodeId: NODE,
        taskId,
        leaseVersion: 1,
        bindingId: bindingIdOf(target),
        bindingKey: target.key,
        deviceId: DEVICE_A,
        batchId: "node-2026-12-12",
        answerId: randomUUID(),
        state: "started",
        pendingSubmit: false,
        sendState: "not_sent",
        failure: {
          bindingId: bindingIdOf(target),
          failureCode: "login_required",
          phase: "pre_send",
          pending: true,
        },
        updatedAt: new Date().toISOString(),
      },
    ]);
    let lost = true;
    const node = await start({
      store,
      cp: (cp) => {
        cp.failureError = () => (lost ? new AppControlPlaneError("unavailable") : undefined);
      },
    });
    // Tried right after the first report; the binding stays out of every wait meanwhile.
    expect(node.cp.routes("failures")).toEqual([
      expect.objectContaining({ failureCode: "login_required", task: { taskId, leaseVersion: 1 } }),
    ]);
    expect(node.waits()[0]!.unavailable).toEqual([{ deviceId: DEVICE_A, platformCode: "kimi" }]);
    // Tried again after the next terminal heartbeat (60 s by default), not at the next hint.
    lost = false;
    await node.advance(60_000);
    expect(node.cp.routes("failures")).toHaveLength(2);
    expect([...node.store.states.values()][0]!.failure?.pending).toBe(false);
    await node.advance(25_000);
    expect(node.waits().at(-1)!.unavailable).toEqual([]);
  });
});

describe("wait mode: heartbeat (prd C6)", () => {
  it("applies a new heartbeat interval from the next cycle and reports once on resync without a scan", async () => {
    const node = await start();
    // The default 60 s until the control plane says otherwise.
    node.cp.heartbeatRuntime = { heartbeatIntervalSeconds: 180, webProbeIntervalSeconds: 120 };
    await node.advance(60_000);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(1);
    node.cp.heartbeatRuntime = { heartbeatIntervalSeconds: 60, webProbeIntervalSeconds: 120 };
    await node.advance(179_999);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(1);
    await node.advance(1);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(2);
    node.cp.resyncOnce = true;
    await node.advance(60_000);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(3);
    const times = node.cp.times("terminal/heartbeat");
    expect(times.slice(1).map((time, index) => time - times[index]!)).toEqual([180_000, 60_000]);
    expect(node.cp.routes("bindings/report")).toHaveLength(2);
    expect(node.world.scans).toBe(1);
    expect(
      node.events("collector_runtime_changed").map((line) => [line.seconds, line.source]),
    ).toEqual([
      [180, "terminal_heartbeat"],
      [60, "terminal_heartbeat"],
    ]);
  });
  it("keeps renewing the lease of a task in flight whatever the terminal heartbeat does", async () => {
    const target = bindingOf(DEVICE_A, "doubao");
    const release = Promise.withResolvers<void>();
    const node = await start({
      attempt: async () => {
        await release.promise;
        return failed("collection_timeout");
      },
      cp: (cp) =>
        (cp.heartbeatRuntime = { heartbeatIntervalSeconds: 300, webProbeIntervalSeconds: 120 }),
    });
    node.cp.queue.push(taskFor(target));
    node.cp.offer(hint(target));
    await node.advance(0);
    expect(node.attempts).toHaveLength(1);
    await node.advance(6 * MINUTE);
    // Every 60 s (a third of the 180 s lease), independent of the 300 s terminal heartbeat.
    expect(node.cp.routes("heartbeats")).toHaveLength(6);
    expect(node.cp.routes("terminal/heartbeat")).toHaveLength(2);
    // The busy device is left out of every wait meanwhile.
    expect(node.waits().at(-1)).toMatchObject({
      capacity: 1,
      unavailable: [{ deviceId: DEVICE_A, platformCode: null }],
    });
    release.resolve();
    await node.advance(0);
    expect(node.cp.routes("failures")).toHaveLength(1);
  });
});

describe("failure detail (prd C7)", () => {
  // An attempt that sent its question and ended with a classified failure and its cause word.
  const citationFailure =
    (failureCode: AttemptOutcome["failureCode"], failureCause?: string) =>
    async (request: AttemptRequest): Promise<AttemptOutcome> => {
      await request.onSendIntent?.();
      await request.onConfirmedSend?.("2026-12-12T08:00:00.000Z");
      return {
        answerId: null,
        status: "failed",
        failureCode,
        phase: "post_send",
        ...(failureCause ? { failureCause } : {}),
      };
    };
  const target = bindingOf(DEVICE_A, "doubao");
  async function failureOf(capabilities: string[] | undefined, attempt: NodeOptions["attempt"]) {
    const node = await start({
      cp: (cp) => (cp.capabilities = capabilities),
      attempt,
    });
    const task = taskFor(target);
    node.cp.queue.push(task);
    if (capabilities?.includes("candidate-wait-v1")) node.cp.offer(hint(target));
    await node.advance(1_000);
    return { node, task, failure: node.cp.routes("failures")[0] };
  }
  it("sends the unfolded code and its detail once failure-detail-v1 is negotiated", async () => {
    const { task, failure } = await failureOf(
      ALL_CAPABILITIES,
      citationFailure("citation_incomplete", "citation_url_missing"),
    );
    expect(failure).toEqual({
      nodeId: NODE,
      bindingId: task.bindingId,
      failureCode: "citation_incomplete",
      phase: "post_send",
      sendState: "sent",
      sentAt: "2026-12-12T08:00:00.000Z",
      task: { taskId: task.id, leaseVersion: 1 },
      failureDetail: "citation_url_missing",
    });
  });
  it("sends exactly the old body without failure-detail-v1", async () => {
    const { task, failure } = await failureOf(
      undefined,
      citationFailure("citation_incomplete", "citation_url_missing"),
    );
    expect(failure).toEqual({
      nodeId: NODE,
      bindingId: task.bindingId,
      failureCode: "collection_timeout",
      phase: "post_send",
      sendState: "sent",
      sentAt: "2026-12-12T08:00:00.000Z",
      task: { taskId: task.id, leaseVersion: 1 },
    });
  });
  it("sends a cause word outside the list as other, and no detail without a cause", async () => {
    const other = await failureOf(
      ["failure-detail-v1"],
      citationFailure("app_contract_changed", "source_panel_not_closed"),
    );
    expect(other.failure).toMatchObject({
      failureCode: "contract_changed",
      failureDetail: "other",
    });
    await running!.stop();
    running = undefined;
    const none = await failureOf(["failure-detail-v1"], citationFailure("recording_failed"));
    expect(none.failure).toMatchObject({ failureCode: "recording_failed" });
    expect(none.failure).not.toHaveProperty("failureDetail");
  });
  it("folds a kept failure again when the capability is gone at delivery", async () => {
    let lost = true;
    const node = await start({
      dispatchMode: "legacy",
      reportIntervalMs: 60_000,
      attempt: citationFailure("citation_incomplete", "citation_list_partial"),
      cp: (cp) => {
        cp.capabilities = ["failure-detail-v1"];
        cp.failureError = () => (lost ? new AppControlPlaneError("unavailable") : undefined);
      },
    });
    node.cp.queue.push(taskFor(target));
    await node.advance(1_000);
    const [first] = node.cp.routes("failures");
    expect(first).toMatchObject({
      failureCode: "citation_incomplete",
      failureDetail: "citation_list_partial",
    });
    expect([...node.store.states.values()][0]!.failure).toMatchObject({
      failureCode: "citation_incomplete",
      detail: "citation_list_partial",
      pending: true,
    });
    node.cp.capabilities = undefined;
    lost = false;
    await node.advance(60_000);
    const last = node.cp.routes("failures").at(-1);
    expect(last).toMatchObject({ failureCode: "collection_timeout" });
    expect(last).not.toHaveProperty("failureDetail");
  });
  it("maps codes and cause words", () => {
    expect(controlPlaneFailureCode("citation_incomplete")).toBe("collection_timeout");
    expect(controlPlaneFailureCode("recording_failed", { detail: true })).toBe("recording_failed");
    expect(controlPlaneFailureCode("collection_timeout", { detail: true })).toBe(
      "collection_timeout",
    );
    expect(failureDetailFor("required_view_missing")).toBe("required_view_missing");
    expect(failureDetailFor("driver_timeout")).toBe("other");
    expect(failureDetailFor(null)).toBeUndefined();
    expect(failureDetailFor(undefined)).toBeUndefined();
  });
});
