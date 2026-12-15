import { PNG } from "pngjs";
import type { Bounds } from "./hierarchy.ts";

export const decodeFootnoteScreen = (png: Buffer) => PNG.sync.read(png);

// Fit the reviewed numbered or publisher badge inside the bounds of an Android clickable text span.
// Source text is read from the native sheet the badge opens, never inferred from these pixels.
export function footnoteCenters(
  image: Pick<PNG, "width" | "height" | "data">,
  region: Bounds,
  diameter: number,
  fill: number,
  shape: "number" | "publisher" = "number",
) {
  const { width, height, data } = image;
  const publisher = shape === "publisher";
  const centers: { x: number; y: number }[] = [];
  const visited = new Uint8Array(width * height);
  const color = (p: number) => data[p * 4]!;
  const isFill = (p: number) => {
    const i = p * 4;
    return (
      Math.abs(data[i]! - fill) <= 6 &&
      Math.abs(data[i + 1]! - fill) <= 6 &&
      Math.abs(data[i + 2]! - fill) <= 6
    );
  };
  const left = Math.max(0, region.left),
    right = Math.min(width, region.right);
  const top = Math.max(0, region.top),
    bottom = Math.min(height, region.bottom);
  for (let y = top; y < bottom; y++)
    for (let x = left; x < right; x++) {
      const start = y * width + x;
      if (visited[start] || !isFill(start)) continue;
      const queue = [start];
      visited[start] = 1;
      let xMin = x,
        xMax = x,
        yMin = y,
        yMax = y;
      for (let i = 0; i < queue.length; i++) {
        const pos = queue[i]!,
          px = pos % width,
          py = Math.floor(pos / width);
        xMin = Math.min(px, xMin);
        xMax = Math.max(px, xMax);
        yMin = Math.min(py, yMin);
        yMax = Math.max(py, yMax);
        const add = (next: number) => {
          if (!visited[next] && isFill(next)) {
            visited[next] = 1;
            queue.push(next);
          }
        };
        if (px > left) add(pos - 1);
        if (px + 1 < right) add(pos + 1);
        if (py > top) add(pos - width);
        if (py + 1 < bottom) add(pos + width);
      }
      const w = xMax - xMin + 1,
        h = yMax - yMin + 1;
      if (
        Math.abs(h - diameter) > 2 ||
        w < (publisher ? h * 1.9 : h - 2) ||
        w > h * (publisher ? 9 : 1.55) ||
        queue.length < w * h * (publisher ? 0.4 : 0.55) ||
        queue.length > w * h * (publisher ? 0.9 : 0.84)
      )
        continue;
      const cx = Math.round((xMin + xMax) / 2),
        cy = Math.round((yMin + yMax) / 2);
      // Reject rectangles and glyphs. A filled pill has light corners, a filled border
      // on all four sides and centered dark ink surrounded by the fill.
      if (
        [yMin * width + xMin, yMin * width + xMax, yMax * width + xMin, yMax * width + xMax].some(
          (p) => color(p) < fill + 9,
        )
      )
        continue;
      if (
        [
          (yMin + 2) * width + cx,
          (yMax - 2) * width + cx,
          cy * width + xMin + 2,
          cy * width + xMax - 2,
        ].some((p) => !isFill(p))
      )
        continue;
      // Publisher pills carry a small icon and a separate name. Do not tap a plain
      // text highlight, an empty pill, or a round suggestion arrow.
      if (publisher) {
        let icon = 0,
          label = 0;
        for (let iy = yMin + 3; iy <= yMax - 3; iy++) {
          for (let ix = xMin + 3; ix <= xMax - 3; ix++) {
            const i = (iy * width + ix) * 4;
            if (ix < xMin + h) {
              if (Math.min(data[i]!, data[i + 1]!, data[i + 2]!) < fill - 42) icon++;
            } else if (data[i]! < fill - 55) label++;
          }
        }
        if (icon >= h && label >= h) centers.push({ x: cx, y: cy });
        continue;
      }
      let ink = 0;
      for (let iy = cy - Math.floor(h * 0.3); iy <= cy + Math.floor(h * 0.3); iy++)
        for (let ix = cx - Math.floor(w * 0.32); ix <= cx + Math.floor(w * 0.32); ix++)
          if (color(iy * width + ix) < fill - 55) ink++;
      if (ink >= 5 && ink < w * h * 0.24) centers.push({ x: cx, y: cy });
    }
  return centers.sort((a, b) => (Math.abs(a.y - b.y) < 3 ? a.x - b.x : a.y - b.y));
}
