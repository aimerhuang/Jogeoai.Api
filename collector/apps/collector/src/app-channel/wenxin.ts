import { createHash } from "node:crypto";
import { PNG } from "pngjs";
import { z } from "zod";
import type { DeviceDriver, Selector } from "./driver.ts";
import {
  matchesCrop,
  wenxinAddress,
  wenxinArticle,
  wenxinLinksSchema,
  type WenxinSource,
  type WenxinShare,
} from "./wenxin-links.ts";
import { AppChannelError } from "./failure.ts";
import { descendants, findNodes, type Bounds, type UiNode } from "./hierarchy.ts";

// The WebView exposes neither the answer nor the action buttons. Two independently
// reviewed monochrome glyphs must occur together. Never infer text from pixels.
const glyph = z
  .object({
    x: z.number().int().nonnegative(),
    mask: z.string().max(9000).base64(),
  })
  .strict();
export const wenxinSchema = z
  .object({
    method: z.literal("wenxin"),
    width: z.number().int().min(200).max(4096),
    height: z.number().int().min(200).max(4096),
    size: z.number().int().min(16).max(80),
    copy: glyph,
    companion: glyph,
    // The search capsule changes its favicons, not its outer light-grey surround.
    search: z
      .object({
        left: z.number().int().positive(),
        right: z.number().int().positive(),
        height: z.number().int().min(24).max(128),
      })
      .strict(),
    links: wenxinLinksSchema.optional(),
    maxSwipes: z.number().int().min(1).max(30),
  })
  .strict()
  .refine(({ width, size, copy, companion, search, height, links }) => {
    for (const { brand, share, copy: link } of links?.shares ?? []) {
      if (
        new Set([brand.sha256, share.sha256, link.sha256]).size !== 3 ||
        [brand, share, link].some((c) => c.x + c.width > width || c.y + c.height > height)
      )
        return false;
    }
    if (
      copy.x + size > companion.x ||
      companion.x + size > search.left ||
      search.right > width ||
      search.right - search.left < search.height ||
      copy.mask === companion.mask
    )
      return false;
    return [copy, companion].every(({ mask }) => {
      const bytes = Buffer.from(mask, "base64");
      const ink = bytes.filter((b) => b === 1).length;
      return (
        bytes.length === size * size &&
        bytes.every((b) => b <= 1) &&
        ink >= Math.max(size, size * size * 0.06) &&
        ink < bytes.length / 2
      );
    });
  }, "requires two distinct reviewed glyphs and a separate search region");
export type WenxinRule = z.infer<typeof wenxinSchema>;
const changed = (cause: string) => new AppChannelError("app_contract_changed", undefined, cause);
const PKG = "com.baidu.newapp";
const WEB = "com.baidu.webkit.sdk.WebView";
const panelTitle = /^搜索网页([1-9][0-9]{0,2})条$/u;
const panelMarker = { className: "android.widget.TextView", textMatches: panelTitle.source };

export function wenxinViewport(root: UiNode, rule: WenxinRule): Bounds {
  const views = findNodes(root, { className: WEB });
  const b = views[0]?.bounds;
  if (
    views.length !== 1 ||
    views[0]?.packageName !== PKG ||
    !b ||
    b.left !== 0 ||
    b.right !== rule.width ||
    b.top < 0 ||
    b.bottom > rule.height ||
    b.bottom - b.top < rule.size * 2
  )
    throw changed("wenxin_viewport");
  return b;
}

export function wenxinImage(bytes: Buffer, rule: WenxinRule) {
  try {
    if (bytes.readUInt32BE(16) === rule.width && bytes.readUInt32BE(20) === rule.height)
      return PNG.sync.read(bytes);
  } catch {
    /* Do not log screenshot data or decoder errors. */
  }
  throw changed("wenxin_screen_size");
}

export function wenxinToolbar(image: PNG, b: Bounds, rule: WenxinRule) {
  const { size, width, search } = rule;
  const glyphs = [rule.copy, rule.companion].map((g) => ({
    x: g.x,
    mask: Buffer.from(g.mask, "base64"),
  }));
  const grey = (x: number, y: number) => {
    const i = (y * width + x) * 4;
    return (image.data[i]! + image.data[i + 1]! + image.data[i + 2]!) / 3;
  };
  const tolerance = Math.floor(size * size * 0.035);
  let best = Infinity,
    top = -1;
  // Scan only within the visible chat. Adjacent antialiased matches for the same
  // row count once. A second action row could belong to another turn: refuse both.
  // On the same row the audio icon can be rasterized one pixel above or
  // below Copy. Keep the error budget independent for each glyph.
  function mismatch({ x, mask }: (typeof glyphs)[number], y: number) {
    if (y < b.top || y + size > b.bottom) return Infinity;
    let errors = 0;
    for (let i = 0; i < mask.length; i++) {
      if (
        Number(grey(x + (i % size), y + Math.floor(i / size)) < 170) !== mask[i] &&
        ++errors > tolerance
      )
        return Infinity;
    }
    return errors;
  }
  for (let y = b.top; y <= b.bottom - size; y++) {
    const copy = mismatch(glyphs[0]!, y);
    if (!Number.isFinite(copy)) continue;
    const score = copy + Math.min(...[0, -1, 1].map((d) => mismatch(glyphs[1]!, y + d)));
    if (!Number.isFinite(score)) continue;
    if (top >= 0 && y - top > 2) throw changed("wenxin_multiple_rows");
    if (score < best) {
      best = score;
      top = y;
    }
  }
  if (top < 0) return undefined;
  const y = top + Math.floor(size / 2);
  const { left, right, height } = search;
  const start = y - Math.floor(height / 2);
  if (start < b.top || start + height > b.bottom) return undefined;
  // The capsule is right-aligned. Fewer favicons shorten its left side.
  // Only discard entirely blank columns, never unrecognised toolbar ink.
  let edge = right,
    ink = 0;
  for (let j = 0; j < height; j++) {
    for (let x = left; x < right; x++) {
      const g = grey(x, start + j);
      if (g < 250) edge = Math.min(edge, x);
      if (g < 180) ink++;
    }
  }
  if (edge < right) {
    if (right - edge < height || ink < height / 2) throw changed("wenxin_unknown_action");
    for (const band of [3, height - 7]) {
      let border = 0,
        fill = 0;
      for (let j = band; j < band + 4; j++) {
        for (let x = edge + Math.ceil(height / 3); x < right - height / 3; x++) {
          const g = grey(x, start + j);
          border++;
          if (g >= 225 && g < 249) fill++;
        }
      }
      if (fill < border * 0.9) throw changed("wenxin_unknown_action");
    }
  }
  return {
    y,
    copyX: rule.copy.x + Math.floor(size / 2),
    searchX: edge < right ? Math.floor((edge + right) / 2) : null,
  };
}

type Row = NonNullable<ReturnType<typeof wenxinToolbar>>;
interface ReaderScreen {
  driver: Pick<
    DeviceDriver,
    | "foregroundPackage"
    | "foregroundActivity"
    | "readClipboard"
    | "screenshotBytes"
    | "tapPoint"
    | "swipeRegionUp"
    | "back"
  >;
  assertHealthy(): Promise<void>;
  snapshot(): Promise<UiNode>;
  pause(ms: number): Promise<void>;
  visible(selector: Selector): Promise<boolean>;
}

// These are search results, not evidence of a citation or of the query used.
// A native popup, not the WebView, exposes the full untruncated row labels.
export function wenxinPage(root: UiNode) {
  const labels = [...descendants(root)].filter(
    (n) => n.packageName === PKG && n.className === "android.widget.TextView" && n.text,
  );
  const heading = labels[0];
  const count = Number(panelTitle.exec(heading?.text ?? "")?.[1]);
  if (!heading?.bounds || !count || count > 200 || heading.parent?.clickable)
    throw changed("wenxin_search_heading");
  const rows = labels.slice(1);
  if (
    !rows.length ||
    rows.some(
      (n) =>
        !n.bounds ||
        n.bounds.top < heading.bounds!.bottom ||
        !n.text.trim() ||
        n.text.length > 2048 ||
        ![n.parent, n.parent?.parent, n.parent?.parent?.parent].some(
          (p) =>
            p?.clickable &&
            p.className === "android.widget.FrameLayout" &&
            p.packageName === PKG &&
            p.bounds &&
            p.bounds.top >= heading.bounds!.bottom,
        ),
    )
  )
    throw changed("wenxin_search_rows");
  return {
    count,
    titles: rows.map((n) => n.text.trim()),
    rows: rows.map((n) => n.bounds!),
    bounds: {
      left: 0,
      right: Math.max(...rows.map((n) => n.bounds!.right)),
      top: rows[0]!.bounds!.top,
      bottom: rows.at(-1)!.bounds!.bottom,
    },
  };
}

// A repeated title at the seam may admit several overlaps. Keep the possible
// orders until the stated total disambiguates them. Never grow a stationary
// viewport or guess between two different complete orders.
function appendPage(orders: string[][], page: string[], count: number) {
  const next: string[][] = [];
  let overlaps = false;
  for (const order of orders) {
    for (let n = Math.min(order.length, page.length); n > 0; n--) {
      if (!order.slice(-n).every((title, i) => title === page[i])) continue;
      overlaps = true;
      const candidate = order.concat(page.slice(n));
      if (
        candidate.length <= count &&
        !next.some(
          (other) => other.length === candidate.length && other.every((v, i) => v === candidate[i]),
        )
      )
        next.push(candidate);
      if (next.length > 16) throw changed("wenxin_search_ambiguous");
      if (n === page.length) break;
    }
  }
  if (!overlaps) throw changed("wenxin_search_gap");
  if (!next.length) throw changed("citation_count");
  return next;
}

export class WenxinReader {
  private swipes = 0;
  private settled?: Row;
  private fingerprint?: string;
  constructor(
    private readonly screen: ReaderScreen,
    private readonly rule: WenxinRule,
    private readonly welcome: Selector,
    private readonly pollMs: number,
    private readonly idle: Selector,
  ) {}

  private async guard() {
    await this.screen.assertHealthy();
    if ((await this.screen.driver.foregroundPackage()) !== PKG) throw changed("wenxin_foreground");
  }
  private async frame() {
    const { driver } = this.screen;
    if (!driver.screenshotBytes || !driver.tapPoint || !driver.swipeRegionUp)
      throw changed("wenxin_driver");
    await this.guard();
    const root = await this.screen.snapshot();
    const bounds = wenxinViewport(root, this.rule);
    const image = wenxinImage(await driver.screenshotBytes(), this.rule);
    return this.inspect(root, bounds, image);
  }
  // Recheck the exact settled answer on the very PNG being cropped, not an
  // earlier screenshot or the native idle button below the WebView.
  screenshotEnd(root: UiNode, image: PNG) {
    const { row, welcome, ready, fingerprint } = this.inspect(
      root,
      wenxinViewport(root, this.rule),
      image,
    );
    if (!ready || welcome || !row || fingerprint !== this.fingerprint)
      throw changed("wenxin_row_moved");
    const size = Math.max(this.rule.search.height, this.rule.size);
    return { top: row.y - Math.floor(size / 2), bottom: row.y + Math.ceil(size / 2) };
  }
  private inspect(root: UiNode, bounds: Bounds, image: PNG) {
    const controls = findNodes(root, this.idle);
    const ready = controls.length === 1 && this.rightControl(controls[0]?.bounds);
    const row = ready ? wenxinToolbar(image, bounds, this.rule) : undefined;
    const hash = createHash("sha256");
    const { right, height } = this.rule.search;
    const left = row?.searchX ? 2 * row.searchX - right + 1 : right;
    const top = row && row.searchX !== null ? row.y - Math.floor(height / 2) : -height;
    // Favicons may load late. Ignore only the verified capsule's interior,
    // retaining the row geometry, answer pixels and the rest of the toolbar.
    hash.update(JSON.stringify({ bounds, row }));
    for (let y = bounds.top; y < bounds.bottom; y++) {
      const offset = y * image.width * 4;
      if (y >= top + 7 && y < top + height - 7) {
        hash.update(image.data.subarray(offset, offset + left * 4));
        hash.update(image.data.subarray(offset + right * 4, offset + image.width * 4));
      } else hash.update(image.data.subarray(offset, offset + image.width * 4));
    }
    const fingerprint = hash.digest("hex");
    return {
      bounds,
      row,
      welcome: findNodes(root, this.welcome).length === 1,
      ready,
      fingerprint,
    };
  }
  // The send/idle button occupies the right edge of the composer. While
  // generating, an otherwise identical unlabeled control moves one place left.
  rightControl(b: Bounds | null | undefined) {
    return (
      !!b &&
      b.top > this.rule.height / 2 &&
      b.bottom <= this.rule.height &&
      b.top < b.bottom &&
      b.left >= 0 &&
      b.right <= this.rule.width &&
      b.left < b.right &&
      (b.left + b.right) / 2 > this.rule.width * 0.88
    );
  }
  async verifyChatSurface() {
    await this.guard();
    wenxinViewport(await this.screen.snapshot(), this.rule);
  }
  async verifyEmpty() {
    const { welcome, row, ready } = await this.frame();
    if (!ready || !welcome || row) throw changed("conversation_not_empty");
  }
  // Called only after the native generating control has gone away. The caller
  // requires two identical observations separated by the normal completion poll.
  async observe() {
    const { bounds, row, welcome, ready, fingerprint } = await this.frame();
    if (!ready || welcome) return undefined;
    if (!row) {
      if (this.swipes++ >= this.rule.maxSwipes) throw changed("answer_end_not_visible");
      await this.guard();
      await this.screen.driver.swipeRegionUp!(bounds);
      return undefined;
    }
    this.settled = row;
    this.fingerprint = fingerprint;
    return fingerprint;
  }
  private async tap(kind: "searchX" | "copyX") {
    const { row, welcome, ready, fingerprint } = await this.frame();
    if (
      !ready ||
      fingerprint !== this.fingerprint ||
      welcome ||
      !row ||
      row.y !== this.settled?.y ||
      row.searchX !== this.settled.searchX ||
      row[kind] === null
    )
      throw changed("wenxin_row_moved");
    await this.guard();
    await this.screen.driver.tapPoint!(row[kind], row.y);
  }
  private async openPages() {
    await this.tap("searchX");
    const marker = panelMarker;
    for (let i = 0; i < 10 && !(await this.screen.visible(marker)); i++)
      await this.screen.pause(this.pollMs);
    await this.guard();
    if (!(await this.screen.visible(marker))) throw changed("wenxin_search_heading");
  }
  async searchPages(): Promise<string[]> {
    if (!this.settled) throw changed("answer_end_not_visible");
    if (this.settled.searchX === null) return [];
    await this.openPages();
    // Close only the recognised sheet. A challenge or an unexpected new screen
    // must be left untouched, even if a preceding count/overlap check failed.
    let pages: string[];
    try {
      pages = await this.readPages();
    } catch (error) {
      if (error instanceof AppChannelError && error.code === "app_contract_changed")
        await this.closePages();
      throw error;
    }
    await this.closePages();
    return pages;
  }
  private async closePages() {
    const marker = panelMarker;
    await this.guard();
    if (!(await this.screen.visible(marker))) throw changed("wenxin_search_heading");
    await this.screen.driver.back();
    for (let i = 0; i < 10 && (await this.screen.visible(marker)); i++)
      await this.screen.pause(this.pollMs);
    if (await this.screen.visible(marker)) throw changed("source_panel_still_open");
    await this.screen.pause(this.pollMs);
  }
  private async readPages() {
    let orders: string[][] = [];
    let stated: number | undefined;
    for (let i = 0; i <= this.rule.maxSwipes; i++) {
      await this.guard();
      const page = wenxinPage(await this.screen.snapshot());
      stated ??= page.count;
      if (stated !== page.count || page.titles.length > stated) throw changed("citation_count");
      orders = i ? appendPage(orders, page.titles, stated) : [page.titles];
      if (orders.every((order) => order.length === stated) || i === this.rule.maxSwipes) break;
      await this.guard();
      await this.screen.driver.swipeRegionUp!(page.bounds);
      await this.screen.pause(this.pollMs);
    }
    const complete = orders.filter((order) => order.length === stated);
    if (complete.length !== 1) throw changed("citation_count");
    return complete[0]!;
  }
  // Optional second pass, only after the answer clipboard has been validated.
  // Rebind by the whole visible sequence, not the first occurrence of a title.
  async readLinks(sources: WenxinSource[]) {
    const { links } = this.rule;
    if (!links || !sources.length || !this.screen.driver.foregroundActivity) return;
    // Wait out Android's clipboard preview, but never click a different turn.
    for (let i = 0; ; i++) {
      await this.screen.pause(this.pollMs);
      try {
        const frame = await this.frame();
        if (frame.ready && !frame.welcome && frame.fingerprint === this.fingerprint) break;
      } catch (error) {
        // The clipboard preview can cover the action row. Do not swipe to
        // recover an optional link pass, or suppress a foreground/blocker fault.
        if (!(error instanceof AppChannelError && error.cause === "wenxin_unknown_action"))
          throw error;
      }
      if (i === 7) return;
    }
    await this.openPages();
    let swipes = 0;
    let next = 0;
    const limit = Math.min(links.maxPages, sources.length);
    while (next < limit) {
      await this.guard();
      const page = wenxinPage(await this.screen.snapshot());
      if (page.count !== sources.length) break;
      const starts = sources.flatMap((_, i) =>
        page.titles.every((title, j) => sources[i + j]?.title === title) ? [i] : [],
      );
      if (starts.length !== 1 || starts[0]! > next) break;
      const offset = next - starts[0]!;
      const row = page.rows[offset];
      if (!row || row.bottom - row.top < 12) {
        if (swipes++ >= this.rule.maxSwipes) break;
        await this.guard();
        await this.screen.driver.swipeRegionUp!(page.bounds);
        await this.screen.pause(this.pollMs);
        continue;
      }
      if (
        row.left < 0 ||
        row.right > this.rule.width ||
        row.right <= row.left ||
        row.bottom > this.rule.height
      )
        break;
      const source = sources[next]!;
      await this.guard();
      const current = wenxinPage(await this.screen.snapshot());
      if (
        current.count !== page.count ||
        JSON.stringify(current.titles) !== JSON.stringify(page.titles) ||
        JSON.stringify(current.rows[offset]) !== JSON.stringify(row)
      )
        break;
      await this.screen.driver.tapPoint!(
        Math.floor((row.left + row.right) / 2),
        Math.floor((row.top + row.bottom) / 2),
      );
      const result = await this.readDestination(source.title);
      if (result) sources[next] = { ...source, ...result, urlStatus: "found" };
      next++;
    }
    await this.closePages();
    await this.verifyChatSurface();
  }

  private async browser() {
    await this.guard();
    return /(?:^|\.)BrowserActivity$/u.test((await this.screen.driver.foregroundActivity!()) ?? "");
  }
  private async checkBrowser() {
    if (!(await this.browser())) throw changed("wenxin_browser");
  }
  private async browserImage() {
    await this.checkBrowser();
    return wenxinImage(await this.screen.driver.screenshotBytes!(), this.rule);
  }
  private async browserTap(target: { x: number; y: number; width: number; height: number }) {
    await this.checkBrowser();
    await this.screen.driver.tapPoint!(
      target.x + Math.floor(target.width / 2),
      target.y + Math.floor(target.height / 2),
    );
    await this.screen.pause(this.pollMs);
  }
  private async readDestination(title: string) {
    for (let i = 0; i < 6; i++) {
      await this.screen.pause(this.pollMs);
      if (await this.browser()) {
        const result = await this.addressOrCopy(title);
        // Even an unsupported page may be left only from the known browser.
        await this.checkBrowser();
        await this.screen.driver.back();
        for (let j = 0; j < 10; j++) {
          await this.screen.pause(this.pollMs);
          await this.guard();
          if (await this.screen.visible(panelMarker)) return result;
        }
        throw changed("wenxin_panel_not_restored");
      }
    }
    if (!(await this.screen.visible(panelMarker))) throw changed("wenxin_browser");
    return null;
  }
  private async addressOrCopy(title: string) {
    const profiles = this.rule.links!.shares;
    for (let i = 0; i < 6; i++) {
      await this.screen.pause(this.pollMs);
      await this.checkBrowser();
      const address = wenxinAddress(await this.screen.snapshot(), this.rule.height, title);
      if (address) {
        await this.screen.pause(this.pollMs);
        await this.checkBrowser();
        if (wenxinAddress(await this.screen.snapshot(), this.rule.height, title) === address)
          return { url: address, method: "address_bar" as const };
        continue;
      }
      if (!profiles.length) continue;
      const image = await this.browserImage();
      const matches = profiles.filter(
        (p) => matchesCrop(image, p.brand) && matchesCrop(image, p.share),
      );
      if (matches.length !== 1) continue;
      const { brand, share, copy } = matches[0]!;
      if (matchesCrop(image, copy)) return null;
      await this.screen.pause(this.pollMs);
      const stable = await this.browserImage();
      if (!matchesCrop(stable, brand) || !matchesCrop(stable, share) || matchesCrop(stable, copy))
        continue;
      await this.browserTap(share);
      return this.copyAddress(matches[0]!, title);
    }
    return null;
  }
  private async copyAddress({ copy, site }: WenxinShare, title: string) {
    for (let i = 0; !matchesCrop(await this.browserImage(), copy); i++) {
      if (i === 4) return null;
      await this.screen.pause(this.pollMs);
    }
    const previous = (await this.screen.driver.readClipboard()).trim();
    await this.screen.pause(this.pollMs);
    if (!matchesCrop(await this.browserImage(), copy)) return null;
    await this.browserTap(copy);
    for (let i = 0; i < 5; i++) {
      const raw = (await this.screen.driver.readClipboard()).trim();
      await this.screen.pause(this.pollMs);
      if (!raw || previous === raw) continue;
      const url = wenxinArticle(raw, title);
      if (!url || raw !== (await this.screen.driver.readClipboard()).trim()) return null;
      const host = new URL(url).hostname;
      if (
        site === "baike"
          ? host !== "baike.baidu.com"
          : !["m.sohu.com", "www.sohu.com"].includes(host)
      )
        return null;
      return { url, method: "copy_link" as const };
    }
    return null;
  }
  async copy() {
    await this.tap("copyX");
  }
}
