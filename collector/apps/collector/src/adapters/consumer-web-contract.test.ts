import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { loadKimiPageContract } from "./kimi.ts";

const selectors = {
  authenticated: ".user-info",
  newConversation: ".new-chat-btn",
  composer: ".chat-input-editor",
  conversationActive: ".chat-input-editor-container",
  submit: ".send-button-container button",
  assistantMessage: ".chat-content-item-assistant",
  answerBody: ".markdown",
  generating: ".is-generating",
  completed: ".segment-assistant-actions",
  citations: "a[href]",
  loginRequired: ".login-button",
  regionRestricted: "body:has-text('暂不支持')",
  challengeRequired: "#captcha_container iframe",
  rateLimited: "body:has-text('请求过于频繁')",
};
const contract = (reviewedAt: string) => ({
  version: 2,
  origin: "https://www.kimi.com",
  samplingMode: "default_conversation",
  reviewedAt,
  verifiedOnAuthorizedPage: true,
  selectors,
});

const directories: string[] = [];
afterEach(async () => {
  await Promise.all(directories.splice(0).map((d) => rm(d, { recursive: true, force: true })));
});
async function file(reviewedAt: string) {
  const directory = await mkdtemp(join(tmpdir(), "page-contract-"));
  directories.push(directory);
  const path = join(directory, "kimi.json");
  await writeFile(path, JSON.stringify(contract(reviewedAt)));
  return path;
}

describe("page contract review date", () => {
  it("accepts a review however old: a review does not expire with time", async () => {
    for (const reviewedAt of ["2025-01-01T00:00:00.000Z", new Date().toISOString()])
      await expect(loadKimiPageContract(await file(reviewedAt))).resolves.toMatchObject({
        reviewedAt,
      });
  });
  it("refuses a review dated in the future beyond one minute of clock skew", async () => {
    const future = new Date(Date.now() + 5 * 60_000).toISOString();
    await expect(loadKimiPageContract(await file(future))).rejects.toMatchObject({
      code: "page_contract_unverified",
    });
  });
});
