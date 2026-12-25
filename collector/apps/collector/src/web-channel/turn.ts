import type { AppPlatformCode } from "@aivc/contracts";
import type { Page } from "playwright-core";
import { inPage } from "./page-scripts.ts";

// DeepSeek reads both roles from the same .ds-message list in its own reader.
export const TURNS = {
  doubao: {
    user: '[data-testid="send_message"]',
    message: '[data-testid="receive_message"]',
    body: '[data-testid="message_text_content"]',
  },
  qwen: {
    user: '[class*="message-select-wrapper-question"], [class*="message-select-wrapper-user"]',
    message: '[class*="message-select-wrapper-answer"]',
    body: ".qk-markdown",
  },
  tencent_yuanbao: {
    user: ".agent-chat__list__item--human",
    message: ".agent-chat__list__item--ai",
    body: ".hyc-common-markdown",
  },
  kimi: {
    user: ".chat-content-item-user .segment-content-box",
    message: ".chat-content-item-assistant",
    body: ".segment-assistant .markdown",
  },
  ernie: {
    user: ".conversation-flow-question-container, [class*='question-content']",
    message: ".conversation-flow-answer-container",
    body: ".ai-markdown .cosd-markdown-content",
  },
  zhipu_qingyan: {
    user: ".user-message-item__text-content",
    message: ".assistant-message-item",
    body: ".part-bubble .markdown-body",
  },
} satisfies Record<
  Exclude<AppPlatformCode, "deepseek">,
  { user: string; message: string; body: string }
>;

// Read both roles in a single snapshot. A matching last user alone is insufficient:
// it can be newer than the previous answer while the next answer is still pending.
export function currentTurn(page: Page, platform: keyof typeof TURNS, question: string) {
  return inPage<{ owned: boolean; text: string }>(
    page,
    String.raw`({user, message, body, question}) => {
    const last = selector => [...document.querySelectorAll(selector)].at(-1);
    const u = last(user), a = last(message);
    const norm = s => s.replace(/\s+/g, ' ').trim();
    const visible = e => !!e?.getClientRects().length;
    const owned = visible(u) && visible(a) && !!(u.compareDocumentPosition(a) & Node.DOCUMENT_POSITION_FOLLOWING)
      && !u.contains(a) && norm(u.innerText) === norm(question);
    const text = owned ? [...a.querySelectorAll(body)].filter(e => visible(e) && !e.closest('.thinking-container,.toolcall-container,.ai-agent-process,.cosd-agent-process'))
      .map(e => e.innerText.trim()).join('\n').trim() : '';
    return {owned, text};
  }`,
    { ...TURNS[platform], question },
  );
}
