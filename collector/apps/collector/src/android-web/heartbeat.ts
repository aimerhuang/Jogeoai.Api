import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { randomUUID } from "node:crypto";
import { setTimeout as wait } from "node:timers/promises";
import type { RuntimeIntervals } from "../runtime-intervals.ts";
import { WebApiError, type WebApi } from "./api.ts";
import {
  contractSchema,
  sites as entries,
  WEB_PROTOCOL,
  type Config,
  type Contract,
  type Device,
  type SiteDeclaration,
} from "./contracts.ts";
import { observeDevice, type DeviceObservation } from "./device.ts";
import { WEB_BUILD_REVISION } from "./receipt.ts";

// The web node's online heartbeat (`POST /internal/collector/android-web/heartbeat`). It keeps the
// terminal and its emulators online in the control plane whether or not they have bindings, reports
// the intervals in use and receives the current ones. Under web protocol 2 it also declares every
// site of every device, from which the control plane registers the bindings all brands share.

type Log = (line: Record<string, unknown>) => void;
type Platform = keyof typeof entries;
const MAX_DEVICES = 64;
const log: Log = (line) => console.log(JSON.stringify(line));

// What the node knows of the control plane, shared by the heartbeat and the device loops.
export class WebRuntime {
  // The web protocol of the last heartbeat answer; undefined before the first one, and for good
  // on an API without the heartbeat.
  protocol?: number;
  constructor(readonly intervals: RuntimeIntervals) {}
  // Shared bindings, site declarations and the `page_unreadable` probe state.
  get shared() {
    return (this.protocol ?? 1) >= WEB_PROTOCOL;
  }
}

export type DeclaredSite = SiteDeclaration & { contract: string };
// The sites a device declares: those of its configuration, else the platforms of its configured
// bindings, else every platform with a contract file in `contractDir`.
export function declaredSites(config: Pick<Config, "contractDir">, device: Device) {
  const configured = new Map(device.bindings.map((b) => [b.platformCode, b.contract]));
  const contract = (platform: Platform) =>
    configured.get(platform) ??
    (config.contractDir ? join(config.contractDir, platform + ".json") : undefined);
  const list: SiteDeclaration[] =
    device.sites ??
    (device.synced
      ? (Object.keys(entries) as Platform[]).map((platform) => ({ platform }))
      : [...configured.keys()].map((platform) => ({ platform })));
  return list.flatMap((site): DeclaredSite[] => {
    const path = contract(site.platform);
    return path ? [{ ...site, contract: path }] : [];
  });
}
async function reviewed(site: DeclaredSite): Promise<Contract | undefined> {
  try {
    const c = contractSchema.parse(JSON.parse(await readFile(site.contract, "utf8")));
    return c.platformCode === site.platform ? c : undefined;
  } catch {
    return undefined;
  }
}
// A site whose contract cannot be read is left out: the control plane then stops its binding.
async function siteBody(config: Config, device: Device, seen: DeviceObservation) {
  const body: Record<string, unknown>[] = [];
  for (const site of declaredSites(config, device)) {
    const c = await reviewed(site);
    if (!c) continue;
    body.push({
      platformCode: site.platform,
      ...(site.accountLabel ? { accountLabel: site.accountLabel } : {}),
      browserPackage: device.browserPackage,
      ...(seen.browserVersion ? { browserVersion: seen.browserVersion } : {}),
      contractVersion: c.version,
      contractReviewedAt: c.reviewedAt,
    });
  }
  return body;
}

export interface HeartbeatOptions {
  observe?: typeof observeDevice;
  log?: Log;
  sleep?: (ms: number, signal: AbortSignal) => Promise<unknown>;
}
export function webHeartbeat(
  config: Config,
  api: Pick<WebApi, "heartbeat">,
  runtime: WebRuntime,
  options: HeartbeatOptions = {},
) {
  const observe = options.observe ?? observeDevice;
  const write = options.log ?? log;
  const sleep =
    options.sleep ??
    ((ms: number, signal: AbortSignal) => wait(ms, undefined, { signal }).catch(() => {}));
  const runId = randomUUID();
  const startedAt = Date.now();
  let unsupported = false;
  let ignoredBefore = new Set<string>();
  if (config.devices.length > MAX_DEVICES)
    write({ event: "android_web_heartbeat_devices_truncated", devices: config.devices.length });

  const beat = async (signal?: AbortSignal) => {
    if (unsupported || signal?.aborted) return;
    // While the control plane answers protocol 1 nothing is declared: the heartbeat then reads as
    // protocol 1 and can never withdraw a binding. The next answer of 2 declares again.
    const declare = runtime.protocol === undefined || runtime.shared;
    const devices = await Promise.all(
      config.devices.slice(0, MAX_DEVICES).map(async (device) => {
        const seen = await observe(config, device).catch(
          (): DeviceObservation => ({ state: "adb_unavailable" }),
        );
        return {
          device,
          seen,
          observedAt: Date.now(),
          sites: declare ? await siteBody(config, device, seen) : undefined,
        };
      }),
    );
    const sentAt = Date.now();
    const body = {
      collectorBuildRevision: WEB_BUILD_REVISION,
      ...(declare ? { webProtocol: WEB_PROTOCOL } : {}),
      terminal: {
        runId,
        uptimeSeconds: Math.min(31_536_000, Math.floor((sentAt - startedAt) / 1000)),
        heartbeatIntervalSeconds: runtime.intervals.heartbeatSeconds,
        webProbeIntervalSeconds: runtime.intervals.webProbeSeconds,
      },
      devices: devices.map(({ device, seen, observedAt, sites }) => ({
        deviceId: device.deviceId,
        state: seen.state,
        observedAgeSeconds: Math.min(86_400, Math.max(0, Math.floor((sentAt - observedAt) / 1000))),
        ...(seen.androidVersion ? { androidVersion: seen.androidVersion } : {}),
        ...(sites ? { sites } : {}),
      })),
    };
    let result;
    try {
      result = await api.heartbeat(body, signal);
    } catch (error) {
      if (signal?.aborted) return;
      if (error instanceof WebApiError && error.status === 404) {
        // An API older than the heartbeat. Probes and leases go on; a restart tries again.
        unsupported = true;
        write({ event: "android_web_heartbeat_unsupported" });
        return;
      }
      console.warn(
        JSON.stringify({
          event: "android_web_heartbeat_failed",
          status: error instanceof WebApiError ? error.status : undefined,
        }),
      );
      return;
    }
    runtime.intervals.update(result.runtime, "heartbeat");
    const protocol = result.webProtocol ?? 1;
    if (protocol !== runtime.protocol) write({ event: "android_web_protocol", protocol });
    runtime.protocol = protocol;
    // Each refusal is logged when it first appears, not on every heartbeat.
    const ignored = new Set<string>();
    for (const item of result.ignoredDevices ?? []) {
      const key = JSON.stringify(["device", item.deviceId ?? null, item.code]);
      if (!ignoredBefore.has(key))
        write({ event: "android_web_device_ignored", device: item.deviceId, code: item.code });
      ignored.add(key);
    }
    for (const item of result.ignoredSites ?? []) {
      const key = JSON.stringify(["site", item.deviceId ?? null, item.platformCode, item.reason]);
      if (!ignoredBefore.has(key))
        write({
          event: "android_web_site_ignored",
          device: item.deviceId,
          platform: item.platformCode,
          reason: item.reason,
        });
      ignored.add(key);
    }
    ignoredBefore = ignored;
  };

  // The interval is read again for every wait, so a new one applies from the next heartbeat.
  const loop = async (signal: AbortSignal) => {
    while (!signal.aborted && !unsupported) {
      await sleep(runtime.intervals.heartbeatMs, signal);
      await beat(signal);
    }
  };
  return {
    beat,
    loop,
    get unsupported() {
      return unsupported;
    },
  };
}
