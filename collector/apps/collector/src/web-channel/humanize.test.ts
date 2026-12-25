import { describe, expect, it, vi } from "vitest";
import type { Locator, Page } from "playwright-core";
import {
  createWebHumanizer,
  parseWebHumanizeMode,
  randomBetween,
  splitHumanText,
  WebHumanizer,
} from "./humanize.ts";

const fakePage = () =>
  ({
    mouse: {
      move: vi.fn(),
      wheel: vi.fn(),
    },
    keyboard: {
      press: vi.fn(),
    },
    waitForTimeout: vi.fn(),
    evaluate: vi.fn().mockResolvedValue({ height: 800 }),
  }) as unknown as Page;

const fakeLocator = (box = { x: 10, y: 20, width: 100, height: 40 }) =>
  ({
    waitFor: vi.fn(),
    boundingBox: vi.fn().mockResolvedValue(box),
    scrollIntoViewIfNeeded: vi.fn(),
    click: vi.fn(),
  }) as unknown as Locator;

describe("web humanize", () => {
  it("only enables the explicit active mode", () => {
    expect(parseWebHumanizeMode(undefined)).toBe("off");
    expect(parseWebHumanizeMode("off")).toBe("off");
    expect(parseWebHumanizeMode(" ACTIVE ")).toBe("active");
    expect(parseWebHumanizeMode("true")).toBe("off");
  });

  it("keeps random values bounded and inclusive of the lower bound", () => {
    expect(randomBetween(() => 0, 4, 12)).toBe(4);
    expect(randomBetween(() => 0.999999, 4, 12)).toBe(12);
    expect(randomBetween(() => 0.5, 12, 4)).toBe(8);
  });

  it("splits Unicode text without changing the original text", () => {
    const text = "请联网查找故宫博物院的预约方式🙂并列出官方来源。";
    const chunks = splitHumanText(text, () => 0.5, 3, 5);
    expect(chunks.join("")).toBe(text);
    expect(chunks.every((chunk) => [...chunk].length <= 5)).toBe(true);
    expect(chunks.length).toBeGreaterThan(1);
  });

  it("does nothing extra when humanization is off", async () => {
    const page = fakePage();
    const locator = fakeLocator();
    const humanizer = new WebHumanizer({ mode: "off" });

    await humanizer.click(page, locator);
    await humanizer.typeChunks(page, "问题", async () => undefined);
    await humanizer.scroll(page, 500);

    expect(locator.click).toHaveBeenCalledWith();
    expect(page.mouse.move).not.toHaveBeenCalled();
    expect(page.mouse.wheel).not.toHaveBeenCalled();
  });

  it("moves, clicks and types in chunks in active mode", async () => {
    const page = fakePage();
    const locator = fakeLocator();
    const chunks: string[] = [];
    const humanizer = new WebHumanizer({
      mode: "active",
      random: () => 0.5,
      sleep: vi.fn(async () => undefined),
    });

    await humanizer.click(page, locator);
    await humanizer.typeChunks(page, "这是一个测试问题", async (chunk) => {
      chunks.push(chunk);
    });

    expect(page.mouse.move).toHaveBeenCalledTimes(1);
    expect(locator.click).toHaveBeenCalledWith({ position: { x: 50, y: 20 } });
    expect(chunks.join("")).toBe("这是一个测试问题");
    expect(humanizer.lastCursor).toEqual({ x: 60, y: 40 });
  });

  it("runs the complete input and send flow in order", async () => {
    const page = fakePage();
    const locator = fakeLocator();
    const events: string[] = [];
    const humanizer = new WebHumanizer({
      mode: "active",
      random: () => 0.5,
      sleep: vi.fn(async () => undefined),
    });

    await humanizer.inputFlow(page, locator, "分段问题", async (chunk) => {
      events.push(`input:${chunk}`);
    });
    const sentAt = await humanizer.sendFlow(page, async () => {
      events.push("persist");
    });

    expect(sentAt).toBeInstanceOf(Date);
    expect(events[0]).toMatch(/^input:/u);
    expect(events.at(-1)).toBe("persist");
    expect(page.keyboard.press).toHaveBeenCalledWith("Enter");
    expect(events.join("")).toContain("input:分段问题");
  });

  it("moves the pointer into a scroll target before human scrolling", async () => {
    const page = fakePage();
    const locator = fakeLocator({ x: 100, y: 200, width: 300, height: 400 });
    const humanizer = new WebHumanizer({
      mode: "active",
      random: () => 0.5,
      sleep: vi.fn(async () => undefined),
    });

    await humanizer.scrollWithin(page, locator, 600);

    expect(page.mouse.move).toHaveBeenCalled();
    expect(page.mouse.wheel).toHaveBeenCalled();
    expect(vi.mocked(page.mouse.wheel).mock.calls.reduce((sum, call) => sum + call[1], 0)).toBe(
      600,
    );
  });

  it("scrolls in bounded wheel events and keeps direction", async () => {
    const page = fakePage();
    const humanizer = createWebHumanizer({
      mode: "active",
      random: () => 0.5,
      sleep: vi.fn(async () => undefined),
    });

    await humanizer.scroll(page, 900);

    const deltas = vi.mocked(page.mouse.wheel).mock.calls.map((call) => call[1]);
    expect(deltas.length).toBeGreaterThan(1);
    expect(deltas.every((delta) => delta > 0)).toBe(true);
    expect(deltas.reduce((sum, delta) => sum + delta, 0)).toBe(900);
  });
});
