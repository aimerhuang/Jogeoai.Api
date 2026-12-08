import assert from "node:assert/strict";
import { rm, writeFile } from "node:fs/promises";
import { dirname, join } from "node:path";
import { pathToFileURL } from "node:url";
import { appResultSubmissionSchema } from "@aivc/contracts";
import type { runAppCollect as runApp } from "../../../apps/collector/src/app-collect.ts";
import { MockChatApp, MockDrivers } from "../../../apps/collector/src/app-channel/mock-driver.ts";
import {
  DEVICE_A,
  bindingsFixture,
  contractDirectory,
  emulatorA,
  evidenceDirectory,
  fakeAdb,
  referenceContract,
} from "../../../apps/collector/src/app-channel/test-fixtures.ts";
import { fixtureTask } from "../../../apps/collector/src/test-fixtures.ts";

// Run the selected, unmodified serve entry in a fresh Node process. Only the Android device,
// disk capacity and control plane are simulated. The node still uses its real private disk store.
const { runAppCollect }: { runAppCollect: typeof runApp } = await import(
  pathToFileURL(process.argv[2]!).href
);
const created: string[] = [];
const token = "synthetic-app-test-token";
const stop = new AbortController();
const question = "这是一个合成问题";
const answer = "这是本轮的合成回答";
const app = new MockChatApp({ now: () => new Date(), answer: [answer], generationMs: 0 });
const bindingId = "00000000-0000-4000-8000-000000000001";
const task = {
  ...fixtureTask(),
  bindingId,
  runId: "22222222-2222-4222-8222-222222222222",
  checkId: "33333333-3333-4333-8333-333333333333",
  platformEntryCode: "doubao.consumer_app",
  questionText: question,
  promptRuleVersion: 1,
  channel: "consumer_app",
  deadlineAt: new Date(Date.now() + 300_000).toISOString(),
};
const actions: string[] = [];
let submitted: unknown;
let accepted = false;
const logs: Record<string, unknown>[] = [];
const timeout = setTimeout(() => stop.abort(), 30_000);
try {
  // An empty synthetic device list exercises the checked-in default file without opening
  // an Android session. Both entry locations must resolve the same declared bindings.
  const defaults: Record<string, unknown>[] = [];
  await runAppCollect({
    argv: ["check"],
    env: {},
    runner: fakeAdb([]),
    log: (line) => defaults.push(line),
    logError: (line) => defaults.push(line),
  });
  const defaultBindings = defaults.filter((line) => line.event === "app_binding_check");
  assert.ok(defaultBindings.length > 0, JSON.stringify(defaults));
  const evidence = await evidenceDirectory(created);
  const bindings = bindingsFixture();
  bindings.bindings = bindings.bindings.slice(0, 1);
  bindings.devices = bindings.devices.slice(0, 1);
  const bindingsFile = join(dirname(dirname(evidence)), "bindings.json");
  await writeFile(bindingsFile, JSON.stringify(bindings));
  const result = await runAppCollect({
    argv: ["serve"],
    env: {
      APP_COLLECTOR_API_URL: "http://127.0.0.1:5260",
      APP_COLLECTOR_NODE_ID: "synthetic-node",
      APP_COLLECTOR_NODE_TOKEN: token,
      APP_COLLECTOR_CREDENTIALS_FILE: join(dirname(evidence), "credentials.json"),
      APP_COLLECTOR_SCRIPT_REVISION: "synthetic-revision",
      APP_COLLECTOR_BINDINGS_FILE: bindingsFile,
      APP_COLLECTOR_CONTRACT_DIR: await contractDirectory(created, {
        doubao: referenceContract(new Date().toISOString()),
      }),
      APP_COLLECTOR_EVIDENCE_DIR: evidence,
    },
    signal: stop.signal,
    runner: fakeAdb([emulatorA({ serial: "emulator-6099" })]),
    drivers: new MockDrivers({ [DEVICE_A]: app }),
    diskStat: async () => ({ bavail: 16 * 1024 ** 2, bsize: 4096 }),
    fetch: async (url, init) => {
      assert.equal(new Headers(init?.headers).get("authorization"), "Bearer " + token);
      const route = new URL(String(url)).pathname.replace("/internal/collector/app/", "");
      const body = JSON.parse(String(init?.body));
      const reply = (value: unknown) =>
        Response.json(value, { headers: { date: new Date().toUTCString() } });
      if (route === "bindings/report") {
        assert.equal(body.bindings.length, 1);
        assert.equal(body.bindings[0].deviceId, DEVICE_A);
        return reply({
          dispatchProtocol: "device-v1",
          bindings: [
            {
              deviceId: DEVICE_A,
              platformCode: "doubao",
              bindingId,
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
      actions.push(route);
      if (route === "leases") {
        assert.equal(body.bindingId, bindingId);
        return reply({ task, reason: null, retryAfterSeconds: null });
      }
      if (route === "sent") {
        assert.equal(body.taskId, task.id);
        return reply({ disposition: "accepted" });
      }
      if (route === "results") {
        const { completedAt, sentAt, idempotencyKey, ...stable } =
          appResultSubmissionSchema.parse(body);
        assert.equal(stable.answerText, answer);
        assert.equal(stable.taskId, task.id);
        assert.equal(stable.nodeId, "synthetic-node");
        assert.equal(stable.collectorBuildRevision, "synthetic-revision");
        assert.ok(Date.parse(completedAt) >= Date.parse(sentAt));
        assert.ok(idempotencyKey.endsWith(".1"));
        submitted = stable;
        return reply({ disposition: "accepted", sampleId: task.checkId });
      }
      stop.abort();
      throw new Error("Unexpected synthetic route: " + route);
    },
    log: (line) => {
      logs.push(line);
      if (line.event === "app_result_submitted") {
        accepted = line.disposition === "accepted";
        stop.abort();
      }
    },
    logError: (line) => logs.push(line),
  });
  assert.equal(result, 0, JSON.stringify(logs));
  assert.ok(accepted, JSON.stringify(logs));
  assert.deepEqual(actions, ["leases", "sent", "results"]);
  assert.deepEqual(app.sent, [question]);
  console.log(JSON.stringify({ defaultBindings, actions, submitted }));
} finally {
  clearTimeout(timeout);
  for (const directory of created) await rm(directory, { recursive: true, force: true });
}
