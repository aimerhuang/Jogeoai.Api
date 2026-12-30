import { randomUUID } from "node:crypto";
import type { AppPlatformCode } from "@aivc/contracts";
import { APP_SCREENSHOT_LIMITS } from "@aivc/contracts";
import type { JSHandle, Page } from "playwright-core";
import { PNG } from "pngjs";
import { encodeAnswerPng } from "../app-channel/long-screenshot.ts";
import { ANSWER_BODIES, readAnswer } from "./readers.ts";
import { assertAccessible, WebSendError } from "./session.ts";

// Keep the actual rendered nodes and their original widths, fonts and hierarchy. A temporary
// stylesheet isolates just the verified question and body blocks and moves them in integer
// CSS pixels. This also works inside a nested scrolling chat; fullPage alone would clip it.
const ISOLATE = String.raw`({message, body, user, question, ignore, attr}) => {
  const last = s => [...document.querySelectorAll(s)].at(-1);
  const visible = e => e?.getClientRects().length && getComputedStyle(e).visibility === 'visible';
  const norm = s => s.replace(/\s+/g,' ').trim();
  const a = last(message), messages = [...document.querySelectorAll('.ds-message')];
  const u = user ? last(user) : messages.at(-2);
  if (!visible(a) || !visible(u) || (!user && (messages.at(-1) !== a || u.matches(message)))
      || !(u.compareDocumentPosition(a) & Node.DOCUMENT_POSITION_FOLLOWING) || u.contains(a)
      || !norm(question) || norm(u.innerText) !== norm(question)) return 'question_mismatch';
  const exclude = ignore + ', button, [role="toolbar"], [role="dialog"], iframe, input, textarea, [contenteditable="true"],'
    + ' [class*="avatar" i], [class*="account-name" i], [class*="user-name" i], [data-testid*="avatar" i],'
    + ' .thinking-container, .toolcall-container, .ai-agent-process, .cosd-agent-process, .source-list-container,'
    + ' [class*="reference-wrap"], [class*="_reference-item_"], .agent-dialogue-references, .search-view-card';
  const all = [...a.querySelectorAll(body)].filter(e => visible(e) && !e.closest(exclude));
  const bodies = all.filter(e => !all.some(p => p !== e && p.contains(e)) && e.innerText.trim());
  if (!bodies.length || bodies.length > 64) return 'body_missing';
  if (u.closest(exclude) || [...document.querySelectorAll('dialog[open], [aria-modal="true"]')].some(visible)) return 'overlay';
  const nodes = [u, ...bodies];
  const originalUser = u.textContent;
  const widths = nodes.map(e => Math.ceil(e.getBoundingClientRect().width));
  const width = Math.max(...widths);
  if (widths.some(w => w < 1) || width > window.innerWidth || window.innerHeight < 64) return 'viewport';
  let background = 'white';
  for (let e = bodies[0]; e; e = e.parentElement) {
    const color = getComputedStyle(e).backgroundColor;
    if (color.startsWith('rgb(')) { background = color; break; }
  }
  const root = '[' + attr + ']';
  const prompt = '[' + attr + '="0"]';
  const media = 'img,svg,canvas,video,picture,object,embed';
  const gap = 12;
  const outside = ':not(' + root + ', ' + root + ' *)';
  const style = document.createElement('style');
  const observer = new MutationObserver(() => { changed = true; });
  let changed = false;
  const restore = () => {
    observer.disconnect();
    style.remove();
    nodes.forEach(e => e.removeAttribute(attr));
  };
  try {
    nodes.forEach((e,i) => e.setAttribute(attr, String(i)));
    style.textContent =
      'html { background:' + background + ' !important; scrollbar-width:none !important }' +
      outside + ' {visibility:hidden!important; transform:none!important; filter:none!important; contain:none!important; will-change:auto!important; perspective:none!important; clip-path:none!important; transition:none!important}' +
      outside + ':not(:has(' + root + ')) {opacity:0!important}' +
      outside + '::before,' + outside + '::after {content:none!important}' +
      root + ' {position:fixed!important; visibility:visible!important; right:auto!important; bottom:auto!important; margin:0!important; box-sizing:border-box!important; transform:none!important; height:auto!important; max-height:none!important; min-height:0!important; max-width:none!important; min-width:0!important; overflow:visible!important; overflow-wrap:anywhere!important; transition:none!important}' +
      root + ' :is(pre,pre code) {white-space:pre-wrap!important; overflow-wrap:anywhere!important; max-width:100%!important; box-sizing:border-box!important}' +
      prompt + ', ' + prompt + ' * {background-image:none!important}' +
      prompt + ' :is(' + media + ') {display:none!important}' +
      [prompt, prompt+' *'].flatMap(s => [s+'::before',s+'::after']).join(',') + ' {content:none!important}' +
      root + ' :is(' + exclude + ') {display:none!important}' +
      // Wenxin's table controls have a higher-specificity display rule. Keep
      // the table itself, and still reject the image if any control is visible.
      '#im-container .c-bubble.answer ' + root + ' .custom-wrapper .custom-diagram-ops {display:none!important}' +
      root + ' * {transition:none!important; animation-play-state:paused!important; caret-color:transparent!important}' +
      nodes.map((_,i) => '[' + attr + '="' + i + '"] {width:' + widths[i] + 'px!important; left:' + (i ? 0 : width-widths[i]) + 'px!important; top:0!important}').join('');
    document.head.appendChild(style);
    const sheet = style.sheet;
    if (!sheet || !sheet.cssRules.length) { restore(); return 'isolation_failed'; }
    const heights = nodes.map(e => Math.ceil(e.getBoundingClientRect().height));
    const height = heights.reduce((n,h) => n + h, gap);
    const text = nodes.map(e => e.innerText.trim()).join('');
    if (norm(u.innerText) !== norm(question) || !bodies.some(e => e.innerText.trim()) ||
        [...u.querySelectorAll(media)].some(visible) ||
        [u, ...u.querySelectorAll('*')].some(e => visible(e) && getComputedStyle(e).backgroundImage !== 'none') ||
        nodes.some(e => [...e.querySelectorAll(exclude)].some(visible))) {
      restore(); return 'isolation_failed';
    }
    const overflow = e => e.scrollWidth > e.clientWidth + 1 || e.scrollHeight > e.clientHeight + 1;
    if (heights.some(h => !h) || nodes.some(overflow) || [...u.querySelectorAll('*')].some(e =>
        visible(e) && e.clientHeight && e.innerText?.trim() && overflow(e) && getComputedStyle(e).overflow !== 'visible')) {
      restore(); return 'content_overflow';
    }
    // Do not trust a crop if a site's higher-priority style kept an unrelated sibling on top.
    const parents = new Set();
    for (const node of nodes) for (let p=node.parentElement; p; p=p.parentElement) parents.add(p);
    for (const parent of parents) {
      if (getComputedStyle(parent).visibility !== 'hidden' || [...parent.children].some(e =>
          !parents.has(e) && !nodes.includes(e) && e.getClientRects().length && getComputedStyle(e).opacity !== '0')) {
        restore(); return 'isolation_failed';
      }
    }
    nodes.forEach(e => observer.observe(e,{subtree:true,childList:true,characterData:true,attributes:true}));
    const frame = (y, move) => {
      let top = -y;
      if (changed || style.sheet !== sheet || sheet.disabled || last(message) !== a || !u.isConnected ||
          (user ? last(user) !== u : last('.ds-message') !== a || [...document.querySelectorAll('.ds-message')].at(-2) !== u) ||
          u.textContent !== originalUser || norm(u.innerText) !== norm(question)) return false;
      for (let i=0; i<nodes.length; i++) {
        const e = nodes[i];
        if (move) sheet.cssRules[sheet.cssRules.length - nodes.length + i].style.setProperty('top', top+'px', 'important');
        const rect = e.getBoundingClientRect();
        if ((i && !a.contains(e)) || !visible(e) || rect.left !== (i ? 0 : width-widths[i]) || rect.top !== top ||
            Math.ceil(rect.width) !== widths[i] || Math.ceil(rect.height) !== heights[i]) return false;
        top += heights[i] + (i ? 0 : gap);
      }
      return nodes.map(e => e.innerText.trim()).join('') === text;
    };
    return {size:{width,height,step:window.innerHeight,questionHeight:heights[0],questionWidth:widths[0],gap},frame,restore};
  } catch (error) { restore(); throw error; }
}`;

type Surface = {
  size: {
    width: number;
    height: number;
    step: number;
    questionHeight: number;
    questionWidth: number;
    gap: number;
  };
  frame: (y: number, move: boolean) => boolean;
  restore: () => void;
};

// A painted question must not hide a blank answer, or vice versa. Ignore the gap
// and the empty pixels to the left of a narrower question bubble.
function painted(parts: Buffer[], size: Surface["size"], start: number, end: number, left = 0) {
  const { width, step } = size;
  let first: number | undefined;
  for (let y = start; y < end; y++) {
    const data = parts[Math.floor(y / step)]!;
    const row = (y % step) * width * 4;
    first ??= data.readUInt32LE(row + left * 4);
    for (let i = row + left * 4; i < row + width * 4; i += 4) {
      if (data.readUInt32LE(i) !== first) return true;
    }
  }
  return false;
}

async function pixels(
  page: Page,
  platform: AppPlatformCode,
  question: string,
  budget: { deadline: number; frames: number; pixels: number },
) {
  const args = { ...ANSWER_BODIES[platform], question, attr: `data-body-${randomUUID()}` };
  const surface: JSHandle<Surface | string> = await page.evaluateHandle(
    `(${ISOLATE})(${JSON.stringify(args)})`,
  );
  try {
    const size = await surface.evaluate((s) => (typeof s === "string" ? s : s.size));
    if (typeof size === "string") return size;
    const { width, height, step, questionHeight, questionWidth, gap } = size;
    if (
      width > APP_SCREENSHOT_LIMITS.width ||
      width * height > budget.pixels ||
      height > step * budget.frames
    )
      return "capture_budget";
    const parts: Buffer[] = [];
    for (let y = 0; y < height; y += step) {
      if (Date.now() >= budget.deadline) return "capture_budget";
      if (!(await surface.evaluate((s, y) => typeof s !== "string" && s.frame(y, true), y)))
        return "unstable_frame";
      const clip = { x: 0, y: 0, width, height: Math.min(step, height - y) };
      budget.frames--;
      budget.pixels -= width * clip.height;
      let png: Buffer;
      try {
        png = await page.screenshot({ type: "png", clip, scale: "css", timeout: 5000 });
      } catch (error) {
        if (error instanceof Error && error.name === "TimeoutError") return "capture_timeout";
        throw error;
      }
      if (!(await surface.evaluate((s, y) => typeof s !== "string" && s.frame(y, false), y)))
        return "unstable_frame";
      const frame = PNG.sync.read(png);
      if (frame.width !== clip.width || frame.height !== clip.height) return "dimensions";
      parts.push(frame.data);
    }
    if (!painted(parts, size, 0, questionHeight, width - questionWidth)) return "blank_question";
    if (!painted(parts, size, questionHeight + gap, height)) return "blank_answer";
    return { parts, width };
  } finally {
    try {
      await surface.evaluate((s) => {
        if (typeof s !== "string") s.restore();
      });
    } finally {
      await surface.dispose();
    }
  }
}

/** In-memory only. Never fall back to a page screenshot or re-render the collected text. */
export async function captureAnswer(
  page: Page,
  platform: AppPlatformCode,
  question: string,
  answer: string,
  onSkip?: (reason: string) => void,
) {
  const skip = (reason: string) => {
    onSkip?.(reason);
    return null;
  };
  const budget = { deadline: Date.now() + 45_000, frames: 64, pixels: 24_000_000 };
  try {
    for (let attempt = 0; ; attempt++) {
      await assertAccessible(page, platform);
      if (!answer || (await readAnswer(page, platform, 2000)) !== answer)
        return skip("answer_changed");
      const image = await pixels(page, platform, question, budget);
      await assertAccessible(page, platform);
      if ((await readAnswer(page, platform, 2000)) !== answer) return skip("answer_changed");
      if (typeof image !== "string") return await encodeAnswerPng(image.parts, image.width);
      // Discard all prior frames and revalidate both roles on a fresh surface. No
      // scrolling, clicking, reading source panels or resending the question.
      if (
        attempt ||
        ![
          "unstable_frame",
          "blank_question",
          "blank_answer",
          "content_overflow",
          "capture_timeout",
        ].includes(image)
      )
        return skip(image);
      if (Date.now() + 350 >= budget.deadline) return skip("capture_budget");
      await page.waitForTimeout(350);
    }
  } catch (error) {
    if (error instanceof WebSendError) throw error;
    return skip(
      error instanceof Error && error.name === "TimeoutError"
        ? "capture_timeout"
        : "capture_failed",
    );
  }
}
