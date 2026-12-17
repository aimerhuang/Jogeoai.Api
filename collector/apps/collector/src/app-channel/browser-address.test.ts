import { describe, expect, it } from "vitest";
import { browserAddress, dismissExternalPrompt } from "./browser-address.ts";
import type { Selector, UiElement } from "./driver.ts";

const app = "test.chat";
const browser = "test.browser";
const destination = "https://example.test/articles/123?q=h2";
const rule = {
  open: { desc: "Open" },
  package: browser,
  address: { id: "url" },
  chooserOption: { text: "Browser" },
};
async function run(
  next: string,
  url = destination,
  onlyOnce = true,
  blocked = false,
  selected = false,
  alreadyOpen = false,
) {
  let pkg = alreadyOpen ? next : app;
  let polls = 0;
  const tapped: string[] = [];
  const key = (s: Selector) => s.id ?? s.desc ?? s.text!;
  const find = async (s: Selector) => {
    const id = key(s);
    if (pkg === "android" && id === "android:id/button_once" && !onlyOnce) return undefined;
    return { ref: id } as UiElement;
  };
  const address = await browserAddress({
    rule: {
      ...rule,
      ...(alreadyOpen ? { open: undefined } : {}),
      ...(selected ? { chooserSelected: { id: "android:id/title", text: "使用浏览器打开" } } : {}),
    },
    app,
    find,
    driver: {
      foregroundPackage: async () => pkg,
      tap: async (el) => {
        tapped.push(el.ref);
        if (el.ref === "Open") pkg = next;
        if (el.ref === "android:id/button_once") pkg = browser;
      },
      readText: async () => url,
    },
    healthy: async (expected) => expected === pkg && !(blocked && pkg === browser),
    pause: async () => {
      polls++;
    },
    expired: () => polls >= 8,
  });
  return { address, tapped };
}
describe("reading a source through Android's browser address field", () => {
  it("reads a stable current resolver handoff without selecting or opening the browser", async () => {
    let reads = 0;
    const result = await browserAddress({
      app,
      rule: { ...rule, open: undefined },
      driver: {
        foregroundPackage: async () => "android",
        tap: async () => {
          throw Error("unexpected tap");
        },
        readText: async () => "",
      },
      find: async () => ({ ref: "control" }) as UiElement,
      healthy: async () => true,
      expired: () => false,
      pause: async () => {
        throw Error("unexpected wait");
      },
      resolverAddress: async () => {
        reads++;
        return destination;
      },
    });
    expect(result).toBe(destination);
    expect(reads).toBe(2);
  });

  it("refocuses a replaced address field instead of accepting two reads across a gap", async () => {
    let poll = 0;
    let taps = 0;
    const address = await browserAddress({
      app,
      rule: { ...rule, open: undefined },
      driver: {
        foregroundPackage: async () => browser,
        tap: async () => {
          taps++;
        },
        readText: async () => (taps === 1 ? "https://old.example/" : destination),
      },
      find: async () => (poll === 2 ? undefined : ({ ref: "url" } as UiElement)),
      healthy: async () => true,
      pause: async () => {
        poll++;
      },
      expired: () => poll >= 8,
    });
    expect(address).toBe(destination);
    expect(taps).toBe(2);
  });

  async function readWithDialog({
    title = "连接问题",
    message = "net::ERR_EMPTY_RESPONSE",
    extra = "",
    persists = false,
    showing = true,
    owner = "com.android.browser",
  } = {}) {
    const pkg = "com.android.browser";
    const okId = "android:id/button1",
      titleId = "android:id/alertTitle";
    const view = (id: string, text: string, cls = "android.widget.TextView") =>
      `<${cls} resource-id="${id}" text="${text}" package="${owner}" />`;
    const xml =
      "<hierarchy>" +
      view(titleId, title) +
      view("android:id/message", message) +
      view(okId, "确定", "android.widget.Button") +
      extra +
      "</hierarchy>";
    const tapped: string[] = [];
    let polls = 0,
      titleReads = 0,
      timedOutInBrowser = false;
    const address = await browserAddress({
      rule: { ...rule, package: pkg, open: undefined },
      app,
      find: async (s) => {
        if (s.id === titleId) ++titleReads;
        if ((s.id === "url" && !showing) || (showing && (s.id === okId || s.id === titleId)))
          return {
            ref: s.id,
            text: s.id === titleId ? title : s.id === okId ? "确定" : "",
          } as UiElement;
        return undefined;
      },
      driver: {
        foregroundPackage: async () => pkg,
        readText: async () => destination,
        hierarchy: async () => xml,
        tap: async (e) => {
          tapped.push(e.ref);
          if (e.ref === okId && !persists) showing = false;
        },
      },
      healthy: async (allowed) => allowed === pkg,
      expired: () => polls >= 6,
      onBrowserTimeout: () => {
        timedOutInBrowser = true;
      },
      pause: async () => {
        polls++;
      },
    });
    return { address, tapped, titleReads, timedOutInBrowser };
  }
  it("acknowledges the reviewed empty-response notification once and reads the failed URL", async () => {
    expect(await readWithDialog()).toMatchObject({
      address: destination,
      tapped: ["android:id/button1", "url"],
    });
    expect(await readWithDialog({ showing: false })).toMatchObject({
      address: destination,
      titleReads: 0,
    });
  });
  it.each([
    "ERR_NAME_NOT_RESOLVED",
    "ERR_CONNECTION_REFUSED",
    "ERR_CONNECTION_TIMED_OUT",
    "ERR_INTERNET_DISCONNECTED",
  ])("accepts the exact browser network error %s", async (code) => {
    expect(await readWithDialog({ message: "net::" + code })).toMatchObject({
      address: destination,
      tapped: ["android:id/button1", "url"],
    });
  });
  it.each([
    { title: "安全警告" },
    { message: "net::ERR_CERT_AUTHORITY_INVALID" },
    { message: "需要授权" },
    { owner: "com.example.app" },
    { message: "net::ERR_CONNECTION_REFUSED 仍要继续吗？" },
    { extra: '<android.widget.Button resource-id="android:id/button2" text="取消"/>' },
    { extra: '<android.widget.Button resource-id="android:id/button3" text="详情"/>' },
    { extra: '<android.widget.TextView resource-id="android:id/alertTitle" text="连接问题" />' },
  ])("preserves unknown, certificate, permission and multi-control dialogs (%o)", async (opts) => {
    expect(await readWithDialog(opts)).toMatchObject({
      address: undefined,
      tapped: [],
      timedOutInBrowser: false,
    });
  });
  it("never taps a persistent network dialog twice or treats it as a closable error page", async () => {
    expect(await readWithDialog({ persists: true })).toMatchObject({
      address: undefined,
      tapped: ["android:id/button1"],
      timedOutInBrowser: false,
    });
  });
  it.each([
    [app, true, true, ["取消"]],
    [app, false, true, []],
    [app, true, false, []],
    [browser, true, true, []],
  ] as const)(
    "declines a reviewed source-page redirect only in the owning app",
    async (pkg, shown, safe, expected) => {
      const tapped: string[] = [];
      await dismissExternalPrompt({
        app,
        rule: { ...rule, externalPrompt: { text: "Open another app" } },
        healthy: async () => safe,
        find: async (s) =>
          s.text !== "Open another app" || shown ? ({ ref: s.text } as UiElement) : undefined,
        driver: {
          foregroundPackage: async () => pkg,
          tap: async (el) => {
            tapped.push(el.ref);
          },
          readText: async () => "",
        },
      });
      expect(tapped).toEqual(expected);
    },
  );
  it("chooses the reviewed browser just once and reads the focused address", async () => {
    expect(await run("android")).toEqual({
      address: destination,
      tapped: ["Open", "Browser", "android:id/button_once", "url"],
    });
  });
  it("reads a PDF handed straight to the reviewed Android resolver", async () => {
    expect(await run("android", destination, true, false, true, true)).toEqual({
      address: destination,
      tapped: ["android:id/button_once", "url"],
    });
    expect((await run("other", destination, true, false, true, true)).tapped).toEqual([]);
  });
  it("reads directly when Android already opens the reviewed browser", async () => {
    expect(await run(browser)).toEqual({ address: destination, tapped: ["Open", "url"] });
  });
  it("reads the source handed directly to the default browser even if its page fails to load", async () => {
    const unavailable = "https://news.example.test/removed?article=84#section";
    expect(await run(browser, unavailable, true, false, false, true)).toEqual({
      address: unavailable,
      tapped: ["url"],
    });
  });
  it("confirms the reviewed browser just once when the resolver names it as the current choice", async () => {
    expect(await run("android", destination, true, false, true)).toEqual({
      address: destination,
      tapped: ["Open", "android:id/button_once", "url"],
    });
  });
  it("leaves unrelated packages, system dialogs and blockers untouched", async () => {
    expect(await run("another.app")).toEqual({ address: undefined, tapped: ["Open"] });
    expect(await run("android", destination, false)).toEqual({
      address: undefined,
      tapped: ["Open"],
    });
    expect(await run(browser, destination, true, true)).toEqual({
      address: undefined,
      tapped: ["Open"],
    });
  });
  it.each([
    "https://example.test/login",
    "https://example.test/sign-in",
    "https://example.test/captcha",
    "https://example.test/rate_limited",
  ])(
    "reads the external address without touching the landing page controls (%s)",
    async (value) => {
      expect(await run(browser, value, true, false, false, true)).toEqual({
        address: value,
        tapped: ["url"],
      });
    },
  );
  it.each(["example.test/a", "about:blank", "https://user:pw@example.test/private"])(
    "discards an incomplete or non-source address",
    async (value) => {
      expect((await run(browser, value)).address).toBeUndefined();
    },
  );
});
