import type * as ChildProcess from "node:child_process";
import type * as Fs from "node:fs/promises";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { configSchema, resolveConfig } from "./contracts.ts";
import { connectReadyDevice, IdleDeviceIdentity, observeDevice } from "./device.ts";

const commands = vi.hoisted(() =>
  vi.fn<(file: string, args: string[]) => Promise<{ stdout: string }>>(),
);
const connect = vi.hoisted(() => vi.fn());
vi.mock("playwright", () => ({ chromium: { connectOverCDP: connect } }));
vi.mock("node:child_process", async (original) => ({
  ...(await original<typeof ChildProcess>()),
  execFile: Object.assign(
    () => {
      throw new Error("unexpected raw command");
    },
    {
      [Symbol.for("nodejs.util.promisify.custom")]: commands,
    },
  ),
}));
const vbox = vi.hoisted(() =>
  vi.fn(async () => '<Machine uuid="{10000000-0000-4000-8000-000000000001}"/>'),
);
vi.mock("node:fs/promises", async (original) => ({
  ...(await original<typeof Fs>()),
  readFile: vbox,
}));

const file = {
  vmRoot: "fixture",
  adb: "fixture-adb",
  ldconsole: "fixture-console",
  spool: "fixture-spool",
  contractDir: "fixture-contracts",
  devices: [
    {
      deviceId: "fixture-vm",
      index: 2,
      instanceUuid: "10000000-0000-4000-8000-000000000001",
      browserPackage: "com.android.browser",
    },
  ],
};
const settings = [
  "idleLeaseFirst",
  "periodicProbes",
  "pacedIdlePolling",
  "cacheIdleIdentity",
] as const;

describe("opening the reviewed browser for a renewal", () => {
  const device = resolveConfig(configSchema.parse(file), {
    api: "http://localhost/",
    nodeId: "fixture",
  }).devices[0]!;
  const pkg = device.browserPackage;
  const pid = ["shell", "pidof", pkg];
  const ps = ["shell", "ps", "-A", "-o", "NAME"];
  const sockets = ["shell", "cat", "/proc/net/unix"];
  const forward = ["forward", "tcp:0", "localabstract:webview_devtools_remote_123"];
  const remove = ["forward", "--remove", "tcp:9876"];
  const adb = vi.fn<(...args: string[]) => Promise<string>>();
  const identity = { serial: "emulator-5554", version: "1", adb };

  beforeEach(() => {
    connect.mockReset().mockResolvedValue({ contexts: () => [{}], close: vi.fn() });
    adb.mockReset().mockImplementation(async (...args) => {
      if (args.join(" ") === pid.join(" ")) return "123";
      if (args.join(" ") === ps.join(" ")) return "NAME\n" + pkg;
      if (args.join(" ") === sockets.join(" ")) return "socket @webview_devtools_remote_123";
      if (args.join(" ") === forward.join(" ")) return "9876";
      if (args.join(" ") === remove.join(" ")) return "";
      throw new Error("unexpected fixture command");
    });
  });

  it("checks and connects the running PID without a process listing, then removes the forward", async () => {
    const session = await connectReadyDevice(identity, device);
    await session.close();
    expect(adb.mock.calls).toEqual([pid, sockets, forward, remove]);
    expect(connect).toHaveBeenCalledExactlyOnceWith("http://127.0.0.1:9876", {
      noDefaults: true,
      timeout: 5000,
    });
  });

  it.each(["", "invalid", "123 456", new Error("device_offline")])(
    "uses the existing startup check before resolving an inconclusive PID again (%s)",
    async (first) => {
      if (first instanceof Error) adb.mockRejectedValueOnce(first);
      else adb.mockResolvedValueOnce(first);
      const session = await connectReadyDevice(identity, device);
      await session.close();
      expect(adb.mock.calls).toEqual([pid, ps, pid, sockets, forward, remove]);
    },
  );

  it("starts only the configured package after confirming the browser stopped", async () => {
    adb
      .mockResolvedValueOnce("")
      .mockResolvedValueOnce("NAME\nother.browser")
      .mockResolvedValueOnce("");
    const session = await connectReadyDevice(identity, device);
    await session.close();
    const launch = [
      "shell",
      "am",
      "start",
      "-a",
      "android.intent.action.MAIN",
      "-c",
      "android.intent.category.LAUNCHER",
      "-p",
      pkg,
    ];
    expect(adb.mock.calls).toEqual([pid, ps, launch, pid, sockets, pid, sockets, forward, remove]);
  });

  it("rejects another process's socket and removes its own forward on a CDP failure", async () => {
    // Neither is a contract that no longer fits: the page could not be read this time.
    adb.mockResolvedValueOnce("456");
    await expect(connectReadyDevice(identity, device)).rejects.toThrow("page_unreadable");
    expect(adb.mock.calls).toEqual([pid, sockets]);
    expect(connect).not.toHaveBeenCalled();
    adb.mockClear();
    connect.mockRejectedValueOnce(new Error("fixture disconnected"));
    await expect(connectReadyDevice(identity, device)).rejects.toThrow("page_unreadable");
    expect(adb.mock.calls).toEqual([pid, sockets, forward, remove]);
  });
});

it("defaults to the old behaviour and validates independent idle options", () => {
  const defaults = configSchema.parse(file);
  expect(defaults.probeIntervalSeconds).toBe(120);
  for (const setting of settings) {
    expect(defaults[setting]).toBe(false);
    const enabled = configSchema.parse({ ...file, [setting]: true });
    for (const other of settings) expect(enabled[other]).toBe(other === setting);
    expect(configSchema.safeParse({ ...file, [setting]: "on" }).success).toBe(false);
  }
  for (const interval of [0, 1.5, 301])
    expect(configSchema.safeParse({ ...file, probeIntervalSeconds: interval }).success).toBe(false);
  for (const interval of [1, 120, 300])
    expect(
      configSchema.parse({ ...file, probeIntervalSeconds: interval }).probeIntervalSeconds,
    ).toBe(interval);
});

describe("idle VM identity observations", () => {
  const config = resolveConfig(configSchema.parse(file), {
    api: "http://localhost/",
    nodeId: "fixture",
  });
  const device = config.devices[0]!;
  let serial: string;
  let version: string;
  let failing: string | undefined;
  const consoleCalls = () =>
    commands.mock.calls.filter(([file]) => file === config.ldconsole).length;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"], now: new Date("2026-12-08T00:00:00Z") });
    serial = "emulator-5554";
    version = "1.0";
    failing = undefined;
    commands.mockImplementation(async (file, args) => {
      const command = file === config.ldconsole ? "ldconsole" : args.slice(2).join(" ");
      if (command === failing) throw new Error("synthetic command failure");
      switch (command) {
        case "ldconsole":
          return { stdout: serial };
        case "get-state":
          return { stdout: "device" };
        case "shell getprop sys.boot_completed":
          return { stdout: "1" };
        case "shell dumpsys package com.android.browser":
          return { stdout: "versionName=" + version };
        default:
          throw new Error("unexpected fixture command");
      }
    });
  });
  afterEach(() => {
    commands.mockReset();
    vi.useRealTimers();
  });

  it("caches idle inspections and always reads the installed version on a fresh inspection", async () => {
    const cache = new IdleDeviceIdentity();
    const first = await cache.forIdle(config, device);
    version = "2.0";
    vi.advanceTimersByTime(119_999);
    expect(cache.peek()).toBe(serial);
    expect(await cache.forIdle(config, device)).toBe(first);
    expect(consoleCalls()).toBe(1);
    expect((await cache.fresh(config, device)).version).toBe("2.0");
    vi.advanceTimersByTime(120_000);
    expect(cache.peek()).toBeUndefined();
    expect((await cache.forIdle(config, device)).version).toBe("2.0");
    expect(consoleCalls()).toBe(3);
  });

  it.each(["ldconsole", "get-state", "shell dumpsys package com.android.browser"])(
    "invalidates the last idle observation when identifying through %s fails",
    async (command) => {
      const cache = new IdleDeviceIdentity();
      await cache.fresh(config, device);
      failing = command;
      await expect(cache.fresh(config, device)).rejects.toThrow("device_offline");
      expect(cache.peek()).toBeUndefined();
      failing = undefined;
      await cache.forIdle(config, device);
      expect(consoleCalls()).toBe(3);
    },
  );

  it("invalidates on an adb failure after identification, including best-effort cleanup", async () => {
    const cache = new IdleDeviceIdentity();
    const first = await cache.forIdle(config, device);
    await first.adb("forward", "--remove", "tcp:9876").catch(() => {});
    expect(cache.peek()).toBeUndefined();
    await cache.forIdle(config, device);
    expect(consoleCalls()).toBe(2);
  });

  it("discards a changed serial and confirms it with another identification on the next visit", async () => {
    const cache = new IdleDeviceIdentity();
    const old = await cache.fresh(config, device);
    serial = "emulator-5556";
    expect((await cache.fresh(config, device)).serial).toBe(serial);
    expect(cache.peek()).toBeUndefined();
    expect((await cache.forIdle(config, device)).serial).toBe(serial);
    await expect(old.adb("forward", "--remove", "tcp:9876")).rejects.toThrow("device_offline");
    expect(cache.peek()).toBe(serial);
    expect(consoleCalls()).toBe(3);
  });

  it("does not publish an inspection invalidated in flight", async () => {
    const cache = new IdleDeviceIdentity();
    const pending = cache.fresh(config, device);
    cache.invalidate();
    await pending;
    expect(cache.peek()).toBeUndefined();
    await cache.forIdle(config, device);
    expect(consoleCalls()).toBe(2);
  });
});

describe("observing a device for the online heartbeat", () => {
  const device = resolveConfig(configSchema.parse(file), {
    api: "http://localhost/",
    nodeId: "fixture",
  }).devices[0]!;
  // Answers by command; `undefined` makes the command fail.
  const answer = (replies: Record<string, string | undefined>) =>
    commands.mockImplementation(async (_file, args) => {
      const key = args.slice(args[0] === "-s" ? 2 : 0).join(" ");
      const reply = Object.hasOwn(replies, key) ? replies[key] : "";
      if (reply === undefined) throw new Error("command failed");
      return { stdout: reply };
    });
  const serial = "adb --index 2 --command get-serialno";
  afterEach(() => {
    commands.mockReset();
    vbox.mockClear();
  });

  it("reads a ready device's Android and browser versions without touching its pages", async () => {
    answer({
      [serial]: "emulator-5556",
      "get-state": "device",
      "shell getprop sys.boot_completed": "1",
      "shell getprop ro.build.version.release": "9",
      "shell dumpsys package com.android.browser": "  versionName=120.0.6099\n",
    });
    expect(await observeDevice(file, device)).toEqual({
      state: "ready",
      androidVersion: "9",
      browserVersion: "120.0.6099",
    });
    const run = commands.mock.calls.map(([, args]) => args.join(" "));
    expect(run.every((line) => !/\b(?:am|input|forward)\b/u.test(line))).toBe(true);
  });

  it.each([
    ["no emulator at the index", { [serial]: "" }, "not_running"],
    ["a console that does not answer", { [serial]: undefined }, "adb_unavailable"],
    [
      "adb that does not answer",
      { [serial]: "emulator-5556", "get-state": undefined },
      "adb_unavailable",
    ],
    [
      "Android still starting",
      { [serial]: "emulator-5556", "get-state": "device", "shell getprop sys.boot_completed": "" },
      "booting",
    ],
  ] as const)("reports %s", async (_name, replies, state) => {
    answer(replies);
    expect(await observeDevice(file, device)).toEqual({ state });
  });

  it("tells a missing VM from another VM at the same index", async () => {
    vbox.mockRejectedValueOnce(new Error("ENOENT"));
    expect(await observeDevice(file, device)).toEqual({ state: "not_running" });
    vbox.mockResolvedValueOnce('<Machine uuid="{20000000-0000-4000-8000-000000000009}"/>');
    expect(await observeDevice(file, device)).toEqual({ state: "ambiguous" });
    expect(commands).not.toHaveBeenCalled();
  });
});

describe("declaring sites in the configuration", () => {
  const withSites = (sites: unknown) =>
    configSchema.safeParse({ ...file, devices: [{ ...file.devices[0], sites }] });

  it("accepts an account label per site, trimmed, and a device that declares none", () => {
    const parsed = withSites([
      { platform: "doubao", accountLabel: "  豆包-01 " },
      { platform: "kimi" },
    ]);
    expect(parsed.success && parsed.data.devices[0]!.sites).toEqual([
      { platform: "doubao", accountLabel: "豆包-01" },
      { platform: "kimi" },
    ]);
    expect(withSites([]).success).toBe(true);
  });

  it.each([
    ["the reserved auto: prefix", [{ platform: "doubao", accountLabel: " AUTO:node/ai01" }]],
    ["a control character", [{ platform: "doubao", accountLabel: "a\u0007b" }]],
    ["a blank label", [{ platform: "doubao", accountLabel: "   " }]],
    ["a label over 128 characters", [{ platform: "doubao", accountLabel: "x".repeat(129) }]],
    ["an unknown platform", [{ platform: "chatgpt" }]],
    ["a platform declared twice", [{ platform: "kimi" }, { platform: "kimi", accountLabel: "k" }]],
    ["an unknown member", [{ platform: "kimi", account: "k" }]],
  ])("refuses %s", (_name, sites) => {
    expect(withSites(sites).success).toBe(false);
  });
});
