import type { Locator, Page } from "playwright-core";

export type WebHumanizeMode = "off" | "active";

export interface HumanizeRandomRanges {
  navigationPause: readonly [number, number];
  beforeFocusPause: readonly [number, number];
  afterFocusPause: readonly [number, number];
  betweenInputChunks: readonly [number, number];
  beforeSendPause: readonly [number, number];
  afterActionPause: readonly [number, number];
  scrollPause: readonly [number, number];
  beforeReadPause: readonly [number, number];
}

export const DEFAULT_HUMANIZE_RANGES: HumanizeRandomRanges = {
  navigationPause: [4_000, 8_000],
  beforeFocusPause: [300, 1_000],
  afterFocusPause: [300, 900],
  betweenInputChunks: [80, 450],
  beforeSendPause: [500, 1_500],
  afterActionPause: [200, 700],
  scrollPause: [180, 600],
  beforeReadPause: [900, 2_200],
};

export interface WebHumanizerOptions {
  mode?: WebHumanizeMode;
  random?: () => number;
  sleep?: (page: Page, milliseconds: number) => Promise<void>;
  ranges?: Partial<HumanizeRandomRanges>;
}

export interface HumanizePoint {
  x: number;
  y: number;
}

const integer = (value: number) => Math.max(0, Math.round(value));
const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value));

export function parseWebHumanizeMode(value: string | undefined): WebHumanizeMode {
  return value?.trim().toLowerCase() === "active" ? "active" : "off";
}

export function randomBetween(random: () => number, min: number, max: number): number {
  const low = Math.min(min, max);
  const high = Math.max(min, max);
  return integer(low + clamp(random(), 0, 0.999_999) * (high - low));
}

/** Splits text into short Unicode-safe chunks without changing its contents. */
export function splitHumanText(
  text: string,
  random: () => number,
  minChunkLength = 4,
  maxChunkLength = 12,
): string[] {
  if (!text) return [];
  const chars = [...text];
  const min = Math.max(1, Math.floor(Math.min(minChunkLength, maxChunkLength)));
  const max = Math.max(min, Math.floor(Math.max(minChunkLength, maxChunkLength)));
  const chunks: string[] = [];
  let offset = 0;
  while (offset < chars.length) {
    const remaining = chars.length - offset;
    const length = Math.min(remaining, randomBetween(random, min, max));
    chunks.push(chars.slice(offset, offset + length).join(""));
    offset += length;
  }
  return chunks;
}

const pointForBox = (
  box: { x: number; y: number; width: number; height: number },
  random: () => number,
): HumanizePoint => ({
  x: box.x + box.width * (0.35 + clamp(random(), 0, 0.999_999) * 0.3),
  y: box.y + box.height * (0.35 + clamp(random(), 0, 0.999_999) * 0.3),
});

export class WebHumanizer {
  readonly mode: WebHumanizeMode;
  private readonly random: () => number;
  private readonly sleep: (page: Page, milliseconds: number) => Promise<void>;
  private readonly ranges: HumanizeRandomRanges;
  private cursor: HumanizePoint | null = null;

  constructor(options: WebHumanizerOptions = {}) {
    this.mode = options.mode ?? parseWebHumanizeMode(process.env.WEB_HUMANIZE_MODE);
    this.random = options.random ?? Math.random;
    this.sleep = options.sleep ?? ((page, milliseconds) => page.waitForTimeout(milliseconds));
    this.ranges = { ...DEFAULT_HUMANIZE_RANGES, ...options.ranges };
  }

  get enabled() {
    return this.mode === "active";
  }

  delay(range: readonly [number, number]): number {
    return randomBetween(this.random, range[0], range[1]);
  }

  async pause(page: Page, range: readonly [number, number]): Promise<void> {
    if (!this.enabled) return;
    await this.sleep(page, this.delay(range));
  }

  async navigationPause(page: Page): Promise<void> {
    await this.pause(page, this.ranges.navigationPause);
  }

  async beforeFocus(page: Page): Promise<void> {
    await this.pause(page, this.ranges.beforeFocusPause);
  }

  async afterFocus(page: Page): Promise<void> {
    await this.pause(page, this.ranges.afterFocusPause);
  }

  async beforeSend(page: Page): Promise<void> {
    await this.pause(page, this.ranges.beforeSendPause);
  }

  async beforeRead(page: Page): Promise<void> {
    await this.pause(page, this.ranges.beforeReadPause);
  }

  async afterAction(page: Page): Promise<void> {
    await this.pause(page, this.ranges.afterActionPause);
  }

  /** Moves to a visible target with bounded wheel scrolling and a multi-step pointer path. */
  async moveTo(
    page: Page,
    locator: Locator,
    options: { timeout?: number } = {},
  ): Promise<HumanizePoint> {
    await locator.waitFor({
      state: "visible",
      ...(options.timeout === undefined ? {} : { timeout: options.timeout }),
    });
    let box = await locator.boundingBox();
    if (this.enabled && box) {
      const viewportValue = await page
        .evaluate<number | { height?: number } | undefined>("() => window.innerHeight")
        .catch(() => undefined);
      const viewportHeight =
        typeof viewportValue === "number"
          ? viewportValue
          : (viewportValue?.height ?? page.viewportSize()?.height ?? 900);
      for (let attempt = 0; attempt < 3; attempt += 1) {
        const margin = 24;
        const visible = box.y >= margin && box.y + box.height <= viewportHeight - margin;
        if (visible) break;
        const direction = box.y < margin ? -1 : 1;
        await page.mouse.wheel(0, direction * randomBetween(this.random, 220, 520));
        await this.pause(page, this.ranges.scrollPause);
        box = await locator.boundingBox();
        if (!box) break;
      }
    }
    if (!box) {
      await locator.scrollIntoViewIfNeeded();
      box = await locator.boundingBox();
    }
    if (!box) throw new Error("humanize_target_not_visible");

    const point = pointForBox(box, this.random);
    if (this.enabled) {
      await page.mouse.move(point.x, point.y, {
        steps: randomBetween(this.random, 5, 10),
      });
      this.cursor = point;
    }
    return point;
  }

  /** Moves to a target and clicks at the same bounded, slightly off-center point. */
  async click(page: Page, locator: Locator, options: { timeout?: number } = {}): Promise<void> {
    // Keep the disabled path identical to Playwright's normal click, including its auto-scroll
    // and timeout behavior. This makes WEB_HUMANIZE_MODE=off a safe rollback switch.
    if (!this.enabled) {
      if (options.timeout === undefined) await locator.click();
      else await locator.click(options);
      return;
    }
    const point = await this.moveTo(page, locator, options);
    const box = await locator.boundingBox();
    if (!box) throw new Error("humanize_target_not_visible");
    await this.beforeFocus(page);
    await locator.click({
      ...options,
      position: { x: point.x - box.x, y: point.y - box.y },
    });
    await this.afterAction(page);
  }

  /** Types in short chunks while preserving the exact input text. */
  async typeChunks(
    page: Page,
    text: string,
    insertChunk: (chunk: string) => Promise<void>,
  ): Promise<void> {
    if (!this.enabled) {
      await insertChunk(text);
      return;
    }
    const chunks = splitHumanText(text, this.random);
    for (const [index, chunk] of chunks.entries()) {
      await insertChunk(chunk);
      if (index < chunks.length - 1) await this.pause(page, this.ranges.betweenInputChunks);
    }
  }

  /** Complete focus-and-input phase used by every web platform. */
  async inputFlow(
    page: Page,
    locator: Locator,
    text: string,
    insertChunk: (chunk: string) => Promise<void>,
    options: { timeout?: number; beforeType?: () => Promise<void> } = {},
  ): Promise<void> {
    const { beforeType, ...clickOptions } = options;
    await this.click(page, locator, clickOptions);
    await beforeType?.();
    await this.typeChunks(page, text, insertChunk);
    await this.afterFocus(page);
  }

  /** Complete pre-send phase: pause, persist the send intent, press once, then settle the action. */
  async sendFlow(
    page: Page,
    onBeforeSend: (sentAt: Date) => Promise<void>,
    key = "Enter",
  ): Promise<Date> {
    await this.beforeSend(page);
    const sentAt = new Date();
    await onBeforeSend(sentAt);
    await page.keyboard.press(key);
    await this.afterAction(page);
    return sentAt;
  }

  /** Scrolls by a bounded sequence of wheel events, preserving the requested direction. */
  async scroll(page: Page, distance: number): Promise<void> {
    if (!this.enabled || distance === 0) return;
    let remaining = Math.abs(distance);
    const direction = Math.sign(distance);
    while (remaining > 0) {
      const amount = Math.min(remaining, randomBetween(this.random, 180, 520));
      await page.mouse.wheel(0, direction * amount);
      remaining -= amount;
      if (remaining > 0) await this.pause(page, this.ranges.scrollPause);
    }
    await this.afterAction(page);
  }

  /** Places the pointer over a scrollable target before issuing wheel events. */
  async scrollWithin(page: Page, locator: Locator, distance: number): Promise<void> {
    if (!this.enabled || distance === 0) return;
    const box = await locator.boundingBox();
    if (box) {
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2, {
        steps: randomBetween(this.random, 4, 8),
      });
    }
    await this.scroll(page, distance);
  }

  /** Exposed for tests and diagnostics; the browser cursor is never persisted. */
  get lastCursor(): HumanizePoint | null {
    return this.cursor;
  }
}

export function createWebHumanizer(options: WebHumanizerOptions = {}): WebHumanizer {
  return new WebHumanizer(options);
}
