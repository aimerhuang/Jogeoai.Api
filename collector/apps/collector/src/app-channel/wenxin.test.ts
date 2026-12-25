import { mkdtemp, rm, readFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { PNG } from "pngjs";
import { describe, it, expect, vi } from "vitest";
import { AppAdapter } from "./adapter.ts";
import { parseBindings, resolveBindings } from "./bindings.ts";
import { appContractSchema, ContractSource } from "./contract.ts";
import { DeviceInspector } from "./devices.ts";
import { appRecordSchema, type AppRecord } from "./evidence.ts";
import { MockDriver, type MockNode } from "./mock-driver.ts";
import { resultSubmission } from "./node.ts";
import { disabledScreenRecorder } from "./recorder.ts";
import { bindingsFixture, emulatorA, fakeAdb, steppingClock } from "./test-fixtures.ts";
import { wenxinArticle, wenxinCropHash, wenxinAddress } from "./wenxin-links.ts";
import { parseHierarchy } from "./hierarchy.ts";
import { wenxinImage, wenxinToolbar, type WenxinRule } from "./wenxin.ts";

// Synthetic glyphs, not templates from an account or an App screenshot.
const size = 20;
function glyph(x: number, offset: number) {
  const bytes = Buffer.alloc(size * size);
  for (let i = 3; i < 17; i++) for (let j = 0; j < 4; j++) bytes[i * size + offset + j] = 1;
  return { x, mask: bytes.toString("base64") };
}
const rule: WenxinRule = {
  method: "wenxin",
  width: 1080,
  height: 900,
  size,
  copy: glyph(35, 4),
  companion: glyph(80, 11),
  search: { left: 920, right: 1020, height: 40 },
  maxSwipes: 3,
};
const area = { left: 0, top: 0, right: 1080, bottom: 420 };
function picture(ys: number[], search = true) {
  const im = new PNG({ width: rule.width, height: rule.height });
  im.data.fill(255);
  const paint = (x: number, y: number, value: number) => {
    const i = (y * rule.width + x) * 4;
    im.data.fill(value, i, i + 3);
  };
  for (const y of ys) {
    for (const g of [rule.copy, rule.companion])
      Buffer.from(g.mask, "base64").forEach((v, i) => {
        if (v) paint(g.x + (i % size), y - 10 + Math.floor(i / size), 0);
      });
    if (search)
      for (let j = -20; j < 20; j++)
        for (let x = 920; x < 1020; x++) paint(x, y + j, Math.abs(j) < 4 && x < 942 ? 70 : 240);
  }
  return im;
}
const screenshot = {
  width: rule.width,
  height: rule.height,
  maxSwipes: 3,
  question: { wenxinBubble: { right: 900, rgb: "caeeff", minHeight: 50, maxHeight: 100 } },
  conversation: {
    viewport: { ...area, top: 1 },
    marker: { className: "com.baidu.webkit.sdk.WebView" },
    masks: [],
    hide: [],
  },
};
// A tail on the right, dark question ink, and unique textured answer rows.
function screenshotFrame(top: boolean, scenario: Case, first: boolean) {
  const im = picture(top && scenario !== "shot_short" ? [] : [220]);
  const paint = (x: number, y: number, colour: number) =>
    im.data.writeUInt32BE(colour, 4 * (y * im.width + x));
  if (top && scenario !== "shot_missing") {
    const bubble = (start: number) => {
      for (let y = start; y < start + 60; y++)
        for (let x = 600; x < (y < start + 50 ? 880 : 900); x++)
          paint(x, y, x > 670 && x < 770 && y > start + 20 && y < start + 35 ? 0xff : 0xcaeeffff);
    };
    bubble(30);
    if (scenario === "shot_duplicate") bubble(140);
    if (!first) paint(700, 57, scenario === "shot_drift" ? 0xffffffff : 0x020202ff);
  }
  for (let y = 1; y < 420; y++) {
    const row = y + (top ? 0 : 280);
    if (row < 100 || row > 455) continue;
    paint(500, y, (row % 256) * 0x1000000 + 0x2244ff);
    if (top && row > 280 && row % 2 === 0)
      paint(501, y, scenario === "shot_gap" ? 0x777777ff : 0xfdfdfdff);
  }
  return PNG.sync.write(im);
}
const pkg = "com.baidu.newapp";
const fixture = () => ({
  version: 1,
  platformCode: "ernie",
  package: pkg,
  appVersions: ["1.0"],
  locale: "zh-Hans-CN",
  reviewedAt: "2025-01-01T00:00:00Z",
  loggedIn: { open: [{ tap: { id: "drawer" } }], marker: { id: "member" }, close: [] },
  blockers: {
    login_required: [{ id: "login" }],
    challenge_required: [{ id: "verify" }],
    rate_limited: [],
    emulator_rejected: [],
  },
  popups: [],
  newConversation: { steps: [{ tap: { text: "新建对话" } }], emptyMarker: { text: "Welcome" } },
  composer: { input: { id: "input" }, send: { id: "send" }, prepare: [] },
  completion: { marker: { id: "idle" }, reveal: [] },
  answer: rule,
  searchState: { queriesNotExposed: true },
});
const binding = {
  ...resolveBindings(parseBindings(bindingsFixture()))[0]!,
  platformCode: "ernie" as const,
  package: pkg,
  reviewedAppVersion: "1.0",
};

describe("Wenxin visual contract", () => {
  it("requires an explicit WebView question rule with the reviewed dimensions and no citation panel", () => {
    const base = { ...fixture(), longScreenshot: screenshot };
    expect(appContractSchema.safeParse(base).success).toBe(true);
    for (const patch of [
      { width: 1100 },
      { question: { id: "title" } },
      { sources: screenshot.conversation },
      { conversation: { ...screenshot.conversation, marker: { id: "title" } } },
      { question: { wenxinBubble: { ...screenshot.question.wenxinBubble, right: 1200 } } },
    ])
      expect(
        appContractSchema.safeParse({ ...base, longScreenshot: { ...screenshot, ...patch } })
          .success,
      ).toBe(false);
  });
  it("requires the dedicated package, a new chat, a positive greeting, login guard and disjoint glyphs", () => {
    const f = fixture();
    expect(appContractSchema.safeParse(f).success).toBe(true);
    for (const change of [
      { platformCode: "kimi" },
      {
        answer: { ...rule, links: { maxPages: 1 } },
        blockers: { ...f.blockers, challenge_required: [] },
      },
      { answer: { ...rule, links: { maxPages: 0 } } },
      {
        answer: {
          ...rule,
          links: {
            maxPages: 1,
            shares: [{ ...baike.profile, copy: { ...baike.profile.copy, x: rule.width } }],
          },
        },
      },
      { package: "com.other" },
      { newConversation: { steps: [{ back: true }], emptyMarker: { text: "Welcome" } } },
      { newConversation: { steps: f.newConversation.steps, emptyWhenAbsent: [{ id: "other" }] } },
      { blockers: { ...f.blockers, login_required: [] } },
      { answer: { ...rule, companion: rule.copy } },
      { answer: { ...rule, copy: { x: 30, mask: "AAAA" } } },
    ])
      expect(appContractSchema.safeParse({ ...f, ...change }).success).toBe(false);
  });
  it("refuses drift before opening a device even when the general version gate is off", async () => {
    const source = new ContractSource({ load: async () => appContractSchema.parse(fixture()) });
    const facts = {
      installedAppVersion: "1.0",
      deviceLocale: "zh-Hans-CN",
      now: new Date("2026-01-01"),
    };
    for (const change of [{ installedAppVersion: "2.0" }, { deviceLocale: "en-US" }])
      await expect(source.verified(binding, { ...facts, ...change })).rejects.toMatchObject({
        code: "app_contract_unverified",
      });
  });
  it("finds a moved action row only inside the viewport and rejects ambiguity, unknown icons and dimension drift", () => {
    expect(wenxinToolbar(picture([230, 525]), area, rule)).toEqual({
      y: 230,
      copyX: 45,
      searchX: 970,
    });
    expect(wenxinToolbar(picture([190], false), area, rule)?.searchX).toBeNull();
    expect(wenxinToolbar(picture([]), area, rule)).toBeUndefined();
    expect(() => wenxinToolbar(picture([205, 330]), area, rule)).toThrow();
    const bad = picture([180], false);
    bad.data.fill(0, 180 * 1080 * 4 + 935 * 4, 180 * 1080 * 4 + 975 * 4);
    expect(() => wenxinToolbar(bad, area, rule)).toThrow();
    expect(() => wenxinImage(PNG.sync.write(bad), { ...rule, width: 719 })).toThrow();
  });
});

describe("Wenxin web evidence", () => {
  it("accepts only complete article addresses and strips share metadata", () => {
    for (const url of [
      "https://baike.baidu.com/item/%E8%AF%8D/123",
      "https://m.sohu.com/a/123_456/",
      "https://zhuanlan.zhihu.com/p/123",
      "https://www.zhihu.com/question/12/answer/34",
      "https://post.m.smzdm.com/p/abc3/",
    ])
      expect(wenxinArticle(url + "?from=share#fragment", "词")).toBe(url);
    for (const url of [
      "https://baike.baidu.com/item/other/123",
      "https://baike.baidu.com/item/%ff/12",
      "https://zhuanlan.zhihu.com/p/12…",
      "https://m.sohu.com/a/123",
      "https://m.sohu.com.example.org/a/123_456/",
      "https://evil@m.sohu.com/a/123_456/",
      "https://www.zhihu.com/login?next=/question/123",
      "https://www.zhihu.com/../question/123",
      "https://www.zhihu.com/",
      "知乎 https://zhuanlan.zhihu.com/p/1",
      "www.zhihu.com/question/12",
      "javascript:alert(1)",
    ])
      expect(wenxinArticle(url, "词")).toBeNull();
  });
  it("ignores body links and ambiguous addresses", () => {
    const address = (id: number) =>
      `<node package="${pkg}" class="android.widget.TextView" bounds="[0,10][300,60]" text="https://zhuanlan.zhihu.com/p/${id}"/>`;
    const read = (xml: string) =>
      wenxinAddress(parseHierarchy(`<hierarchy>${xml}</hierarchy>`), 900, "A");
    expect(read(address(1) + address(2))).toBeNull();
    expect(read(`<node class="android.webkit.WebView">${address(1)}</node>`)).toBeNull();
    expect(read(address(1))).toBe("https://zhuanlan.zhihu.com/p/1");
  });
  it("allows one pixel of differential icon baseline and a narrower right-aligned capsule", () => {
    const image = picture([220]);
    for (let y = 240; y >= 200; y--) {
      const i = (y * rule.width + 80) * 4;
      image.data.copyWithin(i + 4 * rule.width, i, i + 80);
      image.data.fill(255, (y * rule.width + 920) * 4, (y * rule.width + 946) * 4);
      if (y >= 218 && y < 222)
        image.data.fill(45, (y * rule.width + 956) * 4, (y * rule.width + 967) * 4);
    }
    expect(wenxinToolbar(image, area, rule)).toEqual({ copyX: 45, searchX: 983, y: 220 });
    for (let y = 240; y >= 200; y--) {
      const i = (y * rule.width + 80) * 4;
      image.data.copyWithin(i + 4 * rule.width * 7, i, i + 80);
    }
    // A clearly separated icon is not the same row.
    expect(wenxinToolbar(image, area, rule)).toBeUndefined();
  });
});

// Distinct synthetic page/overlay crops. No screenshot, private mask or link is loaded.
function siteFixture(site: "baike" | "sohu") {
  const page = picture([]),
    sheet = picture([]);
  function paint(image: PNG, x: number, y: number, value: number) {
    const crop = { x, y, width: 20, height: 20 };
    for (let j = y; j < y + 20; j++)
      image.data.fill(value, (j * image.width + x) * 4, (j * image.width + x + 20) * 4);
    return { ...crop, sha256: wenxinCropHash(image, crop) };
  }
  const base = site === "baike" ? 30 : 90;
  const profile = {
    site,
    brand: paint(page, 30, 40, base),
    share: paint(page, 400, 700, base + 1),
    copy: paint(sheet, 150, 690, base + 2),
  };
  return { profile, page: PNG.sync.write(page), sheet: PNG.sync.write(sheet) };
}
const baike = siteFixture("baike"),
  sohu = siteFixture("sohu");

type Case =
  | "links"
  | "link_limit"
  | "link_ambiguous"
  | "link_lost_panel"
  | "link_gate"
  | "link_stale"
  | "link_unknown"
  | "link_mismatch"
  | "link_wrong_menu"
  | "seam"
  | "duplicate"
  | "favicon"
  | "shot_delayed"
  | "shot_short"
  | "shot_gate"
  | "shot_ok"
  | "shot_missing"
  | "shot_duplicate"
  | "shot_drift"
  | "shot_gap"
  | "shot_end_changed"
  | "normal"
  | "no_search"
  | "challenge"
  | "draft"
  | "stale"
  | "echo"
  | "short_panel"
  | "panel_gate"
  | "stuck_panel"
  | "panel_gap"
  | "moved"
  | "generating"
  | "login"
  | "missing"
  | "bad_drawer"
  | "bad_send"
  | "changed";
const taskId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
async function collect(scenario: Case) {
  const useLinks = scenario.startsWith("link");
  const capture = scenario.startsWith("shot_");
  let scrolled = false;
  let index = 0;
  const site = () => (index === 0 ? baike : sohu);
  const folder = await mkdtemp(join(tmpdir(), "wx-test-"));
  let stage = "home",
    draft = scenario === "draft" ? "Draft" : "",
    clipboard = "baseline",
    scroll = 0,
    frames = 0;
  const events: string[] = [];
  const questionText = "Synthetic question";
  const empty = PNG.sync.write(picture([])),
    full = PNG.sync.write(picture([220], scenario !== "no_search"));
  const control = (button: MockNode): MockNode[] => [
    ...Array.from({ length: 7 }, () => ({})),
    ...Array.from({ length: 7 }, () => ({ beside: true })),
    { ...button, beside: true },
  ];
  const panelTitles = () => {
    if (scenario === "seam") return scroll ? ["B", "B", "C"] : ["A", "B", "B"];
    if (scenario === "link_ambiguous" && events.includes("copy")) return ["A"];
    if (useLinks) return scroll ? ["A", "C"] : ["A", "A"];
    if (!scroll || scenario === "short_panel") return ["A", "B"];
    if (scenario === "duplicate") return ["B", "B"];
    return scenario === "panel_gap" ? ["C"] : ["B", "C"];
  };
  const nodes = (): MockNode[] => {
    if (scenario === "login") return [{ id: "login" }];
    if (stage === "home")
      return [
        { className: "com.baidu.webkit.sdk.WebView", height: 150 },
        {
          id: "drawer",
          beside: scenario !== "bad_drawer",
          onTap: () => {
            stage = "drawer";
          },
        },
      ];
    if (stage === "drawer")
      return [
        { id: "member" },
        {
          text: "新建对话",
          onTap: () => {
            stage = "empty";
            events.push("new");
          },
        },
      ];
    if (stage === "browser" || stage === "menu") {
      if (scenario === "link_gate") return [{ id: "verify" }];
      return [
        {
          className: "android.widget.TextView",
          text: index === 2 ? "https://zhuanlan.zhihu.com/p/123?share=xyz" : "browser",
        },
      ];
    }
    if (stage === "panel" && scenario === "panel_gate" && scroll) return [{ id: "verify" }];
    if (stage === "panel")
      return [
        {
          className: "android.widget.TextView",
          text: scenario === "seam" ? "搜索网页5条" : "搜索网页3条",
        },
        ...panelTitles().map((text) => ({
          className: "android.widget.FrameLayout",
          clickable: true,
          children: [{ className: "android.widget.TextView", text }],
        })),
      ];
    if (stage === "sent" && (scenario === "challenge" || scenario === "shot_gate"))
      return [{ id: "verify" }];
    const action =
      stage === "empty" && draft
        ? {
            id: "send",
            onTap: () => {
              stage = "sent";
              events.push("send");
            },
          }
        : { id: "idle" };
    const misplaced =
      (scenario === "bad_send" && action.id === "send") ||
      (scenario === "generating" && stage === "sent");
    const list = control(action);
    list[0] = { className: "com.baidu.webkit.sdk.WebView", height: 420 };
    list[1] = { text: stage === "empty" ? "Welcome" : "" };
    list[2] = {
      id: "input",
      text: draft,
      onText: (text) => {
        draft = text;
      },
    };
    if (misplaced) list.splice(11, 2);
    return list;
  };
  const base = new MockDriver({
    screen: () => ({ foreground: pkg, nodes: nodes() }),
    activate: () => {},
    terminate: () => {},
    home: () => {},
    swipe: (direction) => {
      if (capture && direction === "down") {
        scrolled = true;
        events.push("screenshot_drag");
      }
    },
    back: () => {
      if (stage === "browser" || stage === "menu") {
        events.push("back_to_list");
        stage = scenario === "link_lost_panel" ? "sent" : "panel";
        return;
      }
      if (scenario === "panel_gate") events.push("unsafe_back");
      if (scenario !== "stuck_panel") stage = "sent";
    },
    clipboard: () => clipboard,
  });
  const driver = Object.assign(base, {
    foregroundActivity: async () =>
      stage === "browser" || stage === "menu" ? ".BrowserActivity" : ".MainActivity",
    screenshotBytes: async () => {
      if (stage === "browser") return scenario === "link_unknown" ? empty : site().page;
      if (stage === "menu") return scenario === "link_wrong_menu" ? empty : site().sheet;
      if (stage !== "sent" || scenario === "missing") return empty;
      frames++;
      if (capture) {
        if (scenario === "shot_end_changed" && events.includes("copy"))
          return PNG.sync.write(picture([270]));
        if (scenario === "shot_delayed" && frames === 1) return empty;
        const first = frames === (scenario === "shot_delayed" ? 2 : 1);
        return screenshotFrame(first || scrolled || scenario === "shot_short", scenario, first);
      }
      if (scenario === "favicon") {
        const changing = picture([220]);
        changing.data[4 * (220 * 1080 + 930)] = frames;
        return PNG.sync.write(changing);
      }
      if (scenario === "moved" && frames > 2) return PNG.sync.write(picture([270]));
      if (scenario === "changed" && frames === 1) {
        const other = picture([220]);
        other.data[56] = 0;
        return PNG.sync.write(other);
      }
      return full;
    },
    swipeRegionUp: async () => {
      scroll++;
    },
    tapPoint: async (x: number, y: number) => {
      if (stage === "panel") {
        expect(x).toBe(540);
        expect([250, 450]).toContain(y);
        index = scroll + (y === 250 ? 0 : 1);
        events.push("open_" + index);
        stage = "browser";
        return;
      }
      if (stage === "browser") {
        expect([x, y]).toEqual([410, 710]);
        events.push("share_menu");
        stage = "menu";
        return;
      }
      if (stage === "menu") {
        expect([x, y]).toEqual([160, 700]);
        events.push("copy_link");
        stage = "browser";
        if (scenario !== "link_stale")
          clipboard =
            index === 0 && scenario !== "link_mismatch"
              ? "https://baike.baidu.com/item/A/123?from=share"
              : "https://m.sohu.com/a/321_987/#fragment";
        return;
      }
      expect(y).toBe(220);
      if (x === 970) {
        events.push("pages");
        scroll = 0;
        stage = "panel";
        return;
      }
      expect(x).toBe(45);
      events.push("copy");
      if (scenario !== "stale")
        clipboard = scenario === "echo" ? questionText : "Full answer\nSecond paragraph";
    },
  });
  const clock = steppingClock();
  const records: AppRecord[] = [];
  const adapter = new AppAdapter({
    features: { longScreenshot: capture },
    store: {
      recordDirectory: async () => folder,
      writeRecord: async (row) => {
        records.push(appRecordSchema.parse(row));
        return folder;
      },
      appendLedger: async () => {
        events.push("ledger");
      },
      markBindingRateLimited: async () => {},
      markPlatformUnavailable: async () => {},
    },
    drivers: { open: async () => driver },
    recorder: disabledScreenRecorder(clock.now),
    inspector: new DeviceInspector({
      runner: fakeAdb([emulatorA({ packages: { [pkg]: "1.0" } })]),
      devices: [binding.device],
    }),
    contracts: new ContractSource({
      load: async () =>
        appContractSchema.parse({
          ...fixture(),
          ...(capture ? { longScreenshot: screenshot } : {}),
          answer: useLinks
            ? {
                ...rule,
                links: {
                  maxPages: scenario === "link_limit" ? 1 : 3,
                  shares: [baike.profile, sohu.profile],
                },
              }
            : rule,
        }),
    }),
    timings: { completionTimeoutMs: 100, completionPollMs: 10, lookupPollMs: 1, stepTimeoutMs: 10 },
    scriptRevision: "fixture",
    now: clock.now,
    sleep: clock.sleep,
  });
  try {
    const outcome = await adapter.collect({
      batchId: "synthetic",
      assignedAt: clock.now(),
      binding,
      questionText,
      signal: new AbortController().signal,
      onSent: vi.fn(),
      task: { taskId, leaseVersion: 1 },
      onSendIntent: async () => {
        events.push("intent");
      },
      onConfirmedSend: async () => {
        events.push("confirmed");
      },
    });
    const png = records[0]?.longScreenshot
      ? PNG.sync.read(await readFile(join(folder, "answer.png")))
      : undefined;
    return { events, frames, scroll, outcome, record: records[0]!, png };
  } finally {
    await rm(folder, { recursive: true, force: true });
  }
}

describe("Wenxin leased collection", () => {
  it("rechecks a late question without a second send and crops a short reply without scrolling", async () => {
    for (const scenario of ["shot_delayed", "shot_short"] as const) {
      const { events, png } = await collect(scenario);
      expect(events.filter((e) => e === "send")).toHaveLength(1);
      expect(png?.height).toBe(scenario === "shot_short" ? 170 : 450);
      if (scenario === "shot_short") expect(events).not.toContain("screenshot_drag");
    }
  });
  it("does not treat a verification gate at the sent-bubble check as an optional capture error", async () => {
    const { events, outcome } = await collect("shot_gate");
    expect(outcome.failureCode).toBe("challenge_required");
    expect(events).toEqual(["new", "intent", "send", "confirmed", "ledger"]);
  });
  it("keeps the verified bubble and body but not the settled toolbar", async () => {
    const { record, events, png } = await collect("shot_ok");
    expect(events).toEqual([
      "new",
      "intent",
      "send",
      "confirmed",
      "ledger",
      "pages",
      "copy",
      "screenshot_drag",
    ]);
    expect(record.longScreenshot?.file).toBe("answer.png");
    expect(record.citations).toEqual([]);
    expect(record.searchPages).toHaveLength(3);
    expect(png?.height).toBe(280 + 200 - 30);
    expect(png?.data.readUInt32BE((25 * 1080 + 700) * 4)).toBe(0xff);
    for (let y = 100; y <= 455; y++) expect(png?.data[((y - 30) * 1080 + 500) * 4]).toBe(y % 256);
  });
  it.each([
    "shot_missing",
    "shot_duplicate",
    "shot_drift",
    "shot_gap",
    "shot_end_changed",
  ] as const)("preserves the answer but refuses a screenshot: %s", async (scenario) => {
    const { record, events } = await collect(scenario);
    expect(record.status).toBe("valid");
    expect(record.longScreenshot).toBeNull();
    expect(events.filter((e) => e === "send")).toHaveLength(1);
    if (!["shot_drift", "shot_gap"].includes(scenario))
      expect(events).not.toContain("screenshot_drag");
  });
  it("preserves all overlapping titles locally without passing them off as citations or query terms", async () => {
    const { events, record, outcome, scroll } = await collect("normal");
    expect(outcome.status).toBe("valid");
    expect(events).toEqual(["new", "intent", "send", "confirmed", "ledger", "pages", "copy"]);
    expect(scroll).toBe(1);
    expect(record).toMatchObject({
      answerText: "Full answer\nSecond paragraph",
      searchPages: ["A", "B", "C"],
      citationsStatus: "not_declared",
      citations: [],
      searchState: { webSearch: "on", searchQueries: null, queryAvailability: "not_exposed" },
    });
    const result = resultSubmission(record, {
      nodeId: "test",
      taskId,
      leaseVersion: 1,
      revision: "1",
      now: new Date(),
    });
    expect(result).not.toHaveProperty("searchPages");
    expect(result).not.toHaveProperty("searchPageDetails");
    expect(result.citations).toEqual([]);
  });
  it("resolves repeated titles at a swipe seam using the stated total", async () => {
    expect((await collect("seam")).record.searchPages).toEqual(["A", "B", "B", "B", "C"]);
  });
  it("keeps duplicate titles across a page boundary and marks all absent URLs", async () => {
    const { record } = await collect("duplicate");
    expect(record.searchPages).toEqual(["A", "B", "B"]);
    expect(record.searchPageDetails).toEqual(
      ["A", "B", "B"].map((title, index) => ({
        title,
        position: index + 1,
        url: null,
        urlStatus: "missing",
        method: null,
      })),
    );
    expect(appRecordSchema.safeParse({ ...record, searchPageDetails: undefined }).success).toBe(
      true,
    );
    expect(
      appRecordSchema.safeParse({
        ...record,
        searchPageDetails: record.searchPageDetails!.toReversed(),
      }).success,
    ).toBe(false);
    expect(
      appRecordSchema.safeParse({
        ...record,
        searchPageDetails: record.searchPageDetails!.map((v) => ({
          ...v,
          url: "https://www.zhihu.com/question/1",
        })),
      }).success,
    ).toBe(false);
  });
  it("keeps the answer and binds two identical titles to different pages, then reads the native Zhihu address", async () => {
    const { record, events } = await collect("links");
    expect(events.filter((e) => e.startsWith("open_"))).toEqual(["open_0", "open_1", "open_2"]);
    expect(events.indexOf("copy")).toBeLessThan(events.indexOf("copy_link"));
    expect(record).toMatchObject({
      status: "valid",
      answerText: "Full answer\nSecond paragraph",
      citationsStatus: "not_declared",
      citations: [],
      searchPages: ["A", "A", "C"],
      searchPageDetails: [
        {
          position: 1,
          title: "A",
          url: "https://baike.baidu.com/item/A/123",
          urlStatus: "found",
          method: "copy_link",
        },
        {
          position: 2,
          title: "A",
          url: "https://m.sohu.com/a/321_987/",
          urlStatus: "found",
          method: "copy_link",
        },
        {
          position: 3,
          title: "C",
          url: "https://zhuanlan.zhihu.com/p/123",
          urlStatus: "found",
          method: "address_bar",
        },
      ],
    });
    const submitted = resultSubmission(record, {
      nodeId: "test",
      taskId,
      leaseVersion: 1,
      revision: "1",
      now: new Date(),
    });
    expect(submitted.citations).toEqual([]);
    expect(JSON.stringify(submitted)).not.toContain("sohu.com");
  });
  it.each(["link_stale", "link_unknown", "link_mismatch", "link_wrong_menu"] as const)(
    "falls back without inventing a URL on %s",
    async (scenario) => {
      const { record, events } = await collect(scenario);
      expect(record.status).toBe("valid");
      expect(record.searchPageDetails?.[0]).toMatchObject({
        title: "A",
        url: null,
        urlStatus: "missing",
      });
      expect(record.searchPageDetails?.[2]?.url).toBe("https://zhuanlan.zhihu.com/p/123");
      if (scenario === "link_wrong_menu" || scenario === "link_unknown")
        expect(events).not.toContain("copy_link");
      if (scenario === "link_unknown") expect(events).not.toContain("share_menu");
    },
  );
  it("limits navigation and preserves unvisited rows", async () => {
    const { record, events } = await collect("link_limit");
    expect(events.filter((e) => e.startsWith("open_"))).toEqual(["open_0"]);
    expect(record.searchPageDetails?.map((item) => item.urlStatus)).toEqual([
      "found",
      "missing",
      "missing",
    ]);
  });
  it("does not open a row if the panel can match either of two equal titles", async () => {
    const { record, events } = await collect("link_ambiguous");
    expect(record.status).toBe("valid");
    expect(events).not.toContain("open_0");
    expect(record.searchPageDetails?.every((row) => row.url === null)).toBe(true);
  });
  it("never presses Back again when the panel did not return", async () => {
    const { record, events, outcome } = await collect("link_lost_panel");
    expect(outcome.failureCause).toBe("wenxin_panel_not_restored");
    expect(record.searchPages).toEqual(["A", "A", "C"]);
    expect(events.at(-1)).toBe("back_to_list");
  });
  it("stops on a verification screen without Back or another send, retaining titles", async () => {
    const { record, events } = await collect("link_gate");
    expect(record.failureCode).toBe("challenge_required");
    expect(record.searchPages).toEqual(["A", "A", "C"]);
    expect(events.at(-1)).toBe("open_0");
    expect(events.filter((e) => e === "send")).toHaveLength(1);
  });
  it("ignores late favicon pixels without ignoring changes in the answer", async () => {
    const { outcome, frames } = await collect("favicon");
    expect(outcome.status).toBe("valid");
    expect(frames).toBe(4);
  });
  it("permits a blank search region without guessing search was turned off", async () => {
    const { record, events } = await collect("no_search");
    expect(record).toMatchObject({
      status: "valid",
      searchPages: [],
      searchState: { webSearch: "unknown" },
    });
    expect(events).not.toContain("pages");
  });
  it("waits for stable WebView pixels even when the native hierarchy is unchanged", async () => {
    const { frames, outcome } = await collect("changed");
    expect(outcome.status).toBe("valid");
    expect(frames).toBe(5);
  });
  it.each(["draft", "login", "bad_send", "bad_drawer"] as const)(
    "never sends on %s",
    async (scenario) => {
      const { outcome, events } = await collect(scenario);
      expect(outcome.phase).toBe("pre_send");
      expect(events).not.toContain("intent");
      expect(events).not.toContain("send");
    },
  );
  it.each([
    ["stale", "clipboard_unchanged"],
    ["echo", "answer_empty_or_echo"],
    ["short_panel", "citation_count"],
    ["panel_gap", "wenxin_search_gap"],
    ["stuck_panel", "source_panel_still_open"],
    ["moved", "wenxin_row_moved"],
    ["missing", "answer_end_not_visible"],
    ["generating", "completion_deadline"],
  ] as const)("fails closed without resending on %s", async (scenario, cause) => {
    const { outcome, events } = await collect(scenario);
    expect(outcome).toMatchObject({ phase: "post_send", failureCause: cause, status: "failed" });
    expect(events.filter((v) => v === "send")).toHaveLength(1);
  });
  it("does not go back or copy through verification during a search read", async () => {
    const { outcome, events } = await collect("panel_gate");
    expect(outcome.failureCode).toBe("challenge_required");
    expect(events.at(-1)).toBe("pages");
  });
  it("never touches a verification gate", async () => {
    const { outcome, events } = await collect("challenge");
    expect(outcome.failureCode).toBe("challenge_required");
    expect(events.at(-1)).toBe("ledger");
  });
});
