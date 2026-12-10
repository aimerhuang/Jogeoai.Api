import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { RuntimeIntervals } from "../runtime-intervals.ts";
import { WebApi, WebApiError, type HeartbeatResult } from "./api.ts";
import { configSchema, resolveConfig, type Config } from "./contracts.ts";
import type { DeviceObservation } from "./device.ts";
import { declaredSites, webHeartbeat, WebRuntime } from "./heartbeat.ts";

let dir: string;
const identity = { api: "https://collector.example.org/", nodeId: "t-node-a" };
const reviewedAt = "2026-11-02T08:00:00.000Z";
const contract = (platformCode: string, version: string) =>
  JSON.stringify({
    platformCode,
    version,
    reviewedAt,
    browserVersion: "120.0",
    selectors: {
      signedIn: ".a",
      login: ".l",
      challenge: ".c",
      rateLimited: ".r",
      mode: ".m",
      composer: "textarea",
      send: ".s",
      user: ".u",
      assistant: ".x",
      body: ".b",
      complete: ".d",
      generating: ".g",
    },
  });
const device = (deviceId: string, index: number, extra: Record<string, unknown> = {}) => ({
  deviceId,
  index,
  instanceUuid: `10000000-0000-4000-8000-00000000000${index}`,
  browserPackage: "com.android.browser",
  ...extra,
});
let config: Config;
const runtime = () => new WebRuntime(new RuntimeIntervals(() => {}));
const answer = (extra: Partial<HeartbeatResult> = {}): HeartbeatResult => ({
  serverTime: "2026-12-10T00:00:00.000Z",
  runtime: { heartbeatIntervalSeconds: 60, webProbeIntervalSeconds: 120 },
  ignoredDevices: [],
  webProtocol: 2,
  ignoredSites: [],
  ...extra,
});

beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "android-web-heartbeat-"));
  await writeFile(join(dir, "doubao.json"), contract("doubao", "doubao-m3"));
  await writeFile(join(dir, "kimi.json"), contract("kimi", "kimi-m7"));
  // Unreadable and mislabelled contracts are left out of the declaration.
  await writeFile(join(dir, "qwen.json"), "{");
  await writeFile(join(dir, "ernie.json"), contract("kimi", "wrong-file"));
  config = resolveConfig(
    configSchema.parse({
      adb: "adb",
      ldconsole: "ldconsole",
      vmRoot: "vms",
      spool: "spool",
      contractDir: dir,
      devices: [
        device("ai01", 1),
        device("ai02", 2, {
          sites: [
            { platform: "doubao", accountLabel: "  豆包-01 " },
            { platform: "deepseek", accountLabel: "deepseek-01" },
          ],
        }),
        device("ai03", 3, {
          bindings: [
            {
              bindingId: "00000000-0000-4000-8000-000000000031",
              platformCode: "kimi",
              contract: join(dir, "kimi.json"),
            },
          ],
        }),
      ],
    }),
    identity,
  );
  vi.spyOn(console, "warn").mockImplementation(() => {});
});
afterEach(async () => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  await rm(dir, { recursive: true, force: true });
});

const observations: Record<string, DeviceObservation> = {
  ai01: { state: "ready", androidVersion: "9", browserVersion: "120.0" },
  ai02: { state: "booting" },
};
const observe = vi.fn(async (_c: unknown, d: { index: number }) => {
  const seen = observations["ai0" + d.index];
  if (!seen) throw new Error("adb hung");
  return seen;
});

it("declares every device's sites with the intervals in use, with or without bindings", async () => {
  const heartbeat = vi.fn<(body: Record<string, unknown>) => Promise<HeartbeatResult>>(async () =>
    answer({ runtime: { heartbeatIntervalSeconds: 30, webProbeIntervalSeconds: 180 } }),
  );
  const rt = runtime();
  await webHeartbeat(config, { heartbeat }, rt, { observe, log: () => {} }).beat();
  expect(heartbeat).toHaveBeenCalledOnce();
  const body = heartbeat.mock.calls[0]![0];
  expect(body).toEqual({
    collectorBuildRevision: "android-browser-v1",
    webProtocol: 2,
    terminal: {
      runId: expect.stringMatching(/^[\da-f-]{36}$/u),
      uptimeSeconds: 0,
      heartbeatIntervalSeconds: 60,
      webProbeIntervalSeconds: 120,
    },
    devices: [
      {
        deviceId: "ai01",
        state: "ready",
        observedAgeSeconds: 0,
        androidVersion: "9",
        // No `sites`: every platform with a readable contract of its own platform.
        sites: [
          {
            platformCode: "doubao",
            browserPackage: "com.android.browser",
            browserVersion: "120.0",
            contractVersion: "doubao-m3",
            contractReviewedAt: reviewedAt,
          },
          {
            platformCode: "kimi",
            browserPackage: "com.android.browser",
            browserVersion: "120.0",
            contractVersion: "kimi-m7",
            contractReviewedAt: reviewedAt,
          },
        ],
      },
      {
        deviceId: "ai02",
        state: "booting",
        observedAgeSeconds: 0,
        // Only the declared ones, the account label trimmed; deepseek has no contract file.
        sites: [
          {
            platformCode: "doubao",
            accountLabel: "豆包-01",
            browserPackage: "com.android.browser",
            contractVersion: "doubao-m3",
            contractReviewedAt: reviewedAt,
          },
        ],
      },
      {
        // An observation that failed is reported, not dropped.
        deviceId: "ai03",
        state: "adb_unavailable",
        observedAgeSeconds: 0,
        sites: [
          {
            platformCode: "kimi",
            browserPackage: "com.android.browser",
            contractVersion: "kimi-m7",
            contractReviewedAt: reviewedAt,
          },
        ],
      },
    ],
  });
  expect([rt.intervals.heartbeatMs, rt.intervals.webProbeMs, rt.protocol, rt.shared]).toEqual([
    30_000,
    180_000,
    2,
    true,
  ]);
});

it("lists the sites of configured bindings and of the contract directory", () => {
  expect(declaredSites(config, config.devices[0]!).map((s) => s.platform)).toEqual([
    "doubao",
    "ernie",
    "kimi",
    "qwen",
    "deepseek",
    "zhipu_qingyan",
    "tencent_yuanbao",
  ]);
  expect(declaredSites(config, config.devices[2]!)).toEqual([
    { platform: "kimi", contract: join(dir, "kimi.json") },
  ]);
  expect(declaredSites({}, config.devices[0]!)).toEqual([]);
});

it("declares nothing while the control plane answers protocol 1, and declares again once it answers 2", async () => {
  const log: Record<string, unknown>[] = [];
  const heartbeat = vi
    .fn<(body: Record<string, unknown>) => Promise<HeartbeatResult>>()
    .mockResolvedValueOnce(answer({ webProtocol: undefined }))
    .mockResolvedValueOnce(answer({ webProtocol: 2 }))
    .mockResolvedValueOnce(answer({ webProtocol: 2 }));
  const rt = runtime();
  const node = webHeartbeat(config, { heartbeat }, rt, { observe, log: (l) => log.push(l) });
  await node.beat();
  expect(rt.protocol).toBe(1);
  expect(rt.shared).toBe(false);
  await node.beat();
  const second = heartbeat.mock.calls[1]![0] as { devices: object[] };
  expect(second).not.toHaveProperty("webProtocol");
  expect(second.devices.every((d) => !("sites" in d))).toBe(true);
  await node.beat();
  const third = heartbeat.mock.calls[2]![0] as { webProtocol: number; devices: object[] };
  expect(third.webProtocol).toBe(2);
  expect(third.devices.every((d) => "sites" in d)).toBe(true);
  expect(log).toEqual([
    { event: "android_web_protocol", protocol: 1 },
    { event: "android_web_protocol", protocol: 2 },
  ]);
});

it("logs each refused device and site when it first appears", async () => {
  const log: Record<string, unknown>[] = [];
  const refused = answer({
    ignoredDevices: [{ deviceId: "ai03", code: "device_limit_exceeded" }],
    ignoredSites: [{ deviceId: "ai01", platformCode: "kimi", reason: "platform_unsupported" }],
  });
  const heartbeat = vi
    .fn<() => Promise<HeartbeatResult>>()
    .mockResolvedValueOnce(refused)
    .mockResolvedValueOnce(refused)
    .mockResolvedValueOnce(answer())
    .mockResolvedValueOnce(refused);
  const node = webHeartbeat(config, { heartbeat }, runtime(), { observe, log: (l) => log.push(l) });
  for (let i = 0; i < 4; i++) await node.beat();
  const refusals = log.filter((l) => l.event !== "android_web_protocol");
  expect(refusals).toEqual(
    Array(2)
      .fill([
        { event: "android_web_device_ignored", device: "ai03", code: "device_limit_exceeded" },
        {
          event: "android_web_site_ignored",
          device: "ai01",
          platform: "kimi",
          reason: "platform_unsupported",
        },
      ])
      .flat(),
  );
});

it("beats at the current interval, survives a failure and stops for good on an API without the route", async () => {
  const log: Record<string, unknown>[] = [];
  const waits: number[] = [];
  const heartbeat = vi
    .fn<() => Promise<HeartbeatResult>>()
    .mockResolvedValueOnce(
      answer({ runtime: { heartbeatIntervalSeconds: 30, webProbeIntervalSeconds: 120 } }),
    )
    .mockRejectedValueOnce(new WebApiError(503))
    .mockRejectedValueOnce(new WebApiError(404));
  const node = webHeartbeat(config, { heartbeat }, runtime(), {
    observe,
    log: (l) => log.push(l),
    sleep: async (ms) => {
      waits.push(ms);
    },
  });
  // The loop ends by itself once the API turned out not to have the heartbeat.
  await node.loop(new AbortController().signal);
  expect(waits).toEqual([60_000, 30_000, 30_000]);
  expect(node.unsupported).toBe(true);
  await node.beat();
  expect(heartbeat).toHaveBeenCalledTimes(3);
  expect(log).toContainEqual({ event: "android_web_heartbeat_unsupported" });
  expect(vi.mocked(console.warn).mock.calls).toEqual([
    [JSON.stringify({ event: "android_web_heartbeat_failed", status: 503 })],
  ]);
});

it("posts the heartbeat with the node's token and reads a sparse answer", async () => {
  const request = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          serverTime: "2026-12-10T00:00:00.000Z",
          runtime: { heartbeatIntervalSeconds: 45, webProbeIntervalSeconds: 120 },
          ignoredDevices: [],
          future: true,
        }),
      ),
    )
    .mockResolvedValueOnce(new Response("", { status: 404 }));
  vi.stubGlobal("fetch", request);
  const api = new WebApi(config, "synthetic-token");
  const result = await api.heartbeat({ collectorBuildRevision: "r" });
  expect(result.webProtocol).toBeUndefined();
  expect(result.runtime).toEqual({ heartbeatIntervalSeconds: 45, webProbeIntervalSeconds: 120 });
  const [url, init] = request.mock.calls[0]!;
  expect(String(url)).toBe(
    "https://collector.example.org/internal/collector/android-web/heartbeat",
  );
  expect(init).toMatchObject({
    method: "POST",
    headers: { Authorization: "Bearer synthetic-token" },
  });
  expect(JSON.parse(String(init!.body))).toEqual({
    nodeId: "t-node-a",
    collectorBuildRevision: "r",
  });
  await expect(api.heartbeat({})).rejects.toMatchObject({ status: 404 });
});
