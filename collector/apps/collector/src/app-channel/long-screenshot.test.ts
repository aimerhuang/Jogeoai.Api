import { PNG } from "pngjs";
import { describe, expect, it, vi } from "vitest";
import { appContractSchema } from "./contract.ts";
import type { DeviceDriver } from "./driver.ts";
import { parseHierarchy } from "./hierarchy.ts";
import { LongScreenshot, longScreenshotSchema } from "./long-screenshot.ts";
import { referenceContract } from "./test-fixtures.ts";

const viewport = { left: 8, top: 10, right: 88, bottom: 110 };
const area = {
  marker: { id: "chat" },
  viewport,
  masks: [{ left: 8, top: 10, right: 14, bottom: 110 }],
  hide: [{ id: "private" }],
};
const rule = {
  width: 96,
  height: 120,
  conversation: area,
  sources: { ...area, marker: { id: "panel" } },
  maxSwipes: 4,
  question: { id: "question" },
};
const contract = appContractSchema.parse({
  ...referenceContract(),
  completion: { marker: { id: "end" }, reveal: [] },
  longScreenshot: rule,
});
const pkg = contract.package;
function tree(kind: string, extra = "") {
  return parseHierarchy(`<hierarchy><node package="${pkg}" resource-id="${kind}" bounds="[0,0][96,120]"/>
    <node package="${pkg}" resource-id="private" bounds="[75,10][88,110]"/>${extra}</hierarchy>`);
}
const start = tree(
  "chat",
  `<node package="${pkg}" text="question" resource-id="question" bounds="[16,18][64,30]"/>`,
);
const end = tree("chat", `<node package="${pkg}" resource-id="end" bounds="[16,90][64,100]"/>`);
const panel = tree("panel");
function image(offset: number, repeat = false) {
  const png = new PNG({ width: 96, height: 120 });
  for (let y = 0; y < 120; y++)
    for (let x = 0; x < 96; x++) {
      const i = 4 * (y * 96 + x);
      png.data.writeUInt32BE(0x010203ff, i);
      png.data[i] = repeat ? y % 10 : (y - 10 + offset) % 256;
    }
  return PNG.sync.write(png);
}
function scenario(layout: NonNullable<typeof contract.longScreenshot> = rule) {
  let root = end,
    bytes = image(120);
  const change = (next: typeof root, png: Buffer) => {
    root = next;
    bytes = png;
  };
  const swipe = vi
    .fn()
    .mockImplementationOnce(() => change(tree("chat"), image(60)))
    .mockImplementationOnce(() => change(start, image(0)));
  const driver = {
    swipe,
    screenshotBytes: vi.fn(async () => bytes),
    foregroundPackage: vi.fn(async () => pkg),
  };
  const screen = {
    driver: driver as unknown as DeviceDriver,
    contract,
    assertHealthy: vi.fn(async () => {}),
    pause: vi.fn(async () => {}),
    snapshot: vi.fn(async () => root),
  };
  const controller = new AbortController();
  const shot = new LongScreenshot(screen, layout, controller.signal);
  return { shot, driver, screen, change, controller };
}

describe("reviewed long screenshot", () => {
  it("reconstructs every pixel row in order, appends the de-duplicated source sheet and masks both surfaces", async () => {
    const { shot, driver, change } = scenario();
    change(panel, image(220));
    await shot.source(panel, true);
    change(panel, image(285));
    await shot.source(panel, false);
    change(end, image(120));
    const png = PNG.sync.read(await shot.render("question", true));
    expect(driver.swipe).toHaveBeenCalledTimes(2);
    expect(driver.swipe).toHaveBeenCalledWith("down", 1, viewport, "screenshot");
    expect(png.width).toBe(80);
    expect(png.height).toBe(202 + 165);
    for (let y = 0; y < png.height; y++) {
      const row = y * png.width * 4;
      expect(png.data[row + 32]).toBe((y < 202 ? y + 8 : y - 202 + 220) % 256);
      expect(png.data.readUInt32BE(row)).toBe(0xffffffff);
      expect(png.data.readUInt32BE(row + 76 * 4)).toBe(0xffffffff);
    }
  });
  it("replaces header shadows in both directions even after a short final drag", async () => {
    const { shot, change, driver } = scenario({
      ...rule,
      conversation: { ...area, topShadow: 8, scrollBottom: 105 },
      sources: { ...rule.sources, topShadow: 8 },
    });
    const shaded = (offset: number) => {
      const png = PNG.sync.read(image(offset));
      png.data.fill(0, 10 * png.width * 4, 18 * png.width * 4);
      return PNG.sync.write(png);
    };
    change(panel, image(160));
    await shot.source(panel, true);
    change(panel, shaded(220));
    await shot.source(panel, false);
    change(end, shaded(70));
    const clipped = tree(
      "chat",
      `<node package="${pkg}" text="question" resource-id="question" bounds="[16,10][64,20]"/>`,
    );
    driver.swipe
      .mockReset()
      .mockImplementationOnce(() => change(clipped, shaded(10)))
      .mockImplementationOnce(() => change(start, shaded(0)));
    const png = PNG.sync.read(await shot.render("question", true));
    expect(driver.swipe).toHaveBeenCalledTimes(2);
    expect(png.height).toBe(312);
    for (let y = 0; y < png.height; y++)
      expect(png.data[y * png.width * 4 + 32]).toBe((y + 8) % 256);
  });
  it("rejects a join with less than 20% overlap outside the header shadow", async () => {
    const { shot, change, driver } = scenario({ ...rule, conversation: { ...area, topShadow: 8 } });
    change(end, image(73));
    driver.swipe.mockReset().mockImplementationOnce(() => change(start, image(0)));
    await expect(shot.render("question", false)).rejects.toThrow("no_overlap");
  });
  it("keeps the action row but excludes floating controls from earlier views", async () => {
    const layout = { ...rule, conversation: { ...area, scrollBottom: 95 } };
    const { shot, driver } = scenario(layout);
    const png = PNG.sync.read(await shot.render("question", false));
    expect(driver.swipe).toHaveBeenCalledWith("down", 1, { ...viewport, bottom: 95 }, "screenshot");
    expect(png.height).toBe(202);
    for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 32]).toBe(y + 8);
  });
  it.each(["inline", "static", "wide", "seam", "other changes", "foreign"])(
    "requires independent evidence of localized motion away from the join: %s",
    async (kind) => {
      const { shot, driver, screen } = scenario();
      const preview = (value: number) => {
        const png = PNG.sync.read(image(60));
        const top = kind === "seam" ? 70 : 90;
        for (let y = top; y < top + 10; y++) {
          for (let x = 20; x < (kind === "wide" ? 60 : 30); x++)
            png.data[(y * png.width + x) * 4] = value;
          if (kind === "other changes") png.data[(y * png.width + 50) * 4] = 251;
        }
        return PNG.sync.write(png);
      };
      driver.screenshotBytes
        .mockResolvedValueOnce(image(120))
        .mockResolvedValueOnce(preview(242))
        .mockResolvedValueOnce(preview(kind === "static" ? 242 : 243));
      if (kind === "foreign")
        driver.foregroundPackage.mockImplementation(async () =>
          screen.snapshot.mock.calls.length >= 5 ? "other" : pkg,
        );
      const result = shot.render("question", false);
      if (kind !== "inline") {
        await expect(result).rejects.toThrow(kind === "foreign" ? "unstable_frame" : "no_overlap");
        return;
      }
      const png = PNG.sync.read(await result);
      expect(png.height).toBe(202);
      for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 48]).toBe(y + 8);
    },
  );
  it("uses the previous view's measured animation when it pauses clipped at the bottom", async () => {
    const { shot, driver } = scenario();
    const moving = (v: number) => {
      const p = PNG.sync.read(image(15));
      for (let y = 90; y < 100; y++)
        for (let x = 20; x < 30; x++) p.data[(y * p.width + x) * 4] = v;
      return PNG.sync.write(p);
    };
    driver.screenshotBytes
      .mockResolvedValueOnce(image(75))
      .mockResolvedValueOnce(moving(240))
      .mockResolvedValueOnce(moving(241));
    const png = PNG.sync.read(await shot.render("question", false));
    expect(png.height).toBe(157);
    for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 48]).toBe(y + 8);
  });
  it("scales a composite over 30000 px as a whole instead of truncating the last source", async () => {
    const { shot, change } = scenario();
    change(panel, image(220));
    for (let i = 0; i < 300; i++) await shot.source(panel, true);
    change(end, image(120));
    const png = PNG.sync.read(await shot.render("question", true));
    expect([png.width, png.height]).toEqual([40, 15101]);
    expect(png.data[16]).toBe(8);
    expect(png.data[(png.height - 1) * png.width * 4 + 16]).toBe((220 + 98) % 256);
  });
  it.each([
    "wrong question",
    "wrong size",
    "changed screen",
    "foreign package",
    "cancelled",
    "blank",
    "ambiguous",
    "no overlap",
    "missing panel",
    "blocker",
  ])("fails closed: %s", async (kind) => {
    const { shot, driver, screen, change, controller } = scenario();
    if (kind === "wrong size") change(end, PNG.sync.write(new PNG({ width: 80, height: 120 })));
    if (kind === "changed screen")
      screen.snapshot.mockResolvedValueOnce(end).mockResolvedValueOnce(panel);
    if (kind === "foreign package") driver.foregroundPackage.mockResolvedValue("other.app");
    if (kind === "cancelled") controller.abort();
    if (kind === "blocker") screen.assertHealthy.mockRejectedValue(new Error("blocked"));
    if (kind === "blank") change(end, PNG.sync.write(new PNG({ width: 96, height: 120 })));
    if (kind === "ambiguous") {
      change(end, image(0, true));
      driver.swipe.mockReset().mockImplementation(() => change(start, image(0, true)));
    }
    if (kind === "no overlap")
      driver.swipe.mockReset().mockImplementation(() => change(start, image(0)));
    await expect(
      shot.render(kind === "wrong question" ? "other" : "question", kind === "missing panel"),
    ).rejects.toThrow();
    if (
      [
        "wrong size",
        "changed screen",
        "foreign package",
        "cancelled",
        "missing panel",
        "blocker",
      ].includes(kind)
    )
      expect(driver.swipe).not.toHaveBeenCalled();
  });
  it("rejects unreviewed geometry and missing mask declarations", () => {
    expect(longScreenshotSchema.safeParse(rule).success).toBe(true);
    for (const patch of [
      { height: 100 },
      { conversation: { ...area, scrollBottom: 70 } },
      { conversation: { ...area, scrollBottom: 111 } },
      { sources: { ...rule.sources, topShadow: 11 } },
      { conversation: { ...area, topShadow: 8, scrollBottom: 89 } },
      { width: 70 },
      { maxSwipes: 100 },
      { conversation: { ...area, masks: undefined } },
      { sources: { ...area, viewport: { ...viewport, left: 5 } } },
    ])
      expect(longScreenshotSchema.safeParse({ ...rule, ...patch }).success).toBe(false);
  });
});
