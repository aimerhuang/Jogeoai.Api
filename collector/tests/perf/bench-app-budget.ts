// Run from collector/ with node --import tsx tests/perf/bench-app-budget.ts.
// Exercise the resident App task path with a virtual clock and a synthetic WebDriver endpoint.
// Count the protocol commands issued by AppiumDriver, including the attribute reads inside find().
import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  AppAdapter,
  type AppAdapterOptions,
} from "../../apps/collector/src/app-channel/adapter.ts";
import {
  AppiumDriver,
  type AppiumClient,
} from "../../apps/collector/src/app-channel/appium-driver.ts";
import { parseBindings, resolveBindings } from "../../apps/collector/src/app-channel/bindings.ts";
import {
  ContractSource,
  appContractSchema,
} from "../../apps/collector/src/app-channel/contract.ts";
import { DeviceInspector } from "../../apps/collector/src/app-channel/devices.ts";
import type { DeviceDriver, UiElement } from "../../apps/collector/src/app-channel/driver.ts";
import { appRecordSchema, type AppRecord } from "../../apps/collector/src/app-channel/evidence.ts";
import { MockChatApp, MockDriver } from "../../apps/collector/src/app-channel/mock-driver.ts";
import { disabledScreenRecorder } from "../../apps/collector/src/app-channel/recorder.ts";
import {
  ANSWER_ID,
  bindingsFixture,
  emulatorA,
  fakeAdb,
  linksContract,
  steppingClock,
} from "../../apps/collector/src/app-channel/test-fixtures.ts";

const PAGE_SIZE = 5;
const GENERATION_MS = 15_000;

function endpoint(app: MockChatApp, advance: (ms: number) => void) {
  const mock = new MockDriver(app);
  const elements = new Map<string, UiElement>();
  const commands: Record<string, number> = {};
  let sourceTitleAttributeReads = 0;
  let gestureMs = 0;
  const count = (name: string) => {
    commands[name] = (commands[name] ?? 0) + 1;
  };
  const client: AppiumClient = {
    async findElements(using, query) {
      count("findElements");
      assert.equal(using, "-android uiautomator");
      // This contract only issues literal resource-id, exact text and substring queries.
      // Reject an unfamiliar query instead of silently returning an empty result.
      const match =
        /^new UiSelector\(\)\.(resourceId|text|textContains)\(("(?:[^"\\]|\\.)*")\)$/u.exec(query);
      assert.ok(match, "unsupported synthetic selector");
      const key = match[1] === "resourceId" ? "id" : match[1]!;
      const matches = await mock.find({ [key]: JSON.parse(match[2]!) as string });
      return matches.map((element) => {
        elements.set(element.ref, element);
        return { ELEMENT: element.ref };
      });
    },
    async getElementAttribute(ref, name) {
      count("getElementAttribute");
      const element = elements.get(ref)!;
      if (element.resourceId === "com.larus.nova:id/tv_reference_content")
        sourceTitleAttributeReads++;
      const b = element.bounds;
      switch (name) {
        case "text":
          return mock.readText(element);
        case "content-desc":
          return element.desc;
        case "class":
          return element.className;
        case "resource-id":
          return element.resourceId;
        case "bounds":
          return b && `[${b.left},${b.top}][${b.right},${b.bottom}]`;
        default:
          throw new Error("unsupported synthetic attribute");
      }
    },
    async elementClick(ref) {
      count("elementClick");
      await mock.tap(elements.get(ref)!);
    },
    async elementClear(ref) {
      count("elementClear");
      await mock.setText(elements.get(ref)!, "");
    },
    async elementSendKeys(ref, text) {
      count("elementSendKeys");
      await mock.setText(elements.get(ref)!, text);
    },
    async getPageSource() {
      count("getPageSource");
      return mock.hierarchy();
    },
    async takeScreenshot() {
      count("takeScreenshot");
      return Buffer.from("synthetic").toString("base64");
    },
    async getWindowRect() {
      count("getWindowRect");
      return { width: 1080, height: 2400 };
    },
    async executeScript(command, args) {
      const params = args[0] as { appId: string; keycode: number; content: string };
      switch (command) {
        case "mobile: activateApp":
          count("activateApp");
          return mock.activateApp(params.appId);
        case "mobile: getCurrentPackage":
          count("getCurrentPackage");
          return mock.foregroundPackage();
        case "mobile: getClipboard":
          count("getClipboard");
          return Buffer.from(await mock.readClipboard()).toString("base64");
        case "mobile: setClipboard":
          count("setClipboard");
          return mock.writeClipboardMarker(Buffer.from(params.content, "base64").toString());
        case "mobile: pressKey":
          assert.ok(params.keycode === 3 || params.keycode === 4);
          if (params.keycode === 4) {
            count("backKey");
            return mock.back();
          }
          count("homeKey");
          return mock.home();
        default:
          throw new Error("unsupported synthetic mobile command");
      }
    },
    async performActions(actions) {
      count("performActions");
      assert.equal(actions.length, 1);
      const [pointer] = actions as { actions: { type: string; y?: number; duration?: number }[] }[];
      const moves = pointer!.actions.filter((action) => action.type === "pointerMove");
      assert.equal(moves.length, 2);
      // performActions waits for each declared hold and move before acknowledging the gesture.
      const duration = pointer!.actions.reduce((sum, step) => sum + (step.duration ?? 0), 0);
      gestureMs += duration;
      advance(duration);
      app.swipe(moves[0]!.y! > moves[1]!.y! ? "up" : "down");
    },
    async releaseActions() {
      count("releaseActions");
    },
    async deleteSession() {
      count("deleteSession");
    },
  };
  return {
    client,
    commands,
    get sourceTitleAttributeReads() {
      return sourceTitleAttributeReads;
    },
    get gestureMs() {
      return gestureMs;
    },
  };
}

async function run(requiredLinks: number, directory: string) {
  const clock = steppingClock();
  let sleepMs = 0;
  const sleep = (ms: number, signal?: AbortSignal) => {
    sleepMs += ms;
    return clock.sleep(ms, signal);
  };
  const sources = Array.from({ length: requiredLinks }, (_, index) => ({
    title: `合成来源 ${index + 1}`,
    link: `https://example.org/source/${index + 1}`,
  }));
  const app = new MockChatApp({
    now: clock.now,
    generationMs: GENERATION_MS,
    sourcePages: true,
    sourcesViewport: PAGE_SIZE,
    citations: sources,
  });
  const protocol = endpoint(app, clock.advance);
  const { client, commands } = protocol;
  const config = parseBindings(bindingsFixture());
  const binding = resolveBindings(config)[0]!;
  assert.equal(binding.platformCode, "doubao");
  const records: AppRecord[] = [];
  // The POSIX evidence store is outside the measured path. Keep the validated record in memory
  // and give capture() a fresh temporary directory for its synthetic screenshot and XML.
  const store: AppAdapterOptions["store"] = {
    recordDirectory: async () => directory,
    appendLedger: async () => {},
    markBindingRateLimited: async () => assert.fail("unexpected rate limit"),
    markPlatformUnavailable: async () => assert.fail("unexpected unavailable platform"),
    writeRecord: async (record) => {
      records.push(appRecordSchema.parse(record));
      return directory;
    },
  };
  let sessionsOpened = 0;
  let deviceDriverCalls = 0;
  const adapter = new AppAdapter({
    store,
    recorder: disabledScreenRecorder(clock.now),
    inspector: new DeviceInspector({ runner: fakeAdb([emulatorA()]), devices: config.devices }),
    contracts: new ContractSource({ load: async () => appContractSchema.parse(linksContract()) }),
    drivers: {
      open: async () => {
        sessionsOpened++;
        const driver: DeviceDriver = new AppiumDriver(client, sleep);
        // Count only calls crossing the collector/driver boundary. Calls inside the driver
        // still use the original receiver and are counted at the fake protocol endpoint.
        return new Proxy(driver, {
          get(target, key: keyof DeviceDriver) {
            const method = target[key];
            if (typeof method !== "function") return method;
            return (...args: unknown[]) => {
              deviceDriverCalls++;
              return Reflect.apply(method, target, args);
            };
          },
        });
      },
    },
    scriptRevision: "synthetic-w0",
    now: clock.now,
    sleep,
  });
  const request = {
    batchId: "w0",
    binding,
    assignedAt: clock.now(),
    questionText: "合成预算问题",
    task: { taskId: ANSWER_ID, leaseVersion: 1 },
    answerId: ANSWER_ID,
    signal: new AbortController().signal,
    onSent: () => {},
    onSendIntent: async () => {},
    onConfirmedSend: async () => {},
  };
  const outcome = await adapter.collect(request);
  assert.equal(
    outcome.status,
    "valid",
    `invalid synthetic attempt: ${outcome.failureCode ?? outcome.evidenceIssue}`,
  );
  assert.deepEqual(app.sent, [request.questionText]);
  assert.equal(records.length, 1);
  const record = records[0]!;
  assert.equal(record.leasedAt?.utc, request.assignedAt.toISOString());
  assert.ok(record.sentAt && record.completedAt && record.finishedAt);
  assert.ok(record.sentAt.utc >= record.leasedAt!.utc);
  assert.ok(record.completedAt.utc >= record.sentAt.utc);
  assert.ok(record.finishedAt.utc >= record.completedAt.utc);
  assert.deepEqual(
    record.citations.map((c) => c.url),
    sources.map((s) => s.link),
  );
  return {
    requiredLinks,
    sourcesPerScreen: PAGE_SIZE,
    generationMs: GENERATION_MS,
    deviceDriverCalls,
    fixedWaitMs: sleepMs + protocol.gestureMs,
    sleepMs,
    gestureMs: protocol.gestureMs,
    sessionsOpened,
    // Session establishment uses the synthetic provider; all subsequent commands are counted.
    webDriverCommands: Object.values(commands).reduce((sum, n) => sum + n, 0),
    sourceTitleAttributeReads: protocol.sourceTitleAttributeReads,
    commands,
  };
}

for (const count of [0, 10, 28]) {
  const directory = await mkdtemp(join(tmpdir(), "aivc-w0-synthetic-"));
  try {
    console.log(JSON.stringify(await run(count, directory)));
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
}
