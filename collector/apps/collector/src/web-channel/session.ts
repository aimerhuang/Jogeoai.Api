import type { Page } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";
import { WEB_PLATFORM_URLS } from "./browser.ts";
import { COMPOSER_TEXT, GENERATION_STATE, inPage } from "./page-scripts.ts";

// Sending one question in a fresh conversation (T2). The question is sent at most once: the caller
// records the send before `onBeforeSend` returns, and nothing here retries after Enter.

export const WEB_COMPOSERS: Record<AppPlatformCode, string> = {
  deepseek: "textarea",
  qwen: "[contenteditable='true']",
  kimi: ".chat-input-editor",
  zhipu_qingyan: "textarea.el-textarea__inner",
  doubao: ".ProseMirror",
  tencent_yuanbao: ".ql-editor",
  ernie: "textarea.ci-textarea",
};

// Onboarding tooltips that cover the composer (Zhipu's tour). Only these harmless labels are clicked.
const TOOLTIP_LABELS = ["跳过", "我知道了", "知道了"];

export class WebSendError extends Error {
  constructor(
    readonly code: "composer_missing" | "composer_readback_differs",
    message: string,
  ) {
    super(message);
    this.name = "WebSendError";
  }
}

export interface SendOutcome {
  sentAt: Date;
  completedAt: Date;
  settled: boolean;
  conversationUrl: string;
}

const norm = (value: string) => value.replace(/\s+/gu, " ").trim();

/** Opens a new conversation, types the question and checks it. Throws before sending on any mismatch. */
export async function prepareQuestion(page: Page, platform: AppPlatformCode, question: string) {
  await page.goto(WEB_PLATFORM_URLS[platform], { waitUntil: "domcontentloaded", timeout: 60_000 });
  await page.waitForTimeout(6_000);
  await page.keyboard.press("Escape");
  for (const label of TOOLTIP_LABELS) {
    const button = page
      .getByRole("button", { name: label, exact: true })
      .or(page.getByText(label, { exact: true }))
      .filter({ visible: true })
      .first();
    if ((await button.count()) > 0) {
      await button.click({ timeout: 5_000 }).catch(() => undefined);
      await page.waitForTimeout(800);
    }
  }
  const composer = page.locator(WEB_COMPOSERS[platform]).filter({ visible: true }).last();
  try {
    await composer.click({ timeout: 15_000 });
  } catch {
    throw new WebSendError("composer_missing", "composer not clickable");
  }
  // Some editors restore unsent drafts (Kimi): start from an empty box.
  await page.keyboard.press("Meta+A");
  await page.keyboard.press("Backspace");
  // Kimi's Lexical editor inserts insertText() twice under Firefox: type it key by key there.
  if (platform === "kimi") await page.keyboard.type(question, { delay: 25 });
  else await page.keyboard.insertText(question);
  await page.waitForTimeout(800);
  const typed = await inPage<string | null>(page, COMPOSER_TEXT, WEB_COMPOSERS[platform]);
  if (typed === null || norm(typed) !== norm(question))
    throw new WebSendError("composer_readback_differs", "composer text differs from the question");
}

/**
 * Presses Enter once, then waits until the page stops changing (no stop control, text stable for
 * `quietMs`, at least 300 new characters). `onBeforeSend` runs right before the key press and must
 * durably record that the question may now have been sent.
 */
export async function sendAndSettle(
  page: Page,
  onBeforeSend: (sentAt: Date) => Promise<void>,
  { maxMs = 300_000, quietMs = 12_000 } = {},
): Promise<SendOutcome> {
  const start = await inPage<{ len: number }>(page, GENERATION_STATE);
  const sentAt = new Date();
  await onBeforeSend(sentAt);
  await page.keyboard.press("Enter");
  const t0 = Date.now();
  let last = -1;
  let since = Date.now();
  let settled = false;
  while (Date.now() - t0 < maxMs) {
    await page.waitForTimeout(2_000);
    const state = await inPage<{ len: number; stop: boolean }>(page, GENERATION_STATE);
    if (state.len !== last || state.stop) {
      last = state.len;
      since = Date.now();
      continue;
    }
    if (state.len - start.len > 300 && Date.now() - since >= quietMs) {
      settled = true;
      break;
    }
  }
  return { sentAt, completedAt: new Date(), settled, conversationUrl: page.url() };
}
