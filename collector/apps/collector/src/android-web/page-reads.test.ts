import { existsSync } from "node:fs";
import { setTimeout as delay } from "node:timers/promises";
import { chromium, type Browser, type BrowserContext } from "playwright";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { choosePageReads, inOrder, sentTogether } from "../concurrent-reads.ts";
import { configSchema, contractSchema, sites, type Lease } from "./contracts.ts";
import { foregroundPages } from "./device.ts";
import { checkPage, readAnswer } from "./page.ts";

const selectors = {
  signedIn: ".account",
  login: ".gate",
  challenge: ".challenge",
  rateLimited: ".limit",
  mode: ".mode",
  composer: "textarea",
  send: "button",
  user: ".user",
  assistant: ".assistant",
  body: ".body",
  complete: ".done",
  generating: ".stream",
};
const contract = (override: Partial<typeof selectors> = {}) =>
  contractSchema.parse({
    platformCode: "kimi",
    version: "synthetic-v1",
    reviewedAt: new Date().toISOString(),
    browserVersion: "9",
    selectors: { ...selectors, ...override },
  });

// A DevTools link as `choosePageReads` sees it: only the browser-level session it times.
function link(send: () => Promise<unknown>) {
  const detach = vi.fn(async () => {});
  const context = {
    browser: () => ({ newBrowserCDPSession: async () => ({ send, detach }) }),
  } as unknown as BrowserContext;
  return { context, detach };
}
const page = (context: BrowserContext) =>
  ({ context: () => context }) as unknown as Parameters<typeof sentTogether>[0];

describe("order of page reads", () => {
  it("starts each read only when asked unless the link sends them together", async () => {
    const started: number[] = [];
    const reads = [0, 1, 2].map((index) => async () => {
      started.push(index);
      return index;
    });
    const lazy = inOrder(false, reads);
    expect(started).toEqual([]);
    expect(await lazy[0]!()).toBe(0);
    expect(started).toEqual([0]);

    started.length = 0;
    const eager = inOrder(true, reads);
    expect(started).toEqual([0, 1, 2]);
    expect(await Promise.all(eager.map((read) => read()))).toEqual([0, 1, 2]);
    expect(started).toEqual([0, 1, 2]);
  });

  it("keeps an earlier verdict when a later read sent together fails first", async () => {
    const reads = inOrder(true, [
      async () => {
        await delay(20);
        return "first";
      },
      () => Promise.reject(new Error("later read failed")),
    ]);
    expect(await reads[0]!()).toBe("first");
    await expect(reads[1]!()).rejects.toThrow("later read failed");
  });
});

describe("choosing how a link sends page reads", () => {
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  afterEach(() => warn.mockClear());
  afterAll(() => warn.mockRestore());

  it("sends together on a link that answers a burst in one round trip, and times it once", async () => {
    const passThrough = link(() => delay(15));
    await choosePageReads(passThrough.context, "link-pass-through");
    expect(sentTogether(page(passThrough.context))).toBe(true);
    expect(passThrough.detach).toHaveBeenCalledTimes(1);
    expect(JSON.parse(warn.mock.calls[0]![0] as string)).toMatchObject({
      event: "android_web_page_reads",
      link: "link-pass-through",
      mode: "together",
    });

    // A later connection of the same link reuses the verdict without timing it again.
    const again = link(() => Promise.reject(new Error("must not be timed again")));
    await choosePageReads(again.context, "link-pass-through");
    expect(sentTogether(page(again.context))).toBe(true);
    expect(again.detach).not.toHaveBeenCalled();
    expect(warn).toHaveBeenCalledTimes(1);
  });

  it("keeps one-by-one reads on a link that holds a burst back", async () => {
    let inFlight = 0;
    const coalescing = link(async () => {
      inFlight += 1;
      // Alone a command returns at once; in a burst each one waits for a delayed ACK.
      await delay(inFlight > 1 ? 40 : 2);
      inFlight -= 1;
    });
    await choosePageReads(coalescing.context, "link-coalescing");
    expect(sentTogether(page(coalescing.context))).toBe(false);
    expect(JSON.parse(warn.mock.calls[0]![0] as string)).toMatchObject({ mode: "sequential" });
  });

  it("follows a configured mode without timing the link", async () => {
    const unused = () => Promise.reject(new Error("must not be timed"));
    const forced = link(unused);
    await choosePageReads(forced.context, "link-forced", "together");
    expect(sentTogether(page(forced.context))).toBe(true);
    const held = link(unused);
    await choosePageReads(held.context, "link-pass-through", "sequential");
    expect(sentTogether(page(held.context))).toBe(false);
    expect(warn).not.toHaveBeenCalled();
    expect(forced.detach).not.toHaveBeenCalled();
  });

  it("keeps one-by-one reads when the link cannot be timed and times it on the next connection", async () => {
    const broken = link(() => Promise.reject(new Error("closed")));
    await choosePageReads(broken.context, "link-retried");
    expect(sentTogether(page(broken.context))).toBe(false);
    expect(broken.detach).toHaveBeenCalledTimes(1);
    const detached = { browser: () => null } as unknown as BrowserContext;
    await choosePageReads(detached, "link-retried");
    expect(sentTogether(page(detached))).toBe(false);
    expect(warn).not.toHaveBeenCalled();

    const healthy = link(() => delay(15));
    await choosePageReads(healthy.context, "link-retried");
    expect(sentTogether(page(healthy.context))).toBe(true);
  });

  it("accepts the two optional node settings and rejects values outside their range", () => {
    const config = {
      api: "https://api.example.com/",
      nodeId: "node-1",
      adb: "adb",
      ldconsole: "ldconsole",
      vmRoot: "vms",
      spool: "spool",
      devices: [
        {
          deviceId: "AI-01",
          index: 1,
          instanceUuid: "00000000-0000-4000-8000-000000000001",
          browserPackage: "com.android.browser",
          bindings: [
            {
              bindingId: "00000000-0000-4000-8000-000000000002",
              tenantId: "00000000-0000-4000-8000-000000000003",
              siteId: "00000000-0000-4000-8000-000000000004",
              platformCode: "kimi",
              contract: "kimi.json",
            },
          ],
        },
      ],
    };
    const base = configSchema.safeParse(config);
    // The fixture only has to be a valid configuration without the new settings.
    if (!base.success) throw new Error(JSON.stringify(base.error.issues));
    expect(base.data.pageReads).toBeUndefined();
    expect(base.data.bindingIntervalMs).toBeUndefined();
    expect(
      configSchema.parse({ ...config, pageReads: "together", bindingIntervalMs: 500 }),
    ).toMatchObject({ pageReads: "together", bindingIntervalMs: 500 });
    for (const invalid of [
      { pageReads: "parallel" },
      { bindingIntervalMs: 499 },
      { bindingIntervalMs: 60_001 },
      { bindingIntervalMs: 1000.5 },
    ])
      expect(configSchema.safeParse({ ...config, ...invalid }).success).toBe(false);
  });
});

const edge = "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const executablePath = existsSync(chromium.executablePath()) ? chromium.executablePath() : edge;
describe.skipIf(!existsSync(executablePath)).each(["sequential", "together"] as const)(
  "synthetic mobile page read %s",
  (mode) => {
    let browser: Browser, context: BrowserContext;
    const shell =
      "<span class=account>account</span><span class=mode>mode</span><textarea></textarea><button>send</button>";
    const answer =
      "<div class=user>合成示例</div><div class=assistant><div class=body>独立完整回答</div><span class=done>done</span></div>";
    const open = async (html: string) => {
      const opened = await context.newPage();
      await opened.route("**/*", (route) =>
        route.fulfill({ contentType: "text/html; charset=utf-8", body: html }),
      );
      await opened.goto(sites.kimi);
      return opened;
    };
    beforeAll(async () => {
      browser = await chromium.launch({ executablePath, headless: true });
    });
    afterAll(async () => {
      await browser?.close();
    });
    beforeEach(async () => {
      context = await browser.newContext();
      await choosePageReads(context, "synthetic", mode);
    });
    afterEach(async () => {
      await context?.close();
    });

    it("uses the configured order", async () => {
      expect(sentTogether(await open(shell))).toBe(mode === "together");
    });

    it.each([
      ["<i class=challenge>c</i><i class=gate>g</i><i class=limit>l</i>", "challenge_required"],
      ["<i class=gate>g</i><i class=limit>l</i>", "login_required"],
      ["<i class=limit>l</i>", "rate_limited"],
    ])("reports the first visible blocker of %s", async (blockers, code) => {
      await expect(checkPage(await open(shell + blockers), contract())).rejects.toThrow(code);
    });

    it("accepts a ready page and rejects one without its signed-in or mode marker", async () => {
      await expect(checkPage(await open(shell), contract())).resolves.toBeUndefined();
      // No signed-in marker and no blocker: the page was not read. No mode: the contract no longer fits.
      for (const [missing, code] of [
        ["<span class=account>account</span>", "page_unreadable"],
        ["<span class=mode>mode</span>", "contract_invalid"],
      ])
        await expect(
          checkPage(await open(shell.replace(missing!, "")), contract()),
        ).rejects.toThrow(code);
    });

    it("lets a visible blocker win over a later marker that cannot be read", async () => {
      const unreadable = contract({ mode: "span[" });
      await expect(
        checkPage(await open(shell + "<i class=challenge>c</i>"), unreadable),
      ).rejects.toThrow("challenge_required");
      await expect(checkPage(await open(shell), unreadable)).rejects.not.toThrow(
        /challenge_required|login_required|rate_limited|contract_invalid/u,
      );
    });

    it(
      "reads a finished answer and refuses one that is still being written",
      { timeout: 20_000 },
      async () => {
        const lease = {
          promptText: "合成示例",
          executionDeadlineAt: new Date(Date.now() + 60_000).toISOString(),
        } as Lease;
        const sent = vi.fn(async () => {});
        const signal = new AbortController().signal;
        expect(
          await readAnswer(await open(shell + answer), contract(), lease, sent, signal),
        ).toMatchObject({ answerText: "独立完整回答", sourceStatus: "not_exposed" });
        expect(sent).toHaveBeenCalledTimes(1);

        const writing = contractSchema.parse({ ...contract(), answerWaitSeconds: 3 });
        await expect(
          readAnswer(
            await open(shell + answer + "<i class=stream>…</i>"),
            writing,
            lease,
            sent,
            signal,
          ),
        ).rejects.toThrow("answer_incomplete");
      },
    );

    it("lists the pages the browser is showing in their original order", async () => {
      const pages = [await open(shell), await open(shell)];
      await pages[1]!.evaluate(
        "Object.defineProperty(document, 'visibilityState', { get: () => 'hidden' })",
      );
      expect(await foregroundPages(pages)).toEqual([pages[0]]);
      expect(await foregroundPages([])).toEqual([]);
    });
  },
);
