import { currentTurn, TURNS } from "./turn.ts";
import type { Locator, Page } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";
import { readAnswerMarkdown } from "../adapters/answer-markdown.ts";
import { createWebHumanizer, type WebHumanizer } from "./humanize.ts";
import {
  INLINE_LINKS,
  MODE_WORDS,
  READ_ANSWER,
  SCROLL_SIDE_PANELS,
  VISIBLE_LINKS,
  DOM_CLICK_ALL,
  inPage,
  type PageLink,
} from "./page-scripts.ts";

// Per-platform readers of a finished answer (T2/T3 verified, collector/docs/12-19-web-camoufox-cn).
// Each reads the last answer of the open conversation and its sources, and returns the App-shaped
// fields. Nothing here types or sends: the session has already sent the question once.

export type VisibleState = "on" | "off" | "unknown";
export type QueryAvailability = "available" | "empty" | "not_exposed" | "unreadable" | "unknown";

export interface WebCitation {
  title: string | null;
  site: string | null;
  url: string | null;
  list: "inline" | "search_results";
}

/** Only Doubao combines the answer's links with its expanded reference list. */
export const includeWebPanel = (platform: AppPlatformCode) => platform === "doubao";

export interface WebReadResult {
  answerText: string;
  citations: WebCitation[];
  /** Sources the page declared (null: the page shows no count). */
  declaredSources: number | null;
  /** Search-result rows read (before de-duplication with inline links). */
  searchRead: number;
  /** Panel rows as the page listed them, repeated addresses included. */
  panelRows: number;
  inlineMarkers: number;
  /** Local diagnostics only, not part of the result submitted to the API. */
  sourceClicks?: number;
  webSearch: VisibleState;
  deepThinking: VisibleState;
  queryAvailability: QueryAvailability;
  searchQueries: string[] | null;
  /** The user message right before the answer equals the question sent (normalized whitespace). */
  ownership: boolean;
}

export type WebReader = (
  page: Page,
  question: string,
  humanizer?: WebHumanizer,
  /** Standalone diagnostics can still inspect the platform's separate source panel. */
  readPanel?: boolean,
) => Promise<WebReadResult>;

const norm = (value: string | null | undefined) => (value ?? "").replace(/\s+/gu, " ").trim();

/** A stable status notice is not a completed answer. */
export function usableAnswer(read: WebReadResult, question: string) {
  const text = norm(read.answerText);
  if (!read.ownership || !text || text === norm(question)) return false;
  return !(
    text.length <= 120 &&
    /^(?:网络异常|网络错误|请求失败|生成失败|系统繁忙|服务器繁忙|服务暂不可用|当前访问人数过多|出错了|Something went wrong|Network error)(?:[，。！：,.:!\s]|$)/iu.test(
      text,
    )
  );
}

function host(url: string | null): string | null {
  if (!url) return null;
  try {
    return new URL(url).hostname;
  } catch {
    return null;
  }
}

// The screenshot and text recheck use the reader's own boundaries, including inline exclusions.
const doubaoSearch = '[data-plugin-identifier*="search_query_result_block"]';
export const ANSWER_BODIES = {
  deepseek: {
    message: ".ds-message:has(.ds-assistant-message-main-content)",
    body: ".ds-assistant-message-main-content",
    ignore: ".ds-markdown-cite",
  },
  doubao: {
    ...TURNS.doubao,
    ignore: `[data-testid="carousel-item"], [data-testid="mdbox_image"], [data-testid="video-box-bg-image"], ${doubaoSearch}`,
  },
  tencent_yuanbao: {
    ...TURNS.tencent_yuanbao,
    ignore:
      ".ybc-li-component__dot-wp, .hyc-common-markdown__ref-list, .hyc-common-markdown__goods-card-v2, [class*='ybc-chat-videoBoxV2-bigCard'], .hyc-replace-location-mapGL",
  },
  qwen: { ...TURNS.qwen, ignore: "button" },
  kimi: { ...TURNS.kimi, ignore: ".toolcall-container, .thinking-container" },
  ernie: { ...TURNS.ernie, ignore: ".ai-agent-process, .cosd-agent-process" },
  zhipu_qingyan: { ...TURNS.zhipu_qingyan, ignore: ".markdown-table-copy, [class*='copy']" },
} satisfies Record<AppPlatformCode, { message: string; body: string; ignore: string }>;

export async function readAnswer(
  page: Page,
  platform: AppPlatformCode,
  timeout = 30_000,
): Promise<string> {
  const { message, body, ignore } = ANSWER_BODIES[platform];
  const root = page.locator(message).last();
  await root.waitFor({ timeout });
  if (platform === "doubao" || platform === "tencent_yuanbao") {
    const formatted = await readAnswerMarkdown(
      root,
      {
        selectors: { answerBody: body, answerIgnore: ignore || undefined },
      },
      timeout,
    );
    if (formatted) return formatted;
  }
  return (
    (await inPage<string | null>(page, READ_ANSWER, {
      message,
      body,
      ignore,
      stripLinks: platform === "zhipu_qingyan" ? ".part-bubble .markdown-body a[href]" : "",
    })) ?? ""
  );
}

const inlineLinks = (page: Page, message: string, selector: string) =>
  inPage<PageLink[]>(page, INLINE_LINKS, { message, selector });

const modeWords = (page: Page, words: string[]) => inPage<string[]>(page, MODE_WORDS, words);

/** Clicks `opener`, scrolls side panels, and returns the visible links that were not there before. */
async function linksOpenedBy(
  page: Page,
  opener: Locator,
  humanizer: WebHumanizer,
  exclude?: string,
  observeRows?: (rows: PageLink[]) => void,
): Promise<PageLink[]> {
  const collect = () => inPage<PageLink[]>(page, VISIBLE_LINKS, exclude ?? null);
  const before = new Set((await collect()).map((link) => link.url));
  await humanizer.click(page, opener);
  if (humanizer.enabled) await humanizer.beforeRead(page);
  else await page.waitForTimeout(2_500);
  const links = new Map<string, PageLink>();
  for (let i = 0; i <= 8; i++) {
    const rows = (await collect()).filter((link) => !before.has(link.url));
    observeRows?.(rows);
    for (const link of rows) {
      if (!links.has(link.url)) links.set(link.url, link);
    }
    if (i === 8 || !(await inPage<boolean>(page, SCROLL_SIDE_PANELS))) break;
    // The page-side script handles nested panels; this wheel pass keeps the interaction
    // observable and lets lazy content settle before the next DOM snapshot.
    await humanizer.scroll(page, 420);
    if (!humanizer.enabled) await page.waitForTimeout(400);
  }
  return [...links.values()];
}

interface Parts {
  answerText: string;
  inline: PageLink[];
  results: { url: string | null; title: string | null }[];
  /** Panel rows before this reader dropped repeated addresses (default: it dropped none). */
  panelRows?: number;
  declared: number | null;
  queries?: string[] | null;
  queryAvailability?: QueryAvailability;
  webSearch?: VisibleState;
  deepThinking?: VisibleState;
  ownership: boolean;
}

function finish(parts: Parts): WebReadResult {
  return {
    answerText: parts.answerText,
    citations: [
      ...parts.inline.map((link) => ({
        title: norm(link.text) || null,
        site: host(link.url),
        url: link.url,
        list: "inline" as const,
      })),
      ...parts.results.map((row) => ({
        title: norm(row.title) || null,
        site: host(row.url),
        url: row.url,
        list: "search_results" as const,
      })),
    ],
    declaredSources: parts.declared,
    searchRead: parts.results.length,
    panelRows: parts.panelRows ?? parts.results.length,
    inlineMarkers: parts.inline.length,
    webSearch: parts.webSearch ?? "unknown",
    deepThinking: parts.deepThinking ?? "unknown",
    queryAvailability: parts.queryAvailability ?? "not_exposed",
    searchQueries: parts.queries ?? null,
    ownership: parts.ownership,
  };
}

const firstNumber = (text: string, pattern: RegExp) => {
  const value = Number(pattern.exec(text)?.[1] ?? Number.NaN);
  return Number.isFinite(value) ? value : null;
};

const deepseek: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = ANSWER_BODIES.deepseek;
  await humanizer.beforeRead(page);
  await page.locator(message).last().waitFor({ timeout: 30_000 });
  const read = await inPage<{
    answerText: string;
    inline: PageLink[];
    declared: number | null;
    user: string | null;
  }>(
    page,
    `() => {
      const ms = [...document.querySelectorAll(".ds-message")];
      const i = ms.findLastIndex((e) => e.querySelector(".ds-assistant-message-main-content"));
      const m = ms[i];
      const main = m.querySelector(".ds-assistant-message-main-content");
      const inline = [...main.querySelectorAll("a[href]")]
        .filter(a => /^(https?:)?[/][/]/i.test(a.getAttribute('href').trim()) && !a.closest('.thinking-container,.toolcall-container,.search-view-card'))
        .map(a => ({ url: a.href, text: a.closest('[data-citation-group]') ? '' : a.innerText.trim().slice(0, 200) }));
      const cites = [...main.querySelectorAll(".ds-markdown-cite")];
      cites.forEach((e) => (e.style.display = "none"));
      const answerText = main.innerText.trim();
      cites.forEach((e) => (e.style.display = ""));
      const opener = [...m.querySelectorAll("span,div")].find((e) => /^搜索到\\s*\\d+\\s*个网页$/.test((e.innerText || "").trim()));
      return { answerText, inline, declared: opener ? Number(opener.innerText.match(/\\d+/)[0]) : null,
        user: i > 0 ? ms[i - 1].innerText.trim() : null };
    }`,
  );
  let results: { url: string | null; title: string | null }[] = [];
  if (readPanel && read.declared) {
    const opener = page
      .locator(message)
      .last()
      .getByText(/^搜索到\s*\d+\s*个网页$/u)
      .first();
    await humanizer.click(page, opener);
    await page
      .getByRole("heading", { name: "搜索结果" })
      .first()
      .waitFor({ timeout: 10_000 })
      .catch(() => undefined);
    if (humanizer.enabled) await humanizer.beforeRead(page);
    else await page.waitForTimeout(1_500);
    results = await inPage(
      page,
      `() => [...document.querySelectorAll("a[href]:has(.search-view-card__title)")].map((a) => ({
        url: a.href, title: a.querySelector(".search-view-card__title")?.innerText.trim() || null }))`,
    );
    if (results.length === 0)
      results = (await linksOpenedBy(page, opener, humanizer)).map((l) => ({
        url: l.url,
        title: l.text,
      }));
    await page.keyboard.press("Escape");
  }
  const toggle = (label: string) =>
    inPage<VisibleState>(
      page,
      `(label) => { const b = [...document.querySelectorAll(".ds-toggle-button")].find((e) => e.innerText.trim() === label);
        return !b ? "unknown" : b.classList.contains("ds-toggle-button--selected") ? "on" : "off"; }`,
      label,
    );
  return finish({
    answerText: read.answerText,
    inline: read.inline,
    results,
    declared: read.declared,
    webSearch: await toggle("智能搜索"),
    deepThinking: await toggle("深度思考"),
    ownership: norm(read.user) === norm(question),
  });
};

// Doubao also renders citations as copyable spans instead of anchors. Take the
// address offered by the marker itself, without opening it or querying its site.
const DOUBAO_INLINE = String.raw`({ message, body, ignore }) => {
  const answer = [...document.querySelectorAll(message)].at(-1);
  if (!answer) return [];
  const links = new Map();
  for (const el of answer.querySelectorAll('a[href], [data-message-reference][data-copy-href]')) {
    if (!el.closest(body) || el.closest(ignore)) continue;
    const url = el.matches('a[href]') ? el.href : el.getAttribute('data-copy-href')?.trim();
    if (!/^https?:\/\//i.test(url)) continue;
    const text = (el.getAttribute('data-copy-label') || el.innerText || '').trim().slice(0, 300);
    if (!links.get(url)?.text) links.set(url, { url, text });
  }
  return [...links.values()];
}`;

// Never scan the whole document: an older answer or a navigation link can be
// visible beside this group's references. Read before moving the scroll position
// because virtual lists discard earlier rows when the next ones appear.
const DOUBAO_REFERENCE_WINDOW = String.raw`({ message, block, index, advance }) => {
  const answer = [...document.querySelectorAll(message)].at(-1);
  const group = answer?.querySelectorAll(block)[index];
  if (!group) return null;
  const anchors = [...group.querySelectorAll('a[data-thinking-box-tool-call="true"], a[href^="http"]')];
  const rows = anchors.map(a => ({
    url: /^https?:\/\//i.test(a.getAttribute('href') || '') ? a.href : null,
    title: a.innerText.trim().replace(/^\d+\.\s*/, '').split('\n')[0] || null
  }));
  const quoted = [...group.querySelectorAll('div')].map(d => d.innerText.trim()).filter(t => /^“[^”]+”/.test(t));
  const caption = group.innerText;
  let moved = false;
  if (advance) {
    for (const el of [group, ...group.querySelectorAll('div,ul,ol,section')]) {
      if (el.clientHeight < 1 || el.scrollHeight <= el.clientHeight + 1 ||
          !/^(auto|scroll)$/.test(getComputedStyle(el).overflowY) ||
          !anchors.some(a => el.contains(a))) continue;
      const before = el.scrollTop;
      el.scrollTop += Math.max(1, Math.floor(el.clientHeight * 0.8));
      if (el.scrollTop > before) { moved = true; break; }
    }
  }
  return { rows, quoted, caption, moved };
}`;

type DoubaoWindow = {
  rows: Parts["results"];
  quoted: string[];
  caption: string;
  moved: boolean;
};

async function doubaoGroup(
  page: Page,
  group: Locator,
  index: number,
  caption: string,
  humanizer: WebHumanizer,
  deadline: number,
) {
  const countOf = (text: string) => firstNumber(text, /参考\s*(\d+)\s*篇资料/u);
  let count = countOf(caption);
  let clicks = 0;
  const click = async (target: Locator) => {
    await humanizer.click(page, target, { timeout: 5_000 });
    clicks++;
  };
  const toggle = group.locator("[data-copy-ignore]:visible:not(a)", { hasText: "篇资料" }).first();
  const preview = await group.locator('a[href^="http"]:visible').count();
  let tryPreview = false;
  if (await toggle.isVisible()) {
    const expanded = await toggle.getAttribute("aria-expanded");
    if (Date.now() < deadline && (expanded === "false" || (expanded === null && !preview))) {
      await click(toggle);
      if (humanizer.enabled) await humanizer.beforeRead(page);
    } else tryPreview = expanded === null && preview > 0;
  }
  const links = new Map<string, Parts["results"][number]>();
  const quotes = new Set<string>();
  let largest: Parts["results"] = [];
  let idle = 0;
  let expandedAt = -1;
  for (let pass = 0; pass < 48; pass++) {
    const part = await inPage<DoubaoWindow | null>(page, DOUBAO_REFERENCE_WINDOW, {
      message: TURNS.doubao.message,
      block: doubaoSearch,
      index,
      advance: count !== null && count > preview,
    });
    if (!part) break;
    const current = countOf(part.caption);
    if (current !== null) count = Math.max(count ?? 0, current);
    for (const quote of part.quoted) quotes.add(quote);
    const before = links.size;
    for (const row of part.rows) {
      if (row.url && !links.get(row.url)?.title) links.set(row.url, row);
    }
    if (part.rows.length >= largest.length) largest = part.rows;
    if ((count !== null && links.size >= count) || Date.now() >= deadline) break;
    if (expandedAt < links.size && count !== null && links.size < count) {
      const more = group
        .locator('button:visible, [role="button"]:visible:not(a)')
        .filter({ hasText: /^(?:展开更多|加载更多|查看更多|展开全部)(?:资料|来源)?$/u })
        .first();
      if (await more.isVisible()) {
        await click(more);
        expandedAt = links.size;
        tryPreview = false;
        idle = 0;
      } else if (
        tryPreview &&
        idle >= 2 &&
        !part.moved &&
        before === links.size &&
        (await toggle.isVisible()) &&
        (await toggle.getAttribute("aria-expanded")) !== "true"
      ) {
        // Some collapsed groups show a few preview links but have no aria state.
        // Keep their rows before testing the existing toggle once, never in a loop.
        tryPreview = false;
        await click(toggle);
        idle = 0;
      }
    }
    idle = part.moved || links.size > before ? 0 : idle + 1;
    if (idle >= (count === null && links.size ? 1 : 8)) break;
    await page.waitForTimeout(300);
  }
  // Only duplicates observed together are evidence of repeated sources. Do not
  // count the same row again on every scroll or denominator checks are weakened.
  const missing = largest.filter((row) => !row.url);
  const rows = [...links.values(), ...missing];
  return {
    count,
    rows,
    panelRows: Math.max(largest.length, rows.length),
    quoted: [...quotes],
    clicks,
  };
}

const doubao: WebReader = async (page, question, humanizer = createWebHumanizer()) => {
  const { message } = TURNS.doubao;
  await humanizer.beforeRead(page);
  const block = doubaoSearch;
  const answerText = await readAnswer(page, "doubao");
  const inline = await inPage<PageLink[]>(page, DOUBAO_INLINE, ANSWER_BODIES.doubao);
  let sourceClicks = 0;
  const blocks = page.locator(message).last().locator(block);
  let declared: number | null = null;
  const results: Parts["results"] = [];
  let queries: string[] | null = null;
  let queryAvailability: QueryAvailability = "not_exposed";
  let panelRows = 0;
  if ((await blocks.count()) > 0) {
    const captions = await blocks.allInnerTexts();
    const caption = captions.join("\n");
    const deadline = Date.now() + 25_000;
    const quoted: string[] = [];
    const seen = new Set<string>();
    for (const [i, text] of captions.entries()) {
      const {
        count,
        rows,
        panelRows: groupRows,
        clicks,
        quoted: terms,
      } = await doubaoGroup(page, blocks.nth(i), i, text, humanizer, deadline);
      sourceClicks += clicks;
      if (count !== null) declared = (declared ?? 0) + count;
      panelRows += groupRows;
      quoted.push(...terms);
      for (const row of rows) {
        if (row.url && seen.has(row.url)) continue;
        if (row.url) seen.add(row.url);
        results.push(row);
      }
    }
    const parsed = [
      ...new Set(quoted.flatMap((t) => [...t.matchAll(/“([^”]+)”/gu)].map((m) => m[1] ?? ""))),
    ].filter(Boolean);
    queries = parsed.length > 0 ? parsed : null;
    queryAvailability =
      parsed.length > 0
        ? "available"
        : /搜索\s*\d+\s*个关键词/u.test(caption)
          ? "unreadable"
          : "not_exposed";
  }
  const modes = await modeWords(page, ["快速", "思考"]);
  const result = finish({
    answerText,
    inline,
    results,
    panelRows,
    declared,
    queries,
    queryAvailability,
    webSearch: declared ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: (await currentTurn(page, "doubao", question)).owned,
  });
  return { ...result, sourceClicks };
};

const yuanbao: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = TURNS.tencent_yuanbao;
  await humanizer.beforeRead(page);
  const answerText = await readAnswer(page, "tencent_yuanbao");
  const inline = await inlineLinks(
    page,
    message,
    ".hyc-common-markdown a[href]:not(.hyc-replace-location-mapGL a, .hyc-common-markdown__ref-list a, .hyc-common-markdown__goods-card-v2 a, .agent-dialogue-references a)",
  );
  const toggle = page
    .locator(message)
    .last()
    .locator('[aria-label^="引用"][aria-label$="篇资料作为参考"]')
    .first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  if (readPanel && (await toggle.count()) > 0) {
    declared = firstNumber((await toggle.getAttribute("aria-label")) ?? "", /引用(\d+)篇/u);
    await humanizer.click(page, toggle);
    await page
      .locator(".t-drawer--open .agent-dialogue-references")
      .waitFor({ timeout: 10_000 })
      .catch(() => undefined);
    if (humanizer.enabled) await humanizer.beforeRead(page);
    else await page.waitForTimeout(1_500);
    results = await inPage(
      page,
      `() => [...document.querySelectorAll(".t-drawer--open .agent-dialogue-references__item .hyc-common-markdown__ref_card")]
        .map((c) => ({ url: c.getAttribute("data-url") || null, title: c.querySelector(".hyc-common-markdown__ref_card-title")?.innerText.trim() || null }))`,
    );
    const close = page.locator(".agent-dialogue-references__close button").first();
    await humanizer
      .click(page, close, { timeout: 5_000 })
      .catch(() => page.keyboard.press("Escape"));
  }
  const queries = await inPage<string[]>(
    page,
    `(message) => {
      const root = [...document.querySelectorAll(message)].at(-1);
      if (!root) return [];
      return [...root.querySelectorAll("[class*='agent-process-timeline_groupHeader']")]
        .map((e) => (e.textContent || "").replace(/^\\s*(?:正在|已)检索\\s*/u, "").trim())
        .filter((text) => text && !/^搜索(?:完成|资料)?$/u.test(text));
    }`,
    message,
  );
  const modes = await modeWords(page, ["快速回答", "深度思考"]);
  return finish({
    answerText,
    inline,
    results,
    declared,
    queries: [...new Set(queries)],
    queryAvailability: queries.length > 0 ? "available" : "not_exposed",
    webSearch: declared || (await toggle.count()) ? "on" : "unknown",
    deepThinking: modes.includes("快速回答") ? "off" : "unknown",
    ownership: (await currentTurn(page, "tencent_yuanbao", question)).owned,
  });
};

const qwen: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = TURNS.qwen;
  await humanizer.beforeRead(page);
  // Follow-up suggestion chips are buttons inside the answer.
  const answerText = await readAnswer(page, "qwen");
  const inline = await inlineLinks(
    page,
    message,
    '.qk-markdown a[href]:not(button a, [class*="reference-wrap"] a, [class*="source-item"] a)',
  );
  const toggle = page.locator(message).last().locator('[class*="reference-wrap"]').first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  if (readPanel && (await toggle.count()) > 0) {
    declared = firstNumber(await toggle.innerText(), /(\d+)\s*篇来源/u);
    await humanizer.click(page, toggle);
    if (humanizer.enabled) await humanizer.beforeRead(page);
    else await page.waitForTimeout(2_500);
    results = await inPage(
      page,
      `() => [...document.querySelectorAll('[class*="source-item"][data-click-extra]')].map((c) => {
        try { const x = JSON.parse(c.getAttribute("data-click-extra")); return { url: x.url || null, title: x.title || c.innerText.trim().split("\\n")[0] }; }
        catch { return { url: null, title: c.innerText.trim().split("\\n")[0] }; } })`,
    );
  }
  const modes = await modeWords(page, ["快速", "思考"]);
  return finish({
    answerText,
    inline,
    results,
    declared,
    webSearch: declared || (await toggle.count()) ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: (await currentTurn(page, "qwen", question)).owned,
  });
};

const kimi: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = TURNS.kimi;
  await humanizer.beforeRead(page);
  // Answer markdown can share a rollup part with the thinking block: hide tool calls instead.
  const answerText = await readAnswer(page, "kimi");
  const inline = await inlineLinks(
    page,
    message,
    ".segment-assistant .markdown a[href]:not(.toolcall-container a, .thinking-container a, .toolcall-web_search a)",
  );
  // Sources sit in web_search tool calls collapsed to zero height; Playwright refuses to click
  // them, a DOM click expands each step and renders its result list.
  const counts = await inPage<number[]>(
    page,
    `(message) => [...[...document.querySelectorAll(message)].at(-1).querySelectorAll(".toolcall-web_search .toolcall-trigger")]
      .map((t) => Number((t.textContent.match(/(\\d+)\\s*个网页/) || [])[1] || 0))`,
    message,
  );
  if (readPanel) {
    await inPage(page, DOM_CLICK_ALL, {
      message,
      selector: ".toolcall-web_search .toolcall-trigger[aria-expanded='false']",
    });
    if (humanizer.enabled) await humanizer.beforeRead(page);
    else await page.waitForTimeout(3_000);
  }
  const raw = readPanel
    ? await inPage<{ url: string; title: string | null }[]>(
        page,
        `(message) => [...[...document.querySelectorAll(message)].at(-1).querySelectorAll(".toolcall-web_search a.search-tool-detail-item[href^='http'], .toolcall-web_search .tool-detail-disclosure-host a[href^='http']")]
      .map((a) => ({ url: a.href, title: (a.textContent || a.title || "").trim().replace(/\\s+/g, " ").slice(0, 200) || null }))`,
        message,
      )
    : [];
  // Count results per search step before URL de-duplication at submission.
  const results = raw;
  return finish({
    answerText,
    inline,
    results,
    panelRows: raw.length,
    declared: counts.length > 0 ? counts.reduce((a, b) => a + b, 0) : null,
    webSearch: counts.length > 0 ? "on" : "off",
    ownership: (await currentTurn(page, "kimi", question)).owned,
  });
};

const ernie: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = TURNS.ernie;
  await humanizer.beforeRead(page);
  // The agent process panel (search steps and their narration) is not part of the answer.
  const answerText = await readAnswer(page, "ernie");
  const refs = await inPage<{ url: string | null; title: string | null }[]>(
    page,
    `(message) => [...[...document.querySelectorAll(message)].at(-1).querySelectorAll("[class*='_reference-item_'][data-long-press-ext-info]")].map((e) => {
      try { const x = JSON.parse(e.getAttribute("data-long-press-ext-info")); return { url: x.link || null, title: x.linkTitle || null }; }
      catch { return { url: null, title: null }; } })`,
    message,
  );
  const results = refs.filter(
    (row, i, all) => !row.url || all.findIndex((x) => x.url === row.url) === i,
  );
  const inline = await inlineLinks(
    page,
    message,
    '.ai-markdown .cosd-markdown-content a[href]:not(.ai-agent-process a, .cosd-agent-process a, [class*="_reference-item_"] a)',
  );
  return finish({
    answerText,
    inline,
    results: readPanel ? results : [],
    panelRows: readPanel ? refs.length : 0,
    declared: null,
    webSearch: results.length > 0 ? "on" : "unknown",
    ownership: (await currentTurn(page, "ernie", question)).owned,
  });
};

const zhipu: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message } = TURNS.zhipu_qingyan;
  await humanizer.beforeRead(page);
  const answerText = await readAnswer(page, "zhipu_qingyan");
  const inline = await inlineLinks(
    page,
    message,
    ".part-bubble .markdown-body a[href]:not(.source-list-container a, .markdown-table-copy a)",
  );
  const trigger = page
    .locator(message)
    .last()
    .locator(".source-list-container .source-list-trigger")
    .first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  let panelRows = 0;
  if (readPanel && (await trigger.count()) > 0) {
    declared = firstNumber(await trigger.innerText(), /(\d+)\s*个来源/u);
    // Exclude pre-existing navigation links, but keep panel entries that repeat an inline URL.
    const external = ({ url }: PageLink) => {
      const domain = host(url);
      return domain && !/(^|\.)(chatglm\.cn|zhipuai\.cn|bigmodel\.cn)$/iu.test(domain);
    };
    // A row can reappear after scrolling. Count repeats within one view, not across views.
    const occurrences = new Map<string, number>();
    const panelLinks = await linksOpenedBy(page, trigger, humanizer, ".markdown-body", (rows) => {
      const counts = new Map<string, number>();
      for (const { url } of rows.filter(external)) {
        const count = (counts.get(url) ?? 0) + 1;
        counts.set(url, count);
        occurrences.set(url, Math.max(occurrences.get(url) ?? 0, count));
      }
    });
    results = panelLinks.filter(external).map(({ url, text }) => ({ url, title: text || null }));
    panelRows = [...occurrences.values()].reduce((sum, count) => sum + count, 0);
    await page.keyboard.press("Escape");
  }
  const modes = await modeWords(page, ["快速", "思考"]);
  return finish({
    answerText,
    inline,
    results,
    panelRows,
    declared,
    webSearch: declared || (await trigger.count()) ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: (await currentTurn(page, "zhipu_qingyan", question)).owned,
  });
};

export const WEB_READERS: Record<AppPlatformCode, WebReader> = {
  deepseek,
  doubao,
  tencent_yuanbao: yuanbao,
  qwen,
  kimi,
  ernie,
  zhipu_qingyan: zhipu,
};
