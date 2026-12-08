// Run under Linux with Node 24: node --import tsx tests/perf/bench-app-20.ts OUTPUT.json
import assert from "node:assert/strict";
import { rm, writeFile } from "node:fs/promises";
import { appResultSubmissionSchema } from "@aivc/contracts";
import { AppAdapter } from "../../apps/collector/src/app-channel/adapter.ts";
import { AppiumDrivers } from "../../apps/collector/src/app-channel/appium-driver.ts";
import { parseBindings, resolveBindings } from "../../apps/collector/src/app-channel/bindings.ts";
import {
  ContractSource,
  appContractSchema,
} from "../../apps/collector/src/app-channel/contract.ts";
import { AppControlPlaneClient } from "../../apps/collector/src/app-channel/control-plane.ts";
import { DeviceInspector } from "../../apps/collector/src/app-channel/devices.ts";
import { EvidenceStore } from "../../apps/collector/src/app-channel/evidence.ts";
import {
  MockChatApp,
  type MockChatOptions,
} from "../../apps/collector/src/app-channel/mock-driver.ts";
import { runNode } from "../../apps/collector/src/app-channel/node.ts";
import { disabledScreenRecorder } from "../../apps/collector/src/app-channel/recorder.ts";
import {
  bindingsFixture,
  emulatorA,
  evidenceDirectory,
  fakeAdb,
  linksContract,
  steppingClock,
} from "../../apps/collector/src/app-channel/test-fixtures.ts";
import { fixtureTask } from "../../apps/collector/src/test-fixtures.ts";
import { allAppReadOptions, syntheticAppiumEndpoint } from "./bench-app-budget.ts";
import questions from "./fixtures/collector-20-questions.json" with { type: "json" };

const bindingId = "00000000-0000-4000-8000-900000000000";
const uuid = (i: number) => "00000000-0000-4000-8000-" + String(i + 1).padStart(12, "0");
const expectedUrls = (i: number) =>
  Array.from(
    { length: questions[i]!.links },
    (_, n) => `https://example.org/${questions[i]!.id}/source/${n + 1}`,
  );

async function run(w1: boolean, created: string[]) {
  const variant = w1 ? "W1-on" : "W1-off";
  const clock = steppingClock();
  const now = () => clock.now().getTime();
  const mockOptions: MockChatOptions = {
    now: clock.now,
    generationMs: 15000,
    sourcePages: true,
    sourcesViewport: 5,
  };
  const app = new MockChatApp(mockOptions);
  const protocol = syntheticAppiumEndpoint(app, clock.advance);
  const commands = () => Object.values(protocol.commands).reduce((a, b) => a + b, 0);
  const config = parseBindings(bindingsFixture());
  const binding = resolveBindings(config)[0]!;
  const runner = fakeAdb([emulatorA({ serial: "emulator-6099" })]);
  const inspector = new DeviceInspector({ runner, devices: [binding.device] });
  const features = w1 ? allAppReadOptions : {};
  let sessionsOpened = 0;
  const drivers = new AppiumDrivers({
    runner,
    sleep: clock.sleep,
    targetedReads: features.targetedReads,
    reuseSession: features.reuseSession,
    startServer: async () => ({ port: 0, stop: async () => {} }),
    connect: async () => {
      sessionsOpened++;
      return protocol.client;
    },
  });
  const store = await EvidenceStore.open(await evidenceDirectory(created));
  const revision = "synthetic-sim20";
  const adapter = new AppAdapter({
    store,
    features,
    recorder: disabledScreenRecorder(clock.now),
    inspector,
    drivers,
    contracts: new ContractSource({ load: async () => appContractSchema.parse(linksContract()) }),
    scriptRevision: revision,
    now: clock.now,
    sleep: clock.sleep,
  });
  const stop = new AbortController();
  const rows = questions.map((q, i) => ({
    id: q.id,
    variant,
    taskId: uuid(i),
    requiredLinks: q.links,
    sends: 0,
    receipts: 0,
    bodyExact: false,
    urlsExact: false,
    receivedUrls: 0,
    persisted: false,
    idempotencyKey: "",
    leaseMs: 0,
    sentMs: 0,
    completedMs: 0,
    finishedMs: 0,
    acceptedMs: 0,
    elapsedMs: 0,
    cooldownMs: 0,
    commands: 0,
  }));
  let index = -1;
  let beforeCommands = 0;
  let firstError: unknown;
  const logs: Record<string, unknown>[] = [];
  const token = "synthetic-sim20-token";
  const cp = new AppControlPlaneClient(
    { apiUrl: "http://127.0.0.1:5260", nodeToken: token, timeoutMs: 3000 },
    async (url, init) => {
      try {
        assert.equal(new Headers(init?.headers).get("authorization"), "Bearer " + token);
        const route = new URL(String(url)).pathname.replace("/internal/collector/app/", "");
        const body = JSON.parse(String(init?.body));
        const reply = (data: unknown) =>
          Response.json(data, { headers: { date: clock.now().toUTCString() } });
        if (route === "bindings/report") {
          assert.equal(body.bindings.length, 1);
          assert.equal(body.bindings[0].deviceId, binding.device.id);
          return reply({
            dispatchProtocol: "device-v1",
            bindings: [
              {
                bindingId,
                deviceId: binding.device.id,
                platformCode: binding.platformCode,
                status: "active",
                stopReason: null,
                cooldownUntil: null,
                dailyQuota: null,
                minIntervalSeconds: 100,
              },
            ],
            rejected: [],
          });
        }
        if (route === "leases") {
          assert.equal(body.bindingId, bindingId);
          if (index >= 0) assert.equal(rows[index]!.receipts, 1);
          const row = rows[++index]!;
          const q = questions[index]!;
          mockOptions.answer = [q.answer];
          mockOptions.citations = expectedUrls(index).map((link, n) => ({
            title: `${q.id} 合成来源 ${n + 1}`,
            link,
          }));
          if (index > 0) {
            row.cooldownMs = Math.max(0, rows[index - 1]!.sentMs + 100000 - now());
            clock.advance(row.cooldownMs);
          }
          beforeCommands = commands();
          row.leaseMs = now();
          return reply({
            task: {
              ...fixtureTask(),
              id: row.taskId,
              bindingId,
              runId: uuid(999),
              checkId: uuid(100 + index),
              platformEntryCode: "doubao.consumer_app",
              questionText: q.question,
              promptRuleVersion: 1,
              channel: "consumer_app",
              deadlineAt: new Date(now() + 300000).toISOString(),
              leaseExpiresAt: new Date(now() + 180000).toISOString(),
            },
            reason: null,
            retryAfterSeconds: null,
          });
        }
        const row = rows[index]!;
        assert.equal(body.taskId, row.taskId);
        if (route === "sent") {
          row.sends++;
          row.sentMs = Date.parse(body.sentAt);
          assert.equal(app.sent.at(-1), questions[index]!.question);
          assert.equal(app.sent.length, index + 1);
          return reply({ disposition: "accepted" });
        }
        if (route === "results") {
          const result = appResultSubmissionSchema.parse(body);
          assert.equal(result.device.deviceId, binding.device.id);
          assert.equal(result.answerText, questions[index]!.answer);
          assert.deepEqual(
            result.citations.map((c) => c.url),
            expectedUrls(index),
          );
          assert.equal(result.sentAt, new Date(row.sentMs).toISOString());
          assert.equal(row.sends, 1);
          row.receipts++;
          row.idempotencyKey = result.idempotencyKey;
          row.bodyExact = row.urlsExact = true;
          row.receivedUrls = result.citations.length;
          row.acceptedMs = now();
          row.elapsedMs = now() - row.leaseMs;
          row.commands = commands() - beforeCommands;
          return reply({ disposition: "accepted", sampleId: uuid(100 + index) });
        }
        throw new Error("Unexpected route " + route + " " + JSON.stringify(body));
      } catch (error) {
        firstError ??= error;
        stop.abort();
        throw error;
      }
    },
  );
  const timeout = setTimeout(() => stop.abort(), 60000);
  try {
    const result = await runNode({
      nodeId: "synthetic-node",
      bindings: [binding],
      inspector,
      controlPlane: cp,
      store,
      revision,
      stop: stop.signal,
      attempt: adapter.collect,
      now: clock.now,
      log: (line) => {
        logs.push(line);
        if (
          line.event === "app_result_submitted" &&
          index === rows.length - 1 &&
          line.disposition === "accepted"
        )
          stop.abort();
      },
    });
    if (firstError) throw firstError;
    assert.deepEqual(
      result,
      { leases: 20, submitted: 20, failuresReported: 0 },
      JSON.stringify(logs.slice(-10)),
    );
    assert.deepEqual(
      app.sent,
      questions.map((q) => q.question),
    );
    assert.equal(new Set(rows.map((r) => r.idempotencyKey)).size, 20);
    assert.equal(sessionsOpened, w1 ? 1 : 20);
    for (const [i, row] of rows.entries()) {
      const state = await store.readTaskState(row.taskId, 1);
      assert.ok(state && state.state === "submitted" && !state.pendingSubmit);
      const record = await store.readRecord(state.batchId, state.answerId);
      assert.ok(record && record.status === "valid");
      assert.equal(record.answerText, questions[i]!.answer);
      assert.deepEqual(
        record.citations.map((c) => c.url),
        expectedUrls(i),
      );
      assert.equal(Date.parse(record.leasedAt!.utc), row.leaseMs);
      assert.equal(Date.parse(record.sentAt!.utc), row.sentMs);
      row.completedMs = Date.parse(record.completedAt!.utc);
      row.finishedMs = Date.parse(record.finishedAt!.utc);
      assert.ok(row.sentMs <= row.completedMs && row.completedMs <= row.finishedMs);
      assert.ok(row.finishedMs <= row.acceptedMs);
      assert.equal(row.receipts, 1);
      row.persisted = true;
    }
    await drivers.close();
    const totalCommands = commands();
    const sorted = rows.map((r) => r.elapsedMs).sort((a, b) => a - b);
    return {
      variant,
      result,
      sessionsOpened,
      rows,
      totalCommands,
      commandCounts: protocol.commands,
      outsideTaskCommands: totalCommands - rows.reduce((s, r) => s + r.commands, 0),
      totalServiceMs: rows.reduce((s, r) => s + r.elapsedMs, 0),
      cooldownMs: rows.reduce((s, r) => s + r.cooldownMs, 0),
      roundMs: rows.at(-1)!.acceptedMs - rows[0]!.leaseMs,
      medianMs: (sorted[9]! + sorted[10]!) / 2,
      p90Ms: sorted[17]!,
    };
  } finally {
    clearTimeout(timeout);
    await drivers.close();
    await store.close();
  }
}

if (import.meta.main) {
  const output = process.argv[2];
  assert.ok(output, "provide a result file");
  assert.equal(questions.length, 20);
  assert.equal(new Set(questions.map((q) => q.question)).size, 20);
  const created: string[] = [];
  try {
    const before = await run(false, created);
    const after = await run(true, created);
    await writeFile(
      output,
      JSON.stringify({ generationMs: 15000, minIntervalMs: 100000, before, after }, null, 2) + "\n",
    );
  } finally {
    for (const directory of created) await rm(directory, { recursive: true, force: true });
  }
}
