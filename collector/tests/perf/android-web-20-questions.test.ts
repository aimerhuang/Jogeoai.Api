import { randomBytes, randomUUID } from "node:crypto";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { chromium } from "playwright";
import { expect, it, vi } from "vitest";
import { WebApi } from "../../apps/collector/src/android-web/api.ts";
import {
  contractSchema,
  hash,
  sites,
  type Config,
  type Lease,
} from "../../apps/collector/src/android-web/contracts.ts";
import * as transport from "../../apps/collector/src/android-web/device.ts";
import { Journal } from "../../apps/collector/src/android-web/journal.ts";
import { bindingStep, DevicePoll } from "../../apps/collector/src/android-web/node.ts";
import { deliveryBody, resultHash } from "../../apps/collector/src/android-web/receipt.ts";
import questions from "./fixtures/collector-20-questions.json" with { type: "json" };

type Question = (typeof questions)[number];
const output = process.env.WEB_SIM20_OUTPUT;
const edge = "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe";
const entry = sites.doubao;

function expected(item: Question) {
  return deliveryBody({
    answerText: item.answer,
    sourceStatus: item.links ? "complete" : "empty",
    reportedCitationCount: item.links,
    citations: Array.from({ length: item.links }, (_, i) => ({
      url: `https://example.org/${item.id}/source/${i + 1}`,
      title: `${item.id} 合成来源 ${i + 1}`,
    })),
  });
}

function documentHtml(item: Question) {
  const model = JSON.stringify(expected(item)).replaceAll("<", "\\u003c");
  return `<!doctype html><meta charset="utf-8">
    <span class="account">合成账号</span><span class="mode">合成模式</span>
    <textarea></textarea><button>发送</button><script>
    const model = ${model};
    document.querySelector("button").onclick = async () => {
      const question = document.querySelector("textarea").value;
      await window.observedSend(question);
      function add(parent, cls, text) {
        const node = document.createElement("div");
        node.className = cls;
        node.textContent = text;
        parent.appendChild(node);
        return node;
      }
      add(document.body, "user", question);
      const answer = add(document.body, "assistant", "");
      add(answer, "body", model.answerText);
      add(answer, "count", String(model.citations.length));
      for (const citation of model.citations) {
        add(answer, "row", citation.title).dataset.url = citation.url;
      }
      add(answer, "done", "完成");
    };
    </script>`;
}

// An explicit output path opts into the full real-time paired benchmark (40 stability waits).
it.skipIf(!output)(
  "collects all twenty local Android Web questions with W2 off and on",
  async () => {
    const scratch = await mkdtemp(join(tmpdir(), "collector-web-20-"));
    const contract = contractSchema.parse({
      platformCode: "doubao",
      version: "paired-fixture-v1",
      browserVersion: "9",
      reviewedAt: new Date().toISOString(),
      selectors: {
        signedIn: ".account",
        login: ".login",
        challenge: ".challenge",
        rateLimited: ".limited",
        mode: ".mode",
        composer: "textarea",
        send: "button",
        user: ".user",
        assistant: ".assistant",
        body: ".body",
        complete: ".done",
        generating: ".busy",
        sourceCount: ".count",
        sourceRows: ".row",
        sourceUrlAttribute: "data-url",
      },
    });
    const binding = {
      bindingId: randomUUID(),
      tenantId: randomUUID(),
      siteId: randomUUID(),
      platformCode: contract.platformCode,
      contract: join(scratch, "contract.json"),
    };
    const device = {
      deviceId: "synthetic-same-device",
      browserPackage: "com.android.browser" as const,
      instanceUuid: randomUUID(),
      index: 0,
      bindings: [binding],
    };
    const serial = randomUUID();
    const observed = new Map([[serial, "synthetic-transport"]]);
    const makeGroup = (enabled: boolean) => {
      const spool = join(scratch, enabled ? "on" : "off");
      const config: Config = {
        api: "http://localhost/",
        nodeId: "sim20-web",
        devices: [device],
        spool,
        adb: "unused",
        ldconsole: "unused",
        vmRoot: "unused",
        pageReads: "sequential",
        idleLeaseFirst: enabled,
        periodicProbes: enabled,
        pacedIdlePolling: enabled,
        cacheIdleIdentity: enabled,
        probeIntervalSeconds: 120,
      };
      return {
        config,
        api: new WebApi(config, "synthetic"),
        journal: new Journal(spool, randomBytes(32), config.nodeId),
        poll: enabled ? new DevicePoll({ snapshot: () => observed, close: () => {} }) : undefined,
      };
    };
    const executablePath =
      !existsSync(chromium.executablePath()) && existsSync(edge) ? edge : undefined;
    const browser = await chromium.launch({ executablePath, headless: true });
    const rows = [];
    try {
      expect(questions).toHaveLength(20);
      expect(new Set(questions.map((q) => q.question)).size).toBe(20);
      await writeFile(binding.contract, JSON.stringify(contract));
      let current = questions[0]!;
      const context = await browser.newContext({ serviceWorkers: "block", offline: true });
      await context.route("**/*", (route) =>
        route.request().isNavigationRequest() && route.request().url() === entry
          ? route.fulfill({ contentType: "text/html; charset=utf-8", body: documentHtml(current) })
          : route.abort(),
      );
      const page = await context.newPage();
      const clicks: string[] = [];
      await page.exposeFunction("observedSend", (q: string) => {
        clicks.push(q);
      });
      await page.goto(entry);
      const identifies = vi.spyOn(transport, "identify").mockResolvedValue({
        serial,
        version: contract.browserVersion,
        adb: async () => "mCurrentFocus=Window{00 u0 com.android.browser/.Browser}",
      });
      vi.spyOn(transport, "startBrowserIfStopped").mockResolvedValue();
      const opened = vi.fn(async () => ({ context, close: async () => {} }));
      vi.spyOn(transport, "connectDevice").mockImplementation(opened);
      vi.spyOn(transport, "connectReadyDevice").mockImplementation(opened);
      const off = makeGroup(false),
        on = makeGroup(true);
      for (const [index, item] of questions.entries()) {
        current = item;
        const order = index % 2 === 0 ? [off, on] : [on, off];
        const promptId = randomUUID();
        for (const group of order) {
          const future = new Date(Date.now() + 60_000).toISOString();
          const task: Lease = {
            taskId: randomUUID(),
            runId: randomUUID(),
            checkId: randomUUID(),
            promptId,
            tenantId: binding.tenantId,
            siteId: binding.siteId,
            promptText: item.question,
            promptSha256: hash(item.question),
            platformCode: "doubao",
            entryCode: "doubao.consumer_web",
            bindingId: binding.bindingId,
            deviceId: device.deviceId,
            browserPackage: device.browserPackage,
            contractVersion: contract.version,
            leaseVersion: 1,
            leaseUntil: future,
            queueDeadlineAt: future,
            executionDeadlineAt: future,
            recoveryOnly: false,
          };
          const target = expected(item);
          let pending = false;
          const actions: string[] = [];
          let confirmedHash: string | undefined;
          let submission:
            | { answerSha256: string; urls: string[]; idempotencyKey: string }
            | undefined;
          const post = vi.spyOn(group.api, "post").mockImplementation(async (path, body) => {
            actions.push(path.split("/").at(-1)!);
            expect(body.bindingId).toBe(binding.bindingId);
            expect(body.deviceId).toBe(device.deviceId);
            if (path === "leases") return { task: pending ? task : null };
            if (path === "probe") {
              expect(body.state).toBe("ready");
              return { disposition: "accepted" };
            }
            expect(path).toMatch(new RegExp("^tasks/" + task.taskId + "/"));
            if (path.endsWith("/heartbeat")) return { disposition: "accepted", leaseUntil: future };
            if (path.endsWith("/intent") || path.endsWith("/sent"))
              return { disposition: "accepted" };
            if (!path.endsWith("/results")) throw Error("Unexpected control-plane action: " + path);
            expect(body).toMatchObject(target);
            expect(body.citations).toEqual(target.citations);
            expect(typeof body.idempotencyKey).toBe("string");
            submission = {
              answerSha256: hash(body.answerText as string),
              urls: (body.citations as typeof target.citations).map((row) => row.url),
              idempotencyKey: body.idempotencyKey as string,
            };
            confirmedHash = resultHash(target);
            return {
              disposition: "accepted",
              originalDisposition: "accepted",
              checkId: task.checkId,
              idempotencyKey: body.idempotencyKey,
              resultHash: confirmedHash,
            };
          });
          const visit = () => bindingStep(group, device, binding, new AbortController().signal);
          const counts = () => ({
            connections: opened.mock.calls.length,
            identifications: identifies.mock.calls.length,
            clicks: clicks.length,
          });
          const beforeIdle = counts();
          const idleStart = performance.now();
          await visit();
          const idleMs = performance.now() - idleStart;
          const afterIdle = counts();
          const idleActions = actions.splice(0);
          pending = true;
          const queuedAt = Date.now();
          await visit();
          const done = counts();
          post.mockRestore();
          expect(confirmedHash).toBeDefined();
          expect(clicks.slice(afterIdle.clicks)).toEqual([item.question]);
          for (const required of ["leases", "intent", "sent", "results"])
            expect(actions.filter((a) => a === required)).toHaveLength(1);
          expect(await group.journal.read(binding.bindingId)).toBeUndefined();
          const times = JSON.parse(
            await readFile(join(group.config.spool, "timings", task.taskId + ".1.json"), "utf8"),
          );
          expect(times.receiptAt).toBeTruthy();
          expect(submission).toBeDefined();
          rows.push({
            id: item.id,
            mode: group.poll ? "on" : "off",
            taskId: task.taskId,
            checkId: task.checkId,
            promptSha256: task.promptSha256,
            idempotencyKey: submission!.idempotencyKey,
            clicks: done.clicks - afterIdle.clicks,
            expectedLinks: item.links,
            observedLinks: submission!.urls.length,
            urls: submission!.urls,
            answerSha256: submission!.answerSha256,
            resultHash: confirmedHash,
            queuedAt: new Date(queuedAt).toISOString(),
            timings: times,
            idleMs: Math.round(idleMs),
            queuedToReceiptMs: Date.parse(times.receiptAt) - queuedAt,
            leaseToReceiptMs: Date.parse(times.receiptAt) - Date.parse(times.leasedAt),
            sendToReceiptMs: Date.parse(times.receiptAt) - Date.parse(times.sentAt),
            idleApi: idleActions,
            taskApi: actions,
            idleConnections: afterIdle.connections - beforeIdle.connections,
            taskConnections: done.connections - afterIdle.connections,
            idleIdentifications: afterIdle.identifications - beforeIdle.identifications,
            taskIdentifications: done.identifications - afterIdle.identifications,
          });
        }
      }
      expect(rows).toHaveLength(40);
      await writeFile(output!, JSON.stringify(rows, null, 2) + "\n", "utf8");
    } finally {
      vi.restoreAllMocks();
      await browser.close();
      await rm(scratch, { recursive: true, force: true });
    }
  },
  300_000,
);
