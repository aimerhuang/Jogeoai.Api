import { ScreenshotOutbox } from "./screenshot-outbox.ts";
import { lockDevice } from "../device-foreground.ts";
import { primaryFirst, webOnly } from "../platform-routes.ts";
import { createHash, randomUUID } from "node:crypto";
import type {
  AppCandidateKind,
  AppDeviceDetailState,
  AppFailureDetail,
  AppPlatformCode,
  AppControlPlaneFailureCode,
  AppLeaseEmptyReason,
  AppLeasedTask,
  AppResultSubmission,
} from "@aivc/contracts";
import {
  APP_CAPABILITY,
  APP_RESULT_LIMITS,
  appCandidateKindSchema,
  appDeviceReportRejectionCodeSchema,
  appFailureDetailSchema,
  appPlatformCodeSchema,
} from "@aivc/contracts";
import type { AttemptRunner } from "./adapter.ts";
import { rejectUnrequestedDoubaoPricing } from "./answer-quality.ts";
import type { ResolvedBinding } from "./bindings.ts";
import {
  cappedCount,
  citationCountsOf,
  judgeAppCitations,
  prepareAppCitations,
  type CitationCounts,
} from "./citation-completeness.ts";
import {
  AppControlPlaneError,
  type AppControlPlane,
  type BindingReportResponse,
} from "./control-plane.ts";
import type { DeviceInspector } from "./devices.ts";
import {
  overallCitations,
  type AppRecord,
  type EvidenceStore,
  type TaskState,
} from "./evidence.ts";
import { AppChannelError, AppSetupError, type AppFailureCode } from "./failure.ts";
import type { ManualStops } from "./ldplayer.ts";
import type { Preflight } from "./preflight.ts";
import { DEFAULT_SEND_PACING, SendPacing, type SendPacingOptions } from "./send-pacing.ts";
import { realSleep, shanghaiDay, type Sleep } from "./time.ts";
import { RuntimeIntervals } from "../runtime-intervals.ts";

// Control-plane mode (`serve`, task 11-16-app-collector-control-plane design §4–§7): a resident
// node that reports its bindings, leases App-channel tasks from the Jogeoai control plane, runs
// each on its device with the reviewed-contract adapter and submits the answer. One serial loop per
// device; the devices run side by side. Tasks start verbatim; Qwen alone may continue a busy
// reply on the same lease. Login, CAPTCHA and device verification are only recognised: the binding
// then stops until an operator has dealt with it on the emulator.

type Log = (line: Record<string, unknown>) => void;
type RemoteBinding = BindingReportResponse["bindings"][number];

export interface NodeOptions {
  nodeId: string;
  // Where the terminal identity came from; only shapes the reauthorization hint after a 401.
  credentialSource?: "environment" | "activation";
  controlPlane: AppControlPlane;
  store: Pick<
    EvidenceStore,
    | "readRecord"
    | "readTaskState"
    | "writeTaskState"
    | "pendingTaskStates"
    | "readLedger"
    | "taskAttempts"
  > &
    Partial<Pick<EvidenceStore, "readLongScreenshot">>;
  uploadScreenshots?: boolean;
  // Every binding of the file; only enabled ones are reported and worked.
  bindings: readonly ResolvedBinding[];
  // LDPlayer's operator holds override both remote admission and device health.
  manualStops?: ManualStops;
  inspector: Pick<DeviceInspector, "scanDevices" | "onlineDevices">;
  // Whether the reviewed contract of the binding's platform declares `answerModes`, asked anew
  // for every binding report. Absent: no binding reports the control, as before it existed.
  answerModeControl?: (binding: ResolvedBinding) => Promise<boolean>;
  attempt: AttemptRunner;
  revision: string;
  // Stop request: no new lease; the attempt in flight finishes, or is aborted after `graceMs`.
  stop: AbortSignal;
  leaseSeconds?: number;
  pacing?: SendPacingOptions;
  // Outbox polling, and the pause after a 401 or a 429 without Retry-After. Until the control
  // plane hands out a heartbeat interval it is also the binding-report interval.
  reportIntervalMs?: number;
  // The binding-report interval, kept current from each report's `runtime`.
  runtime?: RuntimeIntervals;
  devicePollIntervalMs?: number;
  unavailableBackoffMs?: number;
  graceMs?: number;
  // Longest sleep of an idle device loop, so a binding report's changes are picked up.
  idleMaxMs?: number;
  // `wait`: take tasks through the control plane's candidate wait instead of asking every
  // binding in turn, once the first binding report offers `candidate-wait-v1` and
  // `terminal-heartbeat-v1` (task 12-12-app-idle-dispatch-collector). Default `legacy`.
  dispatchMode?: "legacy" | "wait";
  // Wait mode: the local check of a hinted binding before its lease (installed version and
  // contract). Absent: only the online check.
  preflight?: Preflight;
  // Wait mode: how long the control plane may hold one candidate wait (1–25 seconds).
  waitSeconds?: number;
  now?: () => Date;
  monotonicNow?: () => number;
  sleep?: Sleep;
  log?: Log;
  newAnswerId?: () => string;
}
export interface NodeResult {
  leases: number;
  newTasks: number;
  newBackfillTasks: number;
  retryAttempts: number;
  submitted: number;
  failuresReported: number;
}

const DEFAULTS = {
  leaseSeconds: 180,
  reportIntervalMs: 60_000,
  devicePollIntervalMs: 15_000,
  unavailableBackoffMs: 60_000,
  graceMs: 10 * 60_000,
  idleMaxMs: 60_000,
  waitSeconds: 25,
};
// Applies when a lease is refused without a retry time (403, unexpected 4xx).
const DELIVERY_BACKOFF_MS = [1_000, 2_000, 4_000, 8_000, 15_000];
const REFUSED_BACKOFF_MS = 10 * 60_000;
const CONTRACT_FAILURE_WINDOW_MS = 10 * 60_000;
const CONTRACT_FAILURE_LIMIT = 3;
const CONTRACT_PAUSE_MS = 15 * 60_000;
const KIMI_REVIEW_MS = [15, 60, 180].map((minutes) => minutes * 60_000);
const DECLINED_BACKOFF_MS = [120_000, 240_000, 480_000, 900_000];
const elapsedSeconds = (start: number, end: number, maximum: number) =>
  Math.min(maximum, Math.max(0, Math.floor((end - start) / 1000)));

// Wait mode: local pauses after a hint that could not be taken.
const PREFLIGHT_BACKOFF_MS = [60_000, 5 * 60_000, 15 * 60_000];
const OFFLINE_BACKOFF_MS = [60_000, 2 * 60_000, 5 * 60_000];
const RECHECK_PAUSE_MS = 30_000;
const LOCK_BUSY_PAUSE_MS = 10_000;
const WAIT_BACKOFF_MAX_MS = 60_000;
// A wait that came back empty at once is not repeated sooner than this.
const MIN_WAIT_CYCLE_MS = 1_000;
// A hint without its own lifetime (contract §3: the server's default is 20 seconds).
const DEFAULT_HINT_SECONDS = 20;
const backoffStep = (steps: readonly number[], failures: number) =>
  steps[Math.min(failures, steps.length) - 1]!;

// design §7. With `detail` (the control plane offered `failure-detail-v1`) the two attempt-level
// codes keep their own names; without it they are folded into `collection_timeout` as before.
export function controlPlaneFailureCode(
  code: AppFailureCode,
  options: { detail?: boolean } = {},
): AppControlPlaneFailureCode {
  switch (code) {
    case "device_offline":
    case "device_config_mismatch":
      return "device_offline";
    case "app_contract_changed":
      return "contract_changed";
    case "app_contract_unverified":
      return "contract_unverified";
    case "recording_failed":
    case "citation_incomplete":
      return options.detail ? code : "collection_timeout";
    case "collection_timeout":
      return "collection_timeout";
    case "answer_mode_unconfirmed":
    case "app_crashed":
    case "login_required":
    case "challenge_required":
    case "rate_limited":
    case "emulator_rejected":
      return code;
  }
}
// A stored control-plane code as it may be sent now: without `failure-detail-v1` the two
// attempt-level codes go out as `collection_timeout`.
const wireFailureCode = (
  code: AppControlPlaneFailureCode,
  detail: boolean,
): AppControlPlaneFailureCode =>
  !detail && (code === "citation_incomplete" || code === "recording_failed")
    ? "collection_timeout"
    : code;
// A source failure of a task whose lease named a `citationRule`.
const reportsCitationRule = (state: TaskState): boolean =>
  state.citationRule === true && state.failure?.failureCode === "citation_incomplete";
// `failure-detail-v1`: the cause word of a failure (a fixed word from the check that produced
// it) as the control plane's closed list; a word outside it is `other`, no word is no detail.
export function failureDetailFor(cause: string | null | undefined): AppFailureDetail | undefined {
  if (!cause) return undefined;
  return appFailureDetailSchema.safeParse(cause).data ?? "other";
}
// The inventory digest of a binding report, computed the same way by the control plane: the
// items sorted by (deviceId, platformCode, accountLabel, appPackage, reviewedAppVersion) in
// ordinal order, the five fields joined by U+001F and the rows by U+001E (null as empty), then the
// first 16 lowercase hex characters of the SHA-256 of the UTF-8 text.
export function inventoryRevision(
  items: readonly {
    deviceId: string;
    platformCode: string;
    accountLabel: string;
    appPackage: string;
    reviewedAppVersion: string | null;
  }[],
): string {
  const rows = items.map((item) => [
    item.deviceId,
    item.platformCode,
    item.accountLabel,
    item.appPackage,
    item.reviewedAppVersion ?? "",
  ]);
  rows.sort((a, b) => {
    for (let index = 0; index < a.length; index++)
      if (a[index] !== b[index]) return a[index]! < b[index]! ? -1 : 1;
    return 0;
  });
  return createHash("sha256")
    .update(rows.map((row) => row.join("\u001f")).join("\u001e"), "utf8")
    .digest("hex")
    .slice(0, 16);
}
// Codes after which the binding itself stops (contract.md §9.5) and so may be reported as `probe`.
const BINDING_LEVEL: readonly AppControlPlaneFailureCode[] = [
  "login_required",
  "challenge_required",
  "rate_limited",
  "emulator_rejected",
];
// Of those, the codes after which the control plane also closes the task instead of offering
// it to another device. A login that ran out stops the binding but not the task.
const TASK_CLOSING: readonly AppControlPlaneFailureCode[] = [
  "challenge_required",
  "rate_limited",
  "emulator_rejected",
];

// contract.md §9.6 from a record with an answer. Retain every cited source with a storable URL.
export function resultSubmission(
  record: AppRecord,
  context: { nodeId: string; taskId: string; leaseVersion: number; revision: string; now: Date },
): AppResultSubmission {
  if (!record.sentAt) throw new AppSetupError("evidence_corrupt");
  rejectUnrequestedDoubaoPricing(record.platformCode, record.sentText, record.answerText ?? "");
  const lists = record.citationLists ?? [];
  const citedLists = lists.filter((list) => !list.searchResultsOnly);
  const reported =
    citedLists.length !== lists.length
      ? overallCitations(citedLists)
      : { status: record.citationsStatus, issue: record.citationsIssue };
  const judged = record.citationRule && judgeAppCitations(record, record.citationRule);
  const citations = judged
    ? judged.citations
    : prepareAppCitations(
        record.citations,
        record.citationLists,
        record.citationsStatus,
        record.citationsPartial,
        record.platformCode,
      );
  // Local list counts include the rows with missing URLs. Mark only the wire subset
  // partial; the local record still describes a fully enumerated list for replay.
  const citedCount = judged
    ? judged.displayed
    : lists.length
      ? citedLists.reduce((total, list) => total + list.count, 0)
      : record.citations.length;
  // An answer that met the rule has at least one source read.
  const status = judged
    ? "read"
    : (reported.status ?? (citations.length > 0 ? "read" : "not_declared"));
  const queries = record.searchState?.searchQueries
    ?.map((query) => query.trim().slice(0, APP_RESULT_LIMITS.searchQueryChars))
    .filter((query) => query.length > 0)
    .slice(0, APP_RESULT_LIMITS.searchQueries);
  return {
    nodeId: context.nodeId,
    taskId: context.taskId,
    leaseVersion: context.leaseVersion,
    // A new lease of the same task gets a new key: the control plane checks the key before the
    // lease, so the old key would only ever return the earlier (possibly stale) outcome.
    idempotencyKey: `${record.answerId}.${context.leaseVersion}`,
    collectorBuildRevision: context.revision.slice(0, 128),
    sentAt: record.sentAt.utc,
    completedAt: record.completedAt?.utc ?? context.now.toISOString(),
    answerText: record.answerText ?? "",
    citations,
    ...(citations.length < citedCount ? { citationsPartial: true } : {}),
    ...(judged
      ? {
          citationsDisplayed: cappedCount(judged.displayed),
          citationsOmitted: cappedCount(judged.omitted),
        }
      : {}),
    citationsStatus: status,
    citationsIssue: null,
    searchState: record.searchState
      ? {
          webSearch: record.searchState.webSearch,
          deepThinking: record.searchState.deepThinking,
          searchQueries:
            queries?.length || record.searchState.queryAvailability === "empty"
              ? (queries ?? [])
              : null,
          queryAvailability: queries?.length
            ? "available"
            : (record.searchState.queryAvailability ?? "unknown"),
        }
      : null,
    device: {
      deviceId: record.deviceId,
      androidVersion: record.androidVersion,
      abi: record.abi,
    },
    app: { package: record.package, version: record.appVersion },
    // Old pending results must keep their original body for the same idempotency key.
    screenshotSha256:
      record.longScreenshot === undefined
        ? (record.screenshot?.sha256 ?? null)
        : (record.longScreenshot?.sha256 ?? null),
    // Only for a task that named an answer mode, and only the mode the attempt confirmed on
    // screen before the send. A record without it submits the body it always did.
    ...(record.answerMode?.confirmed ? { confirmedAnswerMode: record.answerMode.requested } : {}),
  };
}

// Not a type guard on purpose: a record without an answer can still be a failed record.
const hasAnswer = (record: AppRecord | undefined): boolean =>
  record !== undefined &&
  (record.status === "valid" || record.status === "evidence_incomplete") &&
  !!record.answerText;

const matchesEvidenceBinding = (record: AppRecord, binding: ResolvedBinding): boolean =>
  record.deviceId === binding.device.id &&
  record.platformCode === binding.platformCode &&
  record.accountLabel === binding.accountLabel;

interface BindingSlot {
  binding: ResolvedBinding & { platformCode: AppPlatformCode };
  remote?: RemoteBinding;
  nextLeaseAt: number;
  revision: number;
}

export async function runNode(options: NodeOptions): Promise<NodeResult> {
  const settings = { ...DEFAULTS, ...definedOnly(options) };
  const { controlPlane: cp, store, nodeId } = options;
  const now = options.now ?? (() => new Date());
  const monotonicNow = options.monotonicNow ?? (() => performance.now());
  const startedAt = monotonicNow();
  const runId = randomUUID();
  const sleep = options.sleep ?? realSleep;
  const log = options.log ?? (() => undefined);
  const newAnswerId = options.newAnswerId ?? randomUUID;
  const result: NodeResult = {
    leases: 0,
    newTasks: 0,
    newBackfillTasks: 0,
    retryAttempts: 0,
    submitted: 0,
    failuresReported: 0,
  };
  const intervals =
    options.runtime ?? new RuntimeIntervals(log, { heartbeatMs: settings.reportIntervalMs });

  // A stale/private inventory must not advertise a web-only platform as an App fallback.
  const enabled = options.bindings.filter((binding): binding is BindingSlot["binding"] => {
    if (!binding.enabled) return false;
    const platform = appPlatformCodeSchema.safeParse(binding.platformCode).data;
    if (!platform) return false;
    if (!webOnly(platform)) return true;
    log({ event: "app_binding_web_only", device: binding.device.id, platform });
    return false;
  });
  const slots = new Map<string, BindingSlot>(
    enabled.map((binding) => [binding.key, { binding, nextLeaseAt: 0, revision: 0 }]),
  );
  const deviceIds = [...new Set(enabled.map((binding) => binding.device.id))];
  // Until the server acknowledges a binding-level failure, even an "active" health report
  // cannot permit more work on that binding. Known pending holds are restored before leasing.
  const bindingHolds = new Map<string, string>(); // task ID -> binding ID
  const awaitingSent = new Map<string, string>(); // attempt -> device; durable until server receipts
  const attemptKey = (s: TaskState) => `${s.taskId.toLowerCase()}.${s.leaseVersion}`;
  const busy = new Map<string, Promise<void>>();
  const forTask = async (taskId: string, work: () => Promise<void>) => {
    const key = taskId.toLowerCase();
    const earlier = busy.get(key);
    const next = earlier ? earlier.then(work) : work();
    busy.set(key, next);
    try {
      await next;
    } finally {
      if (busy.get(key) === next) busy.delete(key);
    }
  };
  const declines = new Map<string, number>();
  const kimiMissing = new Map<string, number>();
  const contractFailures = new Map<string, number[]>();
  const deviceNextAt = new Map<string, number>();
  const platformNextAt = new Map<string, number>();
  const pacing = new SendPacing(options.pacing);
  // Reserve synchronously before asking for a lease: two hints or legacy device loops can
  // otherwise both pass the interval check before either device has confirmed its send.
  const workingPlatforms = new Set<string>();
  const deviceReadyAt = (id: string) => Math.max(deviceNextAt.get(id) ?? 0, pacing.deviceAt(id));
  const platformReadyAt = (code: string) =>
    workingPlatforms.has(code)
      ? Infinity
      : Math.max(platformNextAt.get(code) ?? 0, pacing.platformAt(code));
  // Stopped from outside, or by an unexpected error in one of the loops below.
  const failed = new AbortController();
  const stopSignal = AbortSignal.any([options.stop, failed.signal]);
  let stopping = stopSignal.aborted;
  let reported = false;
  // Failed terminal reports must not invalidate the binding snapshot needed by an
  // already leased task. Pause only admission until the terminal can be heard again.
  let terminalMisses = 0;
  const acceptingWork = () => reported && terminalMisses < 2;
  const terminalContact = (ok: boolean) => {
    if (ok && terminalMisses >= 2) log({ event: "app_admission_resumed" });
    terminalMisses = ok ? 0 : terminalMisses + 1;
    if (terminalMisses === 2)
      log({ event: "app_admission_paused", reason: "terminal_unavailable" });
  };
  let authBlocked = false;
  let nodeDisabled = false;
  let disableGeneration = 0;
  let blockedUntil = 0;
  const requestsAllowed = () => !authBlocked && monotonicNow() >= blockedUntil;
  const handleRefusal = (error: AppControlPlaneError) => {
    if (error.status === 401 && !authBlocked) {
      authBlocked = true;
      reported = false;
      log({
        event: "app_terminal_reauthorization_required",
        credentialSource: options.credentialSource,
        message:
          options.credentialSource === "environment"
            ? "The refused credential comes from APP_COLLECTOR_NODE_ID and APP_COLLECTOR_NODE_TOKEN. Ask the administrator for a new activation code, activate this terminal, remove both variables from the environment serve starts in, and restart serve."
            : "Ask the administrator for a new activation code, activate this terminal and restart serve.",
      });
      wake();
    } else if (error.status === 403 && error.code === "APP_NODE_DISABLED") {
      nodeDisabled = true;
      disableGeneration++;
      reported = false;
    } else if (error.status === 429) {
      blockedUntil = Math.max(
        blockedUntil,
        monotonicNow() + (error.retryAfterMs ?? settings.reportIntervalMs),
      );
    }
  };

  // Wakes idle loops: a stop request or a binding report.
  const waiters = new Set<() => void>();
  const wake = () => {
    for (const waiter of waiters) waiter();
    waiters.clear();
  };
  const nap = async (ms: number) => {
    const timer = new AbortController();
    const interrupt = () => timer.abort();
    waiters.add(interrupt);
    try {
      await sleep(Math.max(0, ms), timer.signal);
    } finally {
      waiters.delete(interrupt);
    }
  };

  // ---- wait mode (task 12-12-app-idle-dispatch-collector, contract §1)
  // The capabilities of the last successful binding report; the mode is chosen with the first
  // one and never changes in this process. A server that stops offering wait mode afterwards
  // ends new work until a restart (`capabilityLost`); deliveries go on.
  let capabilities = new Set<string>();
  let mode: "legacy" | "wait" | undefined = options.dispatchMode === "wait" ? undefined : "legacy";
  let capabilityLost = false;
  const modeDecided = Promise.withResolvers<"legacy" | "wait" | undefined>();
  // Ends the candidate wait in flight: stop request, lost capability or a fatal error.
  const waitEnd = new AbortController();
  const detailNegotiated = () => capabilities.has(APP_CAPABILITY.failureDetail);
  const localFailure = (code: AppFailureCode, state: Pick<TaskState, "citationRule">) =>
    controlPlaneFailureCode(code, {
      detail: detailNegotiated() || (state.citationRule === true && code === "citation_incomplete"),
    });
  const waitOffered = () =>
    capabilities.has(APP_CAPABILITY.candidateWait) &&
    capabilities.has(APP_CAPABILITY.terminalHeartbeat) &&
    typeof cp.waitForCandidates === "function" &&
    typeof cp.terminalHeartbeat === "function";
  const loseCapability = (reason: string) => {
    if (capabilityLost || mode !== "wait") return;
    capabilityLost = true;
    waitEnd.abort();
    log({
      event: "app_dispatch_mode_downgrade_required",
      reason,
      message:
        "The control plane no longer offers wait mode. This terminal takes no new task and only delivers what is pending. Restart serve to continue (it then chooses the mode again).",
    });
    wake();
  };
  const decideMode = () => {
    if (options.dispatchMode !== "wait") return;
    const offered = waitOffered();
    if (mode === undefined) {
      mode = offered ? "wait" : "legacy";
      log({
        event: "app_dispatch_mode",
        mode,
        reason: offered
          ? "negotiated"
          : cp.waitForCandidates && cp.terminalHeartbeat
            ? "capability_missing"
            : "client_unsupported",
      });
      modeDecided.resolve(mode);
      wake();
    } else if (mode === "wait" && !offered) loseCapability("capability_withdrawn");
  };

  // Attempts in flight are aborted only after the grace period that follows a stop request.
  const graceOver = new AbortController();
  const graceTimer = new AbortController();
  const onStop = () => {
    if (stopping) return;
    stopping = true;
    log({ event: "app_node_stopping" });
    modeDecided.resolve(undefined);
    waitEnd.abort();
    wake();
    void sleep(settings.graceMs, graceTimer.signal).then(() => graceOver.abort());
  };
  if (stopping) modeDecided.resolve(undefined);
  else stopSignal.addEventListener("abort", onStop, { once: true });
  // An unexpected error in one loop stops the others like a stop request, and is thrown once they have all ended: a node
  // that was given up must not go on reporting and asking for tasks while its caller releases the evidence store.
  const runAll = async (loops: Promise<void>[]) => {
    let first: { error: unknown } | undefined;
    await Promise.all(
      loops.map((loop) =>
        loop.catch((error: unknown) => {
          first ??= { error };
          failed.abort();
        }),
      ),
    );
    if (first) throw first.error;
  };
  // Requests are not cut short by a stop request: the answer in flight still gets submitted.
  const requestSignal = graceOver.signal;

  const applyRemote = (
    remote: {
      status: "active" | "stopped";
      stopReason: RemoteBinding["stopReason"];
      cooldownUntil: string | null;
    },
    slot: BindingSlot,
  ) => {
    if (!slot.remote) return;
    slot.revision++;
    slot.remote = {
      ...slot.remote,
      status: remote.status,
      stopReason: remote.stopReason,
      cooldownUntil: remote.cooldownUntil,
    };
  };

  // ---- binding report (design §4)
  const samples = new Map<string, { state: AppDeviceDetailState; observedAt: number }>();
  const pendingChange = new Set<string>();
  const admissionBlocked = new Set<string>();
  let ignoredLastReport = new Set<string>();
  let healthRevision = 0;
  let initialized = false;
  let checkFailing = false;
  const monitorDevices = async () => {
    // Wait mode: the startup scan only. Later samples come from the online check of a hint.
    while (!stopping && mode !== "wait") {
      const start = monotonicNow();
      const blockedAtStart = [...admissionBlocked];
      const devices = await options.inspector.scanDevices();
      const observedAt = monotonicNow();
      const failed = [...devices.values()].includes("adb_unavailable");
      if (failed && !checkFailing)
        log({ event: "app_online_check_failed", code: "adb_unavailable" });
      checkFailing = failed;
      let changed = false;
      for (const [id, state] of devices) {
        const previous = samples.get(id);
        if (previous && previous.state !== state && state !== "ready" && !pendingChange.has(id)) {
          pendingChange.add(id);
          continue;
        }
        pendingChange.delete(id);
        samples.set(id, { state, observedAt });
        if (previous?.state === state) continue;
        changed = true;
        if (previous) {
          log({ event: "app_device_state_changed", device: id, state });
          const online = state === "ready";
          if ((previous.state === "ready") !== online)
            log({ event: "app_device_online_changed", device: id, online });
        }
      }
      for (const id of blockedAtStart) admissionBlocked.delete(id);
      if (!initialized || changed) {
        initialized = true;
        healthRevision++;
        wake();
      } else if (blockedAtStart.length) wake();
      // A slow/unavailable first report is not permission to resume legacy polling.
      if (mode === undefined && (await modeDecided.promise) !== "legacy") return;
      await sleep(Math.max(0, start + settings.devicePollIntervalMs - monotonicNow()), stopSignal);
    }
  };
  const reportBindings = async () => {
    // The field is sent only where it is true, so a node whose contracts declare no answer
    // modes reports the body it always did.
    const declares = options.answerModeControl;
    const modeControl = declares
      ? await Promise.all(enabled.map((binding) => declares(binding)))
      : [];
    const items = enabled.map((binding, index) => ({
      deviceId: binding.device.id,
      platformCode: binding.platformCode,
      accountLabel: binding.accountLabel,
      appPackage: binding.package,
      reviewedAppVersion: binding.reviewedAppVersion,
      installedAppVersion: null,
      androidVersion: binding.device.androidVersion,
      health:
        options.manualStops?.get(binding.key) ??
        (samples.get(binding.device.id)?.state === "ready"
          ? ("ok" as const)
          : ("device_offline" as const)),
      ...(modeControl[index] ? { answerModeControl: true } : {}),
    }));
    try {
      const generation = disableGeneration;
      const before = new Map([...slots.values()].map((slot) => [slot, slot.revision]));
      const sentAt = monotonicNow();
      const response = await cp.reportBindings(
        {
          nodeId,
          collectorBuildRevision: options.revision,
          bindings: items,
          terminal: {
            runId,
            uptimeSeconds: elapsedSeconds(startedAt, sentAt, 31_536_000),
            heartbeatIntervalSeconds: intervals.heartbeatSeconds,
          },
          devices: [...samples].map(([deviceId, { state, observedAt }]) => ({
            deviceId,
            state,
            observedAgeSeconds: elapsedSeconds(observedAt, sentAt, 86_400),
          })),
        },
        requestSignal,
      );
      if (authBlocked || generation !== disableGeneration) return;
      intervals.update(response.runtime, "bindings_report");
      if (response.dispatchProtocol !== "device-v1") {
        reported = false;
        log({ event: "app_dispatch_protocol_mismatch" });
        return;
      }
      for (const slot of slots.values())
        if (slot.revision === before.get(slot)) slot.remote = undefined;
      for (const remote of response.bindings) {
        const slot = slots.get(`${remote.deviceId}/${remote.platformCode}`);
        if (slot && slot.revision === before.get(slot)) slot.remote = remote;
      }
      for (const rejection of response.rejected)
        log({
          event: "app_binding_rejected",
          device: rejection.deviceId,
          platform: rejection.platformCode,
          code: rejection.code,
        });
      const ignored = new Set<string>();
      for (const item of response.ignoredDevices ?? []) {
        const code = appDeviceReportRejectionCodeSchema.safeParse(item.code).data ?? "OTHER";
        const device = item.deviceId !== null && samples.has(item.deviceId) ? item.deviceId : null;
        const key = JSON.stringify([device, code]);
        if (!ignored.has(key) && !ignoredLastReport.has(key))
          log({ event: "app_device_report_ignored", device, code });
        ignored.add(key);
      }
      ignoredLastReport = ignored;
      nodeDisabled = false;
      reported = true;
      terminalContact(true);
      capabilities = new Set(response.capabilities ?? []);
      log({
        event: "app_bindings_reported",
        bindings: items.length,
        active: response.bindings.filter((binding) => binding.status === "active").length,
        stopped: response.bindings
          .filter((binding) => binding.status === "stopped")
          .map((binding) => ({
            device: binding.deviceId,
            platform: binding.platformCode,
            reason: binding.stopReason,
          })),
        rejected: response.rejected.length,
        unhealthy: items
          .filter((item) => item.health !== "ok")
          .map((item) => ({
            device: item.deviceId,
            platform: item.platformCode,
            health: item.health,
          })),
      });
      decideMode();
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      handleRefusal(error);
      if (error.kind === "unavailable") terminalContact(false);
      if (error.kind !== "unavailable" || error.status === 200) reported = false;
      log({ event: "app_bindings_report_failed", kind: error.kind, code: error.code });
    }
    wake();
  };

  const conflict = (
    state: TaskState,
    route: "sent" | "result" | "failure",
    code: string | null,
    fallback = "HTTP_409",
  ) => ({
    ...state.deliveryConflicts,
    [route]: code && /^[A-Z_0-9]{1,64}$/u.test(code) ? code : fallback,
  });

  const screenshots = options.uploadScreenshots
    ? new ScreenshotOutbox({
        nodeId,
        client: cp,
        store,
        allowed: () => reported && requestsAllowed() && !stopping,
        signal: AbortSignal.any([stopSignal, requestSignal]),
        now,
        log,
        forTask,
        refused: handleRefusal,
      })
    : undefined;

  // ---- submissions (design §5, §6)
  // Only the owner of an active lease waits here. Startup/outbox replay stays single-shot
  // so an unreachable API cannot strand all of the other devices behind one old answer.
  type DeliveryWindow = { until: () => number; signal: AbortSignal };
  const submit = async (state: TaskState, active?: DeliveryWindow): Promise<void> => {
    if (active && reported && !requestsAllowed() && blockedUntil < active.until())
      await sleep(blockedUntil - monotonicNow(), active.signal);
    if (!reported || !requestsAllowed()) return;
    const record = await store.readRecord(state.batchId, state.answerId);
    const identity = {
      task: state.taskId,
      leaseVersion: state.leaseVersion,
      answerId: state.answerId,
    };
    if (!record || !hasAnswer(record)) {
      log({ event: "app_result_missing_record", ...identity });
      await store.writeTaskState({
        ...state,
        pendingSubmit: false,
        updatedAt: now().toISOString(),
      });
      return;
    }
    const slot = slots.get(state.bindingKey);
    // Reporting can relabel the same remote binding. Only submit once this run has
    // confirmed the local device/platform/account with the control plane.
    if (
      !slot?.remote ||
      (state.nodeId && state.nodeId !== nodeId) ||
      (state.bindingId && slot.remote.bindingId.toLowerCase() !== state.bindingId.toLowerCase()) ||
      record.task?.taskId.toLowerCase() !== state.taskId.toLowerCase() ||
      record.task.leaseVersion !== state.leaseVersion ||
      !matchesEvidenceBinding(record, slot.binding)
    ) {
      log({ event: "app_result_waiting_for_binding", ...identity });
      return;
    }
    let body: AppResultSubmission;
    try {
      body = resultSubmission(record, {
        nodeId,
        taskId: state.taskId,
        leaseVersion: state.leaseVersion,
        revision: record.scriptRevision,
        now: new Date(record.startedAt.utc),
      });
    } catch (error) {
      if (!(error instanceof AppChannelError)) throw error;
      if (error.code !== "citation_incomplete" && error.cause !== "doubao_unrequested_pricing")
        throw error;
      // Older outboxes may contain a rejected answer, and may predate sendState. Preserve the
      // confirmed send in its record and deliver a failure under the original lease.
      log({
        event:
          error.code === "citation_incomplete" ? "app_citation_incomplete" : "app_answer_rejected",
        ...identity,
        cause: error.cause,
      });
      await reportFailure(
        {
          ...state,
          sendState: "sent",
          sentAt: record.sentAt!.utc,
          finishedAt: record.finishedAt?.utc ?? state.finishedAt,
        },
        slot.remote.bindingId,
        localFailure(error.code, state),
        error.cause,
        citationCountsOf(error),
      );
      return;
    }
    if (!reported || !requestsAllowed()) return;
    const deliver = async () => {
      const retryUntil = monotonicNow() + 600_000;
      for (let failures = 1; ; failures++) {
        try {
          return await cp.submitResult(body, requestSignal);
        } catch (error) {
          if (
            !active ||
            !(error instanceof AppControlPlaneError) ||
            (error.kind !== "unavailable" && error.status !== 408 && error.status !== 429)
          )
            throw error;
          handleRefusal(error);
          const tick = monotonicNow();
          const delay = Math.max(backoffStep(DELIVERY_BACKOFF_MS, failures), blockedUntil - tick);
          const end = () => Math.min(active.until(), retryUntil);
          if (active.signal.aborted || !reported || tick + delay >= end()) throw error;
          log({
            event: "app_result_retry",
            ...identity,
            status: error.status,
            code: error.code,
            retryInSeconds: Math.ceil(delay / 1_000),
          });
          await sleep(delay, active.signal);
          if (
            active.signal.aborted ||
            !reported ||
            !requestsAllowed() ||
            monotonicNow() >= end() ||
            slot.remote?.bindingId.toLowerCase() !== state.bindingId?.toLowerCase()
          )
            throw error;
        }
      }
    };
    let final: Partial<TaskState>;
    try {
      const response = await deliver();
      log({
        event: "app_result_submitted",
        ...identity,
        disposition: response.disposition,
        sampleId: response.sampleId,
        ...(response.reason ? { reason: response.reason } : {}),
      });
      // A replay of a stale submission also returns duplicate, but without a sample ID.
      const accepted =
        response.disposition === "accepted" ||
        (response.disposition === "duplicate" && response.sampleId !== null);
      final = accepted ? { state: "submitted", pendingSubmit: false } : { pendingSubmit: false };
      if (accepted) {
        result.submitted += 1;
        if (record.longScreenshot) {
          final.nodeId = nodeId;
          final.screenshotUpload = {
            status: "pending",
            sha256: record.longScreenshot.sha256,
            attempts: 0,
            nextAt: now().toISOString(),
          };
        }
      }
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      if (!active || error.status !== 429) handleRefusal(error);
      log({
        event: "app_result_submit_failed",
        ...identity,
        kind: error.kind,
        status: error.status,
        code: error.code,
      });
      // Kept for the next cycle: no answer from the control plane, and refusals that an operator
      // can lift without changing the body (401 reauthorization, 403 disabled node, 429). Stopped:
      // a refusal of this body itself, which every retry would only repeat. The record stays on
      // disk either way.
      const bodyRefused =
        error.kind === "invalid_request" || [400, 404, 413, 422].includes(error.status ?? 0);
      if (error.status !== 409 && !bodyRefused) return;
      const deliveryConflicts = conflict(
        state,
        "result",
        error.code,
        error.status ? `HTTP_${error.status}` : "INVALID_REQUEST",
      );
      final = { pendingSubmit: false, deliveryConflicts };
      if (bodyRefused)
        log({
          event: "app_result_submit_abandoned",
          ...identity,
          reason: deliveryConflicts.result,
        });
    }
    const delivered = { ...state, ...final, updatedAt: now().toISOString() };
    await store.writeTaskState(delivered);
    screenshots?.add(delivered);
    screenshots?.kick();
  };
  // ---- failure reports (design §7)
  const holdPending = (state: TaskState) => {
    if (state.nodeId && state.nodeId !== nodeId) return;
    if (state.pendingSent) {
      const device = state.deviceId ?? slots.get(state.bindingKey)?.binding.device.id;
      if (device) awaitingSent.set(attemptKey(state), device);
    }
    if (!state.failure?.pending || !BINDING_LEVEL.includes(state.failure.failureCode)) return;
    bindingHolds.set(attemptKey(state), state.failure.bindingId.toLowerCase());
  };
  const deliverSent = async (state: TaskState, onStale?: () => void): Promise<TaskState> => {
    if (!state.pendingSent || !state.sentAt || !state.bindingId || state.nodeId !== nodeId)
      return state;
    holdPending(state);
    if (!reported || !requestsAllowed()) return state;
    let response;
    try {
      response = await cp.reportSent(
        {
          nodeId,
          bindingId: state.bindingId,
          taskId: state.taskId,
          leaseVersion: state.leaseVersion,
          sentAt: state.sentAt,
        },
        requestSignal,
      );
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      handleRefusal(error);
      // A 409 acknowledges a definitive conflict. Preserve the original physical send locally.
      log({
        event: "app_sent_report_failed",
        task: state.taskId,
        leaseVersion: state.leaseVersion,
        kind: error.kind,
        code: error.code,
      });
      if (error.status !== 409) return state;
      const next = {
        ...state,
        pendingSent: false,
        deliveryConflicts: conflict(state, "sent", error.code),
        updatedAt: now().toISOString(),
      };
      await store.writeTaskState(next);
      awaitingSent.delete(attemptKey(state));
      return next;
    }
    // `stale` here means the lease had already run out: the send is on record locally only.
    log({
      event: "app_sent_reported",
      task: state.taskId,
      leaseVersion: state.leaseVersion,
      disposition: response.disposition,
    });
    if (response.disposition === "stale") onStale?.();
    const next = { ...state, pendingSent: false, updatedAt: now().toISOString() };
    await store.writeTaskState(next);
    awaitingSent.delete(attemptKey(state));
    return next;
  };
  const deliverFailure = async (state: TaskState): Promise<boolean> => {
    if (!reported || !requestsAllowed()) return false;
    const { bindingId, phase, detail, citations } = state.failure!;
    // As negotiated now: a failure kept from before a server lost `failure-detail-v1` goes out
    // the old way. A server that names a `citationRule` tells a source failure from a timeout
    // whatever its last report offered; folded, the question would be asked again.
    const withDetail = detailNegotiated() || reportsCitationRule(state);
    const failureCode = wireFailureCode(state.failure!.failureCode, withDetail);
    const identity = {
      task: state.taskId,
      leaseVersion: state.leaseVersion,
      binding: bindingId,
    };
    try {
      const response = await cp.reportFailure(
        {
          nodeId,
          bindingId,
          failureCode,
          phase,
          sendState: state.sendState ?? (phase === "pre_send" ? "not_sent" : "unknown"),
          ...(state.sentAt && state.sendState === "sent" ? { sentAt: state.sentAt } : {}),
          task: { taskId: state.taskId, leaseVersion: state.leaseVersion },
          ...(withDetail && detail ? { failureDetail: detail } : {}),
          ...(reportsCitationRule(state) && citations
            ? {
                citationsDisplayed: cappedCount(citations.displayed),
                citationsUsable: cappedCount(citations.usable),
              }
            : {}),
        },
        requestSignal,
      );
      result.failuresReported += 1;
      const slot = [...slots.values()].find(
        (candidate) => candidate.remote?.bindingId.toLowerCase() === bindingId.toLowerCase(),
      );
      if (slot && (response.taskDisposition !== "stale" || response.bindingStatus === "stopped"))
        applyRemote(
          {
            status: response.bindingStatus,
            stopReason: response.stopReason,
            cooldownUntil: response.cooldownUntil,
          },
          slot,
        );
      log({
        event: "app_failure_reported",
        ...identity,
        failureCode,
        phase,
        bindingStatus: response.bindingStatus,
        stopReason: response.stopReason,
        taskDisposition: response.taskDisposition,
        platformPaused: response.platformPaused,
        platformUnavailable: response.platformUnavailable,
      });
      await store.writeTaskState({
        ...state,
        state: "reported",
        failure: { ...state.failure!, pending: false },
        updatedAt: now().toISOString(),
      });
      bindingHolds.delete(attemptKey(state));
      return true;
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      handleRefusal(error);
      log({
        event: "app_failure_report_failed",
        ...identity,
        failureCode,
        kind: error.kind,
        code: error.code,
      });
      if (error.status === 409) {
        await store.writeTaskState({
          ...state,
          state: "reported",
          deliveryConflicts: conflict(state, "failure", error.code),
          failure: { ...state.failure!, pending: false },
          updatedAt: now().toISOString(),
        });
        bindingHolds.delete(attemptKey(state));
        return true;
      }
      return false;
    }
  };

  const reportFailure = async (
    state: TaskState,
    bindingId: string,
    failureCode: AppControlPlaneFailureCode,
    // The cause word of the failure, kept as `failure-detail-v1` detail while negotiated.
    cause?: string | null,
    counts?: CitationCounts,
  ) => {
    const ruled = state.citationRule === true && failureCode === "citation_incomplete";
    const detail = detailNegotiated() || ruled ? failureDetailFor(cause) : undefined;
    const queued: TaskState = {
      ...state,
      state: "started",
      pendingSubmit: false,
      failure: {
        bindingId,
        failureCode,
        phase: state.sendState === "not_sent" ? "pre_send" : "post_send",
        pending: true,
        ...(detail ? { detail } : {}),
        ...(ruled && counts ? { citations: counts } : {}),
      },
      updatedAt: now().toISOString(),
    };
    holdPending(queued);
    await store.writeTaskState(queued);
    await deliverFailure(queued);
  };

  const recover = async (initial: TaskState) => {
    if (initial.nodeId && initial.nodeId !== nodeId) return;
    const state = await deliverSent(initial);
    if (state.failure?.pending) {
      await deliverFailure(state);
      return;
    }
    if (state.pendingSubmit) {
      await submit(state);
      return;
    }
    if (state.state !== "started" || state.failure) return;
    const record = await store.readRecord(state.batchId, state.answerId);
    if (hasAnswer(record)) {
      const collected = {
        ...state,
        // A restart observes delivery, not the original finish. Legacy records may lack it.
        finishedAt: record?.finishedAt?.utc ?? state.finishedAt,
        state: "collected" as const,
        pendingSubmit: true,
      };
      await store.writeTaskState(collected);
      await submit(collected);
      return;
    }
    const originalId = state.bindingId ?? slots.get(state.bindingKey)?.remote?.bindingId;
    if (!originalId) return;
    const hasLegacyIntent =
      !state.sendState &&
      (await store.readLedger()).some((entry) => entry.answerId === state.answerId);
    const sendState =
      state.sendState ??
      (!hasLegacyIntent && record?.phase === "pre_send" ? "not_sent" : "unknown");
    await reportFailure(
      { ...state, sendState, finishedAt: record?.finishedAt?.utc ?? state.finishedAt },
      originalId,
      record?.failureCode ? localFailure(record.failureCode, state) : "app_crashed",
      record?.citationFailureCause,
      record?.citationCounts,
    );
  };
  // The evidence store has one writer. Once drained, no idle heartbeat needs to
  // enumerate the task history again until another attempt has run.
  let outboxDue = Infinity;
  const scheduleOutbox = () => {
    outboxDue = Math.min(outboxDue, monotonicNow() + settings.reportIntervalMs);
  };
  const flushPending = async () => {
    outboxDue = Infinity;
    const pending = await store.pendingTaskStates();
    if (pending.length) scheduleOutbox();
    for (const snapshot of pending) {
      if (requestSignal.aborted) return;
      // An active attempt owns its own delivery. Never send or write back an old snapshot.
      if (busy.has(snapshot.taskId.toLowerCase())) continue;
      await forTask(snapshot.taskId, async () => {
        const state = await store.readTaskState(snapshot.taskId, snapshot.leaseVersion);
        if (state) await recover(state);
      });
    }
  };

  // ---- one leased task (design §5, §6)
  const execute = async (
    slot: BindingSlot,
    task: AppLeasedTask,
    initialDeadline: number,
    leasedAt: Date,
    lockedSerial: string,
  ) => {
    const { binding } = slot;
    const answerId = newAnswerId();
    const batchId = `node-${shanghaiDay(now())}`;
    const base = {
      nodeId,
      taskId: task.id,
      leaseVersion: task.leaseVersion,
      bindingId: task.bindingId,
      bindingKey: binding.key,
      deviceId: binding.device.id,
      batchId,
      answerId,
    };
    let current: TaskState = {
      version: 1,
      ...base,
      leasedAt: leasedAt.toISOString(),
      state: "started",
      pendingSubmit: false,
      sendState: "not_sent",
      ...(task.citationRule ? { citationRule: true } : {}),
      updatedAt: now().toISOString(),
    };
    const existing = await store.readTaskState(task.id, task.leaseVersion);
    if (existing) {
      await recover(existing);
      return; // A lease identifies one physical attempt even if the previous one did not send.
    }
    const history = await store.taskAttempts(task.id);
    if (history.some((s) => s.leaseVersion > task.leaseVersion)) return;
    for (const previous of history) {
      if (previous.state === "started" || previous.pendingSubmit || previous.pendingSent)
        await recover(previous);
      const saved = (await store.readTaskState(task.id, previous.leaseVersion))!;
      const sameDevice =
        (saved.deviceId ?? saved.bindingKey.split("/")[0]) === binding.device.id &&
        (!saved.nodeId || saved.nodeId === nodeId);
      const closing =
        saved.failure && TASK_CLOSING.includes(saved.failure.failureCode)
          ? saved.failure
          : undefined;
      // The control plane decides whether a task is asked again: a newer lease supersedes the
      // earlier attempt whatever its send state was, and an earlier answer that was not
      // accepted stays with its own lease as stale. Since Jogeoai.Api 2026-12-15 the control
      // plane also grants the same device a task again five minutes after its last attempt
      // could have sent the question (sent, may have sent, not sent, or never reported), so
      // the node asks it again instead of refusing it as app_crashed; otherwise a task that
      // every usable device had tried stayed queued with nobody able to take it. Still
      // refused: a task whose answer was accepted.
      // A task that a verification or rate-limit stop closed is never moved to another
      // device; only the stopped binding itself may take it up again, once its report was
      // delivered and nothing can have been sent.
      const refused = closing
        ? saved.state !== "reported" ||
          closing.pending ||
          (saved.sendState ?? (closing.phase === "pre_send" ? "not_sent" : "unknown")) ===
            "unknown" ||
          !sameDevice ||
          saved.bindingKey !== binding.key ||
          closing.bindingId.toLowerCase() !== task.bindingId.toLowerCase()
        : saved.state === "submitted";
      if (refused) {
        // A refused new lease has its own accurately not-sent attempt; it cannot modify the
        // earlier send fact.
        await reportFailure(
          { ...current, finishedAt: now().toISOString() },
          task.bindingId,
          "app_crashed",
        );
        return;
      }
    }
    await store.writeTaskState(current);
    // Count only an admitted attempt, never a repeated lease or an outbox replay. The
    // server versions leases across devices, independently for each new task ID.
    const firstLease = task.leaseVersion === 1;
    if (firstLease) {
      result.newTasks += 1;
      if (task.backfill) result.newBackfillTasks += 1;
    } else result.retryAttempts += 1;
    log({
      event: "app_task_admitted",
      task: task.id,
      runId: task.runId,
      leaseVersion: task.leaseVersion,
      kind: firstLease ? "new" : "retry",
      backfill: task.backfill ?? null,
      device: binding.device.id,
      platform: binding.platformCode,
    });

    // Heartbeats: renew well before expiry; a stale lease aborts the attempt.
    const attemptAbort = new AbortController();
    let leaseUntil = initialDeadline;
    const assertCanSend = () => {
      if (
        stopping ||
        attemptAbort.signal.aborted ||
        graceOver.signal.aborted ||
        authBlocked ||
        nodeDisabled ||
        !(monotonicNow() < leaseUntil)
      )
        throw new AppChannelError("collection_timeout", "pre_send");
    };
    const heartbeatStop = new AbortController();
    const heartbeats = (async () => {
      const signal = AbortSignal.any([heartbeatStop.signal, requestSignal]);
      const every = Math.min(60, Math.max(5, Math.floor(settings.leaseSeconds / 3))) * 1_000;
      let failures = 0;
      for (;;) {
        // A slow lease response or server-side cap can leave less than the requested TTL.
        // A failed renewal must not spend another full period waiting for the next try.
        const tick = monotonicNow();
        const delay = failures ? backoffStep(DELIVERY_BACKOFF_MS, failures) : every;
        const remaining = leaseUntil - tick;
        const due = remaining > 0 ? Math.min(delay, Math.max(1_000, remaining / 2)) : delay;
        await sleep(Math.max(due, blockedUntil - tick), signal);
        if (signal.aborted || authBlocked) return;
        // Another loop (the binding report) learned first that the node is disabled: end the
        // attempt as a refused heartbeat below does, instead of letting its lease run out.
        if (nodeDisabled) {
          attemptAbort.abort();
          return;
        }
        if (!requestsAllowed()) continue;
        try {
          const renewed = await cp.heartbeat(
            {
              nodeId,
              taskId: task.id,
              leaseVersion: task.leaseVersion,
              extendSeconds: settings.leaseSeconds,
            },
            signal,
          );
          leaseUntil = renewed.deadlineMs ?? -Infinity;
          if (failures) log({ event: "app_heartbeat_recovered", task: task.id, failures });
          failures = 0;
        } catch (error) {
          if (signal.aborted || !(error instanceof AppControlPlaneError)) return;
          handleRefusal(error);
          if (error.kind === "unavailable" || error.status === 408 || error.status === 429)
            failures++;
          else failures = 0;
          log({
            event: "app_heartbeat_failed",
            task: task.id,
            kind: error.kind,
            status: error.status,
            code: error.code,
          });
          if (error.kind === "stale" || authBlocked || nodeDisabled) {
            attemptAbort.abort();
            return;
          }
        }
      }
    })();

    const noteSent = (sentAt: string) =>
      pacing.noteSent({
        answerId,
        deviceId: binding.device.id,
        platformCode: binding.platformCode,
        sentAt,
      });
    // The running attempt already holds this platform. Its own reservation is not a
    // cooldown. The ordinary physical send clocks (including jitter) still apply.
    const followUpAt = () =>
      Math.max(
        deviceReadyAt(binding.device.id),
        pacing.platformAt(binding.platformCode),
        platformNextAt.get(binding.platformCode) ?? 0,
        bindingNextAt.get(binding.key) ?? 0,
      );
    let followUpSends = 0;
    let staleSend = false;
    const markStale = () => {
      staleSend = true;
    };
    const guardFollowUp = () => {
      assertCanSend();
      if (
        staleSend ||
        current.sendState !== "sent" ||
        current.pendingSent ||
        current.deliveryConflicts ||
        stopSignal.aborted ||
        !reported ||
        !requestsAllowed() ||
        capabilityLost ||
        options.manualStops?.has(binding.key) ||
        slot.remote?.bindingId !== task.bindingId ||
        slot.remote.status !== "active" ||
        now().getTime() < followUpAt() ||
        now().getTime() >= Date.parse(task.deadlineAt)
      )
        throw new AppChannelError("collection_timeout", "post_send", "qwen_follow_up_unavailable");
    };
    try {
      const outcome = await options.attempt({
        batchId,
        assignedAt: leasedAt,
        lockedSerial,
        binding,
        questionText: task.questionText,
        signal: AbortSignal.any([attemptAbort.signal, graceOver.signal]),
        // Block new sends immediately, but allow required source reads to drain.
        stopping: stopSignal,
        onSendIntent: async () => {
          assertCanSend();
          current = { ...current, sendState: "unknown", updatedAt: now().toISOString() };
          await store.writeTaskState(current);
          // No tap is allowed after a slow disk write consumed the remaining lease.
          try {
            assertCanSend();
          } catch (error) {
            current = { ...current, sendState: "not_sent", updatedAt: now().toISOString() };
            await store.writeTaskState(current);
            throw error;
          }
        },
        onConfirmedSend: async (sentAt) => {
          noteSent(sentAt);
          current = {
            ...current,
            sendState: "sent",
            sentAt,
            pendingSent: true,
            updatedAt: now().toISOString(),
          };
          await store.writeTaskState(current);
          current = await deliverSent(current, markStale);
        },
        qwenFollowUp:
          binding.platformCode === "qwen"
            ? {
                wait: async () => {
                  assertCanSend();
                  const ready = followUpAt();
                  if (
                    staleSend ||
                    current.deliveryConflicts ||
                    ready >= Date.parse(task.deadlineAt)
                  )
                    throw new AppChannelError(
                      "collection_timeout",
                      "post_send",
                      "qwen_follow_up_unavailable",
                    );
                  const delay = ready - now().getTime();
                  if (delay > 0) {
                    log({
                      event: "app_qwen_follow_up_wait",
                      task: task.id,
                      retryInSeconds: Math.ceil(delay / 1000),
                    });
                    await sleep(
                      delay,
                      AbortSignal.any([stopSignal, attemptAbort.signal, graceOver.signal]),
                    );
                  }
                  assertCanSend();
                  if (current.pendingSent) current = await deliverSent(current, markStale);
                  guardFollowUp();
                },
                guard: guardFollowUp,
                noteSent: (sentAt) => {
                  noteSent(sentAt);
                  followUpSends++;
                },
              }
            : undefined,
        onSent: () => undefined,
        answerId,
        task: { taskId: task.id, leaseVersion: task.leaseVersion },
        // Null or absent: the control plane does not ask for a mode.
        ...(task.answerMode ? { answerMode: task.answerMode } : {}),
        ...(task.citationRule ? { citationRule: task.citationRule } : {}),
      });
      // A temporary queue notice is not a daily quota. Slow down this platform on this
      // terminal before reporting the failure, so another device cannot immediately re-ask.
      if (
        outcome.failureCode === "collection_timeout" &&
        outcome.failureCause === "platform_declined"
      ) {
        // Each Qwen continuation required a confirmed busy reply to the preceding
        // send. Count those replies plus the final refusal, not just the single lease.
        const streak = (declines.get(binding.platformCode) ?? 0) + followUpSends + 1;
        declines.set(binding.platformCode, streak);
        const pause = backoffStep(DECLINED_BACKOFF_MS, streak);
        platformNextAt.set(
          binding.platformCode,
          Math.max(platformNextAt.get(binding.platformCode) ?? 0, now().getTime() + pause),
        );
        log({
          event: "app_platform_backoff",
          platform: binding.platformCode,
          streak,
          retryInSeconds: pause / 1000,
        });
      } else if (outcome.status === "valid") declines.delete(binding.platformCode);
      // Local brake on a broken UI, never a replacement for server-side task budgets.
      // Count actual attempts only, not outbox replays. A healthy binding on this VM is unaffected.
      if (outcome.phase === "pre_send") options.preflight?.forget?.(binding.device.id);
      if (outcome.failureCode === "app_contract_changed" && outcome.phase === "pre_send") {
        const tick = monotonicNow();
        const recent = (contractFailures.get(binding.key) ?? []).filter(
          (t) => tick - t < CONTRACT_FAILURE_WINDOW_MS,
        );
        recent.push(tick);
        const missing =
          binding.platformCode === "kimi" && outcome.failureCause === "required_view_missing";
        if (missing) kimiMissing.set(binding.key, (kimiMissing.get(binding.key) ?? 0) + 1);
        if (missing || recent.length >= CONTRACT_FAILURE_LIMIT) {
          const pause = missing
            ? backoffStep(KIMI_REVIEW_MS, kimiMissing.get(binding.key)!)
            : CONTRACT_PAUSE_MS;
          slot.nextLeaseAt = Math.max(slot.nextLeaseAt, now().getTime() + pause);
          contractFailures.delete(binding.key);
          log({
            event: "app_contract_paused",
            device: binding.device.id,
            platform: binding.platformCode,
            retryInSeconds: pause / 1000,
          });
        } else contractFailures.set(binding.key, recent);
      } else {
        contractFailures.delete(binding.key);
        if (outcome.phase === "post_send" || outcome.status === "valid")
          kimiMissing.delete(binding.key);
      }
      log({
        event: "app_task_attempted",
        task: task.id,
        device: binding.device.id,
        platform: binding.platformCode,
        answerId: outcome.answerId,
        status: outcome.status,
        failureCode: outcome.failureCode,
        phase: outcome.phase,
      });

      const record =
        outcome.answerId === null ? undefined : await store.readRecord(batchId, outcome.answerId);
      if (hasAnswer(record)) {
        const state = {
          ...current,
          finishedAt: record?.finishedAt?.utc ?? now().toISOString(),
          state: "collected" as const,
          pendingSubmit: true,
        };
        await store.writeTaskState(state);
        await submit(state, {
          until: () => leaseUntil,
          signal: AbortSignal.any([attemptAbort.signal, requestSignal, stopSignal]),
        });
        return;
      }
      // No answer: a classified failure (or an attempt aborted because the lease went stale).
      // Only the still-live adapter knows that cancellation after intent preceded the tap.
      // A restart with the same on-disk intent remains unknown.
      if (current.sendState === "unknown" && outcome.phase === "pre_send")
        current = { ...current, sendState: "not_sent" };
      if (current.sendState === "unknown")
        pacing.noteSent({
          answerId,
          deviceId: binding.device.id,
          platformCode: binding.platformCode,
          sentAt: now().toISOString(),
        });
      await reportFailure(
        { ...current, finishedAt: record?.finishedAt?.utc ?? now().toISOString() },
        task.bindingId,
        localFailure(outcome.failureCode ?? record?.failureCode ?? "collection_timeout", current),
        outcome.failureCause ?? record?.citationFailureCause,
        outcome.citationCounts ?? record?.citationCounts,
      );
    } finally {
      // Keep renewing through the durable write and the last result acknowledgement.
      heartbeatStop.abort();
      await heartbeats;
    }
  };

  // ---- lease refusals (design §4)
  const applyEmpty = (
    slot: BindingSlot,
    reason: AppLeaseEmptyReason,
    retryAfterSeconds: number,
  ) => {
    const until = now().getTime() + retryAfterSeconds * 1_000;
    if (reason === "binding_stopped") {
      slot.remote = undefined;
      slot.revision++;
      return;
    }
    if (reason === "platform_paused" || reason === "platform_unavailable")
      platformNextAt.set(
        slot.binding.platformCode,
        Math.max(platformNextAt.get(slot.binding.platformCode) ?? 0, until),
      );
    else if (
      reason === "device_busy" ||
      reason === "device_offline" ||
      reason === "device_cooldown"
    )
      deviceNextAt.set(slot.binding.device.id, until);
    else slot.nextLeaseAt = until;
  };

  // A wait response is only a hint. A report, heartbeat, hold or other device may have
  // changed eligibility while the request, preflight or foreground lock was in flight.
  const availableFor = (slot: BindingSlot, kind: AppCandidateKind) => {
    const { binding, remote } = slot;
    const at = now().getTime();
    return (
      !stopping &&
      acceptingWork() &&
      requestsAllowed() &&
      !nodeDisabled &&
      !capabilityLost &&
      remote !== undefined &&
      !options.manualStops?.has(binding.key) &&
      (remote.status === "active" ||
        (kind === "recheck" && remote.stopReason === "device_offline")) &&
      ![...bindingHolds.values()].includes(remote.bindingId.toLowerCase()) &&
      ![...awaitingSent.values()].includes(binding.device.id) &&
      Math.max(
        slot.nextLeaseAt,
        bindingNextAt.get(binding.key) ?? 0,
        deviceReadyAt(binding.device.id),
        platformReadyAt(binding.platformCode),
      ) <= at
    );
  };

  // Foreground lock, lease, attempt: the one path after admission, shared by the per-binding
  // device loops (legacy) and the candidate hints of wait mode. `freshSerial` comes from an
  // online check of the device made just before.
  const claimAndRun = async (
    slot: BindingSlot,
    leasedBindingId: string,
    freshSerial: string,
    expiresAt = Infinity,
  ): Promise<"lock_busy" | "done"> => {
    const deviceId = slot.binding.device.id;
    const unlock = await lockDevice(freshSerial);
    if (!unlock) return "lock_busy";
    let reserved = false;
    try {
      if (
        monotonicNow() >= expiresAt ||
        slot.remote?.bindingId !== leasedBindingId ||
        !availableFor(slot, "lease") ||
        samples.get(deviceId)?.state !== "ready"
      )
        return "done";
      workingPlatforms.add(slot.binding.platformCode);
      reserved = true;
      let response;
      try {
        response = await cp.lease(
          {
            nodeId,
            bindingId: leasedBindingId,
            leaseSeconds: settings.leaseSeconds,
            dispatchProtocol: "device-v1",
            deviceOnline: true,
          },
          requestSignal,
        );
      } catch (error) {
        if (!(error instanceof AppControlPlaneError)) throw error;
        handleRefusal(error);
        log({
          event: "app_lease_failed",
          device: deviceId,
          platform: slot.binding.platformCode,
          kind: error.kind,
          code: error.code,
        });
        if (error.kind === "unavailable")
          deviceNextAt.set(deviceId, now().getTime() + settings.unavailableBackoffMs);
        else if (error.status === 403 && error.code === "APP_BINDING_FORBIDDEN") {
          slot.remote = undefined;
          slot.revision++;
        } else if (error.status !== 401 && error.status !== 429 && !nodeDisabled)
          slot.nextLeaseAt = now().getTime() + REFUSED_BACKOFF_MS;
        return "done";
      }
      if (!response.task) {
        applyEmpty(slot, response.reason!, response.retryAfterSeconds ?? 60);
        return "done";
      }
      const leasedAt = now();
      result.leases += 1;
      log({
        event: "app_task_leased",
        task: response.task.id,
        runId: response.task.runId,
        backfill: response.task.backfill ?? null,
        device: deviceId,
        platform: slot.binding.platformCode,
        leaseVersion: response.task.leaseVersion,
      });
      // The task belongs to this binding by construction; anything else is never worked on.
      if (
        response.task.bindingId.toLowerCase() !== leasedBindingId.toLowerCase() ||
        response.task.platformCode !== slot.binding.platformCode
      ) {
        log({ event: "app_task_mismatch", task: response.task.id, device: deviceId });
        slot.nextLeaseAt = now().getTime() + REFUSED_BACKOFF_MS;
        return "done";
      }
      const task = response.task;
      const deadline = response.deadlineMs ?? -Infinity;
      await forTask(task.id, () => execute(slot, task, deadline, leasedAt, freshSerial));
      scheduleOutbox();
      return "done";
    } finally {
      if (reserved) {
        workingPlatforms.delete(slot.binding.platformCode);
        wake();
      }
      await unlock();
    }
  };

  const deviceLoop = async (deviceId: string) => {
    const mine = primaryFirst(
      [...slots.values()].filter((slot) => slot.binding.device.id === deviceId),
      "app",
      (slot) => slot.binding.platformCode,
    );
    let cursor = 0;
    while (!stopping) {
      const at = now().getTime();
      const wakeTimes: number[] = [at + settings.idleMaxMs];
      const ready: BindingSlot[] = [];
      const deviceAt = deviceReadyAt(deviceId);
      if (
        acceptingWork() &&
        requestsAllowed() &&
        samples.get(deviceId)?.state === "ready" &&
        !admissionBlocked.has(deviceId) &&
        deviceAt <= at &&
        ![...awaitingSent.values()].includes(deviceId)
      )
        for (let index = 0; index < mine.length; index++) {
          const slot = mine[(cursor + index) % mine.length]!;
          const remote = slot.remote;
          if (!remote || remote.status !== "active" || options.manualStops?.has(slot.binding.key))
            continue;
          if ([...bindingHolds.values()].includes(remote.bindingId.toLowerCase())) continue;
          const platformAt = platformReadyAt(slot.binding.platformCode);
          const notBefore = Math.max(platformAt, slot.nextLeaseAt);
          if (notBefore > at) {
            wakeTimes.push(notBefore);
            continue;
          }
          ready.push(slot);
        }
      else if (deviceAt > at) wakeTimes.push(deviceAt);
      if (ready.length === 0) {
        await nap(Math.min(...wakeTimes) - at);
        continue;
      }
      const slot = ready[0]!;
      cursor = (mine.indexOf(slot) + 1) % mine.length;
      const leasedBindingId = slot.remote!.bindingId;
      let freshSerial: string | undefined;
      try {
        freshSerial = (await options.inspector.onlineDevices(deviceId)).get(deviceId);
      } catch (error) {
        if (!(error instanceof AppSetupError || error instanceof AppChannelError)) throw error;
      }
      if (!freshSerial) admissionBlocked.add(deviceId);
      if (
        stopping ||
        !reported ||
        !requestsAllowed() ||
        !freshSerial ||
        samples.get(deviceId)?.state !== "ready" ||
        slot.remote?.status !== "active" ||
        slot.remote.bindingId !== leasedBindingId
      )
        continue;
      // The host-specific build formerly qualified every App on every report. Keep
      // its version/contract gate on legacy servers, but never release a local hold.
      if (options.manualStops && options.preflight) {
        const checked = await options.preflight(slot.binding, freshSerial, stopSignal);
        if (!checked.ok) {
          slot.nextLeaseAt = now().getTime() + settings.unavailableBackoffMs;
          log({
            event: "app_preflight_failed",
            device: deviceId,
            platform: slot.binding.platformCode,
            code: checked.code,
            retryInSeconds: settings.unavailableBackoffMs / 1000,
          });
          continue;
        }
      }
      if ((await claimAndRun(slot, leasedBindingId, freshSerial)) === "lock_busy") await nap(1000);
    }
  };

  let reportsForOutbox = 0;
  // The device-sample revision the last report was started with (both report loops).
  let reportedRevision = -1;
  const reportLoop = async () => {
    let nextReportAt = 0;
    // Wait mode: the terminal heartbeat takes over once the mode is chosen.
    while (!stopping && mode !== "wait") {
      const tick = monotonicNow();
      if (authBlocked || !initialized) {
        await nap(settings.reportIntervalMs);
        continue;
      }
      if (!requestsAllowed()) {
        await nap(blockedUntil - tick);
        continue;
      }
      const needsReport = !nodeDisabled && healthRevision !== reportedRevision;
      if (!needsReport && tick < nextReportAt) {
        await nap(nextReportAt - tick);
        continue;
      }
      reportedRevision = healthRevision;
      await reportBindings();
      // Read after the report: an interval it changed applies to the very next cycle.
      nextReportAt = tick + intervals.heartbeatMs;
      if (blockedUntil > tick) nextReportAt = blockedUntil;
      if (reported && requestsAllowed()) {
        reportsForOutbox++;
        wake();
      }
    }
  };
  // A slow pending result must not delay a binding report or the next device scan.
  const outboxLoop = async () => {
    let flushed = 0;
    while (!stopping) {
      if (!reported || !requestsAllowed()) {
        await nap(settings.reportIntervalMs);
        continue;
      }
      screenshots?.kick();
      const remaining = outboxDue - monotonicNow();
      if (flushed === reportsForOutbox && remaining > 0) {
        await nap(Math.min(remaining, settings.reportIntervalMs));
        continue;
      }
      flushed = reportsForOutbox;
      if (outboxDue !== Infinity) await flushPending();
    }
  };

  // ---- wait mode: terminal heartbeat (contract §2)
  // The digest of what every binding report sends; the bindings of a process do not change.
  const inventory = inventoryRevision(
    enabled.map((binding) => ({
      deviceId: binding.device.id,
      platformCode: binding.platformCode,
      accountLabel: binding.accountLabel,
      appPackage: binding.package,
      reviewedAppVersion: binding.reviewedAppVersion,
    })),
  );
  // A full report asked for by the control plane (`resync`) or by a recheck hint.
  let reportRequested = false;
  // true when the control plane answered: the outbox may try again.
  const sendHeartbeat = async (): Promise<boolean> => {
    try {
      const response = await cp.terminalHeartbeat!(
        {
          nodeId,
          runId,
          collectorBuildRevision: options.revision,
          uptimeSeconds: elapsedSeconds(startedAt, monotonicNow(), 31_536_000),
          heartbeatIntervalSeconds: intervals.heartbeatSeconds,
          inventoryRevision: inventory,
        },
        requestSignal,
      );
      if (authBlocked) return false;
      terminalContact(true);
      intervals.update(response.runtime, "terminal_heartbeat");
      if (response.resync) reportRequested = true;
      log({ event: "app_terminal_heartbeat", resync: response.resync });
      return true;
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      if (error.kind === "unavailable") terminalContact(false);
      log({ event: "app_terminal_heartbeat_failed", kind: error.kind, code: error.code });
      // 404: the route is there but the server has wait mode switched off.
      if (error.status === 404) loseCapability("heartbeat_not_found");
      else handleRefusal(error);
      return false;
    }
  };
  // Replaces the periodic binding report of the legacy mode: a light heartbeat at the interval
  // the control plane hands out, and a full report (from the samples at hand, no device scan)
  // only when a sample changed, the control plane asked for one, or the node is not reported.
  const heartbeatLoop = async () => {
    let nextAt = monotonicNow() + intervals.heartbeatMs;
    while (!stopping) {
      const tick = monotonicNow();
      if (authBlocked) {
        await nap(settings.reportIntervalMs);
        continue;
      }
      if (!requestsAllowed()) {
        await nap(blockedUntil - tick);
        continue;
      }
      const changed = !nodeDisabled && (healthRevision !== reportedRevision || reportRequested);
      if (!changed && tick < nextAt) {
        await nap(nextAt - tick);
        continue;
      }
      let answered: boolean;
      if (changed || !reported || capabilityLost) {
        reportedRevision = healthRevision;
        reportRequested = false;
        await reportBindings();
        answered = true;
      } else answered = await sendHeartbeat();
      // Read after the request: an interval it changed applies to the very next cycle.
      nextAt = tick + intervals.heartbeatMs;
      if (blockedUntil > tick) nextAt = blockedUntil;
      if (answered && reported && requestsAllowed()) {
        reportsForOutbox++;
        wake();
      }
    }
  };

  // ---- wait mode: candidate wait (contract §3)
  const running = new Set<string>(); // devices with a hint being worked on
  const inflight = new Set<Promise<void>>();
  let fatal: { error: unknown } | undefined;
  const deviceFailures = new Map<string, number>();
  const preflightFailures = new Map<string, number>(); // binding key -> failures in a row
  const bindingNextAt = new Map<string, number>(); // binding key -> wall-clock ms
  const setSample = (deviceId: string, state: AppDeviceDetailState) => {
    const previous = samples.get(deviceId);
    samples.set(deviceId, { state, observedAt: monotonicNow() });
    if (previous?.state === state) return;
    healthRevision++;
    if (previous) {
      log({ event: "app_device_state_changed", device: deviceId, state });
      if ((previous.state === "ready") !== (state === "ready"))
        log({ event: "app_device_online_changed", device: deviceId, online: state === "ready" });
    }
    wake();
  };
  const deviceOffline = (deviceId: string, state: AppDeviceDetailState) => {
    setSample(deviceId, state);
    options.preflight?.forget?.(deviceId);
    const failures = (deviceFailures.get(deviceId) ?? 0) + 1;
    deviceFailures.set(deviceId, failures);
    const pause = backoffStep(OFFLINE_BACKOFF_MS, failures);
    deviceNextAt.set(deviceId, now().getTime() + pause);
    log({
      event: "app_candidate_device_offline",
      device: deviceId,
      state,
      retryInSeconds: pause / 1000,
    });
  };
  // What the next wait may offer: free devices, and what is paused locally.
  const strangers = new Map<
    string,
    { deviceId: string; platformCode: AppPlatformCode; until: number }
  >();
  const availability = (at: number) => {
    const awaiting = new Set(awaitingSent.values());
    const held = new Set(bindingHolds.values());
    const unavailable = new Map<
      string,
      { deviceId: string; platformCode: AppPlatformCode | null }
    >();
    let capacity = 0;
    let freeAt = Infinity;
    for (const deviceId of deviceIds) {
      const deviceAt = deviceReadyAt(deviceId);
      if (running.has(deviceId) || awaiting.has(deviceId) || deviceAt > at) {
        unavailable.set(deviceId, { deviceId, platformCode: null });
        if (deviceAt > at) freeAt = Math.min(freeAt, deviceAt);
      } else capacity++;
    }
    for (const slot of slots.values()) {
      const deviceId = slot.binding.device.id;
      if (unavailable.has(deviceId)) continue;
      const notBefore = Math.max(
        slot.nextLeaseAt,
        platformReadyAt(slot.binding.platformCode),
        bindingNextAt.get(slot.binding.key) ?? 0,
      );
      if (
        options.manualStops?.has(slot.binding.key) ||
        (slot.remote && held.has(slot.remote.bindingId.toLowerCase())) ||
        notBefore > at
      )
        unavailable.set(slot.binding.key, {
          deviceId,
          platformCode: slot.binding.platformCode,
        });
    }
    // Hints naming a device or platform this node has no binding for (never expected under the
    // contract): named unavailable for a while so that they do not come back every second.
    for (const [key, entry] of strangers) {
      if (entry.until <= at) strangers.delete(key);
      else if (!unavailable.has(entry.deviceId))
        unavailable.set(key, { deviceId: entry.deviceId, platformCode: entry.platformCode });
    }
    return {
      capacity: Math.min(64, capacity),
      unavailable: [...unavailable.values()].slice(0, 256),
      freeAt,
    };
  };
  // One hint, on its own device: online check, then (lease) the local preflight and the same
  // lease-and-attempt path as the legacy loops. Never more than the hinted device is touched.
  const runCandidate = async (slot: BindingSlot, kind: AppCandidateKind, expiresAt: number) => {
    const deviceId = slot.binding.device.id;
    const bindingId = slot.remote!.bindingId;
    let serial: string | undefined;
    let offline: AppDeviceDetailState = "not_running";
    try {
      serial = (await options.inspector.onlineDevices(deviceId)).get(deviceId);
    } catch (error) {
      if (!(error instanceof AppSetupError || error instanceof AppChannelError)) throw error;
      if (error instanceof AppSetupError && error.code === "adb_unavailable")
        offline = "adb_unavailable";
    }
    if (!serial) {
      deviceOffline(deviceId, offline);
      return;
    }
    if (
      monotonicNow() >= expiresAt ||
      slot.remote?.bindingId !== bindingId ||
      !availableFor(slot, kind)
    )
      return;
    deviceFailures.delete(deviceId);
    setSample(deviceId, "ready");
    if (kind === "recheck") {
      // The control plane holds the binding stopped as offline: report what was seen, whether
      // or not the local sample changed, and give the binding a short rest from rechecks.
      bindingNextAt.set(slot.binding.key, now().getTime() + RECHECK_PAUSE_MS);
      reportRequested = true;
      log({
        event: "app_candidate_rechecked",
        device: deviceId,
        platform: slot.binding.platformCode,
      });
      wake();
      return;
    }
    if (options.preflight) {
      const checked = await options.preflight(slot.binding, serial, stopSignal);
      if (!checked.ok) {
        if (checked.code === "device_offline") {
          deviceOffline(deviceId, "not_running");
          return;
        }
        const failures = (preflightFailures.get(slot.binding.key) ?? 0) + 1;
        preflightFailures.set(slot.binding.key, failures);
        const pause = backoffStep(PREFLIGHT_BACKOFF_MS, failures);
        bindingNextAt.set(slot.binding.key, now().getTime() + pause);
        log({
          event: "app_preflight_failed",
          device: deviceId,
          platform: slot.binding.platformCode,
          code: checked.code,
          retryInSeconds: pause / 1000,
        });
        return;
      }
      preflightFailures.delete(slot.binding.key);
      bindingNextAt.delete(slot.binding.key);
    }
    if (monotonicNow() >= expiresAt) {
      log({
        event: "app_candidate_expired",
        device: deviceId,
        platform: slot.binding.platformCode,
      });
      return;
    }
    if (slot.remote?.bindingId !== bindingId || !availableFor(slot, "lease")) return;
    if ((await claimAndRun(slot, bindingId, serial, expiresAt)) === "lock_busy")
      deviceNextAt.set(deviceId, now().getTime() + LOCK_BUSY_PAUSE_MS);
  };
  const startCandidate = (slot: BindingSlot, kind: AppCandidateKind, expiresAt: number) => {
    const deviceId = slot.binding.device.id;
    running.add(deviceId);
    const work: Promise<void> = runCandidate(slot, kind, expiresAt)
      .catch((error: unknown) => {
        fatal ??= { error };
        failed.abort();
        waitEnd.abort();
      })
      .finally(() => {
        running.delete(deviceId);
        inflight.delete(work);
        wake();
      });
    inflight.add(work);
  };
  // The single candidate wait of this terminal. While idle it is the only request besides the
  // heartbeat: no device is scanned, locked or leased until a hint names it.
  const waitLoop = async () => {
    const waitSignal = AbortSignal.any([stopSignal, waitEnd.signal]);
    const waitSeconds = Math.min(25, Math.max(1, Math.round(settings.waitSeconds)));
    let streak = 0;
    while (!stopping && !capabilityLost && !fatal) {
      if (authBlocked || nodeDisabled || !acceptingWork()) {
        await nap(settings.reportIntervalMs);
        continue;
      }
      if (!requestsAllowed()) {
        await sleep(blockedUntil - monotonicNow(), waitSignal);
        continue;
      }
      const at = now().getTime();
      const { capacity, unavailable, freeAt } = availability(at);
      if (capacity === 0) {
        await nap(Math.min(freeAt - at, settings.idleMaxMs));
        continue;
      }
      const started = monotonicNow();
      let response;
      try {
        response = await cp.waitForCandidates!(
          {
            nodeId,
            runId,
            capabilityVersion: APP_CAPABILITY.candidateWait,
            waitSeconds,
            capacity,
            unavailable,
          },
          waitSignal,
        );
      } catch (error) {
        if (!(error instanceof AppControlPlaneError)) throw error;
        if (stopping || waitEnd.signal.aborted) break;
        if (error.status === 404) {
          log({ event: "app_wait_failed", kind: error.kind, code: error.code });
          loseCapability("wait_not_found");
          break;
        }
        handleRefusal(error);
        streak++;
        // Doubling from 1 s up to 60 s, never sooner than a Retry-After; no fallback to asking
        // every binding.
        const pause = Math.max(
          Math.min(WAIT_BACKOFF_MAX_MS, 1_000 * 2 ** (streak - 1)),
          blockedUntil - monotonicNow(),
        );
        log({
          event: "app_wait_failed",
          kind: error.kind,
          code: error.code,
          retryInSeconds: Math.ceil(pause / 1000),
        });
        await sleep(pause, waitSignal);
        continue;
      }
      streak = 0;
      if (stopping || capabilityLost) break;
      let taken = 0;
      const candidates = primaryFirst(
        response.candidates,
        "app",
        (candidate) =>
          slots.get(`${candidate.deviceId}/${candidate.platformCode}`)?.binding.platformCode,
      );
      for (const candidate of candidates) {
        const kind = appCandidateKindSchema.safeParse(candidate.kind).data;
        const slot = slots.get(`${candidate.deviceId}/${candidate.platformCode}`);
        const reason = !kind
          ? "unknown_kind"
          : !slot?.remote ||
              slot.remote.bindingId.toLowerCase() !== candidate.bindingId.toLowerCase()
            ? "binding_unknown"
            : running.has(slot.binding.device.id) ||
                unavailable.some(
                  (item) => item.deviceId === slot.binding.device.id && item.platformCode === null,
                )
              ? "device_busy"
              : candidate.expiresInSeconds === 0
                ? "expired"
                : undefined;
        if (reason || !kind || !slot) {
          log({ event: "app_candidate_ignored", binding: candidate.bindingId, reason });
          // The server offers a hint it still has to the very next wait: rest a binding this
          // node cannot take so that the wait names it unavailable instead of looping every
          // second, and ask for a report where the binding is not (or no longer) confirmed
          // locally, e.g. after a lease answered `binding_stopped`.
          if (slot && (reason === "unknown_kind" || reason === "binding_unknown")) {
            bindingNextAt.set(
              slot.binding.key,
              Math.max(
                bindingNextAt.get(slot.binding.key) ?? 0,
                now().getTime() + RECHECK_PAUSE_MS,
              ),
            );
            if (reason === "binding_unknown") {
              reportRequested = true;
              wake();
            }
          } else if (!slot) {
            const platformCode = appPlatformCodeSchema.safeParse(candidate.platformCode).data;
            if (platformCode)
              strangers.set(`${candidate.deviceId}/${platformCode}`, {
                deviceId: candidate.deviceId,
                platformCode,
                until: now().getTime() + RECHECK_PAUSE_MS,
              });
          }
          continue;
        }
        if (taken >= capacity || !availableFor(slot, kind)) {
          log({
            event: "app_candidate_ignored",
            binding: candidate.bindingId,
            reason: "binding_unavailable",
          });
          continue;
        }
        taken++;
        startCandidate(
          slot,
          kind,
          monotonicNow() + (candidate.expiresInSeconds ?? DEFAULT_HINT_SECONDS) * 1000,
        );
      }
      if (response.retryAfterSeconds) await sleep(response.retryAfterSeconds * 1000, waitSignal);
      else if (taken === 0 && monotonicNow() - started < MIN_WAIT_CYCLE_MS)
        await sleep(MIN_WAIT_CYCLE_MS - (monotonicNow() - started), waitSignal);
    }
    await Promise.all(inflight);
    if (fatal) throw fatal.error;
  };
  // Legacy: one loop per device from the start. Wait mode: nothing until the first report chose
  // the mode; the per-device loops only if the control plane does not offer wait mode.
  const dispatch = async () => {
    if (options.dispatchMode !== "wait") {
      await runAll(deviceIds.map(deviceLoop));
      return;
    }
    await modeDecided.promise;
    if (stopping || mode === undefined) return;
    if (mode === "wait") await runAll([heartbeatLoop(), waitLoop()]);
    else await runAll(deviceIds.map(deviceLoop));
  };

  log({
    event: "app_node_started",
    nodeId,
    bindings: enabled.length,
    pacing: options.pacing ?? DEFAULT_SEND_PACING,
  });
  try {
    const pending = await store.pendingTaskStates(!!screenshots);
    for (const state of pending) screenshots?.add(state);
    for (const entry of await store.readLedger()) pacing.noteSent(entry);
    for (const state of pending) {
      holdPending(state);
      // A crash may leave the durable send fact (or just an intent) ahead of the ledger.
      const binding = slots.get(state.bindingKey)?.binding;
      if (binding && (state.sentAt || state.sendState === "unknown"))
        pacing.noteSent({
          answerId: state.answerId,
          deviceId: binding.device.id,
          platformCode: binding.platformCode,
          sentAt: state.sentAt ?? state.finishedAt ?? state.updatedAt,
        });
    }
    if (pending.length) scheduleOutbox();
    await runAll([monitorDevices(), reportLoop(), outboxLoop(), dispatch()]);
    if (reported && requestsAllowed()) await flushPending();
  } finally {
    await screenshots?.settled();
    graceTimer.abort();
    stopSignal.removeEventListener("abort", onStop);
  }
  log({ event: "app_node_stopped", ...result });
  return result;
}

function definedOnly(options: NodeOptions) {
  const keys = [
    "leaseSeconds",
    "reportIntervalMs",
    "devicePollIntervalMs",
    "unavailableBackoffMs",
    "graceMs",
    "idleMaxMs",
    "waitSeconds",
  ] as const;
  return Object.fromEntries(
    keys.filter((key) => options[key] !== undefined).map((key) => [key, options[key]]),
  ) as Partial<typeof DEFAULTS>;
}
