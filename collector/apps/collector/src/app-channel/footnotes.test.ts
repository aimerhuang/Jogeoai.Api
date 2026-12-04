import { describe, expect, it } from "vitest";
import { footnoteCenters } from "./footnotes.ts";

describe("inline citation badges", () => {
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
