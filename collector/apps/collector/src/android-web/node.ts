import { readFile } from "node:fs/promises";
import { randomUUID } from "node:crypto";
import { setTimeout as wait } from "node:timers/promises";
import { z } from "zod";
import type { Page } from "playwright";
import { lockDevice } from "../device-foreground.ts";
import {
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
  connectDevice,
  startBrowserIfStopped,
  ownedTarget,
  sitePages,
  assertForeground,
  type Identity,
} from "./device.ts";
import { waitForReadyPage, prepare, assertPrepared, readAnswer } from "./page.ts";
import { WebApi, WebApiError } from "./api.ts";
import { Journal, type State } from "./journal.ts";
import { upload } from "./receipt.ts";
import { LocalDiagnostics } from "./diagnostics.ts";

const expectedCodes = [
  "login_required",
  "challenge_required",
  "rate_limited",
  "identity_mismatch",
  "contract_invalid",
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
const disposition = (v: unknown) => z.object({ disposition: z.string() }).parse(v).disposition;
type Services = { api: WebApi; journal: Journal; config: Config; diagnostics?: LocalDiagnostics };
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
    const found: Page[] = [];
    for (const page of sitePages(session.context.pages(), entry))
      if (await page.evaluate("document.visibilityState === 'visible'")) found.push(page);
    if (found.length === 1) return found[0]!;
    await wait(200);
  }
  throw new Error("identity_mismatch");
}
async function startPage(id: Identity, device: Device, b: Binding, session: Session) {
  const entry = sites[b.platformCode];
  await id.adb(
    "shell",
    "am",
    "start",
    "-a",
    "android.intent.action.VIEW",
    "-d",
    entry,
    "-p",
    device.browserPackage,
  );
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
    if (
      !z
        .object({ disposition: z.enum(["accepted", "duplicate"]), attemptEnded: z.literal(true) })
        .safeParse(ack).success
    )
      throw new Error("receipt_unverified");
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
      const ack = z
        .object({ disposition: z.string() })
        .safeParse(await api.task(task, "sent", {}, sentSignal));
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
      const disposition = z.object({ disposition: z.string() }).safeParse(raw);
      if (disposition.success && disposition.data.disposition !== "accepted")
        throw new Error("stale_lease");
      const ack = z
        .object({
          disposition: z.literal("accepted"),
          leaseUntil: z.iso.datetime({ offset: true }),
        })
        .safeParse(raw);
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
          issued.sent = true;
          await journal.put(issued);
        }
        reportSent();
      },
      signal,
      async (hasOriginalPrompt) => {
        active();
        await recordLocation(hasOriginalPrompt);
        if (hasOriginalPrompt && issued.sent) reportSent();
      },
    );
    const completedAt = new Date().toISOString();
    await recordLocation(true);
    issued.answer = { ...answer, completedAt };
    await journal.put(issued);
    signal.throwIfAborted();
    phase = "upload";
    await upload(api, issued, journal);
  } catch (e) {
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
    const reason = failure === "browser_unavailable" && state?.intent ? "send_unknown" : failure;
    const failureReceipt = await api.task(task, "fail", {
      code: reason,
      phase,
      clickObserved: state?.clicked === true,
      sendState: state?.sent ? "sent" : state?.intent || task.recoveryOnly ? "unknown" : "not_sent",
    });
    const failureAck = z
      .object({
        disposition: z.enum(["accepted", "duplicate"]),
        attemptEnded: z.boolean().nullish(),
      })
      .parse(failureReceipt);
    if (state && failureAck.attemptEnded === true) await journal.clear(task);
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
      for (const other of d.bindings.filter((other) => other.bindingId !== b.bindingId)) {
        const pending = await journal.read(other.bindingId);
        if (
          pending?.intent &&
          pending.intentAcknowledged !== false &&
          !pending.answer &&
          Date.parse(pending.task.executionDeadlineAt) > Date.now()
        )
          return;
      }
    }
    await startBrowserIfStopped(id, d);
    session = await connectDevice(id, d);
    if (!saved?.intent) {
      const pages = sitePages(session.context.pages(), sites[b.platformCode]);
      if (!pages.length) {
        pages.push(await startPage(id, d, b, session));
        await wait(800);
      }
      // A healthy background tab cannot clear a blocker on the foreground site.
      const front: Page[] = [];
      for (const candidate of pages)
        if (await candidate.evaluate("document.visibilityState === 'visible'"))
          front.push(candidate);
      const candidates = front.length ? front : pages;
      for (const p of candidates) await waitForReadyPage(p, c);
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
    if (
      saved &&
      saved.task.taskId !== task.taskId &&
      Date.now() >= Date.parse(saved.task.executionDeadlineAt)
    ) {
      await journal.clear(saved.task);
      await runLease(sv, d, b, id, session, c, task, undefined, stop);
    } else await runLease(sv, d, b, id, session, c, task, saved, stop);
  } catch (e) {
    const failure = code(e, "node_request_failed");
    if (
      [
        "identity_mismatch",
        "device_offline",
        "contract_invalid",
        "login_required",
        "rate_limited",
        "challenge_required",
      ].includes(failure)
    )
      await api.probe(
        d,
        b,
        id?.version ?? "unknown",
        c?.platformCode === b.platformCode
          ? c.version
          : (saved?.task.contractVersion ?? "unreviewed"),
        failure,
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
  try {
    await Promise.all(
      config.devices.map(async (device) => {
        while (!signal.aborted)
          for (const binding of device.bindings) {
            if (signal.aborted) break;
            try {
              await step(sv, device, binding, signal);
            } catch (e) {
              console.warn(
                JSON.stringify({
                  device: device.deviceId,
                  platform: binding.platformCode,
                  event: code(e, "node_request_failed"),
                }),
              );
            }
            await wait(3000, undefined, { signal }).catch(() => {});
          }
      }),
    );
  } finally {
    clearInterval(sweep);
    await maintenance;
  }
}
