import type { Page } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";
import { WEB_PLATFORM_URLS } from "./browser.ts";
import { createWebHumanizer, type WebHumanizer } from "./humanize.ts";
import { COMPOSER_TEXT, GENERATION_STATE, inPage } from "./page-scripts.ts";
import { inspectTurn, TURNS } from "./turn.ts";

export const WEB_COMPOSERS: Record<AppPlatformCode, string> = {
  deepseek: "textarea",
  qwen: "[contenteditable='true']",
  kimi: ".chat-input-editor",
  zhipu_qingyan: "textarea.el-textarea__inner",
  doubao: ".ProseMirror",
  tencent_yuanbao: ".ql-editor",
  ernie: `textarea.ci-textarea, [class*="_input-box-inner_"] [class*="_web-editor_"][contenteditable="true"]`,
};

const TOOLTIP_LABELS = ["跳过", "我知道了", "知道了"];

export class WebSendError extends Error {
  constructor(
    readonly code:
      | "composer_missing"
      | "composer_readback_differs"
      | "login_required"
      | "challenge_required"
      | "unexpected_page"
      | "existing_conversation"
      | "draft_present"
      | "egress_unconfirmed"
      | "answer_invalid"
      | "completion_timeout",
  ) {
    super(code);
    this.name = "WebSendError";
  }
}

export interface SendOutcome {
  sentAt: Date;
  completedAt: Date;
  settled: boolean;
  timeoutDetail?:
    | Awaited<ReturnType<typeof inspectTurn>>["problem"]
    | "answer_echo"
    | "answer_generating"
    | "answer_unstable";
  conversationUrl: string;
}

const norm = (value: string) => value.replace(/\s+/gu, " ").trim();

// Check before dismissing any onboarding tooltip, typing, and while waiting for the answer.
export async function assertAccessible(page: Page, platform: AppPlatformCode) {
  if (new URL(page.url()).origin !== new URL(WEB_PLATFORM_URLS[platform]).origin)
    throw new WebSendError("unexpected_page");
  const block = await inPage<"challenge_required" | "login_required" | null>(
    page,
    String.raw`() => {
    const visible = e => e.getClientRects().length && getComputedStyle(e).visibility !== 'hidden';
    if ([...document.querySelectorAll('iframe[src*="captcha" i],iframe[title*="验证"],input[autocomplete="one-time-code"]')].some(visible)) return 'challenge_required';
    const labels = document.body.innerText.split(/\n/).map(s => s.trim()).concat([...document.querySelectorAll('[aria-label],button,a,[role="button"]')].filter(visible).map(e => (e.getAttribute('aria-label') || e.innerText || '').trim()));
    if (labels.some(t => /^(请完成验证|请先验证|人机验证|安全验证|请完成安全验证|拖动滑块|请输入验证码|设备验证|verify you are human|captcha)/i.test(t))) return 'challenge_required';
    if (labels.some(t => /^(登录|注册|登录\s*[\/或]\s*注册|立即登录|手机号登录|扫码登录|登录后.*|请先登录.*|sign in|log in)$/i.test(t))) return 'login_required';
    return null;
  }`,
  );
  if (block) throw new WebSendError(block);
}

async function assertEmpty(page: Page, platform: AppPlatformCode) {
  const draft = await inPage<string | null>(page, COMPOSER_TEXT, WEB_COMPOSERS[platform]);
  if (draft === null) throw new WebSendError("composer_missing");
  // Qwen's contenteditable exposes its empty-state placeholder as innerText. It is not a
  // user draft and must not block a fresh trial or a server-dispatched question.
  if (platform === "qwen" && /^\uFEFF?\s*向千问提问\s*$/u.test(draft)) return;
  if (draft.trim()) throw new WebSendError("draft_present");
}

export async function openQuestionPage(
  page: Page,
  platform: AppPlatformCode,
  humanizer: WebHumanizer = createWebHumanizer(),
) {
  const response = await page.goto(WEB_PLATFORM_URLS[platform], {
    waitUntil: "domcontentloaded",
    timeout: 60_000,
  });
  if (humanizer.enabled) await humanizer.navigationPause(page);
  else await page.waitForTimeout(6_000);
  await assertAccessible(page, platform);
  // Some logged-in domestic web apps answer a browser navigation with 304 Not Modified.
  // The final origin/accessibility checks are authoritative; only an actual 4xx/5xx
  // navigation response should block the page.
  if (response && (response.status() < 200 || response.status() >= 400))
    throw new WebSendError("unexpected_page");
  if (platform !== "deepseek") {
    const { user, message } = TURNS[platform];
    if (
      await page
        .locator(user + "," + message)
        .filter({ visible: true })
        .count()
    )
      throw new WebSendError("existing_conversation");
  }
  await assertEmpty(page, platform);
}

/** Opens a fresh conversation and checks the question before sending. */
export async function prepareQuestion(
  page: Page,
  platform: AppPlatformCode,
  question: string,
  humanizer: WebHumanizer = createWebHumanizer(),
) {
  await openQuestionPage(page, platform, humanizer);
  await typeQuestion(page, platform, question, humanizer);
}

export async function typeQuestion(
  page: Page,
  platform: AppPlatformCode,
  question: string,
  humanizer: WebHumanizer = createWebHumanizer(),
) {
  await assertAccessible(page, platform);
  await page.keyboard.press("Escape");
  for (const label of TOOLTIP_LABELS) {
    const button = page
      .getByRole("button", { name: label, exact: true })
      .or(page.getByText(label, { exact: true }))
      .filter({ visible: true })
      .first();
    if (await button.count()) {
      await assertAccessible(page, platform);
      await humanizer.click(page, button, { timeout: 5_000 }).catch(() => undefined);
    }
  }
  const composer = page.locator(WEB_COMPOSERS[platform]).filter({ visible: true }).last();
  try {
    await composer.waitFor({ state: "visible", timeout: 15_000 });
  } catch {
    throw new WebSendError("composer_missing");
  }
  // Kimi's Lexical editor inserts insertText() twice under Firefox: type it key by key there.
  if (platform === "kimi") {
    await humanizer.inputFlow(
      page,
      composer,
      question,
      async (chunk) => {
        await page.keyboard.type(chunk, {
          delay: humanizer.enabled ? humanizer.delay([18, 55]) : 25,
        });
      },
      {
        timeout: 15_000,
        beforeType: async () => {
          await assertAccessible(page, platform);
          await assertEmpty(page, platform);
        },
      },
    );
  } else {
    await humanizer.inputFlow(
      page,
      composer,
      question,
      async (chunk) => {
        await page.keyboard.insertText(chunk);
      },
      {
        timeout: 15_000,
        beforeType: async () => {
          await assertAccessible(page, platform);
          await assertEmpty(page, platform);
        },
      },
    );
  }
  await assertAccessible(page, platform);
  const typed = await inPage<string | null>(page, COMPOSER_TEXT, WEB_COMPOSERS[platform]);
  if (typed === null || norm(typed) !== norm(question))
    throw new WebSendError("composer_readback_differs");
}

/** One Enter, no retry. Record the send intent before the key press. */
export async function sendAndSettle(
  page: Page,
  onBeforeSend: (sentAt: Date) => Promise<void>,
  { platform, question }: { platform: AppPlatformCode; question: string },
  { maxMs = 300_000, quietMs = 12_000, humanizer = createWebHumanizer() } = {},
): Promise<SendOutcome> {
  const start = await inPage<{ len: number }>(page, GENERATION_STATE);
  const sentAt = await humanizer.sendFlow(page, onBeforeSend);
  const t0 = Date.now();
  let last: number | string | null = null;
  let since = Date.now();
  let settled = false;
  let timeoutDetail: SendOutcome["timeoutDetail"];
  while (Date.now() - t0 < maxMs) {
    await page.waitForTimeout(2_000);
    await assertAccessible(page, platform);
    const state = await inPage<{ len: number; stop: boolean }>(page, GENERATION_STATE);
    // DeepSeek keeps its previously verified completion check. For the other six platforms
    // compare actual answer text: unrelated sidebar changes and equal-length rewrites are common.
    const turn = platform === "deepseek" ? undefined : await inspectTurn(page, platform, question);
    const current = turn?.text ?? state.len;
    const hasAnswer =
      typeof current === "number"
        ? current - start.len > 300
        : current.length > 0 && norm(current) !== norm(question);
    if (platform === "ernie") {
      timeoutDetail =
        turn?.problem ??
        (!hasAnswer ? "answer_echo" : state.stop ? "answer_generating" : "answer_unstable");
    }
    if (!hasAnswer || current !== last || state.stop) {
      last = current;
      since = Date.now();
      continue;
    }
    if (Date.now() - since >= quietMs) {
      settled = true;
      break;
    }
  }
  return {
    sentAt,
    completedAt: new Date(),
    settled,
    conversationUrl: page.url(),
    ...(!settled && timeoutDetail ? { timeoutDetail } : {}),
  };
}
