import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { randomUUID } from "node:crypto";
import { setTimeout as wait } from "node:timers/promises";
import { z } from "zod";
import type { Page } from "playwright";
import { lockDevice } from "../device-foreground.ts";
import {
  DEFAULT_PROBE_INTERVAL_SECONDS,
  sites,
  verifyContract,
  verifyLease,
  contractSchema,
  hash,
  type Config,
  type Device,
  type Binding,
  type Contract,
  type Lease,
} from "./contracts.ts";
import {
  identify,
  IdleDeviceIdentity,
  connectDevice,
  connectReadyDevice,
  startBrowserIfStopped,
  ownedTarget,
  sitePages,
  assertForeground,
  foregroundPages,
  amStart,
  type Identity,
} from "./device.ts";
import { waitForReadyPage, prepare, assertPrepared, readAnswer } from "./page.ts";
import { WebApi, WebApiError } from "./api.ts";
import { Journal, type State } from "./journal.ts";
import { endedReceipt, upload } from "./receipt.ts";
import { LocalDiagnostics } from "./diagnostics.ts";
import { choosePageReads } from "../concurrent-reads.ts";
import { watchAdbTransports, type TransportWatch } from "./transport-watch.ts";
import { RuntimeIntervals } from "../runtime-intervals.ts";
import { webHeartbeat, WebRuntime } from "./heartbeat.ts";

const expectedCodes = [
  "login_required",
  "challenge_required",
  "rate_limited",
  "identity_mismatch",
  "contract_invalid",
  "page_unreadable",
  "device_offline",
  "browser_unavailable",
  "receipt_unverified",
  "lease_mismatch",
  "answer_incomplete",
  "send_unknown",
  "node_forbidden",
  "stale_lease",
  "node_request_failed",
];
function code(e: unknown, fallback: string) {
  if (
    e instanceof Error &&
    /(?:target page, context or browser has been closed|target closed|browser (?:has been closed|disconnected)|page crashed|target crashed)/iu.test(
      e.message,
    )
  )
    return "browser_unavailable";
  return e instanceof Error && expectedCodes.includes(e.message) ? e.message : fallback;
}
const receipt = z.object({ disposition: z.string() });
const heartbeatReceipt = z.object({
  disposition: z.literal("accepted"),
  leaseUntil: z.iso.datetime({ offset: true }),
});
const failureReceipt = z.object({
  disposition: z.enum(["accepted", "duplicate"]),
  attemptEnded: z.boolean().nullish(),
});
const disposition = (v: unknown) => receipt.parse(v).disposition;
// Failures that describe the binding rather than one task; reported as a probe when no task is held.
const PROBED = [
  "identity_mismatch",
  "device_offline",
  "contract_invalid",
  "page_unreadable",
  "login_required",
  "rate_limited",
  "challenge_required",
];
// A page that could not be read is `page_unreadable` only to an API of web protocol 2; to an older
// one it is the `contract_invalid` it always was.
export const probeState = (failure: string, runtime?: WebRuntime) =>
  failure === "page_unreadable" && !runtime?.shared ? "contract_invalid" : failure;
// Task failure reports keep their codes: an unreadable page there is still `contract_invalid`.
const taskCode = (failure: string) =>
  failure === "page_unreadable" ? "contract_invalid" : failure;
type Services = {
  api: WebApi;
  journal: Journal;
  config: Config;
  diagnostics?: LocalDiagnostics;
  poll?: DevicePoll;
  // Absent in a node without a heartbeat (tests): local intervals, web protocol 1.
  runtime?: WebRuntime;
};
type Session = Awaited<ReturnType<typeof connectDevice>>;
// Only a new conversation-specific path can identify the same conversation after a WebView restart.
export function conversationHash(url: string, entry: string, initialHash?: string) {
  if (!initialHash || hash(url) === initialHash) return;
  const current = new URL(url);
  const lastSegment = current.pathname.split("/").filter(Boolean).at(-1) ?? "";
  if (
    current.origin !== new URL(entry).origin ||
    current.pathname === new URL(entry).pathname ||
    !/^(?=.*[0-9])[A-Za-z0-9_-]{12,128}$/u.test(lastSegment)
  )
    return;
  return hash(url);
}
async function visiblePage(session: Session, entry: string) {
  for (let i = 0; i < 15; i++) {
    const found = await foregroundPages(sitePages(session.context.pages(), entry));
    if (found.length === 1) return found[0]!;
    await wait(200);
  }
  throw new Error("identity_mismatch");
}
async function startPage(id: Identity, device: Device, b: Binding, session: Session) {
  const entry = sites[b.platformCode];
  await amStart(id, device.browserPackage, "-a", "android.intent.action.VIEW", "-d", entry);
  const page = await visiblePage(session, entry);
  await page.waitForLoadState("domcontentloaded", { timeout: 8000 });
  await assertForeground(id, device, page, entry);
  return page;
}
// Only new journals explicitly marked false prove that execution could not have reached click().
async function finishBeforeClick(api: WebApi, journal: Journal, task: Lease) {
  try {
    const ack = await api.task(task, "fail", {
      code: "node_request_failed",
      phase: "send",
      sendState: "not_sent",
      clickObserved: false,
    });
    if (!endedReceipt.safeParse(ack).success) throw new Error("receipt_unverified");
  } catch (error) {
    const expiredLease =
      error instanceof WebApiError &&
      error.status === 409 &&
      Date.now() >= Date.parse(task.leaseUntil);
    if (!expiredLease && Date.now() < Date.parse(task.executionDeadlineAt)) throw error;
  }
  await journal.clear(task);
}
export async function runLease(
  sv: Services,
  device: Device,
  b: Binding,
  id: Identity,
  session: Session,
  c: Contract,
  task: Lease,
  saved: State | undefined,
  stop: AbortSignal,
  leasedAt = new Date().toISOString(),
) {
  const { api, journal, config } = sv;
  verifyLease(task, device, b, c);
  if (
    saved &&
    (saved.task.taskId !== task.taskId ||
      saved.task.checkId !== task.checkId ||
      saved.task.leaseVersion !== task.leaseVersion ||
      saved.task.promptSha256 !== task.promptSha256)
  )
    throw new Error("lease_mismatch");
  if (!task.recoveryOnly && !saved) await journal.recordTimes(task, { leasedAt });
  if (saved?.intentAcknowledged === false) {
    await finishBeforeClick(api, journal, saved.task);
    return;
  }
  let state = saved,
    phase = "open";
  let leaseUntil = Date.parse(task.leaseUntil);
  const controller = new AbortController(),
    signal = AbortSignal.any([stop, controller.signal]);
  let heartbeat: Promise<void> | undefined;
  const sentController = new AbortController();
  const sentSignal = AbortSignal.any([signal, sentController.signal]);
  let sentRequest: Promise<void> | undefined;
  let sentAcknowledged = false;
  let nextSentAttempt = 0;
  const reportSent = () => {
    if (sentAcknowledged || sentRequest || Date.now() < nextSentAttempt) return;
    sentRequest = (async () => {
      const ack = receipt.safeParse(await api.task(task, "sent", {}, sentSignal));
      if (!ack.success) throw new WebApiError();
      if (!["accepted", "duplicate"].includes(ack.data.disposition)) throw new Error("stale_lease");
      sentAcknowledged = true;
    })()
      .catch((error: unknown) => {
        if (sentSignal.aborted) return;
        if (error instanceof WebApiError && error.retryable) nextSentAttempt = Date.now() + 1000;
        else controller.abort(error);
      })
      .finally(() => {
        sentRequest = undefined;
      });
  };
  const pulse = () => {
    if (Date.now() >= Math.min(leaseUntil, Date.parse(task.executionDeadlineAt))) {
      controller.abort();
      return;
    }
    if (heartbeat) return;
    heartbeat = (async () => {
      const raw = await api.task(
        task,
        "heartbeat",
        { leaseSeconds: 180, clickObserved: state?.clicked === true },
        signal,
      );
      const answered = receipt.safeParse(raw);
      if (answered.success && answered.data.disposition !== "accepted")
        throw new Error("stale_lease");
      const ack = heartbeatReceipt.safeParse(raw);
      if (!ack.success) throw new WebApiError();
      leaseUntil = Date.parse(ack.data.leaseUntil);
    })()
      .catch((e: unknown) => {
        // A temporary failure does not revoke the last acknowledged lease.
        if (!(e instanceof WebApiError && e.retryable)) controller.abort(e);
      })
      .finally(() => {
        heartbeat = undefined;
      });
  };
  const timer = setInterval(pulse, 15_000);
  const active = () => {
    signal.throwIfAborted();
    if (Date.now() >= Math.min(leaseUntil, Date.parse(task.executionDeadlineAt)))
      throw new Error("stale_lease");
  };
  const entry = sites[b.platformCode];
  let page: Page | undefined;
  const recovering = task.recoveryOnly || saved?.intent === true;
  try {
    const recordLocation = async (hasOriginalPrompt = false) => {
      if (!state || !page) return;
      if (recovering || state.conversationHash) {
        if (hash(page.url()) !== (state.conversationHash ?? state.initialUrlHash))
          throw new Error("send_unknown");
        return;
      }
      if (!hasOriginalPrompt) return;
      const fingerprint = conversationHash(page.url(), entry, state.initialUrlHash);
      if (fingerprint) {
        state.conversationHash = fingerprint;
        await journal.put(state);
      }
    };
    if (recovering) {
      if (!state?.intent) throw new Error("send_unknown");
      const candidates = sitePages(session.context.pages(), entry);
      for (const candidate of candidates)
        if ((await ownedTarget(candidate)) === state.targetId) {
          page = candidate;
          break;
        }
      if (!page && state.initialUrlHash && state.conversationHash) {
        const initialHash = state.initialUrlHash,
          expectedHash = state.conversationHash;
        const matches = candidates.filter(
          (candidate) => conversationHash(candidate.url(), entry, initialHash) === expectedHash,
        );
        if (matches.length === 1) {
          const candidate = matches[0]!;
          await assertForeground(id, device, candidate, entry);
          await waitForReadyPage(candidate, c);
          const users = candidate.locator(c.selectors.user).filter({ visible: true });
          if ((await users.count()) === 1 && (await users.innerText()) === task.promptText)
            page = candidate;
        }
      }
      if (!page) throw new Error("send_unknown");
      await recordLocation();
      // A different foreground app or conversation needs an operator. Never navigate on recovery.
      await assertForeground(id, device, page, entry);
    } else {
      page = await startPage(id, device, b, session);
      await waitForReadyPage(page, c);
      // Android VIEW may restore the previous conversation. Navigate this same tab to the official new-chat entry before editing.
      await page.goto(entry, { waitUntil: "domcontentloaded", timeout: 10000 });
      await page.locator(c.selectors.composer).filter({ visible: true }).waitFor({ timeout: 6000 });
      await waitForReadyPage(page, c);
      phase = "input";
      await prepare(page, c, task.promptText);
      state = {
        nodeId: config.nodeId,
        task,
        targetId: await ownedTarget(page),
        initialUrlHash: hash(page.url()),
        intent: true,
        intentAcknowledged: false,
        sent: false,
        idempotencyKey: randomUUID(),
      };
      await journal.put(state);
      await journal.recordTimes(task, { intentAt: new Date().toISOString() });
      phase = "send";
      active();
      const ack = disposition(await api.task(task, "intent", {}, signal));
      if (ack === "accepted" || ack === "duplicate") {
        state.intentAcknowledged = true;
        await journal.put(state);
      }
      if (ack !== "accepted") throw new Error("send_unknown");
      await assertPrepared(page, c, task.promptText);
      await assertForeground(id, device, page, entry);
      active();
      await page
        .locator(c.selectors.send)
        .filter({ visible: true })
        .click({ timeout: 4000, noWaitAfter: true });
      state.clicked = true;
      state.conversationHash = conversationHash(page.url(), entry, state.initialUrlHash);
      await journal.put(state);
      pulse();
    }
    const issued = state,
      used = page;
    phase = "read";
    let stableAt: string | undefined;
    const answer = await readAnswer(
      used,
      c,
      task,
      async (turnUrl) => {
        active();
        await assertForeground(id, device, used, entry);
        if (used.url() !== turnUrl) throw new Error("send_unknown");
        await recordLocation(true);
        if (!issued.sent) {
          const sentAt = new Date().toISOString();
          issued.sent = true;
          await journal.put(issued);
          if (!recovering) await journal.recordTimes(task, { sentAt });
        }
        reportSent();
      },
      signal,
      async (hasOriginalPrompt) => {
        active();
        await recordLocation(hasOriginalPrompt);
        if (hasOriginalPrompt && issued.sent) reportSent();
      },
      (stamp) => {
        stableAt = stamp;
      },
    );
    const completedAt = new Date().toISOString();
    await recordLocation(true);
    issued.answer = { ...answer, completedAt };
    await journal.put(issued);
    await journal.recordTimes(task, { completedAt: stableAt, sourcesReadAt: completedAt });
    signal.throwIfAborted();
    phase = "upload";
    await upload(api, issued, journal);
  } catch (e) {
    sv.poll?.block(b, code(e, ""));
    if (phase === "upload" || state?.answer) throw e;
    if (state?.intentAcknowledged === false) {
      await finishBeforeClick(api, journal, task);
      throw e;
    }
    if (state?.intent) signal.throwIfAborted();
    if (state?.intent && (e instanceof WebApiError || code(e, "") === "stale_lease")) throw e;
    const failure =
      session.context.browser()?.isConnected() === false
        ? "browser_unavailable"
        : code(
            e,
            state?.sent
              ? "answer_incomplete"
              : state?.intent || task.recoveryOnly
                ? "send_unknown"
                : "contract_invalid",
          );
    const reason = taskCode(
      failure === "browser_unavailable" && state?.intent ? "send_unknown" : failure,
    );
    const failureAck = failureReceipt.parse(
      await api.task(task, "fail", {
        code: reason,
        phase,
        clickObserved: state?.clicked === true,
        sendState: state?.sent
          ? "sent"
          : state?.intent || task.recoveryOnly
            ? "unknown"
            : "not_sent",
      }),
    );
    if (failureAck.attemptEnded === true) {
      if (state) await journal.clear(task);
      else await journal.recordTimes(task, { finishedAt: new Date().toISOString() });
    }
    if (sv.diagnostics?.enabled && page && !page.isClosed()) {
      const failedPage = page;
      await sv.diagnostics
        .capture(task.checkId, async () => {
          await assertForeground(id, device, failedPage, entry);
          const bytes = await failedPage.screenshot({
            type: "png",
            timeout: 3000,
            mask: [
              failedPage.locator(
                'input[type=password],input[type=tel],input[autocomplete="one-time-code"]',
              ),
            ],
          });
          await assertForeground(id, device, failedPage, entry);
          return bytes;
        })
        .catch(() => console.warn("android_web_diagnostic_unavailable"));
    }
    throw e;
  } finally {
    clearInterval(timer);
    sentController.abort();
    await Promise.all([heartbeat, sentRequest]);
  }
}
async function step(sv: Services, d: Device, b: Binding, stop: AbortSignal) {
  const unlock = await lockDevice("android-web-journal/" + sv.config.nodeId + "/" + b.bindingId);
  if (!unlock) return;
  try {
    await bindingStep(sv, d, b, stop);
  } finally {
    await unlock();
  }
}
async function readContract(binding: Binding) {
  try {
    return contractSchema.parse(JSON.parse(await readFile(binding.contract, "utf8")));
  } catch {
    throw new Error("contract_invalid");
  }
}

// Per-device state is owned by its single serve loop. A transport list is usable only as
// long as the same subscription continuously backs the serial used for the foreground lock.
export class DevicePoll {
  private readonly identity = new IdleDeviceIdentity(identify);
  private observation?: ReadonlyMap<string, string>;
  private readonly renewals = new Map<string, number>();
  private readonly retryAfter = new Map<string, number>();
  private readonly blocked = new Set<string>();
  private readonly idleDurations = new Map<string, number>();
  private lastIdleMs = 0;

  constructor(
    private readonly watch?: TransportWatch,
    private readonly runtime?: WebRuntime,
  ) {}
  // The control plane's probe interval once it has sent one, before that the configured one.
  private period(config: Config) {
    return (
      this.runtime?.intervals.webProbeMs ??
      (config.probeIntervalSeconds ?? DEFAULT_PROBE_INTERVAL_SECONDS) * 1000
    );
  }

  reconcile(config: Config, bindings: Binding[]) {
    const enabled = new Set(bindings.filter((b) => b.enabled !== false).map((b) => b.bindingId));
    for (const key of this.renewals.keys()) if (!enabled.has(key)) this.renewals.delete(key);
    for (const key of this.retryAfter.keys()) if (!enabled.has(key)) this.retryAfter.delete(key);
    for (const key of this.blocked) if (!enabled.has(key)) this.blocked.delete(key);
    for (const key of this.idleDurations.keys())
      if (!enabled.has(key)) this.idleDurations.delete(key);
    if (!config.periodicProbes) return;
    const period = this.period(config);
    const slot = (config.bindingIntervalMs ?? BINDING_INTERVAL_MS) + this.lastIdleMs;
    const now = Date.now();
    // Newly registered or explicitly resumed groups acquire their own staggered schedule.
    // The deadline of a binding already being served is unaffected by a bindings refresh.
    const added = [...enabled].filter((key) => !this.renewals.has(key));
    for (const [index, key] of added.entries())
      this.renewals.set(key, now + (Math.max(0, period - slot) * index) / added.length);
  }
  isBlocked(b: Binding) {
    return this.blocked.has(b.bindingId);
  }
  recordIdleVisit(binding: Binding, elapsed: number) {
    this.lastIdleMs = Math.max(0, elapsed);
    this.idleDurations.set(binding.bindingId, this.lastIdleMs);
  }
  idleVisitMs(binding: Binding) {
    return this.idleDurations.get(binding.bindingId) ?? this.lastIdleMs;
  }
  block(b: Binding, failure: string) {
    if (["login_required", "challenge_required", "rate_limited"].includes(failure))
      this.blocked.add(b.bindingId);
  }
  serial() {
    if (!this.observation || this.observation !== this.watch?.snapshot()) {
      this.identity.invalidate();
      this.observation = undefined;
      return undefined;
    }
    return this.identity.peek();
  }
  async inspect(config: Config, d: Device, allowIdle: boolean) {
    const before = this.watch?.snapshot();
    const cached = this.serial();
    const id =
      cached && allowIdle
        ? await this.identity.forIdle(config, d)
        : await this.identity.fresh(config, d);
    if (before !== this.watch?.snapshot()) {
      this.identity.invalidate();
      this.observation = undefined;
      throw new Error("device_offline");
    }
    this.observation = before?.has(id.serial) ? before : undefined;
    return id;
  }
  due(config: Config, device: Device, binding: Binding) {
    if (!config.periodicProbes) return true;
    if (!this.renewals.has(binding.bindingId)) this.reconcile(config, device.bindings);
    return (
      Date.now() >=
      Math.max(this.renewals.get(binding.bindingId)!, this.retryAfter.get(binding.bindingId) ?? 0)
    );
  }
  renewalResult(config: Config, b: Binding, accepted: boolean) {
    const due = this.renewals.get(b.bindingId);
    if (due === undefined) return;
    const period = this.period(config);
    if (!accepted) {
      this.retryAfter.set(b.bindingId, Date.now() + Math.min(period, BINDING_SYNC_RETRY_MS));
      return;
    }
    this.retryAfter.delete(b.bindingId);
    this.renewals.set(b.bindingId, due + (1 + Math.floor((Date.now() - due) / period)) * period);
  }
}

async function anotherIntent(journal: Journal, d: Device, b: Binding) {
  for (const other of d.bindings) {
    if (other.bindingId === b.bindingId) continue;
    const pending = await journal.read(other.bindingId);
    if (
      pending?.intent &&
      pending.intentAcknowledged !== false &&
      !pending.answer &&
      Date.parse(pending.task.executionDeadlineAt) > Date.now()
    )
      return true;
  }
  return false;
}

async function readyTabs(
  id: Identity,
  d: Device,
  b: Binding,
  session: Session,
  c: Contract,
  single = false,
) {
  const pages = sitePages(session.context.pages(), sites[b.platformCode]);
  if (!pages.length) {
    pages.push(await startPage(id, d, b, session));
    await wait(800);
  }
  // When there's only one site tab it is the same candidate whether foreground or background.
  const front = single && pages.length === 1 ? pages : await foregroundPages(pages);
  for (const page of front.length ? front : pages) await waitForReadyPage(page, c);
}

async function visitBinding(
  sv: Services,
  poll: DevicePoll,
  d: Device,
  b: Binding,
  stop: AbortSignal,
  saved?: State,
) {
  const started = Date.now();
  const { config, api, journal } = sv;
  const restoring = saved?.intent && Date.parse(saved.task.executionDeadlineAt) > Date.now();
  if (poll.isBlocked(b) || (!restoring && (await anotherIntent(journal, d, b)))) return;
  const due = !saved && poll.due(config, d, b);
  let id: Identity | undefined, c: Contract | undefined, session: Session | undefined;
  let release: (() => Promise<void>) | undefined;
  let task: Lease | undefined,
    acceptedScope = false,
    executing = false,
    leasedAt: string | undefined;
  const inspect = (idle = false) => poll.inspect(config, d, idle);
  // Freshly identify again under the lock if the transport subscription was interrupted.
  const confirmLock = async (serial: string) => {
    if (poll.serial() === serial) return;
    id = await inspect();
    if (id.serial !== serial) throw new Error("device_offline");
  };
  const open = async (id: Identity, purpose: "probe" | "send" | "recover") => {
    stop.throwIfAborted();
    if (purpose === "send") await startBrowserIfStopped(id, d);
    session = purpose === "probe" ? await connectReadyDevice(id, d) : await connectDevice(id, d);
    await choosePageReads(session.context, id.serial, config.pageReads);
    return session;
  };
  const close = async () => {
    try {
      await session?.close();
    } finally {
      session = undefined;
      await release?.();
      release = undefined;
    }
  };
  // The physical lock is released before the HTTP report. Idle-first mode renews after its
  // empty lease, so even the slowest renewal doesn't push this binding's lease to a later phase.
  const renew = async () => {
    id ??= await inspect(config.cacheIdleIdentity === true && !config.periodicProbes);
    c = await readContract(b);
    release = await lockDevice(id.serial);
    if (!release || (await anotherIntent(journal, d, b))) return false;
    await confirmLock(id.serial);
    verifyContract(c, b, id.version);
    await readyTabs(id, d, b, await open(id, "probe"), c, true);
    await close();
    let accepted = false;
    try {
      accepted = disposition(await api.probe(d, b, id.version, c.version, "ready")) === "accepted";
      return accepted;
    } finally {
      poll.renewalResult(config, b, accepted);
    }
  };
  try {
    if (due && !config.idleLeaseFirst && !(await renew())) return;
    const serial =
      (config.cacheIdleIdentity ? poll.serial() : id?.serial) ?? (id = await inspect()).serial;
    release = await lockDevice(serial);
    if (!release || (!restoring && (await anotherIntent(journal, d, b)))) return;
    await confirmLock(serial);
    stop.throwIfAborted();
    task = (await api.lease(d, b, saved?.intent ? saved.task : undefined)) ?? undefined;
    if (!task) {
      await close();
      if (saved && Date.now() > Date.parse(saved.task.executionDeadlineAt))
        await journal.clear(saved.task);
      if (!due) return;
      if (config.idleLeaseFirst && (stop.aborted || !(await renew()))) return;
      if (config.pacedIdlePolling) poll.recordIdleVisit(b, Date.now() - started);
      return;
    }
    leasedAt = new Date().toISOString();
    // No action or failure report may address a lease outside the requested scope.
    verifyLease(task, d, b, { version: task.contractVersion });
    if (
      saved &&
      saved.task.taskId !== task.taskId &&
      Date.now() >= Date.parse(saved.task.executionDeadlineAt)
    ) {
      await journal.clear(saved.task);
      saved = undefined;
    }
    if (
      saved &&
      (saved.task.taskId !== task.taskId ||
        saved.task.leaseVersion !== task.leaseVersion ||
        saved.task.checkId !== task.checkId ||
        saved.task.promptSha256 !== task.promptSha256)
    )
      throw new Error("lease_mismatch");
    acceptedScope = true;
    if (task.recoveryOnly && !saved?.intent) throw new Error("send_unknown");
    id = await inspect();
    if (id.serial !== serial) throw new Error("device_offline");
    c = await readContract(b);
    await confirmLock(serial);
    verifyContract(c, b, id.version);
    if (task.contractVersion !== c.version) throw new Error("contract_invalid");
    verifyLease(task, d, b, c);
    const live = await open(id, saved?.intent ? "recover" : "send");
    if (!saved?.intent) await readyTabs(id, d, b, live, c, true);
    executing = true;
    await runLease(sv, d, b, id, live, c, task, saved, stop, leasedAt);
  } catch (error) {
    const failure = code(error, "node_request_failed");
    poll.block(b, failure);
    if (task && acceptedScope && !executing) {
      if (!saved && !task.recoveryOnly) await journal.recordTimes(task, { leasedAt });
      const ack = await api.task(task, "fail", {
        code: taskCode(failure),
        phase: "open",
        sendState: saved?.sent
          ? "sent"
          : saved?.intent || task.recoveryOnly
            ? "unknown"
            : "not_sent",
        clickObserved: saved?.clicked === true,
      });
      if (!saved && !task.recoveryOnly) {
        if (!endedReceipt.safeParse(ack).success) throw new Error("receipt_unverified");
        await journal.recordTimes(task, { finishedAt: new Date().toISOString() });
      } else {
        const result = failureReceipt.safeParse(ack);
        if (!result.success) throw new Error("receipt_unverified");
        if (saved && result.data.attemptEnded === true) await journal.clear(saved.task);
      }
    } else if (!task && PROBED.includes(failure)) {
      c ??= await readContract(b).catch(() => undefined);
      await api.probe(
        d,
        b,
        id?.version ?? "unknown",
        c?.platformCode === b.platformCode ? c.version : "unreviewed",
        probeState(failure, sv.runtime),
      );
    }
    throw error;
  } finally {
    await close();
  }
}

export async function bindingStep(sv: Services, d: Device, b: Binding, stop: AbortSignal) {
  const { api, config, journal } = sv;
  let c: Contract | undefined,
    id: Identity | undefined,
    session: Session | undefined,
    release: (() => Promise<void>) | undefined;
  const saved = await journal.read(b.bindingId);
  if (saved?.answer) {
    await upload(api, saved, journal);
    return;
  }
  if (saved?.intentAcknowledged === false) {
    await finishBeforeClick(api, journal, saved.task);
    return;
  }
  if (sv.poll) return visitBinding(sv, sv.poll, d, b, stop, saved);
  try {
    try {
      id = await identify(config, d);
    } catch (error) {
      // An unreadable contract must not replace the physical error. Its version, if known,
      // still lets the control plane associate the observation with the registered binding.
      c = await readContract(b).catch(() => undefined);
      throw error;
    }
    c = await readContract(b);
    verifyContract(c, b, id.version);
    release = await lockDevice(id.serial);
    if (!release) return;
    // A different binding on the same foreground device must finish restoring its original tab.
    if (!saved?.intent) {
      if (await anotherIntent(journal, d, b)) return;
    }
    await startBrowserIfStopped(id, d);
    session = await connectDevice(id, d);
    await choosePageReads(session.context, id.serial, config.pageReads);
    if (!saved?.intent) {
      await readyTabs(id, d, b, session, c);
    }
    if (
      !saved?.intent &&
      disposition(await api.probe(d, b, id.version, c.version, "ready")) !== "accepted"
    )
      return;
    const task = await api.lease(d, b, saved?.intent ? saved.task : undefined);
    if (!task) {
      if (saved && Date.now() > Date.parse(saved.task.executionDeadlineAt))
        await journal.clear(saved.task);
      return;
    }
    const leasedAt = new Date().toISOString();
    if (
      saved &&
      saved.task.taskId !== task.taskId &&
      Date.now() >= Date.parse(saved.task.executionDeadlineAt)
    ) {
      await journal.clear(saved.task);
      await runLease(sv, d, b, id, session, c, task, undefined, stop, leasedAt);
    } else await runLease(sv, d, b, id, session, c, task, saved, stop, leasedAt);
  } catch (e) {
    const failure = code(e, "node_request_failed");
    if (PROBED.includes(failure))
      await api.probe(
        d,
        b,
        id?.version ?? "unknown",
        c?.platformCode === b.platformCode
          ? c.version
          : (saved?.task.contractVersion ?? "unreviewed"),
        probeState(failure, sv.runtime),
      );
    throw new Error(failure);
  } finally {
    try {
      await session?.close();
    } finally {
      await release?.();
    }
  }
}
// The native App node retries the same foreground lock once a second. Keep this pause
// between bindings even when an optimized idle visit releases the device sooner.
const BINDING_INTERVAL_MS = 1000;
// How soon a device that declares no bindings re-reads them after a failed read. A successful read
// is repeated after one heartbeat interval.
const BINDING_SYNC_RETRY_MS = 15_000;
// A device with nothing to visit looks again after this long.
const IDLE_MS = 15_000;
// Devices that declare no bindings take them from the control plane, so a binding an
// administrator registers, pauses or resumes reaches the host without editing its configuration.
// A failed read keeps the bindings of the last successful one.
export function bindingSync(
  config: Config,
  api: Pick<WebApi, "bindings">,
  runtime = new WebRuntime(new RuntimeIntervals(() => {})),
) {
  const devices = config.devices.filter((d) => d.synced);
  const reported = new Map<string, string>();
  const report = (key: string, value: string, line: Record<string, unknown>) => {
    if (reported.get(key) === value) return;
    reported.set(key, value);
    console.log(JSON.stringify(line));
  };
  let next = 0,
    running: Promise<void> | undefined;
  return (signal?: AbortSignal): Promise<void> => {
    if (running) return running;
    if (!devices.length || Date.now() < next) return Promise.resolve();
    return (running = (async () => {
      try {
        const listed = await api.bindings(signal);
        runtime.intervals.update(listed.runtime, "bindings");
        const all = listed.bindings;
        const declared = new Set(config.devices.map((d) => d.deviceId));
        for (const b of all)
          if (!declared.has(b.deviceId))
            report("device/" + b.deviceId, "", {
              device: b.deviceId,
              event: "android_web_device_undeclared",
            });
        for (const d of devices) {
          const bindings: Binding[] = [];
          for (const b of all) {
            if (b.deviceId !== d.deviceId) continue;
            if (!Object.hasOwn(sites, b.platformCode)) {
              report("platform/" + b.platformCode, "", {
                platform: b.platformCode,
                event: "android_web_platform_unsupported",
              });
              continue;
            }
            const platformCode = b.platformCode as Binding["platformCode"];
            bindings.push({
              bindingId: b.bindingId,
              // A binding all brands share has neither.
              ...(b.tenantId ? { tenantId: b.tenantId } : {}),
              ...(b.siteId ? { siteId: b.siteId } : {}),
              platformCode,
              contract: join(config.contractDir ?? "", platformCode + ".json"),
              enabled: b.enabled,
            });
          }
          d.bindings = bindings;
          report(
            "bindings/" + d.deviceId,
            bindings.map((b) => b.bindingId + (b.enabled ? "+" : "-")).join(),
            {
              device: d.deviceId,
              event: "android_web_bindings",
              enabled: bindings.filter((b) => b.enabled).length,
              paused: bindings.filter((b) => !b.enabled).length,
            },
          );
        }
        next = Date.now() + runtime.intervals.heartbeatMs;
      } catch (e) {
        next = Date.now() + BINDING_SYNC_RETRY_MS;
        if (signal?.aborted) return;
        console.warn(
          JSON.stringify({
            event: "android_web_bindings_unavailable",
            status: e instanceof WebApiError ? e.status : undefined,
          }),
        );
      } finally {
        running = undefined;
      }
    })());
  };
}
// A paused binding is visited only while it still holds a task from before the pause.
export async function dueBindings(device: Device, journal: Pick<Journal, "read">) {
  const due: Binding[] = [];
  for (const b of device.bindings)
    if (
      b.enabled !== false ||
      (await journal.read(b.bindingId).then(
        (saved) => saved !== undefined,
        () => true,
      ))
    )
      due.push(b);
  return due;
}
export async function serve(config: Config, token: string, key: Buffer, signal: AbortSignal) {
  const diagnostics = new LocalDiagnostics(
    config.spool,
    config.nodeId,
    key,
    config.diagnosticScreenshots === true,
  );
  let maintenance: Promise<void> | undefined;
  const expire = () =>
    (maintenance ??= diagnostics
      .expire()
      .catch(() => console.warn("android_web_diagnostic_cleanup_failed"))
      .finally(() => {
        maintenance = undefined;
      }));
  await expire();
  const sweep = setInterval(() => {
    void expire();
  }, 60_000);
  const sv = {
    config,
    api: new WebApi(config, token),
    journal: new Journal(config.spool, key, config.nodeId),
    diagnostics,
  };
  const runtime = new WebRuntime(
    new RuntimeIntervals((line) => console.log(JSON.stringify(line)), {
      webProbeMs: (config.probeIntervalSeconds ?? DEFAULT_PROBE_INTERVAL_SECONDS) * 1000,
    }),
  );
  const sync = bindingSync(config, sv.api, runtime);
  const heartbeat = webHeartbeat(config, sv.api, runtime);
  const watch =
    config.idleLeaseFirst || config.cacheIdleIdentity ? watchAdbTransports(signal) : undefined;
  try {
    // The first heartbeat declares this node's sites before any device reads its bindings.
    await heartbeat.beat(signal);
    await Promise.all([
      heartbeat.loop(signal),
      ...config.devices.map(async (device) => {
        const poll =
          config.idleLeaseFirst || config.periodicProbes || config.cacheIdleIdentity
            ? new DevicePoll(watch, runtime)
            : undefined;
        const loopServices = { ...sv, poll, runtime };
        while (!signal.aborted) {
          await sync(signal);
          poll?.reconcile(config, device.bindings);
          const bindings = await dueBindings(device, sv.journal);
          if (!bindings.length) await wait(IDLE_MS, undefined, { signal }).catch(() => {});
          for (const binding of bindings) {
            if (signal.aborted) break;
            const started = Date.now();
            try {
              await step(loopServices, device, binding, signal);
            } catch (e) {
              console.warn(
                JSON.stringify({
                  device: device.deviceId,
                  platform: binding.platformCode,
                  event: code(e, "node_request_failed"),
                }),
              );
            }
            const pause = config.bindingIntervalMs ?? BINDING_INTERVAL_MS;
            // Fill only the idle work saved on this device. A completed renewal already
            // consumed its slot, and the original inter-binding pause always remains free.
            const idleMs = config.pacedIdlePolling ? (poll?.idleVisitMs(binding) ?? 0) : 0;
            const delay = Math.max(pause, started + idleMs + pause - Date.now());
            await wait(delay, undefined, {
              signal,
            }).catch(() => {});
          }
        }
      }),
    ]);
  } finally {
    watch?.close();
    clearInterval(sweep);
    await maintenance;
  }
}
