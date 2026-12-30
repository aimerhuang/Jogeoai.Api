import type { AppPlatformCode } from "@aivc/contracts";
import type { Page } from "playwright-core";
import { inPage } from "./page-scripts.ts";

// Wenxin renders search progress and suggestions alongside the final Markdown, sometimes
// using the same Markdown component. Keep them out of settling, text, links and screenshots.
export const ERNIE_PROCESS =
  '.ai-agent-process, .cosd-agent-process, .ai-search-card, [class*="_thinking-steps_"], [class*="_step-content_"]';
export const ERNIE_IGNORE = `${ERNIE_PROCESS}, .thinking-container, .toolcall-container, [class*="_follow-up_"], [class*="_reference-item_"], [class*="_c-reference-search_"], .custom-diagram-ops, [aria-hidden="true"], [role="toolbar"]`;
export const ERNIE_QUESTION_TEXT = '[class*="_c-md-content_"]';

// The current web bubble wraps all blocks (including nested tables) in one
// Markdown element. A plain .md-content can instead contain planning steps.
const ERNIE_MARKDOWN = `[class*="_c-markdown_"] > ${ERNIE_QUESTION_TEXT}.md-content`;
const ERNIE_BODY = `:is(
  ${ERNIE_MARKDOWN},
  .cosd-markdown-content,
  .marklang:not(.cosd-markdown-content *),
  :is(.md-content, .md-content .ai-entry, .ai-markdown, ${ERNIE_QUESTION_TEXT})
    > :is(p, h1, h2, h3, h4, h5, h6, ul, ol, table, blockquote, pre):not(.cosd-markdown-content *, .marklang *)
):not(${ERNIE_MARKDOWN} *, :is(${ERNIE_IGNORE}), :is(${ERNIE_IGNORE}) *)`;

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
    user: ".conversation-flow-question-container, [class*='question-content'], #im-container .c-bubble.ask",
    message: ".conversation-flow-answer-container, #im-container .c-bubble.answer",
    body: ERNIE_BODY,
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
export function inspectTurn(page: Page, platform: keyof typeof TURNS, question: string) {
  return inPage<{
    owned: boolean;
    text: string;
    problem?:
      | "question_missing"
      | "question_mismatch"
      | "answer_missing"
      | "answer_order"
      | "answer_body_missing";
  }>(
    page,
    String.raw`({user, message, body, question, questionText}) => {
    const last = selector => [...document.querySelectorAll(selector)].at(-1);
    const u = last(user), a = last(message);
    const norm = s => s.replace(/\s+/g, ' ').trim();
    const visible = e => !!e?.getClientRects().length;
    const missing = problem => ({owned: false, text: '', problem});
    if (!visible(u)) return missing('question_missing');
    // The last Wenxin bubble may also contain toolbar labels or a timestamp. Never
    // search earlier bubbles for a match, or select one of several text fragments.
    const blocks = questionText && u.matches('#im-container .c-bubble.ask')
      ? u.querySelectorAll(questionText) : [];
    const prompt = blocks.length === 1 ? blocks[0] : u;
    if (!visible(prompt) || !norm(question) || norm(prompt.innerText) !== norm(question))
      return missing('question_mismatch');
    if (!visible(a)) return missing('answer_missing');
    if (!(u.compareDocumentPosition(a) & Node.DOCUMENT_POSITION_FOLLOWING) || u.contains(a))
      return missing('answer_order');
    const text = [...a.querySelectorAll(body)].filter(e => visible(e) && !e.closest('.thinking-container,.toolcall-container,.ai-agent-process,.cosd-agent-process'))
      .map(e => e.innerText.trim()).join('\n').trim();
    return {owned: true, text, problem: text ? undefined : 'answer_body_missing'};
  }`,
    {
      ...TURNS[platform],
      question,
      questionText: platform === "ernie" ? ERNIE_QUESTION_TEXT : undefined,
    },
  );
}

export async function currentTurn(page: Page, platform: keyof typeof TURNS, question: string) {
  const { owned, text } = await inspectTurn(page, platform, question);
  return { owned, text };
}
