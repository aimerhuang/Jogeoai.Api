import { createHash } from "node:crypto";
import type { PNG } from "pngjs";
import { z } from "zod";
import { isStorableCitationUrl } from "./citation-completeness.ts";
import { descendants, type UiNode } from "./hierarchy.ts";

// Only address-bearing article paths observed on the clicked page qualify. In
// particular, never turn the answer, a headline, a hostname or an ID into a URL.
const articlePaths = {
  "baike.baidu.com": /^\/item\/([^/]+)\/\d+\/?$/u,
  "m.sohu.com": /^\/a\/\d+_\d+\/?$/u,
  "www.sohu.com": /^\/a\/\d+_\d+\/?$/u,
  "zhuanlan.zhihu.com": /^\/p\/\d+\/?$/u,
  "www.zhihu.com": /^\/question\/\d+(?:\/answer\/\d+)?\/?$/u,
  "post.m.smzdm.com": /^\/p\/[a-z0-9]+\/?$/iu,
};
const normalize = (s: string) => s.normalize("NFKC").replace(/\s+/gu, "").toLowerCase();
export function wenxinArticle(value: string, title: string): string | null {
  const raw = value.trim();
  if (raw.length > 4096 || /[\s\\…]|\.\.\.|%(?![\da-f]{2})/iu.test(raw)) return null;
  // Discard the entire query and fragment (including share identifiers) before storage.
  const clean = raw.split(/[?#]/u, 1)[0]!;
  if (!/^https?:\/\/[a-z0-9.]+\//iu.test(clean) || !isStorableCitationUrl(clean)) return null;
  const url = new URL(clean);
  if (!Object.hasOwn(articlePaths, url.hostname) || /\/(?:\.|%2e){1,2}\//iu.test(clean))
    return null;
  const match = articlePaths[url.hostname as keyof typeof articlePaths].exec(url.pathname);
  if (!match) return null;
  if (match[1]) {
    try {
      const term = decodeURIComponent(match[1]);
      if (/[\\/?#…]|\.\.\./u.test(term) || !normalize(term).includes(normalize(title))) return null;
    } catch {
      return null;
    }
  }
  return clean;
}

const identity = {
  position: z.number().int().min(1).max(200),
  title: z.string().trim().min(1).max(2048),
};
export const wenxinSourceSchema = z
  .discriminatedUnion("urlStatus", [
    z
      .object({ ...identity, urlStatus: z.literal("missing"), url: z.null(), method: z.null() })
      .strict(),
    z
      .object({
        ...identity,
        urlStatus: z.literal("found"),
        url: z.string(),
        method: z.enum(["address_bar", "copy_link"]),
      })
      .strict(),
  ])
  .refine(
    (row) => row.url === null || wenxinArticle(row.url, row.title) === row.url,
    "invalid search page address",
  );
export type WenxinSource = z.infer<typeof wenxinSourceSchema>;

// Exact RGBA crops are reviewed per site and device. A label or an unverified
// screen coordinate alone never authorizes a web-page tap.
const crop = z
  .object({
    x: z.number().int().nonnegative(),
    y: z.number().int().nonnegative(),
    width: z.number().int().min(16).max(512),
    height: z.number().int().min(16).max(512),
    sha256: z.string().regex(/^[a-f0-9]{64}$/u),
  })
  .strict();
export const wenxinLinksSchema = z
  .object({
    maxPages: z.number().int().min(1).max(50),
    shares: z
      .array(
        z
          .object({ site: z.enum(["baike", "sohu"]), brand: crop, share: crop, copy: crop })
          .strict(),
      )
      .max(4)
      .default([]),
  })
  .strict();
export type WenxinShare = z.infer<typeof wenxinLinksSchema>["shares"][number];
type Crop = z.infer<typeof crop>;
export function wenxinCropHash(image: PNG, { x, y, width, height }: Omit<Crop, "sha256">) {
  const hash = createHash("sha256");
  for (let j = y; j < y + height; j++) {
    const start = 4 * (j * image.width + x);
    hash.update(image.data.subarray(start, start + 4 * width));
  }
  return hash.digest("hex");
}
export function matchesCrop(image: PNG, target: Crop) {
  return wenxinCropHash(image, target) === target.sha256;
}

// The in-app browser sometimes exposes its full URL in the native top bar.
// Exclude the web document itself, including any links in its text or comments.
export function wenxinAddress(root: UiNode, height: number, title: string) {
  const values = new Set<string>();
  for (const node of descendants(root)) {
    if (
      node.packageName !== "com.baidu.newapp" ||
      !node.bounds ||
      node.bounds.top < 0 ||
      node.bounds.bottom > height * 0.16 ||
      !/^android\.widget\.(?:TextView|EditText)$/u.test(node.className)
    )
      continue;
    let parent = node.parent;
    while (parent && !parent.className.endsWith("WebView")) parent = parent.parent;
    if (parent) continue;
    for (const text of [node.text, node.desc])
      if (/^https?:\/\//iu.test(text.trim())) values.add(text.trim());
  }
  return values.size === 1 ? wenxinArticle([...values][0]!, title) : null;
}
