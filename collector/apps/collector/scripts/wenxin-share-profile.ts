// Offline only: inputs stay private; emit the reviewed geometry and digests,
// never the screenshots, their paths, or a live contract.
import { readFileSync } from "node:fs";
import { PNG } from "pngjs";
import { matchesCrop, wenxinCropHash, wenxinLinksSchema } from "../src/app-channel/wenxin-links.ts";

function target(image: PNG, rectangle: string) {
  const match = /^(\d+),(\d+),(\d+),(\d+)$/u.exec(rectangle);
  if (!match) throw new Error();
  const x = Number(match[1]),
    y = Number(match[2]);
  const width = Number(match[3]),
    height = Number(match[4]);
  if (x + width > image.width || y + height > image.height) throw new Error();
  const crop = { x, y, width, height };
  return { ...crop, sha256: wenxinCropHash(image, crop) };
}

function profile(
  site: string,
  pagePath: string,
  menuPath: string,
  logo: string,
  button: string,
  label: string,
) {
  const page = PNG.sync.read(readFileSync(pagePath));
  const menu = PNG.sync.read(readFileSync(menuPath));
  if (page.width !== menu.width || page.height !== menu.height) throw new Error();
  const brand = target(page, logo),
    share = target(page, button),
    copy = target(menu, label);
  if (matchesCrop(page, copy) || new Set([brand.sha256, share.sha256, copy.sha256]).size !== 3)
    throw new Error();
  return wenxinLinksSchema.parse({ maxPages: 1, shares: [{ site, brand, share, copy }] }).shares[0];
}

try {
  const args = process.argv.slice(2);
  if (args.length !== 6) throw new Error();
  console.log(JSON.stringify(profile(...(args as Parameters<typeof profile>)), null, 2));
} catch {
  console.error(
    "Review the two PNGs and the three distinct crops. Usage: wenxin-share-profile.ts <baike|sohu> <page.png> <menu.png> <brand> <share> <copy> (each x,y,width,height)",
  );
  process.exitCode = 1;
}
