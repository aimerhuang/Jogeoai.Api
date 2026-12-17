import { writeFile } from "node:fs/promises";
import { deepSeekResolverAddress } from "./deepseek-resolver.ts";
import { lockDevice } from "../device-foreground.ts";
import { AppiumServer, readDriverTools, type AppiumServerOptions } from "./appium-server.ts";
import {
  DriverError,
  MAX_SWIPES_PER_CALL,
  inRow,
  isUnlabeled,
  type SELECTOR_CONDITIONS,
  type DeviceDriver,
  type ExternalTabObservation,
  type DriverProvider,
  type DriverTools,
  type Selector,
  type SwipeDirection,
  type UiControl,
  type UiElement,
} from "./driver.ts";
import {
  findNodes,
  isReadable,
  parseBounds,
  parseHierarchy,
  type Bounds,
  type UiNode,
} from "./hierarchy.ts";
import { realSleep, type Sleep } from "./time.ts";
import { observeExternalTab } from "./external-tab.ts";

// The real driver: a thin translation of `DeviceDriver` to Appium's UiAutomator2 driver through
// WebdriverIO protocol commands. All flow logic lives behind the interface (adapter.ts).
//
// - The session never resets or launches an App (`noReset`, `autoLaunch: false`), so App data and
//   login state are untouched, and it does not wait for the UI to be idle, so a streaming answer
//   can be looked at.
// - Lookups are plain UiSelector queries. Scrolling is the plain swipe gesture only; no
//   scroll-until-found helper of the automation framework is ever used.
// - Nothing about the emulator is hidden and this code changes no device property. The
//   UiAutomator2 driver itself does two things at every session start that it needs in order to
//   work: it relaxes the global hidden-API policy for the session (restored when the session
//   ends) and starts its helper App `io.appium.settings`. And for every clipboard read on
//   Android 10 or later (`mobile: getClipboard`, used by the copy method) it makes its own input
//   method the device's default for the moment of the read and then restores the previous one
//   (appium-adb `runInImeContext`); a run killed inside that moment leaves the helper's input
//   method selected. None of this disguises the device.

// The protocol commands this driver uses; a WebdriverIO session provides them.
export interface AppiumClient {
  findElements(using: string, value: string): Promise<unknown>;
  getElementAttribute(elementId: string, name: string): Promise<string | null>;
  elementClick(elementId: string): Promise<unknown>;
  elementClear(elementId: string): Promise<unknown>;
  elementSendKeys(elementId: string, text: string): Promise<unknown>;
  getPageSource(): Promise<string>;
  takeScreenshot(): Promise<string>;
  getWindowRect(): Promise<{ width: number; height: number }>;
  executeScript(script: string, args: unknown[]): Promise<unknown>;
  performActions(actions: unknown[]): Promise<unknown>;
  releaseActions(): Promise<unknown>;
  deleteSession(): Promise<unknown>;
}

const W3C_ELEMENT = "element-6066-11e4-a52e-4f735466cecf";
const KEYCODE_HOME = 3;
const KEYCODE_BACK = 4;
const HIERARCHY_ATTEMPTS = 3;
const HIERARCHY_RETRY_MS = 1_000;
// Share of the swipe area one gesture covers, and how far the area stays away from the edges of
// the view it scrolls (system gesture zones, sticky headers).
const SWIPE_PERCENT = 0.6;
const SWIPE_INSET = 0.15;
// One swipe is a straight drag of one finger: touch, hold, move, lift, always with these same
// timings. The driver's own `mobile: swipeGesture` is a fling that Compose lists ignore (real
// device, DeepSeek 2.8.0: the conversation did not move), so it is not used.
const SWIPE_HOLD_MS = 100;
const SWIPE_MOVE_MS = 600;
const SWIPE_SETTLE_MS = 400;

// The conditions a UiSelector can express, in the order they are written into the expression.
const UI_SELECTOR_METHODS = {
  id: "resourceId",
  text: "text",
  textContains: "textContains",
  textMatches: "textMatches",
  desc: "description",
  descContains: "descriptionContains",
  descMatches: "descriptionMatches",
  className: "className",
} as const satisfies Partial<Record<(typeof SELECTOR_CONDITIONS)[number], string>>;
const UI_SELECTOR_PATTERNS: ReadonlySet<string> = new Set(["textMatches", "descMatches"]);
// A UiSelector expression with every condition the device can check. `unlabeled` and `row` are
// not among them: a UiSelector cannot ask for a view without a description, nor compare a view
// with its neighbours. `find` applies both to what the lookup returns.
export function toUiSelector(selector: Selector): string {
  const quote = (value: string) => `"${value.replaceAll("\\", "\\\\").replaceAll('"', '\\"')}"`;
  // A regular expression keeps its backslashes as they are: the server's expression parser
  // takes the text between the quotes as the argument and only turns an escaped quote back into
  // a quote (appium-uiautomator2-server, UiExpressionParser), so a doubled backslash would reach
  // UiSelector doubled and a digit class would no longer be one.
  const quotePattern = (value: string) => `"${value.replaceAll('"', '\\"')}"`;
  const expression = (
    Object.keys(UI_SELECTOR_METHODS) as (keyof typeof UI_SELECTOR_METHODS)[]
  ).reduce((built, key) => {
    const value = selector[key];
    return value === undefined
      ? built
      : `${built}.${UI_SELECTOR_METHODS[key]}(${(UI_SELECTOR_PATTERNS.has(key) ? quotePattern : quote)(value)})`;
  }, "new UiSelector()");
  return selector.clickable === undefined
    ? expression
    : `${expression}.clickable(${selector.clickable ? "true" : "false"})`;
}

function elementId(reference: unknown): string | undefined {
  if (typeof reference !== "object" || reference === null) return undefined;
  const id =
    (reference as Record<string, unknown>)[W3C_ELEMENT] ??
    (reference as Record<string, unknown>).ELEMENT;
  return typeof id === "string" ? id : undefined;
}
// The error codes of the W3C WebDriver protocol. A server answers with one of them and the
// client copies it into the error's name; a name that is not on this list is dropped, so the
// log field is a closed vocabulary whatever a server or an App puts into an error.
const W3C_ERROR_CODES: ReadonlySet<string> = new Set([
  "detached shadow root",
  "element click intercepted",
  "element not interactable",
  "insecure certificate",
  "invalid argument",
  "invalid cookie domain",
  "invalid element state",
  "invalid selector",
  "invalid session id",
  "javascript error",
  "move target out of bounds",
  "no such alert",
  "no such cookie",
  "no such element",
  "no such frame",
  "no such shadow root",
  "no such window",
  "script timeout",
  "session not created",
  "stale element reference",
  "timeout",
  "unable to capture screen",
  "unable to set cookie",
  "unexpected alert open",
  "unknown command",
  "unknown error",
  "unknown method",
  "unsupported operation",
]);
function driverError(error: unknown, command?: string): DriverError {
  if (error instanceof DriverError) return error;
  const text = error instanceof Error ? `${error.name} ${error.message}` : "";
  const name = error instanceof Error && W3C_ERROR_CODES.has(error.name) ? error.name : undefined;
  return new DriverError(
    /stale element|no such element/iu.test(text) ? "stale_element" : "command_failed",
    command,
    name,
  );
}

const sameBounds = (a: Bounds | null, b: Bounds | null) =>
  a === null || b === null
    ? a === b
    : a.left === b.left && a.top === b.top && a.right === b.right && a.bottom === b.bottom;

const needsSelectorEscaping = (value: string) => /[;"\\\r\n]/u.test(value);
function exactLabels(selector: Selector, view: Omit<UiElement, "ref">): Selector {
  // Page text is untrusted. Only plain literal labels can extend the reviewed selector.
  const plain = (value: string) =>
    value.length > 0 && value.length <= 300 && !needsSelectorEscaping(value);
  return {
    ...selector,
    ...(plain(view.className) ? { className: selector.className ?? view.className } : {}),
    ...(plain(view.text) ? { text: selector.text ?? view.text } : {}),
    ...(plain(view.desc) ? { desc: selector.desc ?? view.desc } : {}),
    ...(view.resourceId !== "null" && plain(view.resourceId)
      ? { id: selector.id ?? view.resourceId }
      : {}),
  };
}
function hasIdentity(selector: Selector): boolean {
  return !!(
    selector.id ||
    selector.text ||
    selector.desc ||
    selector.textContains ||
    selector.descContains ||
    selector.textMatches ||
    selector.descMatches
  );
}

export class AppiumDriver implements DeviceDriver {
  // A snapshot describes a view but does not authorize an action. Keep its selector and
  // resolve it to a fresh native element only when the caller needs to act or read live text.
  private readonly snapshotElements = new WeakMap<
    UiElement,
    { selector: Selector; byPlace: boolean }
  >();
  private readonly nativeControls = new WeakMap<UiControl, Selector>();
  private screen: { width: number; height: number } | undefined;
  // The elements `find` kept by a condition the device did not check (`unlabeled`, `row`). To
  // the server an element found by a UiSelector is not a view but that selector and a number:
  // "the n-th view meeting it", looked up again for every command (UiAutomator's UiObject). For
  // a selector that says what the view shows, whatever answers later still meets it. Here the
  // selector the server has is only the class: once a view before this one has gone or come,
  // the same reference names a neighbour, the icon next to the one that was found. `tap`
  // therefore looks at such an element once more.
  private readonly foundByPlace = new WeakSet<UiElement>();
  readonly beginExternalTab?: DeviceDriver["beginExternalTab"];

  constructor(
    private readonly client: AppiumClient,
    private readonly sleep: Sleep = realSleep,
    private readonly targetedReads = false,
    holdsForegroundLock = false,
    readonly deepSeekResolverAddress?: DeviceDriver["deepSeekResolverAddress"],
  ) {
    if (holdsForegroundLock) this.beginExternalTab = (pkg) => this.observeSourceTab(pkg);
  }

  // Raw driver errors may quote App text; only the kind leaves this class.
  private async call<T>(name: string, command: () => Promise<T>): Promise<T> {
    try {
      return await command();
    } catch (error) {
      throw driverError(error, name);
    }
  }
  private mobile(command: string, args: Record<string, unknown> = {}): Promise<unknown> {
    return this.call(command, () => this.client.executeScript(`mobile: ${command}`, [args]));
  }

  async activateApp(packageName: string): Promise<void> {
    await this.mobile("activateApp", { appId: packageName });
  }
  async terminateApp(packageName: string): Promise<void> {
    await this.mobile("terminateApp", { appId: packageName });
  }
  async foregroundPackage(): Promise<string | null> {
    const name = await this.mobile("getCurrentPackage");
    return typeof name === "string" && name !== "" ? name : null;
  }

  async foregroundActivity(): Promise<string | null> {
    const name = await this.mobile("getCurrentActivity");
    return typeof name === "string" && name !== "" ? name : null;
  }

  private async observeSourceTab(browserPackage: string) {
    return observeExternalTab(
      {
        contexts: () => this.mobile("getContexts", { waitForWebviewMs: 0 }),
        foreground: () => this.foregroundPackage(),
        hierarchy: () => this.hierarchy(),
        addressField: async (requireFocus) => {
          const refs = await this.references({ id: browserPackage + ":id/url" });
          if (refs.length !== 1) return;
          const attr = (name: string) =>
            this.call("getElementAttribute", () => this.client.getElementAttribute(refs[0]!, name));
          if (requireFocus && (await attr("focused")) !== "true") return;
          return (await attr("text")) ?? undefined;
        },
        leaveAddressEditor: () => this.back(),
        tap: async (node, guard) => {
          if (!node.parent) throw new DriverError("stale_element");
          const controls = this.inSnapshot(
            node.parent,
            { id: node.resourceId, clickable: true },
            true,
          ).filter(
            (view) => view.className === node.className && sameBounds(view.bounds, node.bounds),
          );
          if (controls.length !== 1) throw new DriverError("stale_element");
          await this.tap(controls[0]!, async () => {
            if (!(await guard())) throw new DriverError("stale_element");
          });
        },
        sleep: this.sleep,
      },
      browserPackage,
    );
  }

  private async references(selector: Selector): Promise<string[]> {
    const found = await this.call("findElements", () =>
      this.client.findElements("-android uiautomator", toUiSelector(selector)),
    );
    return Array.isArray(found) ? found.map(elementId).filter((ref) => ref !== undefined) : [];
  }
  async exists(selector: Selector): Promise<boolean> {
    if (selector.unlabeled || selector.row) return (await this.find(selector)).length > 0;
    return (await this.references(selector)).length > 0;
  }
  async anyPresent(selectors: readonly Selector[]): Promise<boolean | undefined> {
    // UiAutomator2's UiAutomatorParser accepts semicolon-separated statements; findMany unions
    // the native results. Never join quoted delimiters or escaping into a multi-statement query.
    // Row/unlabeled need a local filter and likewise keep their individual check.
    if (
      selectors.some(
        (s) =>
          s.row ||
          s.unlabeled ||
          Object.values(s).some(
            (value) => typeof value === "string" && needsSelectorEscaping(value),
          ),
      )
    )
      return undefined;
    const query = selectors.map(toUiSelector).join(";");
    const found = await this.call("findElements", () =>
      this.client.findElements("-android uiautomator", query),
    );
    if (!Array.isArray(found)) throw new DriverError("command_failed", "findElements");
    return found.length > 0;
  }
  async findControls(selector: Selector): Promise<UiControl[]> {
    if (
      !hasIdentity(selector) ||
      selector.unlabeled ||
      selector.row ||
      selector.pick === "first" ||
      selector.pick === "last"
    )
      return this.find(selector);
    return (await this.references(selector)).map((ref) => {
      const control = { ref, nativeControl: true } as const;
      this.nativeControls.set(control, selector);
      return control;
    });
  }

  inSnapshot(root: UiNode, selector: Selector, requirePlace = false): UiElement[] {
    const matches = findNodes(root, selector);
    const byPlace =
      requirePlace ||
      !hasIdentity(selector) ||
      matches.length > 1 ||
      !!selector.unlabeled ||
      !!selector.row;
    return matches.map(({ text, desc, resourceId, className, bounds }) => {
      const element = {
        ref: "",
        text,
        desc,
        resourceId: resourceId === "null" ? "" : resourceId,
        className,
        bounds,
      };
      this.snapshotElements.set(element, { selector, byPlace });
      return element;
    });
  }
  async findAt(selector: Selector, view: Omit<UiElement, "ref">): Promise<UiElement | undefined> {
    if (
      !view.className ||
      view.className === "null" ||
      !view.bounds ||
      selector.row ||
      selector.unlabeled ||
      selector.pick
    )
      return;
    const refs = await this.references(exactLabels(selector, view));
    if (refs.length !== 1) return;
    const bounds = await this.call("getElementAttribute", () =>
      this.client.getElementAttribute(refs[0]!, "bounds"),
    );
    if (!sameBounds(parseBounds(bounds ?? ""), view.bounds)) return;
    const { text, desc, className, resourceId } = view;
    const element = {
      ref: "",
      text,
      desc,
      className,
      resourceId: resourceId === "null" ? "" : resourceId,
      bounds: view.bounds,
    };
    this.snapshotElements.set(element, { selector, byPlace: true });
    return element;
  }

  async find(selector: Selector, byPlace = false): Promise<UiElement[]> {
    // Java/Android and JavaScript disagree on some Unicode character classes. The native
    // matcher remains authoritative for every contract regex.
    if (
      this.targetedReads &&
      selector.textMatches === undefined &&
      selector.descMatches === undefined
    ) {
      try {
        const { root } = await this.exportScreen();
        if (isReadable(root) || findNodes(root, selector).length > 0)
          return this.inSnapshot(root, selector, byPlace);
      } catch (error) {
        if (!(error instanceof DriverError) || error.errorName === "invalid session id")
          throw error;
      }
      // The export may be empty or unavailable while native lookup already works.
    }
    const elements: UiElement[] = [];
    for (const ref of await this.references(selector)) {
      try {
        elements.push({ ref, ...(await this.look(ref)) });
      } catch (error) {
        // The view went away between the lookup and the read: it is no longer visible.
        if (driverError(error).kind !== "stale_element")
          throw driverError(error, "getElementAttribute");
      }
    }
    // The conditions no UiSelector expresses, applied to what the lookup returned. The elements
    // stay the driver's own: a tap on one is the same element click as on any other.
    const kept = inRow(selector.unlabeled ? elements.filter(isUnlabeled) : elements, selector);
    if (this.targetedReads && byPlace) {
      for (const element of kept) {
        element.ref = "";
        this.snapshotElements.set(element, { selector, byPlace: true });
      }
      return kept;
    }
    if (selector.unlabeled || selector.row)
      for (const element of kept) this.foundByPlace.add(element);
    return kept;
  }

  private async liveRef(element: UiElement, command: string): Promise<string> {
    if (element.ref) return element.ref;
    const origin = this.snapshotElements.get(element);
    const stale = () => new DriverError("stale_element", command);
    if (!origin) throw stale();
    const { selector, byPlace } = origin;
    // The native query below rechecks all native selector conditions on the live screen.
    // Only a rule about neighbours or explicit screen order needs another full hierarchy.
    if (selector.row || selector.pick === "first" || selector.pick === "last") {
      const current =
        selector.textMatches || selector.descMatches
          ? await this.find(selector)
          : findNodes((await this.exportScreen()).root, selector);
      const matches = current.filter(
        (node) =>
          node.text === element.text &&
          node.desc === element.desc &&
          node.className === element.className &&
          node.resourceId === element.resourceId &&
          sameBounds(node.bounds, element.bounds),
      );
      if (matches.length !== 1) throw stale();
      if (selector.pick === "first" && matches[0] !== current[0]) throw stale();
      if (selector.pick === "last" && matches[0] !== current.at(-1)) throw stale();
    }
    // Native lookup still carries the contract's conditions. Bind the selected view's
    // nonempty labels for position-based actions, so unrelated classes/rows cost no reads.
    const query = byPlace ? exactLabels(selector, element) : selector;
    const refs = await this.references(query);
    if (!byPlace) {
      if (refs.length !== 1) throw stale();
      return refs[0]!;
    }
    if (!element.className || element.className === "null" || !element.bounds) throw stale();
    const atBounds: string[] = [];
    for (const ref of refs) {
      const bounds = await this.call(command, () => this.client.getElementAttribute(ref, "bounds"));
      if (sameBounds(parseBounds(bounds ?? ""), element.bounds)) atBounds.push(ref);
    }
    if (atBounds.length !== 1) throw stale();
    const ref = atBounds[0]!;
    // Compare empty or nonliteral labels directly on the unique target. None of these
    // values becomes executable selector syntax, and unrelated candidates cost only bounds.
    for (const [name, value, queried] of [
      ["text", element.text, query.text],
      ["content-desc", element.desc, query.desc],
      ["class", element.className, query.className],
      ["resource-id", element.resourceId, query.id],
    ] as const) {
      if (queried === value) continue;
      const actual = await this.call(command, () => this.client.getElementAttribute(ref, name));
      const normalized = name === "resource-id" && actual === "null" ? "" : (actual ?? "");
      if (normalized !== value) throw stale();
    }
    return ref;
  }
  // What the server says of the view a reference names right now.
  private async look(ref: string): Promise<Omit<UiElement, "ref">> {
    const attribute = async (name: string) =>
      (await this.client.getElementAttribute(ref, name)) ?? "";
    return {
      text: await attribute("text"),
      desc: await attribute("content-desc"),
      className: await attribute("class"),
      // The UiAutomator2 server answers the literal word for a view without a resource ID
      // (real device, 2026-11-16). No resource ID reads like that: an ID has a colon and a
      // slash, or is a test tag an App chose.
      resourceId: (await attribute("resource-id")).replace(/^null$/u, ""),
      bounds: parseBounds(await attribute("bounds")),
    };
  }
  async tap(element: UiControl, beforeClick?: () => Promise<void>): Promise<void> {
    let ref: string;
    if ("nativeControl" in element) {
      const selector = this.nativeControls.get(element);
      const refs = selector && (await this.references(selector));
      if (refs?.length !== 1) throw new DriverError("stale_element", "elementClick");
      ref = refs[0]!;
    } else ref = await this.liveRef(element, "elementClick");
    if (!("nativeControl" in element) && this.foundByPlace.has(element)) {
      // Still the view that was found: the same labels (none, for a view without any) at the
      // same place. Anything else is another view answering to the reference, or the screen
      // moving under the step; neither is tapped.
      const now = await this.call("elementClick", () => this.look(element.ref));
      if (
        now.text !== element.text ||
        now.desc !== element.desc ||
        now.className !== element.className ||
        now.resourceId !== element.resourceId ||
        !sameBounds(now.bounds, element.bounds)
      )
        throw new DriverError("stale_element", "elementClick");
    }
    if (beforeClick) await beforeClick();
    await this.call("elementClick", () => this.client.elementClick(ref));
  }
  async setText(element: UiElement, text: string): Promise<void> {
    const ref = await this.liveRef(element, "elementClear");
    await this.call("elementClear", () => this.client.elementClear(ref));
    if (text !== "")
      await this.call("elementSendKeys", () => this.client.elementSendKeys(ref, text));
  }
  async readText(element: UiElement): Promise<string> {
    const ref = await this.liveRef(element, "getElementAttribute");
    return (
      (await this.call("getElementAttribute", () =>
        this.client.getElementAttribute(ref, "text"),
      )) ?? ""
    );
  }

  async swipe(
    direction: SwipeDirection,
    count: number,
    within?: Bounds,
    profile?: "screenshot",
  ): Promise<void> {
    if (!Number.isInteger(count) || count < 1 || count > MAX_SWIPES_PER_CALL)
      throw new RangeError("swipe count out of bounds");
    this.screen ??= await this.call("getWindowRect", () => this.client.getWindowRect());
    const { width, height } = this.screen;
    const box = within ?? { left: 0, top: 0, right: width, bottom: height };
    const boxWidth = box.right - box.left;
    const boxHeight = box.bottom - box.top;
    const area = {
      left: Math.round(box.left + boxWidth * SWIPE_INSET),
      top: Math.round(box.top + boxHeight * SWIPE_INSET),
      width: Math.round(boxWidth * (1 - 2 * SWIPE_INSET)),
      height: Math.round(boxHeight * (1 - 2 * SWIPE_INSET)),
    };
    if (area.width <= 0 || area.height <= 0) throw new DriverError("command_failed");
    const x = Math.round(area.left + area.width / 2);
    // Short, cropped chat viewports otherwise take too many frames to fit the capture budget.
    // Keep both endpoints inside the usual inset and reserve at least 37% nominal overlap.
    const travel =
      profile === "screenshot"
        ? Math.max(SWIPE_PERCENT, Math.min(0.9, 480 / area.height))
        : SWIPE_PERCENT;
    const low = Math.round(area.top + area.height * (0.5 + travel / 2));
    const high = Math.round(area.top + area.height * (0.5 - travel / 2));
    // "up": the finger moves up, so later content comes on screen.
    const [from, to] = direction === "up" ? [low, high] : [high, low];
    for (let index = 0; index < count; index += 1) {
      try {
        await this.call("performActions", () =>
          this.client.performActions([
            {
              type: "pointer",
              id: "finger",
              parameters: { pointerType: "touch" },
              actions: [
                { type: "pointerMove", duration: 0, x, y: from },
                { type: "pointerDown", button: 0 },
                { type: "pause", duration: SWIPE_HOLD_MS },
                { type: "pointerMove", duration: SWIPE_MOVE_MS, x, y: to },
                { type: "pointerUp", button: 0 },
              ],
            },
          ]),
        );
      } catch (error) {
        // A drag that failed part-way may have left the finger down: lift it before the failure
        // is reported, so the screen is not held while the evidence is taken.
        await this.client.releaseActions().catch(() => undefined);
        throw error;
      }
      await this.call("releaseActions", () => this.client.releaseActions());
      await this.sleep(SWIPE_SETTLE_MS);
    }
  }
  async swipeRegionUp(region: Bounds): Promise<void> {
    const width = region.right - region.left,
      height = region.bottom - region.top;
    if (region.left < 0 || region.top < 0 || width < 16 || height < 16)
      throw new DriverError("command_failed");
    await this.mobile("swipeGesture", {
      left: region.left + Math.floor(width * 0.1),
      top: region.top + Math.floor(height * 0.15),
      width: Math.floor(width * 0.8),
      height: Math.floor(height * 0.8),
      direction: "up",
      percent: 0.52,
      speed: 760,
    });
    await this.sleep(SWIPE_SETTLE_MS);
  }
  async back(): Promise<void> {
    await this.mobile("pressKey", { keycode: KEYCODE_BACK });
  }
  async home(): Promise<void> {
    await this.mobile("pressKey", { keycode: KEYCODE_HOME });
  }

  // A read that fails or times out is repeated a bounded number of times; an export without any
  // view is returned as it is and the caller decides whether to wait for the App.
  private async exportScreen() {
    let failure: unknown;
    for (let attempt = 1; attempt <= HIERARCHY_ATTEMPTS; attempt += 1) {
      try {
        const xml = await this.client.getPageSource();
        return { xml, root: parseHierarchy(xml) };
      } catch (error) {
        failure = error;
      }
      if (attempt < HIERARCHY_ATTEMPTS) await this.sleep(HIERARCHY_RETRY_MS);
    }
    throw driverError(failure, "getPageSource");
  }
  async hierarchy(): Promise<string> {
    return (await this.exportScreen()).xml;
  }
  async screenshot(path: string): Promise<void> {
    await writeFile(path, await this.screenshotBytes(), { mode: 0o600, flag: "wx" });
  }
  async screenshotBytes(): Promise<Buffer> {
    const png = await this.call("takeScreenshot", () => this.client.takeScreenshot());
    return Buffer.from(png, "base64");
  }
  async tapPoint(x: number, y: number): Promise<void> {
    await this.mobile("clickGesture", { x, y });
  }
  async readClipboard(): Promise<string> {
    const content = await this.mobile("getClipboard");
    return typeof content === "string" ? Buffer.from(content, "base64").toString("utf8") : "";
  }
  async writeClipboardMarker(marker: string): Promise<void> {
    await this.mobile("setClipboard", {
      content: Buffer.from(marker, "utf8").toString("base64"),
      contentType: "plaintext",
    });
  }
  async close(): Promise<void> {
    await this.client.deleteSession().catch(() => undefined);
  }
}

// Session settings (stage 0): keep App data and login state, start nothing, never wait for an
// idle UI. Only the declared emulator is addressed, by its serial.
export function sessionCapabilities(serial: string, reuseSession = false): Record<string, unknown> {
  return {
    platformName: "Android",
    "appium:automationName": "UiAutomator2",
    "appium:udid": serial,
    "appium:noReset": true,
    "appium:autoLaunch": false,
    "appium:settings[waitForIdleTimeout]": 0,
    // An attempt may wait minutes for an answer between two commands.
    // Reusable sessions are explicitly retired under the foreground lock. An idle-timeout
    // teardown by Appium itself could otherwise run while another collector holds that lock.
    "appium:newCommandTimeout": reuseSession ? 0 : 900,
    // Plain WebDriver commands only.
    "wdio:enforceWebDriverClassic": true,
  };
}
async function connectWebdriverIO(
  port: number,
  serial: string,
  reuseSession: boolean,
  hostname = "127.0.0.1",
): Promise<AppiumClient> {
  // Loaded on first use: `check` without a contract directory and the tests never need it.
  const { remote } = await import("webdriverio");
  const session = await remote({
    hostname,
    port,
    path: "/",
    // Its own log lines would carry element text.
    logLevel: "silent",
    connectionRetryCount: 0,
    connectionRetryTimeout: 120_000,
    capabilities: sessionCapabilities(serial, reuseSession),
  });
  return session as unknown as AppiumClient;
}

export interface AppiumDriversOptions extends AppiumServerOptions {
  adbPath?: string;
  externalServer?: { hostname: string; port: number };
  reuseSession?: boolean;
  targetedReads?: boolean;
  connect?: typeof connectWebdriverIO;
  startServer?: (options: AppiumServerOptions) => Promise<Pick<AppiumServer, "port" | "stop">>;
}
interface CachedSession {
  deviceId: string;
  serial: string;
  client: AppiumClient;
  retired: boolean;
  handle?: DeviceDriver;
}

// One task's view of a session. Even a reference kept by a previous caller cannot issue a
// command after giving up the lock, or name an element on the next task's screen.
function taskDriver(
  driver: AppiumDriver,
  release: (invalid: boolean) => Promise<void>,
  restart?: () => Promise<DeviceDriver>,
): DeviceDriver {
  let active = true;
  let invalid = false;
  let closing: Promise<void> | undefined;
  const pending = new Set<Promise<unknown>>();
  const elements = new WeakSet<UiControl>();
  const remember = <T extends UiControl>(found: T[]): T[] => {
    for (const element of found) elements.add(element);
    return found;
  };
  return new Proxy<DeviceDriver>(driver, {
    get(target, key: keyof DeviceDriver) {
      if (key === "sessionInvalid") return restart ? invalid : undefined;
      if (key === "inSnapshot")
        return (root: UiNode, selector: Selector, byPlace?: boolean) => {
          if (!active || invalid) throw new DriverError("stale_element");
          return remember(driver.inSnapshot(root, selector, byPlace));
        };
      if (key === "close")
        return () => {
          if (!active) return closing ?? Promise.resolve();
          active = false;
          return (closing = Promise.allSettled(pending).then(() => release(invalid)));
        };
      if (key === "restartSession") {
        if (!restart) return undefined;
        return async () => {
          if (!active || !invalid) throw new DriverError("unreachable");
          const replacement = await restart();
          active = false;
          return replacement;
        };
      }
      const command = target[key];
      if (typeof command !== "function") return command;
      return async (...args: unknown[]) => {
        if (!active || invalid)
          throw new DriverError("command_failed", undefined, "invalid session id");
        if (
          (key === "tap" || key === "setText" || key === "readText") &&
          !elements.has(args[0] as UiControl)
        )
          throw new DriverError("stale_element");
        const work: Promise<unknown> = Reflect.apply(command, target, args);
        pending.add(work);
        try {
          const result = await work;
          if (key === "beginExternalTab" && result) {
            const observation = result as ExternalTabObservation;
            return {
              dispose: () => observation.dispose(),
              closeOwned: async (address?: string) => {
                if (!active || invalid) return;
                const close = observation.closeOwned(address);
                pending.add(close);
                try {
                  return await close;
                } finally {
                  pending.delete(close);
                }
              },
            } satisfies ExternalTabObservation;
          }
          if (key === "find" || key === "findControls") remember(result as UiControl[]);
          if (key === "findAt" && result) elements.add(result as UiElement);
          return result;
        } catch (error) {
          if (error instanceof DriverError && error.errorName === "invalid session id")
            invalid = true;
          throw error;
        } finally {
          pending.delete(work);
        }
      };
    },
  });
}

// A reusable protocol session belongs to one device and transport. Each open still gets a
// new driver, including its own screen size and element references.
export class AppiumDrivers implements DriverProvider {
  private server: Promise<Pick<AppiumServer, "port" | "stop">> | undefined;
  private readonly sessions = new Map<string, CachedSession>();

  constructor(private readonly options: AppiumDriversOptions) {}

  async open(target: {
    deviceId: string;
    serial: string;
    lockedSerial?: string;
  }): Promise<DeviceDriver> {
    // A server that cannot start is a setup problem and ends the run; a session that cannot be
    // created is the device's problem.
    const external = this.options.externalServer;
    // Never retain a session on a shared server or manage the host's server lifecycle.
    const reuseSession = !external && this.options.reuseSession === true;
    const server =
      external ??
      (await (this.server ??= (this.options.startServer ?? AppiumServer.start)(this.options)));
    const connect = async () => {
      try {
        return await (this.options.connect ?? connectWebdriverIO)(
          server.port,
          target.serial,
          reuseSession,
          external?.hostname,
        );
      } catch {
        throw new DriverError("unreachable");
      }
    };
    if (target.lockedSerial !== undefined && target.lockedSerial !== target.serial)
      throw new DriverError("unreachable");
    // A resident node owns the lock from before leasing. An attended trial takes it here.
    const unlock = target.lockedSerial === undefined ? await lockDevice(target.serial) : undefined;
    if (target.lockedSerial === undefined && !unlock) throw new DriverError("unreachable");
    const driver = (client: AppiumClient) =>
      new AppiumDriver(client, this.options.sleep, this.options.targetedReads, true, async () => {
        const result = await this.options.runner.run(
          this.options.adbPath ?? "adb",
          ["-s", target.serial, "shell", "dumpsys", "activity", "activities"],
          { timeoutMs: 2000 },
        );
        return result.code === 0 ? deepSeekResolverAddress(result.stdout) : undefined;
      });
    try {
      if (!reuseSession) {
        const client = await connect();
        const native = driver(client);
        const entry: CachedSession = {
          deviceId: target.deviceId,
          serial: target.serial,
          client,
          retired: true,
        };
        entry.handle = taskDriver(native, async () => {
          try {
            await native.close();
          } finally {
            this.sessions.delete(entry.serial);
            await unlock?.();
          }
        });
        this.sessions.set(entry.serial, entry);
        return entry.handle;
      }
      for (const old of this.sessions.values()) {
        if (old.deviceId === target.deviceId && old.serial !== target.serial) {
          old.retired = true;
          const oldUnlock = await lockDevice(old.serial);
          if (oldUnlock) {
            // A disconnected old transport may still need cleanup at shutdown. It cannot
            // affect the task on a new transport or be checked out again in this state.
            try {
              await this.discard(old).catch(() => undefined);
            } finally {
              await oldUnlock();
            }
          }
        }
      }
      let session = this.sessions.get(target.serial);
      if (session?.handle) throw new DriverError("unreachable");
      if (session && (session.retired || session.deviceId !== target.deviceId)) {
        await this.discard(session);
        session = undefined;
      }
      const create = async (): Promise<CachedSession> => {
        const fresh = {
          deviceId: target.deviceId,
          serial: target.serial,
          client: await connect(),
          retired: false,
        };
        this.sessions.set(fresh.serial, fresh);
        return fresh;
      };
      const scoped = (entry: CachedSession): DeviceDriver => {
        entry.handle = taskDriver(
          driver(entry.client),
          async (invalid) => {
            delete entry.handle;
            try {
              if (invalid || entry.retired) await this.discard(entry, invalid);
            } finally {
              await unlock?.();
            }
          },
          async () => {
            await this.discard(entry, true);
            return scoped(await create());
          },
        );
        return entry.handle;
      };
      return scoped(session ?? (await create()));
    } catch (error) {
      await unlock?.();
      throw error;
    }
  }
  private async discard(session: CachedSession, knownInvalid = false): Promise<void> {
    if (this.sessions.get(session.serial) !== session) return;
    session.retired = true;
    try {
      await session.client.deleteSession();
    } catch (error) {
      const failure = driverError(error, "deleteSession");
      if (!knownInvalid && failure.errorName !== "invalid session id") throw failure;
    }
    this.sessions.delete(session.serial);
  }
  describe(): Promise<DriverTools> {
    return readDriverTools();
  }
  async close(): Promise<void> {
    // Called after the device loops have drained. A different local collector may now own a
    // serial. Allow a bounded time to regain its lock, shared across all remaining devices.
    const deadline = performance.now() + (this.options.stopTimeoutMs ?? 10_000);
    let force = false;
    for (const session of this.sessions.values()) {
      if (session.handle) {
        session.retired = true;
        try {
          await session.handle.close();
        } catch {
          force = true;
        }
        continue;
      }
      let unlock = await lockDevice(session.serial);
      while (!unlock && performance.now() < deadline) {
        await realSleep(Math.min(100, deadline - performance.now()));
        unlock = await lockDevice(session.serial);
      }
      if (!unlock) {
        force = true;
        this.sessions.delete(session.serial);
        continue;
      }
      try {
        await this.discard(session);
      } catch {
        force = true;
      } finally {
        await unlock();
      }
    }
    const server = await this.server?.catch(() => undefined);
    this.sessions.clear();
    this.server = undefined;
    await server?.stop({ force });
  }
}
