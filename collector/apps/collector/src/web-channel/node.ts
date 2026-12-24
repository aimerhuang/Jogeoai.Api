import { mkdirSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";
import { installedVerStr } from "camoufox-js/dist/pkgman.js";
import {
  APP_RESULT_LIMITS,
  isUsableAppSourceUrl,
  type AppCitationRule,
  type AppFailureRequest,
  type WebLeasedTask,
  type AppResultSubmission,
} from "@aivc/contracts";
import {
  cappedCount,
  countCitations,
  isStorableCitationUrl,
  meetsCitationRule,
  withinCitationLimits,
  type CitationCounts,
} from "../app-channel/citation-completeness.ts";
import { AppControlPlaneError, type AppControlPlaneClient } from "../app-channel/control-plane.ts";
import type { BrowserContext } from "playwright-core";
import { openAccount, webDataRoot, type WebAccount } from "./browser.ts";
import { WEB_PANEL_KIND, WEB_READERS, type WebCitation, type WebReadResult } from "./readers.ts";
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

const spoolDir = () => path.join(webDataRoot(), "spool");
const spoolFile = (taskId: string, leaseVersion: number) =>
  path.join(spoolDir(), `${taskId}-${leaseVersion}.json`);

function writeSpool(entry: SpoolEntry) {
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
  const seen = new Set<string>();
  const rows: AppResultSubmission["citations"] = [];
  for (const citation of read.citations) {
    const url = citation.url && isUsableAppSourceUrl(citation.url) ? citation.url : null;
    const title = citation.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null;
    const site = citation.site?.slice(0, APP_RESULT_LIMITS.siteChars) ?? null;
    if (!url && !title && !site?.trim()) continue;
    const key = url ?? `title:${title ?? site}`;
    if (seen.has(key)) continue;
    seen.add(key);
    rows.push({ title, site, url, list: listLabel(citation) });
  }
  return {
    citations: rows.slice(0, APP_RESULT_LIMITS.citations),
    truncated: rows.length > APP_RESULT_LIMITS.citations,
  };
}

const listLabel = (citation: WebCitation) => citation.list;

/**
 * The sources of an answer to a task with a `citationRule` (PRD 4.4). Inline citations usually repeat
 * rows of the panel, so the shown total is the larger of the page's own count and the sources seen in
 * either place, each counted once; what the panel left unread is never added to both.
 */
export function judgeWebCitations(
  platform: WebAccount["platform"],
  read: WebReadResult,
  rule: AppCitationRule,
): CitationCounts & {
  citations: AppResultSubmission["citations"];
  omitted: number;
  cause?: AppFailureRequest["failureDetail"];
} {
  const cited = WEB_PANEL_KIND[platform] === "references";
  const row = (citation: WebCitation) => ({
    title: citation.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null,
    site: citation.site?.trim().slice(0, APP_RESULT_LIMITS.siteChars) || null,
    url: citation.url,
    list: citation.list === "inline" ? "inline" : "references",
  });
  const inline = read.citations.filter((citation) => citation.list === "inline").map(row);
  const panel = cited
    ? read.citations.filter((citation) => citation.list !== "inline").map(row)
    : [];
  const rows = [...inline, ...panel];
  const { usable, others, distinct } = countCitations(rows);
  let declared = (cited && read.declaredSources) || 0;
  // The page counts a repeated source each time. With more rows than it declares, its rows are not
  // one per source, and the number is taken as it is.
  if (read.panelRows <= declared) declared -= read.panelRows - countCitations(panel).distinct;
  const counts = { displayed: Math.max(declared, distinct), usable: usable.length };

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
  if (meetsCitationRule(counts, rule)) return result;
  return {
    ...result,
    cause:
      counts.displayed === 0
        ? "no_citations"
        : rows.length === 0
          ? "citation_list_unreadable"
          : declared > distinct
            ? "citation_list_partial"
            : rows.some(({ url }) => url && !isStorableCitationUrl(url))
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
): AppResultSubmission {
  const judged = task.citationRule && judgeWebCitations(account.platform, read, task.citationRule);
  const { citations, truncated } = judged
    ? { citations: judged.citations, truncated: false }
    : toSubmissionCitations(read);
  const unreadable = citations.length === 0 && (read.declaredSources ?? 0) > 0;
  const partial = judged
    ? citations.length < judged.displayed
    : truncated || (read.declaredSources !== null && read.searchRead < read.declaredSources);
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
    ...(judged
      ? {
          citationsDisplayed: cappedCount(judged.displayed),
          citationsOmitted: cappedCount(judged.omitted),
        }
      : {}),
    citationsStatus: citations.length > 0 ? "read" : unreadable ? "unreadable" : "absent",
    citationsIssue: unreadable ? "sources_not_read" : null,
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
  private readonly busy = new Set<string>();
  // Spool keys (taskId-leaseVersion) of tasks this process is still handling. flushSpool never
  // touches them: their "sending" entry is not a leftover of an interrupted run (T4 finding).
  private readonly inflight = new Set<string>();
  private open = 0;
  private readonly bindings = new Map<string, string>(); // alias -> bindingId

  constructor(
    private readonly options: WebNodeOptions,
    private readonly controlPlane: Pick<
      AppControlPlaneClient,
      "reportBindings" | "leaseWeb" | "heartbeat" | "reportSent" | "reportFailure" | "submitResult"
    >,
  ) {}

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
    for (const binding of response.bindings) this.bindings.set(binding.deviceId, binding.bindingId);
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
      const entry = JSON.parse(readFileSync(file, "utf8")) as SpoolEntry;
      if (this.inflight.has(`${entry.taskId}-${entry.leaseVersion}`)) continue;
      try {
        if (entry.state === "result" && entry.result) {
          const response = await this.controlPlane.submitResult(entry.result, signal);
          this.options.log("spool_result_submitted", {
            taskId: entry.taskId,
            disposition: response.disposition,
            ...(response.reason ? { reason: response.reason } : {}),
          });
          rmSync(file);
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
        // Stale or refused: an operator decides (PRD 4.5); the entry is kept aside, never resent.
        renameSync(file, file.replace(/\.json$/u, ".unresolved.json"));
        this.options.log("spool_unresolved", { taskId: entry.taskId, error: describe(error) });
      }
    }
  }

  /** One polling round: every idle account asks for a task while browser slots remain. */
  async tick(signal: AbortSignal) {
    for (const account of this.options.accounts) {
      if (signal.aborted) return;
      if (this.busy.has(account.alias) || this.open >= this.options.maxBrowsers) continue;
      const bindingId = this.bindings.get(account.alias);
      if (!bindingId) continue;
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
        this.options.log("lease_failed", { alias: account.alias, error: describe(error) });
        continue;
      }
      if (!lease.task) continue;
      const task = lease.task;
      this.busy.add(account.alias);
      this.open += 1;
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
          this.open -= 1;
        });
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
    const heartbeat = setInterval(() => {
      this.controlPlane
        .heartbeat(
          {
            nodeId: this.options.nodeId,
            taskId: task.id,
            leaseVersion: task.leaseVersion,
            extendSeconds: this.options.leaseSeconds,
          },
          signal,
        )
        .catch((error: unknown) =>
          this.options.log("heartbeat_failed", { taskId: task.id, error: describe(error) }),
        );
    }, 60_000);
    let sent: Date | null = null;
    try {
      context = (await openAccount(account)).context;
      const page = context.pages()[0] ?? (await context.newPage());
      try {
        await prepareQuestion(page, account.platform, task.questionText);
      } catch (error) {
        const detail = error instanceof WebSendError ? error.code : "required_view_missing";
        await this.reportFailure(
          bindingId,
          task.id,
          task.leaseVersion,
          "contract_changed",
          "pre_send",
          "not_sent",
          signal,
          detail === "composer_readback_differs"
            ? "composer_readback_differs"
            : "required_view_missing",
        );
        this.options.log("task_not_sent", { taskId: task.id, detail });
        return;
      }
      const outcome = await sendAndSettle(page, async (sentAt) => {
        sent = sentAt;
        writeSpool({
          taskId: task.id,
          leaseVersion: task.leaseVersion,
          bindingId,
          alias: account.alias,
          state: "sending",
          sentAt: iso(sentAt),
        });
      });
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
        this.options.log("task_timeout", { taskId: task.id });
        return;
      }
      const read = await WEB_READERS[account.platform](page, task.questionText);
      if (!read.ownership || read.answerText.trim().length === 0) {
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
      const judged =
        task.citationRule && judgeWebCitations(account.platform, read, task.citationRule);
      if (judged?.cause) {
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
      );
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
        rmSync(spoolFile(task.id, task.leaseVersion), { force: true });
        this.options.log("result_submitted", {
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
      this.inflight.delete(key);
      await context?.close().catch(() => undefined);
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
      failureDetail: judged.cause,
      citationsDisplayed: cappedCount(judged.displayed),
      citationsUsable: cappedCount(judged.usable),
    };
    this.options.log("task_citations_incomplete", {
      taskId: task.id,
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
