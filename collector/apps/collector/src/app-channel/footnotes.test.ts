import { describe, expect, it } from "vitest";
import { footnoteCenters } from "./footnotes.ts";

describe("inline citation badges", () => {
  it("distinguishes publisher chips from clipped, unlabeled and icon-free shapes", () => {
    const width = 410,
      height = 50;
    const data = Buffer.alloc(4 * width * height, 246);
    for (const left of [5, 105, 205, 305]) {
      for (let y = 10; y <= 40; y++) {
        for (let x = 0; x <= 88; x++) {
          if (Math.hypot(Math.max(0, 15 - x, x - 73), y - 25) > 15) continue;
          const icon = left !== 105 && Math.hypot(x - 15, y - 25) <= 8;
          const label = left !== 205 && x >= 34 && x <= 78 && x % 7 < 4 && Math.abs(y - 25) < 8;
          const offset = (width * y + left + x) * 4;
          data.fill(icon || label ? 110 : 233, offset, offset + 3);
        }
      }
    }
    const region = { left: 0, top: 0, right: 385, bottom: height };
    expect(footnoteCenters({ width, height, data }, region, 30, 233, "publisher")).toEqual([
      { x: 49, y: 25 },
    ]);
    expect(footnoteCenters({ width, height, data }, region, 30, 233)).toEqual([]);
  });
  it("only opens a numbered round badge inside the answer text span", () => {
    const width = 140,
      height = 40;
    const data = Buffer.alloc(4 * width * height, 246);
    for (let y = 0; y < height; y++)
      for (let x = 0; x < width; x++) {
        const circle = [20, 55, 120].some((center) => Math.hypot(x - center, y - 20) <= 13);
        const rectangle = x >= 75 && x <= 101 && y >= 7 && y <= 33;
        const ink = [20, 86, 120].some(
          (center) => Math.abs(x - center) < 2 && Math.abs(y - 20) < 5,
        );
        const shade = ink ? 104 : circle || rectangle ? 219 : 246;
        const p = (width * y + x) * 4;
        data.fill(shade, p, p + 3);
      }
    expect(
      footnoteCenters(
        { width, height, data },
        { left: 0, top: 0, right: 106, bottom: 40 },
        27,
        219,
      ),
    ).toEqual([{ x: 20, y: 20 }]);
  });
});
