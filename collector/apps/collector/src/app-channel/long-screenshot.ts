import { crc32 } from "node:zlib";
import { setImmediate } from "node:timers/promises";
import { PNG } from "pngjs";
import { z } from "zod";
import { APP_SCREENSHOT_LIMITS as limits } from "@aivc/contracts";
import { selectorSchema, viewSelectorSchema, type DeviceDriver } from "./driver.ts";
import { descendants, findNodes, layoutSignature, type Bounds, type UiNode } from "./hierarchy.ts";
import { wenxinViewport, wenxinToolbar, type WenxinReader } from "./wenxin.ts";
import {
  wenxinQuestionSchema,
  wenxinQuestion,
  sameWenxinQuestion,
  sameWenxinPixels,
  type QuestionAnchor,
} from "./wenxin-screenshot.ts";
import type { AppContract } from "./contract.ts";

// Coordinates are physical pixels in one reviewed layout. Never scale a privacy mask
// to fit a different device. Fixed chrome, status and composer must be outside the viewport.
const pixel = z.number().int().min(0).max(4096);
const rectangle = z
  .object({ left: pixel, top: pixel, right: pixel, bottom: pixel })
  .strict()
  .refine((r) => r.right > r.left && r.bottom > r.top);
const surface = z
  .object({
    marker: selectorSchema,
    viewport: rectangle,
    topShadow: pixel.optional(),
    masks: z.array(rectangle).max(32),
    hide: z.array(viewSelectorSchema).max(32),
  })
  .strict();
export const longScreenshotSchema = z
  .object({
    width: pixel.min(64),
    height: pixel.min(64),
    question: z.union([viewSelectorSchema, wenxinQuestionSchema]),
    conversation: surface
      .extend({ scrollBottom: pixel.optional() })
      .refine(
        ({ viewport, scrollBottom }) =>
          scrollBottom === undefined ||
          (scrollBottom >= viewport.top + 64 && scrollBottom < viewport.bottom),
      ),
    // Legacy reviewed layouts remain readable. Never capture a source sheet.
    sources: surface.optional(),
    maxSwipes: z.number().int().min(1).max(40),
  })
  .strict()
  .refine((rule) => {
    const { left, right, top, bottom } = rule.conversation.viewport;
    const scrollingHeight = (rule.conversation.scrollBottom ?? bottom) - top;
    if ("wenxinBubble" in rule.question) {
      const bubble = rule.question.wenxinBubble;
      if (
        bubble.right <= left + bubble.minHeight ||
        bubble.right > right ||
        bubble.maxHeight >= scrollingHeight
      )
        return false;
    }
    return (
      rule.width * rule.height <= 5_000_000 &&
      right - left >= 64 &&
      (rule.conversation.topShadow ?? 0) * 10 <= scrollingHeight &&
      [rule.conversation, rule.sources].every(
        (s) =>
          !s ||
          (s.viewport.right - s.viewport.left === right - left &&
            s.viewport.bottom - s.viewport.top >= 64 &&
            (s.topShadow ?? 0) * 10 <= s.viewport.bottom - s.viewport.top &&
            s.viewport.top > 0 &&
            s.viewport.bottom < rule.height &&
            [s.viewport, ...s.masks].every(
              (r) => r.right <= rule.width && r.bottom <= rule.height,
            )),
      )
    );
  }, "review crop, masks and equal output widths against the device dimensions");
type Rule = z.infer<typeof longScreenshotSchema>;
type Surface = z.infer<typeof surface>;
interface Screen {
  driver: DeviceDriver;
  contract: AppContract;
  wenxin?: WenxinReader;
  assertHealthy(): Promise<void>;
  snapshot(): Promise<UiNode>;
  pause(ms: number): Promise<void>;
}
interface Frame {
  data: Buffer;
  rows: number[];
  motion?: Bounds;
  question?: QuestionAnchor;
  toolbar?: { top: number; bottom: number };
  width: number;
  height: number;
}
// Only these locally issued labels can be logged. Never expose Appium/PNG errors or a UI dump.
class ScreenshotIssue extends Error {}
export const screenshotIssue = (error: unknown) =>
  error instanceof ScreenshotIssue ? error.message : "capture_failed";
const fail = (reason: string): never => {
  throw new ScreenshotIssue(reason);
};

// Only masked pixels enter the stitcher. Never persist individual Appium frames.
function decode(bytes: Buffer, rule: Rule) {
  if (
    bytes.length < 24 ||
    bytes.readUInt32BE(16) !== rule.width ||
    bytes.readUInt32BE(20) !== rule.height
  )
    fail("dimensions");
  return PNG.sync.read(bytes);
}
function crop(image: PNG, surface: Surface, root: UiNode): Frame {
  const { left, top, right, bottom } = surface.viewport;
  const width = right - left,
    height = bottom - top;
  const data = Buffer.alloc(width * height * 4);
  for (let y = 0; y < height; y++) {
    const start = ((y + top) * image.width + left) * 4;
    image.data.copy(data, y * width * 4, start, start + width * 4);
  }
  const masks: Bounds[] = [...surface.masks];
  for (const selector of surface.hide)
    for (const node of findNodes(root, selector)) {
      const b = node.bounds;
      if (!b || b.right <= b.left || b.bottom <= b.top) return fail("mask_bounds");
      masks.push(b);
    }
  for (const b of masks) {
    const x0 = Math.max(0, b.left - left),
      x1 = Math.min(width, b.right - left);
    if (x0 >= x1) continue;
    for (let y = Math.max(0, b.top - top); y < Math.min(height, b.bottom - top); y++)
      data.fill(255, (y * width + x0) * 4, (y * width + x1) * 4);
  }
  const rows = Array.from({ length: height }, (_, i) =>
    crc32(data.subarray(i * width * 4, (i + 1) * width * 4)),
  );
  if (new Set(rows).size < 8) fail("blank_frame"); // Blank/secure windows are not evidence.
  return { data, rows, width, height };
}

// Inline previews can animate even when the hierarchy and the scroll position are stationary.
// Measure motion with a second guarded shot at the SAME position, never from a proposed join.
function motionBounds(frame: Frame, repeat: Frame): Bounds | undefined {
  const { width, height } = frame;
  let left = width,
    right = 0,
    top = height,
    bottom = 0;
  for (let y = 0; y < height; y++) {
    if (frame.rows[y] === repeat.rows[y]) continue;
    top = Math.min(top, y);
    bottom = y + 1;
    if (bottom - top > height / 6) return;
    for (let x = 0; x < width; x++) {
      const i = (y * width + x) * 4;
      if (frame.data.readUInt32LE(i) === repeat.data.readUInt32LE(i)) continue;
      left = Math.min(left, x);
      right = Math.max(right, x + 1);
      if (right - left > width / 3) return;
    }
  }
  if (right > left) return { left, top, right, bottom };
}

// The gesture distance is not the scroll distance. Only accept a unique, textured overlap;
// blank space, repetitions, gaps and a stationary view must not silently lose an answer line.
function overlap(
  upper: Frame,
  lower: Frame,
  topShadow: number,
  checkMotion = false,
  webView = false,
): number {
  let match = 0;
  const h = upper.height;
  for (let n = Math.ceil(h / 5) + topShadow; n < h; n++) {
    // Keep the moving preview entirely in the lower frame, never split it across the seam.
    // A preview that was moving in the previous view may pause or clip at the bottom
    // of this one. Translate its measured bounds by this candidate displacement.
    const prior = lower.motion;
    const motion = !checkMotion
      ? undefined
      : (upper.motion ??
        (prior && {
          ...prior,
          top: prior.top + h - n,
          bottom: Math.min(h, prior.bottom + h - n),
        }));
    if (checkMotion && (!motion || motion.top >= h)) continue;
    const stable = n - topShadow - (motion ? motion.bottom - motion.top : 0);
    if (motion && (motion.top < h - n + topShadow + 16 || stable < h / 5)) continue;
    // Wenxin applies a faint stationary texture to its WebView. Only test
    // sub-3-level RGB noise after finding independent, byte-exact row anchors.
    if (webView) {
      const anchors = new Set<number>();
      let exact = 0;
      for (let i = topShadow; i < n; i++)
        if (upper.rows[h - n + i] === lower.rows[i]) {
          anchors.add(lower.rows[i]!);
          exact++;
        }
      if (anchors.size < 8 || exact < stable / 5) continue;
    }
    let misses = 0;
    const allowed = Math.floor(stable / 25);
    for (let i = topShadow; i < n; i++) {
      const y = h - n + i;
      if (upper.rows[y] === lower.rows[i]) continue;
      if (webView) {
        const stride = upper.width * 4;
        if (
          sameWenxinPixels(
            upper.data.subarray(y * stride, (y + 1) * stride),
            lower.data.subarray(i * stride, (i + 1) * stride),
          )
        )
          continue;
      }
      if (motion && y >= motion.top && y < motion.bottom) {
        const stride = upper.width * 4;
        const a = upper.data.subarray(y * stride, (y + 1) * stride);
        const b = lower.data.subarray(i * stride, (i + 1) * stride);
        if (
          a.subarray(0, motion.left * 4).equals(b.subarray(0, motion.left * 4)) &&
          a.subarray(motion.right * 4).equals(b.subarray(motion.right * 4))
        )
          continue;
      }
      if (++misses > allowed) break;
    }
    if (misses > allowed) continue;
    const detail = new Set<number>();
    for (let i = topShadow; i < n; i++)
      if (upper.rows[h - n + i] === lower.rows[i]) detail.add(lower.rows[i]!);
    if (detail.size < 8) continue;
    if (match) return fail("ambiguous_overlap");
    match = n;
  }
  return match || fail("no_overlap");
}

// Keep only new rows while moving from the confirmed end back to the exact sent question.
class Strip {
  readonly parts: Buffer[] = [];
  private last?: Frame;
  constructor(
    private readonly topShadow = 0,
    private readonly webView = false,
  ) {}
  add(frame: Frame, end: number, checkMotion = false) {
    let stop = end;
    // Some apps paint a translucent header shadow over the top of each scrolling view.
    // Keep those rows once from the upper frame, not the darkened copy in the lower one.
    // The verified overlap must still cover 20% of a frame *outside* the shadow.
    let replaced = 0;
    if (this.last) {
      const shared = overlap(frame, this.last, this.topShadow, checkMotion, this.webView);
      stop -= shared - this.topShadow;
      replaced = this.topShadow * frame.width * 4;
    }
    if (stop <= 0 || (replaced && replaced >= this.parts[0]!.length)) fail("invalid_crop");
    if (replaced) this.parts[0] = this.parts[0]!.subarray(replaced);
    const rows = Buffer.from(frame.data.subarray(0, stop * frame.width * 4));
    this.parts.unshift(rows);
    this.last = frame;
    return (rows.length - replaced) / 4;
  }
  finish(first: number) {
    // A short last drag can put the question's lower edge inside the overlap.
    // Trim across the verified join, not just within the newly prepended rows.
    let skip = first * this.last!.width * 4;
    while (this.parts.length && skip >= this.parts[0]!.length) skip -= this.parts.shift()!.length;
    if (!this.parts.length || skip < 0) fail("invalid_crop");
    this.parts[0] = this.parts[0]!.subarray(skip);
    this.last = undefined;
    return this.parts;
  }
}

// Deflate asynchronously; yield while copying tall images so task heartbeats can still run.
export async function encodeAnswerPng(parts: Buffer[], width: number): Promise<Buffer> {
  const height = parts.reduce((total, p) => total + p.length, 0) / (width * 4);
  for (let scale = Math.max(1, Math.ceil(height / limits.height)); scale <= 4; scale *= 2) {
    const out = new PNG({
      width: Math.ceil(width / scale),
      height: Math.ceil(height / scale),
      filterType: 0,
      deflateLevel: 6,
    });
    let y = 0;
    for (const part of parts) {
      for (let offset = 0; offset < part.length; offset += width * 4, y++) {
        if (y % 512 === 0) await setImmediate();
        if (y % scale) continue;
        const dest = (y / scale) * out.width * 4;
        if (scale === 1) part.copy(out.data, dest, offset, offset + width * 4);
        else
          for (let x = 0; x < width; x += scale)
            out.data.writeUInt32LE(part.readUInt32LE(offset + x * 4), dest + (x / scale) * 4);
      }
    }
    const chunks: Buffer[] = [];
    let length = 0;
    await new Promise<void>((resolve, reject) => {
      out.on("data", (chunk: Buffer) => {
        length += chunk.length;
        if (length <= limits.bytes) chunks.push(chunk);
      });
      out.once("end", resolve).once("error", reject).pack();
    });
    if (length <= limits.bytes) return Buffer.concat(chunks);
  }
  return fail("encoding_limit");
}

export class LongScreenshot {
  private pixels = 0;
  private elapsed = 0;
  private disabled?: string;
  private sentBubble?: { question: string; anchor: QuestionAnchor };
  constructor(
    private readonly screen: Screen,
    private readonly rule: Rule,
    private readonly signal: AbortSignal,
  ) {}

  private check() {
    if (this.disabled) fail(this.disabled);
    if (this.signal.aborted || this.elapsed > 45_000 || this.pixels > 24_000_000)
      fail("capture_budget");
  }
  private async frame(surface: Surface, root: UiNode, phase: "sent" | "end" | "scroll" = "scroll") {
    this.check();
    const { driver, contract } = this.screen;
    const paths = Array.isArray(contract.citations)
      ? contract.citations
      : contract.citations
        ? [contract.citations]
        : [];
    const safe = (tree: UiNode) => {
      const markers = findNodes(tree, surface.marker);
      if (
        markers.length !== 1 ||
        markers[0]?.packageName !== contract.package ||
        [...descendants(tree)].some(
          (n) =>
            n.className === "android.widget.Toast" ||
            (n.packageName && n.packageName !== contract.package),
        ) ||
        contract.popups.some((p) => findNodes(tree, p.marker).length) ||
        paths.some(
          (p) => findNodes(tree, p.panel).length || (p.via && findNodes(tree, p.via.panel).length),
        )
      )
        fail("unexpected_screen");
    };
    await this.screen.assertHealthy();
    safe(root);
    if (!driver.screenshotBytes || (await driver.foregroundPackage()) !== contract.package)
      return fail("foreground");
    const bytes = await driver.screenshotBytes();
    const after = await this.screen.snapshot();
    await this.screen.assertHealthy();
    safe(after);
    if (
      layoutSignature(after) !== layoutSignature(root) ||
      (await driver.foregroundPackage()) !== contract.package
    )
      fail("unstable_frame");
    const image = decode(bytes, this.rule);
    // Some copy-only readers expose a separate source button inside the chat.
    // Mask only specifically identified entries, never generic text views or spans.
    const entries = paths.flatMap(
      ({ entry, entryAfterQuestion, inlineFootnotes, searchResultsOnly }) =>
        !searchResultsOnly &&
        !entryAfterQuestion &&
        !inlineFootnotes &&
        (entry.id || entry.text || entry.desc || entry.textMatches || entry.descMatches)
          ? [entry]
          : [],
    );
    // The selector may identify only the label inside a source button. Its site
    // icons and chevron are painted by the clickable row, outside the label.
    const masks = [...surface.masks];
    for (const selector of entries) {
      for (const node of findNodes(root, selector)) {
        const b = node.bounds;
        if (!b || b.right <= b.left || b.bottom <= b.top) return fail("mask_bounds");
        const parent = node.parent;
        const row = parent?.bounds;
        // Never promote the mask to a container holding answer text or a whole chat.
        const button =
          !node.clickable &&
          parent?.clickable &&
          row &&
          row.top <= b.top &&
          row.bottom >= b.bottom &&
          row.left <= b.left &&
          row.right >= b.right &&
          row.bottom - row.top <= 3 * (b.bottom - b.top) &&
          !parent.text &&
          !parent.desc &&
          ![...descendants(parent)].some((n) => n !== node && (n.text || n.desc || n.clickable));
        masks.push(button ? row : b);
      }
    }
    const frame = crop(image, { ...surface, masks }, root);
    if ("wenxinBubble" in this.rule.question) {
      const reader = this.screen.wenxin;
      if (!reader || contract.answer.method !== "wenxin") return fail("unexpected_screen");
      const web = wenxinViewport(root, contract.answer);
      const v = surface.viewport;
      if (
        v.top < web.top ||
        v.bottom > web.bottom ||
        findNodes(root, contract.newConversation.emptyMarker!).length
      )
        return fail("unexpected_screen");
      if (phase === "end") frame.toolbar = reader.screenshotEnd(root, image);
      if (phase === "scroll") {
        const idle = findNodes(root, contract.completion.marker);
        if (
          idle.length !== 1 ||
          !reader.rightControl(idle[0]?.bounds) ||
          wenxinToolbar(image, web, contract.answer)
        )
          return fail("unexpected_screen");
      }
      frame.question = wenxinQuestion(frame, v, this.rule.question.wenxinBubble);
    }
    return frame;
  }

  // Only invoked immediately after a verified, single send into a fresh Wenxin
  // conversation. Capture failures are optional; never retry Send or touch UI.
  async rememberWenxinQuestion(question: string) {
    const started = performance.now();
    try {
      const { conversation } = this.rule;
      // The first export after the confirmed tap may still show the greeting.
      // One bounded, read-only retry; never retry ambiguity, a blocker or a bad crop.
      for (let attempt = 0; attempt < 2; attempt++) {
        if (attempt) await this.screen.pause(350);
        this.check();
        await this.screen.assertHealthy();
        const root = await this.screen.snapshot();
        if (findNodes(root, this.screen.contract.newConversation.emptyMarker!).length) continue;
        try {
          const frame = await this.frame(conversation, root, "sent");
          if (frame.question) {
            this.sentBubble = { question, anchor: frame.question };
            return;
          }
        } catch (error) {
          if (attempt || !["unstable_frame", "blank_frame"].includes(screenshotIssue(error)))
            throw error;
        }
      }
      fail("question_missing");
    } catch (error) {
      this.disabled = screenshotIssue(error);
      throw error;
    } finally {
      this.elapsed += performance.now() - started;
    }
  }

  async render(
    question: string,
    bodyBounds?: (root: UiNode) => { top?: number; bottom?: number },
  ): Promise<Buffer> {
    this.check();
    const { conversation, maxSwipes } = this.rule;
    const { viewport } = conversation;
    // Locate the action row at the end. Exclude floating controls from earlier frames.
    const scrolling =
      conversation.scrollBottom === undefined
        ? conversation
        : {
            ...conversation,
            viewport: { ...viewport, bottom: conversation.scrollBottom },
          };
    const { driver, contract } = this.screen;
    const anchor = this.rule.question;
    const webView = "wenxinBubble" in anchor;
    if (webView && this.sentBubble?.question !== question) return fail("question_missing");
    const strip = new Strip(conversation.topShadow, webView);
    const deadline = performance.now() + 45_000 - this.elapsed;
    const normalized = (text: string) => text.replace(/\s+/gu, "");
    const sent = normalized(question);
    if (!sent) return fail("question_missing");
    for (let i = 0; i <= maxSwipes; i++) {
      this.check();
      if (performance.now() > deadline) return fail("capture_budget");
      let root = await this.screen.snapshot();
      // A copy confirmation may temporarily cover the answer. Wait without interacting;
      // never ignore an overlay or capture through it, even if it has no bounds.
      for (let retry = 0; i === 0 && retry < 4; retry++) {
        if (![...descendants(root)].some((n) => n.className === "android.widget.Toast")) break;
        await this.screen.assertHealthy();
        await this.screen.pause(500);
        this.check();
        if (performance.now() > deadline) return fail("capture_budget");
        root = await this.screen.snapshot();
      }
      let frame = await this.frame(
        i === 0 ? conversation : scrolling,
        root,
        i === 0 ? "end" : "scroll",
      );
      let end = frame.height;
      if (i === 0) {
        const { marker, awayFromEnd, generating } = contract.completion;
        const markers = findNodes(root, marker);
        const box = frame.toolbar ?? markers[0]?.bounds;
        if (
          markers.length !== 1 ||
          !box ||
          box.bottom <= box.top ||
          box.top <= viewport.top ||
          box.bottom > this.rule.height ||
          (awayFromEnd && findNodes(root, awayFromEnd).length) ||
          (generating && findNodes(root, generating).length)
        )
          return fail("end_missing");
        // A control may extend below the privacy crop. Only accept an off-crop top
        // when the verified last answer text itself ends inside the reviewed region.
        const bottom = bodyBounds?.(root).bottom ?? box.top;
        if (bottom > box.top || bottom > viewport.bottom || bottom <= viewport.top)
          return fail("end_missing");
        end = bottom - viewport.top;
      }
      let box: Bounds | null | undefined;
      if (webView) {
        if (
          frame.question &&
          (!this.sentBubble || !sameWenxinQuestion(this.sentBubble.anchor, frame.question))
        )
          return fail("question_changed");
        box = frame.question?.bounds;
      } else {
        const questions = findNodes(root, anchor).filter((n) => {
          // A landscape history rail can repeat the sent text. Ignore only rows proven
          // wholly outside the reviewed chat column. Ambiguity inside it still fails.
          const b = n.bounds;
          if (b && b.right > b.left && (b.right <= viewport.left || b.left >= viewport.right))
            return false;
          return normalized(n.text) === sent || normalized(n.desc) === sent;
        });
        if (questions.length > 1) return fail("ambiguous_question");
        box = questions[0]?.bounds;
      }
      const atStart =
        box &&
        box.top > viewport.top &&
        box.bottom > box.top &&
        box.right > box.left &&
        box.bottom <= viewport.top + end &&
        box.left >= viewport.left &&
        box.right <= viewport.right;
      if (performance.now() > deadline) return fail("capture_budget");
      try {
        this.pixels += strip.add(frame, end);
      } catch (error) {
        if (webView || screenshotIssue(error) !== "no_overlap") throw error;
        // Android may finish painting the swipe after the hierarchy settles. Try
        // an exact join on the guarded second shot before testing local motion.
        const repeat = await this.frame(scrolling, root);
        try {
          this.pixels += strip.add(repeat, end);
          frame = repeat;
        } catch (retryError) {
          if (screenshotIssue(retryError) !== "no_overlap") throw retryError;
          frame.motion = motionBounds(frame, repeat);
          this.pixels += strip.add(frame, end, true);
        }
      }
      this.check();
      if (atStart && box) {
        const first = bodyBounds?.(root).top ?? box.bottom;
        if (first < box.bottom || first > viewport.top + end) return fail("invalid_crop");
        // Keep the verified question, not the rest of its row (avatar, account
        // controls) or any tools between it and a confirmed first answer view.
        const parts = strip.finish(first - viewport.top);
        const stride = frame.width * 4;
        const bubble = Buffer.alloc((box.bottom - box.top) * stride, 255);
        const left = (box.left - viewport.left) * 4;
        const right = (box.right - viewport.left) * 4;
        let painted = false;
        for (let y = box.top; y < box.bottom; y++) {
          const row = (y - viewport.top) * stride;
          frame.data.copy(bubble, (y - box.top) * stride + left, row + left, row + right);
          for (let x = left; !painted && x < right; x += 4)
            painted = frame.data.readUInt32LE(row + x) !== bubble.readUInt32LE(left);
        }
        if (!painted) return fail("blank_question");
        parts.unshift(bubble);
        const result = await encodeAnswerPng(parts, frame.width);
        this.check();
        return result;
      }
      if (i === maxSwipes) break;
      await this.screen.assertHealthy();
      this.check();
      if ((await driver.foregroundPackage()) !== contract.package) return fail("foreground");
      // Tall views can keep scrolling after the driver's normal settle delay.
      await driver.swipe("down", 1, scrolling.viewport, "screenshot");
      if (frame.height > 900) await this.screen.pause(350);
    }
    return fail("question_missing");
  }
}
