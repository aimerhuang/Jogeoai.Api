import { randomUUID } from "node:crypto";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readFile } from "node:fs/promises";
import type * as Fs from "node:fs/promises";
import { WebApi } from "./api.ts";
import type { Binding, Config, Device, Lease } from "./contracts.ts";
import { connectDevice, identify } from "./device.ts";
import type * as Devices from "./device.ts";
import { Journal } from "./journal.ts";
import { bindingStep } from "./node.ts";
import { RuntimeIntervals } from "../runtime-intervals.ts";
import { WebRuntime } from "./heartbeat.ts";

vi.mock("node:fs/promises", async (original) => ({
  ...(await original<typeof Fs>()),
  readFile: vi.fn(),
}));
vi.mock("./device.ts", async (original) => ({
  ...(await original<typeof Devices>()),
  identify: vi.fn(),
  startBrowserIfStopped: vi.fn(),
  connectDevice: vi.fn(),
}));

const binding: Binding = {
  bindingId: randomUUID(),
  tenantId: randomUUID(),
  siteId: randomUUID(),
  platformCode: "qwen",
  contract: "fixture",
};
const device: Device = {
  deviceId: "fixture",
  index: 0,
  instanceUuid: randomUUID(),
  browserPackage: "com.android.browser",
  bindings: [binding],
};
const config: Config = {
  api: "http://127.0.0.1/",
  nodeId: "fixture",
  adb: "",
  ldconsole: "",
  vmRoot: "",
  spool: "",
  devices: [device],
};
const api = new WebApi(config, "synthetic");
const journal = new Journal("", Buffer.alloc(32), config.nodeId);
const step = () =>
  bindingStep({ api, journal, config }, device, binding, new AbortController().signal);
const revision = "mobile-reviewed-v1";
const contract = JSON.stringify({
  platformCode: binding.platformCode,
  version: revision,
  reviewedAt: new Date().toISOString(),
  browserVersion: "9",
  selectors: {
    signedIn: ".account",
    login: ".login",
    challenge: ".challenge",
    rateLimited: ".limit",
    mode: ".mode",
    composer: "textarea",
    send: ".send",
    user: ".user",
    assistant: ".assistant",
    body: ".body",
    complete: ".done",
    generating: ".generating",
  },
});

describe("binding failure probes", () => {
  beforeEach(() => {
    vi.mocked(readFile).mockRejectedValue(new Error("missing file"));
    vi.spyOn(journal, "read").mockResolvedValue(undefined);
    vi.spyOn(api, "probe").mockResolvedValue({ disposition: "accepted" });
    vi.spyOn(api, "lease").mockResolvedValue(null);
  });
  afterEach(() => {
    expect(api.lease).not.toHaveBeenCalled();
    expect(vi.mocked(identify).mock.invocationCallOrder[0]).toBeLessThan(
      vi.mocked(readFile).mock.invocationCallOrder[0]!,
    );
    vi.restoreAllMocks();
    vi.resetAllMocks();
  });

  it.each(["device_offline", "identity_mismatch"])(
    "preserves %s when both identification and the contract fail",
    async (reason) => {
      vi.mocked(identify).mockRejectedValue(new Error(reason));
      await expect(step()).rejects.toThrow(reason);
      expect(api.probe).toHaveBeenCalledExactlyOnceWith(
        device,
        binding,
        "unknown",
        "unreviewed",
        reason,
      );
    },
  );

  it("reports an unreachable device with its available contract revision", async () => {
    vi.mocked(identify).mockRejectedValue(new Error("device_offline"));
    vi.mocked(readFile).mockResolvedValue(contract);
    await expect(step()).rejects.toThrow("device_offline");
    expect(api.probe).toHaveBeenCalledExactlyOnceWith(
      device,
      binding,
      "unknown",
      revision,
      "device_offline",
    );
  });

  it("uses the original journal revision if the contract is missing during recovery", async () => {
    const task: Lease = {
      taskId: randomUUID(),
      checkId: randomUUID(),
      runId: randomUUID(),
      promptId: randomUUID(),
      promptVersionId: randomUUID(),
      tenantId: binding.tenantId!,
      siteId: binding.siteId!,
      bindingId: binding.bindingId,
      deviceId: device.deviceId,
      browserPackage: device.browserPackage,
      platformCode: binding.platformCode,
      entryCode: "qwen.consumer_web",
      contractVersion: revision,
      leaseVersion: 1,
      leaseUntil: new Date().toISOString(),
      executionDeadlineAt: new Date().toISOString(),
      queueDeadlineAt: new Date().toISOString(),
      promptText: "fixture",
      promptSha256: "a".repeat(64),
      recoveryOnly: true,
    };
    vi.mocked(journal.read).mockResolvedValue({
      task,
      intent: true,
      sent: true,
      nodeId: config.nodeId,
      targetId: "fixture",
      idempotencyKey: randomUUID(),
    });
    vi.mocked(identify).mockRejectedValue(new Error("device_offline"));
    await expect(step()).rejects.toThrow("device_offline");
    expect(api.probe).toHaveBeenCalledExactlyOnceWith(
      device,
      binding,
      "unknown",
      revision,
      "device_offline",
    );
  });

  it("reports a bad contract with the identified browser version", async () => {
    vi.mocked(identify).mockResolvedValue({ serial: "emulator-5554", version: "9", adb: vi.fn() });
    vi.mocked(readFile).mockResolvedValue("{");
    await expect(step()).rejects.toThrow("contract_invalid");
    expect(api.probe).toHaveBeenCalledExactlyOnceWith(
      device,
      binding,
      "9",
      "unreviewed",
      "contract_invalid",
    );
  });

  it.each([
    [undefined, "contract_invalid"],
    [1, "contract_invalid"],
    [2, "page_unreadable"],
  ])(
    "reports a page it could not read to an API of web protocol %s as %s",
    async (protocol, state) => {
      const runtime = new WebRuntime(new RuntimeIntervals(() => {}));
      runtime.protocol = protocol;
      vi.mocked(identify).mockResolvedValue({
        serial: "emulator-" + (40000 + Math.floor(Math.random() * 9999)),
        version: "9",
        adb: vi.fn(),
      });
      vi.mocked(readFile).mockResolvedValue(contract);
      vi.mocked(connectDevice).mockRejectedValue(new Error("page_unreadable"));
      await expect(
        bindingStep(
          { api, journal, config, runtime },
          device,
          binding,
          new AbortController().signal,
        ),
      ).rejects.toThrow("page_unreadable");
      expect(api.probe).toHaveBeenCalledExactlyOnceWith(device, binding, "9", revision, state);
    },
  );

  it("preserves an unclassified local error without reporting physical or binding health", async () => {
    vi.mocked(identify).mockRejectedValue(new Error("local file permission error"));
    await expect(step()).rejects.toThrow("node_request_failed");
    expect(api.probe).not.toHaveBeenCalled();
  });
});
