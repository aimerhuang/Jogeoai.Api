import type { AppPlatformCode } from "@aivc/contracts";
import type { ResolvedBinding } from "./bindings.ts";
import type { ContractSource } from "./contract.ts";
import type { DeviceInspector } from "./devices.ts";
import { AppChannelError, type AppFailureCode } from "./failure.ts";

// Wait mode (task 12-12-app-idle-dispatch-collector, design §4): before a hinted binding is
// leased, the checks the adapter's `prepare` makes for a leased task that need no App session —
// installed version and contract — with the same calls, so that a binding that would fail them is
// paused locally instead of taking a lease. Never opens an App, reads a screen or the clipboard.

export type PreflightResult = { ok: true } | { ok: false; code: AppFailureCode };
export interface Preflight {
  (binding: ResolvedBinding, serial: string, signal: AbortSignal): Promise<PreflightResult>;
  // The device was found offline: what was learnt about it is dropped.
  forget?(deviceId: string): void;
}

// How long an installed version read from the device is trusted.
export const PREFLIGHT_VERSION_TTL_MS = 10 * 60_000;

export interface PreflightParts {
  inspector: Pick<DeviceInspector, "installedAppVersion">;
  contracts: Pick<ContractSource, "verified">;
  // Modification time of the platform's contract file; null when it cannot be read. A change
  // drops the cached versions of that platform's bindings.
  contractStamp: (platformCode: AppPlatformCode) => Promise<number | null>;
  now?: () => Date;
  monotonicNow?: () => number;
}

export function createPreflight(parts: PreflightParts): Preflight {
  const now = parts.now ?? (() => new Date());
  const monotonicNow = parts.monotonicNow ?? (() => performance.now());
  // `${deviceId}\0${package}` -> version, when it was read, and the contract's stamp then.
  const versions = new Map<
    string,
    { version: string; serial: string; at: number; stamp: number | null }
  >();
  const failed = (error: unknown): PreflightResult => {
    if (!(error instanceof AppChannelError)) throw error;
    return { ok: false, code: error.code };
  };
  const preflight: Preflight = async (binding, serial) => {
    const key = `${binding.device.id}\u0000${binding.package}`;
    const stamp = await parts.contractStamp(binding.platformCode as AppPlatformCode);
    let cached = versions.get(key);
    // An expired entry is only read again when a hint needs it.
    if (
      cached &&
      (cached.serial !== serial ||
        stamp === null ||
        monotonicNow() - cached.at >= PREFLIGHT_VERSION_TTL_MS ||
        cached.stamp !== stamp)
    )
      cached = undefined;
    if (!cached) {
      versions.delete(key);
      let installed: string | null;
      try {
        installed = await parts.inspector.installedAppVersion(
          binding.device.id,
          binding.package,
          serial,
        );
      } catch (error) {
        return failed(error);
      }
      // As `prepare`: an App that is not installed has no usable contract.
      if (!installed || !binding.enabled) return { ok: false, code: "app_contract_unverified" };
      cached = { version: installed, serial, at: monotonicNow(), stamp };
      versions.set(key, cached);
    }
    try {
      await parts.contracts.verified(binding, {
        installedAppVersion: cached.version,
        // The declared locale: the adapter checks the device's own before the attempt.
        deviceLocale: binding.device.locale,
        now: now(),
      });
    } catch (error) {
      versions.delete(key);
      return failed(error);
    }
    return { ok: true };
  };
  preflight.forget = (deviceId) => {
    for (const key of versions.keys())
      if (key.startsWith(`${deviceId}\u0000`)) versions.delete(key);
  };
  return preflight;
}
