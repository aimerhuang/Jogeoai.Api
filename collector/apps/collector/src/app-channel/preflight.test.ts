import { describe, expect, it } from "vitest";
import { parseBindings, resolveBindings } from "./bindings.ts";
import type { ContractSource } from "./contract.ts";
import { AppChannelError } from "./failure.ts";
import { PREFLIGHT_VERSION_TTL_MS, createPreflight } from "./preflight.ts";
import { bindingsFixture } from "./test-fixtures.ts";

const binding = resolveBindings(parseBindings(bindingsFixture()))[0]!;
const signal = new AbortController().signal;

function world() {
  const state = {
    clock: 0,
    stamp: 1 as number | null,
    installed: "15.7.0" as string | null | Error,
    contractError: undefined as Error | undefined,
    reads: [] as { deviceId: string; pkg: string; serial?: string }[],
    verified: [] as { installedAppVersion: string; deviceLocale: string }[],
  };
  const preflight = createPreflight({
    inspector: {
      async installedAppVersion(deviceId, pkg, serial) {
        state.reads.push({ deviceId, pkg, serial });
        if (state.installed instanceof Error) throw state.installed;
        return state.installed;
      },
    },
    contracts: {
      async verified(_binding, facts) {
        state.verified.push({
          installedAppVersion: facts.installedAppVersion,
          deviceLocale: facts.deviceLocale,
        });
        if (state.contractError) throw state.contractError;
        return {} as Awaited<ReturnType<ContractSource["verified"]>>;
      },
    },
    contractStamp: async () => state.stamp,
    monotonicNow: () => state.clock,
  });
  return { state, preflight };
}

describe("wait-mode preflight", () => {
  it("does not trust a version from the previous transport or an unreadable contract", async () => {
    const { state, preflight } = world();
    await preflight(binding, "old", signal);
    await preflight(binding, "replacement", signal);
    state.stamp = null;
    await preflight(binding, "replacement", signal);
    await preflight(binding, "replacement", signal);
    expect(state.reads.map((r) => r.serial)).toEqual([
      "old",
      "replacement",
      "replacement",
      "replacement",
    ]);
  });
  it("reads the installed version once per ten minutes and checks the contract every time", async () => {
    const { state, preflight } = world();
    expect(await preflight(binding, "emulator-5556", signal)).toEqual({ ok: true });
    expect(state.reads).toEqual([
      { deviceId: binding.device.id, pkg: binding.package, serial: "emulator-5556" },
    ]);
    state.clock = PREFLIGHT_VERSION_TTL_MS - 1;
    expect(await preflight(binding, "emulator-5556", signal)).toEqual({ ok: true });
    expect(state.reads).toHaveLength(1);
    expect(state.verified).toEqual(
      Array(2).fill({ installedAppVersion: "15.7.0", deviceLocale: binding.device.locale }),
    );
    // Expiry alone touches nothing; the next check reads the device again.
    state.clock = PREFLIGHT_VERSION_TTL_MS;
    expect(state.reads).toHaveLength(1);
    await preflight(binding, "emulator-5556", signal);
    expect(state.reads).toHaveLength(2);
  });
  it("reads the version again after the contract file changed, a failure, or the device went offline", async () => {
    const { state, preflight } = world();
    await preflight(binding, "s", signal);
    state.stamp = 2;
    await preflight(binding, "s", signal);
    expect(state.reads).toHaveLength(2);

    state.contractError = new AppChannelError("app_contract_unverified", "pre_send");
    expect(await preflight(binding, "s", signal)).toEqual({
      ok: false,
      code: "app_contract_unverified",
    });
    state.contractError = undefined;
    await preflight(binding, "s", signal);
    expect(state.reads).toHaveLength(3);

    preflight.forget?.(binding.device.id);
    await preflight(binding, "s", signal);
    expect(state.reads).toHaveLength(4);
  });
  it("classifies a missing App and an offline device as prepare does", async () => {
    const { state, preflight } = world();
    state.installed = null;
    expect(await preflight(binding, "s", signal)).toEqual({
      ok: false,
      code: "app_contract_unverified",
    });
    state.installed = new AppChannelError("device_offline");
    expect(await preflight(binding, "s", signal)).toEqual({ ok: false, code: "device_offline" });
    expect(state.verified).toEqual([]);
    // Anything that is not a classified failure is not swallowed.
    state.installed = new Error("unexpected");
    await expect(preflight(binding, "s", signal)).rejects.toThrow("unexpected");
  });
});
