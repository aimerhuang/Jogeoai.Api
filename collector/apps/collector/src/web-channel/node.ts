import { createHash } from "node:crypto";
import {
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  renameSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { readFile } from "node:fs/promises";
import path from "node:path";
import { installedVerStr } from "camoufox-js/dist/pkgman.js";
import {
  APP_RESULT_LIMITS,
  isUsableAppSourceUrl,
  type AppCitationRule,
  type AppFailureRequest,
  type WebLeasedTask,
  type AppResultSubmission,
  type AppResultResponse,
} from "@aivc/contracts";
import {
  cappedCount,
  countCitations,
  meetsCitationRule,
  withinCitationLimits,
  type CitationCounts,
} from "../app-channel/citation-completeness.ts";
import { AppControlPlaneError, type AppControlPlaneClient } from "../app-channel/control-plane.ts";
import { screenshotRetryDelay } from "../app-channel/screenshot-outbox.ts";
import { captureAnswer } from "./answer-screenshot.ts";
import { primaryFirst } from "../platform-routes.ts";
import type { BrowserContext } from "playwright-core";
import { openAccount, webDataRoot, type WebAccount } from "./browser.ts";
import {
  includeWebPanel,
  WEB_READERS,
  usableAnswer,
  type WebCitation,
  type WebReadResult,
} from "./readers.ts";
import { createWebHumanizer } from "./humanize.ts";
import { prepareQuestion, sendAndSettle, WebSendError } from "./session.ts";

// The resident web node (T4): leases web_node tasks for its browser accounts through the App node
// protocol (Jogeoai migration 090), sends each question once, reads the answer and its sources, and
// submits an App-shaped result. Logs carry ids and codes only, never question or answer text.

export interface WebNodeOptions {
  nodeId: string;
  revision: string;
  accounts: WebAccount[];
  /** Browsers open at the same time on this computer (T3: about 1.7 GB each). */
  maxBrowsers: number;
  leaseSeconds: number;
  pollMs: number;
  log: (event: string, detail?: Record<string, unknown>) => void;
}

interface SpoolEntry {
  taskId: string;
  leaseVersion: number;
  bindingId: string;
  alias: string;
  state: "sending" | "result" | "failure";
  sentAt: string;
  result?: AppResultSubmission;
  // An answer whose sources did not meet the task's `citationRule`.
  failure?: AppFailureRequest;
}

// Replaces the result (including its text) atomically once the API has accepted it.
interface UploadReceipt {
  state: "screenshot";
  taskId: string;
  leaseVersion: number;
  nodeId: string;
  sha256: string;
  attempts: number;
  nextAt: number;
}

const spoolDir = () => path.join(webDataRoot(), "spool");
const spoolFile = (taskId: string, leaseVersion: number) =>
  path.join(spoolDir(), `${taskId}-${leaseVersion}.json`);

const imageFile = (taskId: string, leaseVersion: number) =>
  path.join(spoolDir(), `${taskId}-${leaseVersion}.png`);
const digest = (png: Buffer) => createHash("sha256").update(png).digest("hex");

function writeSpool(entry: SpoolEntry | UploadReceipt) {
  mkdirSync(spoolDir(), { recursive: true, mode: 0o700 });
  const file = spoolFile(entry.taskId, entry.leaseVersion);
  writeFileSync(`${file}.tmp`, JSON.stringify(entry), { mode: 0o600 });
  renameSync(`${file}.tmp`, file);
}

const iso = (date: Date) => date.toISOString();

/** App-shaped citations: one row per URL (inline first), URL-less rows kept once per title, at most 100. */
export function toSubmissionCitations(read: WebReadResult): {
  citations: AppResultSubmission["citations"];
  truncated: boolean;
} {
  const seen = new Map<string, AppResultSubmission["citations"][number]>();
  const rows: AppResultSubmission["citations"] = [];
  for (const citation of read.citations) {
    const url = citation.url && isUsableAppSourceUrl(citation.url) ? citation.url : null;
    const title = citation.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null;
    const site = citation.site?.slice(0, APP_RESULT_LIMITS.siteChars) ?? null;
    if (!url && !title && !site?.trim()) continue;
    const key = url ?? `title:${title ?? site}`;
    const existing = seen.get(key);
    if (existing) {
      // An inline marker often has no label; the source card supplies its title.
      if (title && (!existing.title || /^\[?\d+\]?$/.test(existing.title))) existing.title = title;
      existing.site ??= site;
      continue;
    }
    const row = { title, site, url, list: listLabel(citation) };
    seen.set(key, row);
    rows.push(row);
  }
  return {
    citations: rows.slice(0, APP_RESULT_LIMITS.citations),
    truncated: rows.length > APP_RESULT_LIMITS.citations,
  };
}

const listLabel = (citation: WebCitation) => citation.list;

/**
 * Web counts distinct citation links actually exposed by the answer, not the search headline.
 * Count before submission limits, without visiting the destinations. Title-only placeholders
 * must not become additional sources when the control plane recounts the submitted rows.
 */
export function judgeWebCitations(
  platform: WebAccount["platform"],
  read: WebReadResult,
  rule?: AppCitationRule | null,
): CitationCounts & {
  citations: AppResultSubmission["citations"];
  omitted: number;
  cause?: AppFailureRequest["failureDetail"];
} {
  const cited = includeWebPanel(platform);
  const row = (citation: WebCitation) => ({
    title: citation.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null,
    site: citation.site?.trim().slice(0, APP_RESULT_LIMITS.siteChars) || null,
    url: citation.url,
    list: citation.list === "inline" ? "inline" : rule ? "references" : "search_results",
  });
  const inline = read.citations.filter((citation) => citation.list === "inline").map(row);
  const panel = cited
    ? read.citations
        .filter(
          (citation) =>
            citation.list === "references" ||
            (platform === "doubao" && citation.list === "search_results"),
        )
        .map(row)
    : [];
  const rows = [...inline, ...panel];
  const links = rows.filter(({ url }) => url && /^https?:\/\//iu.test(url));
  const { usable, others, distinct } = countCitations(links);
  const counts = { displayed: distinct, usable: usable.length };

  const kept = withinCitationLimits(usable);
  const seen = new Set<string>();
  const unlinked = others.flatMap(({ title, site, list }) => {
    const key = JSON.stringify([title, site]);
    if ((!title && !site) || seen.has(key)) return [];
    seen.add(key);
    return [{ title, site, url: null, list }];
  });
  const result = {
    ...counts,
    citations: withinCitationLimits([...kept, ...unlinked]),
    omitted: usable.length - kept.length,
  };
  // A missing rule only means no percentage/count fields on the wire. It must
  // never allow an answer that carries no actual citation link.
  if (kept.length > 0 && (!rule || meetsCitationRule(counts, rule))) return result;
  return {
    ...result,
    cause:
      rows.length === 0
        ? cited && (read.declaredSources ?? 0) > 0
          ? "citation_list_unreadable"
          : "no_citations"
        : links.length > 0
          ? "citation_url_unusable"
          : "citation_url_missing",
  };
}

export function toSubmission(
  options: Pick<WebNodeOptions, "nodeId" | "revision">,
  task: WebLeasedTask,
  account: WebAccount,
  read: WebReadResult,
  sentAt: Date,
  completedAt: Date,
  judged = judgeWebCitations(account.platform, read, task.citationRule),
): AppResultSubmission {
  const { citations } = judged;
  if (judged.cause || !citations.some((citation) => citation.url)) {
    throw new Error("web_citation_required");
  }
  const partial = citations.length < judged.displayed;
  return {
    nodeId: options.nodeId,
    taskId: task.id,
    leaseVersion: task.leaseVersion,
    idempotencyKey: `web-${task.id}-${task.leaseVersion}`,
    collectorBuildRevision: options.revision,
    sentAt: iso(sentAt),
    completedAt: iso(completedAt),
    answerText: read.answerText,
    citations,
    ...(partial && citations.length > 0 ? { citationsPartial: true } : {}),
    ...(task.citationRule
      ? {
          citationsDisplayed: cappedCount(judged.displayed),
          citationsOmitted: cappedCount(judged.omitted),
        }
      : {}),
    citationsStatus: "read",
    citationsIssue: null,
    searchState: {
      webSearch: read.webSearch,
      deepThinking: read.deepThinking,
      queryAvailability: read.queryAvailability,
      searchQueries: read.queryAvailability === "available" ? read.searchQueries : null,
    },
    device: { deviceId: account.alias, androidVersion: "macOS", abi: null },
    app: { package: "camoufox", version: installedVerStr().slice(0, 64) },
    screenshotSha256: null,
  };
}

export class WebNode {
  private uploading = false;
  private resumeUploadsAt = 0;
  private readonly busy = new Set<string>();
  // A hung close must not block other accounts or reopen the same persistent profile.
  private readonly closing = new Set<string>();
  private readonly pollOrder: WebAccount[];
  private cursor = 0;
  // Spool keys (taskId-leaseVersion) of tasks this process is still handling. flushSpool never
  // touches them: their "sending" entry is not a leftover of an interrupted run (T4 finding).
  private readonly inflight = new Set<string>();
  private readonly bindings = new Map<string, string>(); // alias -> bindingId

  constructor(
    private readonly options: WebNodeOptions,
    private readonly controlPlane: Pick<
      AppControlPlaneClient,
      | "reportBindings"
      | "leaseWeb"
      | "heartbeat"
      | "reportSent"
      | "reportFailure"
      | "submitResult"
      | "uploadScreenshot"
    >,
  ) {
    this.pollOrder = primaryFirst(options.accounts, "web", (account) => account.platform);
  }

  /** Registers the accounts as web bindings; returns the aliases the control plane accepted. */
  async reportBindings(signal: AbortSignal): Promise<string[]> {
    const version = installedVerStr().slice(0, 64);
    const response = await this.controlPlane.reportBindings(
      {
        nodeId: this.options.nodeId,
        collectorBuildRevision: this.options.revision,
        bindings: this.options.accounts.map((account) => ({
          deviceId: account.alias,
          platformCode: account.platform,
          accountLabel: account.alias,
          appPackage: "camoufox",
          reviewedAppVersion: version,
          installedAppVersion: version,
          androidVersion: "macOS",
          health: "ok",
          channel: "web",
        })),
      },
      signal,
    );
    this.bindings.clear();
    for (const binding of response.bindings)
      if (binding.status === "active") this.bindings.set(binding.deviceId, binding.bindingId);
    for (const rejection of response.rejected)
      this.options.log("binding_rejected", { deviceId: rejection.deviceId, code: rejection.code });
    return response.bindings.filter((b) => b.status === "active").map((b) => b.deviceId);
  }

  /** Re-submits results left by an earlier run; a send without a result is reported as unknown. */
  async flushSpool(signal: AbortSignal) {
    let files: string[] = [];
    try {
      // Entries set aside below keep the .json suffix; matching them again would resend them each round.
      files = readdirSync(spoolDir()).filter(
        (f) => f.endsWith(".json") && !f.endsWith(".unresolved.json"),
      );
    } catch {
      return;
    }
    for (const name of files) {
      const file = path.join(spoolDir(), name);
      // A concurrent upload or active run can finish while another result is replaying.
      if (!existsSync(file)) continue;
      const entry = JSON.parse(readFileSync(file, "utf8")) as SpoolEntry | UploadReceipt;
      if (this.inflight.has(`${entry.taskId}-${entry.leaseVersion}`)) continue;
      if (name !== `${entry.taskId}-${entry.leaseVersion}.json`) continue;
      if (entry.state === "screenshot") {
        this.startUpload(entry, signal);
        continue;
      }
      try {
        if (entry.state === "result" && entry.result) {
          if (
            entry.result.nodeId !== this.options.nodeId ||
            entry.result.taskId !== entry.taskId ||
            entry.result.leaseVersion !== entry.leaseVersion
          )
            continue;
          const response = await this.controlPlane.submitResult(entry.result, signal);
          this.finishResult(entry.result, response, signal);
          this.options.log("spool_result_submitted", {
            taskId: entry.taskId,
            disposition: response.disposition,
            ...(response.reason ? { reason: response.reason } : {}),
          });
        } else if (entry.state === "failure" && entry.failure) {
          await this.controlPlane.reportFailure(entry.failure, signal);
          rmSync(file);
        } else {
          await this.reportFailure(
            entry.bindingId,
            entry.taskId,
            entry.leaseVersion,
            "collection_timeout",
            "post_send",
            "unknown",
            signal,
          );
          rmSync(file);
        }
      } catch (error) {
        if (error instanceof AppControlPlaneError && error.kind === "unavailable") continue;
        // A local receipt-write failure must replay the same idempotent submission too.
        if (
          entry.result?.screenshotSha256 &&
          (!(error instanceof AppControlPlaneError) || error.status === 408 || error.status === 429)
        )
          continue;
        // Stale or refused: an operator decides (PRD 4.5); the entry is kept aside, never resent.
        renameSync(file, file.replace(/\.json$/u, ".unresolved.json"));
        this.options.log("spool_unresolved", { taskId: entry.taskId, error: describe(error) });
      }
    }
  }

  private finishResult(
    result: AppResultSubmission,
    response: AppResultResponse,
    signal: AbortSignal,
  ) {
    const { taskId, leaseVersion, nodeId, screenshotSha256: sha256 } = result;
    const accepted =
      response.disposition === "accepted" ||
      (response.disposition === "duplicate" && !!response.sampleId);
    if (accepted && sha256) {
      const receipt: UploadReceipt = {
        state: "screenshot",
        taskId,
        leaseVersion,
        nodeId,
        sha256,
        attempts: 0,
        nextAt: 0,
      };
      writeSpool(receipt);
      this.startUpload(receipt, signal);
      return;
    }
    if (sha256) rmSync(imageFile(taskId, leaseVersion), { force: true });
    rmSync(spoolFile(taskId, leaseVersion), { force: true });
  }

  // One background PUT at a time. Other receipts stay on disk for the next polling round;
  // storage latency must not hold a browser slot or delay a fresh lease.
  private startUpload(entry: UploadReceipt, signal: AbortSignal) {
    if (
      this.uploading ||
      signal.aborted ||
      entry.nodeId !== this.options.nodeId ||
      Date.now() < Math.max(this.resumeUploadsAt, entry.nextAt)
    )
      return;
    this.uploading = true;
    void this.upload(entry, signal)
      .catch(() => {
        this.options.log("web_screenshot_state_unavailable", { taskId: entry.taskId });
      })
      .finally(() => {
        this.uploading = false;
      });
  }

  private async upload(entry: UploadReceipt, signal: AbortSignal) {
    const { taskId, leaseVersion, sha256 } = entry;
    const attempts = entry.attempts + 1;
    const file = spoolFile(taskId, leaseVersion);
    const png = imageFile(taskId, leaseVersion);
    try {
      const content = await readFile(png);
      if (signal.aborted) return;
      if (digest(content) !== sha256)
        throw new AppControlPlaneError("invalid_request", null, "changed_file");
      await this.controlPlane.uploadScreenshot(
        { taskId, leaseVersion, sha256, content: Buffer.from(content) },
        signal,
      );
    } catch (error) {
      if (signal.aborted) return;
      const delay =
        error instanceof AppControlPlaneError ? screenshotRetryDelay(error, attempts) : null;
      if (delay === null) {
        renameSync(file, file.replace(/\.json$/u, ".unresolved.json"));
      } else {
        const nextAt = Date.now() + delay;
        if (error instanceof AppControlPlaneError && [401, 403, 429].includes(error.status ?? 0))
          this.resumeUploadsAt = nextAt;
        writeSpool({ ...entry, attempts, nextAt });
      }
      this.options.log("web_screenshot_upload", {
        taskId,
        leaseVersion,
        attempts,
        status: delay === null ? "abandoned" : "pending",
        error: describe(error),
      });
      return;
    }
    rmSync(file, { force: true });
    rmSync(png, { force: true });
    this.options.log("web_screenshot_upload", { taskId, leaseVersion, attempts, status: "stored" });
  }

  /**
   * One polling round: reserve all available browser slots, then lease those accounts in
   * parallel. A lease is per binding/account, so this lets tasks from different platforms
   * and tenants start together while preserving one task per account and the machine-wide
   * browser limit.
   */
  async tick(signal: AbortSignal) {
    if (signal.aborted) return;

    // busy includes both active runs and leases still waiting for the control plane, so a
    // slow lease response cannot let a later polling round over-commit browser slots.
    const available = Math.max(0, Math.floor(this.options.maxBrowsers) - this.busy.size);
    if (available === 0) return;

    // Resume the primary-first sweep when slots fill. Restarting at the first account on
    // every tick would starve later accounts (including API-assigned backups) under load.
    let remaining = this.pollOrder.length;
    const fillSlot = async () => {
      while (!signal.aborted && remaining > 0) {
        remaining--;
        const account = this.pollOrder[this.cursor]!;
        this.cursor = (this.cursor + 1) % this.pollOrder.length;
        if (this.busy.has(account.alias) || this.closing.has(account.alias)) continue;
        const bindingId = this.bindings.get(account.alias);
        if (!bindingId) continue;
        this.busy.add(account.alias);
        let lease;
        try {
          lease = await this.controlPlane.leaseWeb(
            {
              nodeId: this.options.nodeId,
              bindingId,
              leaseSeconds: this.options.leaseSeconds,
              dispatchProtocol: "device-v1",
              // A browser account has no device to go offline: its profile is on this computer.
              deviceOnline: true,
            },
            signal,
          );
        } catch (error) {
          this.busy.delete(account.alias);
          this.options.log("lease_failed", { alias: account.alias, error: describe(error) });
          continue;
        }

        if (!lease.task) {
          this.busy.delete(account.alias);
          continue;
        }

        const task = lease.task;
        if (
          task.platformCode !== account.platform ||
          task.bindingId.toLowerCase() !== bindingId.toLowerCase()
        ) {
          this.busy.delete(account.alias);
          this.options.log("web_task_mismatch", { alias: account.alias, taskId: task.id });
          continue;
        }
        void this.run(account, bindingId, task, signal)
          .catch((error: unknown) =>
            this.options.log("task_error", {
              alias: account.alias,
              taskId: task.id,
              error: describe(error),
            }),
          )
          .finally(() => {
            this.busy.delete(account.alias);
          });
        return;
      }
    };
    await Promise.all(Array.from({ length: available }, fillSlot));
  }

  private async closeAccount(alias: string, context: BrowserContext) {
    this.closing.add(alias);
    let timer: ReturnType<typeof setTimeout> | undefined;
    const closed = context.close().then(
      () => this.closing.delete(alias),
      () => this.options.log("browser_close_failed", { alias }),
    );
    try {
      await Promise.race([
        closed,
        new Promise<void>((resolve) => {
          timer = setTimeout(() => {
            this.options.log("browser_close_timeout", { alias });
            resolve();
          }, 10_000);
        }),
      ]);
    } finally {
      clearTimeout(timer);
    }
  }

  private async run(
    account: WebAccount,
    bindingId: string,
    task: WebLeasedTask,
    signal: AbortSignal,
  ) {
    const key = `${task.id}-${task.leaseVersion}`;
    this.inflight.add(key);
    this.options.log("task_leased", {
      alias: account.alias,
      taskId: task.id,
      platform: task.platformCode,
    });
    let context: BrowserContext | null = null;
    const { alias } = account;
    const cancel = new AbortController();
    const browserSignal = AbortSignal.any([signal, cancel.signal]);
    const stop = (reason: string) => {
      if (browserSignal.aborted) return;
      this.options.log("task_watchdog", { alias, reason });
      cancel.abort(reason);
    };
    // Race browser operations individually. A detached whole-task promise could still
    // press Enter or overwrite the receipt after the account had been released.
    const cancelled = new Promise<never>((_, reject) => {
      browserSignal.addEventListener("abort", () => reject(new Error("browser_cancelled")), {
        once: true,
      });
    });
    void cancelled.catch(() => undefined);
    const watch = <T>(operation: Promise<T>) => Promise.race([operation, cancelled]);
    const prepareMs = Math.min(120_000, this.options.leaseSeconds * 1000);
    const prepareUntil = Date.now() + prepareMs;
    let deadline = setTimeout(() => stop("prepare_timeout"), prepareMs);
    let failures = 0;
    const heartbeat = setInterval(() => {
      this.controlPlane
        .heartbeat(
          {
            nodeId: this.options.nodeId,
            taskId: task.id,
            leaseVersion: task.leaseVersion,
            extendSeconds: this.options.leaseSeconds,
          },
          browserSignal,
        )
        .then(() => {
          failures = 0;
        })
        .catch((error: unknown) => {
          if (browserSignal.aborted) return;
          const kind = error instanceof AppControlPlaneError ? error.kind : "unknown";
          this.options.log("heartbeat_failed", { alias, taskId: task.id, reason: kind });
          if (kind === "stale") stop("lease_lost");
          else if (++failures >= 3) stop("heartbeat_timeout");
        });
    }, 60_000);
    let sent: Date | null = null;
    try {
      browserSignal.throwIfAborted();
      const opening = openAccount(account);
      try {
        context = (await watch(opening)).context;
      } catch (error) {
        if (browserSignal.aborted) {
          this.closing.add(alias);
          void opening.then(
            ({ context: late }) => this.closeAccount(alias, late),
            () => {
              this.closing.delete(alias);
            },
          );
        }
        throw error;
      }
      const page = context.pages()[0] ?? (await watch(context.newPage()));
      const humanizer = createWebHumanizer();
      try {
        await watch(prepareQuestion(page, account.platform, task.questionText, humanizer));
      } catch (error) {
        browserSignal.throwIfAborted();
        const detail = error instanceof WebSendError ? error.code : "required_view_missing";
        const gated = detail === "login_required" || detail === "challenge_required";
        if (gated) this.bindings.delete(account.alias);
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          gated ? detail : "contract_changed",
          "pre_send",
          "not_sent",
          signal,
          gated
            ? undefined
            : detail === "composer_readback_differs"
              ? "composer_readback_differs"
              : "required_view_missing",
        );
        this.options.log("task_not_sent", { alias, taskId: task.id, detail });
        return;
      }
      browserSignal.throwIfAborted();
      const outcome = await watch(
        sendAndSettle(
          page,
          async (sentAt) => {
            // Last barrier before Enter, including a late completion of the input flow.
            // After sleep a browser promise can resume before the timer queue runs.
            if (Date.now() >= prepareUntil) stop("prepare_timeout");
            browserSignal.throwIfAborted();
            clearTimeout(deadline);
            deadline = setTimeout(() => stop("answer_timeout"), 420_000);
            sent = sentAt;
            writeSpool({
              taskId: task.id,
              leaseVersion: task.leaseVersion,
              bindingId,
              alias: account.alias,
              state: "sending",
              sentAt: iso(sentAt),
            });
          },
          { platform: account.platform, question: task.questionText },
          { humanizer },
        ),
      );
      this.controlPlane
        .reportSent(
          {
            nodeId: this.options.nodeId,
            bindingId,
            taskId: task.id,
            leaseVersion: task.leaseVersion,
            sentAt: iso(outcome.sentAt),
          },
          signal,
        )
        .catch((error: unknown) =>
          this.options.log("sent_report_failed", { taskId: task.id, error: describe(error) }),
        );
      if (!outcome.settled) {
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          "collection_timeout",
          "post_send",
          "sent",
          signal,
          "completion_deadline",
          outcome.sentAt,
        );
        rmSync(spoolFile(task.id, task.leaseVersion), { force: true });
        this.options.log("task_timeout", { alias, taskId: task.id, detail: outcome.timeoutDetail });
        return;
      }
      if (account.platform === "doubao") this.options.log("task_reading_sources", { alias });
      const read = await watch(
        WEB_READERS[account.platform](
          page,
          task.questionText,
          humanizer,
          includeWebPanel(account.platform),
        ),
      );
      if (read.sourceClicks !== undefined) {
        this.options.log("task_sources_read", {
          alias,
          detail: `headline_${read.declaredSources ?? "unknown"}`,
          code: `clicks_${read.sourceClicks}_panel_${read.panelRows}_inline_${read.inlineMarkers}`,
        });
      }
      if (!usableAnswer(read, task.questionText)) {
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          "contract_changed",
          "post_send",
          "sent",
          signal,
          "answer_container_missing",
          outcome.sentAt,
        );
        rmSync(spoolFile(task.id, task.leaseVersion), { force: true });
        this.options.log("task_unowned_answer", { taskId: task.id, ownership: read.ownership });
        return;
      }
      const judged = judgeWebCitations(account.platform, read, task.citationRule);
      if (judged.cause) {
        await this.rejectCitations(account, bindingId, task, outcome.sentAt, judged, signal);
        return;
      }
      const result = toSubmission(
        this.options,
        task,
        account,
        read,
        outcome.sentAt,
        outcome.completedAt,
        judged,
      );
      let reason = "capture_failed";
      const png = await watch(
        captureAnswer(page, account.platform, task.questionText, read.answerText, (code) => {
          reason = code;
        }),
      );
      browserSignal.throwIfAborted();
      if (png) {
        const file = imageFile(task.id, task.leaseVersion);
        try {
          writeFileSync(`${file}.tmp`, png, { mode: 0o600 });
          renameSync(`${file}.tmp`, file);
          result.screenshotSha256 = digest(png);
        } catch {
          this.options.log("web_screenshot_write_failed", { taskId: task.id, alias });
        }
      } else {
        this.options.log("web_screenshot_skipped", { taskId: task.id, alias, reason });
      }
      writeSpool({
        taskId: task.id,
        leaseVersion: task.leaseVersion,
        bindingId,
        alias: account.alias,
        state: "result",
        sentAt: iso(outcome.sentAt),
        result,
      });
      try {
        const response = await this.controlPlane.submitResult(result, signal);
        this.finishResult(result, response, signal);
        this.options.log("result_submitted", {
          alias,
          taskId: task.id,
          disposition: response.disposition,
          ...(response.reason ? { reason: response.reason } : {}),
          citations: result.citations.length,
          declared: read.declaredSources,
        });
      } catch (error) {
        // Kept in the spool and re-submitted by flushSpool with the same idempotency key.
        this.options.log("result_deferred", { taskId: task.id, error: describe(error) });
      }
    } catch (error) {
      if (browserSignal.aborted) {
        // After intent, flushSpool reports unknown or replays the exact result. Never
        // convert it into a retryable pre-send failure, even if Enter did not return.
        if (!signal.aborted && sent === null && browserSignal.reason !== "lease_lost") {
          await this.reportFailure(
            bindingId,
            task.id,
            task.leaseVersion,
            "collection_timeout",
            "pre_send",
            "not_sent",
            signal,
          ).catch(() => undefined);
        }
        return;
      }
      if (
        sent !== null &&
        error instanceof WebSendError &&
        (error.code === "login_required" || error.code === "challenge_required")
      ) {
        this.bindings.delete(account.alias);
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          error.code,
          "post_send",
          "unknown",
          signal,
        );
        rmSync(spoolFile(task.id, task.leaseVersion), { force: true });
        this.options.log("account_blocked", { taskId: task.id, detail: error.code });
        return;
      }
      if (sent === null)
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          "app_crashed",
          "pre_send",
          "not_sent",
          signal,
        ).catch(() => undefined);
      throw error;
    } finally {
      clearInterval(heartbeat);
      clearTimeout(deadline);
      cancel.abort();
      this.inflight.delete(key);
      if (context) await this.closeAccount(alias, context);
    }
  }

  /** Reports an answer without enough usable sources; kept in the spool until it is delivered. */
  private async rejectCitations(
    account: WebAccount,
    bindingId: string,
    task: WebLeasedTask,
    sentAt: Date,
    judged: ReturnType<typeof judgeWebCitations>,
    signal: AbortSignal,
  ) {
    const failure: AppFailureRequest = {
      nodeId: this.options.nodeId,
      bindingId,
      failureCode: "citation_incomplete",
      phase: "post_send",
      sendState: "sent",
      sentAt: iso(sentAt),
      task: { taskId: task.id, leaseVersion: task.leaseVersion },
      failureDetail:
        !task.citationRule && judged.cause === "no_citations"
          ? "citation_url_missing"
          : judged.cause,
      ...(task.citationRule && {
        citationsDisplayed: cappedCount(judged.displayed),
        citationsUsable: cappedCount(judged.usable),
      }),
    };
    this.options.log("task_citations_incomplete", {
      taskId: task.id,
      alias: account.alias,
      // The resident supervisor keeps only whitelisted short fields. Keep the
      // displayed/usable counts there too, without URLs, question text or task IDs.
      code: `sources_${judged.displayed}_${judged.usable}`,
      detail: judged.cause,
      displayed: judged.displayed,
      usable: judged.usable,
    });
    writeSpool({
      taskId: task.id,
      leaseVersion: task.leaseVersion,
      bindingId,
      alias: account.alias,
      state: "failure",
      sentAt: iso(sentAt),
      failure,
    });
    try {
      await this.controlPlane.reportFailure(failure, signal);
      rmSync(spoolFile(task.id, task.leaseVersion), { force: true });
    } catch (error) {
      this.options.log("failure_deferred", { taskId: task.id, error: describe(error) });
    }
  }

  private async reportFailure(
    bindingId: string,
    taskId: string,
    leaseVersion: number,
    failureCode: AppFailureRequest["failureCode"],
    phase: "pre_send" | "post_send",
    sendState: "not_sent" | "sent" | "unknown",
    signal: AbortSignal,
    failureDetail?: AppFailureRequest["failureDetail"],
    sentAt?: Date,
  ) {
    await this.controlPlane.reportFailure(
      {
        nodeId: this.options.nodeId,
        bindingId,
        failureCode,
        phase,
        sendState,
        ...(sendState === "sent" && sentAt ? { sentAt: iso(sentAt) } : {}),
        task: { taskId, leaseVersion },
        ...(failureDetail ? { failureDetail } : {}),
      },
      signal,
    );
  }
}

function describe(error: unknown) {
  if (error instanceof AppControlPlaneError)
    return `${error.kind}:${error.code ?? error.status ?? ""}`;
  return error instanceof Error ? error.name : "unknown";
}
