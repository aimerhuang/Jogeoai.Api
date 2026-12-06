import { mkdtemp, readFile, rm, copyFile, readdir } from "node:fs/promises";
import { existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID, randomBytes } from "node:crypto";
import { chromium, type Browser, type BrowserContext, type Page } from "playwright";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { lockDevice } from "../device-foreground.ts";
import { WebApi } from "./api.ts";
import {
  contractSchema,
  hash,
  sites,
  verifyContract,
  verifyLease,
  type Config,
  type Lease,
} from "./contracts.ts";
import { Journal, type State } from "./journal.ts";
import { LocalDiagnostics } from "./diagnostics.ts";
import { deliveryBody, resultHash, upload, verifyReceipt } from "./receipt.ts";
import { runLease, conversationHash } from "./node.ts";
import { composerText, prepare, readAnswer, waitForReadyPage } from "./page.ts";
import { ownedTarget } from "./device.ts";

const c = contractSchema.parse({
  platformCode: "kimi",
  version: "synthetic-v1",
  reviewedAt: new Date().toISOString(),
  browserVersion: "9",
  selectors: {
    signedIn: ".account",
    login: ".gate",
    challenge: ".challenge",
    rateLimited: ".limit",
    mode: ".mode",
    composer: "textarea",
    send: "button",
    user: ".user",
    assistant: ".assistant",
    body: ".body",
    complete: ".done",
    generating: ".stream",
    sourceCount: ".count",
    sourceCountAttribute: "aria-label",
    sourceRows: ".row",
    sourceUrlAttribute: "data-url",
  },
});
const b = {
  bindingId: randomUUID(),
  tenantId: randomUUID(),
  siteId: randomUUID(),
  platformCode: c.platformCode,
  contract: "synthetic",
};
const d = {
  deviceId: "emulator-a",
  browserPackage: "com.android.browser" as const,
  index: 0,
  instanceUuid: randomUUID(),
  bindings: [b],
};
const config: Config = {
  api: "http://localhost/",
  nodeId: "synthetic",
  adb: "unused",
  ldconsole: "unused",
  vmRoot: "unused",
  spool: "unused",
  devices: [d],
};
function task(): Lease {
  const future = new Date(Date.now() + 60_000).toISOString();
  return {
    taskId: randomUUID(),
    runId: randomUUID(),
    checkId: randomUUID(),
    tenantId: b.tenantId,
    siteId: b.siteId,
    promptId: randomUUID(),
    promptVersionId: randomUUID(),
    promptText: "合成示例",
    promptSha256: hash("合成示例"),
    platformCode: b.platformCode,
    entryCode: "kimi.consumer_web",
    bindingId: b.bindingId,
    deviceId: d.deviceId,
    browserPackage: d.browserPackage,
    contractVersion: c.version,
    leaseVersion: 1,
    leaseUntil: future,
    queueDeadlineAt: future,
    executionDeadlineAt: future,
    recoveryOnly: false,
  };
}
const state = (t = task()): State => ({
  nodeId: config.nodeId,
  task: t,
  targetId: "prior-target",
  sent: false,
  intent: true,
  idempotencyKey: randomUUID(),
});
const entry = sites.kimi;
const chat = entry + "chat/fixture-1234567890";
const testAnswer: NonNullable<State["answer"]> = {
  answerText: "中文回答",
  sourceStatus: "complete",
  reportedCitationCount: 2,
  citations: [
    { url: "https://example.com", title: "甲" },
    { url: "https://example.org", title: "乙" },
  ],
  searchQueries: ["词"],
};
const fixedHash = "71e6a597bf71faeacc716dc96032fb8c300077ef5bbf89f866637282b564ec8c";
let spool: string, journal: Journal, key: Buffer;
beforeEach(async () => {
  spool = await mkdtemp(join(tmpdir(), "android-web-test-"));
  key = randomBytes(32);
  journal = new Journal(spool, key, config.nodeId);
});
afterEach(async () => {
  await rm(spool, { recursive: true, force: true });
});

it("checks device, scope, prompt snapshot, contract age and lease duration", () => {
  const t = task();
  verifyLease(t, d, b, c);
  for (const diff of [
    { bindingId: randomUUID() },
    { siteId: randomUUID() },
    { tenantId: randomUUID() },
    { deviceId: "another" },
    { promptText: "changed" },
    { entryCode: "kimi.consumer_app" },
    { leaseUntil: new Date(1).toISOString() },
  ]) {
    expect(() => verifyLease({ ...t, ...diff }, d, b, c)).toThrow("lease_mismatch");
  }
  expect(() => verifyContract(c, b, "8")).toThrow("contract_invalid");
  expect(() => verifyContract(c, b, "9", Date.parse(c.reviewedAt) + 8 * 86400_000)).toThrow(
    "contract_invalid",
  );
});
it("retains pending evidence on transport failure, then archives the same ciphertext after confirmed review", async () => {
  const s = state();
  s.answer = testAnswer;
  await journal.put(s);
  const api = new WebApi(config, "fake-key");
  const submit = vi.spyOn(api, "task").mockRejectedValueOnce(new Error("node_request_failed"));
  const file = join(spool, s.task.bindingId + ".web.enc");
  const before = await readFile(file);
  await expect(upload(api, s, journal)).rejects.toThrow("node_request_failed");
  expect(await readFile(file)).toEqual(before);
  submit.mockResolvedValueOnce({}).mockResolvedValueOnce({ disposition: "accepted" });
  await expect(upload(api, s, journal)).rejects.toThrow("receipt_unverified");
  expect(await readFile(file)).toEqual(before);
  submit
    .mockResolvedValueOnce({})
    .mockResolvedValueOnce({ disposition: "duplicate", resultDisposition: "review_required" });
  await upload(api, s, journal);
  expect(await journal.read(s.task.bindingId)).toBeUndefined();
  expect(
    await readFile(
      join(spool, "review", `${s.task.bindingId}.${s.task.taskId}.${s.task.leaseVersion}.web.enc`),
    ),
  ).toEqual(before);
});
it("binds AES-GCM records to node and binding and keeps the original result key", async () => {
  const s = state();
  s.answer = testAnswer;
  s.clicked = true;
  await journal.put(s);
  expect(await journal.read(b.bindingId)).toEqual(s);
  const file = join(spool, b.bindingId + ".web.enc");
  expect(await readFile(file, "utf8")).not.toContain(testAnswer.answerText);
  await expect(new Journal(spool, key, "other").read(b.bindingId)).rejects.toThrow();
  const other = randomUUID();
  await copyFile(file, join(spool, other + ".web.enc"));
  await expect(journal.read(other)).rejects.toThrow();
});
it("verifies cross-language receipt vector and the original disposition on duplicates", () => {
  expect(resultHash(deliveryBody(testAnswer))).toBe(fixedHash);
  const s = state(),
    r = {
      disposition: "accepted",
      originalDisposition: "accepted",
      resultHash: fixedHash,
      idempotencyKey: s.idempotencyKey,
      checkId: s.task.checkId,
    };
  expect(verifyReceipt(r, s, fixedHash)).toBe("accepted");
  expect(verifyReceipt({ ...r, disposition: "duplicate" }, s, fixedHash)).toBe("accepted");
  expect(
    verifyReceipt(
      { ...r, disposition: "duplicate", originalDisposition: "stale", checkId: null },
      s,
      fixedHash,
    ),
  ).toBe("stale");
  for (const change of [
    { checkId: randomUUID() },
    { originalDisposition: "stale" },
    { idempotencyKey: "wrong" },
    { resultHash: "0".repeat(64) },
  ])
    expect(() => verifyReceipt({ ...r, ...change }, s, fixedHash)).toThrow("receipt_unverified");
});
it("excludes a second foreground owner while allowing another device", async () => {
  const serial = randomUUID(),
    a = await lockDevice(serial),
    other = await lockDevice(randomUUID());
  try {
    expect(a).toBeTypeOf("function");
    expect(other).toBeTypeOf("function");
    expect(await lockDevice(serial)).toBeUndefined();
  } finally {
    await a?.();
    await other?.();
  }
});
it("requires a distinct same-origin conversation path for restart recovery", () => {
  for (const url of [
    entry,
    entry + "?account=123456789012",
    entry + "login",
    "https://example.com/chat/fixture-1234567890",
  ])
    expect(conversationHash(url, entry, hash(entry))).toBeUndefined();
  expect(conversationHash(chat, entry, hash(chat))).toBeUndefined();
  expect(conversationHash(chat, entry, hash(entry))).toBe(hash(chat));
});

const edge = "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const executablePath = existsSync(chromium.executablePath()) ? chromium.executablePath() : edge;
describe.skipIf(!existsSync(executablePath))("synthetic mobile page and at-most-once flow", () => {
  let browser: Browser, context: BrowserContext, page: Page;
  let documentHtml: string;
  const shell =
    "<span class=account>account</span><span class=mode>mode</span><textarea></textarea><button>send</button>";
  const response =
    '<div class=user>合成示例</div><div class=assistant><div class=body>独立完整回答</div><span class=done>done</span><span class=count aria-label="2 references">refs</span><a class=row data-url="https://example.org/">Title</a><span class=row>missing URL</span></div>';
  beforeAll(async () => {
    browser = await chromium.launch({ executablePath, headless: true });
  });
  afterAll(async () => {
    await browser?.close();
  });
  beforeEach(async () => {
    context = await browser.newContext();
    documentHtml = shell;
    await context.route("**/*", (route) =>
      route.fulfill({ contentType: "text/html; charset=utf-8", body: documentHtml }),
    );
    page = await context.newPage();
    await page.goto(entry);
  });
  afterEach(async () => {
    await context?.close();
  });
  it("preserves the raw editor text, including Slate blank paragraphs and trailing spaces", async () => {
    await page.setContent(
      "<div id=p contenteditable=true><p><br></p></div><div id=s contenteditable=true data-slate-editor=true><p data-slate-node=element><span data-slate-placeholder=true contenteditable=false>placeholder</span><span data-slate-zero-width=n>&#xfeff;</span></p></div>",
    );
    expect(await composerText(page.locator("#p"), "plain", true)).toBe("");
    await page.locator("#p").evaluate((el) => {
      el.textContent = "  ";
    });
    expect(await composerText(page.locator("#p"), "plain", true)).toBe("  ");
    expect(await composerText(page.locator("#s"), "slate")).toBe("");
    await page.locator("#s").evaluate((el) => {
      el.innerHTML =
        "<p data-slate-node=element><span data-slate-string>  甲</span></p><p data-slate-node=element><span data-slate-zero-width=n>&#xfeff;</span></p><p data-slate-node=element><span data-slate-string>乙 </span></p>";
    });
    expect(await composerText(page.locator("#s"), "slate")).toBe("  甲\n\n乙 ");
  });
  it("stops on a visible login or challenge while the signed-in marker is hydrating", async () => {
    for (const [marker, code] of [
      ["gate", "login_required"],
      ["challenge", "challenge_required"],
    ]) {
      await page.setContent('<div class="' + marker + '">gate</div>');
      await expect(waitForReadyPage(page, c)).rejects.toThrow(code);
    }
    await page.setContent(shell + response);
    await expect(prepare(page, c, "another")).rejects.toThrow("contract_invalid");
  });
  function runtime(t: Lease, diagnostics?: LocalDiagnostics) {
    const api = new WebApi(config, "fake-key"),
      events: string[] = [];
    const mock = vi.spyOn(api, "task").mockImplementation(async (_task, action) => {
      events.push(action);
      if (action === "intent") expect((await journal.read(b.bindingId))?.intent).toBe(true);
      if (action === "heartbeat") return { disposition: "accepted", leaseUntil: t.leaseUntil };
      if (action === "results") {
        const s = await journal.read(b.bindingId);
        return {
          disposition: "accepted",
          originalDisposition: "accepted",
          idempotencyKey: s!.idempotencyKey,
          checkId: t.checkId,
          resultHash: resultHash(deliveryBody(s!.answer!)),
        };
      }
      return { disposition: "accepted" };
    });
    return {
      events,
      mock,
      run: (s?: State) =>
        runLease(
          { api, config, journal, diagnostics },
          d,
          b,
          {
            serial: "synthetic",
            version: "9",
            adb: async () => "mCurrentFocus=Window{00 u0 com.android.browser/.Browser}",
          },
          { context, close: async () => {} },
          c,
          t,
          s,
          new AbortController().signal,
        ),
    };
  }
  it("captures an authorized failure only on the bound synthetic page and sends no image or path to the API", async () => {
    const t = task(),
      diag = new LocalDiagnostics(spool, config.nodeId, key, true),
      r = runtime(t, diag);
    await page.setContent(shell + "<div class=gate>login</div>");
    await expect(r.run()).rejects.toThrow("login_required");
    const names = await readdir(diag.directory);
    expect(names).toHaveLength(1);
    const bytes = await readFile(join(diag.directory, names[0]!));
    expect(bytes.subarray(0, 8)).toEqual(Buffer.from("89504e470d0a1a0a", "hex"));
    expect(r.events).toEqual(["fail"]);
    expect(r.mock.mock.calls[0]?.[2]).toEqual({
      code: "login_required",
      phase: "open",
      clickObserved: false,
      sendState: "not_sent",
    });
  });
  it("reports a browser that closes before intent without invalidating the page contract", async () => {
    const t = task(),
      r = runtime(t);
    vi.spyOn(page, "goto").mockRejectedValueOnce(
      new Error("Target page, context or browser has been closed"),
    );
    await expect(r.run()).rejects.toThrow("closed");
    expect(r.events).toEqual(["fail"]);
    expect(r.mock.mock.calls[0]?.[2]).toMatchObject({
      code: "browser_unavailable",
      sendState: "not_sent",
      clickObserved: false,
    });
  });
  it("expands only the answer-scoped control and scrolls its body before stable readback", async () => {
    await page.setContent(
      shell +
        '<button class=expand onclick="throw Error()">outside</button><div class=user>合成示例</div><div class=assistant><button class=expand onclick="this.hidden=true; document.querySelector(\'.tail\').hidden=false">expand</button><div class=body style="height:25px;overflow:auto"><p>开头</p><p class=tail hidden>结尾</p></div><span class=done>done</span></div>',
    );
    const result = await readAnswer(
      page,
      {
        ...c,
        answerWaitSeconds: 10,
        scrollAnswer: true,
        selectors: { ...c.selectors, expandAnswer: ".expand" },
      },
      task(),
      async () => {},
      new AbortController().signal,
    );
    expect(result.answerText).toContain("结尾");
    expect(await page.locator(".body").evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
  });
  it("stops at the earlier of the reviewed time limit and execution deadline", async () => {
    await page.setContent(
      shell + "<div class=user>合成示例</div><span class=stream>writing</span>",
    );
    const t = task(),
      signal = new AbortController().signal;
    await expect(
      readAnswer(page, { ...c, answerWaitSeconds: 1 }, t, async () => {}, signal),
    ).rejects.toThrow("answer_incomplete");
    t.executionDeadlineAt = new Date(Date.now() + 100).toISOString();
    await expect(
      readAnswer(page, { ...c, answerWaitSeconds: 3600 }, t, async () => {}, signal),
    ).rejects.toThrow("answer_incomplete");
  });
  it("records intent before the one click, reports click, and retains partial source evidence", async () => {
    const t = task(),
      r = runtime(t);
    let clicks = 0;
    await page.exposeFunction("observeClick", () => {
      expect(r.events).toContain("intent");
      clicks++;
    });
    documentHtml =
      shell +
      '<script>document.querySelector("button").onclick=()=>{observeClick(); history.pushState({}, "", "/chat/fixture-1234567890");document.body.insertAdjacentHTML("beforeend",' +
      JSON.stringify(response) +
      ")};</script>";
    await r.run();
    expect(clicks).toBe(1);
    expect(r.events).toEqual(["intent", "heartbeat", "sent", "results"]);
    expect(r.mock.mock.calls.find((call) => call[1] === "heartbeat")?.[2]).toMatchObject({
      clickObserved: true,
    });
    expect(r.mock.mock.calls.find((call) => call[1] === "results")?.[2]).toMatchObject({
      sourceStatus: "partial",
      reportedCitationCount: 2,
      citations: [{ url: "https://example.org/", title: "Title", position: 1 }],
    });
    expect(await journal.read(b.bindingId)).toBeUndefined();
  });
  it("rejects a changed target with a matching prompt but no previously bound conversation", async () => {
    const t = task();
    t.recoveryOnly = true;
    const s = state(t);
    await page.setContent(shell + response);
    const r = runtime(t);
    await expect(r.run(s)).rejects.toThrow("send_unknown");
    expect(r.events).toEqual(["fail"]);
  });
  it("sends the journal's original task and version on a recovery lease", async () => {
    const api = new WebApi(config, "fake-key");
    const post = vi.spyOn(api, "post").mockResolvedValue({ task: null });
    const original = task();
    await api.lease(d, b, original);
    expect(post).toHaveBeenCalledWith(
      "leases",
      expect.objectContaining({
        recoveryTaskId: original.taskId,
        recoveryLeaseVersion: original.leaseVersion,
      }),
    );
  });
  it.each([true, false])(
    "clears the journal only for a confirmed ended attempt (%s)",
    async (attemptEnded) => {
      const t = task();
      t.recoveryOnly = true;
      const s = state(t);
      s.sent = true;
      s.targetId = await ownedTarget(page);
      await journal.put(s);
      await page.setContent(shell + '<div class="gate">login</div>');
      const r = runtime(t);
      r.mock.mockImplementation(async (_task, action) => {
        expect(action).toBe("fail");
        return { disposition: "accepted", attemptEnded };
      });
      await expect(r.run(s)).rejects.toThrow("login_required");
      expect(!!(await journal.read(b.bindingId))).toBe(!attemptEnded);
    },
  );
  it("reads the sole matching restored conversation without another click or intent", async () => {
    const t = task();
    t.recoveryOnly = true;
    const s = state(t);
    s.initialUrlHash = hash(entry);
    s.conversationHash = hash(chat);
    s.clicked = true;
    documentHtml = shell + response;
    await page.goto(chat);
    expect(await ownedTarget(page)).not.toBe(s.targetId);
    const r = runtime(t);
    await r.run(s);
    expect(r.events).toEqual(["sent", "results"]);
  });
});
