import { setTimeout as wait } from "node:timers/promises";
import type { Locator, Page } from "playwright";
import { isStorableCitationUrl } from "../app-channel/citation-completeness.ts";
import { sites, type Contract, type Lease } from "./contracts.ts";
import { inOrder, sentTogether, together } from "../concurrent-reads.ts";
export type ReadStatus = "complete" | "empty" | "not_exposed" | "partial" | "unreadable";
type Sources = {
  sourceStatus: ReadStatus;
  citations: { url: string; title: string | null }[];
  reportedCitationCount?: number;
  searchQueries?: string[];
};
const shown = async (l: Locator) => await l.first().isVisible();
const text = (l: Locator) => l.innerText({ timeout: 3000 });
// Three blockers, then the two markers of a signed-in page in the reviewed mode. They are
// judged in this order whether the link sends them one by one or together (`choosePageReads`).
// A missing signed-in marker with no blocker is a page not read yet (`page_unreadable`); a
// signed-in page without the reviewed mode no longer fits its contract.
const BLOCKERS = ["challenge_required", "login_required", "rate_limited"];
const MISSING_MARKER = ["page_unreadable", "contract_invalid"];
export async function checkPage(page: Page, c: Contract) {
  if (new URL(page.url()).origin !== new URL(sites[c.platformCode]).origin)
    throw new Error("identity_mismatch");
  const s = c.selectors;
  const reads = inOrder(
    sentTogether(page),
    [s.challenge, s.login, s.rateLimited, s.signedIn, s.mode].map(
      (selector) => () => shown(page.locator(selector).filter({ visible: true })),
    ),
  );
  for (const [index, read] of reads.entries()) {
    const blocker = BLOCKERS[index];
    if ((await read()) === (blocker !== undefined))
      throw new Error(blocker ?? MISSING_MARKER[index - BLOCKERS.length]!);
  }
}
export async function waitForReadyPage(page: Page, c: Contract, timeout = 8000) {
  const deadline = Date.now() + timeout;
  for (;;) {
    try {
      await checkPage(page, c);
      return;
    } catch (error) {
      // A visible blocker is definitive. The mobile application can paint an empty editor
      // several seconds before its authenticated account controls finish hydrating.
      if (
        !(error instanceof Error) ||
        !MISSING_MARKER.includes(error.message) ||
        Date.now() >= deadline
      )
        throw error;
    }
    await wait(200);
  }
}
interface EditorElement {
  children: ArrayLike<EditorElement>;
  textContent: string | null;
  innerText: string;
  getAttribute(name: string): string | null;
  querySelectorAll(selector: string): ArrayLike<EditorElement>;
  closest(selector: string): EditorElement | null;
  hasAttribute(name: string): boolean;
}
export async function composerText(
  editor: Locator,
  kind: Contract["composerKind"],
  checkEmpty = false,
) {
  return editor.evaluate(
    (el, options) => {
      const node = el as unknown as EditorElement;
      if (options.kind === "slate") {
        if (el.getAttribute("data-slate-editor") !== "true") throw new Error("contract_invalid");
        const blocks = Array.from(node.children).filter(
          (child) => child.getAttribute("data-slate-node") === "element",
        );
        if (!blocks.length) throw new Error("contract_invalid");
        return blocks
          .map((block) =>
            Array.from(block.querySelectorAll("[data-slate-string], [data-slate-zero-width]"))
              .filter(
                (leaf) =>
                  !leaf.closest('[data-slate-placeholder="true"], [contenteditable="false"]'),
              )
              .map((leaf) =>
                leaf.hasAttribute("data-slate-zero-width") ? "" : (leaf.textContent ?? ""),
              )
              .join(""),
          )
          .join("\n");
      }
      if ("value" in el) return String(el.value);
      // An empty BR paragraph has a rendered newline but contains no actual text.
      return options.checkEmpty ? (node.textContent ?? "") : node.innerText;
    },
    { kind, checkEmpty },
  );
}
export async function prepare(page: Page, c: Contract, q: string) {
  await checkPage(page, c);
  const s = c.selectors;
  if (s.newChat) await page.locator(s.newChat).click({ timeout: 5000 });
  const editor = page.locator(s.composer).filter({ visible: true });
  await editor.waitFor({ timeout: 6000 });
  await checkPage(page, c);
  if (
    (await editor.count()) !== 1 ||
    !(await editor.isEditable()) ||
    (await composerText(editor, c.composerKind, true)) !== "" ||
    (await page.locator(s.user).filter({ visible: true }).count()) ||
    (await page.locator(s.assistant).filter({ visible: true }).count())
  )
    throw new Error("contract_invalid");
  await editor.fill(q, { timeout: 5000 });
  await assertPrepared(page, c, q);
}
export async function assertPrepared(page: Page, c: Contract, q: string) {
  await checkPage(page, c);
  if (
    (await composerText(
      page.locator(c.selectors.composer).filter({ visible: true }),
      c.composerKind,
    )) !== q ||
    (await page.locator(c.selectors.user).filter({ visible: true }).count()) ||
    !(await shown(page.locator(c.selectors.send).filter({ visible: true })))
  )
    throw new Error("contract_invalid");
}
async function readSources(page: Page, c: Contract, answer: Locator): Promise<Sources> {
  const s = c.selectors;
  const result: Sources = { sourceStatus: "not_exposed", citations: [] };
  try {
    let expected: number | undefined;
    if (s.sourceCount && (await shown(answer.locator(s.sourceCount)))) {
      const countNode = answer.locator(s.sourceCount).first();
      const label = s.sourceCountAttribute
        ? await countNode.getAttribute(s.sourceCountAttribute)
        : await text(countNode);
      const m = label?.match(/\d+/u);
      if (m) expected = Number(m[0]);
      result.reportedCitationCount = expected;
    }
    if (s.emptySources && (await shown(answer.locator(s.emptySources))) && !expected) {
      result.sourceStatus = "empty";
      return result;
    }
    if (!s.sourceRows) {
      if (expected) result.sourceStatus = "unreadable";
      return result;
    }
    let root: Locator = answer;
    if (s.sourcesToggle) {
      const toggle = answer.locator(s.sourcesToggle).filter({ visible: true });
      if (!(await toggle.count())) {
        if (expected) result.sourceStatus = "unreadable";
        return result;
      }
      if (!s.sourceContainer) throw new Error("missing_panel");
      root = page.locator(s.sourceContainer).filter({ visible: true });
      if (!(await root.count())) {
        await toggle.click({ timeout: 3000 });
      } else {
        const inline = answer.locator(s.sourceContainer).filter({ visible: true });
        if (await inline.count()) {
          root = inline;
        } else {
          // A visible sidebar can belong to the previous turn, even when its count matches.
          const controlled = await toggle.evaluate((el) => {
            if (el.getAttribute("aria-expanded") !== "true") return "";
            const ids: string = el.getAttribute("aria-controls") ?? "";
            return ids
              .split(/\s+/u)
              .filter(Boolean)
              .map((id) => "#" + el.ownerDocument.defaultView!.CSS.escape(id))
              .join(",");
          });
          if (!controlled) throw new Error("unowned_panel");
          root = root.and(page.locator(controlled));
          if ((await root.count()) !== 1) throw new Error("unowned_panel");
        }
      }
      await root.waitFor({ timeout: 5000 });
    }
    const rows = root.locator(s.sourceRows);
    if (expected && (await rows.count()) < expected)
      await rows
        .nth(Math.min(100, expected) - 1)
        .waitFor({ state: "attached", timeout: 3000 })
        .catch(() => {});
    const n = await rows.count();
    const seen = new Set<string>();
    let missing = false;
    for (let i = 0; i < Math.min(n, 100); i++) {
      const row = rows.nth(i);
      const a = s.sourceAnchor ? row.locator(s.sourceAnchor).first() : row;
      const href = await a.getAttribute(s.sourceUrlAttribute ?? "href", { timeout: 1000 });
      if (!href) {
        missing = true;
        continue;
      }
      const url = new URL(href, page.url());
      if (url.origin === new URL(page.url()).origin || !isStorableCitationUrl(url.href)) {
        missing = true;
        continue;
      }
      if (seen.has(url.href)) continue;
      seen.add(url.href);
      const title =
        (await text(s.sourceTitle ? row.locator(s.sourceTitle).first() : a)).trim().slice(0, 512) ||
        null;
      result.citations.push({ url: url.href, title });
    }
    if (s.searchQueries)
      result.searchQueries = (await root.locator(s.searchQueries).allTextContents())
        .map((t) => t.trim())
        .filter(Boolean)
        .slice(0, 32)
        .map((t) => t.slice(0, 500));
    result.sourceStatus =
      missing || n > 100 || (expected !== undefined && result.citations.length !== expected)
        ? "partial"
        : n > 0
          ? "complete"
          : expected !== undefined && expected === 0
            ? "empty"
            : s.sourcesToggle
              ? "unreadable"
              : "not_exposed";
  } catch {
    result.sourceStatus = result.citations.length ? "partial" : "unreadable";
  }
  return result;
}
export async function readAnswer(
  page: Page,
  c: Contract,
  task: Lease,
  onSent: (turnUrl: string) => Promise<void>,
  signal: AbortSignal,
  onLocation?: (hasOriginalPrompt: boolean) => Promise<void>,
  onVerifiedBody?: (stableAt: string) => void,
) {
  const s = c.selectors;
  const end = Math.min(
    Date.parse(task.executionDeadlineAt),
    Date.now() + (c.answerWaitSeconds ?? 180) * 1000,
  );
  let previous = "",
    stable = 0,
    confirmed = false,
    expanded = false;
  const user = page.locator(s.user).filter({ visible: true });
  const assistant = page.locator(s.assistant).filter({ visible: true });
  const originalTurn = async () =>
    (await user.count()) === 1 && (await text(user)) === task.promptText;
  const answers = () => assistant.count();
  const complete = () => shown(assistant.locator(s.complete));
  const generating = () => shown(page.locator(s.generating).filter({ visible: true }));
  const completeAnswer = async () => {
    if (!sentTogether(page))
      return (await answers()) === 1 && (await complete()) && !(await generating());
    const [count, done, busy] = together(answers(), complete(), generating());
    return (await count) === 1 && (await done) && !(await busy);
  };
  while (Date.now() < end) {
    signal.throwIfAborted();
    await onLocation?.(false);
    await checkPage(page, c);
    const turnUrl = page.url();
    if (await originalTurn()) {
      if (page.url() !== turnUrl) throw new Error("send_unknown");
      if (!confirmed) {
        await onSent(turnUrl);
        confirmed = true;
      } else await onLocation?.(true);
      if (await completeAnswer()) {
        const body = assistant.locator(s.body);
        if (!expanded && s.expandAnswer) {
          const control = assistant.locator(s.expandAnswer).filter({ visible: true });
          const count = await control.count();
          if (count > 1) throw new Error("contract_invalid");
          if (count === 1 && (await control.getAttribute("aria-expanded")) !== "true") {
            const isButton = await control.evaluate(
              (el) =>
                !el.closest("a, form") &&
                (el.tagName === "BUTTON" || el.getAttribute("role") === "button"),
            );
            if (!isButton) throw new Error("contract_invalid");
            await control.click({ timeout: 3000 });
            expanded = true;
            previous = "";
            stable = 0;
            continue;
          }
        }
        if (c.scrollAnswer && (await body.count())) {
          await body.last().evaluate((el) => {
            const target = el.lastElementChild ?? el;
            target.scrollIntoView({ block: "end", behavior: "auto" });
            el.scrollTop = el.scrollHeight;
          });
        }
        const current = (await body.allInnerTexts()).join("\n\n").trim();
        if (
          current &&
          current !== task.promptText &&
          current === previous &&
          Date.now() - stable >= 2000
        ) {
          const stableAt = new Date().toISOString();
          const sources = await readSources(page, c, assistant);
          signal.throwIfAborted();
          await checkPage(page, c);
          if (
            Date.now() >= end ||
            !(await originalTurn()) ||
            !(await completeAnswer()) ||
            (await body.allInnerTexts()).join("\n\n").trim() !== current
          )
            throw new Error("answer_incomplete");
          if (page.url() !== turnUrl) throw new Error("send_unknown");
          onVerifiedBody?.(stableAt);
          return { answerText: current, ...sources };
        }
        if (current !== previous) {
          previous = current;
          stable = Date.now();
        }
      } else {
        previous = "";
        stable = 0;
      }
    } else if (confirmed) throw new Error("answer_incomplete");
    await wait(450, undefined, { signal });
  }
  throw new Error(confirmed ? "answer_incomplete" : "send_unknown");
}
