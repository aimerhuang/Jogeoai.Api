import { createHash } from "node:crypto";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  appFailureRequestSchema,
  appResultSubmissionSchema,
  type WebLeasedTask,
} from "@aivc/contracts";
import { AppControlPlaneError } from "../app-channel/control-plane.ts";
import type { WebReadResult } from "./readers.ts";

vi.mock("camoufox-js/dist/pkgman.js", () => ({ installedVerStr: () => "152.0.4-beta.30" }));
const captureAnswer = vi.hoisted(() => vi.fn().mockResolvedValue(null));
vi.mock("./answer-screenshot.ts", () => ({ captureAnswer }));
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
  WebSendError: class extends Error {
    constructor(readonly code: string) {
      super(code);
    }
  },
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
  it("keeps only body links even without a citation rule", () => {
    const body = submit(read());
    expect(body.citations.map((c) => [c.url, c.list])).toEqual([
      ["https://www.zy-cam.com/a", "inline"],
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
      list: "inline" as const,
    }));
    const { citations, truncated } = toSubmissionCitations(read({ citations: many }));
    expect([citations.length, truncated]).toEqual([100, true]);
    const body = submit(read({ citations: many, declaredSources: 140, searchRead: 140 }));
    expect(body.citationsPartial).toBe(true);
    expect(appResultSubmissionSchema.safeParse(body).success).toBe(true);
  });

  it.each([null, 5])("never builds an empty submission (headline %s)", (declaredSources) => {
    expect(() => submit(read({ citations: [], declaredSources, searchRead: 0 }))).toThrow(
      "web_citation_required",
    );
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
  type List = WebReadResult["citations"][number]["list"];
  const row = (n: number, list: List, url?: string | null) => ({
    title: list === "inline" ? null : `来源${n}`,
    site: "source.example",
    url: url === undefined ? `https://source.example/${n}` : url,
    list,
  });
  const range = (from: number, to: number, list: List) =>
    Array.from({ length: to - from }, (_, i) => row(from + i, list));
  // `declared`: what the page states; the panel rows are those read from it.
  const judge = (
    platform: WebLeasedTask["platformCode"],
    citations: WebReadResult["citations"],
    declared: number | null,
    over: Partial<WebReadResult> = {},
  ) => {
    const panel = citations.filter((c) => c.list !== "inline").length;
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
    const partialPanel = judge("doubao", range(0, 17, "search_results"), 29);
    expect(partialPanel).toMatchObject({ displayed: 17, usable: 17 });
    expect(partialPanel.cause).toBeUndefined();
  });

  const bodyOnly = ["deepseek", "kimi", "tencent_yuanbao", "qwen", "zhipu_qingyan"] as const;
  it.each(bodyOnly)("takes only inline citations of %s", (platform) => {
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
    const one = judge(platform, [row(2, "inline"), row(2, "inline"), ...panel], 99);
    expect(one).toMatchObject({ displayed: 1, usable: 1 });
    expect(one.citations).toHaveLength(1);
    expect(one.cause).toBeUndefined();
    expect(judge(platform, [row(2, "inline", null), ...panel], 99).cause).toBe(
      "citation_url_missing",
    );
  });

  it("counts Doubao's source panel as references", () => {
    const judged = judge("doubao", range(0, 4, "search_results"), 5);
    expect(judged).toMatchObject({ displayed: 4, usable: 4 });
    expect(judged.cause).toBeUndefined();
    expect(judged.citations.every((c) => c.list === "references")).toBe(true);
  });

  it("counts actual links, not title-only placeholders, panel repetitions or headline totals", () => {
    const panel = (usable: number, missing: number) => [
      ...range(0, usable, "search_results"),
      ...Array.from({ length: missing }, (_, i) => row(50 + i, "search_results", null)),
    ];
    expect(judge("doubao", panel(8, 2), 10).cause).toBeUndefined();
    const real = judge("doubao", panel(7, 3), 10);
    expect(real).toMatchObject({ displayed: 7, usable: 7 });
    expect(real.citations).toHaveLength(7);
    expect(real.cause).toBeUndefined();
    expect(
      judge("ernie", [{ ...row(0, "inline", null), title: null, site: null }], null),
    ).toMatchObject({ displayed: 0, usable: 0, cause: "citation_url_missing" });
    // An address too long to store, cited in the text and listed in the panel, is one source, in
    // the submitted rows as well: the control plane counts them again.
    const long = `https://long.example/${"x".repeat(800)}`;
    const both = judge(
      "doubao",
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
    // A repeated panel row never increases the link count.
    expect(judge("doubao", range(0, 7, "search_results"), 10, { panelRows: 14 })).toMatchObject({
      displayed: 7,
      usable: 7,
    });
    expect(judge("doubao", [], 6)).toMatchObject({
      displayed: 0,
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

  const collect = async (
    lease: WebLeasedTask,
    value: WebReadResult,
    deliver = true,
    submitResult = vi.fn().mockResolvedValue({ disposition: "accepted", sampleId: null }),
    uploadScreenshot = vi.fn(),
  ) => {
    const { existsSync, readFileSync, rmSync } = await import("node:fs");
    rmSync("/tmp/web-node-test", { recursive: true, force: true });
    const account = { platform: lease.platformCode, alias: `${lease.platformCode}-01` };
    const log = vi.fn();
    const reader = vi.spyOn(WEB_READERS, lease.platformCode).mockResolvedValue(value);
    const reportFailure = vi.fn();
    if (!deliver)
      reportFailure.mockRejectedValueOnce(new AppControlPlaneError("unavailable", null, "X"));
    reportFailure.mockResolvedValue({});
    const restart = () =>
      new WebNode(
        {
          nodeId: "web-mac",
          revision: "rev",
          accounts: [account],
          maxBrowsers: 1,
          leaseSeconds: 300,
          pollMs: 1000,
          log,
        },
        {
          reportFailure,
          submitResult,
          uploadScreenshot,
          reportSent: vi.fn().mockResolvedValue({}),
        } as never,
      );
    const node = restart();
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
      log,
      reportFailure,
      submitResult,
      spool: () => (existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : null),
      flush: () => node.flushSpool(signal),
      resume: () => restart().flushSpool(signal),
      png: file.replace(/\.json$/u, ".png"),
      unresolved: file.replace(/\.json$/u, ".unresolved.json"),
    };
  };
  const none = read({ citations: [], declaredSources: null, searchRead: 0, panelRows: 0 });
  it("submits the distinct 17 panel + 1 inline links even when Doubao says 27", async () => {
    const run = await collect(
      ruled,
      read({
        declaredSources: 27,
        panelRows: 17,
        searchRead: 17,
        inlineMarkers: 2,
        citations: [...range(16, 18, "inline"), ...range(0, 17, "search_results")],
      }),
    );
    expect(run.reportFailure).not.toHaveBeenCalled();
    expect(run.submitResult).toHaveBeenCalledTimes(1);
    const body = appResultSubmissionSchema.parse(run.submitResult.mock.calls[0]?.[0]);
    expect(body).toMatchObject({
      citationsDisplayed: 18,
      citationsOmitted: 0,
      citationsStatus: "read",
    });
    expect(body.citations).toHaveLength(18);
    expect(body.citationsPartial).toBeUndefined();
  });

  it("does not submit a headline or a title without a link", async () => {
    const run = await collect(
      ruled,
      read({
        declaredSources: 27,
        panelRows: 1,
        searchRead: 1,
        citations: [row(0, "search_results", null)],
      }),
    );
    expect(run.submitResult).not.toHaveBeenCalled();
    expect(run.reportFailure.mock.calls[0]?.[0]).toMatchObject({
      failureDetail: "citation_url_missing",
      citationsDisplayed: 0,
      citationsUsable: 0,
    });
  });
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
    captureAnswer.mockClear();
    const run = await collect(ruled, none);
    expect(captureAnswer).not.toHaveBeenCalled();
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

  it.each([...bodyOnly, "doubao", "ernie"] as const)(
    "rejects zero links on legacy %s leases without new count fields",
    async (platformCode) => {
      const run = await collect({ ...task, platformCode }, none);
      expect(run.submitResult).not.toHaveBeenCalled();
      const failure = appFailureRequestSchema.parse(run.reportFailure.mock.calls[0]?.[0]);
      expect(failure).toMatchObject({
        failureCode: "citation_incomplete",
        failureDetail: "citation_url_missing",
      });
      expect(failure).not.toHaveProperty("citationsDisplayed");
      expect(failure).not.toHaveProperty("citationsUsable");
    },
  );

  it.each([null, rule])(
    "refuses a panel-only answer and accepts one inline link (rule %j)",
    async (citationRule) => {
      const lease = { ...task, platformCode: "qwen" as const, citationRule };
      const panelOnly = await collect(lease, read({ citations: range(0, 20, "search_results") }));
      expect(panelOnly.submitResult).not.toHaveBeenCalled();
      expect(panelOnly.reportFailure).toHaveBeenCalledOnce();
      const answer = await collect(lease, read());
      expect(answer.reportFailure).not.toHaveBeenCalled();
      expect(answer.submitResult).toHaveBeenCalledOnce();
      const body = appResultSubmissionSchema.parse(answer.submitResult.mock.calls[0]?.[0]);
      expect(body.citations).toHaveLength(1);
      expect(body.citations[0]?.list).toBe("inline");
      expect(body.citationsDisplayed).toBe(citationRule ? 1 : undefined);
    },
  );

  it.each([
    ["ernie", null],
    ["ernie", rule],
  ] as const)(
    "%s accepts references, deduplicates inline links and rejects searches (rule %j)",
    async (platformCode, citationRule) => {
      const lease = { ...task, platformCode, citationRule };
      const search = await collect(lease, read({ citations: range(0, 5, "search_results") }));
      expect(search.submitResult).not.toHaveBeenCalled();
      expect(search.reportFailure).toHaveBeenCalledOnce();
      const panelOnly = await collect(
        lease,
        read({ citations: range(0, 2, "references"), inlineMarkers: 0 }),
      );
      expect(panelOnly.reportFailure).not.toHaveBeenCalled();
      expect(panelOnly.submitResult).toHaveBeenCalledOnce();
      const panelBody = appResultSubmissionSchema.parse(panelOnly.submitResult.mock.calls[0]?.[0]);
      const label = citationRule ? "references" : "search_results";
      expect(panelBody.citations.map((item) => item.list)).toEqual([label, label]);
      expect(panelBody.citationsDisplayed).toBe(citationRule ? 2 : undefined);

      const answer = await collect(
        lease,
        read({
          citations: [row(0, "inline"), ...range(0, 2, "references"), row(2, "search_results")],
        }),
      );
      expect(answer.reportFailure).not.toHaveBeenCalled();
      expect(answer.submitResult).toHaveBeenCalledOnce();
      const body = appResultSubmissionSchema.parse(answer.submitResult.mock.calls[0]?.[0]);
      expect(body.citations).toHaveLength(2);
      expect(body.citations[0]?.list).toBe("inline");
      expect(body.citations[1]?.list).toBe(label);
      expect(body.citationsDisplayed).toBe(citationRule ? 2 : undefined);
    },
  );

  it.each(["ernie"] as const)(
    "still enforces the usable link threshold on %s reference cards",
    (platform) => {
      const long = row(5, "references", `https://source.example/${"x".repeat(800)}`);
      expect(judge(platform, [...range(0, 3, "references"), long], 4).cause).toBeDefined();
      expect(judge(platform, [...range(0, 4, "references"), long], 5).cause).toBeUndefined();
    },
  );

  describe("answer screenshot delivery", () => {
    const linked = read();
    const lease = { ...task, platformCode: "doubao" as const };
    const png = Buffer.from("synthetic screenshot bytes");
    const sha256 = createHash("sha256").update(png).digest("hex");
    afterEach(() => vi.useRealTimers());

    it("logs the skip reason and binding without dropping the accepted answer", async () => {
      captureAnswer.mockImplementationOnce((_page, _platform, _question, _answer, skip) => {
        skip("content_overflow");
        return null;
      });
      const run = await collect(lease, linked);
      expect(run.log).toHaveBeenCalledWith("web_screenshot_skipped", {
        taskId: lease.id,
        alias: "doubao-01",
        reason: "content_overflow",
      });
      expect(run.submitResult).toHaveBeenCalledTimes(1);
      expect(run.submitResult.mock.calls[0]?.[0].screenshotSha256).toBeNull();
    });
    it("replays the original result, then retries only the declared file after a restart", async () => {
      vi.useFakeTimers({ toFake: ["Date"] });
      captureAnswer.mockClear().mockResolvedValueOnce(png);
      const submit = vi
        .fn()
        .mockRejectedValueOnce(new AppControlPlaneError("unavailable"))
        .mockResolvedValue({ disposition: "duplicate", sampleId: task.checkId });
      const put = vi
        .fn()
        .mockRejectedValueOnce(new AppControlPlaneError("rejected", 429, null, 90_000))
        .mockResolvedValue({ disposition: "duplicate" });
      const run = await collect(lease, linked, true, submit, put);
      expect(captureAnswer).toHaveBeenCalledWith(
        expect.anything(),
        "doubao",
        lease.questionText,
        linked.answerText,
        expect.any(Function),
      );
      expect(run.spool().result.screenshotSha256).toBe(sha256);
      expect(readFileSync(run.png)).toEqual(png);
      expect(put).not.toHaveBeenCalled();
      await run.resume();
      await vi.waitFor(() =>
        expect(run.spool()).toMatchObject({ state: "screenshot", attempts: 1, sha256 }),
      );
      expect(JSON.stringify(run.spool())).not.toContain(linked.answerText);
      expect(submit.mock.calls[1]?.[0]).toEqual(submit.mock.calls[0]?.[0]);
      vi.setSystemTime(Date.now() + 60_000);
      await run.resume();
      expect(put).toHaveBeenCalledTimes(1);
      vi.setSystemTime(Date.now() + 30_000);
      await run.resume();
      await vi.waitFor(() => expect(run.spool()).toBeNull());
      expect(existsSync(run.png)).toBe(false);
      expect(put.mock.calls.map(([body]) => body)).toEqual(
        Array(2).fill({ taskId: task.id, leaseVersion: 1, sha256, content: png }),
      );
      expect(submit).toHaveBeenCalledTimes(2);
      expect(captureAnswer).toHaveBeenCalledTimes(1);
    });

    it.each(["duplicate", "stale"])(
      "drops %s without a sample and never uploads",
      async (disposition) => {
        captureAnswer.mockResolvedValueOnce(png);
        const put = vi.fn();
        const run = await collect(
          lease,
          linked,
          true,
          vi.fn().mockResolvedValue({ disposition, sampleId: null }),
          put,
        );
        expect(run.spool()).toBeNull();
        expect(existsSync(run.png)).toBe(false);
        expect(put).not.toHaveBeenCalled();
      },
    );

    it("does not send changed bytes or resubmit a delivered answer", async () => {
      vi.useFakeTimers({ toFake: ["Date"] });
      captureAnswer.mockResolvedValueOnce(png);
      const put = vi.fn().mockRejectedValue(new AppControlPlaneError("unavailable"));
      const run = await collect(lease, linked, true, undefined, put);
      await vi.waitFor(() => expect(run.spool()?.attempts).toBe(1));
      writeFileSync(run.png, "changed");
      vi.setSystemTime(Date.now() + 35_000);
      await run.resume();
      await vi.waitFor(() => expect(existsSync(run.unresolved)).toBe(true));
      await run.resume();
      expect(put).toHaveBeenCalledTimes(1);
      expect(run.submitResult).toHaveBeenCalledTimes(1);
    });
  });
});

describe("web node account gating", () => {
  function nodeFor(
    reportBindings: ReturnType<typeof vi.fn>,
    leaseWeb: ReturnType<typeof vi.fn>,
    reportFailure = vi.fn(),
  ) {
    return new WebNode(
      {
        nodeId: "web-test",
        revision: "test",
        accounts: [{ platform: "qwen", alias: "qwen-01" }],
        maxBrowsers: 1,
        leaseSeconds: 300,
        pollMs: 15000,
        log: () => undefined,
      },
      { reportBindings, leaseWeb, reportFailure } as never,
    );
  }
  const binding = { deviceId: "qwen-01", bindingId: task.bindingId, status: "active" };
  const signal = new AbortController().signal;
  it("never opens an account for a different platform or binding", async () => {
    const report = vi.fn().mockResolvedValue({ bindings: [binding], rejected: [] });
    const lease = vi
      .fn()
      .mockResolvedValueOnce({ task })
      .mockResolvedValueOnce({ task: { ...task, platformCode: "qwen", bindingId: "other" } });
    const node = nodeFor(report, lease);
    const run = vi.spyOn(node as never, "run" as never).mockResolvedValue(undefined);
    await node.reportBindings(signal);
    await node.tick(signal);
    await node.tick(signal);
    expect(lease).toHaveBeenCalledTimes(2);
    expect(run).not.toHaveBeenCalled();
  });

  it("does not use a stale binding after the server stops the account", async () => {
    const report = vi
      .fn()
      .mockResolvedValueOnce({ bindings: [binding], rejected: [] })
      .mockResolvedValueOnce({ bindings: [{ ...binding, status: "stopped" }], rejected: [] });
    const lease = vi.fn();
    const node = nodeFor(report, lease);
    expect(await node.reportBindings(signal)).toEqual(["qwen-01"]);
    expect(report.mock.calls[0]?.[0].bindings[0]).toMatchObject({
      platformCode: "qwen",
      channel: "web",
    });
    expect(await node.reportBindings(signal)).toEqual([]);
    await node.tick(signal);
    expect(lease).not.toHaveBeenCalled();
  });
  it.each(["login_required", "challenge_required"] as const)(
    "pauses on %s before sending and does not ask for another task",
    async (code) => {
      const browser = await import("./browser.ts");
      const session = await import("./session.ts");
      const close = vi.fn().mockResolvedValue(undefined);
      vi.mocked(browser.openAccount).mockResolvedValueOnce({
        context: { pages: () => [{}], close },
      } as never);
      const prepare = vi
        .spyOn(session, "prepareQuestion")
        .mockRejectedValueOnce(new session.WebSendError(code));
      try {
        const report = vi.fn().mockResolvedValue({ bindings: [binding], rejected: [] });
        const lease = vi.fn().mockResolvedValue({
          task: { ...task, platformCode: "qwen", platformEntryCode: "qwen.consumer_web" },
        });
        const failure = vi.fn().mockResolvedValue({});
        const node = nodeFor(report, lease, failure);
        await node.reportBindings(signal);
        await node.tick(signal);
        await vi.waitFor(() => expect(close).toHaveBeenCalledOnce());
        expect(failure.mock.calls[0]?.[0]).toMatchObject({
          failureCode: code,
          phase: "pre_send",
          sendState: "not_sent",
        });
        await node.tick(signal);
        expect(lease).toHaveBeenCalledOnce();
      } finally {
        prepare.mockRestore();
      }
    },
  );
});

describe("web node watchdog", () => {
  const signal = new AbortController().signal;
  const receipt = `/tmp/web-node-test/spool/${task.id}-73.json`;
  afterEach(async () => {
    vi.useRealTimers();
    (await import("node:fs")).rmSync(receipt, { force: true });
  });
  async function start(heartbeat: ReturnType<typeof vi.fn>, hangClose = false) {
    const browser = await import("./browser.ts");
    const close = vi.fn(async () => {
      if (hangClose) await new Promise<void>(() => {});
    });
    vi.mocked(browser.openAccount).mockResolvedValueOnce({
      context: { pages: () => [{}], close },
    } as never);
    const accounts = [
      { platform: "deepseek", alias: "one" },
      { platform: "ernie", alias: "two" },
    ] as const;
    const reportBindings = vi.fn().mockResolvedValue({
      bindings: accounts.map(({ alias }) => ({
        deviceId: alias,
        bindingId: alias === "one" ? task.bindingId : "second",
        status: "active",
      })),
      rejected: [],
    });
    const leaseWeb = vi
      .fn()
      .mockResolvedValueOnce({ task: { ...task, leaseVersion: 73 } })
      .mockResolvedValue({ task: null });
    const reportFailure = vi.fn().mockResolvedValue({});
    const log = vi.fn();
    const node = new WebNode(
      {
        accounts: [...accounts],
        maxBrowsers: 1,
        leaseSeconds: 300,
        pollMs: 15000,
        nodeId: "web-test",
        revision: "test",
        log,
      },
      { reportBindings, leaseWeb, heartbeat, reportFailure } as never,
    );
    vi.useFakeTimers();
    await node.reportBindings(signal);
    await node.tick(signal);
    await vi.advanceTimersByTimeAsync(0);
    return { node, log, close, leaseWeb, reportFailure };
  }

  it("releases the slot for Wenxin even if preparation and browser close both hang", async () => {
    const session = await import("./session.ts");
    vi.spyOn(session, "prepareQuestion").mockImplementationOnce(() => new Promise(() => {}));
    const { node, leaseWeb, reportFailure, close } = await start(
      vi.fn().mockResolvedValue({}),
      true,
    );
    await vi.advanceTimersByTimeAsync(130_001);
    expect(close).toHaveBeenCalledOnce();
    expect(reportFailure.mock.calls[0]?.[0]).toMatchObject({
      phase: "pre_send",
      sendState: "not_sent",
      failureCode: "collection_timeout",
    });
    expect(appFailureRequestSchema.safeParse(reportFailure.mock.calls[0]?.[0]).success).toBe(true);
    await node.tick(signal);
    expect(leaseWeb.mock.calls.map(([q]) => q.bindingId)).toEqual([task.bindingId, "second"]);
  });
  it("cancels a late send callback immediately on a stale lease", async () => {
    let late!: (at: Date) => Promise<void>;
    sendAndSettle.mockImplementationOnce(async (_, before) => {
      late = before;
      return new Promise(() => {});
    });
    const { close, reportFailure } = await start(
      vi.fn().mockRejectedValue(new AppControlPlaneError("stale", 409)),
    );
    await vi.advanceTimersByTimeAsync(60_001);
    expect(close).toHaveBeenCalledOnce();
    await expect(late(new Date())).rejects.toBe("lease_lost");
    expect(reportFailure).not.toHaveBeenCalled();
    expect(existsSync(receipt)).toBe(false);
  });
  it("checks wall time before Enter when the desktop resumed before its timers", async () => {
    let late!: (at: Date) => Promise<void>;
    sendAndSettle.mockImplementationOnce(async (_, before) => {
      late = before;
      return new Promise(() => {});
    });
    const { close, reportFailure } = await start(vi.fn().mockResolvedValue({}));
    vi.setSystemTime(Date.now() + 600_000);
    await expect(late(new Date())).rejects.toBe("prepare_timeout");
    await vi.advanceTimersByTimeAsync(0);
    expect(close).toHaveBeenCalledOnce();
    expect(reportFailure.mock.calls[0]?.[0]).toMatchObject({ sendState: "not_sent" });
    expect(existsSync(receipt)).toBe(false);
  });
  it("closes a late browser launch without sending after the slot is released", async () => {
    const browser = await import("./browser.ts");
    let release!: (opened: Awaited<ReturnType<typeof browser.openAccount>>) => void;
    vi.mocked(browser.openAccount).mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          release = resolve;
        }),
    );
    const { node, leaseWeb } = await start(vi.fn().mockResolvedValue({}));
    await vi.advanceTimersByTimeAsync(120_001);
    await node.tick(signal);
    expect(leaseWeb.mock.calls.map(([body]) => body.bindingId)).toEqual([task.bindingId, "second"]);
    const close = vi.fn().mockResolvedValue(undefined);
    release({ context: { close } } as never);
    await vi.advanceTimersByTimeAsync(0);
    expect(close).toHaveBeenCalledOnce();
    expect(existsSync(receipt)).toBe(false);
    vi.mocked(browser.openAccount).mockReset();
  });
  it.each([true, false])(
    "keeps the send receipt on heartbeat loss or answer timeout (renewing: %s)",
    async (renewing) => {
      sendAndSettle.mockImplementationOnce(async (_, before) => {
        await before(new Date());
        return new Promise(() => {});
      });
      const heartbeat = vi
        .fn()
        .mockRejectedValue(new Error("offline"))
        .mockRejectedValueOnce(new Error("offline"))
        .mockResolvedValueOnce({});
      if (renewing) heartbeat.mockResolvedValue({});
      const { node, close, log, reportFailure } = await start(heartbeat);
      await vi.advanceTimersByTimeAsync(299_999);
      expect(close).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(renewing ? 120_002 : 2);
      expect(close).toHaveBeenCalledOnce();
      expect(log).toHaveBeenCalledWith("task_watchdog", {
        alias: "one",
        reason: renewing ? "answer_timeout" : "heartbeat_timeout",
      });
      expect(reportFailure).not.toHaveBeenCalled();
      expect(existsSync(receipt)).toBe(true);
      await node.flushSpool(signal);
      expect(reportFailure.mock.calls[0]?.[0]).toMatchObject({
        phase: "post_send",
        sendState: "unknown",
      });
    },
  );
});

describe("web node parallel dispatch", () => {
  const signal = new AbortController().signal;
  const accounts = [
    { platform: "deepseek" as const, alias: "deepseek-01" },
    { platform: "qwen" as const, alias: "qwen-01" },
    { platform: "kimi" as const, alias: "kimi-01" },
  ];
  const bindings = accounts.map((account, index) => ({
    deviceId: account.alias,
    bindingId: `88888888-8888-4888-8888-88888888888${index + 1}`,
    status: "active" as const,
  }));

  function makeNode(leaseWeb: ReturnType<typeof vi.fn>, log = vi.fn(), maxBrowsers = 2) {
    const reportBindings = vi.fn().mockResolvedValue({ bindings, rejected: [] });
    const node = new WebNode(
      {
        nodeId: "web-parallel-test",
        revision: "test",
        accounts,
        maxBrowsers,
        leaseSeconds: 300,
        pollMs: 15_000,
        log,
      },
      { reportBindings, leaseWeb } as never,
    );
    return { node, reportBindings, log };
  }

  it("reaches Wenxin and backup platforms after idle or failed primary leases", async () => {
    const platforms = [
      "zhipu_qingyan",
      "qwen",
      "kimi",
      "doubao",
      "ernie",
      "tencent_yuanbao",
      "deepseek",
    ] as const;
    const pool = platforms.map((platform) => ({ platform, alias: `${platform}-01` }));
    const reportBindings = vi.fn().mockResolvedValue({
      bindings: pool.map(({ alias, platform }) => ({
        deviceId: alias,
        bindingId: platform,
        status: "active",
      })),
      rejected: [],
    });
    const leaseWeb = vi.fn(async ({ bindingId }: { bindingId: string }) => {
      if (bindingId === "kimi") throw new Error("temporary failure");
      return {
        task:
          bindingId === "ernie" || bindingId === "tencent_yuanbao"
            ? { ...task, platformCode: bindingId, bindingId }
            : null,
      };
    });
    const node = new WebNode(
      {
        nodeId: "test",
        revision: "test",
        accounts: pool,
        maxBrowsers: 2,
        leaseSeconds: 300,
        pollMs: 15000,
        log: vi.fn(),
      },
      { reportBindings, leaseWeb } as never,
    );
    await node.reportBindings(signal);
    const run = vi.spyOn(node as never, "run" as never).mockResolvedValue(undefined);
    await node.tick(signal);
    expect(leaseWeb.mock.calls.map(([request]) => request.bindingId)).toEqual([
      "qwen",
      "kimi",
      "doubao",
      "ernie",
      "deepseek",
      "zhipu_qingyan",
      "tencent_yuanbao",
    ]);
    expect(run.mock.calls.map(([, id]) => id)).toEqual(["ernie", "tencent_yuanbao"]);
  });

  it("resumes a full sweep across ticks so a busy primary cannot starve a backup", async () => {
    const pool = [
      { platform: "zhipu_qingyan" as const, alias: "backup" },
      { platform: "deepseek" as const, alias: "first" },
      { platform: "deepseek" as const, alias: "second" },
    ];
    const reportBindings = vi.fn().mockResolvedValue({
      bindings: pool.map(({ alias }) => ({ deviceId: alias, bindingId: alias, status: "active" })),
      rejected: [],
    });
    const leaseWeb = vi.fn(async ({ bindingId }: { bindingId: string }) => ({
      task: { ...task, bindingId, platformCode: pool.find((a) => a.alias === bindingId)!.platform },
    }));
    const node = new WebNode(
      {
        nodeId: "test",
        revision: "test",
        accounts: pool,
        maxBrowsers: 1,
        leaseSeconds: 300,
        pollMs: 15000,
        log: vi.fn(),
      },
      { reportBindings, leaseWeb } as never,
    );
    await node.reportBindings(signal);
    vi.spyOn(node as never, "run" as never).mockResolvedValue(undefined);
    for (let i = 0; i < 4; i++) await node.tick(signal);
    expect(leaseWeb.mock.calls.map(([request]) => request.bindingId)).toEqual([
      "first",
      "second",
      "backup",
      "first",
    ]);
  });

  it("leases all available bindings in parallel and keeps tenant tasks isolated", async () => {
    let release!: () => void;
    const leasesReleased = new Promise<void>((resolve) => {
      release = resolve;
    });
    const tenantByAlias = new Map([
      ["deepseek-01", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"],
      ["qwen-01", "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"],
      ["kimi-01", "cccccccc-cccc-4ccc-8ccc-cccccccccccc"],
    ]);
    const lease = vi.fn(async (request: { bindingId: string }) => {
      await leasesReleased;
      const binding = bindings.find((item) => item.bindingId === request.bindingId);
      const alias = binding?.deviceId ?? "unknown";
      const base = accounts.find((item) => item.alias === alias) ?? accounts[0]!;
      return {
        task: {
          ...task,
          id: `${alias.slice(0, 8)}-1111-4111-8111-111111111111`,
          tenantId: tenantByAlias.get(alias),
          platformCode: base.platform,
          bindingId: request.bindingId,
        },
      };
    });
    const { node } = makeNode(lease);
    await node.reportBindings(signal);
    const run = vi.spyOn(node as never, "run" as never).mockResolvedValue(undefined);

    const ticking = node.tick(signal);
    await vi.waitFor(() => expect(lease).toHaveBeenCalledTimes(2));
    expect(new Set(lease.mock.calls.map(([request]) => request.bindingId))).toEqual(
      new Set(bindings.slice(0, 2).map((binding) => binding.bindingId)),
    );
    // maxBrowsers=2 means the third platform remains for a later round.
    expect(lease).not.toHaveBeenCalledWith(
      expect.objectContaining({ bindingId: bindings[2]!.bindingId }),
    );

    release();
    await ticking;
    expect(run).toHaveBeenCalledTimes(2);
    expect(
      new Set(run.mock.calls.map(([, , leasedTask]) => (leasedTask as WebLeasedTask).tenantId)),
    ).toEqual(new Set([tenantByAlias.get("deepseek-01"), tenantByAlias.get("qwen-01")]));
  });

  it("does not duplicate accounts across overlapping ticks and one failed lease does not block another", async () => {
    const log = vi.fn();
    let releaseFailure!: () => void;
    const failureGate = new Promise<void>((resolve) => {
      releaseFailure = resolve;
    });
    let releaseRun!: () => void;
    const runGate = new Promise<void>((resolve) => {
      releaseRun = resolve;
    });
    const lease = vi.fn(async (request: { bindingId: string }) => {
      if (request.bindingId === bindings[0]!.bindingId) {
        await failureGate;
        throw new Error("temporary control-plane failure");
      }
      const platformCode = request.bindingId === bindings[1]!.bindingId ? "qwen" : "kimi";
      return { task: { ...task, platformCode, bindingId: request.bindingId } };
    });
    const { node } = makeNode(lease, log, 3);
    await node.reportBindings(signal);
    const run = vi.spyOn(node as never, "run" as never).mockImplementation(() => runGate);

    const firstTick = node.tick(signal);
    const secondTick = node.tick(signal);
    await vi.waitFor(() => expect(lease).toHaveBeenCalledTimes(3));
    // Both slots are reserved by the first tick, so the overlapping tick cannot re-lease them.
    await secondTick;
    expect(lease).toHaveBeenCalledTimes(3);

    releaseFailure();
    await Promise.all([firstTick, secondTick]);
    expect(new Set(lease.mock.calls.map(([request]) => request.bindingId)).size).toBe(3);
    expect(run).toHaveBeenCalledTimes(2);
    expect(log).toHaveBeenCalledWith(
      "lease_failed",
      expect.objectContaining({ alias: "deepseek-01" }),
    );
    releaseRun();
  });

  it("counts slow leases against the browser limit before they return", async () => {
    let releaseSecondLease!: () => void;
    const secondLeaseGate = new Promise<void>((resolve) => {
      releaseSecondLease = resolve;
    });
    let releaseRun!: () => void;
    const runGate = new Promise<void>((resolve) => {
      releaseRun = resolve;
    });
    const lease = vi.fn(async (request: { bindingId: string }) => {
      if (request.bindingId === bindings[1]!.bindingId) await secondLeaseGate;
      const platformCode = request.bindingId === bindings[1]!.bindingId ? "qwen" : "deepseek";
      return { task: { ...task, platformCode, bindingId: request.bindingId } };
    });
    const { node } = makeNode(lease, vi.fn(), 2);
    await node.reportBindings(signal);
    const run = vi.spyOn(node as never, "run" as never).mockImplementation(() => runGate);

    const firstTick = node.tick(signal);
    await vi.waitFor(() => expect(lease).toHaveBeenCalledTimes(2));
    // Account 1 is already running and account 2 is still leasing; account 3 must wait.
    await node.tick(signal);
    expect(lease).toHaveBeenCalledTimes(2);

    releaseSecondLease();
    await firstTick;
    expect(run).toHaveBeenCalledTimes(2);
    releaseRun();
  });
});
