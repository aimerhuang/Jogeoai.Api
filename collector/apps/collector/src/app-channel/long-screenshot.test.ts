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
  it("keeps only the verified question box above the masked answer, even with a legacy sheet layout", async () => {
    const { shot, driver } = scenario();
    const png = PNG.sync.read(await shot.render("question"));
    expect(driver.swipe).toHaveBeenCalledTimes(2);
    expect(driver.swipe).toHaveBeenCalledWith("down", 1, viewport, "screenshot");
    expect(png.width).toBe(80);
    expect(png.height).toBe(192);
    for (let y = 0; y < png.height; y++) {
      const row = y * png.width * 4;
      expect(png.data[row + 32]).toBe(y + 8);
      expect(png.data[row + 60 * 4]).toBe(y < 12 ? 255 : y + 8);
      expect(png.data.readUInt32BE(row)).toBe(0xffffffff);
      expect(png.data.readUInt32BE(row + 76 * 4)).toBe(0xffffffff);
    }
  });
  it("does not upload an answer alone when a privacy mask covers the question", async () => {
    const { shot, change } = scenario({
      ...rule,
      conversation: {
        ...area,
        masks: [...area.masks, { left: 16, top: 18, right: 64, bottom: 30 }],
      },
    });
    change(
      tree(
        "chat",
        `<node package="${pkg}" text="question" resource-id="question" bounds="[16,18][64,30]"/>
      <node package="${pkg}" resource-id="end" bounds="[16,90][64,100]"/>`,
      ),
      image(0),
    );
    await expect(shot.render("question")).rejects.toThrow("blank_question");
  });
  it("keeps the complete question once across a shadowed join after a short final drag", async () => {
    const { shot, change, driver } = scenario({
      ...rule,
      conversation: { ...area, topShadow: 8, scrollBottom: 105 },
    });
    const shaded = (offset: number) => {
      const png = PNG.sync.read(image(offset));
      png.data.fill(0, 10 * png.width * 4, 18 * png.width * 4);
      return PNG.sync.write(png);
    };
    change(end, shaded(70));
    const clipped = tree(
      "chat",
      `<node package="${pkg}" text="question" resource-id="question" bounds="[16,10][64,20]"/>`,
    );
    driver.swipe
      .mockReset()
      .mockImplementationOnce(() => change(clipped, shaded(10)))
      .mockImplementationOnce(() => change(start, shaded(0)));
    const png = PNG.sync.read(await shot.render("question"));
    expect(driver.swipe).toHaveBeenCalledTimes(2);
    expect(png.height).toBe(142);
    for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 32]).toBe(y + 8);
  });
  it.each([8, 9, 40])(
    "ignores repeated questions only outside the chat column: %i",
    async (right) => {
      const { shot, change } = scenario();
      change(
        tree(
          "chat",
          `<node package="${pkg}" text="question" resource-id="question" bounds="[1,18][${right},30]"/>
         <node package="${pkg}" text="question" resource-id="question" bounds="[16,18][64,30]"/>
         <node package="${pkg}" resource-id="end" bounds="[16,90][64,100]"/>`,
        ),
        image(0),
      );
      const result = shot.render("question");
      if (right === viewport.left) expect(PNG.sync.read(await result).height).toBe(72);
      else await expect(result).rejects.toThrow("ambiguous_question");
    },
  );
  it("rejects a join with less than 20% overlap outside the header shadow", async () => {
    const { shot, change, driver } = scenario({ ...rule, conversation: { ...area, topShadow: 8 } });
    change(end, image(73));
    driver.swipe.mockReset().mockImplementationOnce(() => change(start, image(0)));
    await expect(shot.render("question")).rejects.toThrow("no_overlap");
  });
  it("rejects a citation sheet overlay even if the chat marker is still visible", async () => {
    const { shot, change, driver } = scenario();
    change(
      tree("chat", `<node package="${pkg}" resource-id="${pkg}:id/bottom_sheet_title"/>`),
      image(120),
    );
    await expect(shot.render("question")).rejects.toThrow("unexpected_screen");
    expect(driver.screenshotBytes).not.toHaveBeenCalled();
  });
  it("masks a separate citation entry without erasing neighboring answer rows", async () => {
    const { shot, change } = scenario();
    change(
      tree(
        "chat",
        `<node package="${pkg}" text="question" resource-id="question" bounds="[16,18][64,30]"/>
      <node package="${pkg}" resource-id="${pkg}:id/ll_reference_title" bounds="[16,50][64,60]"/>
      <node package="${pkg}" resource-id="end" bounds="[16,90][64,100]"/>`,
      ),
      image(0),
    );
    const png = PNG.sync.read(await shot.render("question"));
    expect(png.height).toBe(72);
    for (let y = 0; y < png.height; y++)
      expect(png.data[y * png.width * 4 + 32]).toBe(y >= 32 && y < 42 ? 255 : y + 8);
  });
  it.each([false, true])("masks source button icons but not sibling text: %s", async (hasText) => {
    const { shot, change } = scenario();
    change(
      tree(
        "chat",
        `<node package="${pkg}" text="question" resource-id="question" bounds="[16,18][64,30]"/>
        <node package="${pkg}" clickable="true" bounds="[16,46][72,66]">
          <node package="${pkg}" text="${hasText ? "answer" : ""}" bounds="[16,50][30,60]"/>
          <node package="${pkg}" resource-id="${pkg}:id/ll_reference_title" bounds="[32,50][64,60]"/>
        </node>
        <node package="${pkg}" resource-id="end" bounds="[16,90][64,100]"/>`,
      ),
      image(0),
    );
    const png = PNG.sync.read(await shot.render("question"));
    for (let y = 0; y < png.height; y++) {
      expect(png.data[y * png.width * 4 + 32]).toBe(!hasText && y >= 28 && y < 48 ? 255 : y + 8);
      expect(png.data[y * png.width * 4 + 112]).toBe(
        (hasText ? y >= 32 && y < 42 : y >= 28 && y < 48) ? 255 : y + 8,
      );
    }
  });
  it("excludes both the action row and floating controls from earlier views", async () => {
    const layout = { ...rule, conversation: { ...area, scrollBottom: 95 } };
    const { shot, driver } = scenario(layout);
    const png = PNG.sync.read(await shot.render("question"));
    expect(driver.swipe).toHaveBeenCalledWith("down", 1, { ...viewport, bottom: 95 }, "screenshot");
    expect(png.height).toBe(192);
    for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 32]).toBe(y + 8);
  });
  it.each([true, false])(
    "waits for a copy toast to clear without capturing through it: %s",
    async (clears) => {
      const { shot, screen, driver } = scenario();
      const toast = tree("chat", '<node package="other" class="android.widget.Toast"/>');
      if (clears) screen.snapshot.mockResolvedValueOnce(toast);
      else screen.snapshot.mockResolvedValue(toast);
      if (clears) {
        await expect(shot.render("question")).resolves.toBeInstanceOf(Buffer);
        expect(screen.pause).toHaveBeenCalledTimes(1);
        expect(driver.screenshotBytes).toHaveBeenCalledTimes(3);
      } else {
        await expect(shot.render("question")).rejects.toThrow("unexpected_screen");
        expect(driver.screenshotBytes).not.toHaveBeenCalled();
        expect(driver.swipe).not.toHaveBeenCalled();
      }
    },
  );
  it.each([undefined, 105, 111])(
    "requires a verified in-crop body end when controls are below the crop: %s",
    async (bottom) => {
      const { shot, change } = scenario();
      change(
        tree("chat", `<node package="${pkg}" resource-id="end" bounds="[16,112][64,120]"/>`),
        image(120),
      );
      const result = shot.render("question", () => ({ top: 40, bottom }));
      if (bottom !== 105) await expect(result).rejects.toThrow("end_missing");
      else {
        const png = PNG.sync.read(await result);
        expect(png.height).toBe(197);
        expect(png.data[32]).toBe(8);
        expect(png.data[12 * png.width * 4 + 32]).toBe(30);
        expect(png.data[(png.height - 1) * png.width * 4 + 32]).toBe(214);
      }
    },
  );
  it("uses a settled repaint at the same position without another swipe", async () => {
    const { shot, driver } = scenario();
    driver.screenshotBytes.mockResolvedValueOnce(image(120)).mockResolvedValueOnce(image(0));
    const png = PNG.sync.read(await shot.render("question"));
    expect(driver.swipe).toHaveBeenCalledTimes(2);
    expect(driver.screenshotBytes).toHaveBeenCalledTimes(4);
    expect(png.height).toBe(192);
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
      const result = shot.render("question");
      if (kind !== "inline") {
        await expect(result).rejects.toThrow(kind === "foreign" ? "unstable_frame" : "no_overlap");
        return;
      }
      const png = PNG.sync.read(await result);
      expect(png.height).toBe(192);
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
    const png = PNG.sync.read(await shot.render("question"));
    expect(png.height).toBe(147);
    for (let y = 0; y < png.height; y++) expect(png.data[y * png.width * 4 + 48]).toBe(y + 8);
  });
  it("scales an answer over 30000 px without truncating its last line", async () => {
    const { shot, change, driver } = scenario({
      ...rule,
      height: 1200,
      maxSwipes: 40,
      conversation: { ...area, masks: [], hide: [], viewport: { ...viewport, bottom: 1110 } },
    });
    let offset = 32000;
    const tall = () => {
      const frame = new PNG({ width: 96, height: 1200 });
      for (let y = 0; y < frame.height; y++)
        frame.data.fill(
          Buffer.from([(offset + y - 10) % 256, (offset + y - 10) >> 8, 32, 255]),
          y * 384,
          (y + 1) * 384,
        );
      return PNG.sync.write(frame);
    };
    change(
      tree("chat", `<node package="${pkg}" resource-id="end" bounds="[16,1090][64,1100]"/>`),
      tall(),
    );
    driver.swipe.mockReset().mockImplementation(() => {
      offset -= 800;
      change(offset ? tree("chat") : start, tall());
    });
    const png = PNG.sync.read(await shot.render("question"));
    expect([png.width, png.height]).toEqual([40, 16536]);
    expect(png.data[16]).toBe(8);
    expect(png.data[(png.height - 1) * png.width * 4 + 16]).toBe(33078 % 256);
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
    await expect(shot.render(kind === "wrong question" ? "other" : "question")).rejects.toThrow();
    if (["wrong size", "changed screen", "foreign package", "cancelled", "blocker"].includes(kind))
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
