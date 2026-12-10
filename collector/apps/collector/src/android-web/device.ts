import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { chromium, type Browser, type Page } from "playwright";
import { DEFAULT_PROBE_INTERVAL_SECONDS, type Config, type Device } from "./contracts.ts";
import { allowlistedEnvironment } from "../session-profile.ts";
import { sentTogether, together } from "../concurrent-reads.ts";
const exec = promisify(execFile);
export const isForeground = (page: Page) =>
  page.evaluate("document.visibilityState === 'visible'") as Promise<boolean>;
// The pages of `pages` the WebView is showing, in their original order.
export async function foregroundPages(pages: Page[]) {
  if (pages[0] && sentTogether(pages[0])) {
    const visible = await Promise.all(pages.map(isForeground));
    return pages.filter((_, index) => visible[index]);
  }
  const shown: Page[] = [];
  for (const page of pages) if (await isForeground(page)) shown.push(page);
  return shown;
}
const LAUNCHER = ["-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER"];
export const amStart = (id: Identity, browserPackage: string, ...intent: string[]) =>
  id.adb("shell", "am", "start", ...intent, "-p", browserPackage);
async function run(file: string, args: string[]) {
  try {
    return (
      await exec(file, args, {
        windowsHide: true,
        env: allowlistedEnvironment(),
        timeout: 10_000,
        maxBuffer: 2 * 1024 * 1024,
        encoding: "utf8",
      })
    ).stdout.trim();
  } catch {
    throw new Error("device_offline");
  }
}
export async function identify(c: Pick<Config, "vmRoot" | "ldconsole" | "adb">, d: Device) {
  const idx = String(d.index);
  const xml = await readFile(join(c.vmRoot, "leidian" + idx, "leidian.vbox"), "utf8");
  const machine = xml.match(/<Machine\b[^>]*>/u)?.[0];
  const uuid = machine?.match(/\buuid="\{([a-f0-9-]+)\}"/iu)?.[1];
  if (uuid?.toLowerCase() !== d.instanceUuid.toLowerCase()) throw new Error("identity_mismatch");
  const serial = await run(c.ldconsole, ["adb", "--index", idx, "--command", "get-serialno"]);
  if (!/^emulator-\d{4,5}$/u.test(serial)) throw new Error("device_offline");
  const adb = (...args: string[]) => run(c.adb, ["-s", serial, ...args]);
  const [state, booted, pkg] = together(
    adb("get-state"),
    adb("shell", "getprop", "sys.boot_completed"),
    adb("shell", "dumpsys", "package", d.browserPackage),
  );
  if ((await state) !== "device" || (await booted) !== "1") throw new Error("device_offline");
  const version = (await pkg).match(/^\s*versionName=(\S+)\s*$/mu)?.[1];
  if (!version) throw new Error("identity_mismatch");
  return { serial, version, adb };
}
export type Identity = Awaited<ReturnType<typeof identify>>;

// The online heartbeat's view of a device, in the App channel's states. Read-only: it never takes
// the foreground lock, starts an app or touches a page, so it runs beside the device's own loop.
export type DeviceObservation = {
  state: "ready" | "booting" | "not_running" | "ambiguous" | "adb_unavailable";
  androidVersion?: string;
  browserVersion?: string;
};
export async function observeDevice(
  c: Pick<Config, "vmRoot" | "ldconsole" | "adb">,
  d: Pick<Device, "index" | "instanceUuid" | "browserPackage">,
): Promise<DeviceObservation> {
  const idx = String(d.index);
  let uuid: string | undefined;
  try {
    const xml = await readFile(join(c.vmRoot, "leidian" + idx, "leidian.vbox"), "utf8");
    uuid = xml.match(/<Machine\b[^>]*>/u)?.[0].match(/\buuid="\{([a-f0-9-]+)\}"/iu)?.[1];
  } catch {
    return { state: "not_running" };
  }
  // Another VM now sits at this index: the declared device cannot be told apart.
  if (uuid?.toLowerCase() !== d.instanceUuid.toLowerCase()) return { state: "ambiguous" };
  let serial: string;
  try {
    serial = await run(c.ldconsole, ["adb", "--index", idx, "--command", "get-serialno"]);
  } catch {
    return { state: "adb_unavailable" };
  }
  if (!/^emulator-\d{4,5}$/u.test(serial)) return { state: "not_running" };
  const adb = (...args: string[]) => run(c.adb, ["-s", serial, ...args]);
  const state = await adb("get-state").catch(() => undefined);
  if (state === undefined) return { state: "adb_unavailable" };
  if (
    state !== "device" ||
    (await adb("shell", "getprop", "sys.boot_completed").catch(() => "")) !== "1"
  )
    return { state: "booting" };
  const [android, pkg] = await Promise.all([
    adb("shell", "getprop", "ro.build.version.release").catch(() => ""),
    adb("shell", "dumpsys", "package", d.browserPackage).catch(() => ""),
  ]);
  const browserVersion = pkg.match(/^\s*versionName=(\S+)\s*$/mu)?.[1];
  return {
    state: "ready",
    ...(android && android.length <= 32 ? { androidVersion: android } : {}),
    ...(browserVersion && browserVersion.length <= 128 ? { browserVersion } : {}),
  };
}

// Owned by one device loop. Idle polling needs only a previously observed transport for its
// lock. Renewals and claimed tasks call fresh() to verify the VM, serial and installed browser.
export class IdleDeviceIdentity {
  private cached?: {
    config: Config;
    device: Device;
    identity: Identity;
    expiresAt: number;
  };
  private generation = 0;

  constructor(private readonly inspect: typeof identify = identify) {}

  peek(): string | undefined {
    if (this.cached && Date.now() < this.cached.expiresAt) return this.cached.identity.serial;
    return undefined;
  }

  invalidate(): void {
    this.generation++;
    this.cached = undefined;
  }

  async fresh(config: Config, device: Device): Promise<Identity> {
    const previous = this.cached;
    this.invalidate();
    const generation = this.generation;
    const result = await this.inspect(config, device);
    const identity: Identity = {
      ...result,
      adb: async (...args) => {
        try {
          return await result.adb(...args);
        } catch (error) {
          // Even a failed command handled by a caller (such as a startup pid poll or forward
          // cleanup) invalidates this observation. An obsolete transport cannot evict a newer one.
          if (this.generation === generation) this.invalidate();
          throw error;
        }
      },
    };
    // A remapped serial needs a second fresh inspection before it can act as an idle hint.
    if (
      generation === this.generation &&
      !(previous?.device === device && previous.identity.serial !== identity.serial)
    ) {
      this.cached = {
        config,
        device,
        identity,
        expiresAt:
          Date.now() + (config.probeIntervalSeconds ?? DEFAULT_PROBE_INTERVAL_SECONDS) * 1000,
      };
    }
    return identity;
  }

  async forIdle(config: Config, device: Device): Promise<Identity> {
    if (this.cached?.config === config && this.cached.device === device && this.peek())
      return this.cached.identity;
    return this.fresh(config, device);
  }
}
export async function startBrowserIfStopped(id: Identity, device: Device) {
  const processes = await id.adb("shell", "ps", "-A", "-o", "NAME");
  if (processes.split(/\r?\n/u).some((line) => line.trim() === device.browserPackage)) return;
  await amStart(id, device.browserPackage, ...LAUNCHER);
  for (let i = 0; i < 20; i++) {
    const pid = await id.adb("shell", "pidof", device.browserPackage).catch(() => "");
    if (
      /^\d+$/u.test(pid) &&
      (await id.adb("shell", "cat", "/proc/net/unix"))
        .split(/\r?\n/u)
        .some((line) => line.endsWith(" @webview_devtools_remote_" + pid))
    )
      return;
    await wait(250);
  }
  throw new Error("device_offline");
}
export async function connectDevice(id: Identity, d: Device) {
  const pid = await id.adb("shell", "pidof", d.browserPackage);
  if (!/^\d+$/u.test(pid)) throw new Error("device_offline");
  return connectBrowserProcess(id, pid);
}

// During a renewal, one unique running browser PID both proves the package is up and
// names its WebView socket. On an inconclusive lookup use the normal checked startup path.
export async function connectReadyDevice(id: Identity, d: Device) {
  const pid = await id.adb("shell", "pidof", d.browserPackage).catch(() => "");
  if (/^[1-9]\d*$/u.test(pid)) return connectBrowserProcess(id, pid);
  await startBrowserIfStopped(id, d);
  return connectDevice(id, d);
}

async function connectBrowserProcess(id: Identity, pid: string) {
  const socket = "webview_devtools_remote_" + pid;
  if (
    !(await id.adb("shell", "cat", "/proc/net/unix"))
      .split(/\r?\n/u)
      .some((l) => l.endsWith(" @" + socket))
  )
    // The page could not be read this time; that is not a contract that no longer fits.
    throw new Error("page_unreadable");
  const port = await id.adb("forward", "tcp:0", "localabstract:" + socket);
  if (!/^\d{1,5}$/u.test(port)) throw new Error("device_offline");
  let browser: Browser | undefined;
  const close = async () => {
    try {
      await browser?.close();
    } finally {
      await id.adb("forward", "--remove", "tcp:" + port);
    }
  };
  try {
    browser = await chromium.connectOverCDP("http://127.0.0.1:" + port, {
      noDefaults: true,
      timeout: 5000,
    });
    const context = browser.contexts()[0];
    if (!context) throw new Error("page_unreadable");
    return { context, close };
  } catch {
    await close();
    throw new Error("page_unreadable");
  }
}
export async function ownedTarget(page: Page) {
  const s = await page.context().newCDPSession(page);
  try {
    return (await s.send("Target.getTargetInfo")).targetInfo.targetId;
  } finally {
    await s.detach();
  }
}
export function sitePages(pages: Page[], entry: string) {
  const origin = new URL(entry).origin;
  return pages.filter((p) => {
    try {
      return new URL(p.url()).origin === origin;
    } catch {
      return false;
    }
  });
}
export async function assertForeground(id: Identity, d: Device, page: Page, entry: string) {
  const [window, visible] = together(
    id.adb("shell", "dumpsys", "window", "windows"),
    isForeground(page),
  );
  const app = (await window).match(/mCurrentFocus=Window\{[^\n]*?\bu\d+\s+([\w.]+)\//u)?.[1];
  if (
    app !== d.browserPackage ||
    new URL(page.url()).origin !== new URL(entry).origin ||
    !(await visible)
  )
    throw new Error("identity_mismatch");
}
