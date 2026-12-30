import { currentTurn, ERNIE_IGNORE, ERNIE_PROCESS, ERNIE_QUESTION_TEXT, TURNS } from "./turn.ts";
import type { Locator, Page, Route } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";
import { readAnswerMarkdown } from "../adapters/answer-markdown.ts";
import { createWebHumanizer, type WebHumanizer } from "./humanize.ts";
import { assertAccessible } from "./session.ts";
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
  list: "inline" | "search_results" | "references";
}

/** Platforms with identifiable answer references outside the final text. */
export const includeWebPanel = (platform: AppPlatformCode) =>
  platform === "doubao" || platform === "ernie";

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
  ernie: {
    ...TURNS.ernie,
    // The outer bubble mutates during capture. Prefer its text block, which follows
    // the bubble in DOM order. Keep the bubble as a fallback for other layouts.
    user: `${TURNS.ernie.user}, #im-container .c-bubble.ask ${ERNIE_QUESTION_TEXT}`,
    ignore: ERNIE_IGNORE,
  },
  zhipu_qingyan: { ...TURNS.zhipu_qingyan, ignore: ".markdown-table-copy, [class*='copy']" },
} satisfies Record<
  AppPlatformCode,
  { user?: string; message: string; body: string; ignore: string }
>;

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
  resultKind?: "search_results" | "references";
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
        list: parts.resultKind ?? ("search_results" as const),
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

// Wenxin's tool steps and the final answer can both contain Markdown. Read only
// reference cards and links inside an identifiable source list, not narration.
const ERNIE_SEARCH_CONTROL =
  'button, [role="button"], [aria-expanded], [aria-controls], summary, [class*="header"], [class*="trigger"], [class*="title"], div:has(> svg), span:has(> svg)';
const ERNIE_SOURCES = String.raw`({message, process, searchControl}) => {
  const answer = [...document.querySelectorAll(message)].at(-1);
  if (!answer) return [];
  const visible = e => e.getClientRects().length && getComputedStyle(e).visibility === 'visible' &&
    !e.closest('[aria-hidden="true"], [class*="_follow-up_"]');
  const item = '[class*="_reference-item_"]';
  const list = '[class*="_c-reference-search_"]';
  const metadata = '[data-long-press-ext-info]';
  const panels = new Set();
  for (const e of answer.querySelectorAll(searchControl + ', div, span')) {
    if (!e.closest(process) || !visible(e) ||
        e.closest('a, :is(' + process + ') :is(.cosd-markdown-content, .marklang)')) continue;
    const label = e.textContent.trim();
    const search = label.startsWith('搜索网页') && e.matches(searchControl);
    if (!search && label !== '调用工具') continue;
    const control = search ? e : e.closest('button, [role="button"], [aria-controls]') || e;
    if (control.getAttribute('aria-expanded') === 'false') continue;
    const id = control.getAttribute('aria-controls');
    const panel = id ? document.getElementById(id) : control.nextElementSibling;
    // A tool can contain multiple collapsed search rows. Their captions are
    // queries, not references; do not take all the links in the outer group.
    if (!search && panel && [...panel.querySelectorAll(searchControl)].some(c =>
        c.textContent.trim().startsWith('搜索网页'))) continue;
    if (panel && answer.contains(panel) && panel.closest(process) &&
        (id || panel.matches('.ai-search-card') || (search && panel.matches(list)))) panels.add(panel);
  }
  const rows = [];
  for (const e of answer.querySelectorAll(item + ', ' + metadata + ', a[href]')) {
    if (!visible(e) || e.parentElement.closest(item)) continue;
    if (!e.matches(item) && !e.closest(list) && ![...panels].some(panel => panel.contains(e))) continue;
    const card = e.matches(metadata) ? e : [...e.querySelectorAll(metadata)].find(visible);
    let data;
    if (card) try { data = JSON.parse(card.getAttribute('data-long-press-ext-info')); } catch {}
    const a = e.matches('a[href]') ? e : [...e.querySelectorAll('a[href]')].find(visible);
    const url = [data?.link, a?.getAttribute('href')].find(s =>
      typeof s === 'string' && /^https?:\/\//i.test(s.trim()));
    if (!url) continue;
    const title = typeof data?.linkTitle === 'string' ? data.linkTitle.trim() : '';
    rows.push({url: url.trim(), title: title || a?.title || a?.innerText.trim() || null});
  }
  return rows;
}`;

// The current desktop layout uses clickable list items with no href. Only
// accept the URL of a popup opened by this page and fulfilled locally below.
async function erniePopupUrl(page: Page, row: Locator, humanizer: WebHumanizer) {
  const intercepted = new Set<string>();
  const intercept = async (route: Route) => {
    const request = route.request();
    if (!request.isNavigationRequest()) return route.fallback();
    // Camoufox may not have a frame yet on the popup's first request.
    let owner: Page | undefined;
    try {
      owner = request.frame().page();
    } catch {
      // Attribute the navigation by matching the popup below, not by request order.
    }
    if (owner === page || request.method() !== "GET") return route.abort();
    intercepted.add(request.url());
    return route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Local</title>" });
  };
  const context = page.context();
  await context.route("**/*", intercept);
  const opened = page.waitForEvent("popup", { timeout: 5000 }).catch(() => null);
  try {
    await humanizer.click(page, row, { timeout: 3500 });
    const popup = await opened;
    if (!popup || (await popup.opener()) !== page) return null;
    await popup.waitForURL(/^https?:\/\//iu, { timeout: 1200, waitUntil: "domcontentloaded" });
    const target = new URL(popup.url());
    target.hash = "";
    if (!intercepted.has(target.href) || target.origin === new URL(page.url()).origin) return null;
    return target.href;
  } catch (error) {
    // A single stale or slow row must not discard the rest of the answer.
    // Do not click it a second time: the first click may already have landed.
    if (error instanceof Error && error.name === "TimeoutError") return null;
    throw error;
  } finally {
    await (await opened)?.close().catch(() => undefined);
    await context.unroute("**/*", intercept);
  }
}

async function erniePlanReferences(
  page: Page,
  question: string,
  humanizer: WebHumanizer,
  header: Locator,
) {
  const plan = header.locator("..");
  const deadline = Date.now() + 60_000;
  const owned = async () => {
    await assertAccessible(page, "ernie");
    return (await currentTurn(page, "ernie", question)).owned;
  };
  let clicks = 0;
  const expand = async (control: Locator) => {
    await humanizer.click(page, control, { timeout: 4000 });
    clicks++;
  };
  if (!(await owned())) return null;
  if ((await header.getAttribute("class"))?.includes("_fold_")) await expand(header);
  const steps = plan.locator('[class*="_step-content_"] [class*="_step-tool_"]:visible');
  const tools = steps.filter({ hasText: /^\s*调用工具\s*$/u });
  const expanded = (row: Locator) =>
    row.locator('[class*="_group-arrow_"][class*="_expanded_"]').count();
  await steps
    .first()
    .waitFor({ timeout: 1500 })
    .catch(() => undefined);
  for (const tool of await tools.all()) {
    if (!(await owned())) return null;
    if (!(await expanded(tool))) await expand(tool);
  }
  const searches = steps
    .filter({
      has: page.locator('[class*="_tool-title_"]').filter({ hasText: /^\s*搜索网页\s*$/u }),
    })
    .filter({ has: page.locator('[class*="_group-arrow_"]') });
  await searches
    .first()
    .waitFor({ timeout: 1500 })
    .catch(() => undefined);
  const unique = new Map<string, { url: string; title: string }>();
  let panelRows = 0;
  for (const search of await searches.all()) {
    if (Date.now() >= deadline) break;
    if (!(await owned())) return null;
    if (!(await expanded(search))) await expand(search);
    const items = search
      .locator('xpath=following-sibling::*[1][contains(@class,"_tool-detail_")]')
      .locator('ol[class*="_ref-list_"] > li[class*="_ref-item_"]:visible');
    await items
      .first()
      .waitFor({ timeout: 1200 })
      .catch(() => undefined);
    for (const item of await items.all()) {
      if (Date.now() >= deadline) break;
      if (!(await currentTurn(page, "ernie", question)).owned) return null;
      const title = norm(await item.getAttribute("title")) || norm(await item.innerText());
      const anchor = item.locator("a[href]").first();
      const href = (await anchor.count()) ? await anchor.getAttribute("href") : null;
      let url = href && /^https?:\/\//iu.test(href) ? href : null;
      if (!href && title && !(await item.locator('a, button, input, [role="button"]').count())) {
        url = await erniePopupUrl(page, item, humanizer);
        clicks++;
      }
      if (url) {
        panelRows++;
        if (!unique.has(url)) unique.set(url, { url, title });
      }
    }
  }
  if (!(await owned())) return null;
  return { results: [...unique.values()], panelRows, clicks };
}

async function ernieReferences(page: Page, question: string, humanizer: WebHumanizer) {
  const { message } = TURNS.ernie;
  const root = page.locator(message).last();
  const header = root
    .locator(
      '[class*="_container_"] > [class*="_title_"]:visible:has(> [class*="_fold-btn_"]):not(.md-content *, [class*="_follow-up_"] *)',
    )
    .filter({ hasText: /^\s*任务规划执行完成\s*$/u });
  if ((await header.count()) === 1) return erniePlanReferences(page, question, humanizer, header);
  // Never click arbitrary text in the generated Markdown, a source or a follow-up.
  const excluded = `a, button[type="submit"], :is(${ERNIE_PROCESS}) :is(.cosd-markdown-content, .marklang), [class*="_follow-up_"], [class*="_reference-item_"], [class*="_c-reference-search_"], [aria-hidden="true"]`;
  const allowed = `:visible:not(:is(${excluded}), :is(${excluded}) *)`;
  const disclosure = (label: string) =>
    root.locator(`:is(${ERNIE_PROCESS}) :text-is("${label}")${allowed}`);
  const plan = disclosure("任务规划执行完成");
  const tools = disclosure("调用工具");
  const searches = root
    .locator(`:is(${ERNIE_PROCESS}) :is(${ERNIE_SEARCH_CONTROL})${allowed}`)
    .filter({ hasText: /^\s*搜索网页/u });
  let clicks = 0;
  let openedPlan = false;
  let nextTool = 0;
  let nextSearch = 0;
  const unique = new Map<string, { url: string; title: string | null }>();
  let panelRows = 0;
  let lastChange = 0;
  // A disclosure can mount its children asynchronously. Share one bounded wait
  // across all levels; never re-click an opener while its results load.
  const maxPolls = 48;
  for (let poll = 0; poll <= maxPolls; poll++) {
    if (poll) await page.waitForTimeout(200);
    if (!(await currentTurn(page, "ernie", question)).owned) return null;
    const rows = await inPage<{ url: string; title: string | null }[]>(page, ERNIE_SOURCES, {
      message,
      process: ERNIE_PROCESS,
      searchControl: ERNIE_SEARCH_CONTROL,
    });
    // Expanding the next tool may collapse the previous one. Keep its links,
    // without counting the same list again on every poll.
    for (const row of rows) {
      if (!unique.has(row.url)) lastChange = poll;
      if (!unique.get(row.url)?.title) unique.set(row.url, row);
    }
    panelRows = Math.max(panelRows, rows.length, unique.size);
    if (poll === maxPolls) break;
    const count = await tools.count();
    const searchCount = await searches.count();
    let opener: Locator | undefined;
    const search = nextSearch < searchCount;
    if (search) {
      // Capture the previous group before the accordion replaces it.
      if (nextSearch && poll - lastChange < 2) continue;
      opener = searches.nth(nextSearch++);
      if (count === 1) nextTool = 1;
    } else if (nextTool < count) {
      if (nextTool && poll - lastChange < 2) continue;
      opener = tools.nth(nextTool++);
    } else if (!searchCount && !count && !openedPlan && (await plan.count()) === 1) {
      opener = plan;
      openedPlan = true;
    }
    if (opener) {
      const button = opener.locator(
        'xpath=ancestor-or-self::*[@aria-expanded or self::button or @role="button"][1]',
      );
      const expanded = (await button.count())
        ? await button.getAttribute("aria-expanded", { timeout: 500 })
        : null;
      if (expanded === "false" || (expanded === null && (search || !rows.length))) {
        await humanizer.click(page, opener, { timeout: 2_000 });
        clicks++;
        lastChange = poll;
      }
      continue;
    }
    if (!openedPlan && !nextTool && !nextSearch) break;
    if (poll - lastChange >= (unique.size ? 3 : 15)) break;
  }
  return { results: [...unique.values()], panelRows, clicks };
}

const ernie: WebReader = async (
  page,
  question,
  humanizer = createWebHumanizer(),
  readPanel = true,
) => {
  const { message, body } = TURNS.ernie;
  await humanizer.beforeRead(page);
  // The agent process panel (search steps and their narration) is not part of the answer.
  const answerText = await readAnswer(page, "ernie");
  const refs = readPanel ? await ernieReferences(page, question, humanizer) : null;
  if (readPanel && (!refs || (await readAnswer(page, "ernie")) !== answerText)) {
    return finish({ answerText: "", inline: [], results: [], declared: null, ownership: false });
  }
  const inline = await inlineLinks(page, message, `${body} a[href]:not(:is(${ERNIE_IGNORE}) *)`);
  const read = finish({
    answerText,
    inline,
    results: refs?.results ?? [],
    resultKind: "references",
    panelRows: refs?.panelRows ?? 0,
    declared: null,
    webSearch: refs?.results.length ? "on" : "unknown",
    ownership: (await currentTurn(page, "ernie", question)).owned,
  });
  return { ...read, sourceClicks: refs?.clicks ?? 0 };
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
