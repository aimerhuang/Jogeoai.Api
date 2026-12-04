import type { DeviceDriver, Selector, UiElement } from "./driver.ts";

export interface BrowserAddressRule {
  open?: Selector;
  package: string;
  address: Selector;
  chooserOption: Selector;
  chooserSelected?: Selector;
  externalPrompt?: Selector;
}

interface BrowserRead {
  driver: Pick<DeviceDriver, "foregroundPackage" | "tap" | "readText">;
  app: string;
  rule: BrowserAddressRule;
  find: (selector: Selector) => Promise<UiElement | undefined>;
  healthy: (allowed: string) => Promise<boolean>;
  expired: () => boolean;
  pause: () => Promise<void>;
}

// The "just once" button belongs to Android's resolver. Its identity is fixed: an App contract
// cannot select the persistent default, a system permission or another package in its place.
const once = { id: "android:id/button_once", text: "仅此一次" };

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
  let last: string | undefined;
  for (;;) {
    const pkg = await driver.foregroundPackage();
    if (pkg === "android" && !confirmed) {
      if (!(await on(pkg))) return undefined;
      if (!chose) {
        // Check the one-time button before choosing anything on this system screen.
        if (await read.find(once))
          chose =
            Boolean(rule.chooserSelected && (await read.find(rule.chooserSelected))) ||
            (await tap(pkg, rule.chooserOption));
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
            if (
              destination.username ||
              destination.password ||
              /(?:^|\/)(?:login|signin|passport|captcha|challenge)(?:\/|$)/iu.test(
                destination.pathname,
              )
            )
              return undefined;
            return value;
          }
          last = value;
        }
      }
    } else if (pkg !== null && pkg !== read.app && pkg !== "android") return undefined;
    if (read.expired()) return undefined;
    await read.pause();
  }
}
