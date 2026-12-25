import { lstat, mkdtemp, readFile, readdir, rm } from "node:fs/promises";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { PNG } from "pngjs";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  AppAdapter,
  DEFAULT_TIMINGS,
  createLoginProbe,
  type AdapterTimings,
  type AppAdapterOptions,
  type AttemptRequest,
} from "./adapter.ts";
import { bindingKey, parseBindings, resolveBindings } from "./bindings.ts";
import { ContractSource, appContractSchema } from "./contract.ts";
import { DeviceInspector } from "./devices.ts";
import { DriverError, MAX_SWIPES_PER_CALL, type DeviceDriver } from "./driver.ts";
import { EvidenceStore, appRecordSchema, sha256File, type AppRecord } from "./evidence.ts";
import { AppChannelError } from "./failure.ts";
import { resultSubmission } from "./node.ts";
import {
  MOCK_FOREIGN_PACKAGE,
  MOCK_PACKAGE,
  MOCK_SYSTEM_SHARE_PACKAGE,
  MockChatApp,
  MockDrivers,
  MockIconApp,
  type MockIconAppOptions,
  type MockChatOptions,
  type MockDriverOptions,
  type MockSource,
  type MockModel,
  type MockNode,
  type MockScreen,
} from "./mock-driver.ts";
import { RateGate } from "./rate-gate.ts";
import { ScreenRecorder, disabledScreenRecorder } from "./recorder.ts";
import { pendingCells } from "./scheduler.ts";
import {
  DEVICE_A,
  answerModeContract,
  bindingsFixture,
  emulatorA,
  emulatorB,
  evidenceDirectory,
  fakeAdb,
  fakeRecorderDevice,
  ffprobeAnswer,
  iconAppContract,
  LINK_APP_PARAMS,
  LINK_WRAPPER_HOST,
  linksFixture,
  referenceContract,
  steppingClock,
  testAppReadOptions,
  systemShareFixture,
  type FakeEmulator,
  type FakeRecorderOptions,
} from "./test-fixtures.ts";

const QUESTION = "合成问题";
const BATCH = "batch-1";
const ANSWER_IDS = ["aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"];

const created: string[] = [];
const stores: EvidenceStore[] = [];
afterEach(async () => {
  for (const store of stores.splice(0)) await store.close().catch(() => undefined);
  for (const directory of created.splice(0)) await rm(directory, { recursive: true, force: true });
});

interface HarnessOptions {
  features?: AppAdapterOptions["features"];
  // The fixture can expose addresses directly on the source panel.
  panelUrls?: boolean;
  platformCode?: "deepseek" | "doubao" | "kimi" | "qwen" | "tencent_yuanbao";
  app?: Omit<MockChatOptions, "now">;
  // The device shows the App that draws its own screen instead (`MockIconApp`), and the
  // contract is the one written for it.
  icons?: Omit<MockIconAppOptions, "now">;
  iconContract?: (contract: ReturnType<typeof iconAppContract>) => void;
  // The approved question to ask; default QUESTION.
  question?: string;
  // "off": recording switched off, as the script runs by default. The harness records unless
  // told otherwise, so that the recording rules stay covered.
  recording?: "off";
  emulators?: FakeEmulator[];
  recorder?: FakeRecorderOptions;
  contract?: (contract: ReturnType<typeof referenceContract>) => void;
  emptyReads?: number;
  timings?: Partial<AdapterTimings>;
  // Replaces what the device shows; gets the App's own screen and the App.
  screen?: (screen: MockScreen, app: MockChatApp) => MockScreen;
}
async function harness(options: HarnessOptions = {}) {
  const store = await EvidenceStore.open(await evidenceDirectory(created));
  stores.push(store);
  return {
    ...adapterHarness(options, store),
    store,
    records: () => store.readRecords(BATCH),
    recordFiles: async (answerId = ANSWER_IDS[0]!) =>
      (await readdir(join(store.root, "batches", BATCH, "records", answerId))).sort(),
  };
}

function adapterHarness(options: HarnessOptions, store: AppAdapterOptions["store"]) {
  const clock = steppingClock();
  const config = parseBindings(bindingsFixture());
  const platformCode = options.platformCode ?? "deepseek";
  const binding = {
    ...resolveBindings(config)[0]!,
    key: bindingKey(DEVICE_A, platformCode),
    platformCode,
    accountLabel: `${platformCode}-a`,
  };
  const app = new MockChatApp({ now: clock.now, ...options.app });
  const recorderDevice = fakeRecorderDevice(options.recorder);
  const adb = fakeAdb(options.emulators ?? [emulatorA(), emulatorB()]);
  const gate = new RateGate({
    ledger: [],
    bindingStatus: { version: 1, bindings: {} },
    now: clock.now,
  });
  const icons = new MockIconApp({ now: clock.now, ...options.icons });
  const iconContract = iconAppContract();
  iconContract.platformCode = platformCode;
  options.iconContract?.(iconContract);
  const contract = referenceContract();
  contract.platformCode = platformCode;
  if (options.panelUrls)
    contract.citations.itemUrl = { id: "com.larus.nova:id/mock_reference_url" };
  options.contract?.(contract);
  // Set by a test to make driver commands fail or to act at a given moment.
  const hooks: { intercept?: MockDriverOptions["intercept"] } = {};
  const model: MockModel = options.icons
    ? icons
    : options.screen
      ? {
          screen: () => options.screen!(app.screen(), app),
          activate: (packageName) => app.activate(packageName),
          terminate: (packageName) => app.terminate(packageName),
          back: () => app.back(),
          home: () => app.home(),
          swipe: (direction) => app.swipe(direction),
          clipboard: () => app.clipboard(),
          writeClipboardMarker: (marker) => app.writeClipboardMarker(marker),
        }
      : app;
  const drivers = new MockDrivers({ [DEVICE_A]: model }, () => ({
    intercept: (method) => hooks.intercept?.(method),
    emptyReads: options.emptyReads,
  }));
  const logs: Record<string, unknown>[] = [];
  let nextId = 0;
  let sentCallbacks = 0;
  const adapter = new AppAdapter({
    store,
    features: options.features ?? testAppReadOptions(),
    gate,
    recorder:
      options.recording === "off"
        ? disabledScreenRecorder(clock.now)
        : new ScreenRecorder({
            runner: recorderDevice.runner,
            now: clock.now,
            sleep: async () => undefined,
          }),
    inspector: new DeviceInspector({ runner: adb, devices: config.devices }),
    contracts: new ContractSource({
      load: async () => appContractSchema.parse(options.icons ? iconContract : contract),
      log: (line) => logs.push(line),
    }),
    drivers,
    scriptRevision: "test-revision",
    timings: options.timings,
    now: clock.now,
    sleep: clock.sleep,
    newAnswerId: () => ANSWER_IDS[nextId++]!,
    log: (line) => logs.push(line),
  });
  const collect = (
    signal: AbortSignal = new AbortController().signal,
    leased?: Pick<
      AttemptRequest,
      | "task"
      | "lockedSerial"
      | "onSendIntent"
      | "onConfirmedSend"
      | "qwenFollowUp"
      | "stopping"
      | "answerMode"
      | "citationRule"
    >,
  ) =>
    adapter.collect({
      batchId: BATCH,
      assignedAt: clock.now(),
      binding,
      questionText: options.question ?? QUESTION,
      signal,
      onSent: () => void (sentCallbacks += 1),
      ...leased,
    });
  const driverCalls = () => drivers.opened.flatMap((driver) => driver.calls);
  return {
    clock,
    binding,
    app,
    icons,
    recorderDevice,
    gate,
    drivers,
    hooks,
    logs,
    collect,
    driverCalls,
    sentCallbacks: () => sentCallbacks,
  };
}
// Nothing reached the App's composer or send button, and no send was counted.
async function expectNothingSent(h: Awaited<ReturnType<typeof harness>>) {
  expect(h.app.sent).toEqual([]);
  expect(await h.store.readLedger()).toEqual([]);
  expect(h.gate.counts(h.binding)).toEqual({
    bindingLastHour: 0,
    bindingLast24h: 0,
    platformToday: 0,
  });
  expect(h.sentCallbacks()).toBe(0);
}

// Exercise the adapter with synthetic devices and validated records without locking a real evidence root.
async function syntheticHarness(options: HarnessOptions) {
  const directory = await mkdtemp(join(tmpdir(), "aivc-test-attempt-"));
  created.push(directory);
  const records: AppRecord[] = [];
  const ledger: { sentAt: string }[] = [];
  const h = adapterHarness(options, {
    recordDirectory: async () => directory,
    writeRecord: async (record) => {
      records.push(appRecordSchema.parse(record));
      return join(directory, "record.json");
    },
    appendLedger: async (entry) => void ledger.push(entry),
    markBindingRateLimited: async () => {},
    markPlatformUnavailable: async () => {},
  });
  return { ...h, records, directory, ledger };
}

describe("stale source recovery and delayed copy", () => {
  it.each(["panel", "reader", "stuck", "challenge"])(
    "restores Yuanbao before opening a new conversation: %s",
    async (scenario) => {
      let stage = scenario === "reader" ? "reader" : "panel";
      const web = { className: "com.tencent.tbs.core.webkit.WebView" };
      const h = await syntheticHarness({
        platformCode: "tencent_yuanbao",
        recording: "off",
        app: { citations: [] },
        contract: ({ citations }) => {
          citations.panel = {
            className: "android.widget.TextView",
            textMatches: "^合成引用 [0-9]+$",
          };
          citations.close = { back: true };
          citations.links = { ...linksFixture(), page: web, close: { desc: "Mock return" } };
        },
        screen: (s) =>
          stage === "chat"
            ? s
            : {
                ...s,
                nodes: [
                  ...s.nodes,
                  { className: "android.widget.TextView", text: "合成引用 12" },
                  ...(stage === "reader"
                    ? [
                        web,
                        {
                          desc: "Mock return",
                          onTap: () => {
                            stage = "panel";
                          },
                        },
                      ]
                    : []),
                  ...(stage === "challenge" ? [{ id: "com.larus.nova:id/mock_verification" }] : []),
                ],
              },
      });
      const back = vi.spyOn(h.app, "back").mockImplementation(() => {
        expect(stage).toBe("panel");
        if (scenario === "challenge") stage = "challenge";
        else if (scenario !== "stuck" && back.mock.calls.length === 2) stage = "chat";
      });
      const result = await h.collect();
      if (scenario === "stuck" || scenario === "challenge") {
        expect(h.app.sent).toEqual([]);
        expect(back).toHaveBeenCalledTimes(scenario === "stuck" ? 3 : 1);
        expect(result.failureCode).toBe(
          scenario === "stuck" ? "app_contract_changed" : "challenge_required",
        );
      } else {
        expect(stage).toBe("chat");
        expect(result.status).toBe("valid");
        expect(h.app.sent).toEqual([QUESTION]);
      }
    },
  );

  it("retains all local rows when exactly 80% have usable URLs", async () => {
    const citations = Array.from({ length: 10 }, (_, i) => ({
      title: `合成来源${i}`,
      ...(i === 2 || i === 7 ? {} : { url: `https://source.example/${i}` }),
    }));
    const h = await syntheticHarness({ recording: "off", panelUrls: true, app: { citations } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.records[0]!.citations).toHaveLength(10);
    expect(h.records[0]!.citations[2]!.url).toBeNull();
    expect(h.records[0]!.citations[7]!.url).toBeNull();
  });

  it.each(["reader", "direct", "chooser", "retry"])(
    "reads DeepSeek browser addresses and returns to the matching source list: %s",
    async (route) => {
      const browser = "com.android.browser";
      const urls = Array.from({ length: 5 }, (_, i) => `https://source.example/article/${i}`);
      const titles = urls.map((_, i) => `合成网页 ${i}`);
      const open = { desc: "Mock open in browser" };
      const address = { id: "mock-address" };
      const closed: (string | undefined)[] = [];
      let focused = false,
        launched = false,
        delay = 0,
        cancels = 0;
      const h = await syntheticHarness({
        platformCode: "deepseek",
        recording: "off",
        app: {
          equalCards: true,
          sourcePages: true,
          sourcesViewport: 3,
          pageReturnsToChat: true,
          citations: titles.map((title) => ({ title, site: "合成网站" })),
        },
        contract: ({ citations }) => {
          delete citations.itemTitle;
          citations.panel = { text: "参考资料" };
          citations.cards = { layout: [{ name: "title" }, { name: "site" }] };
          citations.close = { back: true };
          citations.links = {
            page: open,
            close: { id: "com.larus.nova:id/btn_back" },
            browserAddress: {
              open,
              package: browser,
              address,
              chooserOption: { text: "Mock browser" },
              chooserSelected: { text: "Mock selected" },
              externalPrompt: { text: "Mock redirect" },
            },
          };
        },
        screen: (s, app) => {
          if (delay > 0) {
            delay--;
            return { foreground: browser, nodes: [] };
          }
          if (!s.nodes.some((n) => n.id === "com.larus.nova:id/bullet_container")) return s;
          const index = titles.indexOf(app.pagesOpened.at(-1)!);
          if (!launched && route === "reader")
            return {
              ...s,
              nodes: [
                ...s.nodes,
                {
                  ...open,
                  onTap: () => {
                    launched = true;
                  },
                },
                ...(cancels === index
                  ? [
                      { text: "Mock redirect" },
                      {
                        className: "android.widget.TextView",
                        text: "取消",
                        onTap: () => {
                          cancels++;
                        },
                      },
                    ]
                  : []),
              ],
            };
          if (!launched && route === "chooser")
            return {
              foreground: "android",
              nodes: [
                { text: "Mock selected" },
                {
                  id: "android:id/button_once",
                  text: "仅此一次",
                  onTap: () => {
                    launched = true;
                  },
                },
              ],
            };
          return {
            foreground: browser,
            nodes: [
              {
                ...address,
                text:
                  focused && !(route === "retry" && app.pagesOpened.length === 1)
                    ? urls[index]
                    : "source.example",
                onTap: () => {
                  focused = true;
                },
              },
            ],
          };
        },
      });
      const create = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (device) => {
        const driver = await create(device);
        driver.beginExternalTab = async () => ({
          closeOwned: async (url) => {
            closed.push(url);
            return true;
          },
          dispose: async () => {},
        });
        const activate = driver.activateApp.bind(driver);
        driver.activateApp = async (pkg) => {
          if ((await driver.foregroundPackage()) === browser) {
            if (route !== "reader") h.app.back();
            // Simulate the App rebuilding the sheet at the start of the list on resume.
            if (route === "direct") {
              const entry = h.app
                .screen()
                .nodes.flatMap((node) => node.children ?? [])
                .find((node) => node.id === "com.larus.nova:id/ll_reference_title");
              entry!.onTap!();
            }
            launched = focused = false;
            delay = 2;
          }
          await activate(pkg);
        };
        return driver;
      };
      expect(await h.collect()).toMatchObject({ status: "valid" });
      expect(h.app.sent).toEqual([QUESTION]);
      expect(h.app.pagesOpened).toEqual(route === "retry" ? [titles[0], ...titles] : titles);
      expect(closed).toEqual(route === "retry" ? [undefined, ...urls] : urls);
      expect(cancels).toBe(route === "reader" ? urls.length : 0);
      expect(h.records[0]!.citations.map((row) => row.url)).toEqual(urls);
      expect(h.driverCalls().filter((method) => method === "back")).toHaveLength(1);
    },
  );

  it.each(["drawer", "webview", "challenge", "stuck"])(
    "Kimi restores only a confirmed drawer, once: %s",
    async (scenario) => {
      let open = true;
      const h = await syntheticHarness({
        platformCode: "kimi",
        recording: "off",
        app: { citations: [] },
        screen: (s) =>
          open
            ? {
                ...s,
                nodes: [
                  { className: "android.widget.Button", desc: "消息中心", clickable: true },
                  { className: "android.widget.TextView", text: "搜索" },
                  ...(scenario === "challenge"
                    ? [{ id: "com.larus.nova:id/mock_verification" }]
                    : []),
                  ...(scenario === "webview" ? [{ className: "android.webkit.WebView" }] : []),
                ],
              }
            : s,
      });
      const back = h.app.back.bind(h.app);
      let dismissed = 0;
      vi.spyOn(h.app, "back").mockImplementation(() => {
        if (!open) return back();
        dismissed++;
        open = scenario === "stuck";
      });
      const outcome = await h.collect();
      expect(dismissed).toBe(scenario === "drawer" || scenario === "stuck" ? 1 : 0);
      expect(h.app.sent).toHaveLength(scenario === "drawer" ? 1 : 0);
      if (scenario === "challenge") expect(outcome.failureCode).toBe("challenge_required");
      if (scenario === "stuck") expect(outcome.failureCause).toBe("required_view_missing");
    },
  );

  it("classifies Kimi's quota notice after the current question without waiting for Copy", async () => {
    const h = await syntheticHarness({
      platformCode: "kimi",
      recording: "off",
      app: { citations: [] },
      screen: (s, app) =>
        !app.sent.length
          ? s
          : {
              ...s,
              nodes: [
                { className: "android.widget.TextView", text: QUESTION },
                { className: "android.widget.TextView", text: "额度已用尽 去升级" },
              ],
            },
    });
    expect(await h.collect()).toMatchObject({
      failureCode: "rate_limited",
      phase: "post_send",
      failureCause: "notice_rate_limited",
    });
    expect(h.app.sent).toEqual([QUESTION]);
  });

  const article = "Synthetic reviewed source";
  const web = "android.webkit.WebView";
  const source = (c: ReturnType<typeof referenceContract>) => {
    c.citations.links = linksFixture();
    Object.assign(c.newConversation as object, {
      restoreSources: {
        orphanTitleSha256: createHash("sha256").update(article).digest("hex"),
      },
    });
  };
  it.each(["match", "other", "challenge"])(
    "backs out only from the reviewed orphan article: %s",
    async (scenario) => {
      let open = true;
      const h = await syntheticHarness({
        recording: "off",
        app: { citations: [] },
        contract: source,
        screen: (s) =>
          open
            ? {
                ...s,
                nodes: [
                  {
                    className: web,
                    children: [
                      { className: web, text: scenario === "other" ? "Unknown" : article },
                    ],
                  },
                  ...(scenario === "challenge"
                    ? [{ id: "com.larus.nova:id/mock_verification" }]
                    : []),
                ],
              }
            : s,
      });
      vi.spyOn(h.app, "back").mockImplementation(() => {
        open = false;
      });
      const outcome = await h.collect();
      expect(h.driverCalls().filter((m) => m === "back")).toHaveLength(
        scenario === "match" ? 1 : 0,
      );
      expect(h.app.sent).toHaveLength(scenario === "match" ? 1 : 0);
      if (scenario === "match") expect(outcome.status).toBe("valid");
      if (scenario === "challenge") expect(outcome.failureCode).toBe("challenge_required");
    },
  );
  it("cancels a declared external prompt, then closes the reviewed source toolbar and panel before send", async () => {
    let stage = 0;
    const h = await syntheticHarness({
      recording: "off",
      app: { citations: [] },
      contract: (c) => {
        source(c);
        c.popups = [
          { marker: { text: "Mock external request" }, dismiss: { text: "Mock cancel" } },
        ];
        c.citations.links = { ...linksFixture(), close: { desc: "Mock close" } };
      },
      screen: (s) =>
        stage === 3
          ? s
          : {
              ...s,
              nodes: [
                [{ text: "Mock external request" }, { text: "Mock cancel", onTap: () => stage++ }],
                [
                  { className: web },
                  { id: "com.larus.nova:id/bullet_container" },
                  { desc: "Mock close", onTap: () => stage++ },
                ],
                [
                  { id: "com.larus.nova:id/bottom_sheet_title" },
                  { id: "com.larus.nova:id/bottom_sheet_close", onTap: () => stage++ },
                ],
              ][stage]!,
            },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(stage).toBe(3);
    expect(h.app.sent).toHaveLength(1);
  });
  it.each([true, false])(
    "checks only the full copied Qwen decline text; quoted=%s",
    async (quoted) => {
      const text = "Synthetic busy notification";
      const h = await syntheticHarness({
        recording: "off",
        platformCode: "qwen",
        app: { citations: [], answer: [quoted ? `A quote: ${text}` : text] },
        contract: (c) => {
          c.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
          c.completion.notices = [
            {
              marker: { text, className: "android.widget.TextView", clickable: true },
              as: "declined",
            },
          ];
        },
      });
      const outcome = await h.collect();
      expect(outcome.status).toBe(quoted ? "valid" : "failed");
      if (!quoted) expect(outcome.failureCause).toBe("platform_declined");
    },
  );
  it.each([true, false])(
    "requires an unobscured Qwen action row after scrolling back; jump works=%s",
    async (works) => {
      let covered = false;
      let jumps = 0;
      const h = await syntheticHarness({
        recording: "off",
        platformCode: "qwen",
        app: { citations: [], answer: ["Whole answer"] },
        contract: (c) => {
          c.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
          c.completion.awayFromEnd = { id: "jump" };
          c.completion.reveal = [{ tap: { id: "jump" }, optional: true }];
          c.citations.entrySwipe = { swipe: "down", max: 1 };
        },
        screen: (screen) =>
          covered
            ? {
                ...screen,
                nodes: [
                  ...screen.nodes,
                  {
                    id: "jump",
                    onTap: () => {
                      jumps++;
                      if (works) covered = false;
                    },
                  },
                ],
              }
            : screen,
      });
      h.hooks.intercept = (method) => {
        if (method === "swipe") covered = true;
      };
      const result = await h.collect();
      expect(h.app.sent).toHaveLength(1);
      expect(jumps).toBeGreaterThan(0);
      if (works) {
        expect(result.status).toBe("valid");
        expect(h.records[0]?.answerText).toBe("Whole answer");
      } else {
        expect(result.failureCause).toBe("answer_end_not_visible");
        expect(h.driverCalls()).not.toContain("readClipboard");
      }
    },
  );
  it.each(["tencent_yuanbao", "qwen"] as const)(
    "does not submit an old clipboard value on %s",
    async (platformCode) => {
      for (const updated of [true, false]) {
        const h = await syntheticHarness({
          recording: "off",
          platformCode,
          app: { citations: [], answer: ["Fresh sample"] },
          contract: (c) => {
            c.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
          },
        });
        const original = h.app.clipboard.bind(h.app);
        let reads = 0;
        vi.spyOn(h.app, "clipboard").mockImplementation(() =>
          ++reads <= 3 || !updated ? "https://example.org/stale" : original(),
        );
        const outcome = await h.collect();
        expect(h.app.sent).toHaveLength(1);
        if (updated) {
          expect(outcome.status).toBe("valid");
          expect(h.records[0]?.answerText).toBe("Fresh sample");
        } else {
          expect(outcome.failureCause).toBe("clipboard_unchanged");
          expect(h.records[0]?.answerText).toBeNull();
        }
      }
    },
  );
});

describe("one collection attempt", () => {
  it.each([
    { recording: "off" as const, activations: 1 },
    { recording: undefined, activations: 2 },
  ])(
    "activates $activations time(s) with singleActivation and recording=$recording",
    async ({ recording, activations }) => {
      const h = await syntheticHarness({ recording, features: { singleActivation: true } });
      expect((await h.collect()).status).toBe("valid");
      expect(h.drivers.opened[0]!.calls.filter((c) => c === "activateApp")).toHaveLength(
        activations,
      );
      expect(h.records[0]!.video !== null).toBe(recording !== "off");
    },
  );
  it("opens no session if the rechecked transport differs from the locked serial", async () => {
    const h = await syntheticHarness({ recording: "off" });
    expect(
      await h.collect(undefined, {
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
        lockedSerial: "previous-transport",
      }),
    ).toMatchObject({ failureCode: "device_offline", phase: "pre_send", answerId: null });
    expect(h.drivers.opened).toHaveLength(0);
    expect(h.app.sent).toEqual([]);
  });

  it.each(["warmup", "composer", "always", "send_intent", "sent"] as const)(
    "recovers an invalid reusable session at %s only once and strictly before intent",
    async (stage) => {
      const h = await syntheticHarness({ recording: "off", app: { citations: [] } });
      const open = h.drivers.open.bind(h.drivers);
      let rebuilt = 0;
      let intents = 0;
      let confirmed = 0;
      h.drivers.open = async (target) => {
        const driver = await open(target);
        const expire = () => {
          Object.defineProperty(driver, "sessionInvalid", { value: true, configurable: true });
          throw new DriverError("command_failed", undefined, "invalid session id");
        };
        if (stage === "always" || !rebuilt) {
          if (stage === "warmup" || stage === "always") driver.activateApp = async () => expire();
          if (stage === "composer") driver.setText = async () => expire();
          if (stage === "send_intent") {
            const tap = driver.tap.bind(driver);
            driver.tap = async (element, beforeClick) => {
              if (!beforeClick) return tap(element);
              await beforeClick();
              expire();
            };
          }
          if (stage === "sent") {
            const find = driver.find.bind(driver);
            driver.find = async (selector) => (confirmed ? expire() : find(selector));
          }
        }
        driver.restartSession = async () => {
          rebuilt++;
          await driver.close();
          return h.drivers.open(target);
        };
        return driver;
      };
      const outcome = await h.collect(undefined, {
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
        onSendIntent: async () => {
          intents++;
        },
        onConfirmedSend: async () => {
          confirmed++;
        },
      });
      const recovered = stage === "warmup" || stage === "composer";
      expect(rebuilt).toBe(recovered || stage === "always" ? 1 : 0);
      expect(outcome.status).toBe(recovered ? "valid" : "failed");
      expect(intents).toBe(stage === "always" ? 0 : 1);
      expect(confirmed).toBe(recovered || stage === "sent" ? 1 : 0);
      expect(h.app.sent).toHaveLength(confirmed);
      if (stage === "send_intent")
        expect(h.records[0]).toMatchObject({ phase: "post_send", sentAt: null });
    },
  );
  it.each(["trial", "timeout", "citation_failure", "unsent"] as const)(
    "records only the reached milestones of a synthetic %s attempt",
    async (stage) => {
      const h = await syntheticHarness({
        recording: "off",
        platformCode: stage === "citation_failure" ? "doubao" : "deepseek",
        app: {
          neverCompletes: stage === "timeout",
          sourceEntryDead: stage === "citation_failure",
          citations: stage === "citation_failure" ? [{ title: "合成来源" }] : [],
        },
      });
      const { records } = h;
      const leased = stage !== "trial";
      const assignedAt = h.clock.now().toISOString();
      const outcome = await h.collect(
        undefined,
        leased
          ? {
              task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
              onSendIntent: async () => {
                if (stage === "unsent") throw new AppChannelError("collection_timeout", "pre_send");
              },
              onConfirmedSend: async () => {},
            }
          : undefined,
      );
      expect(outcome.status).toBe(stage === "trial" ? "valid" : "failed");
      expect(records).toHaveLength(1);
      const record = records[0]!;
      expect(record[leased ? "leasedAt" : "scheduledAt"]?.utc).toBe(assignedAt);
      expect(record[leased ? "scheduledAt" : "leasedAt"]).toBeUndefined();
      expect(record.finishedAt?.utc).toBeDefined();
      expect(record.sentAt !== null).toBe(stage !== "unsent");
      expect(record.completedAt !== null).toBe(stage === "trial" || stage === "citation_failure");
      if (stage === "citation_failure") expect(record.failureCode).toBe("citation_incomplete");
      const reached = [
        assignedAt,
        record.startedAt.utc,
        record.sentAt?.utc,
        record.completedAt?.utc,
        record.finishedAt!.utc,
      ].filter((time): time is string => time !== undefined);
      expect(reached).toEqual([...reached].sort());
    },
  );
  it("reads an ID-less source list card by card through the slot template", async () => {
    const h = await harness({
      app: {
        sourceCards: true,
        citations: [
          { title: "合成来源一", site: "合成站点一", url: "https://source.example/1" },
          { title: "合成来源二", site: "合成站点二", url: "https://source.example/2" },
        ],
      },
      contract: (contract) => {
        const citations = contract.citations as Record<string, unknown>;
        delete citations.itemTitle;
        delete citations.itemSite;
        delete citations.itemUrl;
        citations.cards = {
          layout: [
            { name: "index", pattern: "\\d+" },
            { name: "title" },
            { name: "site" },
            { name: "url", pattern: "https?://\\S+" },
          ],
        };
      },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: "合成站点一", url: "https://source.example/1" },
      { title: "合成来源二", site: "合成站点二", url: "https://source.example/2" },
    ]);
  });

  it("reads the sources before the copy, whose clipboard preview hides the screen", async () => {
    const h = await harness({
      panelUrls: true,
      app: {
        copyOverlayMs: 6_000,
        citations: [
          { title: "合成来源一", url: "https://source.example/1" },
          { title: "合成来源二", url: "https://source.example/2" },
        ],
      },
      contract: (contract) =>
        void ((contract as { answer: unknown }).answer = {
          method: "copy",
          copy: { id: "com.larus.nova:id/msg_action_copy" },
        }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
    // With the copy first, the source entry would be hidden and the answer saved without sources.
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: null, url: "https://source.example/1" },
      { title: "合成来源二", site: null, url: "https://source.example/2" },
    ]);
    expect(record!.searchState).toMatchObject({ webSearch: "on" });
  });

  it("saves a source list only when its length is the number the App states", async () => {
    const counted = (stated: number) =>
      harness({
        panelUrls: true,
        app: {
          statedSources: stated,
          citations: [
            { title: "合成来源一", url: "https://source.example/1" },
            { title: "合成来源二", url: "https://source.example/2" },
          ],
        },
        contract: (contract) =>
          Object.assign(contract.citations, {
            count: {
              from: "panel",
              selector: { id: "com.larus.nova:id/bottom_sheet_title" },
              pattern: "参考资料\\s*(\\d+)",
            },
            // A panel without a close control is left with the back key.
            close: { back: true },
          }),
      });
    const whole = await counted(2);
    expect(await whole.collect()).toMatchObject({ status: "valid" });
    expect((await whole.records())[0]!.citations).toHaveLength(2);

    // One source is missing from what was read: nothing is saved as if it were the whole list.
    // The failed attempt retains the answer and why the source list was incomplete.
    const short = await counted(3);
    expect(await short.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await short.records())[0]).toMatchObject({
      answerText: "合成回答第一段\n合成回答第二段",
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "citation_count",
    });
    expect(short.logs.find((line) => line.event === "app_citations_unreadable")).toEqual({
      event: "app_citations_unreadable",
      batchId: BATCH,
      device: DEVICE_A,
      platform: "deepseek",
      answerId: ANSWER_IDS[0],
      cause: "citation_count",
      numbers: { stated: 3, read: 2 },
    });
    expect(short.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "citation_list_unreadable",
    });
  });

  it("does not take answer controls that show mid-answer as the end of the answer", async () => {
    const h = await harness({ app: { controlsWhileStreaming: true, generationMs: 20_000 } });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    // The whole answer, not the part that was on screen when the controls first showed.
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
    const sentAt = Date.parse(record!.sentAt!.utc);
    expect(Date.parse(record!.completedAt!.utc) - sentAt).toBeGreaterThanOrEqual(20_000);
  });

  it("presses back until a source panel without a close control is gone, a bounded number of times", async () => {
    const closing = (backs: number) =>
      harness({
        panelUrls: true,
        app: {
          sourcePanelBacks: backs,
          citations: [{ title: "合成来源一", url: "https://source.example/1" }],
        },
        contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
      });
    const twice = await closing(2);
    expect(await twice.collect()).toMatchObject({ status: "valid" });
    expect((await twice.records())[0]!.citations).toHaveLength(1);

    // A panel that stays: the sources are given up, and since the conversation does not come
    // back either, the attempt fails. The answer that was read is not saved as a sample.
    const stuck = await closing(9);
    expect(await stuck.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(stuck.logs.find((line) => line.event === "app_citations_unreadable")).toMatchObject({
      cause: "source_panel_not_closed",
    });
    expect(stuck.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    // Bounded: three presses of the read, three of the clean-up.
    expect(stuck.driverCalls().filter((call) => call === "back")).toHaveLength(6);
    const [record] = await stuck.records();
    expect(record!.citations).toEqual([]);
    expect(record!.citationsStatus).toBeUndefined();
  });

  it("scrolls back through an answer held in one view taller than the screen", async () => {
    // Inside the tall view every swipe leaves the hierarchy as it was; that is not a stuck list.
    const h = await harness({ app: { tallAnswerRows: 12, viewport: 4 } });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect((await h.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");

    // A view so tall that the question is not reached within the allowed unchanged swipes is not
    // saved as an answer.
    const endless = await harness({ app: { tallAnswerRows: 60, viewport: 4 } });
    expect(await endless.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(endless.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_list_not_moving",
    });
  });

  it("reads a long Doubao answer up to the sent bubble and returns to its completion marker", async () => {
    const h = await harness({
      platformCode: "doubao",
      panelUrls: true,
      app: {
        tallAnswerRows: 55,
        viewport: 4,
        citations: [{ title: "合成来源", url: "https://example.org/long" }],
      },
      screen: (screen) => ({
        ...screen,
        nodes: screen.nodes.map((node) =>
          node.id === "com.larus.nova:id/action_input" ? { ...node, desc: "文本输入" } : node,
        ),
      }),
      contract: (contract) => {
        contract.answer.maxSwipes = 40;
        const composer = contract.composer as Record<string, unknown>;
        composer.prepare = [
          {
            tap: { id: "com.larus.nova:id/action_input", desc: "文本输入", clickable: true },
            unless: composer.input,
          },
        ];
        contract.completion.reveal = [
          {
            tap: { id: "com.larus.nova:id/fast_button_icon", desc: "回到底部", clickable: true },
            optional: true,
          },
        ];
      },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");
    expect(h.app.sent).toEqual([QUESTION]);
    const swipes = h.drivers.opened.flatMap((driver) => driver.swipes);
    expect(swipes.filter((swipe) => swipe.direction === "down").length).toBeGreaterThan(8);
  });

  it("fails at the Doubao swipe limit when the sent question still cannot be verified", async () => {
    const h = await harness({
      platformCode: "doubao",
      app: { tallAnswerRows: 100, viewport: 4 },
      contract: (contract) => void (contract.answer.maxSwipes = 12),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
    });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_start_not_reached",
    });
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it("keeps follow-up suggestions below the answer controls out of the answer", async () => {
    const followUps = ["合成建议追问一", "合成建议追问二"];
    // Without an end marker the suggestions cannot be told from answer text.
    const open = await harness({ app: { followUps } });
    expect(await open.collect()).toMatchObject({ status: "valid" });
    expect((await open.records())[0]!.answerText).toContain("合成建议追问一");

    const bounded = await harness({
      app: { followUps },
      contract: (contract) =>
        Object.assign(contract.answer, { end: { id: "com.larus.nova:id/msg_action_copy" } }),
    });
    expect(await bounded.collect()).toMatchObject({ status: "valid" });
    expect((await bounded.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");
  });

  it("reads the stated number of sources before the row that shows it scrolls away", async () => {
    const citations = Array.from({ length: 7 }, (_, index) => ({ title: `合成来源${index + 1}` }));
    const h = await harness({
      panelUrls: true,
      app: { citations, sourcesViewport: 3, statedSourcesInList: true },
      contract: (contract) =>
        Object.assign(contract.citations, {
          count: {
            from: "panel",
            selector: { id: "com.larus.nova:id/mock_reference_count" },
            pattern: "参考\\s*(\\d+)\\s*篇资料",
          },
        }),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.citations).toHaveLength(7);
  });

  it.each([true, false])(
    "uses only a declared alternate empty screen (declared=%s)",
    async (declared) => {
      const h = await harness({
        platformCode: "doubao",
        panelUrls: true,
        app: { citations: [{ title: "合成来源", url: "https://example.org/alternate" }] },
        contract: (contract) => {
          const newConversation = contract.newConversation as Record<string, unknown>;
          const welcome = newConversation.emptyMarker;
          Object.assign(newConversation, {
            emptyMarker: { id: "com.larus.nova:id/other_welcome" },
            ...(declared ? { alternateEmptyMarker: welcome } : {}),
            emptyWhenAbsent: [{ id: "com.larus.nova:id/msg_action_regenerate" }],
          });
        },
      });
      expect((await h.collect()).status).toBe(declared ? "valid" : "failed");
      expect(h.app.sent).toHaveLength(declared ? 1 : 0);
    },
  );

  it("rejects the alternate welcome layout if a history marker is still visible", async () => {
    const h = await harness({
      contract: (contract) => {
        const newConversation = contract.newConversation as Record<string, unknown>;
        const welcome = newConversation.emptyMarker;
        Object.assign(newConversation, {
          emptyMarker: { id: "com.larus.nova:id/other_welcome" },
          alternateEmptyMarker: welcome,
          emptyWhenAbsent: [welcome],
        });
      },
    });
    expect(await h.collect()).toMatchObject({ status: "failed", phase: "pre_send" });
    expect(h.app.sent).toHaveLength(0);
    expect(h.logs).toContainEqual(expect.objectContaining({ cause: "conversation_not_empty" }));
  });

  it("recognises an empty conversation by the absence of message controls", async () => {
    const h = await harness({
      contract: (contract) => {
        const conversation = contract.newConversation as Record<string, unknown>;
        delete conversation.emptyMarker;
        conversation.emptyWhenAbsent = [{ id: "com.larus.nova:id/msg_action_regenerate" }];
      },
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(h.app.sent).toHaveLength(1);
  });

  it("does not ask in a conversation that still shows an earlier message", async () => {
    const h = await harness({
      contract: (contract) =>
        void Object.assign(contract, {
          // Steps that lead back to the conversation that was open.
          newConversation: {
            steps: [{ tap: { id: "com.larus.nova:id/back_icon" } }, { back: true }],
            emptyWhenAbsent: [{ id: "com.larus.nova:id/msg_action_regenerate" }],
          },
        }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    h.clock.advance(600_000);
    expect(await h.collect()).toMatchObject({
      answerId: ANSWER_IDS[1],
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    expect(h.app.sent).toHaveLength(1);
    expect(await h.store.readLedger()).toHaveLength(1);
    expect(
      h.logs.filter((line) => line.event === "app_attempt_failure_cause").at(-1),
    ).toMatchObject({ cause: "conversation_not_empty" });
  });

  it("does not take what an earlier copy left in the clipboard for the answer", async () => {
    const h = await harness({
      // From the second conversation on the copy control does nothing.
      app: { answers: [["合成回答甲"], ["合成回答乙"]], copyDeadFrom: 2 },
      contract: (contract) =>
        void (contract.answer = {
          method: "copy",
          copy: { id: "com.larus.nova:id/msg_action_copy" },
        }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    h.clock.advance(600_000);
    // The clipboard still holds the first answer: it is not saved as the answer to this question.
    expect(await h.collect()).toMatchObject({
      answerId: ANSWER_IDS[1],
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    const records = await h.records();
    expect(records.find((record) => record.answerId === ANSWER_IDS[0])!.answerText).toBe(
      "合成回答甲",
    );
    expect(records.find((record) => record.answerId === ANSWER_IDS[1])!.answerText).toBeNull();
    expect(
      h.logs.filter((line) => line.event === "app_attempt_failure_cause").at(-1),
    ).toMatchObject({ cause: "clipboard_unchanged" });
  });

  it("copies only with the end of the answer on screen, never from another control the selector finds", async () => {
    let sourcesRead = false;
    const h = await harness({
      app: { viewport: 4, inlineCopy: true, citations: [{ title: "合成来源一" }] },
      contract: (contract) => {
        contract.answer = {
          method: "copy",
          copy: { id: "com.larus.nova:id/msg_action_copy", pick: "last" },
        };
        // The source entry sits above the answer.
        Object.assign(contract.citations, { entrySwipe: { swipe: "down", max: 10 } });
      },
      // Once the sources were read, the App no longer offers its jump-to-end control.
      screen: (screen) => {
        const panel = screen.nodes.some(
          (node) => node.id === "com.larus.nova:id/bottom_sheet_title",
        );
        sourcesRead ||= panel;
        return sourcesRead && !panel
          ? {
              ...screen,
              nodes: screen.nodes.filter(
                (node) => node.id !== "com.larus.nova:id/fast_button_icon",
              ),
            }
          : screen;
      },
    });
    // The only copy control on screen is the code block's: its text is not the answer.
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    const [record] = await h.records();
    expect(record!.answerText).toBeNull();
    expect(record!.citations).toEqual([{ title: "合成来源一", site: null, url: null }]);
    expect(h.driverCalls()).not.toContain("readClipboard");
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
  });

  it("waits for a source list that shows after its panel and never records an opened panel as 'no sources'", async () => {
    const listAfter = (looks: number) => {
      let seen = 0;
      return harness({
        panelUrls: true,
        app: {
          citations: [
            { title: "合成来源一", url: "https://source.example/1" },
            { title: "合成来源二", url: "https://source.example/2" },
          ],
        },
        // For the first looks the open panel shows its title and close control only.
        screen: (screen) => {
          if (!screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title"))
            return screen;
          seen += 1;
          return seen > looks
            ? screen
            : { ...screen, nodes: screen.nodes.filter((node) => node.id !== undefined) };
        },
      });
    };
    const late = await listAfter(4);
    expect(await late.collect()).toMatchObject({ status: "valid" });
    expect((await late.records())[0]!.citations).toHaveLength(2);

    // AC-A16: the sample is valid without sources, and its record says "unreadable", not
    // "absent".
    const never = await listAfter(Number.POSITIVE_INFINITY);
    expect(await never.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await never.records())[0]).toMatchObject({
      answerText: "合成回答第一段\n合成回答第二段",
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_list_empty",
    });
    expect(never.logs.find((line) => line.event === "app_citations_unreadable")).toMatchObject({
      cause: "source_list_empty",
    });
  });

  it("checks a source list against the number its entry states", async () => {
    const counted = (dropLast: boolean) =>
      harness({
        panelUrls: true,
        app: {
          citations: [
            { title: "合成来源一", url: "https://source.example/1" },
            { title: "合成来源二", url: "https://source.example/2" },
          ],
        },
        contract: (contract) =>
          Object.assign(contract.citations, {
            entry: { id: "com.larus.nova:id/tv_reference_title" },
            count: { from: "entry", pattern: "参考\\s*(\\d+)\\s*篇资料" },
          }),
        // The panel shows one source fewer than the entry stated.
        screen: (screen) =>
          dropLast &&
          screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
            ? { ...screen, nodes: screen.nodes.slice(0, -1) }
            : screen,
      });
    const whole = await counted(false);
    expect(await whole.collect()).toMatchObject({ status: "valid" });
    expect((await whole.records())[0]!.citations).toHaveLength(2);

    // The one source that was read is not kept as if it were the list.
    const short = await counted(true);
    expect(await short.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await short.records())[0]).toMatchObject({
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "citation_count",
    });
    // The two numbers are logged, nothing else of the screen.
    expect(short.logs.find((line) => line.event === "app_citations_unreadable")).toMatchObject({
      cause: "citation_count",
      numbers: { stated: 2, read: 1 },
    });
    expect(JSON.stringify(short.logs)).not.toContain("篇资料");
  });

  it("joins the windows of a card list across a cut card and equal neighbours without losing a source", async () => {
    const citations = [
      { title: "合成来源一", site: "合成站点一" },
      { title: "合成来源二", site: "合成站点二" },
      { title: "合成来源三", site: "合成站点三" },
      // The same article listed twice.
      { title: "合成来源三", site: "合成站点三" },
      { title: "合成来源五", site: "合成站点五" },
      { title: "合成来源六", site: "合成站点六" },
    ];
    const h = await harness({
      // After every swipe the card above the list's top edge shows without its first line and
      // still fits the template, as another source.
      app: { sourceCards: true, cutTopCard: true, sourcesViewport: 3, citations },
      contract: (contract) => {
        const sources = contract.citations as Record<string, unknown>;
        delete sources.itemTitle;
        sources.cards = {
          layout: [{ name: "rank" }, { name: "title" }, { name: "site", optional: true }],
        };
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.citations).toEqual(
      citations.map((source) => ({ ...source, url: null })),
    );
  });

  it("leaves what the conversation shows above the sent question out of the answer", async () => {
    const h = await harness({
      screen: (screen) => ({
        ...screen,
        nodes: screen.nodes.map((node) =>
          node.id === "com.larus.nova:id/message_list"
            ? {
                ...node,
                children: [
                  { className: "android.widget.TextView", text: "合成会话提示" },
                  ...(node.children ?? []),
                ],
              }
            : node,
        ),
      }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");
  });

  it("gives a back press time to close the source panel before it looks again", async () => {
    let slowLooks = false;
    let advance: (ms: number) => void = () => undefined;
    const h = await harness({
      panelUrls: true,
      app: {
        panelCloseMs: 300,
        citations: [{ title: "合成来源一", url: "https://source.example/1" }],
      },
      contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
      // A look takes a while and returns the screen as it was when the look began.
      screen: (screen) => {
        if (slowLooks) advance(2_500);
        return screen;
      },
    });
    advance = h.clock.advance;
    h.hooks.intercept = (method) => {
      if (method === "back") slowLooks = true;
    };
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    // A second press would have landed on the conversation and left the App.
    expect(h.driverCalls().filter((call) => call === "back")).toHaveLength(1);
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(await readFile(join(directory, "ui.xml"), "utf8")).toContain(
      "com.larus.nova:id/msg_action_regenerate",
    );
  });

  it.each([false, true])(
    "times the return from a panel that closes after 300 ms (early return %s)",
    async (earlyBackReturn) => {
      const h = await syntheticHarness({
        features: { earlyBackReturn },
        recording: "off",
        panelUrls: true,
        timings: { lookupPollMs: 100 },
        app: {
          panelCloseMs: 300,
          sourcePanelOverConversation: true,
          citations: [{ title: "合成来源", url: "https://source.example/1" }],
        },
        contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
      });
      const presses: number[] = [];
      let screenshotAt: number | undefined;
      h.hooks.intercept = (method) => {
        if (method === "back") presses.push(h.clock.now().getTime());
        if (method === "screenshot" && presses.length) screenshotAt ??= h.clock.now().getTime();
      };
      expect(await h.collect()).toMatchObject({ status: "valid" });
      expect(presses).toHaveLength(1);
      expect(screenshotAt! - presses[0]!).toBe(earlyBackReturn ? 300 : 2000);
    },
  );

  it("keeps two seconds between return keys from a panel that remains visible", async () => {
    const h = await syntheticHarness({
      features: { earlyBackReturn: true },
      recording: "off",
      panelUrls: true,
      app: {
        sourcePanelBacks: 2,
        sourcePanelOverConversation: true,
        citations: [{ title: "合成来源", url: "https://source.example/1" }],
      },
      contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
    });
    const presses: number[] = [];
    h.hooks.intercept = (method) => {
      if (method === "back") presses.push(h.clock.now().getTime());
    };
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(presses).toHaveLength(2);
    expect(presses[1]! - presses[0]!).toBeGreaterThanOrEqual(2000);
  });

  it("shares the back-key interval between a source page and its containing panel", async () => {
    const h = await syntheticHarness({
      recording: "off",
      features: { earlyBackReturn: true },
      app: {
        sourcePages: true,
        citations: [{ title: "合成来源", link: "https://source.example/a" }],
      },
      contract: ({ citations }) => {
        citations.links = linksFixture();
        citations.close = { back: true };
      },
    });
    const presses: number[] = [];
    h.hooks.intercept = (method) => {
      if (method === "back") presses.push(h.clock.now().getTime());
    };
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(presses).toHaveLength(2);
    expect(presses[1]! - presses[0]!).toBeGreaterThanOrEqual(2000);
  });

  it("leaves an emulator-rejection screen in place when warm-up fails before recording", async () => {
    const h = await syntheticHarness({
      app: { blocker: { code: "emulator_rejected", when: "launch" } },
      emptyReads: 5,
      timings: { readyTimeoutMs: 100, readyPollMs: 100 },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "emulator_rejected",
      phase: "pre_send",
      answerId: null,
    });
    expect(h.records).toEqual([]);
    expect(h.driverCalls()).not.toContain("home");
    expect(h.driverCalls().at(-1)).toBe("close");
  });

  it("does not dismiss a declared popup while a verification gate covers it", async () => {
    const h = await syntheticHarness({
      recording: "off",
      app: { popup: true },
      screen: (screen) => ({
        ...screen,
        nodes: [...screen.nodes, { id: "com.larus.nova:id/mock_verification" }],
      }),
    });
    expect(await h.collect()).toMatchObject({
      failureCode: "challenge_required",
      phase: "pre_send",
    });
    expect(h.driverCalls()).not.toContain("tap");
    expect(h.driverCalls()).not.toContain("home");
    expect(h.driverCalls().at(-1)).toBe("close");
  });

  it.each([
    ["login_required", { id: "com.larus.nova:id/mock_login_wall" }],
    ["challenge_required", { id: "com.larus.nova:id/mock_verification" }],
    ["rate_limited", { text: "合成提示：操作过于频繁" }],
    ["app_crashed", undefined],
  ] as const)(
    "stops when %s replaces the panel after an early return",
    async (failureCode, marker) => {
      let returning = false;
      const input: string[] = [];
      const h = await syntheticHarness({
        features: { earlyBackReturn: true },
        recording: "off",
        panelUrls: true,
        app: { citations: [{ title: "合成来源", url: "https://source.example/1" }] },
        contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
        screen: (screen) =>
          !returning
            ? screen
            : marker
              ? { ...screen, nodes: [...screen.nodes, marker] }
              : { foreground: MOCK_FOREIGN_PACKAGE, nodes: [] },
      });
      h.hooks.intercept = (method) => {
        if (
          returning &&
          [
            "tap",
            "tapPoint",
            "back",
            "home",
            "swipe",
            "setText",
            "activateApp",
            "terminateApp",
          ].includes(method)
        )
          input.push(method);
        if (method === "back") returning = true;
      };
      expect(await h.collect()).toMatchObject({
        status: "failed",
        phase: "post_send",
        failureCode,
      });
      expect(returning).toBe(true);
      expect(input).toEqual(failureCode === "app_crashed" ? ["terminateApp", "home"] : []);
      expect(h.driverCalls().at(-1)).toBe("close");
    },
  );

  it("asks in a new conversation and records answer, sources, evidence and metadata", async () => {
    const h = await harness({
      panelUrls: true,
      app: {
        citations: [
          { title: "合成来源一", url: "https://source.example/1" },
          { title: "合成来源二", url: "https://source.example/2" },
        ],
        queries: "合成关键词",
      },
    });
    const outcome = await h.collect();
    expect(outcome).toEqual({
      answerId: ANSWER_IDS[0],
      status: "valid",
      failureCode: null,
      phase: null,
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerId: ANSWER_IDS[0],
      batchId: BATCH,
      sampleClass: "local_trial",
      channel: "consumer_app",
      scriptRevision: "test-revision",
      questionText: QUESTION,
      platformCode: "deepseek",
      package: "com.larus.nova",
      appVersion: "15.7.0",
      deviceId: DEVICE_A,
      adbSerial: "emulator-5556",
      androidVersion: "15",
      abi: "arm64-v8a",
      deviceLocale: "zh-Hans-CN",
      deviceTimezone: "Asia/Shanghai",
      accountLabel: "deepseek-a",
      status: "valid",
      answerText: "合成回答第一段\n合成回答第二段",
      citations: [
        { title: "合成来源一", site: null, url: "https://source.example/1" },
        { title: "合成来源二", site: null, url: "https://source.example/2" },
      ],
      searchState: { webSearch: "on", deepThinking: "unknown", searchQueries: ["合成关键词"] },
      screenshot: { file: "final.png" },
      uiDump: { file: "ui.xml" },
    });
    // AC-A9: the question itself was sent, once, with nothing before or after it.
    expect(record!.sentText).toBe(QUESTION);
    expect(h.app.sent).toEqual([QUESTION]);
    expect(record!.citationsStatus).toBe("read");
    expect(record).not.toHaveProperty("citationsIssue");
    // The send is in the ledger and in the limits, with the record's send time.
    expect(await h.store.readLedger()).toEqual([
      {
        answerId: ANSWER_IDS[0],
        batchId: BATCH,
        deviceId: DEVICE_A,
        platformCode: "deepseek",
        sentAt: record!.sentAt!.utc,
      },
    ]);
    expect(h.gate.counts(h.binding).bindingLast24h).toBe(1);
    expect(h.sentCallbacks()).toBe(1);
    // AC-A13: the video is named after the answer ID and its hash matches the file.
    expect(await h.recordFiles()).toEqual([
      `${ANSWER_IDS[0]}.mp4`,
      "final.png",
      "record.json",
      "ui.xml",
    ]);
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(record!.video).toMatchObject({ file: `${ANSWER_IDS[0]}.mp4`, durationMs: 95_000 });
    expect(record!.video!.sha256).toBe(await sha256File(join(directory, `${ANSWER_IDS[0]}.mp4`)));
    expect(record!.screenshot!.sha256).toBe(await sha256File(join(directory, "final.png")));
    expect((await lstat(join(directory, "ui.xml"))).mode & 0o777).toBe(0o600);
    // The recording covers the whole attempt: started before the App, stopped after reading.
    expect(Date.parse(record!.video!.startedAt)).toBeLessThanOrEqual(
      Date.parse(record!.sentAt!.utc),
    );
    expect(Date.parse(record!.video!.stoppedAt)).toBeGreaterThanOrEqual(
      Date.parse(record!.completedAt!.utc),
    );
    // The App is left on the home screen and the session is closed.
    expect(h.app.screen().foreground).toBe("com.android.launcher3");
    expect(h.drivers.opened.map((driver) => driver.closed)).toEqual([true]);
  });

  it("writes the ledger line and counts the send before tapping send", async () => {
    const h = await harness();
    const order: string[] = [];
    const append = h.store.appendLedger.bind(h.store);
    h.store.appendLedger = async (entry) => {
      order.push(`ledger:${h.app.sent.length}`);
      await append(entry);
    };
    h.hooks.intercept = (method) => {
      if (method === "tap") order.push(`tap:${h.app.sent.length}:${h.sentCallbacks()}`);
    };
    await h.collect();
    // The ledger line exists while nothing is sent yet; the tap that sends comes after it.
    const ledgerAt = order.indexOf("ledger:0");
    expect(ledgerAt).toBeGreaterThan(-1);
    expect(order[ledgerAt + 1]).toBe("tap:0:1");
    expect(order.slice(0, ledgerAt).every((step) => step === "tap:0:0")).toBe(true);
  });

  it("persists intent before a sole formal tap, then confirms the timestamp and records real device facts", async () => {
    const h = await harness({ emulators: [emulatorA({ timezone: "UTC" }), emulatorB()] });
    const order: string[] = [];
    let stamp: string | undefined;
    let expectedStamp: string | undefined;
    const result = await h.collect(undefined, {
      task: { taskId: ANSWER_IDS[1]!, leaseVersion: 2 },
      onSendIntent: async () => {
        order.push(`intent:${h.app.sent.length}`);
        h.hooks.intercept = (method) => {
          if (method === "tap" && !expectedStamp) {
            h.clock.advance(2_500);
            expectedStamp = h.clock.now().toISOString();
          }
        };
      },
      onConfirmedSend: async (at) => {
        order.push(`confirmed:${h.app.sent.length}`);
        stamp = at;
      },
    });
    expect(result.status).toBe("valid");
    expect(order).toEqual(["intent:0", "confirmed:1"]);
    expect(stamp).toBe(expectedStamp);
    expect(h.sentCallbacks()).toBe(0);
    expect(await h.records()).toMatchObject([
      { sentAt: { utc: stamp }, deviceTimezone: "UTC", sampleClass: "control_plane" },
    ]);
    expect(await h.store.readLedger()).toMatchObject([{ sentAt: stamp }]);
  });

  it("does not issue a formal send when the intent store cannot confirm durability", async () => {
    const h = await harness();
    const outcome = h.collect(undefined, {
      task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
      onSendIntent: async () => {
        throw new Error("directory sync failed");
      },
      onConfirmedSend: async () => {
        throw new Error("unexpected send confirmation");
      },
    });
    await expect(outcome).rejects.toThrow("directory sync failed");
    expect(h.app.sent).toEqual([]);
    expect(await h.store.readLedger()).toHaveLength(0);
  });

  it("does not classify an ambiguous formal tap as not sent or click again", async () => {
    const h = await harness();
    let taps = 0;
    const outcome = await h.collect(undefined, {
      task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
      onSendIntent: async () => {
        h.hooks.intercept = (method) => {
          if (method === "tap") {
            taps++;
            throw new DriverError("unreachable");
          }
        };
      },
      onConfirmedSend: async () => {
        throw new Error("must not confirm a lost tap reply");
      },
    });
    expect(taps).toBe(1);
    expect(outcome).toMatchObject({ status: "failed", phase: "post_send" });
    expect(await h.records()).toMatchObject([{ phase: "post_send", sentAt: null }]);
    expect(await h.store.readLedger()).toHaveLength(0);
  });

  it("stops a formal task at the login screen, without sending or persisting intent", async () => {
    const h = await harness({ app: { blocker: { code: "login_required", when: "launch" } } });
    const unexpected = async () => {
      throw new Error("send boundary should not be reached");
    };
    expect(
      await h.collect(undefined, {
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 2 },
        onSendIntent: unexpected,
        onConfirmedSend: unexpected,
      }),
    ).toMatchObject({ phase: "pre_send", failureCode: "login_required" });
    expect(await h.store.readLedger()).toHaveLength(0);
    expect(h.app.sent).toEqual([]);
  });

  it("logs identifiers, classes and counts only", async () => {
    const h = await harness({
      panelUrls: true,
      app: { citations: [{ title: "合成来源一", url: "https://source.example/1" }] },
    });
    await h.collect();
    const text = JSON.stringify(h.logs);
    for (const secret of [QUESTION, "合成回答", "合成来源", "合成用户", "新对话"])
      expect(text).not.toContain(secret);
    expect(h.logs.map((line) => line.event)).toEqual([
      "app_attempt_started",
      "app_attempt_sent",
      "app_screenshot_skipped",
      "app_attempt_finished",
    ]);
    expect(h.logs.at(-2)).toMatchObject({ reason: "disabled" });
    expect(h.logs.at(-1)).toMatchObject({
      status: "valid",
      citations: 1,
      citationsStatus: "read",
      answerChars: 15,
    });
  });

  it("logs the cause of a failure as fixed words, never as text from the screen", async () => {
    const blocked = await harness({
      app: { blocker: { code: "login_required", when: "launch" } },
    });
    await blocked.collect();
    expect(blocked.logs.find((line) => line.event === "app_attempt_failure_cause")).toEqual({
      event: "app_attempt_failure_cause",
      batchId: BATCH,
      device: DEVICE_A,
      platform: "deepseek",
      answerId: ANSWER_IDS[0],
      failureCode: "login_required",
      cause: "blocker_marker",
    });
    expect(JSON.stringify(blocked.logs)).not.toContain("合成登录页");

    // A failed driver command is named by its method and protocol error code only.
    const broken = await harness();
    broken.hooks.intercept = (method) => {
      if (method === "setText")
        throw new DriverError("command_failed", "elementSendKeys", "invalid element state");
    };
    expect(await broken.collect()).toMatchObject({
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    expect(broken.logs.find((line) => line.event === "app_attempt_failure_cause")).toEqual({
      event: "app_attempt_failure_cause",
      batchId: BATCH,
      device: DEVICE_A,
      platform: "deepseek",
      answerId: ANSWER_IDS[0],
      failureCode: "app_contract_changed",
      cause: "driver_command_failed",
      command: "elementSendKeys",
      errorName: "invalid element state",
    });
    const text = JSON.stringify(broken.logs);
    for (const secret of [QUESTION, "合成用户", "新对话", "你好"])
      expect(text).not.toContain(secret);
  });

  it("waits for a hierarchy that is empty right after a cold start", async () => {
    const h = await harness({ emptyReads: 2 });
    expect((await h.collect()).status).toBe("valid");
  });

  it.each([false, true])(
    "only backs out of an exact, reviewed guide without a blocker (blocked=%s)",
    async (blocked) => {
      const h = await syntheticHarness({
        recording: "off",
        app: { popup: true },
        contract: (c) => {
          c.popups = [
            {
              marker: { id: "com.larus.nova:id/tv_first_guide_title", text: "合成升级引导" },
              dismiss: { back: true },
            },
          ];
        },
        screen: (screen) =>
          blocked
            ? { ...screen, nodes: [...screen.nodes, { id: "com.larus.nova:id/mock_verification" }] }
            : screen,
      });
      const outcome = await h.collect();
      if (blocked) {
        expect(outcome.failureCode).toBe("challenge_required");
        expect(h.driverCalls()).not.toContain("back");
      } else {
        expect(outcome.status).toBe("valid");
        expect(h.driverCalls()).toContain("back");
      }
    },
  );
  it("closes a declared popup and nothing else", async () => {
    const h = await harness({ app: { popup: true } });
    expect((await h.collect()).status).toBe("valid");
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it("stitches an answer longer than one screen without gaps or duplicates", async () => {
    const answer = Array.from({ length: 9 }, (_, index) => `合成段落${index + 1}`);
    const h = await harness({
      panelUrls: true,
      app: {
        answer,
        viewport: 4,
        citations: [{ title: "合成来源一", url: "https://source.example/1" }],
      },
    });
    expect((await h.collect()).status).toBe("valid");
    const [record] = await h.records();
    expect(record!.answerText).toBe(answer.join("\n"));
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: null, url: "https://source.example/1" },
    ]);
    // Scrolling back is plain bounded swipes inside the message list.
    const swipes = h.drivers.opened[0]!.swipes;
    const back = swipes.filter((swipe) => swipe.direction === "down");
    expect(back.length).toBeGreaterThan(2);
    for (const swipe of swipes) expect(swipe.count).toBeLessThanOrEqual(MAX_SWIPES_PER_CALL);
    for (const swipe of back) expect(swipe.within).toBeDefined();
    // The final screenshot and hierarchy are taken with the end of the answer back on screen.
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    const finalScreen = await readFile(join(directory, "ui.xml"), "utf8");
    expect(finalScreen).toContain("com.larus.nova:id/msg_action_regenerate");
    expect(finalScreen).not.toContain("合成段落1&quot;");
    expect(finalScreen).not.toContain("com.larus.nova:id/bottom_sheet_title");
  });

  it("never saves a shortened answer when the start cannot be reached", async () => {
    const answer = Array.from({ length: 30 }, (_, index) => `合成段落${index + 1}`);
    const h = await harness({
      app: { answer, viewport: 4 },
      contract: (contract) => void (contract.answer.maxSwipes = 3),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect((await h.records())[0]!.answerText).toBeNull();
  });

  it("leaves the bubble with the sent text out even when the App re-spaces it", async () => {
    const question = "合成ulinktek问题，合成补充";
    const h = await harness({ question, app: { respaceBubble: true } });
    await h.collect();
    // What was sent is the question; what the bubble shows differs from it in spaces.
    expect(h.app.sent).toEqual([question]);
    expect((await h.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");
  });

  it("takes only the first view with the sent text for the question bubble", async () => {
    // The answer repeats the question as a line of its own.
    const h = await harness({ app: { answer: ["合成回答第一段", QUESTION, "合成回答第三段"] } });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect((await h.records())[0]!.answerText).toBe(`合成回答第一段\n${QUESTION}\n合成回答第三段`);
  });

  it("tells the question bubble from an answer line with the same text by the bubble's selector", async () => {
    // A long answer whose third paragraph is the question: while scrolling back, that paragraph
    // is on screen before the bubble is.
    const answer = Array.from({ length: 9 }, (_, index) =>
      index === 2 ? QUESTION : `合成段落${index + 1}`,
    );
    // By text alone the paragraph would pass for the bubble and the answer would start after it.
    const h = await harness({ app: { answer, viewport: 4 } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.answerText).toBe(answer.join("\n"));
  });

  it("reads a long source list by scrolling, with site and URL only where the panel shows them", async () => {
    const citations = Array.from({ length: 7 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      ...(index === 0 ? { site: "合成站点", url: "https://source.example/a" } : {}),
      ...(index === 1 ? { url: "不是链接" } : {}),
    }));
    const h = await harness({
      app: { citations, sourcesViewport: 3, queries: "合成关键词一、合成关键词二" },
      contract: (contract) => {
        Object.assign(contract.citations, {
          itemSite: { id: "com.larus.nova:id/mock_reference_site" },
          itemUrl: { id: "com.larus.nova:id/mock_reference_url" },
          searchQueries: { after: { id: "com.larus.nova:id/bottom_sheet_title" }, separator: "、" },
        });
      },
    });
    expect((await h.collect()).failureCode).toBe("citation_incomplete");
    const [record] = await h.records();
    expect(record!.citations).toEqual([
      { title: "合成来源1", site: "合成站点", url: "https://source.example/a" },
      // Text that is not a link is not stored as a URL.
      { title: "合成来源2", site: null, url: null },
      ...citations.slice(2).map((source) => ({ title: source.title, site: null, url: null })),
    ]);
    expect(record!.searchState!.searchQueries).toEqual(["合成关键词一", "合成关键词二"]);
  });

  it("records no sources and an unknown search state when the answer shows none", async () => {
    const h = await harness();
    await h.collect();
    const [record] = await h.records();
    expect(record!.citations).toEqual([]);
    // AC-A16: no source entry on screen is "absent", not a failed read.
    expect(record!.citationsStatus).toBe("absent");
    expect(record).not.toHaveProperty("citationsIssue");
    expect(h.logs.map((line) => line.event)).not.toContain("app_citations_unreadable");
    expect(record!.searchState).toEqual({
      webSearch: "unknown",
      deepThinking: "unknown",
      queryAvailability: "unknown",
      searchQueries: null,
    });
  });

  it.each(["valid", "tall", "wrong count", "other question", "no summary", "gate", "stuck"])(
    "reads the Yuanbao process sheet independently from citations: %s",
    async (mode) => {
      let expanded = false;
      let opened = false;
      let copied = false;
      let swipes = 0;
      const h = await syntheticHarness({
        platformCode: "tencent_yuanbao",
        app: {
          toolSteps: [{ text: "unused" }],
          toolScreenBacks: mode === "stuck" ? 10 : 1,
          citations: [{ title: "合成引用", url: "https://source.example/a" }],
        },
        panelUrls: true,
        contract: (contract) => {
          contract.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
          delete contract.citations.searchQueries;
          contract.searchState = {
            processPanel: {
              summary: "处理摘要",
              expand: "显示详情",
              detail: "查看步骤",
              panel: "步骤列表",
              count: "检索([0-9]+)次",
              query: "检索【(.+)】",
              maxSwipes: 3,
            },
          };
        },
        screen: (screen) => {
          const text = (value: string): MockNode => ({
            className: "android.widget.TextView",
            text: value,
          });
          if (screen.nodes.some((n) => n.text === "工具调用"))
            return {
              ...screen,
              nodes: [
                text("步骤列表"),
                text("检索【设备 预算】"),
                text("检索【城市管道】"),
                text("检索【城市管道】"),
                { onTap: () => {}, children: [text("检索【标题不是词】")] },
                ...(mode === "gate" ? [{ id: "com.larus.nova:id/mock_verification" }] : []),
              ],
            };
          return {
            ...screen,
            nodes: screen.nodes.map((n) => {
              if (n.id !== "com.larus.nova:id/message_list") return n;
              const tool = n.children?.find(
                (node) => node.id === "com.larus.nova:id/mock_tool_summary",
              );
              if (!tool || mode === "no summary") return n;
              // Several successive swipes through a tall text view export identical trees.
              if (mode === "tall" && copied && swipes < 2)
                return { ...n, children: [text("长正文")] };
              const action = (desc: string, onTap: () => void) => ({
                className: "android.view.View",
                desc,
                onTap,
              });
              return {
                ...n,
                children: n.children!.flatMap((child): MockNode[] => {
                  if (child !== tool) return [child];
                  return [
                    ...(mode === "other question" ? [text("另一条问题")] : []),
                    {
                      clickable: true,
                      children: [
                        text("处理摘要"),
                        action(expanded ? "已展开" : "显示详情", () => {
                          expanded = true;
                        }),
                      ],
                    },
                    ...(expanded
                      ? [
                          {
                            clickable: true,
                            children: [
                              text(mode === "wrong count" ? "检索4次" : "检索3次"),
                              action("查看步骤", () => {
                                opened = true;
                                tool.onTap!();
                              }),
                            ],
                          },
                        ]
                      : []),
                  ];
                }),
              };
            }),
          };
        },
      });
      h.hooks.intercept = (method) => {
        // A baseline read is not a copy: only hide the toolbar after the mock actually copied.
        if (method === "readClipboard" && h.app.clipboard()) copied = true;
        if (copied && method === "swipe") swipes++;
      };
      const result = await h.collect();
      if (mode === "gate" || mode === "stuck") {
        expect(result.failureCode).toBe(
          mode === "gate" ? "challenge_required" : "app_contract_changed",
        );
        if (mode === "gate") expect(h.driverCalls()).not.toContain("back");
        return;
      }
      expect(result.status).toBe("valid");
      const readable = mode === "valid" || mode === "tall";
      if (mode === "tall") expect(swipes).toBe(3);
      expect(opened).toBe(readable || mode === "wrong count");
      const record = h.records[0]!;
      expect(record.searchState).toMatchObject({
        queryAvailability: readable ? "available" : "unreadable",
        searchQueries: readable ? ["设备 预算", "城市管道"] : null,
      });
      expect(record.answerText).not.toContain("城市管道");
      expect(record.citations).toHaveLength(1);
      expect(record.citations[0]!.title).toBe("合成引用");
    },
  );

  it("distinguishes an explicit empty keyword marker from a missing keyword selector", async () => {
    const h = await harness({
      app: { citations: [{ title: "合成来源一" }] },
      contract: (contract) => {
        Object.assign(contract.citations.searchQueries as object, {
          emptyMarker: { id: "com.larus.nova:id/bottom_sheet_title" },
        });
      },
    });
    await h.collect();
    expect((await h.records())[0]!.searchState).toMatchObject({
      queryAvailability: "empty",
      searchQueries: [],
    });
  });

  it("only marks keywords as not exposed with a reviewed declaration", async () => {
    const h = await harness({
      contract: (contract) => Object.assign(contract.searchState!, { queriesNotExposed: true }),
    });
    await h.collect();
    expect((await h.records())[0]!.searchState).toMatchObject({
      queryAvailability: "not_exposed",
      searchQueries: null,
    });
  });

  it("does not take a source number for the keyword line", async () => {
    const h = await harness({ app: { citations: [{ title: "合成来源一" }] } });
    await h.collect();
    expect((await h.records())[0]!.searchState).toMatchObject({
      searchQueries: null,
      queryAvailability: "unreadable",
    });
  });

  it("reads every labeled keyword description and retains it when the source count fails", async () => {
    const h = await harness({
      app: { citations: [{ title: "合成来源" }], statedSources: 2 },
      contract: (contract) =>
        Object.assign(contract.citations, {
          count: {
            from: "panel",
            selector: { id: "com.larus.nova:id/bottom_sheet_title" },
            pattern: "([0-9]+)",
          },
          searchQueries: { selector: { descContains: "检索" }, capture: "^检索【(.*)】$" },
        }),
      screen: (screen) =>
        screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
          ? {
              ...screen,
              nodes: [
                ...screen.nodes,
                { text: "其他文字", desc: "检索【关键词一】" },
                { desc: "检索【关键词二】" },
                { desc: "检索说明" },
              ],
            }
          : screen,
    });
    await h.collect();
    expect((await h.records())[0]).toMatchObject({
      citationsStatus: "unreadable",
      searchState: { searchQueries: ["关键词一", "关键词二"], queryAvailability: "available" },
    });
  });

  it.each([
    ["检索【】", []],
    ["字段已更名", null],
  ] as const)(
    "distinguishes a disclosed empty keyword field from an unrecognized row (%s)",
    async (desc, expected) => {
      const h = await harness({
        app: { citations: [{ title: "合成来源" }] },
        contract: (contract) =>
          Object.assign(contract.citations, {
            searchQueries: { selector: { id: "keyword" }, capture: "^检索【(.*)】$" },
          }),
        screen: (screen) =>
          screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
            ? { ...screen, nodes: [...screen.nodes, { id: "keyword", desc }] }
            : screen,
      });
      await h.collect();
      expect((await h.records())[0]!.searchState).toMatchObject({
        searchQueries: expected,
        queryAvailability: expected === null ? "unreadable" : "empty",
      });
    },
  );

  it("reads the answer through the App's copy control when the contract says so", async () => {
    const h = await harness({
      contract: (contract) =>
        void (contract.answer = {
          method: "copy",
          copy: { id: "com.larus.nova:id/msg_action_copy" },
        }),
    });
    expect((await h.collect()).status).toBe("valid");
    expect((await h.records())[0]!.answerText).toBe("合成回答第一段\n合成回答第二段");
    expect(h.driverCalls()).toContain("readClipboard");
  });
});

// Keep the observed answer and source diagnosis when a required list cannot be read.
describe("source failures", () => {
  const ANSWER = "合成回答第一段\n合成回答第二段";
  const copyContract = (contract: ReturnType<typeof referenceContract>) =>
    void (contract.answer = {
      method: "copy",
      copy: { id: "com.larus.nova:id/msg_action_copy" },
    });
  const unreadable = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.filter((line) => line.event === "app_citations_unreadable");

  it("retains the failed answer when the source panel does not open", async () => {
    const h = await harness({
      app: { sourceEntryDead: true, citations: [{ title: "合成来源一" }], queries: "合成关键词" },
    });
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "failed",
      failureCode: "citation_incomplete",
      phase: "post_send",
      failureCause: "citation_list_unreadable",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      status: "failed",
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_opened",
      screenshot: { file: "failure.png" },
    });
    expect(record!.searchState!.searchQueries).toBeNull();
    expect(unreadable(h)).toEqual([
      {
        event: "app_citations_unreadable",
        batchId: BATCH,
        device: DEVICE_A,
        platform: "deepseek",
        answerId: ANSWER_IDS[0],
        cause: "source_panel_not_opened",
      },
    ]);
    // No panel on screen, so nothing was pressed to close one.
    expect(h.driverCalls()).not.toContain("back");
    // The final screen is the conversation with the end of the answer.
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(await readFile(join(directory, "ui.xml"), "utf8")).toContain(
      "com.larus.nova:id/msg_action_regenerate",
    );
  });

  it("reads the sources first and still copies the answer when they cannot be read", async () => {
    const h = await harness({
      app: { sourceEntryDead: true, citations: [{ title: "合成来源一" }] },
      contract: copyContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_opened",
    });
  });

  it("does not keep the part of a list that was still moving when the swipes ran out", async () => {
    const h = await harness({
      app: {
        sourcesViewport: 3,
        citations: Array.from({ length: 7 }, (_, index) => ({ title: `合成来源${index + 1}` })),
        queries: "合成关键词",
      },
      contract: (contract) => Object.assign(contract.citations, { maxSwipes: 1 }),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_list_still_moving",
    });
    expect(record!.searchState!.searchQueries).toEqual(["合成关键词"]);
    // The panel was left through its own close control.
    expect(h.driverCalls()).not.toContain("back");
  });

  it("leaves a panel whose close control is missing and retains the failed answer", async () => {
    const h = await harness({
      app: { missing: "sources_close", citations: [{ title: "合成来源一" }] },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "required_view_missing",
      screenshot: { file: "failure.png" },
    });
    expect(h.driverCalls().filter((call) => call === "back")).toHaveLength(1);
    // The App is still in front after that one press.
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(await readFile(join(directory, "ui.xml"), "utf8")).toContain(
      "com.larus.nova:id/msg_action_regenerate",
    );
  });

  it("records the failed driver command and fails the incomplete source read", async () => {
    const h = await harness({
      app: {
        sourcesViewport: 3,
        citations: Array.from({ length: 7 }, (_, index) => ({ title: `合成来源${index + 1}` })),
      },
    });
    // The short answer needs no scrolling, so the only swipes are those of the source list.
    h.hooks.intercept = (method) => {
      if (method === "swipe")
        throw new DriverError("command_failed", "performActions", "unknown error");
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "driver_command_failed",
      citationFailureCause: "citation_list_unreadable",
    });
    expect(unreadable(h)).toEqual([
      expect.objectContaining({
        cause: "driver_command_failed",
        command: "performActions",
        errorName: "unknown error",
      }),
    ]);
    expect(JSON.stringify(h.logs)).not.toContain("合成来源");
  });

  it("copies nothing when the conversation does not come back after a failed source read", async () => {
    const h = await harness({
      app: { sourcePanelBacks: 9, citations: [{ title: "合成来源一" }] },
      contract: (contract) => {
        copyContract(contract);
        Object.assign(contract.citations, { close: { back: true } });
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    expect(h.driverCalls()).not.toContain("readClipboard");
    expect((await h.records())[0]).toMatchObject({ answerText: null, citations: [] });
  });

  // A sheet in the conversation's own window leaves the conversation's views in the hierarchy:
  // "the end of the answer is visible" is then true with the panel still covering it.
  it("saves no sample whose source panel stays open over a conversation that is still in the hierarchy", async () => {
    const h = await harness({
      app: {
        sourcePanelOverConversation: true,
        sourcePanelBacks: 9,
        citations: [{ title: "合成来源一" }],
      },
      contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    expect(record!.citationsStatus).toBeUndefined();
    // The screen that was not saved as a sample: the panel, with the answer controls under it.
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    const screen = await readFile(join(directory, "ui.xml"), "utf8");
    expect(screen).toContain("com.larus.nova:id/bottom_sheet_title");
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
  });

  it("taps no copy control through a source panel that stays open over the conversation", async () => {
    const h = await harness({
      app: {
        sourcePanelOverConversation: true,
        sourcePanelBacks: 9,
        citations: [{ title: "合成来源一" }],
      },
      contract: (contract) => {
        copyContract(contract);
        Object.assign(contract.citations, { close: { back: true } });
      },
    });
    let tapsAfterCleanUp = 0;
    h.hooks.intercept = (method) => {
      if (method === "tap" && unreadable(h).length > 0) tapsAfterCleanUp += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    // The copy control is in the hierarchy under the panel; a tap on it would land on the panel.
    expect(tapsAfterCleanUp).toBe(0);
    expect(h.driverCalls()).not.toContain("readClipboard");
    expect((await h.records())[0]).toMatchObject({ answerText: null, citations: [] });
  });

  it("saves no sample when the source panel shows only after its read was given up", async () => {
    // The tap on the source entry takes effect late: the conversation stays on screen until the
    // answer has been copied, then the panel is there.
    let conversation: MockScreen | undefined;
    let panelShown = false;
    const h = await harness({
      app: { citations: [{ title: "合成来源一" }] },
      contract: copyContract,
      screen: (screen) => {
        if (!screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")) {
          conversation = screen;
          return screen;
        }
        return panelShown ? screen : conversation!;
      },
    });
    h.hooks.intercept = (method) => {
      if (method === "readClipboard") panelShown = true;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_opened" }]);
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    expect(record!.citationsStatus).toBeUndefined();
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(await readFile(join(directory, "ui.xml"), "utf8")).toContain(
      "com.larus.nova:id/bottom_sheet_title",
    );
  });

  it("stops pressing back when a blocker shows while a stuck source panel is being left", async () => {
    let backs = 0;
    const h = await harness({
      app: { sourcePanelBacks: 9, citations: [{ title: "合成来源一" }] },
      contract: (contract) => Object.assign(contract.citations, { close: { back: true } }),
      // Three presses of the read and one of the clean-up later, a rate-limit notice is on
      // screen; the panel's title is still in the hierarchy behind it.
      screen: (screen) =>
        backs >= 4
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [
                { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
                {
                  id: "com.larus.nova:id/bottom_sheet_title",
                  className: "android.widget.TextView",
                  text: "参考资料",
                },
              ],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") backs += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    // The notice was looked at, not backed out of: no press after it showed.
    expect(backs).toBe(4);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      failureCode: "rate_limited",
      cause: "blocker_marker",
    });
  });

  it("does not swipe for the end of the answer on a blocker that replaced a source panel being left", async () => {
    let backs = 0;
    let gesturesOnNotice = 0;
    const h = await harness({
      app: { sourcePanelBacks: 9, citations: [{ title: "合成来源一" }] },
      contract: (contract) => {
        Object.assign(contract.citations, { close: { back: true } });
        // An App whose end of answer is brought on screen by swiping.
        contract.completion.reveal = [{ swipe: "up", count: 1 }];
      },
      // The first press of the clean-up is answered with a verification screen.
      screen: (screen) =>
        backs >= 4
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [{ id: "com.larus.nova:id/mock_verification", text: "合成验证页" }],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") backs += 1;
      else if (backs >= 4 && (method === "swipe" || method === "tap")) gesturesOnNotice += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(backs).toBe(4);
    expect(gesturesOnNotice).toBe(0);
    expect((await h.records())[0]!.citationsStatus).toBeUndefined();
  });

  it("gives a blocker that shows instead of the source panel its own class", async () => {
    // The tap on the source entry is answered with a rate-limit notice.
    const h = await harness({
      app: { citations: [{ title: "合成来源一" }] },
      screen: (screen) =>
        screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [{ className: "android.widget.TextView", text: "合成提示：操作过于频繁" }],
            }
          : screen,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    // Not passed over as a source problem: the binding rests for the day.
    expect(unreadable(h)).toEqual([]);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    const [record] = await h.records();
    expect(record!.citationsStatus).toBeUndefined();
    // Nothing was pressed on that screen.
    expect(h.driverCalls()).not.toContain("back");
  });

  it("records 'not_declared' for a platform whose contract has no source section", async () => {
    const h = await harness({
      // The App shows a source entry; the contract does not know it.
      app: { citations: [{ title: "合成来源一" }] },
      contract: (contract) => void delete (contract as Record<string, unknown>).citations,
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "not_declared",
    });
    expect(record).not.toHaveProperty("citationsIssue");
    // The entry was not opened.
    expect(unreadable(h)).toEqual([]);
    expect(h.driverCalls()).not.toContain("back");
  });

  it("records 'absent' when the App itself states that there are no sources", async () => {
    const h = await harness({
      app: { statedSources: 0, citations: [{ title: "合成来源一" }] },
      // The open panel shows its title and its close control, and no source.
      screen: (screen) =>
        screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
          ? { ...screen, nodes: screen.nodes.filter((node) => node.id !== undefined) }
          : screen,
      contract: (contract) =>
        Object.assign(contract.citations, {
          count: {
            from: "panel",
            selector: { id: "com.larus.nova:id/bottom_sheet_title" },
            pattern: "参考资料\\s*(\\d+)",
          },
        }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record).toMatchObject({ citations: [], citationsStatus: "absent" });
    expect(record).not.toHaveProperty("citationsIssue");
    expect(unreadable(h)).toEqual([]);
  });
});

// design §16.6: an App whose source entry sits at the start of the answer and opens the tool
// steps of the answer; the search steps among them lead to one source list each.
describe("sources behind the tool steps of an answer", () => {
  const ANSWER = "合成回答第一段\n合成回答第二段";
  const viaContract = (contract: ReturnType<typeof referenceContract>) => {
    contract.citations = {
      entry: { textMatches: "使用 \\d+ 个工具.*", pick: "first" },
      entrySwipe: { swipe: "down", max: 40, stopWhenUnmoved: 2 },
      via: {
        panel: { text: "工具调用" },
        item: { textMatches: "搜索网页.*" },
        queryPrefix: "搜索网页",
        close: { back: true },
      },
      panel: { text: "网页搜索" },
      cards: { layout: [{ name: "title" }, { name: "site", optional: true }], sameHeight: true },
      close: { back: true },
    };
    // The search state has to come from the tool steps.
    delete (contract as Record<string, unknown>).searchState;
    (contract.answer.exclude as unknown[]).push({ id: "com.larus.nova:id/mock_tool_summary" });
  };
  // The same App read through its copy control: the sources are then read first, from the end
  // of the answer.
  const copyViaContract = (contract: ReturnType<typeof referenceContract>) => {
    viaContract(contract);
    contract.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
  };
  const SEARCH = { text: "搜索网页 合成关键词一", sources: [{ title: "合成来源一" }] };
  const OTHER_TOOL = { text: "获取数据 合成数据库" };
  const unreadable = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.filter((line) => line.event === "app_citations_unreadable");
  const failureCause = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.find((line) => line.event === "app_attempt_failure_cause");
  const backs = (h: Awaited<ReturnType<typeof harness>>) =>
    h.driverCalls().filter((call) => call === "back").length;
  const swipes = (h: Awaited<ReturnType<typeof harness>>, direction: "up" | "down") =>
    h.drivers.opened
      .flatMap((driver) => driver.swipes)
      .filter((swipe) => swipe.direction === direction);
  const finalScreen = (h: Awaited<ReturnType<typeof harness>>) =>
    readFile(join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!, "ui.xml"), "utf8");

  it("reads the list of every search step, joins them without duplicates and leaves both screens", async () => {
    const h = await harness({
      app: {
        toolSteps: [
          {
            text: "搜索网页 合成关键词一",
            sources: [{ title: "合成来源一", site: "合成站点一" }, { title: "合成来源二" }],
          },
          OTHER_TOOL,
          {
            text: "搜索网页 合成关键词二",
            sources: [{ title: "合成来源二" }, { title: "合成来源三", site: "合成站点三" }],
          },
        ],
      },
      contract: viaContract,
    });
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "failed",
      failureCode: "citation_incomplete",
      phase: "post_send",
      failureCause: "citation_url_missing",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: ANSWER, citationsStatus: "read" });
    // The source both lists show is kept once; a card without a site is a source without one.
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: "合成站点一", url: null },
      { title: "合成来源二", site: null, url: null },
      { title: "合成来源三", site: "合成站点三", url: null },
    ]);
    expect(record).not.toHaveProperty("citationsIssue");
    // A search step is there, so the answer was written with a web search.
    expect(record!.searchState).toEqual({
      webSearch: "on",
      deepThinking: "unknown",
      queryAvailability: "available",
      searchQueries: ["合成关键词一", "合成关键词二"],
    });
    // One press per list, one for the steps; the step that is no search was not opened.
    expect(backs(h)).toBe(3);
    expect(unreadable(h)).toEqual([]);
    const screen = await finalScreen(h);
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
    expect(screen).not.toContain("工具调用");
    expect(screen).not.toContain("网页搜索");
  });

  it("takes each keyword once and opens no more steps than the contract allows", async () => {
    const step = (keyword: string, title: string) => ({
      text: `搜索网页 ${keyword}`,
      sources: [{ title }],
    });
    const h = await harness({
      app: {
        toolSteps: [
          step("合成关键词一", "合成来源一"),
          // The same search again: the step is taken once.
          step("合成关键词一", "合成来源一"),
          step("合成关键词二", "合成来源二"),
          step("合成关键词三", "合成来源三"),
        ],
      },
      contract: (contract) => {
        viaContract(contract);
        Object.assign(contract.citations.via as object, { maxItems: 2 });
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.title)).toEqual(["合成来源一", "合成来源二"]);
    expect(record!.citationsPartial).toBe(true);
    expect(record!.searchState!.searchQueries).toEqual([
      "合成关键词一",
      "合成关键词二",
      "合成关键词三",
    ]);
    expect(backs(h)).toBe(3);
  });

  it("records 'absent' when the tool steps hold no search step, and leaves their screen", async () => {
    const h = await harness({ app: { toolSteps: [OTHER_TOOL] }, contract: viaContract });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: ANSWER, citations: [], citationsStatus: "absent" });
    expect(record).not.toHaveProperty("citationsIssue");
    expect(record!.searchState).toEqual({
      webSearch: "unknown",
      deepThinking: "unknown",
      queryAvailability: "unknown",
      searchQueries: null,
    });
    expect(unreadable(h)).toEqual([]);
    expect(backs(h)).toBe(1);
    expect(await finalScreen(h)).not.toContain("工具调用");
  });

  it("swipes back to an entry at the start of a long answer, further than one gesture call allows", async () => {
    const long = (max: number) =>
      harness({
        app: {
          toolSteps: [SEARCH],
          answer: Array.from({ length: 40 }, (_, index) => `合成段落${index + 1}`),
          viewport: 5,
        },
        contract: (contract) => {
          copyViaContract(contract);
          Object.assign(contract.citations.entrySwipe as object, { max });
        },
      });
    const found = await long(40);
    expect(await found.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await found.records())[0]).toMatchObject({
      citations: [{ title: "合成来源一", site: null, url: null }],
      citationsStatus: "read",
    });
    const made = swipes(found, "down");
    expect(made.length).toBeGreaterThan(MAX_SWIPES_PER_CALL);
    expect(made.length).toBeLessThan(40);
    // One swipe per call, with a look for the entry after each.
    expect(made.every((swipe) => swipe.count === 1)).toBe(true);
    // The answer was copied from its end, which the App's own control brought back.
    expect((await found.records())[0]!.answerText).toContain("合成段落40");

    // Ten swipes do not reach it, and the answer would be recorded as showing no sources.
    const short = await long(10);
    expect(await short.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect((await short.records())[0]).toMatchObject({ citations: [], citationsStatus: "absent" });
    expect(swipes(short, "down")).toHaveLength(10);
  });

  it("stops looking for the entry once the list no longer moves", async () => {
    const h = await harness({
      // An answer without tools: there is no entry anywhere.
      app: {
        answer: Array.from({ length: 12 }, (_, index) => `合成段落${index + 1}`),
        viewport: 5,
      },
      contract: copyViaContract,
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect((await h.records())[0]).toMatchObject({ citations: [], citationsStatus: "absent" });
    // Five swipes to the start of the conversation, two more that changed nothing.
    expect(swipes(h, "down")).toHaveLength(7);
    expect(unreadable(h)).toEqual([]);
  });

  it("makes every allowed swipe where it is not told to stop, as for an answer whose hierarchy never changes", async () => {
    // The whole answer is one text view: scrolling inside it leaves the hierarchy as it was.
    const tall = (entrySwipe: Record<string, unknown>, toolSteps?: MockChatOptions["toolSteps"]) =>
      harness({
        app: { tallAnswerRows: 12, viewport: 4, ...(toolSteps ? { toolSteps } : {}) },
        contract: (contract) => {
          copyViaContract(contract);
          contract.citations.entrySwipe = { swipe: "down", ...entrySwipe };
        },
      });
    const all = await tall({ max: 12 });
    expect(await all.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect((await all.records())[0]).toMatchObject({
      answerText: ANSWER,
      citationsStatus: "absent",
    });
    expect(swipes(all, "down")).toHaveLength(12);

    // With an entry above such an answer: found by swiping on through the unchanged hierarchy,
    // and missed by a contract that stops at the first swipes that change nothing.
    const found = await tall({ max: 12 }, [SEARCH]);
    expect(await found.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await found.records())[0]).toMatchObject({ citationsStatus: "read" });
    const stopped = await tall({ max: 12, stopWhenUnmoved: 2 }, [SEARCH]);
    expect(await stopped.collect()).toMatchObject({ status: "valid" });
    expect((await stopped.records())[0]).toMatchObject({ citationsStatus: "absent" });
    expect(swipes(stopped, "down").length).toBeLessThan(swipes(found, "down").length);
  });

  it("retains the answer when the tool steps do not open", async () => {
    const h = await harness({
      app: { toolSteps: [SEARCH], sourceEntryDead: true },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_opened",
      screenshot: { file: "failure.png" },
    });
    // No search step was seen.
    expect(record!.searchState!.webSearch).toBe("unknown");
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_opened" }]);
    expect(backs(h)).toBe(0);
  });

  it("records the source failure and leaves the steps when a search step does not open its list", async () => {
    const h = await harness({
      app: { toolSteps: [SEARCH], toolRowDead: true },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_opened",
    });
    // The search step already exposed its keyword.
    expect(record!.searchState).toMatchObject({ webSearch: "on", searchQueries: ["合成关键词一"] });
    expect(backs(h)).toBe(1);
    const screen = await finalScreen(h);
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
    expect(screen).not.toContain("工具调用");
  });

  it("leaves a source list that closes late and records its incomplete read", async () => {
    const h = await harness({
      app: { toolSteps: [SEARCH], sourcePanelBacks: 4 },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_closed",
    });
    // Three presses of the read; the clean-up needs one for the list and one for the steps.
    expect(backs(h)).toBe(5);
    const screen = await finalScreen(h);
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
    expect(screen).not.toContain("网页搜索");
    expect(screen).not.toContain("工具调用");
  });

  it("saves no sample over a source list that does not close", async () => {
    const h = await harness({
      app: { toolSteps: [SEARCH], sourcePanelBacks: 9 },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    // Bounded: three presses of the read, three of the clean-up, none for the steps under it.
    expect(backs(h)).toBe(6);
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    expect(record!.citationsStatus).toBeUndefined();
    expect(await finalScreen(h)).toContain("网页搜索");
  });

  it("does not take a list that closed onto the conversation for one that led back to the steps", async () => {
    const h = await harness({
      app: { toolSteps: [SEARCH], toolListExitsToChat: true },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]).toMatchObject({
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_closed",
    });
    // Nothing was left to close: a second press would have left the App.
    expect(backs(h)).toBe(1);
    expect(await finalScreen(h)).toContain("com.larus.nova:id/msg_action_regenerate");
  });

  it("retains the failure diagnosis when tool steps close late or stay open", async () => {
    const closing = (presses: number, contract = viaContract) =>
      harness({ app: { toolSteps: [SEARCH], toolScreenBacks: presses }, contract });
    const late = await closing(4);
    expect(await late.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await late.records())[0]).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_closed",
    });
    // One press for the list, three of the read for the steps, one of the clean-up.
    expect(backs(late)).toBe(5);
    expect(await finalScreen(late)).not.toContain("工具调用");

    const stuck = await closing(9);
    expect(await stuck.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(stuck)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(failureCause(stuck)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(backs(stuck)).toBe(7);
    expect((await stuck.records())[0]!.citationsStatus).toBeUndefined();
    expect(await finalScreen(stuck)).toContain("工具调用");

    // With the copy method nothing is copied through the steps that stayed.
    const uncopied = await closing(9, copyViaContract);
    expect(await uncopied.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
    });
    expect(failureCause(uncopied)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(uncopied.driverCalls()).not.toContain("readClipboard");
    expect((await uncopied.records())[0]).toMatchObject({ answerText: null, citations: [] });
  });

  // As with a source panel: tool steps shown as a sheet leave the conversation's views in the
  // hierarchy, and "the end of the answer is visible" is true with the sheet still over it.
  it("saves no sample whose tool steps stay open over a conversation that is still in the hierarchy", async () => {
    const over = (contract: (contract: ReturnType<typeof referenceContract>) => void) =>
      harness({
        app: { toolSteps: [SEARCH], toolScreenBacks: 9, sourcePanelOverConversation: true },
        contract,
      });
    const h = await over(viaContract);
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    expect(record!.citationsStatus).toBeUndefined();
    const screen = await finalScreen(h);
    expect(screen).toContain("工具调用");
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");

    // The copy control under the sheet is not tapped either.
    const uncopied = await over(copyViaContract);
    expect(await uncopied.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
    });
    expect(failureCause(uncopied)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(uncopied.driverCalls()).not.toContain("readClipboard");
  });

  it("saves no sample when the steps without a search step do not close", async () => {
    const h = await harness({
      app: { toolSteps: [OTHER_TOOL], toolScreenBacks: 9 },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
    });
    expect(unreadable(h)).toMatchObject([{ cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
  });

  it("stops pressing back when a blocker shows while the list and the steps are being left", async () => {
    let pressed = 0;
    const h = await harness({
      app: { toolSteps: [SEARCH], sourcePanelBacks: 4 },
      contract: viaContract,
      // Three presses of the read and one of the clean-up later the list is gone and a
      // rate-limit notice is on screen; the title of the steps is in the hierarchy behind it.
      screen: (screen) =>
        pressed >= 4
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [
                { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
                { className: "android.widget.TextView", text: "工具调用" },
              ],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") pressed += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    // The notice was looked at, not backed out of.
    expect(pressed).toBe(4);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    expect(failureCause(h)).toMatchObject({ failureCode: "rate_limited", cause: "blocker_marker" });
    expect((await h.records())[0]!.citationsStatus).toBeUndefined();
  });

  it("does not press back on a blocker that took the place of a list that was just read", async () => {
    // The list is read to its end (two swipes that change nothing, one export after each);
    // from the next look on, a verification screen is there instead.
    let ups = 0;
    let exported = false;
    let replaced = false;
    const h = await harness({
      app: { toolSteps: [SEARCH] },
      contract: viaContract,
      screen: (screen) =>
        replaced
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [{ id: "com.larus.nova:id/mock_verification", text: "合成验证页" }],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "swipe") ups += 1;
      else if (method === "hierarchy") exported = ups >= 2;
      else if (exported) replaced = true;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(backs(h)).toBe(0);
    // Not passed over as a source problem.
    expect(unreadable(h)).toEqual([]);
    expect((await h.records())[0]!.citationsStatus).toBeUndefined();
  });

  // One back press per screen is the way out. A press that is taken twice (or one made while a
  // screen is still on its way out) lands on the conversation and leaves it; nothing a source
  // read looks for is on screen then, and the read itself has ended well.
  it("saves no sample when the way back from the tool steps also left the conversation", async () => {
    const left = async (contract: (contract: ReturnType<typeof referenceContract>) => void) => {
      const h = await harness({ app: { toolSteps: [SEARCH] }, contract });
      let pressed = 0;
      h.hooks.intercept = (method) => {
        // The press that leaves the steps: the list took the first one.
        if (method === "back" && (pressed += 1) === 2) h.app.back();
      };
      return h;
    };
    // The answer is read from the hierarchy before its sources: it is complete by then.
    const h = await left(viaContract);
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "post_send",
    });
    expect(backs(h)).toBe(2);
    // The sources themselves were read; it is the conversation that is gone.
    expect(unreadable(h)).toEqual([]);
    expect(failureCause(h)).toMatchObject({
      failureCode: "app_crashed",
      cause: "foreground_other",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    expect(record!.citationsStatus).toBeUndefined();
    expect(await finalScreen(h)).not.toContain("com.larus.nova:id/msg_action_regenerate");

    // Steps without a search step are left by the same key: "no sources" is no licence either.
    const none = await harness({ app: { toolSteps: [OTHER_TOOL] }, contract: viaContract });
    none.hooks.intercept = (method) => {
      if (method === "back") none.app.back();
    };
    expect(await none.collect()).toMatchObject({ status: "failed", failureCode: "app_crashed" });
    expect((await none.records())[0]!.citationsStatus).toBeUndefined();

    // With the copy method nothing is copied off the screen the press led to.
    const uncopied = await left(copyViaContract);
    expect(await uncopied.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
    });
    expect(uncopied.driverCalls()).not.toContain("readClipboard");
    expect((await uncopied.records())[0]).toMatchObject({ status: "failed", answerText: null });
  });

  it("takes the rows of the tool steps only once their screen has stopped changing", async () => {
    // The screen shows its title first; its rows are there two looks later.
    let looks = 0;
    const h = await harness({
      app: {
        toolSteps: [
          { text: "搜索网页 合成关键词一", sources: [{ title: "合成来源一" }] },
          { text: "搜索网页 合成关键词二", sources: [{ title: "合成来源二" }] },
        ],
      },
      contract: viaContract,
      screen: (screen) => {
        if (!screen.nodes.some((node) => node.text === "工具调用")) return screen;
        looks += 1;
        // First the title alone, then the title with the first row, then everything.
        const shown = looks <= 2 ? 1 : looks === 3 ? 2 : screen.nodes.length;
        return { ...screen, nodes: screen.nodes.slice(0, shown) };
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    // Neither "no sources" from the first look nor the first row alone from the second.
    expect(record).toMatchObject({ citationsStatus: "read" });
    expect(record!.citations.map((source) => source.title)).toEqual(["合成来源一", "合成来源二"]);
    expect(record!.searchState).toMatchObject({
      webSearch: "on",
      searchQueries: ["合成关键词一", "合成关键词二"],
    });
    expect(backs(h)).toBe(3);
  });

  it("does not tap the next search step on a blocker that shows over the steps", async () => {
    // Back from the first list, a rate-limit notice is over the steps; their title and rows
    // are still in the hierarchy under it.
    let pressed = 0;
    let tapsOnNotice = 0;
    const h = await harness({
      app: {
        toolSteps: [
          { text: "搜索网页 合成关键词一", sources: [{ title: "合成来源一" }] },
          { text: "搜索网页 合成关键词二", sources: [{ title: "合成来源二" }] },
        ],
      },
      contract: viaContract,
      screen: (screen) =>
        pressed >= 1 && screen.nodes.some((node) => node.text === "工具调用")
          ? {
              ...screen,
              nodes: [
                { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
                ...screen.nodes,
              ],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") pressed += 1;
      else if (method === "tap" && pressed >= 1) tapsOnNotice += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    // The notice was looked at: no row was tapped under it and it was not backed out of.
    expect(tapsOnNotice).toBe(0);
    expect(pressed).toBe(1);
    expect(unreadable(h)).toEqual([]);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    expect((await h.records())[0]!.citationsStatus).toBeUndefined();
  });

  it("opens a search step by comparing its text, never by a lookup built from it", async () => {
    // A keyword as a model may search for it: quotes and a backslash, which the selector
    // syntax of the device would have to carry unharmed.
    const keyword = '合成"关键词"\\一';
    const row = `搜索网页 ${keyword}`;
    const h = await harness({
      app: { toolSteps: [{ text: row, sources: [{ title: "合成来源一" }] }] },
      contract: viaContract,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      citations: [{ title: "合成来源一", site: null, url: null }],
      citationsStatus: "read",
    });
    expect(record!.searchState!.searchQueries).toEqual([keyword]);
    // Every lookup carries conditions of the contract only.
    const lookups = h.drivers.opened.flatMap((driver) => driver.lookups);
    expect(lookups.length).toBeGreaterThan(0);
    expect(JSON.stringify(lookups)).not.toContain("关键词");
    expect(lookups).toContainEqual({ textMatches: "搜索网页.*" });
  });

  it("leaves the list and the steps through their own close controls where the contract names them", async () => {
    // Both screens carry a close control here; the back key is not needed.
    const CLOSE = "合成关闭";
    const h = await harness({
      app: {
        toolSteps: [
          { text: "搜索网页 合成关键词一", sources: [{ title: "合成来源一" }] },
          { text: "搜索网页 合成关键词二", sources: [{ title: "合成来源二" }] },
        ],
      },
      contract: (contract) => {
        viaContract(contract);
        Object.assign(contract.citations, { close: { desc: CLOSE } });
        Object.assign(contract.citations.via as object, { close: { desc: CLOSE } });
      },
      screen: (screen, app) =>
        screen.nodes.some((node) => node.text === "工具调用" || node.text === "网页搜索")
          ? { ...screen, nodes: [{ desc: CLOSE, onTap: () => app.back() }, ...screen.nodes] }
          : screen,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ citationsStatus: "read" });
    expect(record!.citations.map((source) => source.title)).toEqual(["合成来源一", "合成来源二"]);
    expect(backs(h)).toBe(0);
    const screen = await finalScreen(h);
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
    expect(screen).not.toContain(CLOSE);
  });

  it("reads every card of a short list whose first and last card carry the list's padding", async () => {
    // The whole list is on screen. Its two ends are taller than the cards between them and, in
    // a list this short, as many or more: they are not the measure for a whole card.
    const padded = (title: string) => ({ title, cardHeight: 190 });
    for (const sources of [
      [padded("合成来源一"), { title: "合成来源二", site: "合成站点二" }, padded("合成来源三")],
      [
        padded("合成来源一"),
        { title: "合成来源二" },
        { title: "合成来源三", site: "合成站点三" },
        padded("合成来源四"),
      ],
    ]) {
      const h = await harness({
        app: { toolSteps: [{ text: "搜索网页 合成关键词一", sources }] },
        contract: viaContract,
      });
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
      });
      const [record] = await h.records();
      expect(record).toMatchObject({ citationsStatus: "read" });
      expect(record!.citations.map((source) => source.title)).toEqual(
        sources.map((source) => source.title),
      );
    }
  });

  it("does not read the half card at the edge of a list of equally tall cards", async () => {
    const citations = [
      { title: "合成来源一", site: "合成站点一" },
      // A whole card that shows no site.
      { title: "合成来源二" },
      { title: "合成来源三", site: "合成站点三" },
      { title: "合成来源四", site: "合成站点四" },
      { title: "合成来源五", site: "合成站点五" },
      { title: "合成来源六", site: "合成站点六" },
    ];
    const list = (sameHeight: boolean) =>
      harness({
        // A swipe moves the list by a screen; above the list's top edge the card that just left
        // still shows its title, as a lower card.
        app: {
          equalCards: true,
          cutTopCard: true,
          sourcesPageSwipe: true,
          sourcesViewport: 3,
          citations,
        },
        contract: (contract) => {
          const sources = contract.citations;
          delete sources.itemTitle;
          delete sources.searchQueries;
          Object.assign(sources, {
            panel: { text: "参考资料" },
            close: { back: true },
            cards: {
              layout: [{ name: "title" }, { name: "site", optional: true }],
              ...(sameHeight ? { sameHeight: true } : {}),
            },
          });
        },
      });
    const whole = await list(true);
    expect(await whole.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await whole.records())[0]!.citations).toEqual(
      citations.map((source) => ({ title: source.title, site: source.site ?? null, url: null })),
    );

    // Without it the half card fits the template as a source of its own, without a site, and
    // the third source is in the list twice.
    const misread = await list(false);
    expect(await misread.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const titles = (await misread.records())[0]!.citations.map((source) => source.title);
    expect(titles.filter((title) => title === "合成来源三")).toHaveLength(2);
    expect((await misread.records())[0]!.citations).toContainEqual({
      title: "合成来源三",
      site: null,
      url: null,
    });
  });
});

// design §16.7: an App whose answer shows two source lists behind two entries. The sources the
// answer cites sit behind an entry at its end that opens a panel stating their number; the
// pages its search steps returned sit behind the tool steps at its start. The contract
// declares one path for each and both are read, in the order written.
describe("several source lists of one answer", () => {
  const ANSWER = "合成回答第一段\n合成回答第二段";
  const SEARCH_ENTRY = "使用 \\d+ 个工具.*";
  type Contract = ReturnType<typeof referenceContract>;
  const twoPaths = (contract: Contract) => {
    const cited = {
      label: "cited",
      ...contract.citations,
      itemUrl: { id: "com.larus.nova:id/mock_reference_url" },
      count: {
        from: "panel",
        selector: { id: "com.larus.nova:id/bottom_sheet_title" },
        pattern: "参考资料\\s*(\\d+)",
      },
    };
    const search = {
      label: "search",
      entry: { textMatches: SEARCH_ENTRY, pick: "first" },
      entrySwipe: { swipe: "down", max: 40, stopWhenUnmoved: 2 },
      via: {
        panel: { text: "工具调用" },
        item: { textMatches: "搜索网页.*" },
        queryPrefix: "搜索网页",
        close: { back: true },
      },
      panel: { text: "网页搜索" },
      cards: { layout: [{ name: "title" }, { name: "site", optional: true }], sameHeight: true },
      close: { back: true },
    };
    (contract as { citations: unknown }).citations = [cited, search];
    // The search state has to come from the paths.
    delete (contract as Record<string, unknown>).searchState;
    (contract.answer.exclude as unknown[]).push({ id: "com.larus.nova:id/mock_tool_summary" });
  };
  // The path of the given label, to change it.
  const path = (contract: Contract, label: "cited" | "search") =>
    (contract.citations as unknown as Record<string, unknown>[]).find(
      (item) => item.label === label,
    )!;
  const copyTwoPaths = (contract: Contract) => {
    twoPaths(contract);
    contract.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
  };
  // The cited panel is left by the back key, as a panel without a close control is.
  const citedLeftByBack = (contract: Contract) => {
    twoPaths(contract);
    path(contract, "cited").close = { back: true };
  };
  const OTHER_TOOL = { text: "获取数据 合成数据库" };
  // Two cited sources behind the entry at the end of the answer; three pages behind two search
  // steps at its start. "合成来源二" is in both lists, "合成来源三" in both search steps.
  const APP: Omit<MockChatOptions, "now"> = {
    sourceEntryAtEnd: true,
    statedSources: 2,
    citations: [
      { title: "合成来源一", url: "https://source.example/1" },
      { title: "合成来源二", url: "https://source.example/2" },
    ],
    queries: "合成关键词一",
    toolSteps: [
      {
        text: "搜索网页 合成关键词一",
        sources: [{ title: "合成来源二" }, { title: "合成来源三", site: "合成站点三" }],
      },
      OTHER_TOOL,
      {
        text: "搜索网页 合成关键词二",
        sources: [{ title: "合成来源三", site: "合成站点三" }, { title: "合成来源四" }],
      },
    ],
  };
  const cited = (title: string) => ({
    title,
    site: null,
    url: title === "合成来源一" ? "https://source.example/1" : "https://source.example/2",
    list: "cited",
  });
  const CITED = [cited("合成来源一"), cited("合成来源二")];
  const SEARCHED = [
    { title: "合成来源二", site: null, url: null, list: "search" },
    { title: "合成来源三", site: "合成站点三", url: null, list: "search" },
    { title: "合成来源四", site: null, url: null, list: "search" },
  ];
  type Harness = Awaited<ReturnType<typeof harness>>;
  const unreadable = (h: Harness) =>
    h.logs.filter((line) => line.event === "app_citations_unreadable");
  const failureCause = (h: Harness) =>
    h.logs.find((line) => line.event === "app_attempt_failure_cause");
  const backs = (h: Harness) => h.driverCalls().filter((call) => call === "back").length;
  const finalScreen = (h: Harness) =>
    readFile(join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!, "ui.xml"), "utf8");
  // Whether the entry of the search path was ever looked for.
  const lookedForSearchEntry = (h: Harness) =>
    h.drivers.opened
      .flatMap((driver) => driver.lookups)
      .some((selector) => selector.textMatches === SEARCH_ENTRY);
  const PANEL = "com.larus.nova:id/bottom_sheet_title";
  const showsPanel = (screen: MockScreen) => screen.nodes.some((node) => node.id === PANEL);

  it.each([1, 5])(
    "keeps Kimi tool queries separate from the cited sources (limit %i)",
    async (maxItems) => {
      const h = await syntheticHarness({
        platformCode: "kimi",
        app: APP,
        contract: (contract) => {
          twoPaths(contract);
          const search = path(contract, "search");
          search.searchResultsOnly = true;
          Object.assign(search.via as object, { maxItems });
        },
      });
      expect((await h.collect()).status).toBe("valid");
      expect(h.records[0]).toMatchObject({
        searchState: {
          searchQueries: ["合成关键词一", "合成关键词二"],
          queryAvailability: "available",
        },
        citationLists: [
          { label: "cited", count: 2 },
          { label: "search", searchResultsOnly: true, count: maxItems === 1 ? 2 : 3 },
        ],
      });
      expect(h.records[0]).not.toHaveProperty("citationsPartial");
    },
  );

  it("persists the search-only role without losing the search list or its keywords", async () => {
    const h = await harness({
      app: APP,
      contract: (contract) => {
        twoPaths(contract);
        path(contract, "search").searchResultsOnly = true;
      },
    });
    expect((await h.collect()).status).toBe("valid");
    const [record] = await h.records();
    expect(record!.citations).toEqual([...CITED, ...SEARCHED]);
    expect(record!.citationLists).toEqual([
      { label: "cited", status: "read", count: 2 },
      { label: "search", status: "read", count: 3, searchResultsOnly: true },
    ]);
    expect(record!.searchState?.searchQueries).toEqual(["合成关键词一", "合成关键词二"]);
  });

  it("records a truncated search-only list while keeping the cited list complete", async () => {
    const h = await harness({
      app: APP,
      contract: (contract) => {
        twoPaths(contract);
        const search = path(contract, "search");
        search.searchResultsOnly = true;
        Object.assign(search.via as object, { maxItems: 1 });
      },
    });
    expect((await h.collect()).status).toBe("valid");
    const [record] = await h.records();
    expect(record!.citationLists).toEqual([
      { label: "cited", status: "read", count: 2 },
      { label: "search", status: "read", count: 2, searchResultsOnly: true, partial: true },
    ]);
    expect(record).not.toHaveProperty("citationsPartial");
    expect(record!.searchState).toMatchObject({
      searchQueries: ["合成关键词一", "合成关键词二"],
      queryAvailability: "available",
    });
  });

  it("reads both lists in the order written and names the list of every source", async () => {
    const h = await harness({ app: APP, contract: twoPaths });
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "failed",
      failureCode: "citation_incomplete",
      phase: "post_send",
      failureCause: "citation_url_missing",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: ANSWER, citationsStatus: "read" });
    expect(record).not.toHaveProperty("citationsIssue");
    // The source both lists show is kept once for each; the one two search steps show is kept
    // once within its list.
    expect(record!.citations).toEqual([...CITED, ...SEARCHED]);
    expect(record!.citationLists).toEqual([
      { label: "cited", status: "read", count: 2 },
      { label: "search", status: "read", count: 3 },
    ]);
    // The keyword both paths give is kept once; a search step is there, so web search is on.
    expect(record!.searchState).toEqual({
      webSearch: "on",
      deepThinking: "unknown",
      queryAvailability: "available",
      searchQueries: ["合成关键词一", "合成关键词二"],
    });
    expect(unreadable(h)).toEqual([]);
    expect(h.logs.find((line) => line.event === "app_attempt_finished")).toMatchObject({
      citations: 5,
      citationsStatus: "read",
    });
    // This failed sample does not close the cell for future runs.
    expect(pendingCells([QUESTION], ["deepseek"], await h.records())).toEqual([
      { platformCode: "deepseek", questionText: QUESTION },
    ]);
    // The cited panel was left through its own control; one press per search list and one for
    // the steps.
    expect(backs(h)).toBe(3);
    const screen = await finalScreen(h);
    expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
    for (const left of [PANEL, "工具调用", "网页搜索"]) expect(screen).not.toContain(left);
  });

  it("reads both lists before the copy, from the end of a long answer and from its start", async () => {
    const h = await harness({
      app: {
        ...APP,
        answer: Array.from({ length: 12 }, (_, index) => `合成段落${index + 1}`),
        viewport: 8,
        // With the copy before either list, its clipboard preview would hide that list's entry
        // and the list would be recorded as "absent".
        copyOverlayMs: 6_000,
      },
      contract: copyTwoPaths,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations).toEqual([...CITED, ...SEARCHED]);
    expect(record).toMatchObject({
      citationsStatus: "read",
      citationLists: [
        { label: "cited", status: "read", count: 2 },
        { label: "search", status: "read", count: 3 },
      ],
    });
    // The cited entry was on screen when the answer completed; the search entry was swiped to.
    const down = h.drivers.opened
      .flatMap((driver) => driver.swipes)
      .filter((swipe) => swipe.direction === "down");
    expect(down.length).toBeGreaterThan(0);
    // The answer was copied from its end, brought back after the second list.
    expect(record!.answerText).toBe(
      Array.from({ length: 12 }, (_, index) => `合成段落${index + 1}`).join("\n"),
    );
    expect(await finalScreen(h)).toContain("com.larus.nova:id/msg_action_regenerate");
  });

  it.each([
    ["its panel does not open", { panelEntryDead: true }, "source_panel_not_opened", {}],
    [
      "its length is not the stated number",
      { statedSources: 3 },
      "citation_count",
      { numbers: { stated: 3, read: 2 } },
    ],
  ] as const)(
    "leaves a first list out when %s and still reads the second",
    async (_, app, issue, detail) => {
      const h = await harness({
        // The cited panel is a sheet over the conversation: while it is open, the entry of the
        // search path is in the hierarchy under it and a tap on it opens nothing. The search
        // list can only be read once the first path has left its panel.
        app: { ...APP, queries: "合成关键词零", sourcePanelOverConversation: true, ...app },
        contract: twoPaths,
      });
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
      });
      const [record] = await h.records();
      expect(record).toMatchObject({
        status: "failed",
        answerText: ANSWER,
        citationsStatus: "read",
      });
      expect(record).not.toHaveProperty("citationsIssue");
      expect(record!.citations).toEqual(SEARCHED);
      expect(record!.citationLists).toEqual([
        { label: "cited", status: "unreadable", issue, count: 0 },
        { label: "search", status: "read", count: 3 },
      ]);
      // The cited panel exposed its keyword only when it opened.
      expect(record!.searchState!.searchQueries).toEqual(
        issue === "citation_count"
          ? ["合成关键词零", "合成关键词一", "合成关键词二"]
          : ["合成关键词一", "合成关键词二"],
      );
      expect(unreadable(h)).toEqual([
        {
          event: "app_citations_unreadable",
          batchId: BATCH,
          device: DEVICE_A,
          platform: "deepseek",
          answerId: ANSWER_IDS[0],
          list: "cited",
          cause: issue,
          ...detail,
        },
      ]);
      const screen = await finalScreen(h);
      expect(screen).toContain("com.larus.nova:id/msg_action_regenerate");
      for (const left of [PANEL, "工具调用", "网页搜索"]) expect(screen).not.toContain(left);
    },
  );

  it("keeps the first list when the second cannot be read, and leaves the second's screens", async () => {
    const h = await harness({ app: { ...APP, toolRowDead: true }, contract: twoPaths });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: ANSWER, citationsStatus: "read" });
    expect(record).not.toHaveProperty("citationsIssue");
    expect(record!.citations).toEqual(CITED);
    expect(record!.citationsPartial).toBe(true);
    expect(record!.citationLists).toEqual([
      { label: "cited", status: "read", count: 2 },
      { label: "search", status: "unreadable", issue: "source_panel_not_opened", count: 0 },
    ]);
    // Both search keywords were visible before the first list failed to open.
    expect(record!.searchState).toMatchObject({
      webSearch: "on",
      searchQueries: ["合成关键词一", "合成关键词二"],
    });
    expect(unreadable(h)).toMatchObject([{ list: "search", cause: "source_panel_not_opened" }]);
    // The steps were left by the clean-up.
    expect(backs(h)).toBe(1);
    expect(await finalScreen(h)).not.toContain("工具调用");
  });

  it("records 'unreadable' with the cause of the first list when neither can be read", async () => {
    const h = await harness({
      app: { ...APP, statedSources: 3, toolRowDead: true },
      contract: twoPaths,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      status: "failed",
      answerText: ANSWER,
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "citation_count",
      citationLists: [
        { label: "cited", status: "unreadable", issue: "citation_count", count: 0 },
        { label: "search", status: "unreadable", issue: "source_panel_not_opened", count: 0 },
      ],
    });
    expect(record!.searchState!.searchQueries).toEqual(["合成关键词一", "合成关键词二"]);
    expect(unreadable(h)).toMatchObject([
      { list: "cited", cause: "citation_count" },
      { list: "search", cause: "source_panel_not_opened" },
    ]);
    expect(await finalScreen(h)).toContain("com.larus.nova:id/msg_action_regenerate");
  });

  it("records 'absent' when the answer shows neither list", async () => {
    // No cited sources, and tool steps without a search step.
    const h = await harness({ app: { toolSteps: [OTHER_TOOL] }, contract: twoPaths });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record).toMatchObject({
      answerText: ANSWER,
      citations: [],
      citationsStatus: "absent",
      citationLists: [
        { label: "cited", status: "absent", count: 0 },
        { label: "search", status: "absent", count: 0 },
      ],
    });
    expect(record).not.toHaveProperty("citationsIssue");
    expect(record!.searchState).toEqual({
      webSearch: "unknown",
      deepThinking: "unknown",
      queryAvailability: "unknown",
      searchQueries: null,
    });
    expect(unreadable(h)).toEqual([]);
    expect(await finalScreen(h)).not.toContain("工具调用");
  });

  it("records 'read' when the answer shows only one of the lists", async () => {
    const h = await harness({ app: { toolSteps: APP.toolSteps }, contract: twoPaths });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: ANSWER, citationsStatus: "read" });
    expect(record!.citations).toEqual(SEARCHED);
    expect(record!.citationLists).toEqual([
      { label: "cited", status: "absent", count: 0 },
      { label: "search", status: "read", count: 3 },
    ]);
    expect(unreadable(h)).toEqual([]);
  });

  it("stops at a blocker that shows while the first list's panel is being left", async () => {
    let pressed = 0;
    let gesturesOnNotice = 0;
    const h = await harness({
      app: { ...APP, sourcePanelBacks: 9 },
      contract: citedLeftByBack,
      // Three presses of the read and one of the clean-up later, a rate-limit notice is on
      // screen; the panel's title is still in the hierarchy behind it.
      screen: (screen) =>
        pressed >= 4
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [
                { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
                { id: PANEL, className: "android.widget.TextView", text: "参考资料 2" },
              ],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") pressed += 1;
      else if (pressed >= 4 && (method === "tap" || method === "swipe")) gesturesOnNotice += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    expect(failureCause(h)).toMatchObject({ failureCode: "rate_limited", cause: "blocker_marker" });
    // The notice was looked at only, and the second list was not started under it.
    expect(pressed).toBe(4);
    expect(gesturesOnNotice).toBe(0);
    expect(lookedForSearchEntry(h)).toBe(false);
    expect(unreadable(h)).toMatchObject([{ list: "cited", cause: "source_panel_not_closed" }]);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", citations: [] });
    expect(record).not.toHaveProperty("citationsStatus");
    expect(record).not.toHaveProperty("citationLists");
  });

  it("does not look for the second entry on a blocker that shows after the first list was read", async () => {
    let panelSeen = false;
    let noticeShown = false;
    let gesturesOnNotice = 0;
    const h = await harness({
      app: APP,
      contract: twoPaths,
      // Once the cited panel has been open and is closed again, a verification screen shows.
      screen: (screen) => {
        if (showsPanel(screen)) panelSeen = true;
        else if (panelSeen) noticeShown = true;
        return noticeShown
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [{ id: "com.larus.nova:id/mock_verification", text: "合成验证页" }],
            }
          : screen;
      },
    });
    h.hooks.intercept = (method) => {
      if (noticeShown && (method === "tap" || method === "swipe" || method === "back"))
        gesturesOnNotice += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(gesturesOnNotice).toBe(0);
    expect(lookedForSearchEntry(h)).toBe(false);
    expect(unreadable(h)).toEqual([]);
    expect((await h.records())[0]).not.toHaveProperty("citationLists");
  });

  it("saves no sample over a panel of the first list that stays open, and starts no second list", async () => {
    const h = await harness({
      app: { ...APP, sourcePanelBacks: 9 },
      contract: citedLeftByBack,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ list: "cited", cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(lookedForSearchEntry(h)).toBe(false);
    const [record] = await h.records();
    expect(record).toMatchObject({
      status: "failed",
      citations: [],
      screenshot: { file: "failure.png" },
    });
    expect(record).not.toHaveProperty("citationsStatus");
    expect(record).not.toHaveProperty("citationLists");
    expect(await finalScreen(h)).toContain(PANEL);
  });

  it("saves no sample over tool steps of the second list that stay open, though the first was read", async () => {
    const h = await harness({ app: { ...APP, toolScreenBacks: 9 }, contract: twoPaths });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ list: "search", cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    const [record] = await h.records();
    // The local failure retains the list that was already read.
    expect(record).toMatchObject({
      status: "failed",
      citations: CITED,
      screenshot: { file: "failure.png" },
    });
    expect(record).not.toHaveProperty("citationsStatus");
    expect(record).not.toHaveProperty("citationLists");
    expect(await finalScreen(h)).toContain("工具调用");
  });

  it("saves no sample when the panel of a list that was given up shows after the other list was read", async () => {
    // The tap on the cited entry takes effect late: its panel is over the conversation once
    // the search list has been read and both of its screens were left.
    let pressed = 0;
    const h = await harness({
      app: { ...APP, panelEntryDead: true, toolSteps: [APP.toolSteps![0]!] },
      contract: twoPaths,
      screen: (screen) =>
        pressed >= 2
          ? {
              ...screen,
              nodes: [
                ...screen.nodes,
                { id: PANEL, className: "android.widget.TextView", text: "参考资料 2" },
              ],
            }
          : screen,
    });
    h.hooks.intercept = (method) => {
      if (method === "back") pressed += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    // The sources as a whole were read: it is the list that failed which must not leave its
    // panel on a sample.
    expect(unreadable(h)).toMatchObject([{ list: "cited", cause: "source_panel_not_opened" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    const [record] = await h.records();
    expect(record).toMatchObject({ status: "failed", screenshot: { file: "failure.png" } });
    // A failure carries neither the source status nor the list states; the sources it had read
    // by then still name their list.
    expect(record).not.toHaveProperty("citationsStatus");
    expect(record).not.toHaveProperty("citationLists");
    expect(record!.citations).toEqual(SEARCHED.slice(0, 2));
  });

  // The paths in the other order: the search path, read from the start of the answer, comes
  // first, and the cited path's entry is at the end of the answer.
  const searchFirst = (contract: Contract) => {
    copyTwoPaths(contract);
    (contract.citations as unknown as unknown[]).reverse();
  };

  it("finds the second entry at the end of a long answer after a first list read from its start", async () => {
    const answer = Array.from({ length: 12 }, (_, index) => `合成段落${index + 1}`);
    const h = await harness({ app: { ...APP, answer, viewport: 8 }, contract: searchFirst });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    // The order written is the order of the record.
    expect(record!.citations).toEqual([...SEARCHED, ...CITED]);
    expect(record).toMatchObject({
      answerText: answer.join("\n"),
      citationsStatus: "read",
      citationLists: [
        { label: "search", status: "read", count: 3 },
        { label: "cited", status: "read", count: 2 },
      ],
    });
    expect(record!.searchState!.searchQueries).toEqual(["合成关键词一", "合成关键词二"]);
    expect(unreadable(h)).toEqual([]);
    expect(await finalScreen(h)).toContain("com.larus.nova:id/msg_action_regenerate");
  });

  // One back press per screen is the way out of the steps. A press too many leaves the
  // conversation, and on a real App that does not lead to the launcher but to another screen of
  // the same App, which no look for a crash or blocker tells from the conversation.
  it.each([
    ["copy", searchFirst],
    [
      "hierarchy",
      (contract: Contract) => {
        twoPaths(contract);
        (contract.citations as unknown as unknown[]).reverse();
      },
    ],
  ] as const)(
    "starts no second list on the screen a back press too many led to (%s)",
    async (method, contract) => {
      let pressed = 0;
      let left = false;
      let gesturesElsewhere = 0;
      const h = await harness({
        app: APP,
        contract,
        // The App's list of conversations; one of its views is found by the cited path's entry.
        screen: (screen) =>
          left
            ? {
                foreground: MOCK_PACKAGE,
                nodes: [
                  { className: "android.widget.TextView", text: "合成历史对话" },
                  { id: "com.larus.nova:id/ll_reference_title", onTap: () => undefined },
                ],
              }
            : screen,
      });
      h.hooks.intercept = (call) => {
        // One press per search list; the third leaves the steps, and the conversation with them.
        if (call === "back" && (pressed += 1) === 3) left = true;
        else if (left && (call === "tap" || call === "swipe" || call === "back"))
          gesturesElsewhere += 1;
      };
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "app_contract_changed",
        phase: "post_send",
      });
      expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
      // The entry that screen shows was not tapped (the contract's way back to the end of the
      // answer found nothing to act on there), and the cited path was not begun: it is neither
      // read nor "unreadable".
      expect(gesturesElsewhere).toBe(0);
      expect(unreadable(h)).toEqual([]);
      expect(h.driverCalls()).not.toContain("readClipboard");
      const [record] = await h.records();
      expect(record).toMatchObject({
        status: "failed",
        citations: SEARCHED,
        screenshot: { file: "failure.png" },
        ...(method === "copy" ? { answerText: null } : {}),
      });
      expect(record).not.toHaveProperty("citationsStatus");
      expect(record).not.toHaveProperty("citationLists");
    },
  );

  it("does not start a second list while the conversation is not back after a first that failed", async () => {
    let pressed = 0;
    let left = false;
    let gesturesElsewhere = 0;
    const h = await harness({
      // The cited panel is still there after the three presses of its read, which gives up;
      // the press of the clean-up closes it and is taken a second time by the conversation.
      app: { ...APP, sourcePanelBacks: 4 },
      contract: (contract) => {
        citedLeftByBack(contract);
        contract.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
      },
      screen: (screen) =>
        left
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [
                { className: "android.widget.TextView", text: "合成历史对话" },
                { className: "android.widget.TextView", text: "使用 2 个工具，合成说明" },
              ],
            }
          : screen,
    });
    h.hooks.intercept = (call) => {
      if (call === "back" && (pressed += 1) === 4) left = true;
      else if (left && (call === "tap" || call === "swipe" || call === "back"))
        gesturesElsewhere += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(unreadable(h)).toMatchObject([{ list: "cited", cause: "source_panel_not_closed" }]);
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(gesturesElsewhere).toBe(0);
    expect(lookedForSearchEntry(h)).toBe(false);
    expect(h.driverCalls()).not.toContain("readClipboard");
  });

  it("starts no second list when a kept part of the first one left the conversation", async () => {
    // Task with a `citationRule`: the cited entry opens a browser, whose address is kept as one of
    // the two stated sources, and the App comes back on another of its screens.
    const browser = "com.android.browser";
    let shown: "conversation" | "browser" | "elsewhere" = "conversation";
    const h = await harness({
      app: APP,
      contract: (contract) => {
        copyTwoPaths(contract);
        Object.assign(path(contract, "cited"), {
          entry: { id: "com.larus.nova:id/tv_reference_title" },
          count: { from: "entry", pattern: "([0-9]+)" },
        });
      },
      screen: (screen) => {
        if (shown === "browser")
          return {
            foreground: browser,
            nodes: [{ id: browser + ":id/url", text: "https://source.example/1" }],
          };
        if (shown === "elsewhere")
          return {
            foreground: MOCK_PACKAGE,
            nodes: [{ className: "android.widget.TextView", text: "使用 2 个工具，合成说明" }],
          };
        const entry = (node: MockNode): MockNode =>
          node.id?.endsWith("/tv_reference_title")
            ? { ...node, onTap: () => void (shown = "browser") }
            : { ...node, children: node.children?.map(entry) };
        return { ...screen, nodes: screen.nodes.map(entry) };
      },
    });
    const open = h.drivers.open.bind(h.drivers);
    h.drivers.open = async (target) => {
      const driver = await open(target);
      driver.beginExternalTab = async () => ({
        closeOwned: async () => true,
        dispose: async () => {},
      });
      const activate = driver.activateApp.bind(driver);
      driver.activateApp = async (pkg) => {
        if (shown === "browser") shown = "elsewhere";
        await activate(pkg);
      };
      return driver;
    };
    const outcome = await h.collect(undefined, {
      task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
      onSendIntent: async () => {},
      onConfirmedSend: async () => {},
      citationRule: { minUsablePercent: 80 },
    });
    expect(shown).toBe("elsewhere");
    expect(outcome).toMatchObject({ status: "failed", failureCode: "app_contract_changed" });
    expect(failureCause(h)).toMatchObject({ cause: "answer_end_not_visible" });
    expect(unreadable(h)).toMatchObject([{ list: "cited" }]);
    expect(lookedForSearchEntry(h)).toBe(false);
  });

  it("merges the keywords of several lists, each once", async () => {
    const h = await harness({
      // The cited panel's keyword line names one keyword twice; the search steps repeat it.
      app: { ...APP, queries: "合成关键词一、合成关键词零、合成关键词一" },
      contract: (contract) => {
        twoPaths(contract);
        Object.assign(path(contract, "cited").searchQueries as object, { separator: "、" });
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.searchState!.searchQueries).toEqual([
      "合成关键词一",
      "合成关键词零",
      "合成关键词二",
    ]);
  });

  // A contract with one path writes what it always wrote: the keyword line as the panel shows
  // it. Real panels repeat a keyword (research/driver-spike.md §11).
  it("keeps the keyword line of a single path as the panel shows it", async () => {
    const h = await harness({
      app: {
        citations: [{ title: "合成来源一" }],
        queries: "合成关键词一、合成关键词二、合成关键词一",
      },
      contract: (contract) =>
        void Object.assign(contract.citations.searchQueries as object, { separator: "、" }),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.searchState!.searchQueries).toEqual([
      "合成关键词一",
      "合成关键词二",
      "合成关键词一",
    ]);
  });

  // A contract with one path writes what it always wrote: no list on a source, no list states,
  // no list in the log.
  it("names no list where the contract declares one path", async () => {
    const one = async (app: Omit<MockChatOptions, "now">) => {
      const h = await harness({ app });
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
      });
      const stored = await readFile(
        join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!, "record.json"),
        "utf8",
      );
      expect(stored).not.toContain('"list"');
      expect(stored).not.toContain("citationLists");
      return h;
    };
    const read = await one({ citations: [{ title: "合成来源一" }, { title: "合成来源二" }] });
    expect((await read.records())[0]).toMatchObject({
      citations: [
        { title: "合成来源一", site: null, url: null },
        { title: "合成来源二", site: null, url: null },
      ],
      citationsStatus: "read",
    });
    const failed = await one({ sourceEntryDead: true, citations: [{ title: "合成来源一" }] });
    expect((await failed.records())[0]).toMatchObject({
      citations: [],
      citationsStatus: "unreadable",
      citationsIssue: "source_panel_not_opened",
    });
    expect(unreadable(failed)).toHaveLength(1);
    expect(unreadable(failed)[0]).not.toHaveProperty("list");
  });
});

// Task 11-24: the link of every source, read through its page's "copy link".
describe("links of the sources", () => {
  // The App's own parameters as the real App appends them; every address is a placeholder.
  const APP = LINK_APP_PARAMS.map((name) => `${name}=1`).join("&");
  const wrapped = (target: string) =>
    `https://${LINK_WRAPPER_HOST}/?scene=im&target=${encodeURIComponent(target)}&aid=1`;
  const linked = (
    app: Omit<MockChatOptions, "now">,
    links: Record<string, unknown> = {},
    options: Omit<HarnessOptions, "app" | "contract"> = {},
  ) =>
    harness({
      recording: "off",
      ...options,
      app: { sourcePages: true, ...app },
      contract: (contract) => void (contract.citations.links = { ...linksFixture(), ...links }),
    });
  const linkLines = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.filter((line) => String(line.event).startsWith("app_citation_link"));
  const missing = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.filter((line) => line.event === "app_citation_link_missing");
  const summary = (h: Awaited<ReturnType<typeof harness>>) =>
    h.logs.find((line) => line.event === "app_citation_links");
  // Nothing a screen showed reaches a log line: no title and no address.
  const expectNoScreenText = (h: Awaited<ReturnType<typeof harness>>) => {
    const text = JSON.stringify(h.logs);
    expect(text).not.toContain("合成来源");
    expect(text).not.toContain("example");
    expect(text).not.toContain(LINK_WRAPPER_HOST);
  };

  it.each([
    ["plain text", false, "summary", true],
    ["reviewed reply\uFFFC", true, "summary", true],
    ["unknown\uFFFC", true, "summary", false],
    ["unknown\uFFFC", false, "summary", false],
    ["", false, "summary", false],
    ["no search", false, "question", true],
    ["no anchor", false, "missing", false],
  ] as const)(
    "checks Qwen inline evidence (%s, clickable span=%s, start=%s)",
    async (text, span, start, ok) => {
      const h = await syntheticHarness({
        platformCode: "qwen",
        recording: "off",
        app: { citations: start === "summary" ? [{ title: "Search hit" }] : [] },
        screen: (screen) => ({
          ...screen,
          nodes: [
            { id: "header" },
            ...(start === "question" ? [{ id: "span", text: QUESTION }] : []),
            { id: "span", text, hasClickableSpan: span },
            { id: "space" },
            { id: "composer" },
            ...screen.nodes,
          ],
        }),
        contract: (c) => {
          c.answer = { method: "copy", copy: { id: "com.larus.nova:id/msg_action_copy" } };
          c.citations.inlineFootnotes = {
            textView: { id: "span" },
            header: { id: "header" },
            composer: { id: "composer" },
            diameterPx: 27,
            fill: 219,
            maxWindows: 2,
            searchSummary: { replyAction: { text: "reviewed reply\uFFFC" } },
          };
        },
      });
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.screenshotBytes = async () => PNG.sync.write(new PNG({ width: 96, height: 480 }));
        driver.tapPoint = async () => {
          throw Error("a reply is not a footnote");
        };
        return driver;
      };
      const outcome = await h.collect();
      expect(h.app.sent).toHaveLength(1);
      if (ok) {
        expect(outcome.status).toBe("valid");
        expect(h.records[0]).toMatchObject({
          citationsStatus: "absent",
          citations: [],
          searchState: { webSearch: start === "summary" ? "on" : "unknown" },
        });
      } else expect(outcome.failureCode).toBe("citation_incomplete");
    },
  );

  it.each([false, true])(
    "reads each Qwen footnote sheet and retains its links if a later sheet fails (%s)",
    async (failNext) => {
      const picture = new PNG({ width: 96, height: 230 });
      picture.data.fill(246);
      for (const center of failNext ? [32, 68] : [32]) {
        for (let y = 137; y <= 163; y++) {
          for (let x = center - 13; x <= center + 13; x++) {
            if (Math.hypot(x - center, y - 150) > 13) continue;
            const shade = Math.abs(x - center) < 2 && Math.abs(y - 150) < 5 ? 104 : 219;
            const pixel = 4 * (y * picture.width + x);
            picture.data.fill(shade, pixel, pixel + 3);
          }
        }
      }
      const urls = ["https://example.com/expired/1", "https://example.com/expired/2"];
      // Windows cannot open the POSIX-only evidence root. Keep the same record and
      // failure assertions there, and the on-disk round trip on supported hosts.
      const setup = process.platform === "win32" ? syntheticHarness : harness;
      const h = await setup({
        platformCode: "qwen",
        recording: "off",
        app: {
          sourcePages: true,
          pageReturnsToChat: true,
          citations: urls.map((link, i) => ({ title: `网页 ${i}`, link })),
        },
        screen: (screen) => ({
          ...screen,
          nodes: [
            { id: "header" },
            { id: "span", hasClickableSpan: true, text: "带脚注的文字" },
            { id: "space" },
            { id: "composer" },
            ...screen.nodes,
          ],
        }),
        contract: ({ citations }) => {
          citations.inlineFootnotes = {
            textView: { id: "span" },
            header: { id: "header" },
            composer: { id: "composer" },
            diameterPx: 27,
            fill: 219,
            maxWindows: 2,
            ...(failNext ? { searchSummary: {} } : {}),
          };
          citations.links = linksFixture();
        },
      });
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.screenshotBytes = async () => PNG.sync.write(picture);
        driver.tapPoint = async (x, y) => {
          if (failNext && x === 68) return;
          expect([x, y]).toEqual([32, 150]);
          const [entry] = await driver.find({ id: "com.larus.nova:id/ll_reference_title" });
          await driver.tap(entry!);
        };
        return driver;
      };
      const outcome = await h.collect();
      expect(outcome).toMatchObject(
        failNext ? { status: "failed", failureCode: "citation_incomplete" } : { status: "valid" },
      );
      const [record] = typeof h.records === "function" ? await h.records() : h.records;
      expect(record!.citations.map(({ url }) => url)).toEqual(urls);
      if (failNext)
        expect(record).toMatchObject({ citationsPartial: true, citationsStatus: "unreadable" });
      expect(h.app.sent).toEqual([QUESTION]);
    },
  );

  it("dismisses Android's Open with dialog and reads the underlying source page", async () => {
    const h = await linked(
      {
        citations: [{ title: "合成网页", link: "https://source.example/original", openWith: true }],
      },
      { openWith: { id: "android:id/title", text: "打开方式" } },
    );
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations).toMatchObject([
      { url: "https://source.example/original" },
    ]);
  });

  it.each(["doubao", "kimi"] as const)(
    "reads the address of the reviewed default browser reached directly from a %s row",
    async (platformCode) => {
      const destination = "https://example.com/unavailable";
      const browser = "com.example.browser";
      const address = { id: `${browser}:id/address` };
      let focused = false;
      const rule = { package: browser, address, chooserOption: { text: "浏览器" } };
      const h = await harness({
        recording: "off",
        platformCode,
        app: {
          sourcePages: true,
          equalCards: platformCode === "kimi",
          citations: [{ title: "合成网页", site: "合成站点", opensApp: "returns" }],
        },
        contract: ({ citations }) => {
          if (platformCode === "kimi") {
            delete citations.itemTitle;
            citations.panel = { text: "参考资料" };
            citations.cards = { layout: [{ name: "title" }, { name: "site" }] };
            citations.close = { back: true };
            citations.links = { page: address, close: { back: true }, browserAddress: rule };
          } else {
            citations.links = {
              ...linksFixture(),
              openWith: {
                marker: { id: "android:id/title", text: "打开方式" },
                browser: rule,
              },
            };
          }
        },
        screen: (screen) =>
          screen.foreground !== MOCK_FOREIGN_PACKAGE
            ? screen
            : {
                foreground: browser,
                nodes: [
                  {
                    ...address,
                    text: focused ? destination : "example.com",
                    onTap: () => {
                      focused = true;
                    },
                  },
                  { text: "网页无法打开" },
                ],
              },
      });
      const open = h.drivers.open.bind(h.drivers);
      let observations = 0;
      h.drivers.open = async (target) => {
        const driver = await open(target);
        // This driver provides LDPlayer cleanup, but not for this other reviewed browser.
        driver.beginExternalTab = async () => {
          ++observations;
          return undefined;
        };
        return driver;
      };
      const outcome = await h.collect();
      expect(outcome, JSON.stringify(h.logs)).toMatchObject({ status: "valid" });
      expect((await h.records())[0]!.citations[0]).toMatchObject({ url: destination });
      expect(focused).toBe(true);
      expect(observations).toBe(0);
    },
  );

  it.each(["miss", "existing", "timeout", "blocked", "capture failed", "close failed"] as const)(
    "scopes optional browser tab cleanup to its citation (%s)",
    async (mode) => {
      const browser = "com.android.browser";
      const field = { id: "browser.address" };
      const url = "https://source.example/article";
      const value =
        mode === "blocked"
          ? "https://person:secret@source.example/"
          : mode === "timeout"
            ? "unreadable"
            : url;
      let generation = 0;
      const requests: { generation: number; address?: string }[] = [];
      const disposed: number[] = [];
      const h = await linked(
        {
          citations: [
            { title: "合成来源", opensApp: "returns", deadTaps: mode === "miss" ? 1 : 0 },
          ],
        },
        {
          openWith: {
            marker: { id: "android:id/title" },
            browser: { package: browser, address: field, chooserOption: { text: "浏览器" } },
          },
        },
        {
          screen: (screen) =>
            screen.foreground === MOCK_FOREIGN_PACKAGE
              ? { foreground: browser, nodes: [{ ...field, text: value, onTap: () => {} }] }
              : screen,
        },
      );
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.beginExternalTab = async (pkg) => {
          expect(pkg).toBe(browser);
          expect(await driver.foregroundPackage()).toBe(MOCK_PACKAGE);
          const current = ++generation;
          if (mode === "capture failed") throw new Error("unavailable");
          return {
            closeOwned: async (address) => {
              requests.push({ generation: current, address });
              expect(await driver.foregroundPackage()).toBe(browser);
              expect(disposed).not.toContain(current);
              if (mode === "close failed") throw new Error("unavailable");
              // The real driver leaves reused tabs in place; successful dismissal can also
              // reveal another browser tab, so the adapter must restore the App in either case.
            },
            dispose: async () => {
              disposed.push(current);
            },
          };
        };
        const back = driver.back.bind(driver);
        driver.back = async () => {
          expect(await driver.foregroundPackage()).not.toBe(browser);
          await back();
        };
        const activate = driver.activateApp.bind(driver);
        driver.activateApp = async (pkg) => {
          if ((await driver.foregroundPackage()) === browser && pkg === MOCK_PACKAGE) h.app.back();
          await activate(pkg);
        };
        return driver;
      };
      const outcome = await h.collect();
      expect(generation).toBeGreaterThan(0);
      expect(disposed.length).toBe(mode === "capture failed" ? 0 : generation);
      if (mode === "blocked" || mode === "timeout") {
        expect((await h.records())[0]!.citations[0]!.url).toBeNull();
        if (mode === "blocked") expect(requests).toEqual([]);
        else {
          expect(requests.length).toBeGreaterThan(0);
          expect(requests.every((r) => r.address === undefined)).toBe(true);
        }
      } else {
        expect(outcome).toMatchObject({ status: "valid" });
        expect((await h.records())[0]!.citations[0]!.url).toBe(url);
        if (mode === "miss") expect(generation).toBe(3);
        expect(requests).toEqual(mode === "capture failed" ? [] : [{ generation, address: url }]);
      }
    },
  );

  it("retains a single external URL as partial when a three-source list entry opens a browser", async () => {
    const browser = "com.android.browser";
    const address = "https://source.example/first";
    let external = false;
    let closes = 0;
    const h = await harness({
      recording: "off",
      app: { citations: [{ title: "First" }, { title: "Second" }, { title: "Third" }] },
      contract: ({ citations }) => {
        citations.entry = { id: "com.larus.nova:id/tv_reference_title" };
        citations.count = { from: "entry", pattern: "([0-9]+)" };
      },
      screen: (screen) => {
        if (external)
          return {
            foreground: browser,
            nodes: [{ id: browser + ":id/url", text: address, onTap: () => {} }],
          };
        const entry = (node: MockNode): MockNode =>
          node.id?.endsWith("/tv_reference_title")
            ? {
                ...node,
                onTap: () => {
                  expect(node.text).toContain("3");
                  external = true;
                },
              }
            : { ...node, children: node.children?.map(entry) };
        return { ...screen, nodes: screen.nodes.map(entry) };
      },
    });
    const open = h.drivers.open.bind(h.drivers);
    h.drivers.open = async (target) => {
      const driver = await open(target);
      driver.beginExternalTab = async () => ({
        closeOwned: async (value) => {
          expect(value).toBe(address);
          ++closes;
          return true;
        },
        dispose: async () => {},
      });
      const activate = driver.activateApp.bind(driver);
      driver.activateApp = async (pkg) => {
        external = false;
        await activate(pkg);
      };
      return driver;
    };
    const result = await h.collect();
    expect(closes).toBe(1);
    expect(result).toMatchObject({ status: "failed", failureCode: "citation_incomplete" });
    expect((await h.records())[0]).toMatchObject({
      citationsPartial: true,
      citationsStatus: "unreadable",
      citations: [{ title: null, site: null, url: address }],
    });
  });
  it.each(["owned", "existing", "close failed"] as const)(
    "restores the App when a share-based citation opens a browser directly (%s)",
    async (mode) => {
      const browser = "com.android.browser";
      const url = "https://source.example/login";
      const closes: string[] = [];
      const h = await linked(
        {
          citations: [
            { title: "First", opensApp: "returns" },
            { title: "Second", opensApp: "returns" },
          ],
        },
        {},
        {
          screen: (screen) =>
            screen.foreground === MOCK_FOREIGN_PACKAGE
              ? {
                  foreground: browser,
                  nodes: [
                    { id: browser + ":id/url", text: url, onTap: () => {} },
                    {
                      id: "com.larus.nova:id/mock_login_wall",
                      text: "Login",
                      onTap: () => {
                        throw new Error("login_tapped");
                      },
                    },
                  ],
                }
              : screen,
        },
      );
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.beginExternalTab = async () => ({
          closeOwned: async (address) => {
            if (address) closes.push(address);
            return mode === "existing" ? undefined : mode === "owned";
          },
          dispose: async () => {},
        });
        const activate = driver.activateApp.bind(driver);
        driver.activateApp = async (pkg) => {
          if ((await driver.foregroundPackage()) === browser && pkg === MOCK_PACKAGE) h.app.back();
          await activate(pkg);
        };
        const back = driver.back.bind(driver);
        driver.back = async () => {
          expect(await driver.foregroundPackage()).not.toBe(browser);
          await back();
        };
        return driver;
      };
      await h.collect();
      const record = (await h.records())[0]!;
      expect(record.citations.map((c) => c.url)).toEqual(
        mode === "existing" ? [null, null] : mode === "owned" ? [url, url] : [url, null],
      );
      expect(closes.length).toBe(mode === "close failed" ? 1 : mode === "existing" ? 4 : 2);
    },
  );

  it("opens the matched card for equal titles from different sites", async () => {
    const h = await harness({
      recording: "off",
      app: {
        equalCards: true,
        sourcePages: true,
        citations: [
          { title: "合成同名", site: "甲", link: "https://source.example/a" },
          { title: "合成同名", site: "乙", link: "https://source.example/b" },
        ],
      },
      contract: (contract) => {
        const path = contract.citations as Record<string, unknown>;
        delete path.itemTitle;
        path.panel = { text: "参考资料" };
        path.cards = { layout: [{ name: "title" }, { name: "site" }] };
        path.links = linksFixture();
        path.close = { back: true };
      },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(record!.citations).toMatchObject([
      { site: "甲", url: "https://source.example/a" },
      { site: "乙", url: "https://source.example/b" },
    ]);
  });

  it("copies each Kimi card's address on an error page and reopens the same citation list", async () => {
    const urls = Array.from({ length: 6 }, (_, i) => `https://source.example/unavailable/${i + 1}`);
    const h = await harness({
      platformCode: "kimi",
      recording: "off",
      app: {
        equalCards: true,
        sourcePages: true,
        pageReturnsToChat: "via_error",
        sourcesViewport: 3,
        citations: urls.map((link, index) => ({
          title: `合成来源 ${index + 1}`,
          site: "合成网站",
          link,
        })),
      },
      screen: (screen) => ({
        ...screen,
        nodes: screen.nodes.map((node) =>
          node.id === "com.larus.nova:id/btn_share"
            ? { ...node, className: "android.widget.ImageView", desc: "titleImage" }
            : node,
        ),
      }),
      contract: (contract) => {
        const path = contract.citations;
        delete path.itemTitle;
        path.panel = { text: "参考资料" };
        path.cards = { layout: [{ name: "title" }, { name: "site" }] };
        path.close = { back: true };
        const share = {
          className: "android.widget.ImageView",
          desc: "titleImage",
          clickable: true,
        };
        path.links = {
          page: share,
          share,
          copy: { className: "android.widget.TextView", text: "复制链接" },
          close: { back: true },
          reopenFromAnswer: { backIf: { className: "android.widget.ImageView", desc: "error" } },
        };
      },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations.map(({ url }) => url)).toEqual(urls);
    expect(h.app.pagesOpened).toHaveLength(6);
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it("keeps the copied login jump as evidence while storing the Alibaba product URL", async () => {
    const path = "/product-detail/Synthetic-Item_12345678901.html";
    const target = `https://www.alibaba.com:443${path}/_____tmd_____/page/login_jump?rand=a&_lgt_=${"x".repeat(655)}&uuid=b`;
    const copied = `https://login.alibaba.com/mini_login.htm?isMobile=true&return_url=${encodeURIComponent(target)}`;
    const h = await linked(
      { citations: [{ title: "合成来源", link: copied }] },
      {},
      { platformCode: "doubao" },
    );
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations).toMatchObject([
      { url: `https://www.alibaba.com${path}`, link: { copied, restored: true } },
    ]);
    expect(JSON.stringify(h.logs)).not.toContain("_lgt_");
  });

  it("reads the link of every source, restores it offline and keeps what was copied", async () => {
    const h = await linked({
      // Two rows on screen at a time, so the list is scrolled back and read screen by screen.
      sourcesViewport: 2,
      shareSlideMs: 800,
      linkOverlayMs: 3_000,
      citations: [
        { title: "合成来源一", link: `https://example.com/a?id=1&${APP}` },
        { title: "合成来源二", link: wrapped(`https://example.org/b?${APP}#part`) },
        { title: "合成来源三", link: "https://example.net/c" },
        { title: "合成来源四", link: wrapped("合成文字") },
        { title: "合成来源五", link: `https://example.com/e?${APP}` },
      ],
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    const [record] = await h.records();
    expect(record!.citations).toEqual([
      {
        title: "合成来源一",
        site: null,
        url: "https://example.com/a?id=1",
        link: { copied: `https://example.com/a?id=1&${APP}`, restored: true },
      },
      {
        title: "合成来源二",
        site: null,
        url: "https://example.org/b#part",
        link: { copied: wrapped(`https://example.org/b?${APP}#part`), restored: true },
      },
      {
        title: "合成来源三",
        site: null,
        url: "https://example.net/c",
        link: { copied: "https://example.net/c", restored: true },
      },
      // A redirect without a web address in it: the copied text, marked as not restored.
      {
        title: "合成来源四",
        site: null,
        url: wrapped("合成文字"),
        link: { copied: wrapped("合成文字"), restored: false },
      },
      {
        title: "合成来源五",
        site: null,
        url: "https://example.com/e",
        link: { copied: `https://example.com/e?${APP}`, restored: true },
      },
    ]);
    expect(record!.citationsStatus).toBe("read");
    // Every page once, in the order of the list.
    expect(h.app.pagesOpened).toEqual([
      "合成来源一",
      "合成来源二",
      "合成来源三",
      "合成来源四",
      "合成来源五",
    ]);
    // Read to its end (two swipes without effect), back to the top and no further: a swipe
    // towards the start of a list already at its top would drag the panel itself. Then one
    // swipe per screen.
    expect(
      h.drivers.opened.flatMap((driver) => driver.swipes).map((swipe) => swipe.direction),
    ).toEqual(["up", "up", "up", "up", "up", "down", "down", "down", "up", "up", "up"]);
    expect(missing(h)).toEqual([]);
    expect(summary(h)).toEqual({
      event: "app_citation_links",
      answerId: ANSWER_IDS[0],
      total: 5,
      withUrl: 5,
      restored: 4,
      elapsedMs: expect.any(Number),
    });
    expectNoScreenText(h);
  });

  it("taps a title again that opened nothing, and goes on after one that never opens", async () => {
    const h = await linked({
      citations: [
        { title: "合成来源一", link: "https://example.com/1", deadTaps: 1 },
        { title: "合成来源二", link: "https://example.com/2", deadTaps: Infinity },
        { title: "合成来源三", link: "https://example.com/3" },
      ],
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations.map((source) => [source.url, source.link])).toEqual([
      ["https://example.com/1", { copied: "https://example.com/1", restored: true }],
      [null, { issue: "page_not_opened" }],
      ["https://example.com/3", { copied: "https://example.com/3", restored: true }],
    ]);
    expect(missing(h)).toEqual([
      {
        event: "app_citation_link_missing",
        answerId: ANSWER_IDS[0],
        index: 2,
        issue: "page_not_opened",
      },
    ]);
    expect(summary(h)).toMatchObject({ total: 3, withUrl: 2, restored: 2 });
    expect(summary(h)).not.toHaveProperty("stoppedBy");
    expectNoScreenText(h);
  });

  it.each([false, true])(
    "verifies a source already on the clipboard through a fresh copy (system share %s)",
    async (systemShare) => {
      const url = "https://source.example/already-copied";
      const h = await linked(
        {
          citations: [
            {
              title: "已复制的来源",
              link: url,
              ...(systemShare ? { systemShare: "dismisses" as const } : {}),
            },
          ],
        },
        systemShare ? { systemShare: systemShareFixture() } : {},
      );
      h.app.writeClipboardMarker(url);
      expect(await h.collect()).toMatchObject({ status: "valid" });
      expect((await h.records())[0]!.citations[0]!.url).toBe(url);
      expect(h.driverCalls().filter((call) => call === "writeClipboardMarker")).toHaveLength(1);
      expect(h.app.sent).toEqual([QUESTION]);
    },
  );

  it("does not reuse a previous URL for an identically titled source when its own copy misses", async () => {
    const first = "https://source.example/first";
    const h = await linked({
      citations: [
        { title: "同名来源", site: "同站点", link: first },
        {
          title: "同名来源",
          site: "同站点",
          link: "https://source.example/second",
          copyMisses: 30,
        },
      ],
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.citations.map(({ url }) => url)).toEqual([first, null]);
    expect(h.driverCalls().filter((call) => call === "writeClipboardMarker")).toHaveLength(1);
  });

  it.each([false, true])(
    "does not attribute a previous row's delayed copy to a later row whose copy missed (early return %s)",
    async (earlyBackReturn) => {
      const previous = "https://source.example/previous";
      const h = await syntheticHarness({
        features: { earlyBackReturn },
        platformCode: "doubao",
        recording: "off",
        app: {
          sourcePages: true,
          citations: [
            { title: "合成甲", link: previous },
            { title: "合成乙", copyMisses: Infinity },
          ],
        },
        contract: (contract) => void (contract.citations.links = linksFixture()),
      });
      const clipboard = h.app.clipboard.bind(h.app);
      let secondReads = 0;
      h.app.clipboard = () => {
        if (h.app.pagesOpened.at(-1) !== "合成乙") return "";
        // The first read is the second row's baseline. Only after its failed tap does
        // Android deliver the first row's pending copy.
        return ++secondReads === 1 ? "" : clipboard();
      };
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
      });
      expect(secondReads).toBeGreaterThan(1);
      expect(h.records[0]!.citations.map((row) => row.url)).toEqual([null, null]);
    },
  );

  it.each([true, false])(
    "waits through an empty clipboard read without accepting the previous source (fresh=%s)",
    async (fresh) => {
      const first = "https://example.com/a";
      const second = "https://example.com/b";
      const h = await linked(
        {
          citations: [
            { title: "合成甲", link: first },
            { title: "合成乙", link: second, ...(!fresh ? { copyMisses: Infinity } : {}) },
          ],
        },
        {},
        { platformCode: "doubao" },
      );
      const clipboard = h.app.clipboard.bind(h.app);
      let reads = 0;
      h.app.clipboard = () => {
        if (h.app.pagesOpened.at(-1) === "合成乙" && ++reads === 2) return "";
        return clipboard();
      };
      expect((await h.collect()).status).toBe(fresh ? "valid" : "failed");
      expect((await h.records())[0]!.citations.map((row) => row.url)).toEqual([
        first,
        fresh ? second : null,
      ]);
      if (fresh) expect(h.app.pagesOpened).toEqual(["合成甲", "合成乙"]);
      expect(h.app.sent).toHaveLength(1);
    },
  );

  it("rejects an unverified clipboard marker", async () => {
    const url = "https://source.example/before";
    const h = await linked({ citations: [{ title: "来源", link: url }] });
    h.app.writeClipboardMarker(url);
    h.app.writeClipboardMarker = () => {};
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect((await h.records())[0]!.citations[0]!.url).toBeNull();
  });

  it("requires a fresh copy even when the same source is listed twice", async () => {
    const h = await linked({
      citations: [
        { title: "合成来源一", link: "https://example.com/1" },
        // The copy leaves the clipboard as it was.
        { title: "合成来源二" },
        // The first tap on "copy link" misses; the sheet stays and is tapped again.
        { title: "合成来源三", link: "https://example.com/3", copyMisses: 1 },
        // The same source twice in a row: the same link is what a working copy gives.
        { title: "合成来源四", link: "https://example.com/4" },
        { title: "合成来源四", link: "https://example.com/4" },
        { title: "合成来源五", noShare: true },
        { title: "合成来源六", link: "合成文字" },
      ],
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.link)).toEqual([
      { copied: "https://example.com/1", restored: true },
      { issue: "clipboard_unchanged" },
      { copied: "https://example.com/3", restored: true },
      { copied: "https://example.com/4", restored: true },
      { copied: "https://example.com/4", restored: true },
      { issue: "share_missing" },
      { issue: "clipboard_unchanged" },
    ]);
    expect(record!.citations[1]!.url).toBeNull();
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([
      [2, "clipboard_unchanged"],
      [6, "share_missing"],
      [7, "clipboard_unchanged"],
    ]);
    expectNoScreenText(h);
  });

  it("extends the link deadline while the list continues to yield usable addresses", async () => {
    const citations = Array.from({ length: 20 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      link: `https://example.com/${index + 1}`,
    }));
    const h = await linked({ citations, sourcesViewport: 8 }, { budgetSeconds: 30 });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(record!.citations).toHaveLength(20);
    expect(record!.citations.map((source) => source.url)).toEqual(
      citations.map((source) => source.link),
    );
    expect(summary(h)).toMatchObject({ total: 20, withUrl: 20 });
    expect(Number(summary(h)!.elapsedMs)).toBeGreaterThanOrEqual(30_000);
    expect(missing(h)).toHaveLength(0);
    expectNoScreenText(h);
  });

  it.each(["doubao", "tencent_yuanbao", "deepseek"] as const)(
    "reads all 18 %s links even when six sources use the original whole-list budget",
    async (platformCode) => {
      const citations = Array.from({ length: 18 }, (_, i) => ({
        title: `合成来源${i + 1}`,
        link: `https://example.com/${i + 1}`,
      }));
      const h = await linked(
        { citations, sourcesViewport: 6 },
        { budgetSeconds: 180 },
        { platformCode },
      );
      h.hooks.intercept = (method) => {
        if (method === "readClipboard") h.clock.advance(28_000);
      };
      expect(await h.collect()).toMatchObject({ status: "valid" });
      const [record] = await h.records();
      expect(record!.citations.map((source) => source.url)).toEqual(
        citations.map(({ link }) => link),
      );
      expect(summary(h)!.elapsedMs).toBeGreaterThan(180_000);
      expect(missing(h)).toEqual([]);
      expect(h.app.sent).toEqual([QUESTION]);
    },
  );

  it("reopens the matching Doubao citation panel after a source returns to the answer", async () => {
    const links = ["https://example.com/one", "https://example.com/two"];
    const h = await linked(
      {
        pageReturnsToChat: true,
        citations: links.map((link, i) => ({ title: `合成来源${i}`, link })),
      },
      { reopenFromAnswer: {} },
      { platformCode: "doubao" },
    );
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations.map((row) => row.url)).toEqual(links);
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it.each([
    { total: 16, after: 2, changed: false },
    { total: 52, after: 22, changed: false },
    { total: 2, after: 1, changed: true },
  ])(
    "resumes Doubao after returning below the reference entry ($after/$total, changed=$changed)",
    async ({ total, after, changed }) => {
      let restored = false;
      const links = Array.from({ length: total }, (_, i) => `https://example.com/ref/${i}`);
      const h = await syntheticHarness({
        platformCode: "doubao",
        recording: "off",
        app: {
          sourcePages: true,
          pageReturnsToChat: true,
          citations: links.map((link, i) => ({ title: `合成来源${i}`, link })),
        },
        contract: (contract) =>
          Object.assign(contract.citations, {
            entry: { id: "com.larus.nova:id/tv_reference_title" },
            entrySwipe: { swipe: "down", max: 3 },
            links: { ...linksFixture(), reopenFromAnswer: {} },
          }),
        screen: (screen, app) => {
          if (app.pagesOpened.length !== after) return screen;
          const viewport = (nodes: MockNode[]): MockNode[] =>
            nodes
              .filter(
                (n) => n.text !== QUESTION && (restored || !n.id?.endsWith("/tv_reference_title")),
              )
              .map((n) =>
                changed && n.id?.endsWith("/tv_reference_title")
                  ? { ...n, text: "参考 9 篇资料" }
                  : { ...n, children: n.children && viewport(n.children) },
              );
          return { ...screen, nodes: viewport(screen.nodes) };
        },
      });
      h.hooks.intercept = (method) => {
        if (method === "swipe" && h.app.pagesOpened.length === after) restored = true;
      };
      await h.collect();
      expect(restored).toBe(true);
      expect(h.app.sent).toEqual([QUESTION]);
      expect(h.app.pagesOpened).toHaveLength(changed ? after : total);
      if (!changed) expect(h.records[0]!.citations.map((row) => row.url)).toEqual(links);
    },
  );

  it.each([false, true])(
    "waits for the article on the existing copy retry and bounds a stuck spinner (stuck=%s)",
    async (stuck) => {
      let taps = 0;
      const loader = { id: "com.larus.nova:id/mock_loading" };
      let readyAt = Infinity;
      const h = await linked(
        { citations: [{ title: "合成来源", link: "https://example.com/article" }] },
        { loading: loader },
        {
          platformCode: "doubao",
          screen: (screen, app): MockScreen => {
            if (!screen.nodes.some((node) => node.id === "com.larus.nova:id/btn_share"))
              return screen;
            if (app.pagesOpened.length === 2 && !stuck && readyAt === Infinity)
              readyAt = h.clock.now().getTime() + 1500;
            const loading = h.clock.now().getTime() < readyAt;
            return {
              ...screen,
              nodes: [
                ...screen.nodes.map((node) =>
                  node.id !== "com.larus.nova:id/btn_share"
                    ? node
                    : {
                        ...node,
                        onTap: () => {
                          taps++;
                          if (!loading) node.onTap?.();
                        },
                      },
                ),
                ...(loading ? [loader] : []),
              ],
            };
          },
        },
      );
      expect((await h.collect()).status).toBe(stuck ? "failed" : "valid");
      expect(h.app.pagesOpened).toHaveLength(2);
      expect(taps).toBe(2);
      expect(h.app.sent).toEqual([QUESTION]);
      expect((await h.records())[0]!.citations[0]!.url).toBe(
        stuck ? null : "https://example.com/article",
      );
    },
  );

  it("reopens a Doubao source once when its share sheet missed both copy taps", async () => {
    const h = await linked(
      { citations: [{ title: "合成来源", link: "https://example.com/retry", copyMisses: 2 }] },
      {},
      { platformCode: "doubao" },
    );
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations[0]).toMatchObject({
      url: "https://example.com/retry",
    });
    expect(h.app.pagesOpened).toEqual(["合成来源", "合成来源"]);
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it("opens only Doubao rows whose panel does not already supply a usable URL", async () => {
    const h = await harness({
      platformCode: "doubao",
      app: {
        sourcePages: true,
        citations: [
          { title: "合成甲", url: "https://example.com/a" },
          { title: "合成乙", link: "https://example.com/b" },
        ],
      },
      contract: (contract) =>
        Object.assign(contract.citations, {
          links: linksFixture(),
          itemUrl: { id: "com.larus.nova:id/mock_reference_url" },
        }),
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect((await h.records())[0]!.citations.map((source) => source.url)).toEqual([
      "https://example.com/a",
      "https://example.com/b",
    ]);
    expect(h.app.pagesOpened).toEqual(["合成乙"]);
  });

  it("keeps a verified Doubao copy in the evidence if navigation back fails", async () => {
    const h = await linked(
      { pageStuck: true, citations: [{ title: "合成甲", link: "https://example.com/a" }] },
      {},
      { platformCode: "doubao" },
    );
    expect(await h.collect()).toMatchObject({ status: "failed" });
    expect(summary(h)).toMatchObject({ withUrl: 1, stoppedBy: "page_not_closed" });
    expect((await h.records())[0]!.citations[0]).toMatchObject({ url: "https://example.com/a" });
  });

  it("drains all mandatory links for an already sent lease during graceful shutdown", async () => {
    const h = await linked(
      {
        citations: [
          { title: "合成来源一", link: "https://example.com/1" },
          { title: "合成来源二", link: "https://example.com/2" },
        ],
      },
      {},
      { platformCode: "doubao" },
    );
    const stop = new AbortController();
    h.hooks.intercept = (method) => {
      if (method === "readClipboard" && h.app.clipboard() === "https://example.com/1") stop.abort();
    };
    expect(
      await h.collect(undefined, {
        stopping: stop.signal,
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
        onSendIntent: async () => {},
        onConfirmedSend: async () => {},
      }),
    ).toMatchObject({ status: "valid" });
    expect(stop.signal.aborted).toBe(true);
    expect(summary(h)).toMatchObject({ withUrl: 2 });
    expect(h.app.sent).toHaveLength(1);
  });

  it("does not send a new leased question once soft stop has arrived", async () => {
    const h = await harness();
    const stop = new AbortController();
    h.hooks.intercept = (method) => {
      if (method === "setText") stop.abort();
    };
    const intent = vi.fn(async () => {});
    expect(
      await h.collect(undefined, {
        stopping: stop.signal,
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
        onSendIntent: intent,
        onConfirmedSend: async () => {},
      }),
    ).toMatchObject({ status: "failed", phase: "pre_send" });
    expect(intent).not.toHaveBeenCalled();
    expect(h.app.sent).toHaveLength(0);
  });

  it("retains an incomplete source read on a stop request", async () => {
    const h = await linked({
      citations: [
        { title: "合成来源一", link: "https://example.com/1" },
        { title: "合成来源二", link: "https://example.com/2" },
        { title: "合成来源三", link: "https://example.com/3" },
      ],
    });
    const stop = new AbortController();
    h.hooks.intercept = (method) => {
      if (method === "readClipboard" && h.app.clipboard() === "https://example.com/1") stop.abort();
    };
    expect(await h.collect(undefined, { stopping: stop.signal })).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.link)).toEqual([
      { copied: "https://example.com/1", restored: true },
      { issue: "not_attempted" },
      { issue: "not_attempted" },
    ]);
    expect(summary(h)).toMatchObject({ withUrl: 1, stoppedBy: "stop_requested" });
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
  });

  // PRD R3: a failed driver command while reading links does not cost the answer or the titles.
  const threeSources = [
    { title: "合成来源一", link: "https://example.com/1" },
    { title: "合成来源二", link: "https://example.com/2" },
    { title: "合成来源三", link: "https://example.com/3" },
  ];
  // The driver fails while reading the clipboard on the designated source page.
  const failClipboardRead = (h: Awaited<ReturnType<typeof harness>>, nth: number) => {
    h.hooks.intercept = (method) => {
      if (method === "readClipboard" && h.app.pagesOpened.length === nth)
        throw new DriverError("command_failed", "readClipboard", "unknown error");
    };
  };
  it("retains the observed titles and links when a driver command fails", async () => {
    const h = await linked({ citations: threeSources });
    failClipboardRead(h, 2);
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citationsStatus).toBe("read");
    expect(record!.citations).toEqual([
      {
        title: "合成来源一",
        site: null,
        url: "https://example.com/1",
        link: { copied: "https://example.com/1", restored: true },
      },
      { title: "合成来源二", site: null, url: null, link: { issue: "not_attempted" } },
      { title: "合成来源三", site: null, url: null, link: { issue: "not_attempted" } },
    ]);
    // The page that was open when the command failed was left by the clean-up.
    expect(h.app.pagesOpened).toEqual(["合成来源一", "合成来源二"]);
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([
      [2, "not_attempted"],
      [3, "not_attempted"],
    ]);
    expect(summary(h)).toEqual({
      event: "app_citation_links",
      answerId: ANSWER_IDS[0],
      total: 3,
      withUrl: 1,
      restored: 1,
      elapsedMs: expect.any(Number),
      stoppedBy: "driver_error",
      driver: { command: "readClipboard", errorName: "unknown error" },
      // The read ended early: how its one screen went (design §12.1).
      screens: [{ all: 3, whole: 3, at: 1, next: 1, opened: 2, waited: false }],
    });
    // Not a failed source read: the list is not given up.
    expect(h.logs.map((line) => line.event)).not.toContain("app_citations_unreadable");
    expectNoScreenText(h);
  });

  it("saves no sample when the page open at a failed driver command does not close", async () => {
    const h = await linked({ pageStuck: true, citations: threeSources });
    failClipboardRead(h, 1);
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([
      [1, "not_attempted"],
      [2, "not_attempted"],
      [3, "not_attempted"],
    ]);
    expect(summary(h)).toMatchObject({ withUrl: 0, stoppedBy: "driver_error" });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    // Nothing pressed by the read after the failure; three presses by the clean-up.
    expect(h.driverCalls().filter((call) => call === "back")).toHaveLength(3);
    const [record] = await h.records();
    expect(record!.citationsStatus).toBeUndefined();
  });

  it("keeps the class of a blocker that shows with a failed driver command", async () => {
    let blocked = false;
    let gesturesOnBlocker = 0;
    const h = await linked(
      { citations: threeSources },
      {},
      {
        screen: (screen) =>
          blocked
            ? {
                foreground: MOCK_PACKAGE,
                nodes: [{ id: "com.larus.nova:id/mock_verification", text: "合成验证页" }],
              }
            : screen,
      },
    );
    let reads = 0;
    h.hooks.intercept = (method) => {
      if (blocked && (method === "back" || method === "tap" || method === "swipe"))
        gesturesOnBlocker += 1;
      if (method === "readClipboard" && (reads += 1) === 3) {
        blocked = true;
        throw new DriverError("command_failed", "readClipboard");
      }
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(gesturesOnBlocker).toBe(0);
  });

  it("saves no sample when a source's page does not close, and opens nothing after it", async () => {
    const h = await linked({
      pageStuck: true,
      citations: [
        { title: "合成来源一", link: "https://example.com/1" },
        { title: "合成来源二", link: "https://example.com/2" },
      ],
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "post_send",
    });
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([[2, "not_attempted"]]);
    expect(summary(h)).toMatchObject({ withUrl: 1, stoppedBy: "page_not_closed" });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "answer_end_not_visible",
    });
    // Bounded: three presses on the page while reading, three more by the clean-up.
    expect(h.driverCalls().filter((call) => call === "back")).toHaveLength(6);
    const [record] = await h.records();
    expect(record!.citationsStatus).toBeUndefined();
  });

  it("keeps the class of a blocker on a source's page and presses nothing on it", async () => {
    const h = await linked({
      blocker: { code: "challenge_required", when: "source_page" },
      citations: [
        { title: "合成来源一", link: "https://example.com/1" },
        { title: "合成来源二", link: "https://example.com/2" },
      ],
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(h.driverCalls()).not.toContain("back");
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
    expect(linkLines(h)).toEqual([]);
  });

  it("reads the links of a list among several and names the list in its log lines", async () => {
    const h = await harness({
      recording: "off",
      app: {
        sourcePages: true,
        citations: [
          { title: "合成来源一" },
          { title: "合成来源二", link: "https://example.com/2" },
        ],
      },
      contract: (contract) => {
        const cited = { ...contract.citations, label: "cited", links: linksFixture() };
        // A second path whose entry this answer does not show.
        const other = {
          label: "other",
          entry: { id: "com.larus.nova:id/mock_absent_entry" },
          panel: { text: "合成面板" },
          itemTitle: { id: "com.larus.nova:id/tv_reference_content" },
          close: { back: true },
        };
        (contract as Record<string, unknown>).citations = [cited, other];
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(missing(h)).toEqual([
      {
        event: "app_citation_link_missing",
        answerId: ANSWER_IDS[0],
        list: "cited",
        index: 1,
        issue: "clipboard_unchanged",
      },
    ]);
    expect(summary(h)).toMatchObject({ list: "cited", total: 2, withUrl: 1 });
    const [record] = await h.records();
    expect(record!.citations.map((source) => [source.list, source.url])).toEqual([
      ["cited", null],
      ["cited", "https://example.com/2"],
    ]);
  });

  const onPage = (screen: MockScreen) =>
    screen.nodes.some((node) => node.id === "com.larus.nova:id/bullet_container");
  const twoSources = [
    { title: "合成来源一", link: "https://example.com/1" },
    { title: "合成来源二", link: "https://example.com/2" },
  ];

  it.each([
    ["the back key", { back: true }],
    ["its close control", { id: "com.larus.nova:id/bottom_sheet_close" }],
  ])(
    "does not close the panel by %s under a notice that showed while the links were read",
    async (_, close) => {
      let shown = false;
      let gesturesOnNotice = 0;
      const h = await harness({
        recording: "off",
        app: { sourcePages: true, citations: twoSources },
        contract: (contract) => {
          contract.citations.links = linksFixture();
          contract.citations.close = close;
        },
        // Once the last page was left, a rate-limit notice shows over the panel.
        screen: (screen, app) => {
          if (app.pagesOpened.length < 2 || onPage(screen)) return screen;
          shown = true;
          return {
            ...screen,
            nodes: [
              ...screen.nodes,
              { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
            ],
          };
        },
      });
      h.hooks.intercept = (method) => {
        if (shown && (method === "back" || method === "tap" || method === "swipe"))
          gesturesOnNotice += 1;
      };
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "rate_limited",
        phase: "post_send",
      });
      expect(h.app.pagesOpened).toEqual(["合成来源一", "合成来源二"]);
      expect(gesturesOnNotice).toBe(0);
    },
  );

  it("does not swipe for the end of the answer on a blocker that took the panel's place", async () => {
    let shown = false;
    let gesturesOnBlocker = 0;
    const h = await harness({
      recording: "off",
      app: { sourcePages: true, citations: twoSources },
      contract: (contract) => {
        contract.citations.links = linksFixture();
        // An App whose end of answer is brought on screen by swiping.
        contract.completion.reveal = [{ swipe: "up", count: 1 }];
      },
      // Leaving the first page leads to a verification screen instead of the panel.
      screen: (screen, app) => {
        if (app.pagesOpened.length === 0 || onPage(screen)) return screen;
        shown = true;
        return {
          foreground: MOCK_PACKAGE,
          nodes: [{ id: "com.larus.nova:id/mock_verification", text: "合成验证页" }],
        };
      },
    });
    h.hooks.intercept = (method) => {
      if (shown && (method === "back" || method === "tap" || method === "swipe"))
        gesturesOnBlocker += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
    expect(gesturesOnBlocker).toBe(0);
  });

  it("does not tap a page's close control on a blocker that showed over the page", async () => {
    let shown = false;
    let gesturesOnBlocker = 0;
    const h = await harness({
      recording: "off",
      app: { sourcePages: true, citations: twoSources },
      contract: (contract) => {
        contract.citations.links = {
          ...linksFixture(),
          close: { id: "com.larus.nova:id/btn_back" },
        };
      },
      // Once the first link was copied, a rate-limit notice shows over the page.
      screen: (screen, app) => {
        if (!onPage(screen) || app.clipboard() !== "https://example.com/1") return screen;
        shown = true;
        return {
          ...screen,
          nodes: [
            ...screen.nodes,
            { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
          ],
        };
      },
    });
    h.hooks.intercept = (method) => {
      if (shown && (method === "back" || method === "tap" || method === "swipe"))
        gesturesOnBlocker += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    expect(h.app.pagesOpened).toEqual(["合成来源一"]);
    expect(gesturesOnBlocker).toBe(0);
  });

  it("does not swipe through the rest of the list once a stop was requested", async () => {
    // Six sources, two whole rows on screen at a time: more screens to go.
    const citations = Array.from({ length: 6 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      link: `https://example.com/${index + 1}`,
    }));
    const h = await linked({ citations, sourcesViewport: 2 });
    const stop = new AbortController();
    let swipesAfterStop = 0;
    h.hooks.intercept = (method) => {
      if (method === "readClipboard" && h.app.clipboard() === "https://example.com/2") stop.abort();
      if (stop.signal.aborted && method === "swipe") swipesAfterStop += 1;
    };
    expect(await h.collect(undefined, { stopping: stop.signal })).toMatchObject({
      status: "failed",
    });
    const [record] = await h.records();
    expect(
      record!.citations.filter((source) => source.link && "copied" in source.link),
    ).toHaveLength(2);
    expect(summary(h)).toMatchObject({ withUrl: 2, stoppedBy: "stop_requested" });
    expect(swipesAfterStop).toBe(0);
  });

  it("gives each of two sources with the same title its own link across screens", async () => {
    const h = await linked({
      sourcesViewport: 2,
      linkOverlayMs: 3_000,
      citations: [
        { title: "合成来源一", link: "https://example.com/1" },
        { title: "合成来源二", link: "https://example.com/2a" },
        { title: "合成来源二", link: "https://example.com/2b" },
        { title: "合成来源三", link: "https://example.com/3" },
        { title: "合成来源四", link: "https://example.com/4" },
      ],
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.url)).toEqual([
      "https://example.com/1",
      "https://example.com/2a",
      "https://example.com/2b",
      "https://example.com/3",
      "https://example.com/4",
    ]);
    expect(missing(h)).toEqual([]);
  });

  // Task 11-24 §11.1 (real-device smoke 2026-11-25): Android's own share sheet and other Apps.
  const withMiddle = (middle: Partial<MockSource>) => [
    { title: "合成来源一", link: "https://example.com/1" },
    { title: "合成来源二", link: "https://example.com/2", ...middle },
    { title: "合成来源三", link: "https://example.com/3" },
  ];
  const linksOf = async (h: Awaited<ReturnType<typeof harness>>) =>
    (await h.records())[0]!.citations.map((source) => source.link);
  const backs = (h: Awaited<ReturnType<typeof harness>>) =>
    h.driverCalls().filter((call) => call === "back").length;
  const allGot = [1, 2, 3].map((n) => ({ copied: `https://example.com/${n}`, restored: true }));

  it("copies the link from Android's share sheet where the contract declares it", async () => {
    const h = await linked(
      { citations: withMiddle({ systemShare: "dismisses" }) },
      { systemShare: systemShareFixture() },
    );
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(await linksOf(h)).toEqual(allGot);
    // One press per page; the sheet closed itself after its copy.
    expect(backs(h)).toBe(3);
    expect(missing(h)).toEqual([]);
    expectNoScreenText(h);
  });

  it("presses back once for Android's share sheet that stays after its copy", async () => {
    const h = await linked(
      { citations: withMiddle({ systemShare: "stays" }) },
      { systemShare: systemShareFixture() },
    );
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(await linksOf(h)).toEqual(allGot);
    // One press for the sheet, one per page.
    expect(backs(h)).toBe(4);
  });

  it("leaves Android's share sheet the contract does not declare, and reads the sources after it", async () => {
    // On the code before §11 this was `app_crashed` (`foreground_other`): the sample was lost.
    const h = await linked({ citations: withMiddle({ systemShare: "dismisses" }) });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(await linksOf(h)).toEqual([allGot[0], { issue: "share_external" }, allGot[2]]);
    expect(h.app.pagesOpened).toEqual(["合成来源一", "合成来源二", "合成来源二", "合成来源三"]);
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([[2, "share_external"]]);
    // Two visits to the unresolved source leave both its sheet and its page.
    expect(backs(h)).toBe(6);
    expectNoScreenText(h);
  });

  it("goes back from another App a source opened, and reads the sources after it", async () => {
    // On the code before §11 this was `app_crashed` (`foreground_other`).
    const h = await linked({ citations: withMiddle({ opensApp: "returns" }) });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(await linksOf(h)).toEqual([allGot[0], { issue: "left_app" }, allGot[2]]);
    expect(h.app.pagesOpened).toEqual(["合成来源一", "合成来源三"]);
    expect(missing(h).map((line) => [line.index, line.issue])).toEqual([[2, "left_app"]]);
    expectNoScreenText(h);
  });

  it("is a crash, as before, when another App a source opened does not give way", async () => {
    const h = await linked({ citations: withMiddle({ opensApp: "stays" }) });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "post_send",
    });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "foreground_other",
    });
    // Bounded: two presses.
    expect(backs(h)).toBe(3);
  });

  // An unchanged system clipboard after the retry leaves this source without an address.
  it.each([
    [
      "an unchanged clipboard",
      { systemShare: "stays" as const, link: undefined },
      { issue: "share_external" },
    ],
    [
      "text that is not a link",
      { systemShare: "dismisses" as const, link: "合成文字" },
      { issue: "share_external" },
    ],
  ])("gives no link for %s from Android's share sheet", async (_, middle, expected) => {
    const h = await linked(
      { citations: withMiddle(middle) },
      { systemShare: systemShareFixture() },
    );
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(await linksOf(h)).toEqual([allGot[0], expected, allGot[2]]);
    expectNoScreenText(h);
  });

  // The smoke could not tell whether Android's sheet came from the share control or from the App
  // sheet's "more" (research/smoke-20261125.md): both must leave the sample whole (PRD R9).
  it.each([
    ["without", {}],
    ["with", { systemShare: systemShareFixture() }],
  ])(
    "leaves Android's share sheet opened from the App's own sheet, %s it declared",
    async (_, links) => {
      // On the code before this check the clean-up's back press met Android's sheet in front:
      // `app_crashed` (`foreground_other`), and the sample was lost.
      const h = await linked({ citations: withMiddle({ copyOpensChooser: true }) }, links);
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
      });
      expect(await linksOf(h)).toEqual([allGot[0], { issue: "share_external" }, allGot[2]]);
      expect(missing(h).map((line) => [line.index, line.issue])).toEqual([[2, "share_external"]]);
      // Two visits to the unresolved source leave both its sheet and its page.
      expect(backs(h)).toBe(6);
      expectNoScreenText(h);
    },
  );

  it.each([
    ["Android's share sheet", { systemShare: "dismisses" as const }, MOCK_SYSTEM_SHARE_PACKAGE],
    ["another App", { opensApp: "returns" as const }, MOCK_FOREIGN_PACKAGE],
  ])("keeps the class of a blocker on %s and presses nothing on it", async (_, middle, pkg) => {
    let shown = false;
    let gesturesOnBlocker = 0;
    const h = await linked(
      { citations: withMiddle(middle) },
      { systemShare: systemShareFixture() },
      {
        screen: (screen) => {
          if (screen.foreground !== pkg) return screen;
          shown = true;
          return {
            ...screen,
            nodes: [
              ...screen.nodes,
              { className: "android.widget.TextView", text: "合成提示：操作过于频繁" },
            ],
          };
        },
      },
    );
    h.hooks.intercept = (method) => {
      if (shown && (method === "back" || method === "tap" || method === "swipe"))
        gesturesOnBlocker += 1;
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    expect(gesturesOnBlocker).toBe(0);
  });

  // Task 11-24 §11.2 (R10): the clipboard preview over the last rows of the list.
  it("waits once for the clipboard preview before taking the list as ended", async () => {
    const citations = Array.from({ length: 7 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      link: `https://example.com/${index + 1}`,
    }));
    // The preview hides the last two rows on screen for longer than two looks at the list, and
    // for less than the time a preview is given.
    const h = await linked({
      citations,
      sourcesViewport: 5,
      linkOverlayMs: 8_000,
      linkOverlayRows: 2,
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    // On the code before §11.2, sources 6 and 7 were `not_reached` (`list_not_moving`).
    expect((await linksOf(h)).every((link) => link !== undefined && "copied" in link)).toBe(true);
    expect(missing(h)).toEqual([]);
    expect(summary(h)).toMatchObject({ total: 7, withUrl: 7 });
    expect(summary(h)).not.toHaveProperty("stoppedBy");
  });

  it("changes nothing by declaring Android's share sheet where no source opens it", async () => {
    const run = async (links: Record<string, unknown>) => {
      const h = await linked({ sourcesViewport: 2, citations: withMiddle({}) }, links);
      expect(await h.collect()).toMatchObject({ status: "valid" });
      return { record: (await h.records())[0]!, calls: h.driverCalls() };
    };
    const without = await run({});
    const declared = await run({ systemShare: systemShareFixture() });
    expect(declared.record.citations).toEqual(without.record.citations);
    expect(declared.calls).toEqual(without.calls);
  });

  it("retains a title-only observation locally when the contract cannot read its address", async () => {
    const h = await harness({
      recording: "off",
      app: {
        sourcePages: true,
        citations: [
          { title: "合成来源一", link: "https://example.com/1" },
          { title: "合成来源二" },
        ],
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    // The record is what it always was: no `link` on any source.
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: null, url: null },
      { title: "合成来源二", site: null, url: null },
    ]);
    expect(JSON.stringify(record)).not.toContain('"link"');
    // No page was opened and the clipboard was never read.
    expect(h.app.pagesOpened).toEqual([]);
    expect(h.driverCalls()).not.toContain("readClipboard");
    expect(linkLines(h)).toEqual([]);
    // Nor is a screen kept for a stop of a link read.
    expect(record).not.toHaveProperty("linkStop");
    expect(await h.recordFiles()).not.toContain("links-stop.png");
  });

  // Task 11-24 §12: diagnostics for sources at the end of the list that are not reached.
  // Once the first page was opened, the last two rows of the list no longer show at all.
  const endHidden = (
    app: Omit<MockChatOptions, "now"> = {},
    options: Omit<HarnessOptions, "app" | "contract"> = {},
  ) =>
    linked(
      {
        sourcesViewport: 5,
        citations: Array.from({ length: 7 }, (_, index) => ({
          title: `合成来源${index + 1}`,
          link: `https://example.com/${index + 1}`,
        })),
        ...app,
      },
      {},
      {
        screen: (screen, app) =>
          app.pagesOpened.length === 0
            ? screen
            : {
                ...screen,
                nodes: screen.nodes.filter(
                  (node) =>
                    !node.children?.some(
                      (child) => child.text === "合成来源6" || child.text === "合成来源7",
                    ),
                ),
              },
        ...options,
      },
    );
  const recordDirectory = (h: Awaited<ReturnType<typeof harness>>) =>
    join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);

  it("logs how each screen went and keeps the screen where the list stopped moving", async () => {
    const h = await endHidden();
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.link)).toEqual([
      ...[1, 2, 3, 4, 5].map((n) => ({ copied: `https://example.com/${n}`, restored: true })),
      { issue: "not_reached" },
      { issue: "not_reached" },
    ]);
    // The first screen opened five; after the swipe the list showed sources 3 to 5 and nothing
    // new, twice; the wait for the clipboard preview ran on that screen, and the one swipe after
    // it showed the same screen again (design §13).
    expect(summary(h)).toEqual({
      event: "app_citation_links",
      answerId: ANSWER_IDS[0],
      total: 7,
      withUrl: 5,
      restored: 5,
      elapsedMs: expect.any(Number),
      stoppedBy: "list_not_moving",
      screens: [
        { all: 5, whole: 5, at: 1, next: 1, opened: 5, waited: false },
        { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: false },
        { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: false },
        { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: true },
        { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: false },
      ],
      // Of the three conditions behind `list_not_moving`, the list did not move.
      listStop: "unmoved",
    });
    // A list that really ends gets exactly one swipe more after the wait: read to its end (one
    // swipe that moved it, two that did not), back to its top, then one swipe per screen and the
    // one after the wait.
    expect(
      h.drivers.opened.flatMap((driver) => driver.swipes).map((swipe) => swipe.direction),
    ).toEqual(["up", "up", "up", "down", "up", "up", "up", "up"]);
    // The screen and hierarchy of that moment, private, in the record directory.
    const directory = recordDirectory(h);
    expect(await h.recordFiles()).toEqual(
      expect.arrayContaining(["links-stop.png", "links-stop.xml"]),
    );
    for (const file of ["links-stop.png", "links-stop.xml"])
      expect((await lstat(join(directory, file))).mode & 0o777).toBe(0o600);
    expect(record!.linkStop).toEqual({
      screenshot: {
        file: "links-stop.png",
        sha256: await sha256File(join(directory, "links-stop.png")),
        bytes: (await lstat(join(directory, "links-stop.png"))).size,
      },
      hierarchy: {
        file: "links-stop.xml",
        sha256: await sha256File(join(directory, "links-stop.xml")),
        bytes: (await lstat(join(directory, "links-stop.xml"))).size,
      },
    });
    // The hierarchy is that of the panel at the stop, not of the final screen.
    const xml = await readFile(join(directory, "links-stop.xml"), "utf8");
    expect(xml).toContain("bottom_sheet_title");
    expect(xml).not.toContain("合成来源6");
    // Counts only in the log.
    expectNoScreenText(h);
  });

  it("retains the source failure when its diagnostic screen cannot be captured", async () => {
    const h = await endHidden();
    // The first screenshot of the attempt is the one at the stop; the hierarchy export after
    // it is that of the stop as well.
    let failing = false;
    let screenshots = 0;
    h.hooks.intercept = (method) => {
      if (method === "screenshot" && (screenshots += 1) === 1) {
        failing = true;
        throw new DriverError("command_failed", "screenshot");
      }
      if (method === "hierarchy" && failing) {
        failing = false;
        throw new DriverError("command_failed", "hierarchy");
      }
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.linkStop).toEqual({ screenshot: null, hierarchy: null });
    expect(record!.screenshot).not.toBeNull();
    expect(summary(h)).toMatchObject({ stoppedBy: "list_not_moving" });
    expect(await h.recordFiles()).not.toContain("links-stop.png");
    expect(await h.recordFiles()).not.toContain("links-stop.xml");
  });

  // Task 11-24 §13 (root cause reproduced on the real device): a swipe right after a copy does
  // nothing while Android's clipboard preview shows.
  it("swipes once more after the clipboard preview went, and reads the sources at the end", async () => {
    const citations = Array.from({ length: 7 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      link: `https://example.com/${index + 1}`,
    }));
    // Longer than two looks at the list after the last copy of a screen, shorter than the time
    // a preview is given.
    const h = await linked({ citations, sourcesViewport: 5, linkSwipeSwallowMs: 8_000 });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    // On the code before §13 sources 6 and 7 were `not_reached` (`list_not_moving`, `unmoved`).
    expect(await linksOf(h)).toEqual(
      citations.map(({ link }) => ({ copied: link, restored: true })),
    );
    expect(missing(h)).toEqual([]);
    expect(summary(h)).toMatchObject({ total: 7, withUrl: 7 });
    expect(summary(h)).not.toHaveProperty("stoppedBy");
    expect(summary(h)).not.toHaveProperty("screens");
  });

  it("ends with the time for the links when it runs out during the wait for the preview", async () => {
    const h = await endHidden();
    // The budget is made to end a few seconds after the last swipe before the wait: the time
    // is still left when the wait begins, and is up when it ends.
    let swipes = 0;
    h.hooks.intercept = (method) => {
      // Three to read the list to its end, one back to its top, three on the screens.
      if (method === "swipe" && (swipes += 1) === 7) h.clock.advance(180_000 - 4_000);
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(await linksOf(h)).toEqual([
      ...[1, 2, 3, 4, 5].map((n) => ({ copied: `https://example.com/${n}`, restored: true })),
      { issue: "time_budget" },
      { issue: "time_budget" },
    ]);
    expect(summary(h)).toMatchObject({ stoppedBy: "time_budget" });
    expect(summary(h)!.screens).toEqual([
      { all: 5, whole: 5, at: 1, next: 1, opened: 5, waited: false },
      { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: false },
      { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: false },
      { all: 3, whole: 3, at: 3, next: 6, opened: 0, waited: true },
    ]);
    // No swipe after the wait.
    expect(swipes).toBe(7);
    // Not a stop of a list that did not move: no screen kept for it.
    expect((await h.records())[0]).not.toHaveProperty("linkStop");
  });

  it("adds nothing to a read of links that got through", async () => {
    const h = await linked({ citations: threeSources });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(summary(h)).not.toHaveProperty("screens");
    expect(summary(h)).not.toHaveProperty("stoppedBy");
    expect((await h.records())[0]).not.toHaveProperty("linkStop");
    expect(await h.recordFiles()).not.toContain("links-stop.png");
  });
});

// AC-A17 / design §16.3: recording is off unless it is switched on.
describe("recording switched off", () => {
  it("collects a valid sample without a video and without a single recorder command", async () => {
    const h = await harness({
      panelUrls: true,
      recording: "off",
      app: { citations: [{ title: "合成来源一", url: "https://source.example/1" }] },
    });
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "valid",
      failureCode: null,
      phase: null,
    });
    const [record] = await h.records();
    expect(record).toMatchObject({
      status: "valid",
      answerText: "合成回答第一段\n合成回答第二段",
      citationsStatus: "read",
      video: null,
      screenshot: { file: "final.png" },
      uiDump: { file: "ui.xml" },
    });
    expect(record).not.toHaveProperty("evidenceIssue");
    expect(await h.recordFiles()).toEqual(["final.png", "record.json", "ui.xml"]);
    // No screenrecord, pidof, pkill, pull or ffprobe.
    expect(h.recorderDevice.calls).toEqual([]);
    // The send is counted as always.
    expect(await h.store.readLedger()).toHaveLength(1);
  });

  it("keeps a failure's record without a video too", async () => {
    const h = await harness({ recording: "off", app: { neverCompletes: true } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "post_send",
    });
    expect((await h.records())[0]).toMatchObject({
      video: null,
      screenshot: { file: "failure.png" },
    });
    expect(h.recorderDevice.calls).toEqual([]);
  });

  it("marks the record evidence_incomplete only for a completion screenshot that cannot be taken", async () => {
    const h = await harness({ recording: "off" });
    h.hooks.intercept = (method) => {
      if (method === "screenshot") throw new DriverError("command_failed");
    };
    expect(await h.collect()).toMatchObject({
      status: "evidence_incomplete",
      evidenceIssue: "screenshot_failed",
    });
    expect((await h.records())[0]).toMatchObject({
      video: null,
      screenshot: null,
      citationsStatus: "absent",
    });
  });
});

// AC-A7 / design §10: one case per failure class.
describe("failure classes", () => {
  it("device_offline: an emulator that is not running fails the pre-check without an attempt", async () => {
    const h = await harness({ emulators: [emulatorB()] });
    expect(await h.collect()).toEqual({
      answerId: null,
      status: "failed",
      failureCode: "device_offline",
      phase: "pre_send",
    });
    expect(await h.records()).toEqual([]);
    expect(h.recorderDevice.started).toEqual([]);
    expect(h.drivers.opened).toEqual([]);
    await expectNothingSent(h);
  });

  it("device_offline: a device that stops answering after the send is recorded as such", async () => {
    const h = await harness();
    h.hooks.intercept = () => {
      if (h.app.sent.length > 0) throw new DriverError("unreachable");
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "device_offline",
      phase: "post_send",
    });
    const [record] = await h.records();
    // The question counts as sent; the video is kept; no screenshot could be taken.
    expect(await h.store.readLedger()).toHaveLength(1);
    expect(record).toMatchObject({
      video: { file: `${ANSWER_IDS[0]}.mp4` },
      screenshot: null,
      uiDump: null,
      answerText: null,
    });
  });

  it("device_config_mismatch: a device whose time zone was reset is not asked", async () => {
    const h = await harness({ emulators: [emulatorA({ timezone: "Asia/Taipei" }), emulatorB()] });
    expect(await h.collect()).toMatchObject({
      answerId: null,
      failureCode: "device_config_mismatch",
    });
    expect(await h.records()).toEqual([]);
    await expectNothingSent(h);
  });

  it("app_crashed: an App that never comes to the foreground fails before the send", async () => {
    const h = await harness({ app: { crash: "launch" } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "pre_send",
    });
    await expectNothingSent(h);
  });

  it("waits for a slow cold start instead of calling the launcher a crash", async () => {
    const h = await harness({ app: { slowStartReads: 6 } });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(h.app.sent).toHaveLength(1);
  });

  it("answers a not-responding dialog during the start with wait, a bounded number of times", async () => {
    const recovered = await harness({ app: { startupAnr: 5 } });
    expect(await recovered.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(recovered.app.running).toBe(true);

    const stuck = await harness({ app: { startupAnr: 6 } });
    expect(await stuck.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "pre_send",
    });
    await expectNothingSent(stuck);
  });

  it("keeps waiting while the foreground cannot be told, and fails the start when it never can", async () => {
    // During a start the focused window is briefly unknown.
    let looks = 0;
    const transient = await harness({
      screen: (screen) => ((looks += 1) <= 5 ? { ...screen, foreground: null } : screen),
    });
    expect(await transient.collect()).toMatchObject({ status: "valid", failureCode: null });

    // Nothing is typed into a window that was never confirmed to be the App.
    const never = await harness({ screen: (screen) => ({ ...screen, foreground: null }) });
    const startedAt = never.clock.now().getTime();
    expect(await never.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "pre_send",
    });
    await expectNothingSent(never);
    expect(never.driverCalls().filter((call) => call === "tap" || call === "setText")).toEqual([]);
    // Bounded by the start-up limit (default 90 s).
    const waited = never.clock.now().getTime() - startedAt;
    expect(waited).toBeGreaterThanOrEqual(90_000);
    expect(waited).toBeLessThan(100_000);
    // The App never came up, so nothing was recorded: no record, no answer ID.
    expect(await never.records()).toEqual([]);
    expect(never.logs).toContainEqual({
      event: "app_attempt_skipped",
      batchId: BATCH,
      device: DEVICE_A,
      platform: "deepseek",
      failureCode: "app_crashed",
      cause: "startup_timeout",
    });
  });

  it("app_crashed: a start-up dialog without a wait choice is a crash at once, closed by its own button", async () => {
    const h = await harness({
      screen: (screen, app) =>
        app.running && screen.foreground === MOCK_PACKAGE
          ? {
              foreground: "android",
              nodes: [
                {
                  id: "android:id/aerr_close",
                  text: "关闭应用",
                  onTap: () => app.terminate(MOCK_PACKAGE),
                },
              ],
            }
          : screen,
    });
    const startedAt = h.clock.now().getTime();
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    // No waiting, and the only tap is the dialog's close button.
    expect(h.clock.now().getTime()).toBe(startedAt);
    expect(h.driverCalls().filter((call) => call === "tap")).toHaveLength(1);
    expect(h.driverCalls()).not.toContain("terminateApp");
    expect(h.app.running).toBe(false);
    // The App is brought up before anything is recorded: a start that fails leaves no record.
    expect(await h.records()).toEqual([]);
    expect(h.logs).toContainEqual(
      expect.objectContaining({ event: "app_attempt_skipped", cause: "system_dialog" }),
    );
  });

  it("app_crashed: a not-responding dialog still showing at the start-up limit is not answered again", async () => {
    // One poll interval is the whole limit: the dialog is answered once and is still there.
    const h = await harness({ app: { startupAnr: 2 }, timings: { readyTimeoutMs: 3_000 } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    // One "wait", then the dialog's own close button.
    expect(h.driverCalls().filter((call) => call === "tap")).toHaveLength(2);
    expect(h.driverCalls()).not.toContain("terminateApp");
    expect(h.app.running).toBe(false);
    expect(await h.records()).toEqual([]);
    expect(h.logs).toContainEqual(
      expect.objectContaining({ event: "app_attempt_skipped", cause: "system_dialog" }),
    );
  });

  it("app_crashed: an App that leaves the foreground after the send is stopped for a fresh start", async () => {
    const h = await harness({ app: { crash: "after_send" } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "post_send",
    });
    expect(h.driverCalls()).toContain("terminateApp");
    expect(h.app.running).toBe(false);
    // AC-A15: the failed attempt keeps its video, bound to its answer ID.
    const [record] = await h.records();
    expect(record!.video!.file).toBe(`${ANSWER_IDS[0]}.mp4`);
    expect(await h.recordFiles()).toContain(`${ANSWER_IDS[0]}.mp4`);
  });

  it("app_crashed: the system 'not responding' dialog is captured, then closed through its own button", async () => {
    const h = await harness({ app: { anr: true } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "post_send",
    });
    // Closed via the dialog, not by stopping the package.
    expect(h.app.running).toBe(false);
    expect(h.driverCalls()).not.toContain("terminateApp");
    // The dialog is in the failure evidence.
    const directory = join(h.store.root, "batches", BATCH, "records", ANSWER_IDS[0]!);
    expect(await h.recordFiles()).toContain("failure.png");
    expect(await readFile(join(directory, "ui.xml"), "utf8")).toContain("android:id/aerr_wait");
  });

  it("login_required: a login screen is only looked at, and the failure keeps its video", async () => {
    const h = await harness({ app: { blocker: { code: "login_required", when: "launch" } } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "login_required",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    // Nothing was tapped or typed on that screen.
    expect(h.driverCalls().filter((call) => ["tap", "setText", "home"].includes(call))).toEqual([]);
    const [record] = await h.records();
    expect(record).toMatchObject({
      sentAt: null,
      video: { file: `${ANSWER_IDS[0]}.mp4` },
      screenshot: { file: "failure.png" },
    });
  });

  it("challenge_required: a verification screen after the send is never interacted with", async () => {
    const h = await harness({
      app: { blocker: { code: "challenge_required", when: "after_send" } },
    });
    let afterSend: (keyof DeviceDriver)[] = [];
    h.hooks.intercept = (method) => {
      if (h.app.sent.length > 0) afterSend = [...afterSend, method];
    };
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "post_send",
    });
    expect(afterSend.length).toBeGreaterThan(0);
    for (const method of afterSend)
      expect(["find", "foregroundPackage", "screenshot", "hierarchy", "close"]).toContain(method);
  });

  it("rate_limited: the binding stops for the rest of the day, across restarts", async () => {
    const h = await harness({ app: { blocker: { code: "rate_limited", when: "after_send" } } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    expect(h.gate.decide(h.binding)).toMatchObject({
      allowed: false,
      reason: "rate_limited_today",
    });
    const status = await h.store.readBindingStatus();
    expect(status.bindings[h.binding.key]).toMatchObject({
      reason: "rate_limited",
      day: "2026-11-15",
      answerId: ANSWER_IDS[0],
    });
    // A new process sees the same stop.
    const restarted = new RateGate({
      ledger: await h.store.readLedger(),
      bindingStatus: status,
      now: h.clock.now,
    });
    expect(restarted.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
  });

  it("gives a blocker or crash that shows up while the answer is read its own class", async () => {
    // The screen changes after the completion marker was seen, when the answer is being read.
    const during = async (screen: MockScreen) => {
      let covered: MockScreen | undefined;
      const h = await harness({ screen: (own) => covered ?? own });
      h.hooks.intercept = (method) => {
        if (method === "hierarchy" && h.app.sent.length > 0) covered = screen;
      };
      return { h, outcome: await h.collect() };
    };

    const limited = await during({
      foreground: MOCK_PACKAGE,
      nodes: [{ className: "android.widget.TextView", text: "合成提示：操作过于频繁" }],
    });
    expect(limited.outcome).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    // Not a contract change: the binding stays stopped for the day, across restarts.
    expect(limited.h.gate.decide(limited.h.binding)).toMatchObject({
      reason: "rate_limited_today",
    });
    expect(
      (await limited.h.store.readBindingStatus()).bindings[limited.h.binding.key],
    ).toMatchObject({ reason: "rate_limited" });
    expect(limited.h.logs).toContainEqual(
      expect.objectContaining({
        event: "app_attempt_failure_cause",
        failureCode: "rate_limited",
        cause: "blocker_marker",
      }),
    );

    const gone = await during({
      foreground: "com.android.launcher3",
      nodes: [{ id: "com.android.launcher3:id/workspace", desc: "主屏幕" }],
    });
    expect(gone.outcome).toMatchObject({
      status: "failed",
      failureCode: "app_crashed",
      phase: "post_send",
    });
    expect(gone.h.driverCalls()).toContain("terminateApp");
  });

  it("emulator_rejected: the platform is marked unavailable with its evidence", async () => {
    const h = await harness({ app: { blocker: { code: "emulator_rejected", when: "launch" } } });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "emulator_rejected",
      phase: "pre_send",
    });
    expect((await h.store.readPlatformStatus()).platforms.deepseek).toMatchObject({
      status: "unavailable",
      failureCode: "emulator_rejected",
      batchId: BATCH,
      answerId: ANSWER_IDS[0],
    });
    await expectNothingSent(h);
  });

  it.each([
    ["a required control is missing", { app: { missing: "new_conversation" } }, "pre_send"],
    ["an undeclared dialog covers the App", { app: { undeclaredDialog: "launch" } }, "pre_send"],
    ["the send control never appears", { app: { missing: "send" } }, "pre_send"],
    [
      "the composer keeps different characters",
      { question: "合成问题，合成补充", app: { composerTruncates: true } },
      "pre_send",
    ],
    ["the answer is the question", { app: { echo: true } }, "post_send"],
    [
      "the copied answer is the question",
      {
        app: { echo: true },
        contract: (contract) =>
          void (contract.answer = {
            method: "copy",
            copy: { id: "com.larus.nova:id/msg_action_copy" },
          }),
      },
      "post_send",
    ],
    // The sent text is the bare question, and Apps re-space what they show: an echo differs
    // from the question in spaces only.
    [
      "the answer is the question as the App re-spaces it",
      { question: "合成ulinktek问题，合成补充", app: { echo: true, respaceBubble: true } },
      "post_send",
    ],
    [
      "the copied answer is the question as the App re-spaces it",
      {
        question: "合成ulinktek问题，合成补充",
        app: { echo: true, respaceBubble: true },
        contract: (contract) =>
          void (contract.answer = {
            method: "copy",
            copy: { id: "com.larus.nova:id/msg_action_copy" },
          }),
      },
      "post_send",
    ],
  ] satisfies [string, HarnessOptions, string][])(
    "app_contract_changed: %s",
    async (_name, options, phase) => {
      const h = await harness(options);
      expect(await h.collect()).toMatchObject({
        status: "failed",
        failureCode: "app_contract_changed",
        phase,
      });
      if (phase === "pre_send") await expectNothingSent(h);
      else expect(await h.store.readLedger()).toHaveLength(1);
      const [record] = await h.records();
      expect(record).toMatchObject({ answerText: null, screenshot: { file: "failure.png" } });
    },
  );

  it("allows one late composer refresh without typing or sending twice", async () => {
    const h = await harness({ recording: "off" });
    const open = h.drivers.open.bind(h.drivers);
    let stale = true;
    h.drivers.open = async (target) => {
      const driver = await open(target);
      const read = driver.readText.bind(driver);
      driver.readText = async (element) => {
        const text = await read(element);
        if (stale && text === QUESTION) {
          stale = false;
          return "";
        }
        return text;
      };
      return driver;
    };
    expect((await h.collect()).status).toBe("valid");
    expect(stale).toBe(false);
    expect(h.driverCalls().filter((c) => c === "setText")).toHaveLength(1);
    expect(h.app.sent).toEqual([QUESTION]);
  });

  // 2026-12-11: whitespace is not compared on read-back, so a re-spacing composer still sends.
  it("sends when the composer keeps the question with different whitespace", async () => {
    const h = await harness({
      question: "合成问题\n\n合成补充",
      app: { composerDropsBlankLines: true },
    });
    expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
    expect(await h.store.readLedger()).toHaveLength(1);
  });

  it("app_contract_changed: several matches are not resolved by guessing", async () => {
    // Several text views match the second step; without an explicit `pick` it refuses to choose.
    const ambiguous = await harness({
      contract: (value) =>
        void Object.assign(value, {
          newConversation: {
            steps: [
              { tap: { id: "com.larus.nova:id/back_icon" } },
              { tap: { className: "android.widget.TextView" } },
            ],
            emptyMarker: { id: "com.larus.nova:id/larus_mode_switch_welcome_title" },
          },
        }),
    });
    expect(await ambiguous.collect()).toMatchObject({
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    await expectNothingSent(ambiguous);
  });

  // AC-A8 as changed on 2026-12-11: versions, language and review date that do not agree with
  // the review are logged as drift and the question is still asked. A changed screen fails on
  // the screen itself (`app_contract_changed`).
  it.each([
    [
      "the installed version is not the reviewed one",
      { emulators: [emulatorA({ packages: { "com.larus.nova": "15.8.0" } }), emulatorB()] },
      ["version_mismatch"],
    ],
    [
      "the contract was reviewed for another version",
      { contract: (contract) => void (contract.appVersions = ["15.6.0"]) },
      ["version_mismatch"],
    ],
    [
      "the contract was reviewed in another language",
      { contract: (contract) => void (contract.locale = "en-US") },
      ["locale_mismatch"],
    ],
    [
      "the review is dated in the future",
      { contract: (contract) => void (contract.reviewedAt = "2026-11-15T04:05:00.000Z") },
      ["review_in_future"],
    ],
  ] satisfies [string, HarnessOptions, string[]][])(
    "contract drift is logged, not refused: %s",
    async (_name, options, reasons) => {
      const h = await harness(options);
      expect(await h.collect()).toMatchObject({ status: "valid", failureCode: null });
      expect(await h.store.readLedger()).toHaveLength(1);
      expect(h.logs).toContainEqual(
        expect.objectContaining({
          event: "app_contract_drift",
          device: DEVICE_A,
          platform: "deepseek",
          reasons,
        }),
      );
      expect(h.logs.some((line) => line.event === "app_contract_rejected")).toBe(false);
    },
  );

  it("app_contract_unverified: a contract written for another package is still refused", async () => {
    const h = await harness({ contract: (contract) => void (contract.package = "com.other.app") });
    expect(await h.collect()).toEqual({
      answerId: null,
      status: "failed",
      failureCode: "app_contract_unverified",
      phase: "pre_send",
    });
    expect(await h.records()).toEqual([]);
    expect(h.drivers.opened).toEqual([]);
    await expectNothingSent(h);
    expect(h.logs).toContainEqual({
      event: "app_contract_rejected",
      device: DEVICE_A,
      platform: "deepseek",
      reason: "package_mismatch",
    });
  });

  it("collection_timeout: an answer that never completes keeps its partial text but is not valid", async () => {
    const h = await harness({ app: { neverCompletes: true } });
    const startedAt = h.clock.now().getTime();
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "post_send",
    });
    // Default limit: 300 s from the send.
    expect(h.clock.now().getTime() - startedAt).toBeGreaterThanOrEqual(300_000);
    const [record] = await h.records();
    expect(record).toMatchObject({ answerText: "合成回答第一段", completedAt: null });
    expect(record!.sentAt).not.toBeNull();
  });

  it("collection_timeout: the wait limit is configurable", async () => {
    const h = await harness({
      app: { generationMs: 60_000 },
      timings: { completionTimeoutMs: 30_000 },
    });
    expect(await h.collect()).toMatchObject({ failureCode: "collection_timeout" });
  });

  // AC-A14 as changed on 2026-12-11: a recorder problem no longer holds the question back; the
  // sample is taken without a complete video and ends as evidence_incomplete.
  it("asks without a video when the recorder does not start", async () => {
    const h = await harness({ recorder: { process: "never_appears" } });
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "evidence_incomplete",
      failureCode: null,
      phase: "post_send",
      evidenceIssue: "recorder_exited",
    });
    expect(await h.store.readLedger()).toHaveLength(1);
    expect(h.logs).toContainEqual(
      expect.objectContaining({ event: "app_recording_unavailable", device: DEVICE_A }),
    );
    expect(await h.records()).toMatchObject([
      { status: "evidence_incomplete", failureCode: null, video: null },
    ]);
  });

  it("still sends when the recorder dies before the send", async () => {
    const h = await harness();
    // The recorder process ends on its own while the question is being typed.
    h.hooks.intercept = (method) => {
      if (method === "setText") h.recorderDevice.crash();
    };
    expect(await h.collect()).toMatchObject({
      status: "evidence_incomplete",
      failureCode: null,
      phase: "post_send",
      evidenceIssue: "recorder_exited",
    });
    expect(await h.store.readLedger()).toHaveLength(1);
  });
});

describe("evidence of a sent question", () => {
  // AC-A14: an interrupted recording makes the sample evidence_incomplete and leaves the cell
  // pending, so a rerun of the batch collects it again.
  it("marks the record evidence_incomplete when the recording breaks after the send", async () => {
    const h = await harness();
    h.hooks.intercept = () => {
      if (h.app.sent.length > 0) h.recorderDevice.crash();
    };
    expect(await h.collect()).toEqual({
      answerId: ANSWER_IDS[0],
      status: "evidence_incomplete",
      failureCode: null,
      phase: "post_send",
      evidenceIssue: "recorder_exited",
    });
    const records = await h.records();
    expect(records[0]).toMatchObject({
      status: "evidence_incomplete",
      evidenceIssue: "recorder_exited",
      answerText: "合成回答第一段\n合成回答第二段",
      video: { file: `${ANSWER_IDS[0]}.mp4` },
    });
    // The send was counted, and the cell is still pending for the next run.
    expect(await h.store.readLedger()).toHaveLength(1);
    expect(pendingCells([QUESTION], ["deepseek"], records)).toEqual([
      { platformCode: "deepseek", questionText: QUESTION },
    ]);

    // The rerun asks again and the cell is done once a complete sample exists.
    h.hooks.intercept = undefined;
    h.clock.advance(600_000);
    const again = await h.collect();
    expect(again).toMatchObject({ answerId: ANSWER_IDS[1], status: "valid" });
    expect(h.app.sent).toEqual([QUESTION, QUESTION]);
    expect(pendingCells([QUESTION], ["deepseek"], await h.records())).toEqual([]);
  });

  it("marks the record evidence_incomplete when the video is shorter than send to completion", async () => {
    const h = await harness({ recorder: { ffprobe: ffprobeAnswer("1.000000") } });
    expect(await h.collect()).toMatchObject({
      status: "evidence_incomplete",
      evidenceIssue: "too_short",
    });
  });

  it("marks the record evidence_incomplete when the completion screenshot cannot be taken", async () => {
    const h = await harness();
    h.hooks.intercept = (method) => {
      if (method === "screenshot") throw new DriverError("command_failed");
    };
    expect(await h.collect()).toMatchObject({
      status: "evidence_incomplete",
      evidenceIssue: "screenshot_failed",
    });
    expect((await h.records())[0]).toMatchObject({ screenshot: null, uiDump: { file: "ui.xml" } });
  });

  it("ends an attempt that was aborted before the send as a failure with nothing sent", async () => {
    const h = await harness();
    const abort = new AbortController();
    h.hooks.intercept = (method) => {
      if (method === "setText") abort.abort();
    };
    expect(await h.collect(abort.signal)).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    expect(await h.records()).toHaveLength(1);
  });

  it("ends an attempt that is aborted while the App is still starting, with nothing sent", async () => {
    const h = await harness({ app: { slowStartReads: 1_000 } });
    const abort = new AbortController();
    h.hooks.intercept = (method) => {
      if (method === "foregroundPackage") abort.abort();
    };
    const startedAt = h.clock.now().getTime();
    expect(await h.collect(abort.signal)).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    // Still starting: nothing was recorded yet, so there is no record.
    expect(await h.records()).toEqual([]);
    // Aborted at the first wait instead of waiting out the start-up limit.
    expect(h.clock.now().getTime()).toBe(startedAt);
    expect(h.drivers.opened.map((driver) => driver.closed)).toEqual([true]);
  });

  it("ends an attempt that is aborted while waiting for the answer with a record", async () => {
    const h = await harness({ app: { neverCompletes: true } });
    const abort = new AbortController();
    h.hooks.intercept = () => {
      if (h.app.sent.length > 0) abort.abort();
    };
    expect(await h.collect(abort.signal)).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "post_send",
    });
    // Aborted at once instead of waiting out the 300 s limit.
    expect(h.clock.now().getTime() - Date.parse("2026-11-15T04:00:00.000Z")).toBeLessThan(60_000);
  });
});

describe("login probe", () => {
  async function probe(
    options: {
      app?: Omit<MockChatOptions, "now">;
      reviewedAt?: string;
      package?: string;
      popup?: boolean;
    } = {},
  ) {
    const clock = steppingClock();
    const app = new MockChatApp({ now: clock.now, ...options.app });
    const drivers = new MockDrivers({ [DEVICE_A]: app });
    const config = parseBindings(bindingsFixture());
    const binding = resolveBindings(config)[0]!;
    const logs: Record<string, unknown>[] = [];
    const login = createLoginProbe({
      contracts: new ContractSource({
        load: async () =>
          appContractSchema.parse({
            ...referenceContract(options.reviewedAt),
            ...(options.package ? { package: options.package } : {}),
          }),
      }),
      drivers,
      now: clock.now,
      sleep: clock.sleep,
      log: (line) => logs.push(line),
    });
    const result = await login(binding, {
      deviceId: DEVICE_A,
      serial: "emulator-5556",
      bootCompleted: true,
      actual: {
        androidVersion: "15",
        abi: "arm64-v8a",
        pageSize: "4k",
        locale: "zh-Hans-CN",
        timezone: "Asia/Shanghai",
      },
      mismatches: [],
      failure: null,
    });
    return { result, app, drivers, logs };
  }

  it("reports a logged-in account and leaves the App on the home screen", async () => {
    const { result, app, drivers } = await probe();
    expect(result).toBe("logged_in");
    expect(app.screen().foreground).toBe("com.android.launcher3");
    expect(drivers.opened[0]!.closed).toBe(true);
    // Looking only: nothing typed, nothing sent.
    expect(drivers.opened[0]!.calls).not.toContain("setText");
    expect(app.sent).toEqual([]);
  });
  it("reports login_required when the logged-in marker is not there", async () => {
    const { result, drivers } = await probe({ app: { loggedIn: false } });
    expect(result).toBe("login_required");
    expect(drivers.opened[0]!.calls).not.toContain("home");
    expect(drivers.opened[0]!.closed).toBe(true);
  });
  it("closes a declared popup first", async () => {
    expect((await probe({ app: { popup: true } })).result).toBe("logged_in");
  });
  it("reports the blocker it sees without touching it", async () => {
    const { result, drivers } = await probe({
      app: { blocker: { code: "challenge_required", when: "launch" } },
    });
    expect(result).toBe("challenge_required");
    expect(drivers.opened[0]!.calls).not.toContain("tap");
    expect(drivers.opened[0]!.calls).not.toContain("home");
    expect(drivers.opened[0]!.closed).toBe(true);
  });
  it("reports an App that does not start as app_crashed and logs the cause in fixed words", async () => {
    const { result, drivers, logs } = await probe({ app: { crash: "launch" } });
    expect(result).toBe("app_crashed");
    expect(logs).toEqual([
      {
        event: "app_login_probe_failed",
        device: DEVICE_A,
        platform: "doubao",
        failureCode: "app_crashed",
        cause: "startup_timeout",
      },
    ]);
    expect(drivers.opened[0]!.closed).toBe(true);
  });
  it("reports app_contract_unverified for an unusable contract without opening a session", async () => {
    // A review dated in the future is only drift since 2026-12-11; another package still refuses.
    const { result, drivers } = await probe({ package: "com.example.other" });
    expect(result).toBe("app_contract_unverified");
    expect(drivers.opened).toEqual([]);
  });
});

// Design §16.8: an App that draws its own screen. Its controls are image views without any
// label and its texts are content descriptions (real device, Zhipu Qingyan 3.8.7; the App here
// is synthetic).
describe("an App whose controls carry no label", () => {
  const sources = [
    {
      title: "合成来源一",
      snippet: ["合成摘要第一行", "合成摘要第二行"],
      url: "https://source.example/1",
    },
    { title: "合成来源二", url: "http://source.example/2" },
    { title: "合成来源三", snippet: [], url: "https://source.example/3" },
  ];

  it("asks, copies the answer and reads title and link of every source", async () => {
    const h = await harness({ recording: "off", icons: { citations: sources } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.icons.sent).toEqual([QUESTION]);
    // No tap landed on the attach, voice, table, speak or share icon, on a mode switch, a
    // follow-up or a source card.
    expect(h.icons.strayTaps).toEqual([]);
    const [record] = await h.records();
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
    expect(record!.citations).toEqual([
      { title: "合成来源一", site: null, url: "https://source.example/1" },
      { title: "合成来源二", site: null, url: "http://source.example/2" },
      { title: "合成来源三", site: null, url: "https://source.example/3" },
    ]);
    expect(record!.citationsStatus).toBe("read");
    expect(record!.searchState).toMatchObject({ webSearch: "on" });
  });

  it("leaves a conversation that is open for a new one before it asks", async () => {
    const h = await harness({ recording: "off", icons: { startInConversation: true } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.icons.sent).toEqual([QUESTION]);
    expect(h.icons.strayTaps).toEqual([]);
    const [record] = await h.records();
    expect(record!.citationsStatus).toBe("absent");
    expect(record!.searchState).toMatchObject({ webSearch: "unknown" });
  });

  // The paragraphs of an answer take a tap, as the mode switch of the home screen does, and one
  // of them can read "任务". A marker that is only those words is then there in a conversation,
  // and so is the `unless` of the step that would leave it.
  const LINE_LIKE_SWITCH = ["任务", "合成回答第二段"];
  it("leaves an open conversation one of whose lines reads like the mode switch", async () => {
    const h = await harness({
      recording: "off",
      // The conversation is open in the middle of its answer: neither the source entry nor the
      // row of icons is in the hierarchy, so nothing but the marker tells it from an empty one.
      // The marker is the two halves of the switch side by side; a line of an answer stands
      // alone in its row, whatever it reads.
      icons: { startInConversation: true, endBelowScreen: true, answer: LINE_LIKE_SWITCH },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.icons.sent).toEqual([QUESTION]);
    // No send in a conversation that was open, and no tap on anything else.
    expect(h.icons.strayTaps).toEqual([]);
    const [record] = await h.records();
    expect(record!.answerText).toBe(LINE_LIKE_SWITCH.join("\n"));
  });
  it("is held back by the answer's own controls where the marker is only the switch's words", async () => {
    const words = { desc: "任务", clickable: true };
    const h = await harness({
      recording: "off",
      icons: { startInConversation: true, answer: LINE_LIKE_SWITCH },
      iconContract: (contract) => {
        contract.newConversation.steps[1]!.unless = words;
        Object.assign(contract.newConversation, { emptyMarker: words });
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "conversation_not_empty",
    });
    expect(h.icons.sent).toEqual([]);
    expect(h.icons.strayTaps).toEqual([]);
    expect(await h.store.readLedger()).toEqual([]);
  });

  // Real device, 2026-11-16: a text set into the input without the keyboard is reported back
  // by the field's view, while the App still shows its placeholder and the icon at the right
  // of the composer still switches to voice input. The first attended question was "sent" by
  // tapping that icon.
  it("sends nothing when the App has not taken the text, although the field reports it", async () => {
    const h = await harness({
      recording: "off",
      icons: {},
      // Without the step that gives the input the keyboard.
      iconContract: (contract) => void (contract.composer.prepare = []),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    // No send icon; the image views that do not say they take a tap are pictures, several.
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      cause: "selector_ambiguous",
    });
    expect(h.icons.sent).toEqual([]);
    expect(h.icons.strayTaps).toEqual([]);
    expect(await h.store.readLedger()).toEqual([]);
    expect(h.sentCallbacks()).toBe(0);
  });
  it("taps the voice switch where the send control is named by its place alone", async () => {
    const h = await harness({
      recording: "off",
      icons: {},
      timings: { completionTimeoutMs: 30_000 },
      iconContract: (contract) =>
        Object.assign(contract.composer, {
          prepare: [],
          send: { className: "android.widget.ImageView", unlabeled: true, pick: "last" },
        }),
    });
    // Counted as sent, never asked: what the selector above cost on the real device.
    expect(await h.collect()).toMatchObject({ status: "failed", phase: "post_send" });
    expect(h.icons.sent).toEqual([]);
    expect(h.icons.strayTaps).toEqual(["voice"]);
    expect(await h.store.readLedger()).toHaveLength(1);
  });
  it("gives the send icon time to be the only match while the screen still changes", async () => {
    // The hint above the composer, with its two pictures, is still on screen for a moment
    // after the text is typed: three image views meet the send selector, then one.
    const h = await harness({ recording: "off", icons: { hintLingersMs: 1_500 } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.icons.sent).toEqual([QUESTION]);
    expect(h.icons.strayTaps).toEqual([]);
  });

  it("does not take the row of icons for the end of the answer while it is being written", async () => {
    const h = await harness({ recording: "off", icons: { generationMs: 45_000 } });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(
      Date.parse(record!.completedAt!.utc) - Date.parse(record!.sentAt!.utc),
    ).toBeGreaterThanOrEqual(45_000);
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
  });

  it("reads a source list longer than the screen card by card", async () => {
    const many = Array.from({ length: 9 }, (_, index) => ({
      title: `合成来源${index + 1}`,
      url: `https://source.example/${index + 1}`,
    }));
    const h = await harness({
      recording: "off",
      icons: { citations: many, sourcesViewport: 4 },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    const [record] = await h.records();
    expect(record!.citations.map((source) => source.title)).toEqual(
      many.map((source) => source.title),
    );
  });

  it("leaves the sources out when one of them has no link, and keeps the answer", async () => {
    const h = await harness({
      recording: "off",
      icons: { citations: [...sources, { title: "合成来源四", url: null }] },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    const [record] = await h.records();
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
    expect(record!.citations).toEqual([]);
    expect(record!.citationsStatus).toBe("unreadable");
    expect(record!.citationsIssue).toBe("citation_count");
    expect(h.icons.strayTaps).toEqual([]);
  });

  // The self-check's look at the login state, on the given device model and contract.
  function probeLogin(
    h: Awaited<ReturnType<typeof harness>>,
    drivers: MockDrivers = h.drivers,
    contract = iconAppContract(),
  ) {
    const probe = createLoginProbe({
      contracts: new ContractSource({
        load: async () =>
          appContractSchema.parse({ ...contract, platformCode: h.binding.platformCode }),
      }),
      drivers,
      now: h.clock.now,
      sleep: h.clock.sleep,
    });
    return probe(h.binding, {
      deviceId: DEVICE_A,
      serial: "emulator-5556",
      bootCompleted: true,
      actual: {
        androidVersion: "15",
        abi: "arm64-v8a",
        pageSize: "4k",
        locale: "zh-Hans-CN",
        timezone: "Asia/Shanghai",
      },
      mismatches: [],
      failure: null,
    });
  }
  it("looks for the logged-in marker behind the menu icon", async () => {
    for (const [loggedIn, expected] of [
      [true, "logged_in"],
      [false, "login_required"],
    ] as const) {
      const h = await harness({ icons: { loggedIn } });
      expect(await probeLogin(h)).toBe(expected);
      expect(h.icons.sent).toEqual([]);
    }
  });
  // A selector that names a view by its class and its place fits a view of any screen. This
  // contract declares no blocker (none was ever seen in the App it is shaped after), so on a
  // screen it does not know nothing stops a step, and "the first icon" is whatever that screen
  // puts first.
  it("taps no icon of a screen it does not know where a step first waits for a view of its own", async () => {
    const taps: string[] = [];
    const icon = (name: string, beside = false): MockNode => ({
      className: "android.widget.ImageView",
      onTap: () => void taps.push(name),
      ...(beside ? { beside } : {}),
    });
    // A synthetic screen asking for a login: a close icon, a field, a box to tick and two more
    // ways to log in, none of them with a label.
    const wall: MockModel = {
      screen: () => ({
        foreground: MOCK_PACKAGE,
        nodes: [
          icon("close"),
          { desc: "合成登录页" },
          { className: "android.widget.EditText", text: "" },
          icon("agree"),
          icon("login_way_one"),
          icon("login_way_two", true),
        ],
      }),
      activate: () => undefined,
      terminate: () => undefined,
      back: () => undefined,
      home: () => undefined,
      swipe: () => undefined,
      clipboard: () => "",
    };
    const h = await harness({ icons: {} });
    const drivers = () => new MockDrivers({ [DEVICE_A]: wall });

    // The contract's first step waits for a view only the App's own chat screen has (the model
    // name of its top bar): the missing view ends the look and nothing is tapped.
    expect(await probeLogin(h, drivers())).toBe("app_contract_changed");
    expect(taps).toEqual([]);

    // Without that step the first icon of whatever screen is there is tapped.
    const unanchored = iconAppContract();
    unanchored.loggedIn.open.shift();
    expect(await probeLogin(h, drivers(), unanchored)).toBe("login_required");
    expect(taps).toEqual(["close"]);
    // On the App's own screens both look the same.
    expect(await probeLogin(h, h.drivers, unanchored)).toBe("logged_in");
  });
});

describe("notices the App writes in place of an answer", () => {
  const TEXT_VIEW = "android.widget.TextView";
  const QUOTA = "合成提示：额度已用尽 去升级";
  const BUSY = "合成提示：排队人数过多 去升级";
  const notices = [
    { marker: { className: TEXT_VIEW, text: QUOTA, clickable: false }, as: "rate_limited" },
    { marker: { className: TEXT_VIEW, text: BUSY, clickable: false }, as: "declined" },
  ];
  const withNotices = (contract: ReturnType<typeof referenceContract>) => {
    contract.completion.notices = notices;
  };
  const notice = (text: string): MockNode => ({ className: TEXT_VIEW, text, clickable: false });
  const contains = (nodes: readonly MockNode[], id: string): boolean =>
    nodes.some((node) => node.id === id || contains(node.children ?? [], id));
  // The App has the sent question on screen: from then on it is the conversation of this ask.
  const asked = (screen: MockScreen) => contains(screen.nodes, "com.larus.nova:id/mock_sent_text");
  const elapsed = (h: { clock: { now: () => Date } }, from: number) =>
    h.clock.now().getTime() - from;

  it("ends the wait at once as rate_limited when the account's quota notice replaces the answer", async () => {
    const h = await harness({
      app: { neverCompletes: true },
      contract: withNotices,
      screen: (screen) =>
        asked(screen) ? { ...screen, nodes: [...screen.nodes, notice(QUOTA)] } : screen,
    });
    const started = h.clock.now().getTime();
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "rate_limited",
      phase: "post_send",
    });
    expect(elapsed(h, started)).toBeLessThan(DEFAULT_TIMINGS.completionTimeoutMs);
    expect(h.gate.decide(h.binding)).toMatchObject({ reason: "rate_limited_today" });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      failureCode: "rate_limited",
      cause: "notice_rate_limited",
    });
    // The notice is only looked at: its upgrade link is never tapped.
    expect(JSON.stringify(h.logs)).not.toContain("额度已用尽");
    expect(h.driverCalls()).not.toContain("home");
    expect(h.driverCalls().at(-1)).toBe("close");
  });

  it("checks a visible quota notice before tapping the completion reveal control", async () => {
    const reveal = { id: "com.larus.nova:id/mock_reveal" };
    let revealTaps = 0;
    const h = await syntheticHarness({
      recording: "off",
      app: { neverCompletes: true },
      contract: (contract) => {
        withNotices(contract);
        contract.completion.reveal = [{ tap: reveal, optional: true }];
      },
      screen: (screen) =>
        asked(screen)
          ? {
              ...screen,
              nodes: [
                ...screen.nodes,
                notice(QUOTA),
                {
                  ...reveal,
                  onTap: () => {
                    revealTaps++;
                  },
                },
              ],
            }
          : screen,
    });
    expect(await h.collect()).toMatchObject({ failureCode: "rate_limited", phase: "post_send" });
    expect(revealTaps).toBe(0);
    expect(h.driverCalls()).not.toContain("home");
    expect(h.driverCalls().at(-1)).toBe("close");
  });

  it("ends the wait at once as an ordinary timeout when the platform declines this question", async () => {
    const h = await harness({
      app: { neverCompletes: true },
      contract: withNotices,
      screen: (screen) =>
        asked(screen) ? { ...screen, nodes: [...screen.nodes, notice(BUSY)] } : screen,
    });
    const started = h.clock.now().getTime();
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "post_send",
    });
    expect(elapsed(h, started)).toBeLessThan(DEFAULT_TIMINGS.completionTimeoutMs);
    // The account is fine: the binding is not stopped for the day.
    expect(h.gate.decide(h.binding)).not.toMatchObject({ reason: "rate_limited_today" });
    expect(h.logs.find((line) => line.event === "app_attempt_failure_cause")).toMatchObject({
      failureCode: "collection_timeout",
      cause: "platform_declined",
    });
    // Whatever partial text is on screen stays evidence of a failed record, never an answer.
    expect((await h.records())[0]).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
    });
  });

  it("asks normally when a notice shows before the question is sent, as in an older conversation", async () => {
    const h = await harness({
      contract: withNotices,
      screen: (screen) =>
        asked(screen) ? screen : { ...screen, nodes: [...screen.nodes, notice(QUOTA)] },
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.gate.decide(h.binding)).not.toMatchObject({ reason: "rate_limited_today" });
  });

  it("keeps an answer that quotes a notice among other words", async () => {
    const h = await harness({
      app: { answer: ["合成回答第一段", `合成回答引用了“${BUSY}”这句话`] },
      contract: withNotices,
    });
    expect(await h.collect()).toMatchObject({ status: "valid" });
  });

  it("gives a login screen priority over a notice shown with it", async () => {
    const h = await harness({
      app: { blocker: { code: "login_required", when: "after_send" } },
      contract: withNotices,
      screen: (screen) => ({ ...screen, nodes: [...screen.nodes, notice(BUSY)] }),
    });
    expect(await h.collect()).toMatchObject({ status: "failed", failureCode: "login_required" });
  });

  it("changes nothing for a contract without notices", async () => {
    const h = await harness({
      app: { neverCompletes: true },
      screen: (screen) =>
        asked(screen) ? { ...screen, nodes: [...screen.nodes, notice(QUOTA)] } : screen,
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "collection_timeout",
      phase: "post_send",
    });
    expect(h.gate.decide(h.binding)).not.toMatchObject({ reason: "rate_limited_today" });
  });
});

describe("Qwen busy continuation", () => {
  const busy = "当前访问人数过多（合成提示），请稍后再试。";
  const quota = "合成额度用尽";
  const answer = "这是回答正文，没有引用。";
  const id = (name: string) => `${MOCK_PACKAGE}:id/${name}`;
  const setup = async (
    busyRounds: number,
    options: {
      quota?: boolean;
      hidden?: boolean;
      text?: string;
      footnotes?: "none" | "broken";
      loseContext?: boolean;
      recover?: "next_poll" | "after_wait" | "streaming";
      quotaAfterWait?: boolean;
    } = {},
  ) => {
    const oldCopy = vi.fn();
    let waits = 0;
    let busySince: number | undefined;
    let resumedAt: number | undefined;
    const h = await syntheticHarness({
      recording: "off",
      platformCode: "qwen",
      app: { generationMs: 0, citations: [], answer: [answer] },
      contract: (c) => {
        c.answer = { method: "copy", copy: { id: id("msg_action_copy") } };
        if (options.footnotes) {
          c.citations.inlineFootnotes = {
            textView: { className: "android.widget.TextView" },
            header: { id: id("back_icon") },
            composer: { id: id("input_text") },
            diameterPx: 27,
            fill: 219,
            maxWindows: 2,
            searchSummary: {},
          };
        }
        c.completion.generating = { id: id("generating") };
        c.completion.notices = [
          { marker: { text: busy }, as: "declined" },
          { marker: { text: quota }, as: "rate_limited" },
        ];
      },
      screen: (screen, app) => ({
        ...screen,
        nodes: screen.nodes.map((node) => {
          if (node.id !== id("message_list") || !app.sent.length) return node;
          const now = h.clock.now().getTime();
          const nextPoll =
            options.recover === "next_poll" && busySince !== undefined && now > busySince;
          const changed = options.loseContext && (nextPoll || waits >= busyRounds);
          const streaming = resumedAt === now;
          const prior = app.sent
            .slice(0, -1)
            .flatMap((text) => [
              { text: changed && text === QUESTION ? "另一会话" : text },
              { text: busy, className: "android.widget.TextView", hasClickableSpan: true },
              { id: id("msg_action_copy"), onTap: oldCopy },
              { id: id("msg_action_regenerate") },
            ]);
          const current = node.children!.map((row) => {
            if (changed && row.text === QUESTION) return { ...row, text: "另一会话" };
            if (row.text !== answer) return row;
            if (app.sent.length <= busyRounds) {
              busySince ??= now;
              const recovered =
                nextPoll ||
                ((options.recover === "after_wait" || options.recover === "streaming") &&
                  waits >= busyRounds);
              if (!recovered) return { ...row, text: options.text ?? busy };
            }
            return { ...row, hasClickableSpan: options.footnotes === "broken" };
          });
          return {
            ...node,
            children: [
              ...prior,
              ...(streaming
                ? [{ text: app.sent.at(-1)! }, { id: id("generating") }]
                : options.hidden && prior.length
                  ? []
                  : current),
              ...(options.quota || (options.quotaAfterWait && waits) ? [{ text: quota }] : []),
            ],
          };
        }),
      }),
    });
    if (options.footnotes) {
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.screenshotBytes = async () => PNG.sync.write(new PNG({ width: 120, height: 2400 }));
        driver.tapPoint = async () => {
          throw Error("unexpected source");
        };
        return driver;
      };
    }
    const confirmed = vi.fn(async () => {});
    const wait = vi.fn(async () => {
      waits++;
      if (options.recover === "streaming") resumedAt = h.clock.now().getTime();
    });
    const noteSent = vi.fn();
    const stop = new AbortController();
    const ask = () =>
      h.collect(undefined, {
        task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
        onSendIntent: async () => {},
        onConfirmedSend: confirmed,
        stopping: stop.signal,
        qwenFollowUp: { wait, guard: () => {}, noteSent },
      });
    return { ...h, ask, confirmed, wait, noteSent, stop, oldCopy };
  };

  it("lets a transient busy bubble settle before reserving a follow-up", async () => {
    const h = await setup(1, { recover: "next_poll" });
    expect(await h.ask()).toMatchObject({ status: "valid" });
    expect(h.wait).not.toHaveBeenCalled();
    expect(h.logs.some((line) => line.event === "app_qwen_busy_confirmed")).toBe(false);
    expect(h.app.sent).toEqual([QUESTION]);
    expect(h.records[0]?.answerText).toBe(answer);
  });
  it("waits for a reply which is still generating when the send clock opens", async () => {
    const h = await setup(1, { recover: "streaming" });
    expect(await h.ask()).toMatchObject({ status: "valid" });
    expect(h.app.sent).toEqual([QUESTION]);
    expect(h.records[0]?.answerText).toBe(answer);
  });
  it("does not accept unrelated controls when the original busy bubble disappears", async () => {
    const h = await setup(1, { recover: "next_poll", loseContext: true });
    expect(await h.ask()).toMatchObject({ failureCause: "completion_deadline" });
    expect(h.wait).not.toHaveBeenCalled();
    expect(h.app.sent).toEqual([QUESTION]);
  });
  it.each([1, 2])("reads a late reply during cooldown %i without another send", async (round) => {
    const h = await setup(round, { recover: "after_wait", footnotes: "none" });
    expect(await h.ask()).toMatchObject({ status: "valid" });
    expect(h.app.sent).toEqual([QUESTION, "？？"].slice(0, round));
    expect(h.ledger).toHaveLength(round);
    expect(h.confirmed).toHaveBeenCalledTimes(1);
    expect(h.noteSent).toHaveBeenCalledTimes(round - 1);
    expect(h.logs).toContainEqual(
      expect.objectContaining({ event: "app_qwen_reply_recovered", followUps: round - 1 }),
    );
    expect(h.oldCopy).not.toHaveBeenCalled();
    expect(h.records[0]).toMatchObject({
      questionText: QUESTION,
      answerText: answer,
      citationsStatus: "absent",
    });
  });
  it.each([1, 2])(
    "rejects a different conversation at cooldown %i even with the same follow-up",
    async (round) => {
      const h = await setup(round, { recover: "after_wait", loseContext: true });
      expect(await h.ask()).toMatchObject({ failureCause: "platform_declined" });
      expect(h.app.sent).toEqual([QUESTION, "？？"].slice(0, round));
    },
  );
  it("keeps quota and citation checks on late replies", async () => {
    const limited = await setup(1, { recover: "after_wait", quotaAfterWait: true });
    expect(await limited.ask()).toMatchObject({ failureCode: "rate_limited" });
    const broken = await setup(1, { recover: "after_wait", footnotes: "broken" });
    expect(await broken.ask()).toMatchObject({ failureCode: "citation_incomplete" });
    for (const h of [broken, limited]) expect(h.app.sent).toEqual([QUESTION]);
  });

  it.each([1, 2])(
    "keeps the original question and only copies the last of %i retries",
    async (rounds) => {
      const h = await setup(rounds);
      expect(await h.ask()).toMatchObject({ status: "valid" });
      expect(h.app.sent).toEqual([QUESTION, "？？", "？？？"].slice(0, rounds + 1));
      expect(h.confirmed).toHaveBeenCalledTimes(1);
      expect(h.noteSent).toHaveBeenCalledTimes(rounds);
      expect(h.oldCopy).not.toHaveBeenCalled();
      const ledger = h.ledger;
      expect(ledger).toHaveLength(rounds + 1);
      expect(h.records).toMatchObject([
        {
          questionText: QUESTION,
          sentText: QUESTION,
          answerText: answer,
          citations: [],
          citationsStatus: "absent",
          sentAt: { utc: ledger[0]!.sentAt },
        },
      ]);
    },
  );
  it.each(["none", "broken"] as const)(
    "checks only the newest turn's footnotes (%s)",
    async (footnotes) => {
      const h = await setup(1, { footnotes });
      const outcome = await h.ask();
      expect(h.app.sent).toEqual([QUESTION, "？？"]);
      if (footnotes === "none")
        expect(h.records[0]).toMatchObject({
          status: "valid",
          citations: [],
          citationsStatus: "absent",
        });
      else expect(outcome.failureCode).toBe("citation_incomplete");
    },
  );
  it.each([true, false])(
    "distinguishes a Qwen placeholder from the exact same draft: %s",
    async (showing) => {
      const h = await setup(1);
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        const read = driver.readText.bind(driver);
        const xml = driver.hierarchy.bind(driver);
        driver.readText = async (element) => (await read(element)) || "发消息...";
        driver.hierarchy = async () =>
          (await xml()).replace(
            'class="android.widget.EditText" text=""',
            `class="android.widget.EditText" text="发消息..." hint="发消息..." showing-hint="${showing}"`,
          );
        return driver;
      };
      const outcome = await h.ask();
      if (showing) expect(outcome.status).toBe("valid");
      else expect(outcome.failureCause).toBe("qwen_draft");
      expect(h.app.sent).toEqual(showing ? [QUESTION, "？？"] : [QUESTION]);
    },
  );
  it("does not continue after a conversation change during cooldown", async () => {
    const h = await setup(1, { loseContext: true });
    expect(await h.ask()).toMatchObject({ failureCause: "platform_declined" });
    expect(h.app.sent).toEqual([QUESTION]);
  });
  it("ends after two continuations, without submitting a busy notice", async () => {
    const h = await setup(3);
    expect(await h.ask()).toMatchObject({ failureCause: "platform_declined", phase: "post_send" });
    expect(h.app.sent).toEqual([QUESTION, "？？", "？？？"]);
    expect(
      h.logs
        .filter((line) => line.event === "app_qwen_busy_confirmed")
        .map((line) => line.followUps),
    ).toEqual([0, 1, 2]);
    expect(h.confirmed).toHaveBeenCalledTimes(1);
  });
  it("does not treat an old action row as the new answer", async () => {
    const h = await setup(1, { hidden: true });
    expect(await h.ask()).toMatchObject({ failureCause: "completion_deadline" });
    expect(h.oldCopy).not.toHaveBeenCalled();
    expect(h.app.sent).toHaveLength(2);
  });
  it("never continues a stopped attempt", async () => {
    const h = await setup(1);
    h.wait.mockImplementationOnce(async () => h.stop.abort());
    expect(await h.ask()).toMatchObject({ status: "failed", phase: "post_send" });
    expect(h.app.sent).toEqual([QUESTION]);
  });
  it("respects an account quota even with a busy bubble", async () => {
    const h = await setup(1, { quota: true });
    expect(await h.ask()).toMatchObject({ failureCode: "rate_limited" });
    expect(h.app.sent).toEqual([QUESTION]);
  });
  it("does not continue on a quoted phrase or in a local trial", async () => {
    const h = await setup(1, { text: `引用：${busy}` });
    expect(await h.ask()).toMatchObject({ status: "valid" });
    expect(h.app.sent).toEqual([QUESTION]);
    const trial = await setup(1);
    expect(await trial.collect()).toMatchObject({ failureCause: "platform_declined" });
    expect(trial.app.sent).toEqual([QUESTION]);
  });
});

describe("Doubao answer quality", () => {
  const pricing = "✅ 豆 包\u200b订阅选项\n月卡自动续费 ￥12";
  const question = "有哪些轻便的户外照明灯？";

  it("rejects a first-party subscription price sheet after exactly one confirmed send", async () => {
    const h = await syntheticHarness({
      recording: "off",
      platformCode: "doubao",
      question,
      app: { answer: [pricing], citations: [] },
    });
    const confirmed = vi.fn(async () => {});
    const outcome = await h.collect(undefined, {
      task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
      onSendIntent: async () => {},
      onConfirmedSend: confirmed,
    });
    expect(outcome).toMatchObject({
      status: "failed",
      phase: "post_send",
      failureCode: "collection_timeout",
      failureCause: "doubao_unrequested_pricing",
    });
    expect(h.app.sent).toEqual([question]);
    expect(confirmed).toHaveBeenCalledTimes(1);
    expect(h.records[0]).toMatchObject({ status: "failed", answerText: pricing });
    expect(JSON.stringify(h.logs)).not.toContain("订阅选项");
  });

  it.each([
    ["doubao", "豆包的收费标准是什么？", pricing],
    ["doubao", "如何取消自动续费？", pricing],
    ["doubao", question, "可以选用小型露营灯。"],
    ["doubao", question, `以下为引用的反例：${pricing}`],
    ["doubao", question, "豆包会员推荐的灯具价格为￥12"],
    ["kimi", question, pricing],
  ] as const)(
    "does not classify legitimate answers as pricing refusals: %s %s %s",
    async (platformCode, prompt, answer) => {
      const h = await syntheticHarness({
        recording: "off",
        platformCode,
        question: prompt,
        app: { answer: [answer], citations: [] },
      });
      expect(await h.collect()).toMatchObject(
        platformCode === "doubao"
          ? {
              status: "failed",
              failureCode: "citation_incomplete",
              failureCause: "doubao_no_citations",
            }
          : { status: "valid" },
      );
      expect(h.records[0]).toMatchObject({ citationsStatus: "absent", answerText: answer });
    },
  );

  it.each([true, false])("rechecks a previously seen source entry; returns=%s", async (returns) => {
    let entryLookups = () => 0;
    const h = await syntheticHarness({
      recording: "off",
      platformCode: "doubao",
      panelUrls: true,
      app: { citations: [{ title: "合成资料", url: "https://example.org/test" }] },
      screen: (screen) => {
        const looks = entryLookups();
        if (!looks || (returns && looks > 2)) return screen;
        return {
          ...screen,
          nodes: screen.nodes.map((node) => ({
            ...node,
            children: node.children?.filter(
              (child) => child.id !== "com.larus.nova:id/ll_reference_title",
            ),
          })),
        };
      },
    });
    // Hide the entry only after the answer export. Two live misses include the first retry.
    entryLookups = () =>
      h.drivers.opened
        .flatMap((d) => d.lookups)
        .filter((s) => s.id === "com.larus.nova:id/ll_reference_title").length;
    const result = await h.collect();
    expect(entryLookups()).toBeGreaterThan(2);
    expect(h.app.sent).toHaveLength(1);
    if (returns) {
      expect(result.status).toBe("valid");
      expect(h.records[0]).toMatchObject({ citationsStatus: "read" });
    } else {
      expect(result).toMatchObject({ status: "failed", failureCode: "citation_incomplete" });
      expect(h.records[0]).toMatchObject({
        citationsStatus: "unreadable",
        citationsIssue: "citation_entry_disappeared",
      });
    }
  });
});

describe("Doubao second look", () => {
  it("reads a late reference without resending or replacing the answer", async () => {
    let visible = () => false;
    const h = await syntheticHarness({
      platformCode: "doubao",
      recording: "off",
      panelUrls: true,
      app: { citations: [{ title: "延迟来源", url: "https://example.org/late" }] },
      screen: (screen) =>
        visible()
          ? screen
          : {
              ...screen,
              nodes: screen.nodes.map((node) => ({
                ...node,
                children: node.children?.filter(
                  (child) => child.id !== "com.larus.nova:id/ll_reference_title",
                ),
              })),
            },
    });
    visible = () => h.logs.some((line) => line.event === "app_doubao_citation_recheck");
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.records[0]).toMatchObject({
      answerText: "合成回答第一段\n合成回答第二段",
      citations: [{ url: "https://example.org/late" }],
      citationsStatus: "read",
    });
    expect(h.app.sent).toEqual([QUESTION]);
  });
  it("retains the observed search marker but does not mistake it for a citation", async () => {
    const h = await syntheticHarness({
      platformCode: "doubao",
      recording: "off",
      contract: (contract) => {
        contract.searchState = { webSearchOn: { id: "com.larus.nova:id/msg_action_regenerate" } };
      },
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
    });
    expect(h.logs).toContainEqual(
      expect.objectContaining({ event: "app_doubao_citation_recheck", webSearch: "on" }),
    );
    expect(h.records[0]).toMatchObject({ searchState: { webSearch: "on" }, citations: [] });
  });
});

describe("Doubao citation completeness", () => {
  it("keeps the answer and source diagnostics locally when a cited page provides no address", async () => {
    const h = await harness({
      platformCode: "doubao",
      recording: "off",
      app: {
        sourcePages: true,
        citations: [
          { title: "有地址的来源", link: "https://news.example.org/missing-page?id=42" },
          { title: "未取得地址的来源", noShare: true },
        ],
      },
      contract: (contract) => void (contract.citations.links = linksFixture()),
    });
    expect(await h.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
      phase: "post_send",
    });
    const [record] = await h.records();
    expect(record!.answerText).toBe("合成回答第一段\n合成回答第二段");
    expect(record!.citations).toMatchObject([
      { title: "有地址的来源", url: "https://news.example.org/missing-page?id=42" },
      { title: "未取得地址的来源", url: null, link: { issue: "share_missing" } },
    ]);
    expect(h.app.sent).toEqual([QUESTION]);
  });

  it("distinguishes an unreadable source list from an answer with no sources", async () => {
    const unreadable = await harness({
      platformCode: "doubao",
      app: { sourceEntryDead: true, citations: [{ title: "合成来源" }] },
    });
    expect(await unreadable.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
      phase: "post_send",
    });
    const absent = await harness({ platformCode: "doubao", app: { citations: [] } });
    expect(await absent.collect()).toMatchObject({
      status: "failed",
      failureCode: "citation_incomplete",
      failureCause: "doubao_no_citations",
    });
    expect(absent.logs.filter((line) => line.event === "app_doubao_citation_recheck")).toHaveLength(
      1,
    );
    expect(absent.app.sent).toEqual([QUESTION]);
    expect((await absent.records())[0]).toMatchObject({ citationsStatus: "absent", citations: [] });
  });
});

describe("answer mode of a leased task", () => {
  const TASK = { taskId: ANSWER_IDS[1]!, leaseVersion: 1 };
  // The synthetic contract of an App whose thinking switch is declared (`answerModeContract`).
  const withModes = (contract: ReturnType<typeof referenceContract>) => {
    const modes = answerModeContract();
    contract.answerModes = modes.answerModes;
    contract.searchState = modes.searchState;
    contract.answer = modes.answer;
  };
  async function leased(
    app: HarnessOptions["app"],
    contract: HarnessOptions["contract"] = withModes,
  ) {
    const h = await harness({ recording: "off", app: { citations: [], ...app }, contract });
    const counts = { intents: 0, confirmed: 0 };
    const ask = (answerMode?: "fast" | "deep") =>
      h.collect(undefined, {
        task: TASK,
        onSendIntent: async () => void (counts.intents += 1),
        onConfirmedSend: async () => void (counts.confirmed += 1),
        ...(answerMode ? { answerMode } : {}),
      });
    const lookups = () => h.drivers.opened.flatMap((driver) => driver.lookups);
    const cause = () => h.logs.find((line) => line.event === "app_attempt_failure_cause");
    return { ...h, counts, ask, lookups, cause };
  }

  it("asks a task without a mode exactly as before, whatever the contract declares", async () => {
    const plain = await leased({}, () => undefined);
    const capable = await leased({ thinkingSwitch: "on" });
    expect(await plain.ask()).toMatchObject({ status: "valid" });
    expect(await capable.ask()).toMatchObject({ status: "valid" });
    // The same driver commands with the same selectors: the switch is not looked at or touched.
    expect(capable.driverCalls()).toEqual(plain.driverCalls());
    expect(capable.lookups()).toEqual(plain.lookups());
    expect(JSON.stringify(capable.lookups())).not.toContain("mock_thinking");
    expect(capable.app.thinkingTaps).toBe(0);
    // Asked in whatever mode the App was in.
    expect(capable.app.sentThinking).toEqual(["on"]);
    expect((await capable.records())[0]).not.toHaveProperty("answerMode");
    expect(capable.logs.some((line) => line.event === "app_answer_mode_confirmed")).toBe(false);
  });

  it.each([
    { start: "off", mode: "deep", sentWith: "on" },
    { start: "on", mode: "fast", sentWith: "off" },
  ] as const)(
    "switches the App from thinking $start to $mode, sees its marker and sends",
    async ({ start, mode, sentWith }) => {
      const h = await leased({ thinkingSwitch: start });
      expect(await h.ask(mode)).toMatchObject({ status: "valid", failureCode: null });
      expect(h.app.thinkingTaps).toBe(1);
      expect(h.app.sent).toEqual([QUESTION]);
      expect(h.app.sentThinking).toEqual([sentWith]);
      expect(h.counts).toEqual({ intents: 1, confirmed: 1 });
      const [record] = await h.records();
      expect(record!.answerMode).toEqual({ requested: mode, confirmed: true });
      // What the finished screen showed agrees, and the reasoning block is not answer text.
      expect(record!.searchState).toMatchObject({ deepThinking: sentWith });
      expect(record!.answerText).toContain("合成回答第一段");
      expect(record!.answerText).not.toContain("合成思考过程");
      expect(h.logs.filter((line) => line.event === "app_answer_mode_confirmed")).toEqual([
        {
          event: "app_answer_mode_confirmed",
          batchId: BATCH,
          device: DEVICE_A,
          platform: "deepseek",
          answerId: ANSWER_IDS[0],
          mode,
        },
      ]);
      // Neither marker's text reaches the log.
      expect(JSON.stringify(h.logs)).not.toContain("合成思考");
    },
  );

  it.each([
    { start: "on", mode: "deep" },
    { start: "off", mode: "fast" },
  ] as const)(
    "leaves the switch alone when the App is already in $mode",
    async ({ start, mode }) => {
      const h = await leased({ thinkingSwitch: start });
      expect(await h.ask(mode)).toMatchObject({ status: "valid" });
      expect(h.app.thinkingTaps).toBe(0);
      expect(h.app.sentThinking).toEqual([start]);
      expect((await h.records())[0]!.answerMode).toEqual({ requested: mode, confirmed: true });
    },
  );

  it("does not send when the mode's marker never shows after the switch", async () => {
    const h = await leased({ thinkingSwitch: "off", thinkingSwitchDead: true });
    expect(await h.ask("deep")).toEqual({
      answerId: ANSWER_IDS[0],
      status: "failed",
      failureCode: "answer_mode_unconfirmed",
      phase: "pre_send",
      failureCause: "answer_mode_marker_missing",
    });
    expect(h.app.thinkingTaps).toBe(1);
    await expectNothingSent(h);
    expect(h.counts).toEqual({ intents: 0, confirmed: 0 });
    // Nothing was typed either.
    expect(h.driverCalls()).not.toContain("setText");
    expect((await h.records())[0]).toMatchObject({
      status: "failed",
      failureCode: "answer_mode_unconfirmed",
      phase: "pre_send",
      sentAt: null,
      answerText: null,
      answerMode: { requested: "deep", confirmed: false },
    });
    expect(h.cause()).toMatchObject({
      failureCode: "answer_mode_unconfirmed",
      cause: "answer_mode_marker_missing",
    });
  });

  it.each(["while the question is typed", "as the send tap begins"] as const)(
    "does not send when the App shows the other mode %s",
    async (moment) => {
      const h = await leased({ thinkingSwitch: "off" });
      if (moment === "while the question is typed")
        h.hooks.intercept = (method) => {
          if (method === "setText") h.app.thinking = "off";
        };
      else {
        const open = h.drivers.open.bind(h.drivers);
        h.drivers.open = async (target) => {
          const driver = await open(target);
          const tap = driver.tap.bind(driver);
          // The App falls back after the send control was found again, right before the click.
          driver.tap = async (element, beforeClick) => {
            if (beforeClick) h.app.thinking = "off";
            return tap(element, beforeClick);
          };
          return driver;
        };
      }
      expect(await h.ask("deep")).toMatchObject({
        status: "failed",
        failureCode: "answer_mode_unconfirmed",
        phase: "pre_send",
      });
      // It had been switched to deep and confirmed once.
      expect(h.app.thinkingTaps).toBe(1);
      expect(h.logs.some((line) => line.event === "app_answer_mode_confirmed")).toBe(true);
      await expectNothingSent(h);
      // No send intent was recorded: the control plane hears `not_sent`.
      expect(h.counts).toEqual({ intents: 0, confirmed: 0 });
      expect((await h.records())[0]).toMatchObject({
        phase: "pre_send",
        sentAt: null,
        answerMode: { requested: "deep", confirmed: false },
      });
      expect(h.cause()).toMatchObject({
        failureCode: "answer_mode_unconfirmed",
        cause: "answer_mode_other_visible",
      });
    },
  );

  it("does not open the App for a task with a mode when the contract declares none", async () => {
    const h = await leased({ thinkingSwitch: "off" }, () => undefined);
    expect(await h.ask("deep")).toEqual({
      answerId: null,
      status: "failed",
      failureCode: "answer_mode_unconfirmed",
      phase: "pre_send",
      failureCause: "answer_modes_undeclared",
    });
    expect(h.drivers.opened).toHaveLength(0);
    expect(await h.records()).toEqual([]);
    await expectNothingSent(h);
    expect(h.logs).toContainEqual({
      event: "app_attempt_skipped",
      batchId: BATCH,
      device: DEVICE_A,
      platform: "deepseek",
      failureCode: "answer_mode_unconfirmed",
      cause: "answer_modes_undeclared",
    });
  });

  it("calls a declared switch that is not on screen a contract change, with nothing sent", async () => {
    const h = await leased({});
    expect(await h.ask("fast")).toMatchObject({
      status: "failed",
      failureCode: "app_contract_changed",
      phase: "pre_send",
    });
    await expectNothingSent(h);
    expect(h.counts).toEqual({ intents: 0, confirmed: 0 });
    expect(h.cause()).toMatchObject({ cause: "required_view_missing" });
    expect((await h.records())[0]!.answerMode).toEqual({ requested: "fast", confirmed: false });
  });

  it("keeps the class of a blocker that takes the screen while the mode is switched", async () => {
    // A verification screen takes the place of the conversation once the switch was tapped: the
    // marker is missing because of it, which is not an unconfirmed mode.
    const h = await harness({
      recording: "off",
      app: { citations: [], thinkingSwitch: "off" },
      contract: withModes,
      screen: (screen, app) =>
        app.thinkingTaps > 0
          ? {
              foreground: MOCK_PACKAGE,
              nodes: [{ id: `${MOCK_PACKAGE}:id/mock_verification`, text: "合成验证页" }],
            }
          : screen,
    });
    const outcome = await h.collect(undefined, {
      task: TASK,
      onSendIntent: async () => undefined,
      onConfirmedSend: async () => undefined,
      answerMode: "deep",
    });
    expect(h.app.thinkingTaps).toBe(1);
    expect(outcome).toMatchObject({
      status: "failed",
      failureCode: "challenge_required",
      phase: "pre_send",
    });
    await expectNothingSent(h);
  });
});

describe("Doubao long screenshot", () => {
  it.each([
    "enabled",
    "sliding panel",
    "disabled",
    "missing contract",
    "bad png",
    "different version",
    "missing panel rule",
    "clipped source",
    "trailing source",
  ])("isolates diagnostic captures and keeps a single valid answer: %s", async (kind) => {
    const surface = (name: string) => ({
      marker: { id: `${MOCK_PACKAGE}:id/${name}` },
      viewport: {
        left: 0,
        top: kind === "clipped source" && name === "bottom_sheet_title" ? 1300 : 100,
        right: 1080,
        bottom: 1500,
      },
      masks: [],
      hide: [],
    });
    const h = await syntheticHarness({
      recording: "off",
      platformCode: "doubao",
      panelUrls: true,
      features: { longScreenshot: kind !== "disabled" },
      app: {
        answer: ["合成回答"],
        sourceEntryAtEnd: kind === "trailing source",
        citations: [{ title: "来源", url: "https://example.org/a" }],
      },
      contract: (c) => {
        if (kind === "different version") c.appVersions = ["1.0.0"];
        if (kind !== "missing contract")
          c.longScreenshot = {
            width: 1080,
            height: 1600,
            question: { id: `${MOCK_PACKAGE}:id/mock_sent_text` },
            maxSwipes: 2,
            conversation: surface("message_list"),
            ...(kind === "missing panel rule" ? {} : { sources: surface("bottom_sheet_title") }),
          };
      },
    });
    const open = h.drivers.open.bind(h.drivers);
    let frames = 0;
    let sliding = kind === "sliding panel";
    h.drivers.open = async (target) => {
      const driver = await open(target);
      const hierarchy = driver.hierarchy.bind(driver);
      driver.hierarchy = async () => {
        const xml = await hierarchy();
        if (!sliding || !xml.includes("bottom_sheet_title")) return xml;
        sliding = false;
        // First export: titles are already available but the sheet is still moving.
        return xml.replace(/bounds="[^" ]+"/g, 'bounds="[0,1501][1080,1599]"');
      };
      driver.screenshotBytes = async () => {
        frames++;
        if (kind === "bad png") return Buffer.from("not a screenshot");
        const png = new PNG({ width: 1080, height: 1600 });
        for (let y = 0; y < 1600; y++)
          png.data.fill(Buffer.from([frames, y % 256, 32, 255]), y * 1080 * 4, (y + 1) * 1080 * 4);
        return PNG.sync.write(png);
      };
      return driver;
    };
    expect(await h.collect()).toMatchObject({ status: "valid" });
    expect(h.app.sent).toEqual([QUESTION]);
    const record = h.records[0]!;
    expect(record.screenshot?.file).toBe("final.png");
    expect(record.answerText).toBe("合成回答");
    expect(record.citations).toMatchObject([{ title: "来源", url: "https://example.org/a" }]);
    if (
      [
        "enabled",
        "sliding panel",
        "missing panel rule",
        "clipped source",
        "trailing source",
      ].includes(kind)
    ) {
      expect(sliding).toBe(false);
      expect(frames).toBe(1);
      const bytes = await readFile(join(h.directory, "answer.png"));
      expect(record.longScreenshot).toEqual({
        file: "answer.png",
        bytes: bytes.length,
        sha256: createHash("sha256").update(bytes).digest("hex"),
      });
      const png = PNG.sync.read(bytes);
      expect(png.height).toBe(200); // Question and answer, not the source entry or controls.
      expect(png.data[0]).toBe(1);
      expect(png.data.at(-4)).toBe(1);
    } else {
      expect(record.longScreenshot).toBeNull();
      expect(await readdir(h.directory)).not.toContain("answer.png");
      if (kind !== "bad png") expect(frames).toBe(0);
      const reason = {
        disabled: "disabled",
        "missing contract": "layout_missing",
        "different version": "layout_mismatch",
        "bad png": "dimensions",
      }[kind];
      expect(h.logs).toContainEqual(
        expect.objectContaining({ event: "app_screenshot_skipped", reason }),
      );
    }
  });
});

describe("citation rule of a leased task", () => {
  const leased = {
    task: { taskId: ANSWER_IDS[1]!, leaseVersion: 1 },
    onSendIntent: async () => {},
    onConfirmedSend: async () => {},
  };
  const citationRule = { minUsablePercent: 80 };
  const context = {
    nodeId: "mac-local",
    taskId: ANSWER_IDS[1]!,
    leaseVersion: 1,
    revision: "r",
    now: new Date(),
  };

  it.each(["deepseek", "qwen", "kimi", "tencent_yuanbao", "doubao"] as const)(
    "fails a %s answer that shows no sources",
    async (platformCode) => {
      const h = await syntheticHarness({
        platformCode,
        recording: "off",
        app: { citations: [] },
      });
      const citationCounts = { displayed: 0, usable: 0 };
      expect(await h.collect(undefined, { ...leased, citationRule })).toMatchObject({
        status: "failed",
        failureCode: "citation_incomplete",
        failureCause: "no_citations",
        phase: "post_send",
        citationCounts,
      });
      expect(h.records[0]).toMatchObject({
        citationRule,
        citationCounts,
        citationFailureCause: "no_citations",
        citationsStatus: "absent",
      });
      expect(h.app.sent).toEqual([QUESTION]);
    },
  );

  it("keeps the old rules and record for a task without one", async () => {
    const h = await syntheticHarness({
      platformCode: "deepseek",
      recording: "off",
      app: { citations: [] },
    });
    const outcome = await h.collect(undefined, leased);
    expect(outcome).toMatchObject({ status: "valid" });
    expect(outcome).not.toHaveProperty("citationCounts");
    for (const key of ["citationRule", "citationCounts", "citationsStated"])
      expect(h.records[0]).not.toHaveProperty(key);
  });

  it("waits for a counted Doubao list that populates after the normal step deadline", async () => {
    let openedAt: number | undefined;
    let now = () => 0;
    const h = await syntheticHarness({
      platformCode: "doubao",
      recording: "off",
      panelUrls: true,
      timings: { stepTimeoutMs: 10_000 },
      app: { citations: [{ title: "合成迟到条目", url: "https://example.org/late" }] },
      contract: ({ citations }) =>
        Object.assign(citations, {
          entry: { id: "com.larus.nova:id/tv_reference_title" },
          count: { from: "entry", pattern: "参考\\s*(\\d+)\\s*篇资料" },
          close: { back: true },
        }),
      screen: (screen) => {
        const title = screen.nodes.find((n) => n.id?.endsWith("/bottom_sheet_title"));
        if (!title) return screen;
        openedAt ??= now();
        return now() - openedAt >= 13_000 ? screen : { ...screen, nodes: [title] };
      },
    });
    now = () => h.clock.now().getTime();
    expect((await h.collect(undefined, { ...leased, citationRule })).status).toBe("valid");
    expect(h.logs.some((l) => l.event === "app_doubao_citation_recheck")).toBe(false);
    expect(h.app.sent).toEqual([QUESTION]);
    expect(h.records[0]?.citations[0]?.url).toBe("https://example.org/late");
  });

  it.each([true, false])(
    "reopens a counted Doubao list that showed only its header (loaded=%s)",
    async (loaded) => {
      let retried = () => false;
      const h = await syntheticHarness({
        platformCode: "doubao",
        recording: "off",
        panelUrls: true,
        app: { citations: [{ title: "合成条目", url: "https://example.org/item" }] },
        contract: ({ citations }) =>
          Object.assign(citations, {
            entry: { id: "com.larus.nova:id/tv_reference_title" },
            count: { from: "entry", pattern: "参考\\s*(\\d+)\\s*篇资料" },
            close: { back: true },
          }),
        screen: (screen) => {
          const title = screen.nodes.find((n) => n.id === "com.larus.nova:id/bottom_sheet_title");
          return !title || (loaded && retried()) ? screen : { ...screen, nodes: [title] };
        },
      });
      retried = () => h.logs.some((l) => l.event === "app_doubao_citation_recheck");
      const result = await h.collect(undefined, { ...leased, citationRule });
      expect(h.logs.filter((l) => l.event === "app_doubao_citation_recheck")).toHaveLength(1);
      expect(h.app.sent).toEqual([QUESTION]);
      expect(result.status).toBe(loaded ? "valid" : "failed");
      expect(h.records[0]?.citations).toHaveLength(loaded ? 1 : 0);
      if (!loaded) expect(h.records[0]?.citationsIssue).toBe("citation_count");
    },
  );

  it("rechecks delayed Qwen citations on the completed turn without another send", async () => {
    let retried = () => false;
    const h = await syntheticHarness({
      platformCode: "qwen",
      recording: "off",
      panelUrls: true,
      app: { citations: [{ title: "合成条目", url: "https://example.org/item" }] },
      screen: (screen) =>
        retried()
          ? screen
          : {
              ...screen,
              nodes: screen.nodes.map((n) => ({
                ...n,
                children: n.children?.filter(
                  (c) => c.id !== "com.larus.nova:id/ll_reference_title",
                ),
              })),
            },
    });
    retried = () => h.logs.some((l) => l.event === "app_qwen_citation_recheck");
    const result = await h.collect(undefined, { ...leased, citationRule });
    expect(h.logs.filter((l) => l.event === "app_qwen_citation_recheck")).toHaveLength(1);
    expect(h.app.sent).toEqual([QUESTION]);
    expect(result.status).toBe("valid");
    expect(h.records[0]?.citations.map((c) => c.url)).toEqual(["https://example.org/item"]);
  });

  it.each([
    [4, "valid"],
    [3, "failed"],
  ] as const)("judges %i rows read of 5 stated sources: %s", async (shown, status) => {
    const h = await syntheticHarness({
      platformCode: "deepseek",
      recording: "off",
      panelUrls: true,
      app: {
        citations: Array.from({ length: 5 }, (_, i) => ({
          title: `合成来源${i}`,
          url: `https://source.example/${i}`,
        })),
      },
      contract: (contract) =>
        Object.assign(contract.citations, {
          entry: { id: "com.larus.nova:id/tv_reference_title" },
          count: { from: "entry", pattern: "参考\\s*(\\d+)\\s*篇资料" },
        }),
      screen: (screen) =>
        screen.nodes.some((node) => node.id === "com.larus.nova:id/bottom_sheet_title")
          ? { ...screen, nodes: screen.nodes.slice(0, shown - 5) }
          : screen,
    });
    const outcome = await h.collect(undefined, { ...leased, citationRule });
    expect(outcome.status).toBe(status);
    const [record] = h.records;
    expect(record).toMatchObject({
      citationsStatus: "read",
      citationsPartial: true,
      citationsStated: 5,
    });
    expect(record!.citations).toHaveLength(shown);
    if (status === "valid") {
      const body = resultSubmission(record!, context);
      expect(body).toMatchObject({
        citationsDisplayed: 5,
        citationsOmitted: 0,
        citationsPartial: true,
        citationsStatus: "read",
      });
      expect(body.citations).toHaveLength(4);
    } else
      expect(outcome).toMatchObject({
        failureCause: "citation_list_partial",
        citationCounts: { displayed: 5, usable: 3 },
      });
  });

  it.each([
    [1, "valid"],
    [3, "failed"],
  ] as const)(
    "judges the one address of an entry that opens a browser by its %i stated sources",
    async (stated, status) => {
      const browser = "com.android.browser";
      const address = "https://source.example/first";
      let external = false;
      const h = await syntheticHarness({
        platformCode: "deepseek",
        recording: "off",
        app: { citations: Array.from({ length: stated }, (_, i) => ({ title: `来源${i}` })) },
        contract: ({ citations }) => {
          citations.entry = { id: "com.larus.nova:id/tv_reference_title" };
          citations.count = { from: "entry", pattern: "([0-9]+)" };
        },
        screen: (screen) => {
          if (external)
            return {
              foreground: browser,
              nodes: [{ id: browser + ":id/url", text: address, onTap: () => {} }],
            };
          const entry = (node: MockNode): MockNode =>
            node.id?.endsWith("/tv_reference_title")
              ? { ...node, onTap: () => void (external = true) }
              : { ...node, children: node.children?.map(entry) };
          return { ...screen, nodes: screen.nodes.map(entry) };
        },
      });
      const open = h.drivers.open.bind(h.drivers);
      h.drivers.open = async (target) => {
        const driver = await open(target);
        driver.beginExternalTab = async () => ({
          closeOwned: async () => true,
          dispose: async () => {},
        });
        const activate = driver.activateApp.bind(driver);
        driver.activateApp = async (pkg) => {
          external = false;
          await activate(pkg);
        };
        return driver;
      };
      const outcome = await h.collect(undefined, { ...leased, citationRule });
      expect(outcome.status).toBe(status);
      expect(h.records[0]).toMatchObject({
        citations: [{ url: address }],
        citationsStated: stated,
      });
      if (status === "failed")
        expect(outcome.citationCounts).toEqual({ displayed: stated, usable: 1 });
    },
  );
});
