import assert from "node:assert/strict";
import { mkdtemp, mkdir, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { onTestFinished, test } from "vitest";
import { historyReport } from "./history.ts";

const id = "10000000-0000-4000-8000-000000000001";
const secondId = "10000000-0000-4000-8000-000000000002";
const utc = (s: number) => new Date(Date.UTC(2026, 0, 1, 0, 0, s)).toISOString();
const pair = (s: number) => ({
  utc: utc(s),
  shanghai: utc(s + 8 * 60 * 60).replace("Z", "+08:00"),
});

async function directory() {
  const root = await mkdtemp(join(tmpdir(), "synthetic-throughput-"));
  onTestFinished(() => rm(root, { recursive: true, force: true }));
  return root;
}

test("App history measures legacy, partial and new records with observed endpoints only", async () => {
  const root = await directory();
  const first = join(root, "batches", "sample", "records", id);
  const second = join(root, "batches", "sample", "records", secondId);
  await mkdir(first, { recursive: true });
  await mkdir(second, { recursive: true });
  const trial = {
    answerId: id,
    batchId: "sample",
    channel: "consumer_app",
    platformCode: "doubao",
    sampleClass: "local_trial",
    startedAt: pair(2),
    sentAt: pair(4),
    completedAt: pair(9),
    questionText: "private sentinel",
    citations: [],
    failureCode: null,
  };
  await writeFile(join(first, "record.json"), JSON.stringify(trial));
  const control = {
    ...trial,
    answerId: secondId,
    sampleClass: "control_plane",
    leasedAt: pair(0),
    sentAt: pair(6),
    finishedAt: pair(14),
    citationsPartial: true,
    citationLists: [
      { label: "search", status: "read", count: 1, searchResultsOnly: true },
      { label: "footnotes", status: "unreadable", issue: "stopped", count: 2, partial: true },
    ],
    citations: [
      { list: "search", title: "search", site: null, url: null },
      { list: "footnotes", title: "private", site: null, url: "https://example.org/a" },
      { list: "footnotes", title: "missing", site: null, url: null },
    ],
    failureCode: "citation_incomplete",
  };
  await writeFile(join(second, "record.json"), JSON.stringify(control));
  const report = await historyReport({ app: [root, root] });
  assert.equal(report.attempts, 2);
  assert.equal(report.app.startToSend.medianMs, 3000);
  assert.equal(report.app.startToSend.p90Ms, 4000);
  assert.equal(report.app.dispatchToSend.n, 1);
  assert.equal(report.app.dispatchToSend.missing, 1);
  assert.equal(report.app.doubaoWithRequiredRowsSendToFinish.medianMs, 8000);
  assert.deepEqual(report.app.requiredCitationUrls, {
    usable: 1,
    observedRequiredRows: 2,
    observedFraction: 0.5,
    fraction: null,
    incompleteListAttempts: 1,
  });
  assert.deepEqual(report.app.citationIncompleteFailures, {
    failures: 1,
    attempts: 2,
    fraction: 0.5,
  });
  assert.equal(
    report.groups.find((r) => r.evidence === "app_trial")?.stages.completeToFinish?.medianMs,
    null,
  );
  assert.doesNotMatch(JSON.stringify(report), /private|example\.org|10000000-/u);
  assert.deepEqual(await readdir(root), ["batches"]);
  assert.deepEqual(JSON.parse(await readFile(join(first, "record.json"), "utf8")), trial);
});

test("Web audit snapshots deduplicate leases, report clock reversals and stay separate from local receipts", async () => {
  const root = await directory();
  const times = join(root, "timings");
  await mkdir(times);
  await writeFile(
    join(times, id + ".1.json"),
    JSON.stringify({
      taskId: id,
      leaseVersion: 1,
      platformCode: "qwen",
      leasedAt: utc(1),
      intentAt: utc(2),
      sentAt: utc(4),
      completedAt: utc(8),
      receiptAt: utc(10),
      finishedAt: utc(11),
    }),
  );
  const before = {
    taskId: id,
    leaseVersion: 1,
    startedAt: utc(0),
    intentAt: utc(3),
    sentAt: null,
    endedAt: null,
  };
  const after = { ...before, sentAt: utc(5), endedAt: utc(12) };
  const rejected = { ...before, leaseVersion: 2, intentAt: null, endedAt: utc(-1) };
  const exportFile = join(root, "audit.json");
  await writeFile(
    exportFile,
    JSON.stringify({ checks: [{ platform: "qwen", attempts: [before, after, rejected] }] }),
  );
  const report = await historyReport({ web: [root], exports: [exportFile, exportFile] });
  assert.equal(report.attempts, 2);
  assert.equal(report.groups.length, 2);
  const [audit, local] = report.groups;
  assert.equal(audit?.stages.leaseToFinish?.reversed, 1);
  assert.equal(audit?.stages.leaseToFinish?.n, 1);
  assert.equal(audit?.stages.leaseToIntent?.medianMs, 3000);
  assert.equal(audit?.stages.intentToSend?.medianMs, 2000);
  assert.equal(audit?.stages.leaseToReceipt?.n, 0);
  assert.equal(local?.stages.leaseToReceipt?.medianMs, 9000);
  assert.equal(local?.stages.completeToReceipt?.medianMs, 2000);
  assert.equal(local?.stages.leaseToReceipt?.status, "awaiting_20_samples");
});

test("nearest-rank P90 and the 20-observation threshold are per stage", async () => {
  const root = await directory();
  const exported = join(root, "results.json");
  const attempts = Array.from({ length: 20 }, (_, i) => ({
    taskId: id,
    leaseVersion: i + 1,
    startedAt: utc(0),
    endedAt: utc(i + 1),
  }));
  await writeFile(exported, JSON.stringify({ checks: [{ platform: "doubao", attempts }] }));
  const report = await historyReport({ exports: [exported] });
  assert.deepEqual(report.groups[0]?.stages.leaseToFinish, {
    n: 20,
    status: "measured",
    missing: 0,
    reversed: 0,
    medianMs: 10500,
    p90Ms: 18000,
  });
  assert.equal(report.groups[0]?.stages.leaseToSend?.status, "awaiting_20_samples");
  await assert.rejects(historyReport({ app: [join(root, "missing")] }), /invalid_directory/u);
});
