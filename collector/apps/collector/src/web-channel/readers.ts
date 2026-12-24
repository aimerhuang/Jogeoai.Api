import type { Locator, Page } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";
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

/**
 * What a platform's source panel lists. `references`: the sources of the answer, with the page's own
 * count as their number. `search_results`: the pages a search returned (DeepSeek "搜索结果", Kimi's
 * web_search steps); neither they nor their count are citations of the answer.
 */
export type WebPanelKind = "references" | "search_results";
export const WEB_PANEL_KIND: Record<AppPlatformCode, WebPanelKind> = {
  deepseek: "search_results",
  kimi: "search_results",
  doubao: "references",
  tencent_yuanbao: "references",
  qwen: "references",
  ernie: "references",
  zhipu_qingyan: "references",
};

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
  webSearch: VisibleState;
  deepThinking: VisibleState;
  queryAvailability: QueryAvailability;
  searchQueries: string[] | null;
  /** The user message right before the answer equals the question sent (normalized whitespace). */
  ownership: boolean;
}

export type WebReader = (page: Page, question: string) => Promise<WebReadResult>;

const norm = (value: string | null | undefined) => (value ?? "").replace(/\s+/gu, " ").trim();

function host(url: string | null): string | null {
  if (!url) return null;
  try {
    return new URL(url).hostname;
  } catch {
    return null;
  }
}

async function readAnswer(page: Page, message: string, body: string, ignore = ""): Promise<string> {
  await page.locator(message).last().waitFor({ timeout: 30_000 });
  return (await inPage<string | null>(page, READ_ANSWER, { message, body, ignore })) ?? "";
}

const inlineLinks = (page: Page, message: string, selector: string) =>
  inPage<PageLink[]>(page, INLINE_LINKS, { message, selector });

const modeWords = (page: Page, words: string[]) => inPage<string[]>(page, MODE_WORDS, words);

async function lastUserMatches(page: Page, selector: string, question: string): Promise<boolean> {
  const text = await page
    .locator(selector)
    .last()
    .innerText({ timeout: 5_000 })
    .catch(() => null);
  return norm(text) === norm(question);
}

/** Clicks `opener`, scrolls side panels, and returns the visible links that were not there before. */
async function linksOpenedBy(page: Page, opener: Locator): Promise<PageLink[]> {
  const before = new Set((await inPage<PageLink[]>(page, VISIBLE_LINKS)).map((link) => link.url));
  await opener.click();
  await page.waitForTimeout(2_500);
  for (let i = 0; i < 8; i++) {
    await inPage(page, SCROLL_SIDE_PANELS);
    await page.waitForTimeout(400);
  }
  const seen = new Set<string>();
  return (await inPage<PageLink[]>(page, VISIBLE_LINKS)).filter((link) => {
    if (before.has(link.url) || seen.has(link.url)) return false;
    seen.add(link.url);
    return true;
  });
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

const deepseek: WebReader = async (page, question) => {
  const message = ".ds-message:has(.ds-assistant-message-main-content)";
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
      const inline = [...main.querySelectorAll("[data-citation-group] a[href]")].map((a) => ({ url: a.href, text: "" }));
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
  if (read.declared) {
    const opener = page
      .locator(message)
      .last()
      .getByText(/^搜索到\s*\d+\s*个网页$/u)
      .first();
    await opener.click();
    await page
      .getByRole("heading", { name: "搜索结果" })
      .first()
      .waitFor({ timeout: 10_000 })
      .catch(() => undefined);
    await page.waitForTimeout(1_500);
    results = await inPage(
      page,
      `() => [...document.querySelectorAll("a[href]:has(.search-view-card__title)")].map((a) => ({
        url: a.href, title: a.querySelector(".search-view-card__title")?.innerText.trim() || null }))`,
    );
    if (results.length === 0)
      results = (await linksOpenedBy(page, opener)).map((l) => ({ url: l.url, title: l.text }));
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

const doubao: WebReader = async (page, question) => {
  const message = '[data-testid="receive_message"]';
  const block = '[data-plugin-identifier*="search_query_result_block"]';
  const answerText = await readAnswer(
    page,
    message,
    '[data-testid="message_text_content"]',
    `[data-testid="carousel-item"], [data-testid="mdbox_image"], [data-testid="video-box-bg-image"], ${block}`,
  );
  const inline = await inlineLinks(page, message, '[data-testid="message_text_content"] a[href]');
  const blocks = page.locator(message).last().locator(block);
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  let queries: string[] | null = null;
  let queryAvailability: QueryAvailability = "not_exposed";
  let panelRows = 0;
  if ((await blocks.count()) > 0) {
    const caption = await blocks.first().innerText();
    declared = firstNumber(caption, /参考\s*(\d+)\s*篇资料/u);
    const toggle = blocks.locator("[data-copy-ignore]", { hasText: "篇资料" }).first();
    if ((await toggle.count()) > 0) {
      await toggle.click();
      await page.waitForTimeout(2_000);
    }
    const read = await inPage<{ rows: { url: string; title: string | null }[]; quoted: string[] }>(
      page,
      `({ message, block }) => {
        const b = [...document.querySelectorAll(message)].at(-1).querySelector(block);
        const rows = [...b.querySelectorAll('a[data-thinking-box-tool-call="true"], a[href^="http"]')]
          .map((a) => ({ url: a.href, title: a.innerText.trim().replace(/^\\d+\\.\\s*/, "").split("\\n")[0] || null }));
        const quoted = [...b.querySelectorAll("div")].map((d) => d.innerText.trim()).filter((t) => /^“[^”]+”/.test(t));
        return { rows, quoted };
      }`,
      { message, block },
    );
    panelRows = read.rows.length;
    results = read.rows.filter((row, i, all) => all.findIndex((x) => x.url === row.url) === i);
    const parsed = [
      ...new Set(read.quoted.flatMap((t) => [...t.matchAll(/“([^”]+)”/gu)].map((m) => m[1] ?? ""))),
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
  return finish({
    answerText,
    inline,
    results,
    panelRows,
    declared,
    queries,
    queryAvailability,
    webSearch: declared ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: await lastUserMatches(page, '[data-testid="send_message"]', question),
  });
};

const yuanbao: WebReader = async (page, question) => {
  const message = ".agent-chat__list__item--ai";
  const answerText = await readAnswer(
    page,
    message,
    ".hyc-common-markdown",
    ".ybc-li-component__dot-wp, .hyc-common-markdown__ref-list, .hyc-common-markdown__goods-card-v2, [class*='ybc-chat-videoBoxV2-bigCard'], .hyc-replace-location-mapGL",
  );
  const inline = await inlineLinks(
    page,
    message,
    ".hyc-common-markdown a[href]:not(.hyc-replace-location-mapGL a)",
  );
  const toggle = page
    .locator(message)
    .last()
    .locator('[aria-label^="引用"][aria-label$="篇资料作为参考"]')
    .first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  if ((await toggle.count()) > 0) {
    declared = firstNumber((await toggle.getAttribute("aria-label")) ?? "", /引用(\d+)篇/u);
    await toggle.click();
    await page
      .locator(".t-drawer--open .agent-dialogue-references")
      .waitFor({ timeout: 10_000 })
      .catch(() => undefined);
    await page.waitForTimeout(1_500);
    results = await inPage(
      page,
      `() => [...document.querySelectorAll(".t-drawer--open .agent-dialogue-references__item .hyc-common-markdown__ref_card")]
        .map((c) => ({ url: c.getAttribute("data-url") || null, title: c.querySelector(".hyc-common-markdown__ref_card-title")?.innerText.trim() || null }))`,
    );
    await page
      .locator(".agent-dialogue-references__close button")
      .first()
      .click({ timeout: 5_000 })
      .catch(() => page.keyboard.press("Escape"));
  }
  const modes = await modeWords(page, ["快速回答", "深度思考"]);
  return finish({
    answerText,
    inline,
    results,
    declared,
    webSearch: declared ? "on" : "unknown",
    deepThinking: modes.includes("快速回答") ? "off" : "unknown",
    ownership: await lastUserMatches(page, ".agent-chat__list__item--human", question),
  });
};

const qwen: WebReader = async (page, question) => {
  const message = '[class*="message-select-wrapper-answer"]';
  // Follow-up suggestion chips are buttons inside the answer.
  const answerText = await readAnswer(page, message, ".qk-markdown", "button");
  const inline = await inlineLinks(page, message, ".qk-markdown a[href]");
  const toggle = page.locator(message).last().locator('[class*="reference-wrap"]').first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  if ((await toggle.count()) > 0) {
    declared = firstNumber(await toggle.innerText(), /(\d+)\s*篇来源/u);
    await toggle.click();
    await page.waitForTimeout(2_500);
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
    webSearch: declared ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: await lastUserMatches(
      page,
      '[class*="message-select-wrapper-question"], [class*="message-select-wrapper-user"]',
      question,
    ),
  });
};

const kimi: WebReader = async (page, question) => {
  const message = ".chat-content-item-assistant";
  // Answer markdown can share a rollup part with the thinking block: hide tool calls instead.
  const answerText = await readAnswer(
    page,
    message,
    ".segment-assistant .markdown",
    ".toolcall-container, .thinking-container",
  );
  const inline = await inlineLinks(
    page,
    message,
    ".segment-assistant .markdown a[href]:not(.toolcall-container a)",
  );
  // Sources sit in web_search tool calls collapsed to zero height; Playwright refuses to click
  // them, a DOM click expands each step and renders its result list.
  const counts = await inPage<number[]>(
    page,
    `(message) => [...[...document.querySelectorAll(message)].at(-1).querySelectorAll(".toolcall-web_search .toolcall-trigger")]
      .map((t) => Number((t.textContent.match(/(\\d+)\\s*个网页/) || [])[1] || 0))`,
    message,
  );
  await inPage(page, DOM_CLICK_ALL, {
    message,
    selector: ".toolcall-web_search .toolcall-trigger[aria-expanded='false']",
  });
  await page.waitForTimeout(3_000);
  const raw = await inPage<{ url: string; title: string | null }[]>(
    page,
    `(message) => [...[...document.querySelectorAll(message)].at(-1).querySelectorAll(".toolcall-web_search a.search-tool-detail-item[href^='http'], .toolcall-web_search .tool-detail-disclosure-host a[href^='http']")]
      .map((a) => ({ url: a.href, title: (a.textContent || a.title || "").trim().replace(/\\s+/g, " ").slice(0, 200) || null }))`,
    message,
  );
  const results = raw.filter((row, i, all) => all.findIndex((x) => x.url === row.url) === i);
  return finish({
    answerText,
    inline,
    results,
    panelRows: raw.length,
    declared: counts.length > 0 ? counts.reduce((a, b) => a + b, 0) : null,
    webSearch: counts.length > 0 ? "on" : "off",
    ownership: await lastUserMatches(
      page,
      ".chat-content-item-user .segment-content-box",
      question,
    ),
  });
};

const ernie: WebReader = async (page, question) => {
  const message = ".conversation-flow-answer-container";
  // The agent process panel (search steps and their narration) is not part of the answer.
  const answerText = await readAnswer(
    page,
    message,
    ".ai-markdown .cosd-markdown-content",
    ".ai-agent-process, .cosd-agent-process",
  );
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
  const inline = await inlineLinks(page, message, ".cosd-markdown-content a[href]");
  return finish({
    answerText,
    inline,
    results,
    panelRows: refs.length,
    declared: null,
    webSearch: results.length > 0 ? "on" : "unknown",
    ownership: await lastUserMatches(
      page,
      ".conversation-flow-question-container, [class*='question-content']",
      question,
    ),
  });
};

const zhipu: WebReader = async (page, question) => {
  const message = ".assistant-message-item";
  const answerText = await readAnswer(
    page,
    message,
    ".part-bubble .markdown-body",
    ".markdown-table-copy, [class*='copy']",
  );
  const inline = await inlineLinks(page, message, ".part-bubble .markdown-body a[href]");
  const trigger = page
    .locator(message)
    .last()
    .locator(".source-list-container .source-list-trigger")
    .first();
  let declared: number | null = null;
  let results: { url: string | null; title: string | null }[] = [];
  let panelRows = 0;
  if ((await trigger.count()) > 0) {
    declared = firstNumber(await trigger.innerText(), /(\d+)\s*个来源/u);
    // The panel also lists pages already cited inline: read every visible link outside the
    // answer body and outside Zhipu's own pages, not a before/after difference.
    await linksOpenedBy(page, trigger);
    const links = await inPage<{ url: string; title: string | null }[]>(
      page,
      `() => [...document.querySelectorAll("a[href^='http']")]
          .filter((a) => a.getClientRects().length > 0 && !a.closest(".markdown-body") && !/(^|\\.)(chatglm\\.cn|zhipuai\\.cn|bigmodel\\.cn)$/.test(new URL(a.href).hostname))
          .map((a) => ({ url: a.href, title: (a.innerText || a.title || "").trim().split("\\n")[0] || null }))`,
    );
    panelRows = links.length;
    results = links.filter((row, i, all) => all.findIndex((x) => x.url === row.url) === i);
    await page.keyboard.press("Escape");
  }
  const modes = await modeWords(page, ["快速", "思考"]);
  return finish({
    answerText,
    inline,
    results,
    panelRows,
    declared,
    webSearch: declared ? "on" : "unknown",
    deepThinking: modes.includes("快速") ? "off" : "unknown",
    ownership: await lastUserMatches(page, ".user-message-item__text-content", question),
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
