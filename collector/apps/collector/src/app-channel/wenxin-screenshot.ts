import { z } from "zod";
import type { Bounds } from "./hierarchy.ts";

// A visual anchor only for the reviewed, single-turn Wenxin WebView. The native
// composer was checked before Send. Neither the chat title nor a colour alone
// can identify the question. Only masked bubble pixels are held in memory for this attempt.
export const wenxinQuestionSchema = z
  .object({
    wenxinBubble: z
      .object({
        right: z.number().int().positive().max(4096),
        rgb: z.string().regex(/^[0-9a-fA-F]{6}$/),
        minHeight: z.number().int().min(24).max(256),
        maxHeight: z.number().int().min(24).max(2048),
      })
      .strict()
      .refine(
        ({ minHeight, maxHeight, rgb }) =>
          minHeight <= maxHeight && Number.parseInt(rgb, 16) !== 0xffffff,
      ),
  })
  .strict();

type Bubble = z.infer<typeof wenxinQuestionSchema>["wenxinBubble"];
export interface QuestionAnchor {
  bounds: Bounds;
  pixels: Buffer;
}

// A faint fixed texture changes when the WebView scrolls. Compare every
// channel; never skip rows or allow missing strokes in the question itself.
export function sameWenxinPixels(a: Buffer, b: Buffer) {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) {
    if (Math.abs(a[i]! - b[i]!) > 2) return false;
  }
  return true;
}

export function sameWenxinQuestion(sent: QuestionAnchor, visible: QuestionAnchor) {
  const { left, right, top, bottom } = sent.bounds;
  const current = visible.bounds;
  return (
    left === current.left &&
    right === current.right &&
    bottom - top === current.bottom - current.top &&
    sameWenxinPixels(sent.pixels, visible.pixels)
  );
}

// Work exclusively on masked pixels. The rightmost pixel can be on the tail
// rather than the rounded body. Require the reviewed edge and contrasting ink.
export function wenxinQuestion(
  frame: { data: Buffer; width: number; height: number },
  viewport: Bounds,
  rule: Bubble,
): QuestionAnchor | undefined {
  const { data, width, height } = frame;
  const right = rule.right - viewport.left;
  const colour = Number.parseInt(rule.rgb + "ff", 16);
  const band = Math.floor(rule.minHeight / 2);
  const fill = (x: number, y: number) => data.readUInt32BE((y * width + x) * 4) === colour;
  const spans: { top: number; bottom: number; left: number; count: number }[] = [];
  for (let y = 0; y < height; y++) {
    let edge = right;
    while (edge > right - band && !fill(edge - 1, y)) edge--;
    if (edge === right - band) continue;
    let left = edge,
      count = 0;
    for (let x = edge - 1; x >= 0; x--)
      if (fill(x, y)) {
        left = x;
        count++;
      }

    const prior = spans.at(-1);
    if (prior && prior.bottom === y) {
      prior.bottom++;
      prior.left = Math.min(left, prior.left);
      prior.count += count;
    } else spans.push({ top: y, bottom: y + 1, left, count });
  }
  if (!spans.length) return;
  if (spans.length !== 1) throw new Error("ambiguous_bubble");
  const { left, top, bottom, count } = spans[0]!;
  const h = bottom - top,
    w = right - left;
  let edge = false;
  for (let y = top; y < bottom; y++) {
    if (fill(right - 1, y)) edge = true;
    if (right < width && fill(right, y)) throw new Error("bubble_clipped");
  }
  if (top === 0 || bottom === height) return; // still partially scrolled out
  if (
    left < 1 ||
    h < rule.minHeight ||
    h > rule.maxHeight ||
    w < rule.minHeight ||
    count < w * h * 0.5 ||
    !edge
  )
    throw new Error("unexpected_bubble");
  const pixels = Buffer.alloc(w * h * 4);
  let ink = 0;
  for (let y = top; y < bottom; y++) {
    const row = data.subarray((y * width + left) * 4, (y * width + right) * 4);
    row.copy(pixels, (y - top) * w * 4);
    for (let i = 0; i < row.length; i += 4)
      if (row[i]! + row[i + 1]! + row[i + 2]! < 3 * 150) ink++;
  }
  if (ink < rule.minHeight || ink > w * h * 0.35) throw new Error("bubble_ink");
  return {
    bounds: {
      left: viewport.left + left,
      top: viewport.top + top,
      right: rule.right,
      bottom: viewport.top + bottom,
    },
    pixels,
  };
}
