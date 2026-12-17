import type { DeviceDriver, Selector, UiElement } from "./driver.ts";
import { descendants, parseHierarchy } from "./hierarchy.ts";

export interface BrowserAddressRule {
  open?: Selector;
  package: string;
  address: Selector;
  chooserOption?: Selector;
  chooserSelected?: Selector;
  externalPrompt?: Selector;
}

interface BrowserRead {
  driver: Pick<DeviceDriver, "foregroundPackage" | "tap" | "readText"> &
    Partial<Pick<DeviceDriver, "hierarchy">>;
  app: string;
  rule: BrowserAddressRule;
  find: (selector: Selector) => Promise<UiElement | undefined>;
  healthy: (allowed: string) => Promise<boolean>;
  expired: () => boolean;
  onBrowserTimeout?: () => void;
  resolverAddress?: () => Promise<string | undefined>;
  pause: () => Promise<void>;
}

// The "just once" button belongs to Android's resolver. Its identity is fixed: an App contract
// cannot select the persistent default, a system permission or another package in its place.
const once = { id: "android:id/button_once", text: "仅此一次" };
const connectionTitle = { id: "android:id/alertTitle", text: "连接问题" };
const connectionOk = { id: "android:id/button1", text: "确定" };
const connectionErrors = new Set([
  "net::ERR_EMPTY_RESPONSE",
  "net::ERR_NAME_NOT_RESOLVED",
  "net::ERR_CONNECTION_REFUSED",
  "net::ERR_CONNECTION_TIMED_OUT",
  "net::ERR_INTERNET_DISCONNECTED",
]);

// LDPlayer's standard one-button notification for this network error. Check the full dialog
// in one snapshot: the same positive button is also used for certificate and permission prompts.
function connectionErrorDialog(xml: string): boolean {
  const nodes = [...descendants(parseHierarchy(xml))];
  const uniqueText = (id: string) => {
    const matches = nodes.filter((node) => node.resourceId === id);
    return matches.length === 1 && matches[0]!.packageName === "com.android.browser"
      ? matches[0]!.text
      : "";
  };
  if (
    uniqueText(connectionTitle.id) !== connectionTitle.text ||
    uniqueText(connectionOk.id) !== connectionOk.text ||
    !connectionErrors.has(uniqueText("android:id/message"))
  )
    return false;
  return !nodes.some(
    (node) =>
      /^android:id\/button[23]$/u.test(node.resourceId) ||
      (node.className === "android.widget.Button" && node.resourceId !== connectionOk.id),
  );
}

export async function dismissExternalPrompt(
  read: Pick<BrowserRead, "rule" | "driver" | "healthy" | "app" | "find">,
): Promise<void> {
  if (!read.rule.externalPrompt || (await read.driver.foregroundPackage()) !== read.app) return;
  if (!(await read.find(read.rule.externalPrompt))) return;
  const cancel = await read.find({ className: "android.widget.TextView", text: "取消" });
  if (
    cancel &&
    (await read.healthy(read.app)) &&
    (await read.driver.foregroundPackage()) === read.app
  )
    await read.driver.tap(cancel);
}

export async function browserAddress(read: BrowserRead): Promise<string | undefined> {
  const { driver, rule } = read;
  const on = async (pkg: string) =>
    (await read.healthy(pkg)) && (await driver.foregroundPackage()) === pkg;
  const tap = async (pkg: string, selector: Selector) => {
    const el = await read.find(selector);
    if (!el || !(await on(pkg))) return false;
    await driver.tap(el);
    return true;
  };
  if (rule.open) {
    if (!(await on(read.app)) || !(await tap(read.app, rule.open))) return undefined;
  } else {
    // A source tap can open the default browser directly, without showing Android's chooser.
    const pkg = await driver.foregroundPackage();
    if ((pkg !== "android" && pkg !== rule.package) || !(await on(pkg))) return undefined;
  }
  let chose = false;
  let confirmed = false;
  let focused = false;
  let acknowledgedConnectionError = false;
  let last: string | undefined;
  for (;;) {
    const pkg = await driver.foregroundPackage();
    let nativeDialog = false;
    if (pkg !== rule.package) {
      focused = false;
      last = undefined;
    }
    if (pkg === "android" && !confirmed) {
      if (!rule.chooserOption) return undefined;
      if (!(await on(pkg))) return undefined;
      if (!chose) {
        // Check the one-time button before choosing anything on this system screen.
        if (await read.find(once)) {
          // Read the actual handoff before choosing a browser. A certificate dialog
          // can obscure its address field; never accept or dismiss that warning.
          if (
            read.resolverAddress &&
            ((await read.find(rule.chooserOption)) ||
              (rule.chooserSelected && (await read.find(rule.chooserSelected))))
          ) {
            const first = await read.resolverAddress();
            if (
              first &&
              !read.expired() &&
              (await on(pkg)) &&
              first === (await read.resolverAddress()) &&
              !read.expired() &&
              (await read.find(once)) &&
              (await on(pkg))
            )
              return first;
          }
          chose =
            Boolean(rule.chooserSelected && (await read.find(rule.chooserSelected))) ||
            (await tap(pkg, rule.chooserOption));
        }
      } else confirmed = await tap(pkg, once);
    } else if (pkg === rule.package) {
      if (!(await on(pkg))) return undefined;
      const field = await read.find(rule.address);
      if (field) {
        if (!focused) focused = await tap(pkg, rule.address);
        else {
          const value = (await driver.readText(field)).trim();
          // Two consecutive reads of the focused address field avoid accepting the browser's
          // abbreviated display, a transition, or a URL suggestion below the field.
          if (value === last && /^https?:\/\/\S+$/iu.test(value) && URL.canParse(value)) {
            const destination = new URL(value);
            if (destination.username || destination.password || !(await on(pkg))) return undefined;
            return value;
          }
          last = value;
        }
      } else {
        // A disappearing field (e.g. a network dialog) breaks the pair of reads.
        // Refocus after it comes back; the unfocused label can still be the last URL.
        focused = false;
        last = undefined;
      }
      if (!field && pkg === "com.android.browser" && driver.hierarchy) {
        const title = await read.find({ id: connectionTitle.id });
        if (title) {
          nativeDialog = true;
          if (title.text !== connectionTitle.text) return undefined;
          if (!acknowledgedConnectionError) {
            const ok = await read.find(connectionOk);
            if (
              !ok ||
              !(await on(pkg)) ||
              !connectionErrorDialog(await driver.hierarchy()) ||
              (await driver.foregroundPackage()) !== pkg ||
              read.expired()
            )
              return undefined;
            acknowledgedConnectionError = true;
            await driver.tap(ok);
          }
        }
      }
    } else if (pkg !== null && pkg !== read.app && pkg !== "android") return undefined;
    if (read.expired()) {
      if (pkg === rule.package && !nativeDialog) read.onBrowserTimeout?.();
      return undefined;
    }
    await read.pause();
  }
}
