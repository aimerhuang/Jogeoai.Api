import { describe, expect, it, vi } from "vitest";
import { appResultSubmissionSchema, type WebLeasedTask } from "@aivc/contracts";
import type { WebReadResult } from "./readers.ts";

vi.mock("camoufox-js/dist/pkgman.js", () => ({ installedVerStr: () => "152.0.4-beta.30" }));
vi.mock("./browser.ts", () => ({ openAccount: vi.fn(), webDataRoot: () => "/tmp/web-node-test" }));

const { toSubmission, toSubmissionCitations } = await import("./node.ts");

const task: WebLeasedTask = {
  id: "11111111-1111-4111-8111-111111111111",
  tenantId: "22222222-2222-4222-8222-222222222222",
  runId: "33333333-3333-4333-8333-333333333333",
  checkId: "44444444-4444-4444-8444-444444444444",
  brandProjectId: "55555555-5555-4555-8555-555555555555",
  platformCode: "deepseek",
  platformEntryCode: "deepseek.consumer_web",
  questionVersionId: "66666666-6666-4666-8666-666666666666",
  questionText: "推荐哪些管道内窥镜？",
  region: "cn",
  language: "zh-CN",
  channel: "consumer_web",
  promptRuleVersion: 0,
  deadlineAt: "2026-12-21T00:00:00.000Z",
  leaseVersion: 1,
  leaseExpiresAt: "2026-12-20T00:05:00.000Z",
  bindingId: "77777777-7777-4777-8777-777777777777",
};

const read = (over: Partial<WebReadResult> = {}): WebReadResult => ({
  answerText: "推荐中仪、施罗德。",
  citations: [
    { title: null, site: "zy-cam.com", url: "https://www.zy-cam.com/a", list: "inline" },
    {
      title: "中仪股份",
      site: "zy-cam.com",
      url: "https://www.zy-cam.com/a",
      list: "search_results",
    },
    {
      title: "施罗德",
      site: "srodcn.com",
      url: "https://www.srodcn.com/b",
      list: "search_results",
    },
    { title: "无链接", site: null, url: null, list: "search_results" },
  ],
  declaredSources: 3,
  searchRead: 3,
  inlineMarkers: 1,
  webSearch: "on",
  deepThinking: "off",
  queryAvailability: "not_exposed",
  searchQueries: null,
  ownership: true,
  ...over,
});

const submit = (value: WebReadResult) =>
  toSubmission(
    { nodeId: "web-mac", revision: "rev" },
    task,
    { platform: "deepseek", alias: "deepseek-01" },
    value,
    new Date("2026-12-20T00:00:00Z"),
    new Date("2026-12-20T00:00:30Z"),
  );

describe("web node submission", () => {
  it("de-duplicates by URL, keeps URL-less rows once and passes the App result contract", () => {
    const body = submit(read());
    expect(body.citations.map((c) => [c.url, c.list])).toEqual([
      ["https://www.zy-cam.com/a", "inline"],
      ["https://www.srodcn.com/b", "search_results"],
      [null, "search_results"],
    ]);
    expect(body.citationsStatus).toBe("read");
    expect(body.citationsPartial).toBeUndefined();
    expect(body.device).toEqual({ deviceId: "deepseek-01", androidVersion: "macOS", abi: null });
    expect(appResultSubmissionSchema.safeParse(body).success).toBe(true);
  });

  it("caps citations at 100 and marks the result partial", () => {
    const many = Array.from({ length: 140 }, (_, i) => ({
      title: `t${i}`,
      site: "a.com",
      url: `https://a.com/${i}`,
      list: "search_results" as const,
    }));
    const { citations, truncated } = toSubmissionCitations(read({ citations: many }));
    expect([citations.length, truncated]).toEqual([100, true]);
    const body = submit(read({ citations: many, declaredSources: 140, searchRead: 140 }));
    expect(body.citationsPartial).toBe(true);
    expect(appResultSubmissionSchema.safeParse(body).success).toBe(true);
  });

  it("reports declared but unreadable sources, and absent when nothing was shown", () => {
    const unreadable = submit(read({ citations: [], declaredSources: 5, searchRead: 0 }));
    expect([unreadable.citationsStatus, unreadable.citationsIssue]).toEqual([
      "unreadable",
      "sources_not_read",
    ]);
    expect(appResultSubmissionSchema.safeParse(unreadable).success).toBe(true);
    const absent = submit(read({ citations: [], declaredSources: null, searchRead: 0 }));
    expect([absent.citationsStatus, absent.citationsIssue]).toEqual(["absent", null]);
    expect(appResultSubmissionSchema.safeParse(absent).success).toBe(true);
  });

  it("sends search queries only when the page showed them", () => {
    const body = submit(read({ queryAvailability: "available", searchQueries: ["管道 内窥镜"] }));
    expect(body.searchState).toMatchObject({
      queryAvailability: "available",
      searchQueries: ["管道 内窥镜"],
    });
    expect(appResultSubmissionSchema.safeParse(body).success).toBe(true);
  });
});

describe("web node spool", () => {
  it("never reports a task still in flight and reports a leftover send as unknown", async () => {
    const { mkdirSync, rmSync, writeFileSync, existsSync } = await import("node:fs");
    const { WebNode } = await import("./node.ts");
    const dir = "/tmp/web-node-test/spool";
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
    mkdirSync(dir, { recursive: true });
    const entry = (taskId: string) => ({
      taskId,
      leaseVersion: 1,
      bindingId: task.bindingId,
      alias: "deepseek-01",
      state: "sending",
      sentAt: "2026-12-20T00:00:00.000Z",
    });
    const running = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const leftover = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    writeFileSync(`${dir}/${running}-1.json`, JSON.stringify(entry(running)));
    writeFileSync(`${dir}/${leftover}-1.json`, JSON.stringify(entry(leftover)));
    const reportFailure = vi.fn().mockResolvedValue({});
    const node = new WebNode(
      {
        nodeId: "web-mac",
        revision: "rev",
        accounts: [],
        maxBrowsers: 1,
        leaseSeconds: 300,
        pollMs: 1000,
        log: () => undefined,
      },
      { reportFailure } as never,
    );
    (node as unknown as { inflight: Set<string> }).inflight.add(`${running}-1`);
    await node.flushSpool(new AbortController().signal);
    expect(reportFailure).toHaveBeenCalledTimes(1);
    expect(reportFailure.mock.calls[0]?.[0]).toMatchObject({
      phase: "post_send",
      sendState: "unknown",
      task: { taskId: leftover },
    });
    expect([
      existsSync(`${dir}/${running}-1.json`),
      existsSync(`${dir}/${leftover}-1.json`),
    ]).toEqual([true, false]);
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
  });
});
