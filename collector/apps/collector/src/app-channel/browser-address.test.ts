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
    "example.test/a",
    "about:blank",
    "https://example.test/login",
    "https://user:pw@example.test/private",
  ])("discards an incomplete or non-source address", async (value) => {
    expect((await run(browser, value)).address).toBeUndefined();
  });
});
