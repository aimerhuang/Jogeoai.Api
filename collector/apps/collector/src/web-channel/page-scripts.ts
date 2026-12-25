import type { Page } from "playwright-core";

// Browser-side scripts of the web node. Camoufox runs Playwright's evaluate in an isolated world:
// these scripts read the DOM only and never page variables. They are plain JavaScript sources run
// with page.evaluate(string), so the collector's TypeScript build needs no DOM types.

/** Runs `source` — a function expression `(arg) => …` — in the page with a JSON argument. */
export function inPage<T>(page: Page, source: string, arg: unknown = null): Promise<T> {
  return page.evaluate(`(${source})(${JSON.stringify(arg)})`) as Promise<T>;
}

/** The last element matching `sel`, as an in-page expression. */
const last = (sel: string) => `[...document.querySelectorAll(${sel})].at(-1)`;

export interface PageLink {
  url: string;
  text: string;
}

/** Visible http(s) links with their visible text. */
export const VISIBLE_LINKS = `(exclude) => [...document.querySelectorAll("a[href^='http']")]
  .filter((a) => a.getClientRects().length > 0 && (!exclude || !a.closest(exclude)))
  .map((a) => ({ url: a.href, text: (a.innerText || a.getAttribute("aria-label") || a.title || "").trim().replace(/\\s+/g, " ").slice(0, 300) }))`;

/** Scrolls every right-hand scroll container one screen (loads lazily rendered source cards). */
export const SCROLL_SIDE_PANELS = `() => { let moved = false; document.querySelectorAll("*").forEach((e) => {
  const s = getComputedStyle(e);
  if ((s.overflowY === "auto" || s.overflowY === "scroll") && e.scrollHeight > e.clientHeight + 20
      && e.getBoundingClientRect().left > window.innerWidth * 0.55) {
    const before = e.scrollTop;
    e.scrollTop += e.clientHeight;
    if (e.scrollTop !== before) moved = true;
  }
}); return moved; }`;

/**
 * Text of the last assistant message: the visible top-level `body` blocks joined by blank lines,
 * with the `ignore` parts hidden while reading (hidden blocks still return innerText, and innerText
 * of a detached clone loses its line breaks, so the live node is read).
 */
export const READ_ANSWER = `({ message, body, ignore, stripLinks }) => {
  const m = ${last("message")};
  if (!m) return null;
  const hidden = [...new Set([
    ...(ignore ? [...m.querySelectorAll(ignore)] : []),
    ...(stripLinks ? [...m.querySelectorAll(stripLinks)] : []),
  ])];
  const styles = hidden.map(e => e.getAttribute('style'));
  try {
    hidden.forEach(e => e.setAttribute('style', 'display:none!important'));
    const parts = [...m.querySelectorAll(body)].filter((e) => e.getClientRects().length > 0);
    const top = parts.filter((e) => !parts.some((o) => o !== e && o.contains(e)));
    return top.map((e) => e.innerText.trim()).filter(Boolean).join("\\n\\n");
  } finally {
    hidden.forEach((e,i) => styles[i] === null ? e.removeAttribute('style') : e.setAttribute('style',styles[i]));
  }
}`;

/** http(s) links inside the last assistant message. */
export const INLINE_LINKS = `({ message, selector }) => {
  const m = ${last("message")};
  if (!m) return [];
  return [...m.querySelectorAll(selector)]
    .filter(a => /^(https?:)?[/][/]/i.test((a.getAttribute('href') || '').trim()))
    .map((a) => ({ url: a.href, text: (a.innerText || "").trim().slice(0, 200) }))
    .filter((l) => /^https?:/.test(l.url));
}`;

/** Which of `words` appear on visible controls (mode toggles and selectors). */
export const MODE_WORDS = `(words) => {
  const vis = [...document.querySelectorAll("button,[role='button'],[aria-label]")].filter((e) => e.getClientRects().length > 0);
  return words.filter((w) => vis.some((e) => (e.innerText || e.getAttribute("aria-label") || "").includes(w)));
}`;

/** Text length of the page and whether a stop-generation control is visible (completion polling). */
export const GENERATION_STATE = `() => {
  const stop = [...document.querySelectorAll("button,[role='button'],div,span")].some((e) => {
    const t = (e.getAttribute("aria-label") || e.innerText || "").trim();
    return e.getClientRects().length > 0 && /^(停止|停止生成|停止回答|Stop)/.test(t) && t.length < 12;
  });
  return { len: document.body.innerText.length, stop };
}`;

/** The composer's current text (textarea value or editor text). */
export const COMPOSER_TEXT = `(selector) => {
  const all = [...document.querySelectorAll(selector)].filter((e) => e.getClientRects().length > 0);
  const e = all.at(-1);
  if (!e) return null;
  return ("value" in e ? e.value : e.innerText) || "";
}`;

/** Clicks every element of `selector` inside the last `message` (DOM click: works on zero-height containers). */
export const DOM_CLICK_ALL = `({ message, selector }) => {
  const m = ${last("message")};
  if (!m) return 0;
  const all = [...m.querySelectorAll(selector)];
  all.forEach((e) => e.click());
  return all.length;
}`;
