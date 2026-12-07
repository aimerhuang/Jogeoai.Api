import { join } from "node:path";
import { randomUUID } from "node:crypto";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { WebApi, WebApiError } from "./api.ts";
import { configSchema, resolveConfig, type NodeBinding } from "./contracts.ts";
import type { State } from "./journal.ts";
import { bindingSync, dueBindings } from "./node.ts";

const declared = {
  bindingId: randomUUID(),
  tenantId: randomUUID(),
  siteId: randomUUID(),
  platformCode: "deepseek" as const,
  contract: "D:/collector-private/contracts/deepseek.json",
};
const fileConfig = {
  adb: "unused",
  ldconsole: "unused",
  vmRoot: "unused",
  spool: "unused",
  contractDir: "contracts",
  devices: [
    {
      deviceId: "ai03",
      index: 2,
      instanceUuid: "10000000-0000-4000-8000-000000000001",
      browserPackage: "com.android.browser",
    },
    {
      deviceId: "ai04",
      index: 3,
      instanceUuid: "10000000-0000-4000-8000-000000000002",
      browserPackage: "com.android.browser",
      bindings: [declared],
    },
  ],
};
const identity = { api: "https://collector.example.org/", nodeId: "t-node-a" };
const remote = (deviceId: string, platformCode: string, enabled = true): NodeBinding => ({
  bindingId: randomUUID(),
  tenantId: randomUUID(),
  siteId: randomUUID(),
  deviceId,
  platformCode,
  enabled,
});

beforeEach(() => {
  vi.useFakeTimers();
  vi.spyOn(console, "log").mockImplementation(() => {});
  vi.spyOn(console, "warn").mockImplementation(() => {});
});
afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it("lets a host configuration leave out the identity and the bindings", () => {
  const parsed = configSchema.parse(fileConfig);
  expect(parsed.api).toBeUndefined();
  expect(parsed.nodeId).toBeUndefined();
  // A device without bindings needs to know where its reviewed contracts are.
  expect(configSchema.safeParse({ ...fileConfig, contractDir: undefined }).success).toBe(false);
  expect(
    configSchema.safeParse({
      ...fileConfig,
      contractDir: undefined,
      devices: [fileConfig.devices[1]],
    }).success,
  ).toBe(true);
  expect(
    configSchema.safeParse({ ...fileConfig, devices: [{ ...fileConfig.devices[0], bindings: [] }] })
      .success,
  ).toBe(false);

  const config = resolveConfig(parsed, identity);
  expect(config).toMatchObject(identity);
  expect(config.devices.map((d) => [d.synced, d.bindings.length])).toEqual([
    [true, 0],
    [false, 1],
  ]);
});

it("gives a device without declared bindings the ones registered for it", async () => {
  const config = resolveConfig(configSchema.parse(fileConfig), identity);
  const kimi = remote("ai03", "kimi"),
    paused = remote("ai03", "qwen", false);
  const bindings = vi.fn(() =>
    Promise.resolve([
      kimi,
      paused,
      remote("ai03", "future_platform"),
      remote("ai04", "kimi"),
      remote("ai09", "kimi"),
    ]),
  );
  const sync = bindingSync(config, { bindings });
  await Promise.all([sync(), sync()]);
  expect(bindings).toHaveBeenCalledTimes(1);
  expect(config.devices[0]!.bindings).toEqual([
    {
      bindingId: kimi.bindingId,
      tenantId: kimi.tenantId,
      siteId: kimi.siteId,
      platformCode: "kimi",
      contract: join("contracts", "kimi.json"),
      enabled: true,
    },
    expect.objectContaining({ bindingId: paused.bindingId, platformCode: "qwen", enabled: false }),
  ]);
  // Declared bindings are the operator's: the control plane's list does not replace them.
  expect(config.devices[1]!.bindings).toEqual([declared]);
  const events = vi.mocked(console.log).mock.calls.map(([line]) => JSON.parse(line as string));
  expect(events).toEqual(
    expect.arrayContaining([
      { device: "ai09", event: "android_web_device_undeclared" },
      { platform: "future_platform", event: "android_web_platform_unsupported" },
      { device: "ai03", event: "android_web_bindings", enabled: 1, paused: 1 },
    ]),
  );

  // Read again a minute later; an unchanged answer is not logged twice.
  await sync();
  expect(bindings).toHaveBeenCalledTimes(1);
  vi.advanceTimersByTime(60_000);
  await sync();
  expect(bindings).toHaveBeenCalledTimes(2);
  expect(vi.mocked(console.log)).toHaveBeenCalledTimes(events.length);
});

it("keeps the last bindings while the control plane cannot be read, and asks again sooner", async () => {
  const config = resolveConfig(configSchema.parse(fileConfig), identity);
  const kimi = remote("ai03", "kimi");
  const bindings = vi
    .fn<() => Promise<NodeBinding[]>>()
    .mockResolvedValueOnce([kimi])
    .mockRejectedValueOnce(new WebApiError(401))
    .mockResolvedValueOnce([]);
  const sync = bindingSync(config, { bindings });
  await sync();
  vi.advanceTimersByTime(60_000);
  await sync();
  expect(config.devices[0]!.bindings.map((b) => b.bindingId)).toEqual([kimi.bindingId]);
  expect(vi.mocked(console.warn).mock.calls).toEqual([
    [JSON.stringify({ event: "android_web_bindings_unavailable", status: 401 })],
  ]);
  vi.advanceTimersByTime(14_999);
  await sync();
  expect(bindings).toHaveBeenCalledTimes(2);
  vi.advanceTimersByTime(1);
  await sync();
  expect(config.devices[0]!.bindings).toEqual([]);
});

it("never asks when every device declares its bindings", async () => {
  const config = resolveConfig(
    configSchema.parse({ ...fileConfig, devices: [fileConfig.devices[1]] }),
    identity,
  );
  const bindings = vi.fn(() => Promise.resolve([]));
  await bindingSync(config, { bindings })();
  expect(bindings).not.toHaveBeenCalled();
});

it("visits a paused binding only while it still holds a task", async () => {
  const [active, paused, holding, unreadable] = (["kimi", "qwen", "doubao", "ernie"] as const).map(
    (platformCode, i) => ({ ...declared, bindingId: randomUUID(), platformCode, enabled: i === 0 }),
  );
  const device = {
    ...resolveConfig(configSchema.parse(fileConfig), identity).devices[0]!,
    bindings: [declared, active!, paused!, holding!, unreadable!],
  };
  const read = vi.fn((bindingId: string) =>
    bindingId === holding!.bindingId
      ? Promise.resolve({} as State)
      : bindingId === unreadable!.bindingId
        ? Promise.reject(new Error("identity_mismatch"))
        : Promise.resolve(undefined),
  );
  expect((await dueBindings(device, { read })).map((b) => b.bindingId)).toEqual([
    declared.bindingId,
    active!.bindingId,
    holding!.bindingId,
    unreadable!.bindingId,
  ]);
});

it("reads the node's bindings with its token and reports an API without the route", async () => {
  const config = resolveConfig(configSchema.parse(fileConfig), identity);
  const kimi = remote("ai03", "kimi");
  const request = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      new Response(JSON.stringify({ bindings: [{ ...kimi, contractVersion: "kimi-v3" }] })),
    )
    .mockResolvedValueOnce(new Response("", { status: 404 }))
    .mockRejectedValueOnce(new Error("offline"));
  vi.stubGlobal("fetch", request);
  const api = new WebApi(config, "synthetic-token");
  expect(await api.bindings()).toEqual([kimi]);
  const [url, init] = request.mock.calls[0]!;
  expect(String(url)).toBe("https://collector.example.org/internal/collector/android-web/bindings");
  expect(init).toMatchObject({
    redirect: "error",
    headers: { Authorization: "Bearer synthetic-token" },
  });
  expect(init!.method).toBeUndefined();
  await expect(api.bindings()).rejects.toMatchObject({ status: 404, retryable: false });
  await expect(api.bindings()).rejects.toMatchObject({ status: undefined, retryable: true });
});
