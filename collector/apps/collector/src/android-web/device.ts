import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { chromium, type Browser, type Page } from "playwright";
import type { Config, Device } from "./contracts.ts";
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
  const socket = "webview_devtools_remote_" + pid;
  if (
    !(await id.adb("shell", "cat", "/proc/net/unix"))
      .split(/\r?\n/u)
      .some((l) => l.endsWith(" @" + socket))
  )
    throw new Error("contract_invalid");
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
    if (!context) throw new Error("contract_invalid");
    return { context, close };
  } catch {
    await close();
    throw new Error("contract_invalid");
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
