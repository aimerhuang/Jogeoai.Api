import {
  appBindingReportRequestSchema,
  appPlatformCodeSchema,
  appResultSubmissionSchema,
} from "@aivc/contracts";
import { randomUUID } from "node:crypto";
import { rm } from "node:fs/promises";
import type { AppDeviceDetailState, AppLeasedTask, AppResultSubmission } from "@aivc/contracts";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { AttemptOutcome, AttemptRequest } from "./adapter.ts";
import { parseBindings, resolveBindings, type ResolvedBinding } from "./bindings.ts";
import { AppControlPlaneError, type AppControlPlane } from "./control-plane.ts";
import { EvidenceStore, type TaskState } from "./evidence.ts";
import { AppChannelError } from "./failure.ts";
import { controlPlaneFailureCode, resultSubmission, runNode, type NodeOptions } from "./node.ts";
import {
  DEVICE_A,
  DEVICE_B,
  bindingsFixture,
  evidenceDirectory,
  recordFixture,
} from "./test-fixtures.ts";
import { timestampPair } from "./time.ts";

const created: string[] = [];
afterEach(async () => {
  for (const directory of created.splice(0)) await rm(directory, { recursive: true, force: true });
});

const NODE = "mac-local";
const bindingIdOf = (binding: ResolvedBinding) =>
  `00000000-0000-4000-8000-0000000000${binding.device.id === DEVICE_A ? "a" : "b"}${
    binding.platformCode === "doubao" ? "1" : "2"
  }`;

function resolved(): ResolvedBinding[] {
  return resolveBindings(parseBindings(bindingsFixture()));
}
function taskFor(binding: ResolvedBinding, overrides: Partial<AppLeasedTask> = {}): AppLeasedTask {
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
    deadlineAt: "2026-11-23T15:59:59.000Z",
    leaseVersion: 1,
    leaseExpiresAt: new Date(Date.now() + 180_000).toISOString(),
    bindingId: bindingIdOf(binding),
    ...overrides,
  };
}

// A control plane that hands out the queued tasks once each and records every call.
class FakeControlPlane implements AppControlPlane {
  readonly calls: { route: string; body: unknown }[] = [];
  readonly queue: AppLeasedTask[] = [];
  stopReasons = new Map<string, string>();
  results: (AppResultSubmission & { response?: "stale" | "unavailable" })[] = [];
  submitFailure?: AppControlPlaneError;
  constructor(private readonly bindings: ResolvedBinding[]) {}
  reportBindings: AppControlPlane["reportBindings"] = async (body) => {
    this.calls.push({ route: "bindings/report", body });
    return {
      dispatchProtocol: "device-v1",
      bindings: body.bindings.map((item) => {
        const binding = this.bindings.find(
          (candidate) =>
            candidate.device.id === item.deviceId && candidate.platformCode === item.platformCode,
        )!;
        const stopped =
          this.stopReasons.get(binding.key) ?? (item.health === "ok" ? null : item.health);
        return {
          deviceId: item.deviceId,
          platformCode: item.platformCode,
          bindingId: bindingIdOf(binding),
          status: stopped ? ("stopped" as const) : ("active" as const),
          stopReason: (stopped as never) ?? null,
          cooldownUntil: null,
          minIntervalSeconds: 100,
          dailyQuota: null,
        };
      }),
      rejected: [],
    };
  };
  lease: AppControlPlane["lease"] = async (body) => {
    this.calls.push({ route: "leases", body });
    const index = this.queue.findIndex((task) => task.bindingId === body.bindingId);
    if (index < 0) return { task: null, reason: "no_task", retryAfterSeconds: 1 };
    const task = this.queue.splice(index, 1)[0]!;
    return {
      task,
      deadlineMs: performance.now() + Date.parse(task.leaseExpiresAt) - Date.now(),
      reason: null,
      retryAfterSeconds: null,
    };
  };
  heartbeat: AppControlPlane["heartbeat"] = async (body) => {
    this.calls.push({ route: "heartbeats", body });
    return {
      leaseExpiresAt: new Date(Date.now() + 180_000).toISOString(),
      deadlineMs: performance.now() + 180_000,
    };
  };
  reportSent: AppControlPlane["reportSent"] = async (body) => {
    this.calls.push({ route: "sent", body });
    return { disposition: "accepted" };
  };
  reportFailure: AppControlPlane["reportFailure"] = async (body) => {
    this.calls.push({ route: "failures", body });
    const stops = ["login_required", "emulator_rejected", "challenge_required"].includes(
      body.failureCode,
    );
    return {
      bindingStatus: stops ? "stopped" : "active",
      stopReason: stops ? (body.failureCode as never) : null,
      cooldownUntil: null,
      taskDisposition: body.task ? "requeued" : null,
      platformPaused: false,
      platformUnavailable: false,
    };
  };
  submitResult: AppControlPlane["submitResult"] = async (body) => {
    this.calls.push({ route: "results", body });
    if (this.submitFailure) throw this.submitFailure;
    this.results.push(body);
    return { disposition: "accepted", sampleId: randomUUID() };
  };
  routes<T = unknown>(route: string): T[] {
    return this.calls.filter((call) => call.route === route).map((call) => call.body as T);
  }
}

const onlineInspector = (bindings: ResolvedBinding[], offline: string[] = []) => ({
  async scanDevices(): Promise<Map<string, AppDeviceDetailState>> {
    return new Map(
      bindings.map((b) => [b.device.id, offline.includes(b.device.id) ? "not_running" : "ready"]),
    );
  },
  async onlineDevices(deviceId?: string) {
    return new Map(
      bindings
        .filter((b) => (!deviceId || b.device.id === deviceId) && !offline.includes(b.device.id))
        .map((b) => [b.device.id, "serial-" + b.device.id]),
    );
  },
});

// Task states in memory, for tests on fake timers: those cannot wait for the real store's files.
function memoryStore(): NodeOptions["store"] {
  const states = new Map<string, TaskState>();
  return {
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
    pendingTaskStates: async (includeScreenshots = false) =>
      [...states.values()].filter(
        (state) =>
          state.state === "started" ||
          state.pendingSubmit ||
          state.pendingSent ||
          (includeScreenshots && state.screenshotUpload?.status === "pending") ||
          state.failure?.pending,
      ),
    taskAttempts: async (taskId) => [...states.values()].filter((state) => state.taskId === taskId),
  };
}

// An attempt that writes the record the real adapter would write.
function recordingAttempt(
  store: EvidenceStore,
  result: (
    request: AttemptRequest,
  ) => Partial<ReturnType<typeof recordFixture>> | "precheck_failed",
  requests: AttemptRequest[] = [],
) {
  return async (request: AttemptRequest): Promise<AttemptOutcome> => {
    requests.push(request);
    const outcome = result(request);
    if (outcome === "precheck_failed")
      return { answerId: null, status: "failed", failureCode: "device_offline", phase: "pre_send" };
    const record = recordFixture({
      answerId: request.answerId!,
      batchId: request.batchId,
      sampleClass: "control_plane",
      task: request.task!,
      questionText: request.questionText,
      sentText: request.questionText,
      platformCode: request.binding.platformCode,
      deviceId: request.binding.device.id,
      accountLabel: request.binding.accountLabel,
      video: null,
      citations: [{ title: "合成来源", site: null, url: "https://source.example/1" }],
      ...outcome,
    });
    if (record.sentAt) {
      await request.onSendIntent?.();
      await request.onConfirmedSend?.(record.sentAt.utc);
    }
    await store.writeRecord(record);
    return {
      answerId: record.answerId,
      status: record.status,
      failureCode: record.failureCode,
      phase: record.phase,
    };
  };
}

async function node(
  overrides: Partial<NodeOptions> & Pick<NodeOptions, "controlPlane" | "store" | "attempt">,
  until: () => boolean,
) {
  const bindings = resolved();
  const stop = new AbortController();
  const running = runNode({
    nodeId: NODE,
    bindings,
    inspector: onlineInspector(bindings),
    revision: "test-revision",
    stop: stop.signal,
    idleMaxMs: 5,
    reportIntervalMs: 60_000,
    graceMs: 1_000,
    ...overrides,
  });
  const deadline = Date.now() + 3_000;
  while (!until() && Date.now() < deadline) await new Promise((resolve) => setTimeout(resolve, 5));
  stop.abort();
  return running;
}

describe("App collector node (serve)", () => {
  it("counts a same-question backfill as new once, not as the old failure or a new task on retry", async () => {
    const binding = resolved()[0]!;
    const cp = new FakeControlPlane([binding]);
    const prior = taskFor(binding, { leaseVersion: 8 }); // older API, first seen here on retry
    const backfill = taskFor(binding, {
      runId: randomUUID(),
      checkId: randomUUID(),
      backfill: true,
    });
    cp.queue.push(prior, backfill, backfill, { ...backfill, leaseVersion: 2 });
    const admitted: Record<string, unknown>[] = [];
    const result = await node(
      {
        bindings: [binding],
        store: memoryStore(),
        controlPlane: cp,
        log: (entry) => {
          if (entry.event === "app_task_admitted") admitted.push(entry);
        },
        attempt: async () => ({
          answerId: null,
          status: "failed",
          failureCode: "app_crashed",
          phase: "pre_send",
        }),
      },
      () => cp.routes("failures").length === 3,
    );
    expect(result).toMatchObject({ leases: 4, newTasks: 1, newBackfillTasks: 1, retryAttempts: 2 });
    expect(admitted).toMatchObject([
      { task: prior.id, kind: "retry", backfill: null },
      { task: backfill.id, runId: backfill.runId, kind: "new", backfill: true },
      { task: backfill.id, kind: "retry", backfill: true },
    ]);
    expect(cp.routes("failures")).toHaveLength(3);
  });

  it.each([-67000, 67000])(
    "uses a live monotonic lease even with a %i ms machine clock offset",
    async (offset) => {
      const binding = resolved()[0]!;
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane([binding]);
        const task = taskFor(binding, {
          leaseExpiresAt: new Date(Date.now() + 25000).toISOString(),
        });
        cp.queue.push(task);
        const sentAt = timestampPair(new Date(Date.now() + offset));
        await node(
          {
            bindings: [binding],
            store,
            controlPlane: cp,
            now: () => new Date(Date.now() + offset),
            attempt: recordingAttempt(store, () => ({ sentAt })),
          },
          () => cp.results.length > 0,
        );
        expect(cp.results[0]?.sentAt).toBe(sentAt.utc);
        expect(cp.routes("sent")[0]).toMatchObject({ sentAt: sentAt.utc });
      } finally {
        await store.close();
      }
    },
  );
  it.each(["APP_NODE_DISABLED", "APP_BINDING_FORBIDDEN", "binding_stopped"])(
    "admits the binding again after the next full report following %s",
    async (refusal) => {
      const binding = resolved()[0]!;
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane([binding]);
        cp.queue.push(taskFor(binding));
        const lease = cp.lease;
        let rejected = false;
        let reportsAtRetry = 0;
        cp.lease = async (...args) => {
          if (!rejected) {
            rejected = true;
            if (refusal === "binding_stopped")
              return { task: null, reason: "binding_stopped", retryAfterSeconds: 600 };
            throw new AppControlPlaneError("rejected", 403, refusal);
          }
          reportsAtRetry = cp.routes("bindings/report").length;
          return lease(...args);
        };
        await node(
          {
            bindings: [binding],
            store,
            controlPlane: cp,
            reportIntervalMs: 30,
            attempt: recordingAttempt(store, () => ({})),
          },
          () => cp.results.length > 0,
        );
        expect(cp.results).toHaveLength(1);
        expect(reportsAtRetry).toBeGreaterThanOrEqual(2);
      } finally {
        await store.close();
      }
    },
  );
  // 0 stands for a body the collector's own contract refuses before any request is sent.
  const settled: Record<number, string> = {
    409: "INVALID_SENT_AT",
    400: "INVALID_RESULT",
    404: "TASK_NOT_FOUND",
    413: "HTTP_413",
    0: "INVALID_REQUEST",
  };
  it.each([401, 403, 429, 409, 400, 404, 413, 0])(
    "persists captured answers until definitive receipt, HTTP %i",
    async (status) => {
      const binding = resolved()[0]!;
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane([binding]);
        const task = taskFor(binding);
        cp.queue.push(task);
        cp.submitFailure =
          status === 0
            ? new AppControlPlaneError("invalid_request")
            : new AppControlPlaneError(
                status === 409 ? "stale" : "rejected",
                status,
                status === 403
                  ? "APP_NODE_DISABLED"
                  : status === 413
                    ? null
                    : (settled[status] ?? "TEST"),
                10000,
              );
        const logs: Record<string, unknown>[] = [];
        const opts = {
          bindings: [binding],
          store,
          controlPlane: cp,
          credentialSource: "environment" as const,
          log: (line: Record<string, unknown>) => logs.push(line),
          attempt: recordingAttempt(store, () => ({})),
        };
        await node(opts, () => cp.routes("results").length > 0);
        const state = await store.readTaskState(task.id, 1);
        const definitive = status in settled;
        expect(state?.pendingSubmit).toBe(!definitive);
        expect(state?.deliveryConflicts?.result).toBe(settled[status]);
        expect(await store.readRecord(state!.batchId, state!.answerId)).toBeDefined();
        // A refusal of the body itself is abandoned once, with its reason; a conflict is not.
        expect(logs.filter((e) => e.event === "app_result_submit_abandoned")).toEqual(
          definitive && status !== 409
            ? [expect.objectContaining({ task: task.id, reason: settled[status] })]
            : [],
        );
        if (status === 401) {
          const hints = logs.filter((e) => e.event === "app_terminal_reauthorization_required");
          expect(hints).toHaveLength(1);
          expect(hints[0]).toMatchObject({ credentialSource: "environment" });
          expect(String(hints[0]!.message)).toContain("remove both variables");
        }
        if (status === 429 || status === 401) expect(cp.routes("results")).toHaveLength(1);
        if (!definitive) {
          cp.submitFailure = undefined;
          await node(opts, () => cp.results.length > 0);
          expect((await store.readTaskState(task.id, 1))?.state).toBe("submitted");
        }
      } finally {
        await store.close();
      }
    },
  );
  it("stops retrying a definitive sent-time conflict and keeps its confirmed timestamp", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      cp.queue.push(task);
      const report = cp.reportSent;
      cp.reportSent = async (...args) => {
        await report(...args);
        throw new AppControlPlaneError("stale", 409, "INVALID_SENT_AT");
      };
      await node(
        {
          bindings: [binding],
          store,
          controlPlane: cp,
          attempt: recordingAttempt(store, () => ({})),
        },
        () => cp.results.length > 0,
      );
      expect(cp.routes("sent")).toHaveLength(1);
      expect(await store.readTaskState(task.id, 1)).toMatchObject({
        sendState: "sent",
        pendingSent: false,
        sentAt: cp.results[0]!.sentAt,
      });
    } finally {
      await store.close();
    }
  });
  it("does not lose a failure outbox when the server already granted another device the next lease", async () => {
    const bindings = resolved(),
      a = bindings[0]!;
    const b = bindings.find(
      (other) => other.device.id !== a.device.id && other.platformCode === a.platformCode,
    )!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings),
        task = taskFor(a);
      const report = cp.reportFailure;
      cp.reportFailure = async (...args) => {
        await report(...args);
        throw new AppControlPlaneError("unavailable");
      };
      cp.queue.push(task);
      await node(
        {
          bindings: [a],
          controlPlane: cp,
          store,
          attempt: recordingAttempt(store, () => "precheck_failed"),
        },
        () => cp.routes("failures").length > 0,
      );
      cp.queue.push({ ...task, bindingId: bindingIdOf(b), leaseVersion: 2 });
      const options = {
        bindings: [b],
        controlPlane: cp,
        store,
        attempt: recordingAttempt(store, () => ({})),
      };
      await node(options, () => cp.results.length > 0);
      expect((await store.readTaskState(task.id, 1))?.failure?.pending).toBe(true);
      expect(await store.readTaskState(task.id)).toMatchObject({
        leaseVersion: 2,
        state: "submitted",
      });
      const count = cp.routes("failures").length;
      cp.reportFailure = report;
      await node(options, () => cp.routes("failures").length > count);
      expect(cp.routes("failures").at(-1)).toMatchObject({
        bindingId: task.bindingId,
        sendState: "not_sent",
        task: { taskId: task.id, leaseVersion: 1 },
      });
      expect(await store.pendingTaskStates()).toHaveLength(0);
      expect(cp.results).toHaveLength(1);
    } finally {
      await store.close();
    }
  });
  it("applies a server device cooldown across that VM's Apps, not the other VM", async () => {
    const bindings = resolved();
    const a = bindings[0]!;
    const b = bindings.find(
      (binding) => binding.device.id !== a.device.id && binding.platformCode === a.platformCode,
    )!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      cp.queue.push(taskFor(b));
      const original = cp.lease;
      const cooling = new Set(
        bindings.filter((binding) => binding.device.id === a.device.id).map(bindingIdOf),
      );
      const denied: string[] = [];
      cp.lease = async (body, signal) => {
        if (cooling.has(body.bindingId)) {
          denied.push(body.bindingId);
          return { task: null, reason: "device_cooldown", retryAfterSeconds: 100 };
        }
        return original(body, signal);
      };
      await node(
        { bindings, store, controlPlane: cp, attempt: recordingAttempt(store, () => ({})) },
        () => cp.results.length > 0 && denied.length > 0,
      );
      expect(denied).toHaveLength(1);
      expect(cp.results[0]?.device.deviceId).toBe(b.device.id);
    } finally {
      await store.close();
    }
  });
  it("does not lease or deliver task outboxes to an incompatible backend", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      let reports = 0;
      cp.reportBindings = async () => {
        reports++;
        throw new AppControlPlaneError("unavailable", 200);
      };
      const task = taskFor(binding);
      await store.writeTaskState({
        version: 1,
        taskId: task.id,
        leaseVersion: 1,
        bindingId: task.bindingId,
        bindingKey: binding.key,
        deviceId: binding.device.id,
        nodeId: NODE,
        batchId: "node-2026-11-17",
        answerId: randomUUID(),
        state: "started",
        sendState: "sent",
        pendingSubmit: false,
        pendingSent: true,
        sentAt: new Date().toISOString(),
        updatedAt: new Date().toISOString(),
      });
      await node(
        {
          bindings: [binding],
          store,
          controlPlane: cp,
          attempt: recordingAttempt(store, () => ({})),
        },
        () => reports > 0,
      );
      expect(cp.routes("leases")).toHaveLength(0);
      expect(cp.routes("sent")).toHaveLength(0);
      expect(cp.routes("failures")).toHaveLength(0);
      expect((await store.readTaskState(task.id))?.pendingSent).toBe(true);
    } finally {
      await store.close();
    }
  });
  it.each(["sent", "not_sent", "unknown", "login", "safety"] as const)(
    "asks again on another device under a new lease unless a safety stop closed the task: %s",
    async (kind) => {
      const bindings = resolved();
      const first = bindings[0]!;
      const second = bindings.find(
        (b) => b.device.id !== first.device.id && b.platformCode === first.platformCode,
      )!;
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane(bindings);
        const task = taskFor(first);
        const timestamp = new Date().toISOString();
        const attempts: AttemptRequest[] = [];
        const fail = async (request: AttemptRequest): Promise<AttemptOutcome> => {
          attempts.push(request);
          if (kind === "sent" || kind === "unknown") await request.onSendIntent!();
          if (kind === "sent") await request.onConfirmedSend!(timestamp);
          return {
            answerId: null,
            status: "failed",
            failureCode:
              kind === "safety"
                ? "challenge_required"
                : kind === "login"
                  ? "login_required"
                  : "collection_timeout",
            phase: kind === "sent" || kind === "unknown" ? "post_send" : "pre_send",
          };
        };
        cp.queue.push(task);
        const options = { controlPlane: cp, store };
        await node(
          { ...options, bindings: [first], attempt: fail },
          () => cp.routes("failures").length === 1,
        );
        expect(cp.routes("failures")[0]).toMatchObject({
          sendState: kind === "safety" || kind === "login" ? "not_sent" : kind,
          task: { taskId: task.id, leaseVersion: 1 },
          ...(kind === "sent" ? { sentAt: timestamp } : {}),
        });
        expect(cp.routes("sent")).toHaveLength(kind === "sent" ? 1 : 0);
        // A repeated grant of the very same tuple must not repeat the physical attempt.
        cp.queue.push(task);
        await node({ ...options, bindings: [first], attempt: fail }, () => cp.queue.length === 0);
        expect(attempts).toHaveLength(1);
        cp.queue.push({ ...task, bindingId: bindingIdOf(second), leaseVersion: 2 });
        await node(
          {
            ...options,
            bindings: [second],
            attempt: recordingAttempt(store, () => ({}), attempts),
          },
          () => cp.results.length > 0 || cp.routes("failures").length > 1,
        );
        expect(await store.readTaskState(task.id, 1)).toMatchObject({
          bindingKey: first.key,
          state: "reported",
        });
        if (kind !== "safety") {
          expect(attempts).toHaveLength(2);
          expect(cp.results[0]).toMatchObject({
            taskId: task.id,
            leaseVersion: 2,
            device: { deviceId: second.device.id },
          });
        } else {
          expect(attempts).toHaveLength(1);
          expect(cp.results).toHaveLength(0);
        }
      } finally {
        await store.close();
      }
    },
  );
  it.each([-67000, 67000])(
    "does not tap when the lease expires while the App opens with a %i ms wall offset",
    async (offset) => {
      const [binding] = resolved();
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane([binding!]);
        const start = Date.now();
        const startTicks = performance.now();
        let clock = start;
        cp.queue.push(taskFor(binding!, { leaseExpiresAt: new Date(start + 2000).toISOString() }));
        let taps = 0;
        const attempt = async (r: AttemptRequest): Promise<AttemptOutcome> => {
          clock += 2001;
          try {
            await r.onSendIntent!();
            taps++;
          } catch (error) {
            expect(error).toBeInstanceOf(AppChannelError);
          }
          return {
            answerId: null,
            status: "failed",
            failureCode: "collection_timeout",
            phase: "pre_send",
          };
        };
        await node(
          {
            bindings: [binding!],
            store,
            controlPlane: cp,
            now: () => new Date(clock + offset),
            monotonicNow: () => startTicks + clock - start,
            attempt,
          },
          () => cp.routes("failures").length > 0,
        );
        expect(taps).toBe(0);
        expect(cp.routes("failures")[0]).toMatchObject({ sendState: "not_sent" });
      } finally {
        await store.close();
      }
    },
  );
  it("retains the confirmed send through a lost receipt and replays it without tapping", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const sent = cp.reportSent;
      let down = true;
      cp.reportSent = async (body, signal) => {
        const ack = await sent(body, signal);
        if (down) throw new AppControlPlaneError("unavailable");
        return ack;
      };
      const attempted: AttemptRequest[] = [];
      const options = {
        bindings: [binding],
        controlPlane: cp,
        store,
        attempt: recordingAttempt(store, () => ({}), attempted),
      };
      const t = taskFor(binding);
      cp.queue.push(t, taskFor(binding));
      await node(options, () => cp.results.length === 1);
      expect(await store.readTaskState(t.id, 1)).toMatchObject({
        pendingSent: true,
        state: "submitted",
      });
      expect(cp.queue).toHaveLength(1);
      down = false;
      await node(options, () => cp.results.length === 2);
      expect(attempted.map((r) => r.task?.taskId).filter((id) => id === t.id)).toHaveLength(1);
      const facts = cp.routes<{ taskId: string }>("sent").filter((f) => f.taskId === t.id);
      expect(facts.length).toBeGreaterThan(1);
      expect(facts.every((f) => JSON.stringify(f) === JSON.stringify(facts[0]))).toBe(true);
      expect(await store.readTaskState(t.id)).toMatchObject({ pendingSent: false });
    } finally {
      await store.close();
    }
  });
  it("reports transitions during a capture, coalesces in-flight reports and keeps reporting all offline", async () => {
    vi.useFakeTimers();
    const bindings = resolved();
    const cp = new FakeControlPlane(bindings);
    cp.queue.push(
      taskFor(bindings.find((binding) => binding.device.id === DEVICE_A)!),
      taskFor(bindings.find((binding) => binding.device.id === DEVICE_B)!),
    );
    const offline: string[] = [];
    const stop = new AbortController();
    const releaseCapture = Promise.withResolvers<void>();
    const releaseReport = Promise.withResolvers<void>();
    const report = cp.reportBindings;
    let inFlight = 0;
    let peakInFlight = 0;
    type Report = Parameters<AppControlPlane["reportBindings"]>[0];
    const reports = () => cp.routes<Report>("bindings/report");
    cp.reportBindings = async (...args) => {
      peakInFlight = Math.max(peakInFlight, ++inFlight);
      const result = await report(...args);
      if (reports().length === 2) await releaseReport.promise;
      inFlight--;
      return result;
    };
    const logs: Record<string, unknown>[] = [];
    let capturing = false;
    const running = runNode({
      nodeId: NODE,
      bindings,
      revision: "test-revision",
      controlPlane: cp,
      stop: stop.signal,
      inspector: onlineInspector(bindings, offline),
      store: {
        readRecord: async () => undefined,
        readTaskState: async () => undefined,
        writeTaskState: async () => {},
        pendingTaskStates: async () => [],
        readLedger: async () => [],
        taskAttempts: async () => [],
      },
      attempt: async () => {
        capturing = true;
        await releaseCapture.promise;
        capturing = false;
        return {
          answerId: null,
          status: "failed",
          failureCode: "device_offline",
          phase: "pre_send",
        };
      },
      log: (entry) => logs.push(entry),
    });
    try {
      await vi.advanceTimersByTimeAsync(0);
      expect(capturing).toBe(true);
      expect(reports()).toHaveLength(1);
      // An emulator goes offline with the second monitor sample that misses it.
      offline.push(DEVICE_A, DEVICE_B);
      await vi.advanceTimersByTimeAsync(15_000);
      expect(reports()).toHaveLength(1);
      await vi.advanceTimersByTimeAsync(15_000);
      expect(reports()).toHaveLength(2);
      expect(reports()[1]?.bindings.map((item) => item.health)).toEqual(
        Array(4).fill("device_offline"),
      );

      offline.splice(0);
      await vi.advanceTimersByTimeAsync(15_000);
      offline.push(DEVICE_A);
      await vi.advanceTimersByTimeAsync(30_000);
      expect(reports()).toHaveLength(2);
      releaseReport.resolve();
      await vi.advanceTimersByTimeAsync(0);
      expect(reports()).toHaveLength(3);
      for (const item of reports()[2]!.bindings)
        expect(item.health).toBe(item.deviceId === DEVICE_A ? "device_offline" : "ok");
      expect(peakInFlight).toBe(1);
      expect(logs.filter((entry) => entry.event === "app_device_online_changed")).toHaveLength(5);

      offline.push(DEVICE_B);
      await vi.advanceTimersByTimeAsync(30_000);
      expect(reports()).toHaveLength(4);
      await vi.advanceTimersByTimeAsync(59_999);
      expect(reports()).toHaveLength(4);
      await vi.advanceTimersByTimeAsync(1);
      expect(reports()).toHaveLength(5);
      expect(reports()[4]?.bindings).toEqual(reports()[1]?.bindings);
      expect(capturing).toBe(true);
    } finally {
      releaseReport.resolve();
      releaseCapture.resolve();
      stop.abort();
      await running;
      vi.useRealTimers();
    }
  });
  // The monitor under fake timers. The control plane has no task and asks every binding to come
  // back in an hour, so after the first instant only the monitor samples the devices.
  async function monitored(work: (world: MonitorWorld) => Promise<void>) {
    vi.useFakeTimers();
    const bindings = resolved();
    const cp = new FakeControlPlane(bindings);
    cp.lease = async (body) => {
      cp.calls.push({ route: "leases", body });
      return { task: null, reason: "no_task", retryAfterSeconds: 3_600 };
    };
    const logs: Record<string, unknown>[] = [];
    const world: MonitorWorld = {
      sample: "seen",
      events: (event) => logs.filter((entry) => entry.event === event),
      health: () =>
        cp
          .routes<Parameters<AppControlPlane["reportBindings"]>[0]>("bindings/report")
          .map((report) => report.bindings.map((item) => item.health)),
      poll: async () => {
        await vi.advanceTimersByTimeAsync(15_000);
      },
    };
    const stop = new AbortController();
    const running = runNode({
      nodeId: NODE,
      bindings,
      revision: "test-revision",
      controlPlane: cp,
      stop: stop.signal,
      // Far apart: every report in these tests follows a change.
      reportIntervalMs: 3_600_000,
      inspector: {
        ...onlineInspector(bindings),
        async scanDevices() {
          return new Map(
            bindings.map((b) => [
              b.device.id,
              world.sample === "seen"
                ? "ready"
                : world.sample === "missing"
                  ? "not_running"
                  : "adb_unavailable",
            ]),
          );
        },
      },
      store: memoryStore(),
      attempt: async () => {
        throw new Error("no task is ever leased");
      },
      log: (entry) => logs.push(entry),
    });
    try {
      await vi.advanceTimersByTimeAsync(0);
      // Every binding had its check before a lease and its empty lease while the devices were seen.
      expect(cp.routes("leases")).toHaveLength(bindings.length);
      expect(world.health()).toEqual([Array(bindings.length).fill("ok")]);
      await work(world);
      expect(cp.routes("leases")).toHaveLength(bindings.length);
    } finally {
      stop.abort();
      await running;
      vi.useRealTimers();
    }
  }
  interface MonitorWorld {
    // What the next `adb devices` samples answer.
    sample: "seen" | "missing" | "failed";
    events(event: string): Record<string, unknown>[];
    // `health` of every binding, per report.
    health(): string[][];
    poll(): Promise<void>;
  }
  it("keeps every emulator online through a single missing or failed monitor sample", async () => {
    await monitored(async (world) => {
      for (const sample of ["missing", "failed"] as const) {
        world.sample = sample;
        await world.poll();
        world.sample = "seen";
        await world.poll();
      }
      expect(world.events("app_device_online_changed")).toEqual([]);
      expect(world.health()).toHaveLength(1);
    });
  });
  it("takes an emulator offline after two consecutive missing monitor samples, once, and back online with the first sample that sees it", async () => {
    await monitored(async (world) => {
      const offline = [DEVICE_A, DEVICE_B].map((device) => ({
        event: "app_device_online_changed",
        device,
        online: false,
      }));
      world.sample = "missing";
      await world.poll();
      expect(world.events("app_device_online_changed")).toEqual([]);
      await world.poll();
      expect(world.events("app_device_online_changed")).toEqual(offline);
      expect(world.health()).toEqual([Array(4).fill("ok"), Array(4).fill("device_offline")]);
      // A third missing sample changes nothing more.
      await world.poll();
      expect(world.events("app_device_online_changed")).toEqual(offline);
      expect(world.health()).toHaveLength(2);
      world.sample = "seen";
      await world.poll();
      expect(world.events("app_device_online_changed")).toEqual([
        ...offline,
        ...offline.map((line) => ({ ...line, online: true })),
      ]);
      expect(world.health()).toEqual([
        Array(4).fill("ok"),
        Array(4).fill("device_offline"),
        Array(4).fill("ok"),
      ]);
    });
  });
  it("logs a failing online check once per streak and again after a sample that worked", async () => {
    await monitored(async (world) => {
      const failed = {
        event: "app_online_check_failed",
        device: undefined,
        code: "adb_unavailable",
      };
      world.sample = "failed";
      for (let polls = 0; polls < 3; polls++) await world.poll();
      expect(world.events("app_online_check_failed")).toEqual([failed]);
      // Two failed samples in a row count like two missing ones.
      expect(world.events("app_device_online_changed")).toHaveLength(2);
      world.sample = "seen";
      await world.poll();
      world.sample = "failed";
      await world.poll();
      expect(world.events("app_online_check_failed")).toEqual([failed, failed]);
      expect(world.events("app_device_online_changed")).toHaveLength(4);
    });
  });
  it.each(["recover", "lost receipt", "stale", "rate limit"] as const)(
    "renews through result delivery, preserving the same attempt: %s",
    async (scenario) => {
      vi.useFakeTimers();
      const binding = resolved()[0]!;
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      cp.queue.push(task);
      const store = memoryStore();
      const stop = new AbortController();
      const first = Promise.withResolvers<void>();
      const bodies: AppResultSubmission[] = [];
      const renew = cp.heartbeat;
      cp.heartbeat = async (...args) => {
        const receipt = await renew(...args);
        if (cp.routes("heartbeats").length === 1) throw new AppControlPlaneError("unavailable");
        return receipt;
      };
      cp.submitResult = async (body) => {
        bodies.push(body);
        if (bodies.length === 1) {
          await first.promise;
          if (scenario === "stale") throw new AppControlPlaneError("stale", 409, "STALE_LEASE");
          if (scenario === "rate limit")
            throw new AppControlPlaneError("rejected", 429, null, 7000);
          throw new AppControlPlaneError("unavailable");
        }
        return {
          disposition: scenario === "lost receipt" ? "duplicate" : "accepted",
          sampleId: randomUUID(),
        };
      };
      const attempt = vi.fn(async (request: AttemptRequest): Promise<AttemptOutcome> => {
        const record = recordFixture({
          answerId: request.answerId!,
          batchId: request.batchId,
          task: request.task!,
          sampleClass: "control_plane",
          citations: Array.from({ length: 30 }, (_, i) => ({
            title: null,
            site: null,
            url: `https://source.example/${i}`,
          })),
        });
        store.readRecord = async () => record;
        await request.onSendIntent?.();
        await request.onConfirmedSend?.(record.sentAt!.utc);
        return { answerId: record.answerId, status: "valid", failureCode: null, phase: null };
      });
      const running = runNode({
        nodeId: NODE,
        bindings: [binding],
        inspector: onlineInspector([binding]),
        revision: "test",
        controlPlane: cp,
        store,
        attempt,
        stop: stop.signal,
        leaseSeconds: 900,
      });
      try {
        await vi.advanceTimersByTimeAsync(60_000);
        expect(bodies).toHaveLength(1);
        expect((await store.readTaskState(task.id))?.pendingSubmit).toBe(true);
        expect(cp.routes("heartbeats")).toHaveLength(1);
        await vi.advanceTimersByTimeAsync(1000);
        expect(cp.routes("heartbeats")).toHaveLength(2);
        first.resolve();
        await vi.advanceTimersByTimeAsync(scenario === "rate limit" ? 6999 : 999);
        expect(bodies).toHaveLength(1);
        await vi.advanceTimersByTimeAsync(1);
        if (scenario !== "stale") {
          expect(bodies).toHaveLength(2);
          expect(bodies[1]).toEqual(bodies[0]);
          expect(bodies[1]!.citations).toHaveLength(30);
          expect((await store.readTaskState(task.id))?.state).toBe("submitted");
        } else expect(bodies).toHaveLength(1);
        await vi.advanceTimersByTimeAsync(65_000);
        expect(cp.routes("heartbeats")).toHaveLength(2);
        expect(attempt).toHaveBeenCalledOnce();
        expect(await store.pendingTaskStates()).toHaveLength(0);
      } finally {
        first.resolve();
        stop.abort();
        await vi.advanceTimersByTimeAsync(0);
        await running;
        vi.useRealTimers();
      }
    },
  );
  it("pauses new leases during a sustained outage but keeps renewing existing work", async () => {
    vi.useFakeTimers();
    const bindings = [resolved()[0]!, resolved()[3]!];
    const cp = new FakeControlPlane(bindings);
    cp.queue.push(taskFor(bindings[0]!));
    let down = false;
    const report = cp.reportBindings;
    cp.reportBindings = async (...args) => {
      if (down) throw new AppControlPlaneError("unavailable");
      return report(...args);
    };
    const finish = Promise.withResolvers<void>();
    const stop = new AbortController();
    const running = runNode({
      nodeId: NODE,
      bindings,
      inspector: onlineInspector(bindings),
      revision: "r",
      controlPlane: cp,
      store: memoryStore(),
      stop: stop.signal,
      reportIntervalMs: 20000,
      attempt: async () => {
        await finish.promise;
        return {
          answerId: null,
          status: "failed",
          phase: "pre_send",
          failureCode: "collection_timeout",
        };
      },
    });
    try {
      await vi.advanceTimersByTimeAsync(0);
      down = true;
      await vi.advanceTimersByTimeAsync(45000);
      const count = cp.routes("leases").length;
      await vi.advanceTimersByTimeAsync(30000);
      expect(cp.routes("leases")).toHaveLength(count);
      expect(cp.routes("heartbeats")).toHaveLength(1);
      down = false;
      await vi.advanceTimersByTimeAsync(10000);
      expect(cp.routes("leases").length).toBeGreaterThan(count);
    } finally {
      finish.resolve();
      stop.abort();
      await vi.advanceTimersByTimeAsync(0);
      await running;
      vi.useRealTimers();
    }
  });
  it.each(["heartbeat", "report"] as const)(
    "aborts the attempt in flight when the %s route learns that the node is disabled and reports its failure once the node is enabled again",
    async (route) => {
      vi.useFakeTimers();
      const binding = resolved()[0]!;
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      cp.queue.push(task);
      let disabled = false;
      const refuse = (refused: typeof route) => {
        if (disabled && refused === route)
          throw new AppControlPlaneError("rejected", 403, "APP_NODE_DISABLED");
      };
      const { heartbeat, reportBindings } = cp;
      cp.heartbeat = async (...args) => {
        const response = await heartbeat(...args);
        refuse("heartbeat");
        return response;
      };
      cp.reportBindings = async (...args) => {
        const response = await reportBindings(...args);
        refuse("report");
        return response;
      };
      const store = memoryStore();
      const requests: AttemptRequest[] = [];
      const stop = new AbortController();
      const running = runNode({
        nodeId: NODE,
        bindings: [binding],
        inspector: onlineInspector([binding]),
        revision: "test-revision",
        controlPlane: cp,
        store,
        stop: stop.signal,
        reportIntervalMs: 25_000,
        graceMs: 1_000,
        // In flight until it is aborted.
        attempt: (request) =>
          new Promise((resolve) => {
            requests.push(request);
            request.signal.addEventListener(
              "abort",
              () =>
                resolve({
                  answerId: null,
                  status: "failed",
                  failureCode: "collection_timeout",
                  phase: "pre_send",
                }),
              { once: true },
            );
          }),
      });
      try {
        await vi.advanceTimersByTimeAsync(0);
        expect(requests).toHaveLength(1);
        const leasedAt = requests[0]!.assignedAt.toISOString();
        disabled = true;
        // Reports at 25 s and 50 s; the first heartbeat is due a third into the 180 s lease.
        await vi.advanceTimersByTimeAsync(59_999);
        expect(requests[0]!.signal.aborted).toBe(false);
        await vi.advanceTimersByTimeAsync(1);
        expect(requests[0]!.signal.aborted).toBe(true);
        // The report route was the first, and the only one, to be refused.
        expect(cp.routes("heartbeats")).toHaveLength(route === "heartbeat" ? 1 : 0);
        // Kept while the node is disabled: the failure of this lease, not yet delivered.
        expect(cp.routes("failures")).toHaveLength(0);
        expect(await store.readTaskState(task.id, 1)).toMatchObject({
          state: "started",
          leasedAt,
          sendState: "not_sent",
          failure: { failureCode: "collection_timeout", phase: "pre_send", pending: true },
        });
        disabled = false;
        await vi.advanceTimersByTimeAsync(15_000);
        expect(cp.routes("failures")).toEqual([
          {
            nodeId: NODE,
            bindingId: task.bindingId,
            failureCode: "collection_timeout",
            phase: "pre_send",
            sendState: "not_sent",
            task: { taskId: task.id, leaseVersion: 1 },
          },
        ]);
        expect(await store.readTaskState(task.id, 1)).toMatchObject({
          state: "reported",
          failure: { pending: false },
        });
        expect(requests).toHaveLength(1);
        expect(cp.results).toHaveLength(0);
      } finally {
        stop.abort();
        // Ends an attempt that an unexpected failure above left in flight.
        await vi.advanceTimersByTimeAsync(1_000);
        await running;
        vi.useRealTimers();
      }
    },
  );
  it("starts with every emulator offline and resumes leasing when one boots", async () => {
    const binding = resolved()[0]!;
    const cp = new FakeControlPlane([binding]);
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const offline = [binding.device.id];
      const report = cp.reportBindings;
      cp.reportBindings = async (...args) => {
        const response = await report(...args);
        offline.length = 0;
        return response;
      };
      cp.queue.push(taskFor(binding));
      const logs: Record<string, unknown>[] = [];
      await node(
        {
          bindings: [binding],
          store,
          controlPlane: cp,
          inspector: onlineInspector([binding], offline),
          devicePollIntervalMs: 15,
          attempt: recordingAttempt(store, () => ({})),
          log: (entry) => logs.push(entry),
        },
        () => cp.results.length > 0,
      );
      type Report = Parameters<AppControlPlane["reportBindings"]>[0];
      expect(cp.routes<Report>("bindings/report").map((req) => req.bindings[0]?.health)).toEqual([
        "device_offline",
        "ok",
      ]);
      expect(logs.filter((entry) => entry.event === "app_device_online_changed")).toEqual([
        { event: "app_device_online_changed", device: binding.device.id, online: true },
      ]);
      expect(cp.results).toHaveLength(1);
    } finally {
      await store.close();
    }
  });
  it("reports each declared device even without an enabled binding, debounces detail changes and uses monotonic scan ages", async () => {
    vi.useFakeTimers();
    type Report = Parameters<AppControlPlane["reportBindings"]>[0];
    const cp = new FakeControlPlane([]);
    const reports = () => cp.routes<Report>("bindings/report");
    let state: AppDeviceDetailState = "ready";
    let ignored = true;
    const log: Record<string, unknown>[] = [];
    const originalReport = cp.reportBindings;
    cp.reportBindings = async (body, signal) => ({
      ...(await originalReport(body, signal)),
      ignoredDevices: ignored ? [{ deviceId: DEVICE_A, code: "DEVICE_NOT_REGISTERED" }] : [],
    });
    const launch = (stop: AbortController) =>
      runNode({
        nodeId: NODE,
        revision: "test",
        stop: stop.signal,
        bindings: [],
        controlPlane: cp,
        inspector: {
          scanDevices: async () => new Map([[DEVICE_A, state]]),
          onlineDevices: async () => new Map(),
        },
        store: memoryStore(),
        attempt: async () => {
          throw new Error("unexpected attempt");
        },
        log: (entry) => log.push(entry),
        reportIntervalMs: 20_000,
      });
    let stop = new AbortController();
    let running = launch(stop);
    try {
      await vi.advanceTimersByTimeAsync(0);
      const runId = reports()[0]?.terminal?.runId;
      expect(runId).toMatch(/^[A-Za-z0-9_-]{16,64}$/u);
      expect(reports()[0]?.bindings).toEqual([]);
      vi.setSystemTime(Date.now() + 67_000);
      state = "booting";
      await vi.advanceTimersByTimeAsync(20_000);
      expect(reports()[1]?.terminal).toEqual({
        runId,
        uptimeSeconds: 20,
        heartbeatIntervalSeconds: 20,
      });
      expect(reports()[1]?.devices).toEqual([
        { deviceId: DEVICE_A, state: "ready", observedAgeSeconds: 20 },
      ]);
      vi.setSystemTime(Date.now() - 67_000);
      state = "ambiguous";
      await vi.advanceTimersByTimeAsync(10_000);
      expect(reports()[2]?.devices).toEqual([
        { deviceId: DEVICE_A, state: "ambiguous", observedAgeSeconds: 0 },
      ]);
      expect(reports()[2]?.terminal).toEqual({
        runId,
        uptimeSeconds: 30,
        heartbeatIntervalSeconds: 20,
      });
      ignored = false;
      state = "booting";
      await vi.advanceTimersByTimeAsync(30_000);
      expect(reports().at(-1)?.devices?.[0]?.state).toBe("booting");
      ignored = true;
      state = "ready";
      await vi.advanceTimersByTimeAsync(15_000);
      expect(reports().at(-1)?.devices?.[0]?.state).toBe("ready");
      expect(log.filter((x) => x.event === "app_device_report_ignored")).toEqual(
        Array(2).fill({
          event: "app_device_report_ignored",
          device: DEVICE_A,
          code: "DEVICE_NOT_REGISTERED",
        }),
      );
      expect(log.filter((x) => x.event === "app_device_state_changed")).toEqual(
        ["ambiguous", "booting", "ready"].map((state) => ({
          event: "app_device_state_changed",
          device: DEVICE_A,
          state,
        })),
      );
      expect(cp.routes("leases")).toEqual([]);
      stop.abort();
      await running;
      stop = new AbortController();
      running = launch(stop);
      await vi.advanceTimersByTimeAsync(0);
      expect(reports().at(-1)?.terminal?.runId).not.toBe(runId);
      expect(reports().at(-1)?.terminal?.uptimeSeconds).toBe(0);
    } finally {
      stop.abort();
      await running;
      vi.useRealTimers();
    }
  });
  it("reports at the heartbeat interval the control plane hands out, from the next cycle on", async () => {
    vi.useFakeTimers();
    type Report = Parameters<AppControlPlane["reportBindings"]>[0];
    const cp = new FakeControlPlane([]);
    const reports = () => cp.routes<Report>("bindings/report");
    let runtime: unknown;
    const originalReport = cp.reportBindings;
    cp.reportBindings = async (body, signal) => ({
      ...(await originalReport(body, signal)),
      ...(runtime === undefined ? {} : { runtime }),
    });
    const log: Record<string, unknown>[] = [];
    const stop = new AbortController();
    const running = runNode({
      nodeId: NODE,
      revision: "test",
      stop: stop.signal,
      bindings: [],
      controlPlane: cp,
      inspector: {
        scanDevices: async () => new Map([[DEVICE_A, "ready" as const]]),
        onlineDevices: async () => new Map(),
      },
      store: memoryStore(),
      attempt: async () => {
        throw new Error("unexpected attempt");
      },
      log: (entry) => log.push(entry),
    });
    try {
      await vi.advanceTimersByTimeAsync(0);
      expect(reports()).toHaveLength(1);
      expect(reports()[0]?.terminal?.heartbeatIntervalSeconds).toBe(60);
      // An API without `runtime`: the default 60 seconds.
      await vi.advanceTimersByTimeAsync(59_999);
      expect(reports()).toHaveLength(1);
      runtime = { heartbeatIntervalSeconds: 30, webProbeIntervalSeconds: 120 };
      await vi.advanceTimersByTimeAsync(1);
      expect(reports()).toHaveLength(2);
      // The report that brought 30 seconds is followed 30 seconds later, without a restart.
      await vi.advanceTimersByTimeAsync(29_999);
      expect(reports()).toHaveLength(2);
      await vi.advanceTimersByTimeAsync(1);
      expect(reports()).toHaveLength(3);
      expect(reports()[2]?.terminal?.heartbeatIntervalSeconds).toBe(30);
      // Out of range: ignored and logged once, 30 seconds stay in force.
      runtime = { heartbeatIntervalSeconds: 5, webProbeIntervalSeconds: 120 };
      await vi.advanceTimersByTimeAsync(60_000);
      expect(reports()).toHaveLength(5);
      // Left out again: the last value stays.
      runtime = undefined;
      await vi.advanceTimersByTimeAsync(30_000);
      expect(reports()).toHaveLength(6);
      expect(reports()[5]?.terminal?.heartbeatIntervalSeconds).toBe(30);
      runtime = { heartbeatIntervalSeconds: 300, webProbeIntervalSeconds: 120 };
      await vi.advanceTimersByTimeAsync(30_000);
      await vi.advanceTimersByTimeAsync(299_999);
      expect(reports()).toHaveLength(7);
      await vi.advanceTimersByTimeAsync(1);
      expect(reports()).toHaveLength(8);
      expect(log.filter((x) => String(x.event).startsWith("collector_runtime_"))).toEqual([
        {
          event: "collector_runtime_changed",
          field: "heartbeatIntervalSeconds",
          seconds: 30,
          source: "bindings_report",
        },
        {
          event: "collector_runtime_ignored",
          field: "heartbeatIntervalSeconds",
          source: "bindings_report",
          value: 5,
        },
        {
          event: "collector_runtime_changed",
          field: "heartbeatIntervalSeconds",
          seconds: 300,
          source: "bindings_report",
        },
      ]);
    } finally {
      stop.abort();
      await running;
      vi.useRealTimers();
    }
  });
  it("requires a fresh target-only online check immediately before leasing", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const checked: (string | undefined)[] = [];
      cp.queue.push(taskFor(binding));
      await node(
        {
          bindings: [binding],
          controlPlane: cp,
          store,
          inspector: {
            async scanDevices() {
              checked.push(undefined);
              return new Map([[binding.device.id, "ready"]]);
            },
            async onlineDevices(id) {
              checked.push(id);
              return id ? new Map() : new Map([[binding.device.id, "serial"]]);
            },
          },
          attempt: recordingAttempt(store, () => ({})),
        },
        () => checked.includes(binding.device.id),
      );
      expect(checked).toEqual([undefined, binding.device.id]);
      expect(cp.routes("leases")).toHaveLength(0);
    } finally {
      await store.close();
    }
  });
  it("reports bindings, leases a task, asks exactly the leased question and submits the answer", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      const task = taskFor(bindings[0]!);
      cp.queue.push(task);
      const requests: AttemptRequest[] = [];
      const lines: Record<string, unknown>[] = [];
      const result = await node(
        {
          controlPlane: cp,
          store,
          attempt: recordingAttempt(store, () => ({}), requests),
          log: (line) => lines.push(line),
        },
        () => cp.results.length > 0,
      );
      expect(result.submitted).toBe(1);
      // Both acknowledgements are visible in the log, the send before the result.
      const sent = lines.findIndex((line) => line.event === "app_sent_reported");
      const accepted = lines.findIndex((line) => line.event === "app_result_submitted");
      expect(lines[sent]).toEqual({
        event: "app_sent_reported",
        task: task.id,
        leaseVersion: 1,
        disposition: "accepted",
      });
      expect(lines[accepted]).toMatchObject({ disposition: "accepted", task: task.id });
      expect(lines[accepted]!.sampleId).toMatch(/^[0-9a-f-]{36}$/u);
      expect(sent).toBeGreaterThanOrEqual(0);
      expect(accepted).toBeGreaterThan(sent);
      const report = cp.routes<{ bindings: { health: string }[] }>("bindings/report")[0]!;
      expect(report.bindings).toHaveLength(4);
      expect(report.bindings.every((item) => item.health === "ok")).toBe(true);
      expect(requests).toHaveLength(1);
      expect(requests[0]!.questionText).toBe("合成租户提问");
      expect(requests[0]!.binding.key).toBe(bindings[0]!.key);
      expect(requests[0]!.task).toEqual({ taskId: task.id, leaseVersion: 1 });
      const submitted = cp.results[0]!;
      expect(submitted).toMatchObject({
        nodeId: NODE,
        taskId: task.id,
        leaseVersion: 1,
        idempotencyKey: `${requests[0]!.answerId}.1`,
        answerText: "合成回答",
        citationsStatus: "read",
        citationsIssue: null,
        screenshotSha256: "0".repeat(64),
        device: { deviceId: DEVICE_A, androidVersion: "15", abi: "arm64-v8a" },
        app: { package: "com.larus.nova", version: "15.7.0" },
      });
      expect(await store.readTaskState(task.id)).toMatchObject({
        state: "submitted",
        pendingSubmit: false,
      });
    } finally {
      await store.close();
    }
  });

  it.each([{ answerMode: "deep" }, { answerMode: "fast" }, { answerMode: null }, {}] as const)(
    "hands the answer mode of a task to the attempt and submits the mode it confirmed: %o",
    async (overrides) => {
      const bindings = resolved();
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane(bindings);
        cp.queue.push(taskFor(bindings[0]!, overrides));
        const requests: AttemptRequest[] = [];
        await node(
          {
            controlPlane: cp,
            store,
            attempt: recordingAttempt(
              store,
              (request) =>
                request.answerMode
                  ? { answerMode: { requested: request.answerMode, confirmed: true } }
                  : {},
              requests,
            ),
          },
          () => cp.results.length > 0,
        );
        const mode = "answerMode" in overrides ? overrides.answerMode : null;
        expect(requests).toHaveLength(1);
        expect(cp.results).toHaveLength(1);
        expect(appResultSubmissionSchema.safeParse(cp.results[0]).success).toBe(true);
        if (mode) {
          expect(requests[0]!.answerMode).toBe(mode);
          expect(cp.results[0]!.confirmedAnswerMode).toBe(mode);
        } else {
          // Null or absent: the attempt and the result are what they were before modes existed.
          expect(requests[0]).not.toHaveProperty("answerMode");
          expect(cp.results[0]).not.toHaveProperty("confirmedAnswerMode");
        }
      } finally {
        await store.close();
      }
    },
  );

  it.each(["record", "no_record"] as const)(
    "reports an unconfirmed answer mode before the send and submits nothing: %s",
    async (evidence) => {
      const bindings = resolved();
      const store = await EvidenceStore.open(await evidenceDirectory(created));
      try {
        const cp = new FakeControlPlane(bindings);
        const task = taskFor(bindings[0]!, { answerMode: "deep" });
        cp.queue.push(task);
        const withRecord = recordingAttempt(store, () => ({
          status: "failed",
          failureCode: "answer_mode_unconfirmed",
          phase: "pre_send",
          sentAt: null,
          completedAt: null,
          answerText: null,
          citations: [],
          screenshot: null,
          answerMode: { requested: "deep", confirmed: false },
        }));
        await node(
          {
            controlPlane: cp,
            store,
            attempt:
              evidence === "record"
                ? withRecord
                : // The contract lost its modes: the adapter makes no attempt and keeps no record.
                  async () => ({
                    answerId: null,
                    status: "failed",
                    failureCode: "answer_mode_unconfirmed",
                    phase: "pre_send",
                  }),
          },
          () => cp.routes("failures").length > 0,
        );
        expect(cp.routes("failures")[0]).toEqual({
          nodeId: NODE,
          bindingId: task.bindingId,
          failureCode: "answer_mode_unconfirmed",
          phase: "pre_send",
          sendState: "not_sent",
          task: { taskId: task.id, leaseVersion: 1 },
        });
        expect(cp.routes("sent")).toHaveLength(0);
        expect(cp.results).toHaveLength(0);
        expect(await store.readTaskState(task.id)).toMatchObject({
          state: "reported",
          sendState: "not_sent",
        });
      } finally {
        await store.close();
      }
    },
  );

  it("reports the answer-mode control only for the bindings whose contract declares the modes", async () => {
    type Report = { bindings: { platformCode: string; answerModeControl?: boolean }[] };
    const bindings = resolved();
    const capable = new FakeControlPlane(bindings);
    await node(
      {
        controlPlane: capable,
        store: memoryStore(),
        attempt: async () => {
          throw new Error("no task is queued");
        },
        answerModeControl: async (binding) => binding.platformCode === "doubao",
      },
      () => capable.routes("bindings/report").length > 0,
    );
    const report = capable.routes<Report>("bindings/report")[0]!;
    expect(appBindingReportRequestSchema.safeParse(report).success).toBe(true);
    expect(report.bindings.map((item) => item.platformCode)).toEqual([
      "doubao",
      "kimi",
      "doubao",
      "kimi",
    ]);
    for (const item of report.bindings)
      if (item.platformCode === "doubao") expect(item.answerModeControl).toBe(true);
      else expect(item).not.toHaveProperty("answerModeControl");

    // A node that is given no such check reports the body it always did.
    const plain = new FakeControlPlane(bindings);
    await node(
      {
        controlPlane: plain,
        store: memoryStore(),
        attempt: async () => {
          throw new Error("no task is queued");
        },
      },
      () => plain.routes("bindings/report").length > 0,
    );
    for (const item of plain.routes<Report>("bindings/report")[0]!.bindings)
      expect(item).not.toHaveProperty("answerModeControl");
  });

  it("reports a classified failure with the task and its phase, mapped to the control plane's code", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      const task = taskFor(bindings[0]!);
      cp.queue.push(task);
      await node(
        {
          controlPlane: cp,
          store,
          attempt: recordingAttempt(store, () => ({
            status: "failed",
            failureCode: "app_contract_changed",
            phase: "pre_send",
            sentAt: null,
            completedAt: null,
            answerText: null,
            citations: [],
            screenshot: null,
          })),
        },
        () => cp.routes("failures").length > 0,
      );
      expect(cp.routes("failures")[0]).toEqual({
        nodeId: NODE,
        bindingId: task.bindingId,
        failureCode: "contract_changed",
        phase: "pre_send",
        sendState: "not_sent",
        task: { taskId: task.id, leaseVersion: 1 },
      });
      expect(cp.results).toHaveLength(0);
      expect(await store.readTaskState(task.id)).toMatchObject({ state: "reported" });
    } finally {
      await store.close();
    }
  });

  it("recovers a completed answer only under its original lease after restart", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const task = taskFor(bindings[0]!);
      // Before the restart: answer collected, submission never made.
      const answerId = randomUUID();
      const batchId = "node-2026-11-17";
      await store.writeRecord(
        recordFixture({
          answerId,
          batchId,
          sampleClass: "control_plane",
          task: { taskId: task.id, leaseVersion: 1 },
          video: null,
          citations: [{ title: "合成来源", site: null, url: "https://source.example/1" }],
        }),
      );
      await store.writeTaskState({
        version: 1,
        taskId: task.id,
        leaseVersion: 1,
        bindingKey: bindings[0]!.key,
        batchId,
        answerId,
        state: "started",
        pendingSubmit: false,
        updatedAt: new Date().toISOString(),
      });
      const cp = new FakeControlPlane(bindings);
      cp.queue.push({ ...task, leaseVersion: 2 }, { ...task, leaseVersion: 3 });
      const requests: AttemptRequest[] = [];
      await node(
        { controlPlane: cp, store, attempt: recordingAttempt(store, () => ({}), requests) },
        () => cp.routes("failures").length >= 2,
      );
      expect(requests).toHaveLength(0);
      expect(cp.results).toHaveLength(1);
      expect(cp.results[0]).toMatchObject({ leaseVersion: 1, idempotencyKey: `${answerId}.1` });
    } finally {
      await store.close();
    }
  });

  it.each(["record_ready", "interrupted"] as const)(
    "preserves observed timing milestones on %s recovery",
    async (stage) => {
      const binding = resolved()[0]!;
      const store = memoryStore();
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      const leasedAt = timestampPair(new Date("2026-11-15T03:59:00Z"));
      const finishedAt = timestampPair(new Date("2026-11-15T04:02:00Z"));
      const record = recordFixture({
        sampleClass: "control_plane",
        task: { taskId: task.id, leaseVersion: 1 },
        platformCode: binding.platformCode,
        deviceId: binding.device.id,
        accountLabel: binding.accountLabel,
        citations: [{ title: "合成来源", site: null, url: "https://example.org/source" }],
        citationsStatus: "read",
        leasedAt,
        finishedAt,
      });
      if (stage === "record_ready") store.readRecord = async () => record;
      await store.writeTaskState({
        version: 1,
        bindingKey: binding.key,
        bindingId: task.bindingId,
        taskId: task.id,
        leaseVersion: 1,
        batchId: record.batchId,
        answerId: record.answerId,
        state: "started",
        pendingSubmit: false,
        leasedAt: leasedAt.utc,
        sendState: "sent",
        sentAt: record.sentAt!.utc,
        updatedAt: record.sentAt!.utc,
      });
      const attempt = vi.fn<NonNullable<NodeOptions["attempt"]>>();
      await node(
        { bindings: [binding], store, controlPlane: cp, attempt },
        () => cp.routes(stage === "record_ready" ? "results" : "failures").length > 0,
      );
      const recovered = await store.readTaskState(task.id, 1);
      expect(recovered).toMatchObject({
        state: stage === "record_ready" ? "submitted" : "reported",
        leasedAt: leasedAt.utc,
        sentAt: record.sentAt!.utc,
      });
      expect(recovered!.finishedAt).toBe(stage === "record_ready" ? finishedAt.utc : undefined);
      expect(attempt).not.toHaveBeenCalled();
    },
  );

  it.each([
    ["doubao", "missing link"],
    ["doubao", "zero citations"],
    ["kimi", "missing link"],
    ["doubao", "unrequested pricing"],
  ] as const)(
    "recovers an older %s outbox with %s as a failure of its confirmed send",
    async (platformCode, defect) => {
      const binding = resolved().find((candidate) => candidate.platformCode === platformCode)!;
      const store = memoryStore();
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      const record = recordFixture({
        sampleClass: "control_plane",
        task: { taskId: task.id, leaseVersion: 1 },
        platformCode,
        deviceId: binding.device.id,
        accountLabel: binding.accountLabel,
        ...(defect === "unrequested pricing"
          ? {
              answerText: "豆包会员价格：连续包月 10元/月",
              citations: [],
              citationsStatus: "absent" as const,
            }
          : defect === "zero citations"
            ? { citations: [], citationsStatus: "absent" as const }
            : { citations: [{ title: "缺少地址", site: null, url: null }] }),
        video: null,
      });
      store.readRecord = async () => record;
      await store.writeTaskState({
        version: 1,
        bindingKey: binding.key,
        taskId: task.id,
        leaseVersion: 1,
        batchId: record.batchId,
        answerId: record.answerId,
        state: "collected",
        pendingSubmit: true,
        updatedAt: new Date().toISOString(),
      });
      const attempt = vi.fn<NonNullable<NodeOptions["attempt"]>>();
      await node(
        {
          bindings: [binding],
          controlPlane: cp,
          store,
          attempt,
        },
        () => cp.routes("failures").length > 0,
      );
      expect(cp.routes("results")).toHaveLength(0);
      expect(attempt).not.toHaveBeenCalled();
      expect(cp.routes("failures")).toMatchObject([
        {
          task: record.task,
          phase: "post_send",
          sendState: "sent",
          sentAt: record.sentAt!.utc,
          failureCode: "collection_timeout",
        },
      ]);
      expect(await store.readTaskState(task.id)).toMatchObject({
        state: "reported",
        pendingSubmit: false,
        failure: { pending: false },
      });
    },
  );

  // Jogeoai.Api 2026-12-15: the control plane grants the same device the task again five minutes
  // after an attempt that may have sent, so the recovered attempt is reported and the new lease
  // is asked instead of being refused as app_crashed.
  it("asks again under a new lease after a restart when the question may have been sent without a record", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const task = taskFor(bindings[0]!);
      const answerId = randomUUID();
      await store.appendLedger({
        answerId,
        batchId: "node-2026-11-17",
        deviceId: DEVICE_A,
        platformCode: "doubao",
        sentAt: new Date(Date.now() - 10 * 60_000).toISOString(),
      });
      await store.writeTaskState({
        version: 1,
        taskId: task.id,
        leaseVersion: 1,
        bindingKey: bindings[0]!.key,
        batchId: "node-2026-11-17",
        answerId,
        state: "started",
        pendingSubmit: false,
        updatedAt: new Date().toISOString(),
      });
      const cp = new FakeControlPlane(bindings);
      cp.queue.push({ ...task, leaseVersion: 2 });
      const requests: AttemptRequest[] = [];
      await node(
        { controlPlane: cp, store, attempt: recordingAttempt(store, () => ({}), requests) },
        () => cp.results.length > 0,
      );
      expect(requests).toHaveLength(1);
      expect(cp.routes("failures")).toEqual([
        expect.objectContaining({
          failureCode: "app_crashed",
          phase: "post_send",
          sendState: "unknown",
          task: { taskId: task.id, leaseVersion: 1 },
        }),
      ]);
      expect(cp.results[0]).toMatchObject({ taskId: task.id, leaseVersion: 2 });
    } finally {
      await store.close();
    }
  });

  it("never relabels an answer even if later re-leased to the original account", async () => {
    const bindings = resolved();
    const first = bindings[0]!;
    const other = bindings.find(
      (b) => b.platformCode === first.platformCode && b.device.id !== first.device.id,
    )!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      const task = taskFor(first);
      const attempted: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        attempt: recordingAttempt(store, () => ({}), attempted),
      };
      cp.queue.push(task);
      await node({ ...options, bindings: [first] }, () => cp.results.length === 1);
      cp.queue.push({ ...task, bindingId: bindingIdOf(other), leaseVersion: 2 });
      await node({ ...options, bindings: [other] }, () => cp.routes("failures").length > 0);
      expect(cp.routes("failures")).toEqual([
        {
          nodeId: NODE,
          bindingId: bindingIdOf(other),
          failureCode: "app_crashed",
          phase: "pre_send",
          sendState: "not_sent",
          task: { taskId: task.id, leaseVersion: 2 },
        },
      ]);
      cp.queue.push({ ...task, leaseVersion: 3 });
      await node({ ...options, bindings: [first] }, () => cp.routes("failures").length >= 2);
      expect(cp.results.map((r) => r.idempotencyKey)).toEqual([`${attempted[0]!.answerId}.1`]);
      expect(attempted).toHaveLength(1);
    } finally {
      await store.close();
    }
  });

  it("asks again on another device when the earlier answer came back stale", async () => {
    const bindings = resolved();
    const first = bindings[0]!;
    const other = bindings.find(
      (b) => b.platformCode === first.platformCode && b.device.id !== first.device.id,
    )!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      const task = taskFor(first);
      const attempted: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        attempt: recordingAttempt(store, () => ({}), attempted),
      };
      const accept = cp.submitResult;
      // The lease ran out before the answer arrived: the control plane keeps it for audit only.
      cp.submitResult = async (body, signal) => {
        if (body.leaseVersion !== 1) return accept(body, signal);
        cp.calls.push({ route: "results", body });
        return { disposition: "stale", sampleId: null };
      };
      cp.queue.push(task);
      await node({ ...options, bindings: [first] }, () => cp.routes("results").length === 1);
      cp.queue.push({ ...task, bindingId: bindingIdOf(other), leaseVersion: 2 });
      await node({ ...options, bindings: [other] }, () => cp.results.length === 1);
      expect(attempted).toHaveLength(2);
      expect(cp.results[0]).toMatchObject({
        taskId: task.id,
        leaseVersion: 2,
        device: { deviceId: other.device.id },
      });
      expect(cp.routes("failures")).toHaveLength(0);
    } finally {
      await store.close();
    }
  });

  // Jogeoai.Api 12-02-app-not-sent-retry-and-coverage, widened on 2026-12-15: the control plane
  // may lease a task to the same device again (five minutes after its last attempt); the node
  // runs it instead of refusing it as app_crashed.
  it("takes a task back on the same device after a delivered failure that did not send", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      const attempted: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        bindings: [binding],
        attempt: recordingAttempt(
          store,
          () => (attempted.length === 1 ? "precheck_failed" : {}),
          attempted,
        ),
      };
      cp.queue.push(task);
      await node(options, () => cp.routes("failures").length === 1);
      expect(cp.routes("failures")[0]).toMatchObject({
        failureCode: "device_offline",
        phase: "pre_send",
        sendState: "not_sent",
        task: { taskId: task.id, leaseVersion: 1 },
      });
      cp.queue.push({ ...task, leaseVersion: 2 });
      await node(options, () => cp.results.length === 1);
      expect(attempted).toHaveLength(2);
      expect(cp.routes("failures")).toHaveLength(1);
      expect(cp.results[0]).toMatchObject({ taskId: task.id, leaseVersion: 2 });
    } finally {
      await store.close();
    }
  });

  it("asks again on the same device even when that not-sent failure report ended in a conflict", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const task = taskFor(binding);
      const report = cp.reportFailure.bind(cp);
      cp.reportFailure = async (body, signal) => {
        if (body.task?.leaseVersion === 1) {
          cp.calls.push({ route: "failures", body });
          throw new AppControlPlaneError("stale", 409, "ATTEMPT_CONFLICT");
        }
        return report(body, signal);
      };
      const attempted: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        bindings: [binding],
        attempt: recordingAttempt(
          store,
          () => (attempted.length === 1 ? "precheck_failed" : {}),
          attempted,
        ),
      };
      cp.queue.push(task);
      await node(options, () => cp.routes("failures").length === 1);
      cp.queue.push({ ...task, leaseVersion: 2 });
      await node(options, () => cp.routes("failures").length >= 2 || cp.results.length > 0);
      expect(attempted).toHaveLength(2);
      expect(cp.routes("failures")).toHaveLength(1);
      expect(cp.results[0]).toMatchObject({ taskId: task.id, leaseVersion: 2 });
    } finally {
      await store.close();
    }
  });

  it("finishes an old outbox submission before writing the state of the new lease", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const task = taskFor(binding);
      const cp = new FakeControlPlane([binding]);
      const attempted: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        bindings: [binding],
        attempt: recordingAttempt(store, () => ({}), attempted),
      };
      cp.queue.push(task);
      cp.submitFailure = new AppControlPlaneError("unavailable", 503);
      await node(options, () => cp.routes("results").length > 0);
      cp.submitFailure = undefined;
      const started = Promise.withResolvers<void>();
      const finish = Promise.withResolvers<void>();
      const accepted = cp.submitResult;
      cp.submitResult = async (body, signal) => {
        if (body.leaseVersion === 2) return accepted(body, signal);
        started.resolve();
        await finish.promise;
        return { disposition: "duplicate", sampleId: null }; // earlier stale submission was recorded
      };
      const lease = cp.lease;
      cp.queue.push({ ...task, leaseVersion: 2 });
      cp.lease = async (...args) => {
        await started.promise;
        return lease(...args);
      };
      const run = await node(
        {
          ...options,
          log: (entry) => {
            if (entry.event === "app_task_leased") finish.resolve();
          },
        },
        () => cp.results.some((r) => r.leaseVersion === 2) || cp.routes("failures").length >= 1,
      );
      // The earlier answer was kept as stale; the same device asks again under the new lease
      // (Jogeoai.Api 2026-12-15), only after the old submission was finished.
      expect(cp.routes("failures")).toHaveLength(0);
      expect(run.submitted).toBe(1);
      expect(await store.readTaskState(task.id)).toMatchObject({
        leaseVersion: 2,
        state: "submitted",
        pendingSubmit: false,
      });
      expect(attempted).toHaveLength(2);
    } finally {
      await store.close();
    }
  });

  it("keeps a lost failure response across shutdown, blocks that binding, and retries the original lease before recovery", async () => {
    const [binding] = resolved();
    const bindings = [binding!];
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      const task = taskFor(binding!);
      const received: Parameters<AppControlPlane["reportFailure"]>[0][] = [];
      let disconnected = true;
      cp.reportFailure = async (body) => {
        received.push(body);
        if (disconnected) throw new AppControlPlaneError("unavailable", 503);
        cp.stopReasons.set(binding!.key, "challenge_required");
        return {
          bindingStatus: "stopped",
          stopReason: "challenge_required",
          cooldownUntil: null,
          taskDisposition: "stale",
          platformPaused: false,
          platformUnavailable: false,
        };
      };
      cp.queue.push(task, { ...task, leaseVersion: 2 });
      const attempted: AttemptRequest[] = [];
      const options = {
        bindings,
        store,
        controlPlane: cp,
        reportIntervalMs: 15,
        attempt: async (request: AttemptRequest): Promise<AttemptOutcome> => {
          attempted.push(request);
          return {
            answerId: null,
            status: "failed",
            failureCode: "challenge_required",
            phase: "pre_send",
          };
        },
      };
      await node(options, () => cp.routes("bindings/report").length >= 3 && received.length >= 1);
      expect(attempted).toHaveLength(1);
      expect((await store.pendingTaskStates()).map((s) => s.taskId)).toEqual([task.id]);
      const sent = received[0];
      expect(sent).toMatchObject({
        bindingId: task.bindingId,
        failureCode: "challenge_required",
        phase: "pre_send",
        task: { taskId: task.id, leaseVersion: 1 },
      });
      disconnected = false;
      const firstRun = received.length;
      await node(
        options,
        () => received.length > firstRun && cp.routes("bindings/report").length >= 5,
      );
      expect(received.slice(firstRun)).toEqual([sent]);
      expect(await store.pendingTaskStates()).toHaveLength(0);
      expect(attempted).toHaveLength(1);
      // The operator recovered the binding; there is positive evidence that lease 1 never sent.
      cp.stopReasons.clear();
      await node(
        { ...options, attempt: recordingAttempt(store, () => ({}), attempted) },
        () => cp.results.length > 0,
      );
      expect(attempted).toHaveLength(2);
      expect(cp.results[0]?.leaseVersion).toBe(2);
    } finally {
      await store.close();
    }
  });

  it("keeps an answer whose submission failed and submits it once the control plane is back", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      cp.submitFailure = new AppControlPlaneError("unavailable", 503);
      const task = taskFor(bindings[0]!);
      cp.queue.push(task);
      await node(
        { controlPlane: cp, store, attempt: recordingAttempt(store, () => ({})) },
        () => cp.routes("results").length > 0,
      );
      expect(cp.results).toHaveLength(0);
      expect(await store.pendingTaskStates()).toHaveLength(1);
      // Next start, control plane back: the pending answer goes out.
      cp.submitFailure = undefined;
      await node(
        { controlPlane: cp, store, attempt: recordingAttempt(store, () => ({})) },
        () => cp.results.length > 0,
      );
      expect(cp.results[0]).toMatchObject({ taskId: task.id, leaseVersion: 1 });
      expect(await store.pendingTaskStates()).toHaveLength(0);
    } finally {
      await store.close();
    }
  });

  it("holds an outbox answer across an account change until its original binding is reported", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      const requests: AttemptRequest[] = [];
      const options = {
        store,
        controlPlane: cp,
        bindings: [binding],
        attempt: recordingAttempt(store, () => ({}), requests),
      };
      const task = taskFor(binding);
      cp.queue.push(task);
      cp.submitFailure = new AppControlPlaneError("unavailable", 503);
      await node(options, () => cp.routes("results").length > 0);
      const submissions = cp.routes("results").length;
      cp.submitFailure = undefined;
      const reports = cp.routes("bindings/report").length;
      await node(
        { ...options, bindings: [{ ...binding, accountLabel: "replacement" }] },
        () => cp.routes("bindings/report").length > reports,
      );
      expect(cp.routes("results")).toHaveLength(submissions);
      expect(await store.readTaskState(task.id)).toMatchObject({ pendingSubmit: true });
      // Restoring the local file alone cannot confirm the server has the original account again.
      const report = cp.reportBindings;
      let reportFailed = false;
      cp.reportBindings = async () => {
        reportFailed = true;
        throw new AppControlPlaneError("unavailable", 503);
      };
      await node(options, () => reportFailed);
      expect(cp.routes("results")).toHaveLength(submissions);
      cp.reportBindings = report;
      await node(options, () => cp.results.length === 1);
      expect(cp.results[0]).toMatchObject({ taskId: task.id, leaseVersion: 1 });
      expect(requests).toHaveLength(1);
    } finally {
      await store.close();
    }
  });

  it("does not lease for a binding the control plane has stopped, or for an offline device", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      cp.stopReasons.set(bindings[0]!.key, "login_required");
      const requests: AttemptRequest[] = [];
      await node(
        {
          controlPlane: cp,
          store,
          inspector: onlineInspector(bindings, [DEVICE_B]),
          attempt: recordingAttempt(store, () => ({}), requests),
        },
        () => cp.routes("leases").length >= 1,
      );
      const leased = new Set(
        cp.routes<{ bindingId: string }>("leases").map((body) => body.bindingId),
      );
      expect(leased.has(bindingIdOf(bindings[0]!))).toBe(false);
      // Device B is offline: reported as device_offline, so stopped and never leased.
      const report = cp.routes<{ bindings: { deviceId: string; health: string }[] }>(
        "bindings/report",
      )[0]!;
      expect(
        report.bindings
          .filter((item) => item.deviceId === DEVICE_B)
          .every((item) => item.health === "device_offline"),
      ).toBe(true);
      for (const binding of bindings.filter((candidate) => candidate.device.id === DEVICE_B))
        expect(leased.has(bindingIdOf(binding))).toBe(false);
      expect(requests).toHaveLength(0);
    } finally {
      await store.close();
    }
  });

  it("refuses a send intent arriving after shutdown and reports not_sent", async () => {
    const binding = resolved()[0]!;
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane([binding]);
      cp.queue.push(taskFor(binding));
      const stop = new AbortController();
      await runNode({
        nodeId: NODE,
        bindings: [binding],
        inspector: onlineInspector([binding]),
        revision: "r",
        stop: stop.signal,
        idleMaxMs: 5,
        graceMs: 1_000,
        controlPlane: cp,
        store,
        attempt: async (request) => {
          stop.abort();
          await expect(request.onSendIntent!()).rejects.toBeInstanceOf(AppChannelError);
          return {
            answerId: null,
            status: "failed",
            failureCode: "collection_timeout",
            phase: "pre_send",
          };
        },
      });
      expect(cp.routes("failures")[0]).toMatchObject({ sendState: "not_sent" });
      expect(cp.results).toHaveLength(0);
    } finally {
      await store.close();
    }
  });

  it("stops leasing on a stop request and lets the attempt in flight finish and submit", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      cp.queue.push(taskFor(bindings[0]!));
      const stop = new AbortController();
      let release!: () => void;
      const started = new Promise<void>((resolve) => (release = resolve));
      const inner = recordingAttempt(store, () => ({}));
      let seen: AttemptRequest | undefined;
      let stoppingSeen: boolean | undefined;
      let abortedSeen: boolean | undefined;
      const running = runNode({
        nodeId: NODE,
        bindings,
        inspector: onlineInspector(bindings),
        revision: "r",
        stop: stop.signal,
        idleMaxMs: 5,
        graceMs: 1_000,
        controlPlane: cp,
        store,
        attempt: async (request) => {
          seen = request;
          const sent = await inner(request);
          release();
          await new Promise((resolve) => setTimeout(resolve, 50));
          // Told of the stop at once (task 11-24), while the grace period still runs.
          stoppingSeen = request.stopping?.aborted;
          abortedSeen = request.signal.aborted;
          return sent;
        },
      });
      await started;
      expect(seen!.stopping?.aborted).toBe(false);
      stop.abort();
      const leasesAtStop = cp.routes("leases").length;
      await running;
      expect(cp.results).toHaveLength(1);
      expect(cp.routes("leases")).toHaveLength(leasesAtStop);
      expect(stoppingSeen).toBe(true);
      expect(abortedSeen).toBe(false);
    } finally {
      await store.close();
    }
  });
});

describe("an unexpected error in one loop", () => {
  // A failed write of the evidence directory, for example: the node ends for good before runNode rejects. It neither asks
  // for tasks nor reports afterwards, and the other device still submits the answer it was working on.
  it("stops every other loop first and is thrown when they have ended", async () => {
    const bindings = resolved();
    const store = await EvidenceStore.open(await evidenceDirectory(created));
    try {
      const cp = new FakeControlPlane(bindings);
      // Another device and another platform: two devices never work on one platform at the same time.
      const other = bindings.find(
        (binding) =>
          binding.device.id !== bindings[0]!.device.id &&
          binding.platformCode !== bindings[0]!.platformCode,
      )!;
      cp.queue.push(taskFor(bindings[0]!), taskFor(other));
      const inner = recordingAttempt(store, () => ({}));
      const inspector = onlineInspector(bindings);
      let scans = 0;
      let working = false;
      const stop = new AbortController();
      const running = runNode({
        nodeId: NODE,
        bindings,
        inspector: {
          onlineDevices: (id) => inspector.onlineDevices(id),
          scanDevices: () => {
            scans++;
            return inspector.scanDevices();
          },
        },
        revision: "r",
        stop: stop.signal,
        idleMaxMs: 5,
        reportIntervalMs: 5,
        devicePollIntervalMs: 5,
        graceMs: 1_000,
        controlPlane: cp,
        store,
        attempt: async (request) => {
          if (request.binding.device.id === other.device.id) {
            const sent = await inner(request);
            working = true;
            await new Promise((resolve) => setTimeout(resolve, 50));
            return sent;
          }
          while (!working) await new Promise((resolve) => setTimeout(resolve, 1));
          throw new Error("disk full");
        },
      });
      await expect(running).rejects.toThrow("disk full");
      expect(cp.results).toHaveLength(1);
      const counts = () => [cp.routes("leases").length, cp.routes("bindings/report").length, scans];
      const ended = counts();
      // A stop request that comes afterwards finds nothing left to spin.
      stop.abort();
      await new Promise((resolve) => setTimeout(resolve, 100));
      expect(counts()).toEqual(ended);
    } finally {
      await store.close();
    }
  });
});

describe("Qwen busy follow-up send clock", () => {
  it.each(["accepted", "stale", "expired", "stop"] as const)(
    "checks pacing and the original lease (%s)",
    async (scenario) => {
      vi.useFakeTimers();
      const stop = new AbortController();
      try {
        const original = resolved()[0]!;
        const binding = {
          ...original,
          platformCode: "qwen" as const,
          key: `${original.device.id}/qwen`,
        };
        const cp = new FakeControlPlane([binding]);
        const start = Date.now();
        const task = taskFor(binding, { deadlineAt: new Date(start + 1200000).toISOString() });
        cp.queue.push(task);
        if (scenario === "stale") cp.reportSent = async () => ({ disposition: "stale" });
        if (scenario === "expired")
          cp.heartbeat = async () => ({
            leaseExpiresAt: task.leaseExpiresAt,
            deadlineMs: performance.now() - 1,
          });
        const store = memoryStore();
        const followUps: number[] = [];
        const running = runNode({
          nodeId: NODE,
          bindings: [binding],
          inspector: onlineInspector([binding]),
          revision: "test",
          store,
          controlPlane: cp,
          stop: stop.signal,
          pacing: { deviceSeconds: 300, platformSeconds: 120, jitterSeconds: 0 },
          attempt: async (request) => {
            await request.onSendIntent!();
            await request.onConfirmedSend!(new Date().toISOString());
            const follow = request.qwenFollowUp!;
            try {
              for (let i = 0; i < 2; i++) {
                await follow.wait();
                follow.guard();
                follow.noteSent(new Date().toISOString());
                followUps.push(Date.now() - start);
              }
            } catch (error) {
              expect(error).toBeInstanceOf(AppChannelError);
            }
            return {
              answerId: null,
              status: "failed",
              failureCode: "collection_timeout",
              phase: "post_send",
            };
          },
        });
        await vi.advanceTimersByTimeAsync(299999);
        expect(followUps).toEqual([]);
        if (scenario === "stop") stop.abort();
        await vi.advanceTimersByTimeAsync(301000);
        stop.abort();
        await vi.advanceTimersByTimeAsync(1000);
        await running;
        expect(followUps).toEqual(scenario === "accepted" ? [300000, 600000] : []);
        expect(await store.readTaskState(task.id)).toMatchObject({
          sendState: "sent",
          sentAt: new Date(start).toISOString(),
        });
        if (scenario === "accepted") expect(cp.routes("sent")).toHaveLength(1);
      } finally {
        stop.abort();
        vi.useRealTimers();
      }
    },
  );

  it("submits a real answer with no sources through the normal result route", async () => {
    const original = resolved()[0]!;
    const binding = {
      ...original,
      platformCode: "qwen" as const,
      key: `${original.device.id}/qwen`,
    };
    const cp = new FakeControlPlane([binding]);
    const task = taskFor(binding);
    cp.queue.push(task);
    const store = memoryStore();
    await node(
      {
        bindings: [binding],
        inspector: onlineInspector([binding]),
        controlPlane: cp,
        store,
        attempt: async (request) => {
          const record = recordFixture({
            answerId: request.answerId!,
            task: request.task!,
            batchId: request.batchId,
            platformCode: "qwen",
            deviceId: binding.device.id,
            questionText: task.questionText,
            sentText: task.questionText,
            citations: [],
            citationsStatus: "absent",
            searchState: null,
            sampleClass: "control_plane",
          });
          store.readRecord = async () => record;
          await request.onSendIntent!();
          await request.onConfirmedSend!(record.sentAt!.utc);
          return { answerId: record.answerId, status: "valid", phase: null, failureCode: null };
        },
      },
      () => cp.results.length > 0,
    );
    expect(cp.results).toHaveLength(1);
    expect(appResultSubmissionSchema.parse(cp.results[0])).toMatchObject({
      taskId: task.id,
      answerText: "合成回答",
      citations: [],
      citationsStatus: "absent",
      citationsIssue: null,
    });
    expect((await store.readTaskState(task.id))?.state).toBe("submitted");
  });
});

describe("mapping to the control plane", () => {
  it.each(appPlatformCodeSchema.options)(
    "requires a source URL throughout %s result submission",
    (platformCode) => {
      const record = recordFixture({ platformCode, citationsStatus: "read" });
      const context = {
        nodeId: NODE,
        taskId: randomUUID(),
        leaseVersion: 1,
        revision: "test",
        now: new Date(),
      };
      expect(() => resultSubmission(record, context)).toThrow("citation_incomplete");
      const url = "https://offline.example/missing";
      const withUrl = { ...record, citations: [{ ...record.citations[0]!, url }] };
      expect(resultSubmission(withUrl, context).citations).toEqual([
        { ...withUrl.citations[0], list: null },
      ]);
      const rows = [...Array(8).fill(withUrl.citations[0]), ...Array(2).fill(record.citations[0])];
      const replay = resultSubmission({ ...record, citations: rows }, context);
      expect(replay.citations).toHaveLength(8);
      expect(replay.citations.every((row) => row.url === url)).toBe(true);
      expect(replay.citationsStatus).toBe("read");
      expect(replay.citationsPartial).toBe(true);
      expect(rows).toHaveLength(10);
      expect(() => resultSubmission({ ...record, citations: rows.slice(1) }, context)).toThrow(
        "citation_incomplete",
      );
      const empty = () =>
        resultSubmission({ ...record, citations: [], citationsStatus: "absent" }, context);
      if (platformCode === "doubao") expect(empty).toThrow("citation_incomplete");
      else expect(empty()).toMatchObject({ citations: [], citationsStatus: "absent" });
    },
  );
  it.each(appPlatformCodeSchema.options)(
    "applies the citation rule kept in a %s record on every submission of it",
    (platformCode) => {
      const context = {
        nodeId: NODE,
        taskId: randomUUID(),
        leaseVersion: 1,
        revision: "test",
        now: new Date(),
      };
      const rows = Array.from({ length: 10 }, (_, i) => ({
        title: `来源${i}`,
        site: null,
        url: `https://news.example/${i}` as string | null,
      }));
      const missing = (count: number) =>
        rows.map((row, i) => (i < count ? { ...row, url: null } : row));
      const record = recordFixture({
        platformCode,
        citationRule: { minUsablePercent: 80 },
        citations: missing(2),
        citationsStatus: "read",
      });
      const body = resultSubmission(record, context);
      expect(appResultSubmissionSchema.parse(body)).toMatchObject({
        citationsDisplayed: 10,
        citationsOmitted: 0,
        citationsPartial: true,
      });
      expect(body.citations).toHaveLength(8);
      expect(resultSubmission(record, context)).toEqual(body);
      expect(() => resultSubmission({ ...record, citations: missing(3) }, context)).toThrow(
        "citation_incomplete",
      );
      expect(() =>
        resultSubmission({ ...record, citations: [], citationsStatus: "absent" }, context),
      ).toThrow("citation_incomplete");
      // Without the rule nothing new is sent.
      const old = { ...record, citationRule: undefined };
      for (const key of ["citationsDisplayed", "citationsOmitted"])
        expect(resultSubmission(old, context)).not.toHaveProperty(key);
    },
  );
  it("maps local failure codes (design §7)", () => {
    expect(controlPlaneFailureCode("device_config_mismatch")).toBe("device_offline");
    expect(controlPlaneFailureCode("app_contract_changed")).toBe("contract_changed");
    expect(controlPlaneFailureCode("app_contract_unverified")).toBe("contract_unverified");
    expect(controlPlaneFailureCode("recording_failed")).toBe("collection_timeout");
    expect(controlPlaneFailureCode("challenge_required")).toBe("challenge_required");
    expect(controlPlaneFailureCode("answer_mode_unconfirmed")).toBe("answer_mode_unconfirmed");
  });
  it("submits the confirmed answer mode of a record, and none where none was confirmed", () => {
    const context = {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 1,
      revision: "r",
      now: new Date(),
    };
    const record = recordFixture({
      platformCode: "kimi",
      citations: [],
      citationsStatus: "absent",
    });
    expect(resultSubmission(record, context)).not.toHaveProperty("confirmedAnswerMode");
    for (const requested of ["fast", "deep"] as const) {
      const body = resultSubmission(
        { ...record, answerMode: { requested, confirmed: true } },
        context,
      );
      expect(body.confirmedAnswerMode).toBe(requested);
      expect(appResultSubmissionSchema.safeParse(body).success).toBe(true);
      // The observed state of the finished screen is passed on as it was, not derived from it.
      expect(body.searchState?.deepThinking).toBe("unknown");
    }
    expect(
      resultSubmission({ ...record, answerMode: { requested: "deep", confirmed: false } }, context),
    ).not.toHaveProperty("confirmedAnswerMode");
  });
  it.each([
    { queries: null, availability: "unknown" },
    { queries: [], availability: "empty" },
    { queries: ["合成关键词"], availability: "available" },
  ] as const)("preserves the keyword evidence for $availability", ({ queries, availability }) => {
    const record = recordFixture({
      platformCode: "kimi",
      citations: [],
      searchState: {
        webSearch: "unknown",
        deepThinking: "unknown",
        searchQueries: queries ? [...queries] : null,
        queryAvailability: availability,
      },
    });
    const body = resultSubmission(record, {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 1,
      revision: "r",
      now: new Date(),
    });
    expect(body.searchState).toMatchObject({
      searchQueries: queries,
      queryAvailability: availability,
    });
  });

  it.each([
    { status: "read", count: 4 },
    { status: "absent", count: 0 },
    { status: "unreadable", count: 0, issue: "citation_count" },
  ] as const)("reports the cited list as $status independently of 36 search results", (cited) => {
    const sources = (list: string, count: number) =>
      Array.from({ length: count }, (_, i) => ({
        title: list + (i + 1),
        site: null,
        url: list === "cited" ? `https://news.example/${i}` : null,
        list,
      }));
    const record = recordFixture({
      platformCode: "kimi",
      citationsStatus: "read",
      citations: [...sources("search", 36), ...sources("cited", cited.count)],
      citationLists: [
        { label: "search", count: 36, status: "read", searchResultsOnly: true, partial: true },
        { label: "cited", ...cited },
      ],
      searchState: { webSearch: "on", deepThinking: "unknown", searchQueries: ["实际检索词"] },
    });
    const context = {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 1,
      revision: "r",
      now: new Date(),
    };
    if (cited.status === "unreadable") {
      expect(() => resultSubmission(record, context)).toThrow("citation_incomplete");
      return;
    }
    const submission = resultSubmission(record, context);
    expect(submission.citations).toEqual(sources("cited", cited.count));
    expect(submission.citationsStatus).toBe(cited.status);
    expect(submission.citationsPartial).toBeUndefined();
    expect(submission.citationsIssue).toBeNull();
    expect(submission.searchState?.searchQueries).toEqual(["实际检索词"]);
    expect(record.citations).toHaveLength(36 + cited.count);
    if (cited.status === "read") {
      const rows = sources("cited", 10);
      rows[1]!.url = null;
      rows[2]!.url = null;
      const partial = resultSubmission(
        {
          ...record,
          citations: [...sources("search", 36), ...rows],
          citationLists: [record.citationLists![0]!, { label: "cited", status: "read", count: 10 }],
        },
        context,
      );
      expect(partial.citationsPartial).toBe(true);
      expect(partial.citations).toHaveLength(8);
    }
    // Names alone in older records carry no role.
    delete record.citationLists![0]!.searchResultsOnly;
    expect(() => resultSubmission(record, context)).toThrow("citation_incomplete");
  });

  it("requires complete citations even where only the screenshot is unavailable", () => {
    const record = recordFixture({
      platformCode: "kimi",
      status: "evidence_incomplete",
      evidenceIssue: "screenshot_failed",
      phase: "post_send",
      screenshot: null,
      video: null,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "driver_timeout",
      completedAt: timestampPair(new Date("2026-11-15T04:01:20.000Z")),
    });
    const context = {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 3,
      revision: "r",
      now: new Date(),
    };
    expect(() => resultSubmission(record, context)).toThrow("citation_incomplete");
    const body = resultSubmission(
      { ...record, citationsStatus: "absent", citationsIssue: undefined },
      context,
    );
    expect(body).toMatchObject({
      citations: [],
      citationsStatus: "absent",
      citationsIssue: null,
      screenshotSha256: null,
      sentAt: "2026-11-15T04:00:20.000Z",
    });
    const long = () =>
      resultSubmission(
        recordFixture({
          platformCode: "kimi",
          citations: [
            { title: "  标题 ", site: " ", url: `https://example.com/${"a".repeat(2100)}` },
          ],
          citationsStatus: "read",
        }),
        { nodeId: NODE, taskId: randomUUID(), leaseVersion: 1, revision: "r", now: new Date() },
      );
    expect(long).toThrow("citation_incomplete");
  });
  it("keeps legacy query availability unknown and separates query evidence from citation completeness", () => {
    const context = {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 1,
      revision: "r",
      now: new Date(),
    };
    const legacy = recordFixture({
      platformCode: "kimi",
      citations: [],
      searchState: { webSearch: "unknown", deepThinking: "off", searchQueries: [] },
    });
    expect(resultSubmission(legacy, context).searchState).toMatchObject({
      searchQueries: null,
      queryAvailability: "unknown",
    });
    const namedBySiteOrUrl = [
      { title: null, site: "日报", url: "https://news.example/daily" },
      { title: null, site: null, url: "https://news.example/story" },
    ];
    expect(
      resultSubmission({ ...legacy, citations: namedBySiteOrUrl, citationsStatus: "read" }, context)
        .citations,
    ).toEqual(namedBySiteOrUrl.map((source) => ({ ...source, list: null })));
    for (const availability of ["empty", "not_exposed", "unreadable"] as const) {
      const record = {
        ...legacy,
        searchState: { ...legacy.searchState!, queryAvailability: availability },
      };
      const result = resultSubmission(record, context);
      expect(result.citationsStatus).toBe("not_declared");
      expect(() => resultSubmission({ ...record, citationsPartial: true }, context)).toThrow(
        "citation_incomplete",
      );
      expect(result.searchState).toMatchObject({
        searchQueries: availability === "empty" ? [] : null,
        queryAvailability: availability,
      });
      expect(appResultSubmissionSchema.safeParse(result).success).toBe(true);
    }
  });
  // Task 11-24 §12.2: the screen at a stop of the link read is local evidence only.
  it("submits the same result whether or not the record kept the screen at a stop of its link read", () => {
    const context = {
      nodeId: NODE,
      taskId: randomUUID(),
      leaseVersion: 2,
      revision: "r",
      now: new Date("2026-11-25T08:00:00.000Z"),
    };
    const sources = {
      sampleClass: "control_plane" as const,
      task: { taskId: context.taskId, leaseVersion: context.leaseVersion },
      platformCode: "kimi" as const,
      citations: [
        {
          title: "合成来源",
          site: null,
          url: "https://example.com/1",
          link: { copied: "https://example.com/1?theme=light", restored: true },
        },
        {
          title: "合成来源二",
          site: null,
          url: "https://example.com/2",
          link: { issue: "not_reached" as const },
        },
      ],
      citationsStatus: "read" as const,
    };
    const evidence = { file: "links-stop.png", sha256: "0".repeat(64), bytes: 1 };
    const without = resultSubmission(recordFixture(sources), context);
    const kept = resultSubmission(
      recordFixture({
        ...sources,
        leasedAt: timestampPair(new Date("2026-11-15T03:59:00Z")),
        finishedAt: timestampPair(new Date("2026-11-15T04:12:00Z")),
        linkStop: { screenshot: evidence, hierarchy: null },
      }),
      context,
    );
    expect(kept).toEqual(without);
    expect(JSON.stringify(kept)).not.toContain("links-stop");
  });
});

describe("App long screenshot delivery", () => {
  function prepared() {
    const binding = resolved()[0]!;
    const store = memoryStore();
    const cp = new FakeControlPlane([binding]);
    const task = taskFor(binding);
    const sha256 = "d".repeat(64);
    const content = Buffer.from("redacted");
    const record = recordFixture({
      sampleClass: "control_plane",
      task: { taskId: task.id, leaseVersion: 1 },
      platformCode: binding.platformCode,
      deviceId: binding.device.id,
      accountLabel: binding.accountLabel,
      video: null,
      citations: [{ title: "合成来源", site: null, url: "https://example.org/source" }],
      citationsStatus: "read",
      longScreenshot: { file: "answer.png", sha256, bytes: content.length },
    });
    store.readRecord = async () => record;
    store.readLongScreenshot = vi.fn(async () => content);
    const state: TaskState = {
      version: 1,
      nodeId: NODE,
      bindingKey: binding.key,
      taskId: task.id,
      leaseVersion: 1,
      batchId: record.batchId,
      answerId: record.answerId,
      state: "collected",
      pendingSubmit: true,
      updatedAt: new Date().toISOString(),
    };
    const attempt = vi.fn<NodeOptions["attempt"]>();
    const upload = vi.fn<NonNullable<AppControlPlane["uploadScreenshot"]>>().mockResolvedValue({
      disposition: "stored",
      checkId: task.checkId,
      sha256,
      byteSize: content.length,
      contentType: "image/png",
      width: 720,
      height: 1600,
    });
    const options = {
      bindings: [binding],
      controlPlane: Object.assign(cp, { uploadScreenshot: upload }),
      store,
      attempt,
      uploadScreenshots: true,
    };
    return { cp, store, task, record, state, upload, attempt, options, content, sha256 };
  }
  it.each(["accepted", "duplicate", "stale", "duplicate stale", "no image", "legacy"])(
    "only queues a declared, accepted long screenshot: %s",
    async (kind) => {
      const { cp, store, task, record, state, upload, attempt, options, content, sha256 } =
        prepared();
      if (kind === "no image") record.longScreenshot = null;
      if (kind === "legacy") delete record.longScreenshot;
      cp.submitResult = async (body) => {
        cp.results.push(body);
        expect(upload).not.toHaveBeenCalled();
        return {
          disposition: kind === "accepted" ? "accepted" : kind === "stale" ? "stale" : "duplicate",
          sampleId: kind.includes("stale") ? null : randomUUID(),
        };
      };
      await store.writeTaskState(state);
      const expected = kind === "accepted" || kind === "duplicate";
      await node(options, () => (expected ? upload.mock.calls.length > 0 : cp.results.length > 0));
      expect(cp.results[0]!.screenshotSha256).toBe(
        kind === "legacy" ? record.screenshot!.sha256 : kind === "no image" ? null : sha256,
      );
      expect(upload).toHaveBeenCalledTimes(expected ? 1 : 0);
      expect(attempt).not.toHaveBeenCalled();
      if (expected) {
        expect(upload.mock.calls[0]![0]).toEqual({
          taskId: task.id,
          leaseVersion: 1,
          sha256,
          content,
        });
        expect(await store.readTaskState(task.id)).toMatchObject({
          state: "submitted",
          pendingSubmit: false,
          screenshotUpload: { status: "stored", attempts: 1 },
        });
      }
    },
  );
  it.each(["changed file", "disabled", "other node"])(
    "does not transfer evidence: %s",
    async (kind) => {
      const { store, state, upload, attempt, options, sha256, cp } = prepared();
      if (kind === "changed file")
        store.readLongScreenshot = vi.fn(async () => {
          throw new Error("evidence_corrupt");
        });
      if (kind === "disabled") options.uploadScreenshots = false;
      await store.writeTaskState({
        ...state,
        state: "submitted",
        pendingSubmit: false,
        nodeId: kind === "other node" ? "another" : NODE,
        screenshotUpload: {
          status: "pending",
          sha256,
          attempts: 0,
          nextAt: new Date().toISOString(),
        },
      });
      const logs: Record<string, unknown>[] = [];
      await node({ ...options, log: (line) => logs.push(line) }, () =>
        kind === "changed file"
          ? logs.some((l) => l.event === "app_screenshot_upload")
          : cp.routes("leases").length > 0,
      );
      expect(upload).not.toHaveBeenCalled();
      expect(attempt).not.toHaveBeenCalled();
      expect((await store.readTaskState(state.taskId))?.screenshotUpload?.status).toBe(
        kind === "changed file" ? "abandoned" : "pending",
      );
    },
  );
  it("recovers a 503 after restart without replaying the answer or re-asking", async () => {
    const { store, task, state, upload, attempt, options, cp } = prepared();
    upload.mockRejectedValueOnce(new AppControlPlaneError("unavailable", 503));
    await store.writeTaskState(state);
    await node(options, () => upload.mock.calls.length === 1);
    const accepted = await store.readTaskState(task.id);
    expect(accepted).toMatchObject({
      state: "submitted",
      pendingSubmit: false,
      screenshotUpload: { status: "pending", attempts: 1 },
    });
    const later = new Date(Date.parse(accepted!.screenshotUpload!.nextAt) + 1);
    await node({ ...options, now: () => later }, () => upload.mock.calls.length === 2);
    expect(await store.readTaskState(task.id)).toMatchObject({
      state: "submitted",
      screenshotUpload: { status: "stored", attempts: 2 },
    });
    expect(cp.results).toHaveLength(1);
    expect(upload.mock.calls[0]![0]).toEqual(upload.mock.calls[1]![0]);
    expect(attempt).not.toHaveBeenCalled();
  });
  it.each([404, 409, 410, 413, 415])(
    "abandons a permanent %i without changing the accepted task",
    async (status) => {
      const { store, task, state, upload, attempt, options } = prepared();
      upload.mockRejectedValue(new AppControlPlaneError("rejected", status));
      await store.writeTaskState(state);
      await node(options, () => upload.mock.calls.length > 0);
      expect(await store.readTaskState(task.id)).toMatchObject({
        state: "submitted",
        screenshotUpload: { status: "abandoned", attempts: 1 },
      });
      expect(attempt).not.toHaveBeenCalled();
    },
  );
});
