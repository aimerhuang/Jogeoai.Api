import { randomUUID } from "node:crypto";
import { mkdirSync, writeFileSync } from "node:fs";
import path from "node:path";
import type { Page } from "playwright-core";
import { type WebAccount, openAccount, loadIdentity, webDataRoot } from "./browser.ts";
import { captureAnswer } from "./answer-screenshot.ts";
import { createWebHumanizer } from "./humanize.ts";
import { toSubmissionCitations } from "./node.ts";
import { WEB_READERS, usableAnswer } from "./readers.ts";
import { openQuestionPage, typeQuestion, sendAndSettle, WebSendError } from "./session.ts";

// Intentionally not configurable: no business prompt, lease, binding, upload or billing path.
export const TRIAL_QUESTION =
  "请联网查找中国国家博物馆和故宫博物院公布的参观预约方式，分别简述预约步骤、入馆证件和注意事项，并列出官方资料来源。";

async function checkEgress(page: Page) {
  // Check via the same browser context; never log or persist IPs. No proxy fallback.
  const probe = await page.context().newPage();
  try {
    const endpoint = "https://ipinfo.io/country";
    const response = await probe.goto(endpoint, { waitUntil: "domcontentloaded", timeout: 15000 });
    if (
      !response?.ok() ||
      probe.url() !== endpoint ||
      (await probe.locator("body").innerText({ timeout: 3000 })).trim() !== "CN"
    )
      throw new WebSendError("egress_unconfirmed");
  } catch {
    throw new WebSendError("egress_unconfirmed");
  } finally {
    await probe.close();
  }
}

function saveTrial(platform: WebAccount["platform"], png: Buffer) {
  const dir = path.join(webDataRoot(), "trials", platform, randomUUID());
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  writeFileSync(path.join(dir, "answer.png"), png, { flag: "wx", mode: 0o600 });
}

export async function trialPage(
  page: Page,
  platform: WebAccount["platform"],
  send: boolean,
  save = saveTrial,
) {
  let attempted = false;
  try {
    const humanizer = createWebHumanizer();
    await checkEgress(page);
    await openQuestionPage(page, platform, humanizer);
    if (!send) {
      return { status: "preflight_ok", attempted };
    }
    await typeQuestion(page, platform, TRIAL_QUESTION, humanizer);
    const outcome = await sendAndSettle(
      page,
      async () => {
        attempted = true;
      },
      { platform, question: TRIAL_QUESTION },
      { humanizer },
    );
    if (!outcome.settled) throw new WebSendError("completion_timeout");
    const read = await WEB_READERS[platform](page, TRIAL_QUESTION, humanizer);
    if (!usableAnswer(read, TRIAL_QUESTION)) throw new WebSendError("answer_invalid");
    const { citations, truncated } = toSubmissionCitations(read);
    const urls = citations.filter((c) => c.url);
    let screenshotReason: string | undefined;
    const png = await captureAnswer(page, platform, TRIAL_QUESTION, read.answerText, (reason) => {
      screenshotReason = reason;
    });
    let screenshot = "skipped";
    if (png) {
      try {
        save(platform, png);
        screenshot = "saved";
      } catch {
        screenshot = "write_failed";
      }
    }
    return {
      status: "answered",
      screenshot,
      ...(screenshotReason ? { screenshotReason } : {}),
      attempted,
      ownership: read.ownership,
      chars: [...read.answerText].length,
      declared: read.declaredSources,
      searchRead: read.searchRead,
      urls: urls.length,
      titledUrls: urls.filter((c) => c.title).length,
      partial:
        truncated || (read.declaredSources !== null && read.searchRead < read.declaredSources),
      webSearch: read.webSearch,
      deepThinking: read.deepThinking,
      queryAvailability: read.queryAvailability,
      elapsedMs: outcome.completedAt.getTime() - outcome.sentAt.getTime(),
    };
  } catch (error) {
    return {
      status: attempted ? "failed" : "blocked",
      attempted,
      reason: error instanceof WebSendError ? error.code : "page_error",
    };
  }
}

export async function runTrial(account: WebAccount, send: boolean) {
  try {
    const identity = loadIdentity(account);
    if (identity.platform !== account.platform || identity.alias !== account.alias)
      return { status: "blocked", attempted: false, reason: "identity_mismatch" };
    const { context } = await openAccount(account);
    try {
      const page = context.pages()[0] ?? (await context.newPage());
      return await trialPage(page, account.platform, send);
    } finally {
      await context.close().catch(() => undefined);
    }
  } catch {
    return { status: "blocked", attempted: false, reason: "account_unavailable" };
  }
}
