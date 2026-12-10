import { mkdtemp, readFile, rm, copyFile, readdir, writeFile } from "node:fs/promises";
import { existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID, randomBytes } from "node:crypto";
import { chromium, type Browser, type BrowserContext, type Locator, type Page } from "playwright";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { lockDevice } from "../device-foreground.ts";
import { WebApi, WebApiError } from "./api.ts";
import {
  configSchema,
  contractSchema,
  hash,
  leaseSchema,
  sites,
  verifyContract,
  verifyLease,
  type Config,
  type Lease,
} from "./contracts.ts";
import { Journal, type State } from "./journal.ts";
import { LocalDiagnostics } from "./diagnostics.ts";
import { deliveryBody, resultHash, upload, verifyReceipt } from "./receipt.ts";
import { runLease, bindingStep, conversationHash, DevicePoll } from "./node.ts";
import { composerText, prepare, readAnswer, waitForReadyPage } from "./page.ts";
import { ownedTarget } from "./device.ts";
import * as deviceTransport from "./device.ts";

const c = contractSchema.parse({
  platformCode: "kimi",
  version: "synthetic-v1",
  reviewedAt: new Date().toISOString(),
  browserVersion: "9",
  selectors: {
    signedIn: ".account",
    login: ".gate",
    challenge: ".challenge",
    rateLimited: ".limit",
    mode: ".mode",
    composer: "textarea",
    send: "button",
    user: ".user",
    assistant: ".assistant",
    body: ".body",
    complete: ".done",
    generating: ".stream",
    sourceCount: ".count",
    sourceCountAttribute: "aria-label",
    sourceRows: ".row",
    sourceUrlAttribute: "data-url",
  },
});
const b = {
  bindingId: randomUUID(),
  tenantId: randomUUID(),
  siteId: randomUUID(),
  platformCode: c.platformCode,
  contract: "synthetic",
};
const d = {
  deviceId: "emulator-a",
  browserPackage: "com.android.browser" as const,
  index: 0,
  instanceUuid: randomUUID(),
  bindings: [b],
};
const config: Config = {
  api: "http://localhost/",
  nodeId: "synthetic",
  adb: "unused",
  ldconsole: "unused",
  vmRoot: "unused",
  spool: "unused",
  devices: [d],
};
function task(): Lease {
  const future = new Date(Date.now() + 60_000).toISOString();
  return {
    taskId: randomUUID(),
    runId: randomUUID(),
    checkId: randomUUID(),
    tenantId: b.tenantId,
    siteId: b.siteId,
    promptId: randomUUID(),
    promptVersionId: randomUUID(),
    promptText: "合成示例",
    promptSha256: hash("合成示例"),
    platformCode: b.platformCode,
    entryCode: "kimi.consumer_web",
    bindingId: b.bindingId,
    deviceId: d.deviceId,
    browserPackage: d.browserPackage,
    contractVersion: c.version,
    leaseVersion: 1,
    leaseUntil: future,
    queueDeadlineAt: future,
    executionDeadlineAt: future,
    recoveryOnly: false,
  };
}
const state = (t = task()): State => ({
  nodeId: config.nodeId,
  task: t,
  targetId: "prior-target",
  sent: false,
  intent: true,
  idempotencyKey: randomUUID(),
});
const entry = sites.kimi;
const chat = entry + "chat/fixture-1234567890";
const testAnswer: NonNullable<State["answer"]> = {
  answerText: "中文回答",
  sourceStatus: "complete",
  reportedCitationCount: 2,
  citations: [
    { url: "https://example.com", title: "甲" },
    { url: "https://example.org", title: "乙" },
  ],
  searchQueries: ["词"],
};
const fixedHash = "71e6a597bf71faeacc716dc96032fb8c300077ef5bbf89f866637282b564ec8c";
let spool: string, journal: Journal, key: Buffer;
beforeEach(async () => {
  spool = await mkdtemp(join(tmpdir(), "android-web-test-"));
  key = randomBytes(32);
  journal = new Journal(spool, key, config.nodeId);
});
afterEach(async () => {
  await rm(spool, { recursive: true, force: true });
});

const readTiming = async (t: Lease) =>
  JSON.parse(await readFile(join(spool, "timings", `${t.taskId}.${t.leaseVersion}.json`), "utf8"));

it("keeps first observations across recovery and separates lease versions", async () => {
  const t = task();
  const first = new Date(1).toISOString(),
    last = new Date(2).toISOString();
  await journal.recordTimes(t, { leasedAt: first });
  const reopened = new Journal(spool, key, config.nodeId);
  await reopened.recordTimes(t, { leasedAt: last, finishedAt: last });
  expect(await readTiming(t)).toEqual({
    taskId: t.taskId,
    leaseVersion: 1,
    platformCode: "kimi",
    leasedAt: first,
    finishedAt: last,
  });
  const second = { ...t, leaseVersion: 2 };
  await reopened.recordTimes(second, { leasedAt: last });
  expect(await readTiming(second)).toEqual({
    taskId: t.taskId,
    leaseVersion: 2,
    platformCode: "kimi",
    leasedAt: last,
  });
});

it("clears the completed journal even when timing storage is unavailable", async () => {
  const s = state();
  await journal.put(s);
  await writeFile(join(spool, "timings"), "unavailable");
  const warning = vi.spyOn(console, "warn").mockImplementation(() => {});
  try {
    await journal.clear(s.task);
    expect(await journal.read(b.bindingId)).toBeUndefined();
    expect(warning).toHaveBeenCalledExactlyOnceWith("android_web_timing_unavailable");
  } finally {
    warning.mockRestore();
  }
});

it("accepts leases without a versioned prompt and keeps the frozen question checks", () => {
  for (const promptVersionId of [null, undefined]) {
    const lease = leaseSchema.parse({ ...task(), promptVersionId });
    verifyLease(lease, d, b, c);
    expect(() => verifyLease({ ...lease, promptText: "different question" }, d, b, c)).toThrow(
      "lease_mismatch",
    );
  }
});

it("rejects the Mock and fixture queues in Android web configurations", () => {
  for (const api of ["http://127.0.0.1:4311", "https://fixture.example:4312"]) {
    expect(configSchema.safeParse({ ...config, api }).success).toBe(false);
  }
  expect(configSchema.safeParse({ ...config, api: "http://localhost:5260" }).success).toBe(true);
});

it("checks device, scope, prompt snapshot, contract age and lease duration", () => {
  const t = task();
  verifyLease(t, d, b, c);
  for (const diff of [
    { bindingId: randomUUID() },
    { siteId: randomUUID() },
    { tenantId: randomUUID() },
    { deviceId: "another" },
    { promptText: "changed" },
    { entryCode: "kimi.consumer_app" },
    { leaseUntil: new Date(1).toISOString() },
  ]) {
    expect(() => verifyLease({ ...t, ...diff }, d, b, c)).toThrow("lease_mismatch");
  }
  expect(() => verifyContract(c, b, "8")).toThrow("contract_invalid");
  // A review does not expire with time; one dated in the future is refused.
  expect(() =>
    verifyContract(c, b, "9", Date.parse(c.reviewedAt) + 365 * 86400_000),
  ).not.toThrow();
  expect(() => verifyContract(c, b, "9", Date.parse(c.reviewedAt) - 1)).toThrow(
    "contract_invalid",
  );
});
it("lets a binding all brands share take any brand's task, and checks everything else as before", () => {
  const shared = { bindingId: b.bindingId, platformCode: b.platformCode, contract: b.contract };
  const t = task();
  for (const brand of [{}, { tenantId: randomUUID(), siteId: randomUUID() }])
    verifyLease({ ...t, ...brand }, d, shared, c);
  for (const diff of [
    { bindingId: randomUUID() },
    { deviceId: "another" },
    { browserPackage: "com.example.other" },
    { platformCode: "qwen" as const },
    { promptText: "changed" },
    { contractVersion: "another-review" },
  ])
    expect(() => verifyLease({ ...t, ...diff }, d, shared, c)).toThrow("lease_mismatch");
  // A binding that still names its brand keeps taking only that brand's tasks.
  expect(() => verifyLease({ ...t, tenantId: randomUUID() }, d, b, c)).toThrow("lease_mismatch");
});
it("retains pending evidence on transport failure, then archives the same ciphertext after confirmed review", async () => {
  const s = state();
  s.answer = testAnswer;
  await journal.put(s);
  const api = new WebApi(config, "fake-key");
  const submit = vi.spyOn(api, "task").mockRejectedValueOnce(new Error("node_request_failed"));
  const file = join(spool, s.task.bindingId + ".web.enc");
  const before = await readFile(file);
  await expect(upload(api, s, journal)).rejects.toThrow("node_request_failed");
  expect(await readFile(file)).toEqual(before);
  submit.mockResolvedValueOnce({}).mockResolvedValueOnce({ disposition: "accepted" });
  await expect(upload(api, s, journal)).rejects.toThrow("receipt_unverified");
  expect(await readFile(file)).toEqual(before);
  submit
    .mockResolvedValueOnce({})
    .mockResolvedValueOnce({ disposition: "duplicate", resultDisposition: "review_required" });
  await upload(api, s, journal);
  expect(await journal.read(s.task.bindingId)).toBeUndefined();
  expect(
    await readFile(
      join(spool, "review", `${s.task.bindingId}.${s.task.taskId}.${s.task.leaseVersion}.web.enc`),
    ),
  ).toEqual(before);
});
it("archives a deterministically rejected answer after the API ends the attempt", async () => {
  const s = { ...state(), sent: true, clicked: true, answer: testAnswer };
  await journal.put(s);
  const api = new WebApi(config, "fake-key");
  const fetch = vi
    .spyOn(globalThis, "fetch")
    .mockResolvedValueOnce(new Response(null, { status: 400 }))
    .mockResolvedValueOnce(Response.json({ disposition: "accepted", attemptEnded: true }));
  try {
    await upload(api, s, journal);
    expect(
      fetch.mock.calls.map(([url]) => new URL(String(url)).pathname.split("/").at(-1)),
    ).toEqual(["results", "fail"]);
    expect(JSON.parse(String(fetch.mock.calls[1]?.[1]?.body))).toMatchObject({
      code: "result_rejected",
      phase: "upload",
      sendState: "sent",
      leaseVersion: s.task.leaseVersion,
    });
    expect(await journal.read(s.task.bindingId)).toBeUndefined();
    expect(await readdir(join(spool, "review"))).toHaveLength(1);
  } finally {
    fetch.mockRestore();
  }
});

it("replays a captured answer with its original key and capture time across a 503", async () => {
  const answer = { ...testAnswer, completedAt: new Date(Date.now() - 30_000).toISOString() };
  const s = { ...state(), sent: true, answer };
  await journal.put(s);
  const api = new WebApi(config, "fake-key");
  const fetch = vi
    .spyOn(globalThis, "fetch")
    .mockResolvedValueOnce(new Response(null, { status: 503 }))
    .mockResolvedValueOnce(
      Response.json({
        disposition: "duplicate",
        originalDisposition: "accepted",
        resultHash: fixedHash,
        checkId: s.task.checkId,
        idempotencyKey: s.idempotencyKey,
      }),
    );
  try {
    await expect(upload(api, s, journal)).rejects.toThrow("node_request_failed");
    await upload(api, (await journal.read(s.task.bindingId))!, journal);
    const bodies = fetch.mock.calls.map(([, init]) => JSON.parse(String(init?.body)));
    expect(bodies[1]).toEqual(bodies[0]);
    expect(bodies[0]).toMatchObject({
      completedAt: answer.completedAt,
      idempotencyKey: s.idempotencyKey,
    });
    expect(await journal.read(s.task.bindingId)).toBeUndefined();
  } finally {
    fetch.mockRestore();
  }
});

it.each(["stale", "expired-and-offline"])(
  "keeps the encrypted answer for review after %s",
  async (reason) => {
    const s = { ...state(), sent: true, answer: testAnswer };
    s.task.executionDeadlineAt = new Date(Date.now() - 1000).toISOString();
    await journal.put(s);
    const api = new WebApi(config, "fake-key");
    const fetch = vi.spyOn(globalThis, "fetch");
    if (reason === "stale")
      fetch.mockResolvedValue(
        Response.json({
          disposition: "duplicate",
          originalDisposition: "stale",
          resultHash: fixedHash,
          checkId: null,
          idempotencyKey: s.idempotencyKey,
        }),
      );
    else fetch.mockRejectedValue(new Error("offline"));
    try {
      await upload(api, s, journal);
      expect(await journal.read(s.task.bindingId)).toBeUndefined();
      expect(await readdir(join(spool, "review"))).toHaveLength(1);
    } finally {
      fetch.mockRestore();
    }
  },
);

it("binds AES-GCM records to node and binding and keeps the original result key", async () => {
  const s = state();
  s.answer = testAnswer;
  s.clicked = true;
  await journal.put(s);
  expect(await journal.read(b.bindingId)).toEqual(s);
  const file = join(spool, b.bindingId + ".web.enc");
  expect(await readFile(file, "utf8")).not.toContain(testAnswer.answerText);
  await expect(new Journal(spool, key, "other").read(b.bindingId)).rejects.toThrow();
  const other = randomUUID();
  await copyFile(file, join(spool, other + ".web.enc"));
  await expect(journal.read(other)).rejects.toThrow();
});
it("retries an unconfirmed pre-click failure after restart without opening the page", async () => {
  const s = { ...state(), intentAcknowledged: false };
  await journal.put(s);
  const api = new WebApi(config, "synthetic-token");
  const action = vi
    .spyOn(api, "task")
    .mockRejectedValueOnce(new WebApiError(503))
    .mockResolvedValueOnce({ disposition: "duplicate", attemptEnded: true });
  const poll = () => bindingStep({ config, journal, api }, d, b, new AbortController().signal);
  await expect(poll()).rejects.toThrow("node_request_failed");
  expect(await journal.read(b.bindingId)).toEqual(s);
  await poll();
  expect(action.mock.calls.map(([, kind, body]) => [kind, body])).toEqual(
    Array(2).fill([
      "fail",
      { phase: "send", code: "node_request_failed", sendState: "not_sent", clickObserved: false },
    ]),
  );
  expect(await journal.read(b.bindingId)).toBeUndefined();
});
it("verifies cross-language receipt vector and the original disposition on duplicates", () => {
  expect(resultHash(deliveryBody(testAnswer))).toBe(fixedHash);
  const s = state(),
    r = {
      disposition: "accepted",
      originalDisposition: "accepted",
      resultHash: fixedHash,
      idempotencyKey: s.idempotencyKey,
      checkId: s.task.checkId,
    };
  expect(verifyReceipt(r, s, fixedHash)).toBe("accepted");
  expect(verifyReceipt({ ...r, disposition: "duplicate" }, s, fixedHash)).toBe("accepted");
  expect(
    verifyReceipt(
      { ...r, disposition: "duplicate", originalDisposition: "stale", checkId: null },
      s,
      fixedHash,
    ),
  ).toBe("stale");
  for (const change of [
    { checkId: randomUUID() },
    { originalDisposition: "stale" },
    { idempotencyKey: "wrong" },
    { resultHash: "0".repeat(64) },
  ])
    expect(() => verifyReceipt({ ...r, ...change }, s, fixedHash)).toThrow("receipt_unverified");
});
it("excludes a second foreground owner while allowing another device", async () => {
  const serial = randomUUID(),
    a = await lockDevice(serial),
    other = await lockDevice(randomUUID());
  try {
    expect(a).toBeTypeOf("function");
    expect(other).toBeTypeOf("function");
    expect(await lockDevice(serial)).toBeUndefined();
  } finally {
    await a?.();
    await other?.();
  }
});
describe("idle-first lease preflight", () => {
  afterEach(() => vi.restoreAllMocks());
  async function fixture() {
    const serial = randomUUID();
    const transport = { serial: serial as string, version: "9", adb: vi.fn(async () => "") };
    const identify = vi
      .spyOn(deviceTransport, "identify")
      .mockImplementation(async () => ({ ...transport }));
    const start = vi.spyOn(deviceTransport, "startBrowserIfStopped").mockResolvedValue();
    const connect = vi
      .spyOn(deviceTransport, "connectDevice")
      .mockRejectedValue(new Error("unexpected connection"));
    vi.spyOn(deviceTransport, "connectReadyDevice").mockImplementation((id, device) =>
      deviceTransport.connectDevice(id, device),
    );
    const binding = { ...b, contract: join(spool, "contract.json") };
    const device = { ...d, bindings: [binding] };
    await writeFile(binding.contract, JSON.stringify(c));
    const api = new WebApi(config, "synthetic");
    const probe = vi.spyOn(api, "probe").mockResolvedValue({ disposition: "accepted" });
    const lease = vi.spyOn(api, "lease").mockResolvedValue(null);
    const fail = vi
      .spyOn(api, "task")
      .mockResolvedValue({ disposition: "accepted", attemptEnded: true });
    let snapshot: ReadonlyMap<string, string> | undefined = new Map([[serial, "1"]]);
    const poll = new DevicePoll({ snapshot: () => snapshot, close: () => {} });
    const options = {
      ...config,
      idleLeaseFirst: true,
      periodicProbes: true,
      cacheIdleIdentity: true,
      pageReads: "sequential" as const,
    };
    return {
      transport,
      identify,
      start,
      connect,
      binding,
      device,
      api,
      probe,
      lease,
      fail,
      poll,
      options,
      setSnapshot(value: typeof snapshot) {
        snapshot = value;
      },
      visit: () =>
        bindingStep(
          { api, config: options, journal, poll },
          device,
          binding,
          new AbortController().signal,
        ),
    };
  }
  it.each([
    ["login_required", c.selectors.login],
    ["challenge_required", c.selectors.challenge],
    ["rate_limited", c.selectors.rateLimited],
  ] as const)(
    "stops before navigation or input when the leased page shows %s",
    async (failure, marker) => {
      const h = await fixture();
      const t = task();
      let blocked = false;
      const page = {
        url: () => entry,
        context: () => context,
        locator: (s: string) => {
          const locator = {
            filter: () => locator,
            first: () => locator,
            isVisible: () =>
              Promise.resolve(
                (s === marker && blocked) || s === c.selectors.signedIn || s === c.selectors.mode,
              ),
          };
          return locator;
        },
      };
      const context = { pages: () => [page] };
      const close = vi.fn(async () => {});
      h.connect.mockResolvedValue({ context: context as unknown as BrowserContext, close });
      h.lease.mockImplementationOnce(async () => {
        expect(await lockDevice(h.transport.serial)).toBeUndefined();
        blocked = true;
        return t;
      });
      await expect(h.visit()).rejects.toThrow(failure);
      await h.visit();
      expect(h.identify).toHaveBeenCalledTimes(2);
      expect(h.lease).toHaveBeenCalledTimes(1);
      expect(h.fail).toHaveBeenCalledExactlyOnceWith(t, "fail", {
        code: failure,
        phase: "open",
        sendState: "not_sent",
        clickObserved: false,
      });
      expect(h.probe).not.toHaveBeenCalled();
      expect(h.transport.adb).not.toHaveBeenCalled();
      expect(close).toHaveBeenCalledTimes(1);
      expect(await journal.read(b.bindingId)).toBeUndefined();
    },
  );
  it("rejects a changed installed version and requires the server to end the unsent attempt", async () => {
    const h = await fixture();
    const t = task();
    h.lease.mockImplementationOnce(async () => {
      h.transport.version = "10";
      return t;
    });
    h.fail.mockResolvedValueOnce({ disposition: "accepted" });
    await expect(h.visit()).rejects.toThrow("receipt_unverified");
    expect(h.fail).toHaveBeenCalledExactlyOnceWith(t, "fail", {
      code: "contract_invalid",
      phase: "open",
      sendState: "not_sent",
      clickObserved: false,
    });
    expect(h.start).not.toHaveBeenCalled();
    expect(h.connect).not.toHaveBeenCalled();
    expect((await readTiming(t)).finishedAt).toBeUndefined();
  });
  it("rejects a remapped transport after leasing without connecting to either device", async () => {
    const h = await fixture();
    const t = task();
    h.lease.mockImplementationOnce(async () => {
      h.transport.serial = randomUUID();
      h.setSnapshot(new Map([[h.transport.serial, "2"]]));
      return t;
    });
    await expect(h.visit()).rejects.toThrow("device_offline");
    expect(h.start).not.toHaveBeenCalled();
    expect(h.fail).toHaveBeenCalledExactlyOnceWith(t, "fail", {
      code: "device_offline",
      phase: "open",
      sendState: "not_sent",
      clickObserved: false,
    });
  });
  it.each(["before lease", "inside leased recheck"] as const)(
    "discards an identification crossing a topology change %s",
    async (stage) => {
      const h = await fixture();
      const t = task();
      if (stage === "inside leased recheck") h.identify.mockResolvedValueOnce({ ...h.transport });
      h.identify.mockImplementationOnce(async () => {
        h.setSnapshot(new Map([[h.transport.serial, "2"]]));
        return { ...h.transport };
      });
      h.lease.mockResolvedValueOnce(t);
      await expect(h.visit()).rejects.toThrow("device_offline");
      expect(h.lease).toHaveBeenCalledTimes(stage === "before lease" ? 0 : 1);
      expect(h.start).not.toHaveBeenCalled();
      expect(h.poll.serial()).toBeUndefined();
    },
  );
  it("never dispatches a foreign lease and never reports recovery-only work as unsent", async () => {
    const h = await fixture();
    const foreign = { ...task(), deviceId: "other" };
    h.lease.mockResolvedValueOnce(foreign);
    await expect(h.visit()).rejects.toThrow("lease_mismatch");
    expect(h.fail).not.toHaveBeenCalled();
    const recovery = { ...task(), recoveryOnly: true };
    h.lease.mockResolvedValueOnce(recovery);
    h.fail.mockResolvedValueOnce({ disposition: "accepted", attemptEnded: false });
    await expect(h.visit()).rejects.toThrow("send_unknown");
    expect(h.fail).toHaveBeenCalledExactlyOnceWith(recovery, "fail", {
      code: "send_unknown",
      phase: "open",
      sendState: "unknown",
      clickObserved: false,
    });
    expect(h.start).not.toHaveBeenCalled();
  });
  it("retains the original confirmed send when a recovery preflight fails", async () => {
    const h = await fixture();
    const original = task();
    const saved = { ...state(original), sent: true, clicked: true, intentAcknowledged: true };
    await journal.put(saved);
    const recovery = { ...original, recoveryOnly: true };
    h.lease.mockImplementationOnce(async () => {
      h.transport.version = "updated";
      return recovery;
    });
    h.fail.mockResolvedValueOnce({ disposition: "accepted", attemptEnded: false });
    await expect(h.visit()).rejects.toThrow("contract_invalid");
    expect(h.lease).toHaveBeenCalledExactlyOnceWith(h.device, h.binding, original);
    expect(h.fail).toHaveBeenCalledExactlyOnceWith(recovery, "fail", {
      code: "contract_invalid",
      phase: "open",
      sendState: "sent",
      clickObserved: true,
    });
    expect(await journal.read(b.bindingId)).toEqual(saved);
    expect(h.start).not.toHaveBeenCalled();
  });
  it("stages newly discovered bindings over the interval even long after startup", async () => {
    const h = await fixture();
    const now = vi.spyOn(Date, "now");
    now.mockReturnValue(0);
    h.poll.reconcile(h.options, h.device.bindings);
    now.mockReturnValue(2_000_000);
    const added = Array.from({ length: 3 }, () => ({ ...b, bindingId: randomUUID() }));
    h.device.bindings.push(...added);
    h.poll.reconcile(h.options, h.device.bindings);
    expect(added.filter((binding) => h.poll.due(h.options, h.device, binding))).toHaveLength(1);
    now.mockReturnValue(2_120_000);
    expect(added.filter((binding) => h.poll.due(h.options, h.device, binding))).toHaveLength(3);
  });
  it("retries an unacknowledged renewal before advancing its regular deadline", async () => {
    const h = await fixture();
    const now = vi.spyOn(Date, "now").mockReturnValue(0);
    const due = () => h.poll.due(h.options, h.device, h.binding);
    expect(due()).toBe(true);
    h.poll.renewalResult(h.options, h.binding, false);
    now.mockReturnValue(10_000);
    expect(due()).toBe(false);
    now.mockReturnValue(15_000);
    expect(due()).toBe(true);
    h.poll.renewalResult(h.options, h.binding, true);
    expect(due()).toBe(false);
    now.mockReturnValue(120_000);
    expect(due()).toBe(true);
  });
  it("leaves a sibling's pending send alone before inspecting or taking the device", async () => {
    const h = await fixture();
    const other = { ...h.binding, bindingId: randomUUID() };
    h.device.bindings.push(other);
    await journal.put(state({ ...task(), bindingId: other.bindingId }));
    await h.visit();
    expect(h.identify).not.toHaveBeenCalled();
    expect(h.lease).not.toHaveBeenCalled();
  });
});

it("requires a distinct same-origin conversation path for restart recovery", () => {
  for (const url of [
    entry,
    entry + "?account=123456789012",
    entry + "login",
    "https://example.com/chat/fixture-1234567890",
  ])
    expect(conversationHash(url, entry, hash(entry))).toBeUndefined();
  expect(conversationHash(chat, entry, hash(chat))).toBeUndefined();
  expect(conversationHash(chat, entry, hash(entry))).toBe(hash(chat));
});

const edge = "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const executablePath = existsSync(chromium.executablePath()) ? chromium.executablePath() : edge;
describe.skipIf(!existsSync(executablePath))("synthetic mobile page and at-most-once flow", () => {
  let browser: Browser, context: BrowserContext, page: Page;
  let documentHtml: string;
  const shell =
    "<span class=account>account</span><span class=mode>mode</span><textarea></textarea><button>send</button>";
  const response =
    '<div class=user>合成示例</div><div class=assistant><div class=body>独立完整回答</div><span class=done>done</span><span class=count aria-label="2 references">refs</span><a class=row data-url="https://example.org/">Title</a><span class=row>missing URL</span></div>';
  beforeAll(async () => {
    browser = await chromium.launch({ executablePath, headless: true });
  });
  afterAll(async () => {
    await browser?.close();
  });
  beforeEach(async () => {
    context = await browser.newContext();
    documentHtml = shell;
    await context.route("**/*", (route) =>
      route.fulfill({ contentType: "text/html; charset=utf-8", body: documentHtml }),
    );
    page = await context.newPage();
    await page.goto(entry);
  });
  afterEach(async () => {
    await context?.close();
  });
  it("preserves the raw editor text, including Slate blank paragraphs and trailing spaces", async () => {
    await page.setContent(
      "<div id=p contenteditable=true><p><br></p></div><div id=s contenteditable=true data-slate-editor=true><p data-slate-node=element><span data-slate-placeholder=true contenteditable=false>placeholder</span><span data-slate-zero-width=n>&#xfeff;</span></p></div>",
    );
    expect(await composerText(page.locator("#p"), "plain", true)).toBe("");
    await page.locator("#p").evaluate((el) => {
      el.textContent = "  ";
    });
    expect(await composerText(page.locator("#p"), "plain", true)).toBe("  ");
    expect(await composerText(page.locator("#s"), "slate")).toBe("");
    await page.locator("#s").evaluate((el) => {
      el.innerHTML =
        "<p data-slate-node=element><span data-slate-string>  甲</span></p><p data-slate-node=element><span data-slate-zero-width=n>&#xfeff;</span></p><p data-slate-node=element><span data-slate-string>乙 </span></p>";
    });
    expect(await composerText(page.locator("#s"), "slate")).toBe("  甲\n\n乙 ");
  });
  it("stops on a visible login or challenge while the signed-in marker is hydrating", async () => {
    for (const [marker, code] of [
      ["gate", "login_required"],
      ["challenge", "challenge_required"],
    ]) {
      await page.setContent('<div class="' + marker + '">gate</div>');
      await expect(waitForReadyPage(page, c)).rejects.toThrow(code);
    }
    await page.setContent(shell + response);
    await expect(prepare(page, c, "another")).rejects.toThrow("contract_invalid");
  });
  function runtime(t: Lease, diagnostics?: LocalDiagnostics, poll?: DevicePoll) {
    const api = new WebApi(config, "fake-key"),
      events: string[] = [];
    const mock = vi.spyOn(api, "task").mockImplementation(async (_task, action) => {
      events.push(action);
      if (action === "intent") expect((await journal.read(b.bindingId))?.intent).toBe(true);
      if (action === "heartbeat") return { disposition: "accepted", leaseUntil: t.leaseUntil };
      if (action === "results") {
        const s = await journal.read(b.bindingId);
        return {
          disposition: "accepted",
          originalDisposition: "accepted",
          idempotencyKey: s!.idempotencyKey,
          checkId: t.checkId,
          resultHash: resultHash(deliveryBody(s!.answer!)),
        };
      }
      return { disposition: "accepted" };
    });
    return {
      events,
      mock,
      run: (s?: State, signal = new AbortController().signal) =>
        runLease(
          { api, config, journal, diagnostics, poll },
          d,
          b,
          {
            serial: "synthetic",
            version: "9",
            adb: async () => "mCurrentFocus=Window{00 u0 com.android.browser/.Browser}",
          },
          { context, close: async () => {} },
          c,
          t,
          s,
          signal,
        ),
    };
  }
  it("keeps an observed blocker stopped when its failure report loses the connection", async () => {
    const poll = new DevicePoll();
    const r = runtime(task(), undefined, poll);
    await page.setContent(shell + "<div class=challenge>synthetic</div>");
    r.mock.mockRejectedValue(new WebApiError(503));
    await expect(r.run()).rejects.toThrow("node_request_failed");
    expect(poll.isBlocked(b)).toBe(true);
    expect(r.mock).toHaveBeenCalledWith(
      expect.anything(),
      "fail",
      expect.objectContaining({ code: "challenge_required", sendState: "not_sent" }),
    );
  });
  it.each([false, true])(
    "leases the next question on the same binding after archiving a rejected result (W2=%s)",
    async (enabled) => {
      const first = task(),
        second = task();
      second.promptText = "第二条合成提问";
      second.promptSha256 = hash(second.promptText);
      const binding = { ...b, contract: join(spool, "contract.json") };
      await writeFile(binding.contract, JSON.stringify(c));
      const clicks: string[] = [];
      await page.exposeFunction("observeClick", (question: string) => clicks.push(question));
      documentHtml =
        shell +
        `<script>document.querySelector("button").onclick = () => {
      const question = document.querySelector("textarea").value;
      observeClick(question);
      document.body.insertAdjacentHTML("beforeend", ${JSON.stringify(response)});
      document.querySelector(".user").textContent = question;
      document.querySelector(".body").textContent = "回答：" + question;
    };</script>`;
      const serial = randomUUID();
      const transports = new Map([[serial, "1"]]);
      const switches = {
        ...config,
        idleLeaseFirst: enabled,
        periodicProbes: enabled,
        pacedIdlePolling: enabled,
        cacheIdleIdentity: enabled,
      };
      const identify = vi.spyOn(deviceTransport, "identify").mockResolvedValue({
        serial,
        version: "9",
        adb: async () => "mCurrentFocus=Window{00 u0 com.android.browser/.Browser}",
      });
      const start = vi.spyOn(deviceTransport, "startBrowserIfStopped").mockResolvedValue();
      const connect = vi
        .spyOn(deviceTransport, "connectDevice")
        .mockResolvedValue({ context, close: async () => {} });
      try {
        const api = new WebApi(switches, "synthetic");
        const probe = vi.spyOn(api, "probe").mockResolvedValue({ disposition: "accepted" });
        const lease = vi
          .spyOn(api, "lease")
          .mockResolvedValueOnce(first)
          .mockResolvedValueOnce(second);
        const keys = new Map<string, string>();
        const action = vi.spyOn(api, "task").mockImplementation(async (t, kind, payload) => {
          if (kind === "heartbeat") return { disposition: "accepted", leaseUntil: t.leaseUntil };
          if (kind === "fail") return { disposition: "accepted", attemptEnded: true };
          if (kind !== "results") return { disposition: "accepted" };
          const saved = await journal.read(binding.bindingId);
          expect(saved?.task.checkId).toBe(t.checkId);
          expect(payload).toMatchObject({
            idempotencyKey: saved!.idempotencyKey,
            answerText: "回答：" + t.promptText,
          });
          keys.set(t.checkId, saved!.idempotencyKey);
          if (t.checkId === first.checkId) throw new WebApiError(400, "INVALID_RESULT");
          return {
            disposition: "accepted",
            originalDisposition: "accepted",
            checkId: t.checkId,
            idempotencyKey: saved!.idempotencyKey,
            resultHash: resultHash(deliveryBody(saved!.answer!)),
          };
        });
        const cycle = enabled
          ? new DevicePoll({ snapshot: () => transports, close: () => {} })
          : undefined;
        const poll = () =>
          bindingStep(
            { config: switches, journal, api, poll: cycle },
            d,
            binding,
            new AbortController().signal,
          );
        await poll();
        expect(action).toHaveBeenCalledWith(first, "fail", {
          code: "result_rejected",
          phase: "upload",
          sendState: "sent",
          clickObserved: true,
        });
        expect(await journal.read(binding.bindingId)).toBeUndefined();
        const archived = `${binding.bindingId}.${first.taskId}.${first.leaseVersion}.web.enc`;
        expect(await readdir(join(spool, "review"))).toEqual([archived]);
        await poll();
        expect(lease.mock.calls).toEqual([
          [d, binding, undefined],
          [d, binding, undefined],
        ]);
        expect(
          action.mock.calls.filter(([, kind]) => kind === "results").map(([t]) => t.checkId),
        ).toEqual([first.checkId, second.checkId]);
        expect(new Set(keys.values()).size).toBe(2);
        expect(clicks).toEqual([first.promptText, second.promptText]);
        expect(probe).toHaveBeenCalledTimes(enabled ? 0 : 2);
        // The W2 task path opens the browser only after the lease. The legacy path opens it to probe first.
        for (const [index, connectOrder] of connect.mock.invocationCallOrder.entries()) {
          const leaseOrder = lease.mock.invocationCallOrder[index]!;
          expect(leaseOrder < connectOrder).toBe(enabled);
        }
        expect(connect).toHaveBeenCalledTimes(2);
        expect(await journal.read(binding.bindingId)).toBeUndefined();
        expect(await readdir(join(spool, "review"))).toEqual([archived]);
      } finally {
        connect.mockRestore();
        start.mockRestore();
        identify.mockRestore();
      }
    },
    20_000,
  );
  it("captures an authorized failure only on the bound synthetic page and sends no image or path to the API", async () => {
    const t = task(),
      diag = new LocalDiagnostics(spool, config.nodeId, key, true),
      r = runtime(t, diag);
    await page.setContent(shell + "<div class=gate>login</div>");
    await expect(r.run()).rejects.toThrow("login_required");
    const names = await readdir(diag.directory);
    expect(names).toHaveLength(1);
    const bytes = await readFile(join(diag.directory, names[0]!));
    expect(bytes.subarray(0, 8)).toEqual(Buffer.from("89504e470d0a1a0a", "hex"));
    expect(r.events).toEqual(["fail"]);
    expect(r.mock.mock.calls[0]?.[2]).toEqual({
      code: "login_required",
      phase: "open",
      clickObserved: false,
      sendState: "not_sent",
    });
  });
  it("reports a browser that closes before intent without invalidating the page contract", async () => {
    const t = task(),
      r = runtime(t);
    vi.spyOn(page, "goto").mockRejectedValueOnce(
      new Error("Target page, context or browser has been closed"),
    );
    await expect(r.run()).rejects.toThrow("closed");
    expect(r.events).toEqual(["fail"]);
    expect(r.mock.mock.calls[0]?.[2]).toMatchObject({
      code: "browser_unavailable",
      sendState: "not_sent",
      clickObserved: false,
    });
  });
  it("expands only the answer-scoped control and scrolls its body before stable readback", async () => {
    await page.setContent(
      shell +
        '<button class=expand onclick="throw Error()">outside</button><div class=user>合成示例</div><div class=assistant><button class=expand onclick="this.hidden=true; document.querySelector(\'.tail\').hidden=false">expand</button><div class=body style="height:25px;overflow:auto"><p>开头</p><p class=tail hidden>结尾</p></div><span class=done>done</span></div>',
    );
    const result = await readAnswer(
      page,
      {
        ...c,
        answerWaitSeconds: 10,
        scrollAnswer: true,
        selectors: { ...c.selectors, expandAnswer: ".expand" },
      },
      task(),
      async () => {},
      new AbortController().signal,
    );
    expect(result.answerText).toContain("结尾");
    expect(await page.locator(".body").evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
  });
  it.each(["unrelated", "collapsed", "nested", "controlled", "closed"] as const)(
    "attributes the %s sources panel to the current answer before reading its evidence",
    async (kind) => {
      const trusted = ["nested", "controlled", "closed"].includes(kind);
      const panel = (id: string, hidden = false) =>
        `<aside class="sources" id="${id}" ${hidden ? "hidden" : ""}><a class="row" data-url="https://example.org/${id}">${id}</a><span class="query">${id}</span></aside>`;
      const external = {
        unrelated: panel("prior"),
        collapsed: panel("prior"),
        nested: panel("prior"),
        controlled: panel("prior") + panel("current"),
        closed: panel("current", true),
      }[kind];
      const attributes =
        kind === "controlled"
          ? 'aria-expanded="true" aria-controls="current"'
          : kind === "collapsed"
            ? 'aria-expanded="false" aria-controls="prior"'
            : "";
      await page.setContent(
        shell +
          '<div class="user">合成示例</div><div class="assistant"><span class="body">本轮正文</span>' +
          '<span class="done">完成</span><span class="count" aria-label="1 reference">来源</span>' +
          `<button class="toggle" ${attributes} onclick="this.dataset.clicked='yes';document.getElementById('current').hidden=false">来源</button>` +
          (kind === "nested" ? panel("current") : "") +
          "</div>" +
          external,
      );
      const result = await readAnswer(
        page,
        {
          ...c,
          selectors: {
            ...c.selectors,
            sourcesToggle: ".toggle",
            sourceContainer: ".sources",
            searchQueries: ".query",
          },
        },
        task(),
        async () => {},
        new AbortController().signal,
      );
      expect(result).toEqual({
        answerText: "本轮正文",
        reportedCitationCount: 1,
        sourceStatus: trusted ? "complete" : "unreadable",
        citations: trusted ? [{ url: "https://example.org/current", title: "current" }] : [],
        ...(trusted ? { searchQueries: ["current"] } : {}),
      });
      expect(await page.locator(".toggle").getAttribute("data-clicked")).toBe(
        kind === "closed" ? "yes" : null,
      );
    },
  );
  it("stops at the earlier of the reviewed time limit and execution deadline", async () => {
    await page.setContent(
      shell + "<div class=user>合成示例</div><span class=stream>writing</span>",
    );
    const t = task(),
      signal = new AbortController().signal;
    await expect(
      readAnswer(page, { ...c, answerWaitSeconds: 1 }, t, async () => {}, signal),
    ).rejects.toThrow("answer_incomplete");
    t.executionDeadlineAt = new Date(Date.now() + 100).toISOString();
    await expect(
      readAnswer(page, { ...c, answerWaitSeconds: 3600 }, t, async () => {}, signal),
    ).rejects.toThrow("answer_incomplete");
  });
  it("records intent before the one click, reports click, and retains partial source evidence", async () => {
    const t = task(),
      r = runtime(t);
    let clicks = 0;
    await page.exposeFunction("observeClick", () => {
      expect(r.events).toContain("intent");
      clicks++;
    });
    documentHtml =
      shell +
      '<script>document.querySelector("button").onclick=()=>{observeClick(); history.pushState({}, "", "/chat/fixture-1234567890");document.body.insertAdjacentHTML("beforeend",' +
      JSON.stringify(response) +
      ")};</script>";
    await r.run();
    expect(clicks).toBe(1);
    expect(r.events).toEqual(["intent", "heartbeat", "sent", "results"]);
    expect(r.mock.mock.calls.find((call) => call[1] === "heartbeat")?.[2]).toMatchObject({
      clickObserved: true,
    });
    expect(r.mock.mock.calls.find((call) => call[1] === "results")?.[2]).toMatchObject({
      sourceStatus: "partial",
      reportedCitationCount: 2,
      citations: [{ url: "https://example.org/", title: "Title", position: 1 }],
    });
    expect(await journal.read(b.bindingId)).toBeUndefined();
    const timing = await readTiming(t);
    const keys = [
      "leasedAt",
      "intentAt",
      "sentAt",
      "completedAt",
      "sourcesReadAt",
      "receiptAt",
      "finishedAt",
    ];
    expect(Object.keys(timing).sort()).toEqual(
      ["taskId", "leaseVersion", "platformCode", ...keys].sort(),
    );
    const instants = keys.map((k) => Date.parse(timing[k]));
    expect(instants.every(Number.isFinite)).toBe(true);
    expect(instants).toEqual([...instants].sort((a, b) => a - b));
    const result = r.mock.mock.calls.find((call) => call[1] === "results")![2];
    expect(result?.completedAt).toBe(timing.sourcesReadAt);
    for (const key of [
      "leasedAt",
      "intentAt",
      "sentAt",
      "sourcesReadAt",
      "receiptAt",
      "finishedAt",
    ]) {
      expect(result).not.toHaveProperty(key);
    }
  });
  it("ends an unsent attempt when the intent request fails before reaching the API", async () => {
    const t = task(),
      r = runtime(t);
    r.mock.mockImplementation(async (_task, action) => {
      if (action === "intent") throw new WebApiError(503);
      return { disposition: "accepted", attemptEnded: true };
    });
    await expect(r.run()).rejects.toThrow("node_request_failed");
    expect(await readTiming(t)).toEqual({
      taskId: t.taskId,
      leaseVersion: 1,
      platformCode: "kimi",
      leasedAt: expect.any(String),
      intentAt: expect.any(String),
      finishedAt: expect.any(String),
    });
    expect(r.mock.mock.calls.map(([, action]) => action)).toEqual(["intent", "fail"]);
    expect(r.mock.mock.calls[1]?.[2]).toMatchObject({
      phase: "send",
      sendState: "not_sent",
      clickObserved: false,
    });
    expect(await journal.read(b.bindingId)).toBeUndefined();
    expect(await page.locator(".user").count()).toBe(0);
  });
  it("rejects a changed target with a matching prompt but no previously bound conversation", async () => {
    const t = task();
    t.recoveryOnly = true;
    const s = state(t);
    await page.setContent(shell + response);
    const r = runtime(t);
    await expect(r.run(s)).rejects.toThrow("send_unknown");
    expect(r.events).toEqual(["fail"]);
  });
  it.each(["missing", "different entry", "different conversation"])(
    "rejects same-target recovery with %s URL evidence even when the prompt matches",
    async (evidence) => {
      const t = task();
      t.recoveryOnly = true;
      const s = state(t);
      s.targetId = await ownedTarget(page);
      if (evidence !== "missing") s.initialUrlHash = hash(chat);
      if (evidence === "different conversation") {
        s.initialUrlHash = hash(entry);
        s.conversationHash = hash(chat);
      }
      await page.setContent(shell + response);
      const r = runtime(t);
      await expect(r.run(s)).rejects.toThrow("send_unknown");
      expect(r.events).toEqual(["fail"]);
    },
  );
  it.each([
    ["temporary HTTP failure", () => new Response(null, { status: 503 })],
    ["missing disposition", () => Response.json({})],
  ] as const)("delivers the answer after a sent %s with a single click", async (_cause, reply) => {
    const t = task();
    const r = runtime(t);
    const real = new WebApi(config, "synthetic-token");
    const stub = r.mock.getMockImplementation()!;
    const fetch = vi
      .spyOn(globalThis, "fetch")
      .mockResolvedValueOnce(reply())
      .mockResolvedValueOnce(Response.json({ disposition: "duplicate" }));
    let clicks = 0;
    try {
      await page.exposeFunction("observeClick", () => ++clicks);
      documentHtml =
        shell +
        '<script>document.querySelector("button").onclick=()=>{observeClick();document.body.insertAdjacentHTML("beforeend",' +
        JSON.stringify(response) +
        ")}</script>";
      r.mock.mockImplementation(async (...args) => {
        if (args[1] !== "sent") return stub(...args);
        expect((await journal.read(b.bindingId))?.sent).toBe(true);
        r.events.push("sent");
        return real.task(...args);
      });
      await r.run();
      expect(clicks).toBe(1);
      expect(r.events).toEqual(["intent", "heartbeat", "sent", "sent", "results"]);
      expect(await journal.read(b.bindingId)).toBeUndefined();
    } finally {
      fetch.mockRestore();
    }
  });
  it("resumes an interrupted send on the original tab and entry without clicking again", async () => {
    const t = task();
    const r = runtime(t);
    const controller = new AbortController();
    const mock = r.mock.getMockImplementation()!;
    let clicks = 0;
    await page.exposeFunction("observeClick", () => ++clicks);
    documentHtml =
      shell +
      '<script>document.querySelector("button").onclick=()=>{observeClick();document.body.insertAdjacentHTML("beforeend",' +
      JSON.stringify(response) +
      ")}</script>";
    r.mock.mockImplementation(async (...args) => {
      if (args[1] === "sent") {
        controller.abort(new Error("process stopping"));
        throw controller.signal.reason;
      }
      return mock(...args);
    });
    await expect(r.run(undefined, controller.signal)).rejects.toThrow("process stopping");
    const saved = await journal.read(b.bindingId);
    expect(saved).toMatchObject({ sent: true, clicked: true, initialUrlHash: hash(entry) });
    expect(r.events).not.toContain("fail");
    const recovery = runtime({ ...t, recoveryOnly: true });
    await recovery.run(saved);
    expect(recovery.events).toEqual(["sent", "results"]);
    expect(clicks).toBe(1);
    expect(await journal.read(b.bindingId)).toBeUndefined();
  });
  it("refuses a different live conversation after the original turn is confirmed", async () => {
    const t = task(),
      r = runtime(t),
      stub = r.mock.getMockImplementation()!;
    documentHtml =
      shell +
      '<script>document.querySelector("button").onclick=()=>{history.pushState({}, "", "/chat/fixture-1234567890");document.body.insertAdjacentHTML("beforeend",' +
      JSON.stringify(response) +
      ")};</script>";
    r.mock.mockImplementation(async (...args) => {
      const ack = await stub(...args);
      if (args[1] === "sent") {
        await page.evaluate(
          'history.pushState({}, "", "/chat/different-123456789");document.querySelector(".body").textContent="旧回答"',
        );
      }
      return ack;
    });
    await expect(r.run()).rejects.toThrow("send_unknown");
    expect(r.events).toEqual(["intent", "heartbeat", "sent", "fail"]);
    expect((await journal.read(b.bindingId))?.conversationHash).toBe(hash(chat));
  });
  it("does not confirm a prompt observed across a navigation or bind the new location", async () => {
    const t = task(),
      r = runtime(t);
    documentHtml =
      shell +
      '<script>document.querySelector("button").onclick=()=>document.body.insertAdjacentHTML("beforeend",' +
      JSON.stringify(response) +
      ")</script>";
    const locator = Object.getPrototypeOf(page.locator(".user")) as Locator;
    const original = locator.innerText;
    const read = vi.spyOn(locator, "innerText").mockImplementation(async function (
      this: Locator,
      ...args
    ) {
      const observed = await original.call(this, ...args);
      if (observed === t.promptText)
        await page.evaluate('history.pushState({}, "", "/chat/unrelated-1234567890")');
      return observed;
    });
    try {
      await expect(r.run()).rejects.toThrow("send_unknown");
      expect(r.events).toEqual(["intent", "heartbeat", "fail"]);
      const saved = await journal.read(b.bindingId);
      expect(saved?.sent).toBe(false);
      expect(saved?.conversationHash).toBeUndefined();
    } finally {
      read.mockRestore();
    }
  });
  it.each(["temporary failure", "incomplete reply"])(
    "keeps reading after one heartbeat %s and renews on the next pulse",
    async (cause) => {
      const t = task(),
        r = runtime(t),
        stub = r.mock.getMockImplementation()!;
      documentHtml =
        shell +
        '<script>document.querySelector("button").onclick=()=>document.body.insertAdjacentHTML("beforeend",' +
        JSON.stringify(response) +
        ")</script>";
      let beats = 0;
      vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
      try {
        r.mock.mockImplementation(async (...args) => {
          if (args[1] === "heartbeat" && ++beats === 1) {
            r.events.push("heartbeat");
            if (cause === "temporary failure") throw new WebApiError(503);
            return { disposition: "accepted" };
          }
          if (args[1] === "sent") await vi.advanceTimersByTimeAsync(15_000);
          return stub(...args);
        });
        await r.run();
        expect(beats).toBe(2);
        expect(r.events.at(-1)).toBe("results");
        expect(r.events).not.toContain("fail");
      } finally {
        vi.useRealTimers();
      }
    },
  );
  it("captures a completed answer while the sent acknowledgement is still unavailable", async () => {
    const t = task(),
      r = runtime(t),
      stub = r.mock.getMockImplementation()!;
    t.recoveryOnly = true;
    const s = state(t);
    s.targetId = await ownedTarget(page);
    s.initialUrlHash = hash(page.url());
    await page.setContent(shell + response);
    r.mock.mockImplementation(async (...args) => {
      if (args[1] !== "sent") return stub(...args);
      r.events.push("sent");
      const signal = args[3]!;
      return new Promise((_, reject) =>
        signal.addEventListener("abort", () => reject(signal.reason), { once: true }),
      );
    });
    await r.run(s);
    expect(r.events).toEqual(["sent", "results"]);
    expect(await journal.read(b.bindingId)).toBeUndefined();
  });
  it("stops after a definitive sent rejection and keeps the confirmed turn for recovery", async () => {
    const t = task(),
      r = runtime(t),
      stub = r.mock.getMockImplementation()!;
    t.recoveryOnly = true;
    const s = state(t);
    s.targetId = await ownedTarget(page);
    s.initialUrlHash = hash(page.url());
    await page.setContent(shell + response);
    r.mock.mockImplementation(async (...args) => {
      if (args[1] !== "sent") return stub(...args);
      r.events.push("sent");
      throw new WebApiError(403);
    });
    await expect(r.run(s)).rejects.toThrow();
    expect(r.events).toEqual(["sent"]);
    expect(await journal.read(b.bindingId)).toMatchObject({
      sent: true,
      task: { checkId: t.checkId },
    });
  });
  it("preserves an answer when the short lease expires during final source extraction", async () => {
    const t = task();
    t.leaseUntil = new Date(Date.now() + 20_000).toISOString();
    t.recoveryOnly = true;
    const s = state(t);
    s.initialUrlHash = hash(page.url());
    s.targetId = await ownedTarget(page);
    await page.setContent(shell + response);
    const locator = Object.getPrototypeOf(page.locator(".row")) as Locator;
    const original = locator.getAttribute;
    const clock = vi.spyOn(Date, "now"),
      read = vi.spyOn(locator, "getAttribute").mockImplementation(async function (
        this: Locator,
        ...args
      ) {
        const value = await original.call(this, ...args);
        if (args[0] === "data-url") clock.mockReturnValue(Date.parse(t.leaseUntil) + 1);
        return value;
      });
    try {
      const r = runtime(t);
      await r.run(s);
      expect(Date.now()).toBeGreaterThan(Date.parse(t.leaseUntil));
      expect(r.events).toEqual(["sent", "results"]);
    } finally {
      read.mockRestore();
      clock.mockRestore();
    }
  });
  it("sends the journal's original task and version on a recovery lease", async () => {
    const api = new WebApi(config, "fake-key");
    const post = vi.spyOn(api, "post").mockResolvedValue({ task: null });
    const original = task();
    await api.lease(d, b, original);
    expect(post).toHaveBeenCalledWith(
      "leases",
      expect.objectContaining({
        recoveryTaskId: original.taskId,
        recoveryLeaseVersion: original.leaseVersion,
      }),
    );
  });
  it.each([true, false])(
    "clears the journal only for a confirmed ended attempt (%s)",
    async (attemptEnded) => {
      const t = task();
      t.recoveryOnly = true;
      const s = state(t);
      s.sent = true;
      s.targetId = await ownedTarget(page);
      s.initialUrlHash = hash(page.url());
      await journal.put(s);
      await page.setContent(shell + '<div class="gate">login</div>');
      const r = runtime(t);
      r.mock.mockImplementation(async (_task, action) => {
        expect(action).toBe("fail");
        return { disposition: "accepted", attemptEnded };
      });
      await expect(r.run(s)).rejects.toThrow("login_required");
      expect(!!(await journal.read(b.bindingId))).toBe(!attemptEnded);
    },
  );
  it("reads the sole matching restored conversation without another click or intent", async () => {
    const t = task();
    t.recoveryOnly = true;
    const s = state(t);
    s.initialUrlHash = hash(entry);
    s.conversationHash = hash(chat);
    s.clicked = true;
    documentHtml = shell + response;
    await page.goto(chat);
    expect(await ownedTarget(page)).not.toBe(s.targetId);
    const r = runtime(t);
    await r.run(s);
    expect(r.events).toEqual(["sent", "results"]);
  });
});
