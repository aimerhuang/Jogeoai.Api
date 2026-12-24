import { describe, expect, it, vi } from "vitest";
import {
  appFailureRequestSchema,
  appResultSubmissionSchema,
  type WebLeasedTask,
} from "@aivc/contracts";
import { AppControlPlaneError } from "../app-channel/control-plane.ts";
import type { WebReadResult } from "./readers.ts";

vi.mock("camoufox-js/dist/pkgman.js", () => ({ installedVerStr: () => "152.0.4-beta.30" }));
vi.mock("./browser.ts", () => ({
  openAccount: vi.fn(async () => ({ context: { pages: () => [{}], close: async () => {} } })),
  webDataRoot: () => "/tmp/web-node-test",
}));
const sendAndSettle = vi.hoisted(() =>
  vi.fn(async (_page: unknown, onSent: (at: Date) => Promise<void>) => {
    const sentAt = new Date("2026-12-20T00:00:00Z");
    await onSent(sentAt);
    return { settled: true, sentAt, completedAt: new Date("2026-12-20T00:00:30Z") };
  }),
);
vi.mock("./session.ts", () => ({
  prepareQuestion: vi.fn(),
  sendAndSettle,
  WebSendError: class extends Error {},
}));

const { judgeWebCitations, toSubmission, toSubmissionCitations, WebNode } = await import(
  "./node.ts"
);
const { WEB_READERS } = await import("./readers.ts");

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
  panelRows: 3,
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

  it("sets a refused entry aside once and never sends it again", async () => {
    const { mkdirSync, readdirSync, rmSync, writeFileSync } = await import("node:fs");
    const dir = "/tmp/web-node-test/spool";
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
    mkdirSync(dir, { recursive: true });
    const taskId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    writeFileSync(
      `${dir}/${taskId}-1.json`,
      JSON.stringify({
        taskId,
        leaseVersion: 1,
        bindingId: task.bindingId,
        alias: "deepseek-01",
        state: "sending",
        sentAt: "2026-12-20T00:00:00.000Z",
      }),
    );
    const reportFailure = vi.fn().mockRejectedValue(new Error("refused"));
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
    await node.flushSpool(new AbortController().signal);
    await node.flushSpool(new AbortController().signal);
    expect(reportFailure).toHaveBeenCalledTimes(1);
    expect(readdirSync(dir)).toEqual([`${taskId}-1.unresolved.json`]);
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
  });
});

describe("citation rule of a leased task (PRD 4.4)", () => {
  const rule = { minUsablePercent: 80 };
  const row = (n: number, list: "inline" | "search_results", url?: string | null) => ({
    title: list === "inline" ? null : `来源${n}`,
    site: "source.example",
    url: url === undefined ? `https://source.example/${n}` : url,
    list,
  });
  const range = (from: number, to: number, list: "inline" | "search_results") =>
    Array.from({ length: to - from }, (_, i) => row(from + i, list));
  // `declared`: what the page states; the panel rows are those read from it.
  const judge = (
    platform: WebLeasedTask["platformCode"],
    citations: WebReadResult["citations"],
    declared: number | null,
    over: Partial<WebReadResult> = {},
  ) => {
    const panel = citations.filter((c) => c.list === "search_results").length;
    return judgeWebCitations(
      platform,
      read({ citations, declaredSources: declared, searchRead: panel, panelRows: panel, ...over }),
      rule,
    );
  };

  it("covers unread panel rows with inline citations and never adds the two", () => {
    const read5 = range(0, 5, "search_results");
    expect(judge("doubao", [...range(5, 10, "inline"), ...read5], 10)).toMatchObject({
      displayed: 10,
      usable: 10,
      omitted: 0,
    });
    const same = judge("zhipu_qingyan", [...range(0, 5, "inline"), ...read5], 5);
    expect(same).toMatchObject({ displayed: 5, usable: 5 });
    expect(same.cause).toBeUndefined();
    expect(judge("doubao", range(0, 17, "search_results"), 29)).toMatchObject({
      displayed: 29,
      usable: 17,
      cause: "citation_list_partial",
    });
  });

  it.each(["deepseek", "kimi"] as const)("takes only inline citations of %s", (platform) => {
    const panel = range(0, 14, "search_results");
    expect(judge(platform, panel, 14)).toMatchObject({
      displayed: 0,
      usable: 0,
      citations: [],
      cause: "no_citations",
    });
    const cited = judge(platform, [...range(0, 3, "inline"), ...panel], 47);
    expect(cited).toMatchObject({ displayed: 3, usable: 3 });
    expect(cited.cause).toBeUndefined();
    expect(cited.citations.map((c) => c.list)).toEqual(["inline", "inline", "inline"]);
  });

  it.each(["doubao", "tencent_yuanbao", "qwen", "ernie", "zhipu_qingyan"] as const)(
    "counts the source panel of %s as references",
    (platform) => {
      const judged = judge(
        platform,
        range(0, 4, "search_results"),
        platform === "ernie" ? null : 5,
      );
      expect(judged).toMatchObject({ displayed: platform === "ernie" ? 4 : 5, usable: 4 });
      expect(judged.cause).toBeUndefined();
      expect(judged.citations.every((c) => c.list === "references")).toBe(true);
    },
  );

  it("needs 80 percent without rounding and counts repeated panel rows once", () => {
    const panel = (usable: number, missing: number) => [
      ...range(0, usable, "search_results"),
      ...Array.from({ length: missing }, (_, i) => row(50 + i, "search_results", null)),
    ];
    expect(judge("qwen", panel(8, 2), 10).cause).toBeUndefined();
    expect(judge("qwen", panel(7, 3), 10)).toMatchObject({
      displayed: 10,
      usable: 7,
      cause: "citation_url_missing",
    });
    expect(
      judge("ernie", [{ ...row(0, "search_results", null), title: null, site: null }], null),
    ).toMatchObject({ displayed: 1, usable: 0, cause: "citation_url_missing" });
    // An address too long to store, cited in the text and listed in the panel, is one source, in
    // the submitted rows as well: the control plane counts them again.
    const long = `https://long.example/${"x".repeat(800)}`;
    const both = judge(
      "qwen",
      [row(9, "inline", long), ...range(0, 4, "search_results"), row(9, "search_results", long)],
      5,
    );
    expect(both).toMatchObject({ displayed: 5, usable: 4 });
    expect(both.cause).toBeUndefined();
    expect(both.citations).toHaveLength(5);
    // Ten rows of seven addresses: seven sources, all read.
    expect(judge("doubao", range(0, 7, "search_results"), 10, { panelRows: 10 })).toMatchObject({
      displayed: 7,
      usable: 7,
    });
    // More rows than declared are not one per source: the page's own number stands.
    expect(
      judge("zhipu_qingyan", range(0, 7, "search_results"), 10, { panelRows: 14 }),
    ).toMatchObject({ displayed: 10, cause: "citation_list_partial" });
    expect(judge("doubao", [], 6)).toMatchObject({
      displayed: 6,
      usable: 0,
      cause: "citation_list_unreadable",
    });
  });

  const ruled = { ...task, platformCode: "doubao" as const, citationRule: rule };
  const account = { platform: "doubao" as const, alias: "doubao-01" };
  it("submits the counts, and exactly the old body without a rule", () => {
    const value = read({
      citations: range(0, 120, "search_results"),
      declaredSources: 120,
      searchRead: 120,
      panelRows: 120,
    });
    const at = new Date("2026-12-20T00:00:00Z");
    const body = (lease: WebLeasedTask) =>
      toSubmission({ nodeId: "web-mac", revision: "rev" }, lease, account, value, at, at);
    const submitted = appResultSubmissionSchema.parse(body(ruled));
    expect(submitted).toMatchObject({
      citationsDisplayed: 120,
      citationsOmitted: 20,
      citationsPartial: true,
    });
    expect(submitted.citations).toHaveLength(100);
    for (const old of [body(task), body({ ...task, citationRule: null })]) {
      expect(old).not.toHaveProperty("citationsDisplayed");
      expect(old).not.toHaveProperty("citationsOmitted");
      expect(old.citations[0]?.list).toBe("search_results");
    }
  });

  const collect = async (lease: WebLeasedTask, value: WebReadResult, deliver = true) => {
    const { existsSync, readFileSync, rmSync } = await import("node:fs");
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
    const reader = vi.spyOn(WEB_READERS, "doubao").mockResolvedValue(value);
    const reportFailure = vi.fn();
    if (!deliver)
      reportFailure.mockRejectedValueOnce(new AppControlPlaneError("unavailable", null, "X"));
    reportFailure.mockResolvedValue({});
    const submitResult = vi.fn().mockResolvedValue({ disposition: "accepted", sampleId: null });
    const node = new WebNode(
      {
        nodeId: "web-mac",
        revision: "rev",
        accounts: [account],
        maxBrowsers: 1,
        leaseSeconds: 300,
        pollMs: 1000,
        log: () => undefined,
      },
      { reportFailure, submitResult, reportSent: vi.fn().mockResolvedValue({}) } as never,
    );
    const signal = new AbortController().signal;
    await (node as unknown as { run: (...args: unknown[]) => Promise<void> }).run(
      account,
      task.bindingId,
      lease,
      signal,
    );
    reader.mockRestore();
    const file = `/tmp/web-node-test/spool/${task.id}-1.json`;
    return {
      reportFailure,
      submitResult,
      spool: () => (existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : null),
      flush: () => node.flushSpool(signal),
    };
  };
  const none = read({ citations: [], declaredSources: null, searchRead: 0, panelRows: 0 });
  const expected = {
    nodeId: "web-mac",
    bindingId: task.bindingId,
    failureCode: "citation_incomplete",
    phase: "post_send",
    sendState: "sent",
    sentAt: "2026-12-20T00:00:00.000Z",
    task: { taskId: task.id, leaseVersion: 1 },
    failureDetail: "no_citations",
    citationsDisplayed: 0,
    citationsUsable: 0,
  };

  it("reports an unqualified answer once instead of submitting it", async () => {
    const run = await collect(ruled, none);
    expect(run.submitResult).not.toHaveBeenCalled();
    expect(run.reportFailure.mock.calls.map(([body]) => body)).toEqual([expected]);
    expect(appFailureRequestSchema.safeParse(expected).success).toBe(true);
    expect(run.spool()).toBeNull();
  });

  it("keeps an undelivered report and sends the same one later", async () => {
    const run = await collect(ruled, none, false);
    expect(run.spool()).toMatchObject({ state: "failure", failure: expected });
    await run.flush();
    expect(run.reportFailure.mock.calls.map(([body]) => body)).toEqual([expected, expected]);
    expect(run.spool()).toBeNull();
  });

  it("still submits an answer without sources for a task without a rule", async () => {
    const run = await collect({ ...task, platformCode: "doubao" }, none);
    expect(run.reportFailure).not.toHaveBeenCalled();
    expect(run.submitResult.mock.calls[0]?.[0]).toMatchObject({ citationsStatus: "absent" });
    expect(run.spool()).toBeNull();
  });
});
