import type { AppAnswerMode, AppCitationRule, AppQueryAvailability } from "@aivc/contracts";
import { LongScreenshot, screenshotIssue } from "./long-screenshot.ts";
import { QWEN_FOLLOW_UPS, QwenTurn, isQwenBusyNotice, type QwenFollowUp } from "./qwen-busy.ts";
import { WenxinReader } from "./wenxin.ts";
import { rejectUnrequestedDoubaoPricing } from "./answer-quality.ts";
import { cardNodes, cardTexts, fitCard, wholeCards } from "./cards.ts";
import { createHash, randomUUID } from "node:crypto";
import { writeFile } from "node:fs/promises";
import { join } from "node:path";
import type { ResolvedBinding } from "./bindings.ts";
import { checkBindings, type CheckReason, type LoginProbe } from "./check.ts";
import {
  citationCountsOf,
  isStorableCitationUrl,
  judgeAppCitations,
  prepareAppCitations,
  storableCitationUrl,
  type CitationCounts,
} from "./citation-completeness.ts";
import {
  isQuestionBubble,
  sourcePaths,
  type AppContract,
  type ContractSource,
  type ContractStep,
  type SourceLinks,
  type SourcePath,
} from "./contract.ts";
import type { DeviceActual, DeviceInspector } from "./devices.ts";
import {
  DriverError,
  type DeviceDriver,
  type ExternalTabObservation,
  type DriverProvider,
  type Selector,
  type UiControl,
  type UiElement,
} from "./driver.ts";
import {
  fileEvidence,
  overallCitations,
  type AppRecord,
  type CitationLink,
  type CitationList,
  type EvidenceIssue,
  type EvidenceStore,
  type FileEvidence,
  type LedgerEntry,
  type LinkIssue,
} from "./evidence.ts";
import { AppChannelError, AppSetupError, type AppFailureCode } from "./failure.ts";
import {
  descendants,
  findNodes,
  isInside,
  isReadable,
  matchesSelector,
  mergeOverlap,
  parseHierarchy,
  type Bounds,
  type UiNode,
  layoutSignature,
  mergeWindows,
} from "./hierarchy.ts";
import {
  browserAddress,
  dismissExternalPrompt,
  type BrowserAddressRule,
} from "./browser-address.ts";
import { restoreLink } from "./links.ts";
import { decodeFootnoteScreen, footnoteCenters } from "./footnotes.ts";
import type { RateGate } from "./rate-gate.ts";
import type { ActiveRecording, RecordingOutcome, ScreenRecorder } from "./recorder.ts";
import { realSleep, timestampPair, type Sleep } from "./time.ts";
import type { AppReadOptions } from "./env.ts";

// One collection attempt on one binding, driven by the operator-reviewed contract (design §6):
//
//   pre-check -> answer ID -> recording -> App -> popups -> blockers -> new conversation
//   -> fill and read back -> ledger -> send -> wait for completion -> read answer and sources
//   -> screenshot and hierarchy -> stop recording -> record.json -> home screen
//
// Nothing is guessed: a required view that is missing is a contract change. Login and
// verification screens are only ever looked at. Every wait is a fixed poll interval; there is no
// input timing of any kind.
//
// The text sent is the approved question as it is (design §16.1); the Web channel's prefix is
// not used here. The answer is what makes a sample: its sources are read as far as the App lets
// them be read. A Doubao result also needs an address for each reported citation, and a task with
// a `citationRule` needs shown sources with enough usable addresses on every platform. The
// recording step does nothing when recording is switched off (design §16.3).

type Log = (line: Record<string, unknown>) => void;

export interface AttemptRequest {
  batchId: string;
  // Time the node received its lease, or the trial scheduler dispatched this question.
  assignedAt: Date;
  // The resident node holds this transport's foreground lock throughout the attempt.
  lockedSerial?: string;
  binding: ResolvedBinding;
  questionText: string;
  // Aborts when the run has been asked to stop and the grace period is over: the attempt then
  // ends as a failure with its record.
  signal: AbortSignal;
  // Soft stop. A local trial can interrupt link reading. A leased answer attempts every URL:
  // after sending, only the hard deadline or loss of the lease may interrupt that read.
  stopping?: AbortSignal;
  // Called once the question is counted as sent (ledger line written), right before the tap.
  onSent: () => void;
  // Control-plane mode (`serve`): the answer ID chosen before the attempt, so a restart can find
  // the attempt in the ledger, and the leased task the record belongs to.
  answerId?: string;
  task?: { taskId: string; leaseVersion: number };
  onSendIntent?: () => Promise<void>;
  onConfirmedSend?: (sentAt: string) => Promise<void>;
  // Leased Qwen only: a continuation belongs to the original task and sentAt.
  qwenFollowUp?: QwenFollowUp;
  // The answer mode the leased task names. The App is put in it and the mode is confirmed on
  // screen before the question is sent; an attempt that cannot confirm it fails
  // `answer_mode_unconfirmed` with nothing sent. Absent: the mode is not looked at or touched.
  answerMode?: AppAnswerMode;
  // The source requirement the leased task names. Absent: the rules as they were before it.
  citationRule?: AppCitationRule;
}
export interface AttemptOutcome {
  // null: the pre-check failed, so no attempt was made and no record exists.
  answerId: string | null;
  status: AppRecord["status"];
  failureCode: AppFailureCode | null;
  phase: AppRecord["phase"];
  evidenceIssue?: EvidenceIssue;
  // The fixed word of the check that gave `failureCode` (as in `app_attempt_failure_cause` and
  // `app_attempt_skipped`), never screen text. Absent where the class has no cause word.
  failureCause?: string;
  // Only where the sources did not meet the task's `citationRule`.
  citationCounts?: CitationCounts;
}
export type AttemptRunner = (request: AttemptRequest) => Promise<AttemptOutcome>;

export interface AdapterTimings {
  // Cold start: how long to wait for a readable hierarchy, and how often to look.
  readyTimeoutMs: number;
  readyPollMs: number;
  // Default wait of a contract step and of every required view.
  stepTimeoutMs: number;
  lookupPollMs: number;
  // Upper bound from the send tap to the completion marker.
  completionTimeoutMs: number;
  completionPollMs: number;
}
export const DEFAULT_TIMINGS: AdapterTimings = {
  readyTimeoutMs: 90_000,
  readyPollMs: 3_000,
  stepTimeoutMs: 10_000,
  lookupPollMs: 500,
  completionTimeoutMs: 300_000,
  completionPollMs: 3_000,
};

export interface AppAdapterOptions {
  store: Pick<
    EvidenceStore,
    | "recordDirectory"
    | "writeRecord"
    | "appendLedger"
    | "markBindingRateLimited"
    | "markPlatformUnavailable"
  >;
  gate?: RateGate;
  recorder: Pick<ScreenRecorder, "start"> & { readonly disabled?: true };
  features?: Readonly<AppReadOptions>;
  inspector: Pick<DeviceInspector, "inspectAll" | "installedAppVersion">;
  contracts: Pick<ContractSource, "verified">;
  drivers: Pick<DriverProvider, "open">;
  scriptRevision: string;
  timings?: Partial<AdapterTimings>;
  now?: () => Date;
  sleep?: Sleep;
  newAnswerId?: () => string;
  log?: Log;
}

// Checked in this order; the first visible one names the failure.
const BLOCKER_ORDER = [
  "emulator_rejected",
  "challenge_required",
  "login_required",
  "rate_limited",
] as const;
// Android's own "isn't responding" / "has stopped" dialog.
const SYSTEM_DIALOG_CLOSE: Selector = { id: "android:id/aerr_close" };
const SYSTEM_DIALOG_WAIT: Selector = { id: "android:id/aerr_wait" };
// While an App starts, the system dialog's "wait" is chosen at most this often before the App
// counts as crashed: on a loaded host a cold start regularly outlasts the system's patience and
// recovers on its own (stage-0 and stage-6 observations).
const STARTUP_WAIT_TAPS = 5;
const SNAPSHOT_ATTEMPTS = 3;
const REVEAL_ROUNDS = 10;
const CLIPBOARD_READS = 5;
// Swipes in a row that may leave the answer's hierarchy unchanged while scrolling back to the
// question before the list counts as stuck.
const ANSWER_UNMOVED_SWIPES = 8;
// Swipes in a row that must leave a source list unchanged before it counts as read to its end.
const SOURCE_LIST_END_SWIPES = 2;
// Closing a source panel with the back key: how often it is pressed at most, and how long each
// press is given to take effect before the screen is looked at again.
const PANEL_BACK_PRESSES = 3;
const PANEL_BACK_WAIT_MS = 2_000;
// Rows of a screen between source entry and source list that are opened when the contract does
// not say how many.
const VIA_ITEMS = 5;
// How long the views under Android's clipboard preview may take to come back after a copy.
const COPY_SETTLE_MS = 10_000;
// Reading the link of every source (contract `links`). The default budget covers one list;
// for required Doubao links it renews on each verified address. How long a title has to open
// (real device, Doubao 15.7.0: 0.55 to 0.65 s); how often the clipboard is read after a copy
// before it counts as unchanged.
const LINK_BUDGET_SECONDS = 180;
const PAGE_OPEN_MS = 5_000;
const LINK_CLIPBOARD_READS = 3;
// Back presses that may bring the App to the front again after a source or its share control
// took the screen to another package (design of task 11-24, §11.1).
const FOREIGN_BACK_PRESSES = 2;
const isWebLink = (text: string) => /^https?:\/\/\S+$/iu.test(text);

// `cause` names the check that failed: a fixed word for the logs, never text from a screen.
const changed = (cause: string) => new AppChannelError("app_contract_changed", undefined, cause);
// The answer mode a task names was not confirmed. Only ever thrown before the send intent.
const modeUnconfirmed = (cause: string) =>
  new AppChannelError("answer_mode_unconfirmed", "pre_send", cause);
const otherMode = (mode: AppAnswerMode): AppAnswerMode => (mode === "deep" ? "fast" : "deep");
// Log fields for a failed driver command: its name and the protocol error code, nothing else.
const driverDetail = (error: unknown) =>
  error instanceof DriverError
    ? { command: error.command ?? null, errorName: error.errorName ?? null }
    : error instanceof AppChannelError && error.numbers
      ? { numbers: error.numbers }
      : {};
const squash = (text: string) => text.replace(/\s+/gu, "");
// What a view says: its text, or its content description where it has no text (an App that
// draws its own screen describes its views instead of giving them text).
const shown = (view: { text: string; desc: string }) => view.text || view.desc;
const isHierarchyProblem = (error: unknown) =>
  error instanceof DriverError || (error instanceof Error && error.message === "hierarchy_invalid");

type Citation = AppRecord["citations"][number];
const sameCitation = (a: Citation, b: Citation) =>
  a.title === b.title && a.site === b.site && a.url === b.url;
// Why the links of an answer's sources were not all read: the time was up, a stop was
// requested, a page or the panel behind it did not come back, or the list stopped moving before
// every source had come on screen.
// `driver_error`: a driver command failed during the read; what was read by then is kept.
type LinkStop =
  | "time_budget"
  | "stop_requested"
  | "page_not_closed"
  | "list_not_moving"
  | "driver_error";
interface LinkRead {
  elapsedMs: number;
  stoppedBy?: LinkStop;
  // With `driver_error`: the failed command and its protocol error code, nothing else.
  driver?: ReturnType<typeof driverDetail>;
  // The read did not end on the source panel (a page that stayed, or a panel that did not come
  // back): what is on screen is left to the caller's clean-up, and nothing is pressed for it.
  leftOpen: boolean;
  // Diagnostics (design of task 11-24, §12.1): one entry per screen of the list, the last
  // `MAX_LINK_SCREENS` of them, and how many earlier ones were dropped.
  screens: LinkScreen[];
  screensDropped: number;
  // With `list_not_moving`: which of its three conditions held (diagnostics, §12.1).
  listStop?: ListStop;
}
type ListStop = "no_titles" | "unmoved" | "screen_limit";
// What one screen of the list gave while its links were read: counts and positions only, never a
// title, a link or other text. `all`: title views seen; `whole`: those the list does not cut;
// `at`: the position in the list (from 1) of the first whole one, null where the screen does not
// fit the list read before; `next`: the first source not yet handled when the screen was taken
// (from 1); `opened`: sources opened from it; `waited`: the wait for the clipboard preview was
// made on it.
interface LinkScreen {
  all: number;
  whole: number;
  at: number | null;
  next: number;
  opened: number;
  waited: boolean;
}
// Screens kept for the log line; the stop is at the end, so the earliest ones are dropped.
const MAX_LINK_SCREENS = 30;
// What the read of one source path gave. `issue` is the fixed cause word of a read that failed.
// `links` only where the path reads the link of every source.
interface Sources {
  citations: Citation[];
  searchQueries: string[] | null;
  queryAvailability?: AppQueryAvailability;
  partial?: boolean;
  status: CitationList["status"];
  issue?: string;
  links?: LinkRead;
  // Only for a task with a `citationRule`, of a list that was not read to its end: the number of
  // sources the App states. `interrupted`: rows were kept although the read ended on an error.
  stated?: number;
  interrupted?: true;
}

// The answer text views of one hierarchy export.
function answerWindow(
  root: UiNode,
  answer: Extract<AppContract["answer"], { method: "hierarchy" }>,
  sentText: string,
) {
  const containers = findNodes(root, answer.container);
  if (containers.length === 0) return undefined;
  if (containers.length > 1 && (answer.container.pick ?? "only") === "only")
    throw changed("answer_container_ambiguous");
  const container = answer.container.pick === "last" ? containers.at(-1)! : containers[0]!;
  const excluded = answer.exclude.flatMap((selector) => findNodes(container, selector));
  const question = squash(sentText);
  const texts: string[] = [];
  let firstBody: UiNode | undefined;
  let lastBody: UiNode | undefined;
  let sawQuestion = false;
  for (const node of descendants(container)) {
    // Everything from the end marker on belongs to what follows the answer.
    if (answer.end && matchesSelector(node, answer.end)) break;
    const text = node.text.trim();
    if (text === "") continue;
    // The bubble showing what was sent. Apps re-space mixed CJK/Latin text, so whitespace is
    // not compared. The sent text is the bare question and an answer may repeat it as a line of
    // its own, so a view is the bubble only if it also meets the contract's bubble conditions,
    // and only the first such view of an export is.
    if (!sawQuestion && squash(text) === question && isQuestionBubble(node, answer.question)) {
      sawQuestion = true;
      // Whatever the list shows above the sent question is not its answer.
      texts.length = 0;
      firstBody = lastBody = undefined;
      continue;
    }
    if (excluded.some((skip) => skip === node || isInside(node, skip))) continue;
    firstBody ??= node;
    lastBody = node;
    texts.push(text);
  }
  // Where the views sit is part of the signature: an answer held in one long text view keeps
  // the same views and texts while it scrolls, and would otherwise look as if it had not moved
  // (real device, Doubao 15.7.0).
  return {
    texts,
    sawQuestion,
    firstBody,
    lastBody,
    bounds: container.bounds,
    signature: layoutSignature(container),
  };
}

// The card views of one export of the open panel. In a list of equally tall cards, a card that
// is clearly less tall than the usual one is cut by an edge of the list and is left out.
function sourceCards(root: UiNode, contract: SourcePath): UiNode[] {
  const cards = cardNodes(root, contract.cards?.from);
  return contract.cards?.sameHeight ? wholeCards(cards) : cards;
}
// Sources of one export of the open panel. A site or URL belongs to a title only when both sit
// in the same item: the highest ancestor of the title that holds no other title.
function citationItems(root: UiNode, contract: SourcePath): Citation[] {
  return titleItems(root, contract).map(({ item }) => item);
}
// Keep the source and the exact title view or card that opened it together.
function titleItems(root: UiNode, contract: SourcePath): { node: UiNode; item: Citation }[] {
  if (contract.cards) {
    const cards = contract.cards;
    return sourceCards(root, contract).flatMap((node) => {
      const fields = fitCard(cardTexts(node, cards.from), cards);
      if (!fields) return [];
      const title = fields.title ?? null;
      const site = fields.site ?? null;
      const url = fields.url && isWebLink(fields.url) ? fields.url : null;
      return title || site || url ? [{ node, item: { title, site, url } }] : [];
    });
  }
  const titles = findNodes(root, contract.itemTitle!);
  const inItem = (title: UiNode, selector: Selector | undefined): string | null => {
    if (selector === undefined) return null;
    let scope = title.parent;
    while (
      titles.length > 1 &&
      scope?.parent &&
      titles.every((other) => other === title || !isInside(other, scope!.parent!))
    )
      scope = scope.parent;
    if (!scope || titles.some((other) => other !== title && isInside(other, scope))) return null;
    const field = findNodes(scope, selector)[0];
    return field ? shown(field).trim() || null : null;
  };
  return titles
    .map((title) => {
      const url = inItem(title, contract.itemUrl);
      return {
        node: title,
        item: {
          title: shown(title).trim() || null,
          site: inItem(title, contract.itemSite),
          // Only what is shown as a link; nothing is completed.
          url: url !== null && isWebLink(url) ? url : null,
        },
      };
    })
    .filter(({ item }) => item.title || item.site || item.url);
}
// Of the title views of one export, those that the list does not cut. A view that an edge of the
// list cuts is reported with the part that shows, so it is shorter than the others where it
// touches that edge; a tap on it can land on the edge (real device, Doubao 15.7.0: a tap on a
// row at the bottom of the half-open panel opened nothing). Its source is opened from a later
// screen. The edge is that of the nearest view holding every title; without one, nothing is
// left out.
function uncutTitles<T extends { node: UiNode }>(titles: readonly T[]): T[] {
  const nodes = titles.map((title) => title.node);
  let list: UiNode | null = nodes[0]?.parent ?? null;
  while (list && !nodes.every((node) => isInside(node, list!))) list = list.parent;
  const edge = list?.bounds;
  const height = (node: UiNode) => (node.bounds ? node.bounds.bottom - node.bounds.top : 0);
  if (!edge || titles.length < 2) return [...titles];
  const tallest = Math.max(...nodes.map(height));
  return titles.filter(
    ({ node }) =>
      !node.bounds ||
      height(node) >= tallest ||
      (node.bounds.top > edge.top && node.bounds.bottom < edge.bottom),
  );
}
// Where the sources of one screen sit in the list read before: the position of the first, at
// or after `from` where the screen is found there, else the first position it is found at.
function alignWindow(
  items: readonly Citation[],
  window: readonly Citation[],
  from: number,
): number | undefined {
  if (window.length === 0) return undefined;
  const fits = (offset: number) =>
    window.every((item, index) => sameCitation(item, items[offset + index]!));
  for (const start of from > 0 ? [from, 0] : [0])
    for (let offset = start; offset + window.length <= items.length; offset += 1)
      if (fits(offset)) return offset;
  return undefined;
}
function searchQueries(root: UiNode, contract: SourcePath): string[] | null {
  const rule = contract.searchQueries;
  if (!rule) return null;
  if (rule.emptyMarker && findNodes(root, rule.emptyMarker).length) return [];
  let nodes: UiNode[];
  if (rule.selector) {
    nodes = findNodes(root, rule.selector).filter(
      (node) => !rule.exclude?.some((selector) => matchesSelector(node, selector)),
    );
  } else {
    const all = [...descendants(root)];
    const anchor = all.findIndex((item) => matchesSelector(item, rule.after!));
    const next =
      anchor < 0 ? undefined : all.slice(anchor + 1).find((item) => item.text.trim() !== "");
    if (
      !next ||
      (contract.itemTitle && matchesSelector(next, contract.itemTitle)) ||
      rule.exclude?.some((selector) => matchesSelector(next, selector))
    )
      return null;
    nodes = [next];
  }
  const useDescription =
    rule.selector &&
    (rule.selector.desc !== undefined ||
      rule.selector.descContains !== undefined ||
      rule.selector.descMatches !== undefined);
  const capture = rule.capture ? new RegExp(rule.capture, "su") : undefined;
  const values = nodes.flatMap((node) => {
    const line = (useDescription ? node.desc : shown(node)).trim();
    const value = capture ? capture.exec(line)?.[1] : line;
    return value === undefined ? [] : [value];
  });
  // A matched empty field is observable, a missing field or a changed row format is not.
  if (!values.length) return null;
  return values
    .flatMap((value) => (rule.separator ? value.split(rule.separator) : [value]))
    .map((part) => part.trim())
    .filter(Boolean);
}

function combinedAvailability(
  states: readonly (AppQueryAvailability | undefined)[],
): AppQueryAvailability {
  if (states.includes("available")) return "available";
  if (states.includes("unreadable")) return "unreadable";
  return states.length > 0 && states.every((state) => state === "empty") ? "empty" : "unknown";
}

function unionBounds(nodes: readonly UiNode[]): Bounds | undefined {
  const boxes = nodes.flatMap((node) => (node.bounds ? [node.bounds] : []));
  if (boxes.length === 0) return undefined;
  return {
    left: Math.min(...boxes.map((box) => box.left)),
    top: Math.min(...boxes.map((box) => box.top)),
    right: Math.max(...boxes.map((box) => box.right)),
    bottom: Math.max(...boxes.map((box) => box.bottom)),
  };
}

// The contract applied to one driver session.
class Screen {
  longScreenshot?: LongScreenshot;
  readonly wenxin?: WenxinReader;
  searchPages?: string[];
  searchPageDetails?: AppRecord["searchPageDetails"];
  private observedBlocker?: AppChannelError;
  private lastBackAt = -Infinity;
  // The screen between source entry and source list showed a row that leads to sources.
  private sourceRowSeen = false;
  // Independent evidence from the current path, retained if its source list later fails.
  observedQueries: string[] | null = null;
  // Of the leased task; without one nothing below is recorded or decided differently.
  citationRule?: AppCitationRule;
  statedSources?: number;
  private queryStates: AppQueryAvailability[] = [];

  get observedAvailability(): AppQueryAvailability {
    return this.observedQueries?.length ? "available" : combinedAvailability(this.queryStates);
  }
  private rememberQueries(queries: string[] | null, unique: boolean): void {
    if (queries === null || (queries.length === 0 && this.observedQueries?.length)) return;
    const prior = this.observedQueries ?? [];
    this.observedQueries = unique ? [...new Set([...prior, ...queries])] : queries;
  }
  // The screen between source entry and source list was opened. The way back from it and from
  // its lists is the back key, pressed once per screen when all goes well; a press too many
  // lands on the conversation and leaves it, with nothing left on screen that a source read
  // could still see. The caller therefore asks for the end of the answer afterwards.
  sourceStepsOpened = false;
  // Reading links ended away from a source panel (a source's page that stayed, or a panel that
  // did not come back) and was left by the clean-up: as after a screen in between, the caller
  // asks for the end of the answer afterwards.
  linkPageLeftOpen = false;
  // What the clipboard held after the last link was copied, where links were read: a copy of the
  // answer that gives this text did nothing.
  lastLink: string | undefined;
  // A delayed clipboard write may outlive its source panel, including into the next source list.
  private sourceCopyUnconfirmed = false;
  private sourceTabUnclosed = false;
  // The attempt's record directory, once it exists: where the screen at a stop of the link read
  // is kept (design of task 11-24, §12.2). Set by the attempt, not by the contract.
  recordDirectory: string | undefined;
  // That screen and hierarchy, taken at the first such stop of the attempt.
  linkStop: AppRecord["linkStop"];

  constructor(
    public driver: DeviceDriver,
    readonly contract: AppContract,
    private readonly timings: AdapterTimings,
    private readonly now: () => Date,
    private readonly sleep: Sleep,
    private readonly signal?: AbortSignal,
    // Link-read cancellation (soft stop for trials, hard stop for leased work).
    private readonly stopping?: AbortSignal,
    private readonly features: Readonly<AppReadOptions> = {},
  ) {
    if (contract.answer.method === "wenxin")
      this.wenxin = new WenxinReader(
        this,
        contract.answer,
        contract.newConversation.emptyMarker!,
        timings.lookupPollMs,
        contract.completion.marker,
      );
  }

  // A wait between two looks at the screen. An aborted run ends the attempt as a failure.
  async pause(ms: number): Promise<void> {
    if (this.signal?.aborted) throw new AppChannelError("collection_timeout");
    if (this.driver.sessionInvalid)
      throw new DriverError("command_failed", undefined, "invalid session id");
    await this.sleep(ms, this.signal);
    if (this.signal?.aborted) throw new AppChannelError("collection_timeout");
  }
  async visible(selector: Selector): Promise<boolean> {
    if (this.features.targetedReads && this.driver.exists) return this.driver.exists(selector);
    return (await this.driver.find(selector)).length > 0;
  }
  // Which of several visible matches a step acts on. Without an explicit `pick` more than one
  // match is a contract change.
  private pick<T>(elements: T[], selector: Selector): T {
    if (selector.pick === "first") return elements[0]!;
    if (selector.pick === "last") return elements.at(-1)!;
    if (elements.length > 1) throw changed("selector_ambiguous");
    return elements[0]!;
  }
  // More matches than the one view a selector names get the same time as a view that is not
  // there yet: a screen that is still changing shows what goes and what comes side by side for
  // a moment (real device, design §16.8: the hint above a composer was still there when the
  // send icon had come). Only matches that stay are a contract change. Nothing is picked from
  // them meanwhile.
  private async pollMatches<T>(
    selector: Selector,
    timeoutMs: number,
    read: () => Promise<T[]>,
  ): Promise<T | undefined> {
    const deadline = this.now().getTime() + timeoutMs;
    for (;;) {
      const elements = await read();
      const expired = this.now().getTime() >= deadline;
      const several = elements.length > 1 && (selector.pick ?? "only") === "only";
      if (elements.length > 0 && (!several || expired)) return this.pick(elements, selector);
      if (expired) return undefined;
      await this.pause(this.timings.lookupPollMs);
    }
  }
  async waitFor(selector: Selector, timeoutMs: number): Promise<UiElement | undefined> {
    return this.pollMatches(selector, timeoutMs, () => this.driver.find(selector));
  }
  private async waitForControl(
    selector: Selector,
    timeoutMs: number,
    observed?: UiNode,
  ): Promise<UiControl | undefined> {
    return this.pollMatches(selector, timeoutMs, async () => {
      if (!this.features.targetedReads) return this.driver.find(selector);
      if (observed && this.driver.inSnapshot && !selector.textMatches && !selector.descMatches) {
        const elements = this.driver.inSnapshot(observed, selector);
        observed = undefined;
        return elements;
      }
      return this.driver.findControls
        ? this.driver.findControls(selector)
        : this.driver.find(selector);
    });
  }
  async waitGone(selector: Selector, timeoutMs: number): Promise<boolean> {
    const deadline = this.now().getTime() + timeoutMs;
    for (;;) {
      if (!(await this.visible(selector))) return true;
      if (this.now().getTime() >= deadline) return false;
      await this.pause(this.timings.lookupPollMs);
    }
  }
  // A view the contract says must be there. Before calling its absence a contract change, the
  // screen is checked for a state with its own class (crash, blocker) and for a declared popup.
  async require(selector: Selector, timeoutMs = this.timings.stepTimeoutMs): Promise<UiElement> {
    return this.requireMatch(() => this.waitFor(selector, timeoutMs));
  }
  async requireControl(
    selector: Selector,
    timeoutMs = this.timings.stepTimeoutMs,
  ): Promise<UiControl> {
    return this.requireMatch(() => this.waitForControl(selector, timeoutMs));
  }
  private async requireMatch<T>(lookup: () => Promise<T | undefined>): Promise<T> {
    let element = await lookup();
    if (!element) {
      await this.assertHealthy();
      if (await this.dismissPopups()) element = await lookup();
    }
    if (!element) throw changed("required_view_missing");
    return element;
  }

  async requireEmptyMarker(primary: Selector, alternate?: Selector): Promise<void> {
    if (!alternate) {
      await this.requireControl(primary);
      return;
    }
    await this.requireMatch(async () => {
      const deadline = this.now().getTime() + this.timings.stepTimeoutMs;
      for (;;) {
        const marker =
          (await this.waitForControl(primary, 0)) ?? (await this.waitForControl(alternate, 0));
        if (marker || this.now().getTime() >= deadline) return marker;
        await this.pause(this.timings.lookupPollMs);
      }
    });
  }

  async openLoginMarker(): Promise<void> {
    const { loggedIn, answer } = this.contract;
    if (answer.method !== "wenxin") return this.runSteps(loggedIn.open);
    // The header can have either two or three buttons. Do not let a vanished
    // drawer icon turn a first-match selector into a tap on a composer control.
    const step = loggedIn.open[0];
    if (!step || !("tap" in step)) throw changed("wenxin_drawer");
    if (step.unless && (await this.visible(step.unless))) return;
    await this.wenxin!.verifyChatSurface();
    const drawer = await this.require(step.tap);
    const b = drawer.bounds;
    if (
      !b ||
      b.left < 0 ||
      b.top < 0 ||
      b.left >= b.right ||
      b.top >= b.bottom ||
      b.right > answer.width / 4 ||
      b.bottom > answer.height / 5
    )
      throw changed("wenxin_drawer");
    await this.assertHealthy();
    await this.driver.tap(drawer);
  }

  async runSteps(steps: readonly ContractStep[]): Promise<void> {
    for (const step of steps) {
      if ("tap" in step) {
        if (step.unless && (await this.visible(step.unless))) continue;
        if (step.optional) {
          const element = await this.waitForControl(step.tap, step.timeoutMs ?? 0);
          if (element) await this.driver.tap(element);
        } else await this.driver.tap(await this.requireControl(step.tap, step.timeoutMs));
      } else if ("waitFor" in step) await this.requireControl(step.waitFor, step.timeoutMs);
      else if ("swipe" in step) await this.driver.swipe(step.swipe, step.count);
      else {
        if (this.features.earlyBackReturn) {
          await this.waitForBackInterval();
          await this.assertHealthy();
        }
        await this.driver.back();
        if (this.features.earlyBackReturn) this.lastBackAt = this.now().getTime();
      }
    }
  }

  // Puts the App in the answer mode a task names and waits for that mode's marker. The switch
  // itself is only what the contract's `ensure` steps say: a control they name that is missing
  // is a contract change like any other. A marker that does not show is first checked against a
  // crash, a blocker and a declared popup, which keep their own class.
  async ensureAnswerMode(mode: AppAnswerMode): Promise<void> {
    const declared = this.contract.answerModes?.[mode];
    if (!declared) throw modeUnconfirmed("answer_modes_undeclared");
    await this.runSteps(declared.ensure);
    const lookup = () => this.waitFor(declared.confirm, this.timings.stepTimeoutMs);
    let marker = await lookup();
    if (!marker) {
      await this.assertHealthy();
      if (await this.dismissPopups()) marker = await lookup();
    }
    if (!marker) throw modeUnconfirmed("answer_mode_marker_missing");
  }
  // The last look before the send: the marker of the mode that was not asked for must not be on
  // screen. Typing can hide a mode's own marker, so its absence alone is not held against the
  // attempt; the other mode's marker says that the App is not in the mode asked for.
  async assertAnswerModeHeld(mode: AppAnswerMode): Promise<void> {
    const other = this.contract.answerModes?.[otherMode(mode)];
    if (!other) throw modeUnconfirmed("answer_modes_undeclared");
    if (await this.visible(other.confirm)) throw modeUnconfirmed("answer_mode_other_visible");
  }

  // One parsed hierarchy export. An empty or failing export is retried a bounded number of times.
  async snapshot(): Promise<UiNode> {
    let failure: unknown;
    for (let attempt = 1; attempt <= SNAPSHOT_ATTEMPTS; attempt += 1) {
      try {
        const root = parseHierarchy(await this.driver.hierarchy());
        if (isReadable(root)) return root;
        failure = undefined;
      } catch (error) {
        if (!isHierarchyProblem(error)) throw error;
        failure = error;
      }
      if (attempt < SNAPSHOT_ATTEMPTS) await this.pause(this.timings.lookupPollMs);
    }
    throw failure instanceof DriverError ? failure : changed("hierarchy_unreadable");
  }
  // After (re)starting an App its hierarchy can stay empty or time out for a while.
  async waitReadable(): Promise<void> {
    const deadline = this.now().getTime() + this.timings.readyTimeoutMs;
    for (;;) {
      let failure: unknown;
      try {
        if (isReadable(parseHierarchy(await this.driver.hierarchy()))) return;
      } catch (error) {
        if (!isHierarchyProblem(error)) throw error;
        failure = error;
      }
      if (this.now().getTime() >= deadline) {
        await this.assertHealthy();
        throw failure instanceof DriverError ? failure : changed("hierarchy_unreadable");
      }
      await this.pause(this.timings.readyPollMs);
    }
  }

  // The system "isn't responding" / "has stopped" dialog; `close` is its close button if shown.
  async systemDialog(): Promise<{ close?: UiControl; wait?: UiControl } | undefined> {
    const controls = (selector: Selector) =>
      this.features.targetedReads && this.driver.findControls
        ? this.driver.findControls(selector)
        : this.driver.find(selector);
    const close = (await controls(SYSTEM_DIALOG_CLOSE))[0];
    const wait = (await controls(SYSTEM_DIALOG_WAIT))[0];
    return close || wait ? { close, wait } : undefined;
  }
  private async guardPresence(): Promise<boolean | undefined> {
    if (!this.features.targetedReads || !this.driver.anyPresent) return;
    return this.driver.anyPresent([
      SYSTEM_DIALOG_CLOSE,
      SYSTEM_DIALOG_WAIT,
      ...BLOCKER_ORDER.flatMap((code) => this.contract.blockers[code]),
    ]);
  }
  private async assertNoBlocker(groupHit: boolean | undefined): Promise<void> {
    for (const code of BLOCKER_ORDER)
      for (const marker of this.contract.blockers[code])
        if (await this.visible(marker)) {
          this.observedBlocker = new AppChannelError(code, undefined, "blocker_marker");
          throw this.observedBlocker;
        }
    // The union saw a blocker or system dialog, but it changed during classification.
    if (groupHit) throw changed("guard_changed");
  }
  // Throws the class of whatever stops the attempt: a crashed or unresponsive App, another
  // package in front, or a declared blocker. Visibility only.
  async assertHealthy(): Promise<void> {
    const guard = await this.guardPresence();
    if (guard !== false && (await this.systemDialog()))
      throw new AppChannelError("app_crashed", undefined, "system_dialog");
    const foreground = await this.driver.foregroundPackage();
    if (foreground !== null && foreground !== this.contract.package)
      throw new AppChannelError("app_crashed", undefined, "foreground_other");
    if (guard !== false) await this.assertNoBlocker(guard);
  }
  // Closes the popups the contract declares. Returns whether one was closed.
  async dismissPopups(): Promise<boolean> {
    let dismissed = false;
    for (const popup of this.contract.popups) {
      if ("back" in popup.dismiss) {
        // A reviewed first-use overlay, not a generic fallback for an unknown screen.
        if (!(await this.waitFor(popup.marker, 0))) continue;
        await this.assertHealthy();
        if ((await this.driver.foregroundPackage()) !== this.contract.package)
          throw changed("popup_foreground_changed");
        await this.driver.back();
        if ((await this.driver.foregroundPackage()) !== this.contract.package)
          throw changed("popup_foreground_changed");
      } else {
        if (!(await this.visible(popup.marker))) continue;
        const dismiss = await this.waitFor(popup.dismiss, 0);
        if (!dismiss) throw changed("popup_dismiss_missing");
        await this.assertHealthy();
        await this.driver.tap(dismiss);
      }
      if (!(await this.waitGone(popup.marker, this.timings.stepTimeoutMs)))
        throw changed("popup_not_dismissed");
      dismissed = true;
    }
    return dismissed;
  }

  // Until the App is in front, the launcher's hierarchy would pass as readable and the health
  // check would call a slow cold start a crash. A "not responding" dialog during the start is
  // answered with "wait" a bounded number of times; a dialog without that choice, or one still
  // showing when the time is up, is a crash and is left on screen for the failure evidence.
  private async waitForeground(): Promise<void> {
    const deadline = this.now().getTime() + this.timings.readyTimeoutMs;
    let waits = 0;
    for (;;) {
      const dialog = await this.systemDialog();
      const expired = this.now().getTime() >= deadline;
      if (dialog) {
        if (!dialog.wait || waits >= STARTUP_WAIT_TAPS || expired)
          throw new AppChannelError("app_crashed", undefined, "system_dialog");
        waits += 1;
        await this.driver.tap(dialog.wait);
      } else if ((await this.driver.foregroundPackage()) === this.contract.package) return;
      else if (expired) throw new AppChannelError("app_crashed", undefined, "startup_timeout");
      await this.pause(this.timings.readyPollMs);
    }
  }

  // Brings the App up and waits until it can be looked at, before anything is recorded. A cold
  // start while the guest's software video encoder is already running saturates the emulator,
  // and Android then reports the App as not responding (real devices: Kimi, Yuanbao and Doubao
  // right after a device start). The recording begins once the App is up; it still covers
  // everything from before the question is typed.
  async warmUp(): Promise<void> {
    await this.driver.activateApp(this.contract.package);
    await this.waitForeground();
    await this.waitReadable();
  }

  async open(alreadyWarm = false): Promise<void> {
    if (!alreadyWarm) await this.warmUp();
    else if (this.contract.popups.length) await this.assertHealthy();
    await this.dismissPopups();
    await this.assertHealthy();
  }

  // A Kimi history drawer survives HOME. Match both navigation controls on
  // the same screen; never press Back on an arbitrary web page or conversation.
  async restoreKimiDrawer(): Promise<void> {
    if (this.contract.platformCode !== "kimi") return;
    const drawer = async () => {
      const nodes = [...descendants(await this.snapshot())];
      return (
        !nodes.some(
          (n) =>
            n.className === "android.webkit.WebView" || n.className === "android.widget.EditText",
        ) &&
        nodes.filter(
          (n) =>
            n.packageName === this.contract.package &&
            n.className === "android.widget.Button" &&
            n.desc === "消息中心" &&
            n.clickable,
        ).length === 1 &&
        nodes.filter(
          (n) =>
            n.packageName === this.contract.package &&
            n.className === "android.widget.TextView" &&
            n.text === "搜索",
        ).length === 1
      );
    };
    if (!(await drawer())) return;
    await this.assertHealthy();
    if (!(await drawer()) || (await this.driver.foregroundPackage()) !== this.contract.package)
      throw changed("required_view_missing");
    await this.driver.back();
    if (
      !(await this.waitGone(
        { className: "android.widget.Button", desc: "消息中心" },
        this.timings.stepTimeoutMs,
      ))
    )
      throw changed("required_view_missing");
    await this.assertHealthy();
  }

  // HOME can leave the previous citation reader open. Restore only before a fresh ask.
  async restoreSources(): Promise<void> {
    const rule = this.contract.newConversation.restoreSources;
    const yuanbao = this.contract.platformCode === "tencent_yuanbao";
    if (!rule && !yuanbao) return;
    const guard = async () => {
      await this.assertHealthy();
      if ((await this.driver.foregroundPackage()) !== this.contract.package)
        throw changed("source_foreground_changed");
    };
    const orphan = async () => {
      if (!rule?.orphanTitleSha256) return false;
      const nodes = [...descendants(await this.snapshot())];
      const labelled = nodes.filter((n) => n.text || n.desc);
      const page = labelled[0];
      return (
        labelled.length === 1 &&
        !!page &&
        !page.desc &&
        !page.clickable &&
        page.className === "android.webkit.WebView" &&
        page.parent?.className === page.className &&
        page.packageName === this.contract.package &&
        page.children.length === 0 &&
        !nodes.some((n) => n.clickable || n.className === "android.widget.EditText") &&
        createHash("sha256").update(page.text).digest("hex") === rule.orphanTitleSha256
      );
    };
    for (const path of sourcePaths(this.contract)) {
      const links = path.links;
      // Yuanbao's reviewed reader uses Tencent's WebView, not the Android class.
      const tencentReader =
        yuanbao && links?.page.className === "com.tencent.tbs.core.webkit.WebView";
      const reader = async () =>
        !!links &&
        (await this.visible(links.page)) &&
        (tencentReader || (await this.visible({ className: "android.webkit.WebView" })));
      const page = await reader();
      if (links && (page || ("back" in links.close && (await orphan())))) {
        await guard();
        if ("back" in links.close) {
          if (!(page ? await reader() : await orphan())) throw changed("source_page_changed");
          await this.driver.back();
        } else {
          const close = await this.require({ ...links.close, pick: "only" }, 0);
          await guard();
          if (!(await reader())) throw changed("source_page_changed");
          await this.driver.tap(close);
        }
        if (!(await this.waitGone(links.page, this.timings.stepTimeoutMs)))
          throw changed("source_page_still_open");
        await this.waitFor({ ...path.panel, pick: "first" }, this.timings.stepTimeoutMs);
        await guard();
        if (await orphan()) throw changed("source_page_still_open");
      }
      // HOME can also leave just the list, with the conversation still visible underneath.
      if (!(await this.visible(path.panel))) continue;
      const presses = "back" in path.close ? PANEL_BACK_PRESSES : 1;
      for (let n = 0; n < presses; n++) {
        await guard();
        if (links && (await this.visible(links.page))) throw changed("source_page_still_open");
        if (!(await this.visible(path.panel))) break;
        if ("back" in path.close) await this.driver.back();
        else await this.driver.tap(await this.require({ ...path.close, pick: "only" }, 0));
        if (
          await this.waitGone(
            path.panel,
            n + 1 === presses ? this.timings.stepTimeoutMs : PANEL_BACK_WAIT_MS,
          )
        )
          break;
      }
      await guard();
      if (await this.visible(path.panel)) throw changed("source_panel_still_open");
      if ((await reader()) || (await orphan())) throw changed("source_page_still_open");
    }
  }

  qwenTurn?: QwenTurn;

  // Polls with targeted lookups until the completion marker shows. From then on every poll also
  // exports the hierarchy once, to see whether the screen still changes. For most Apps that is
  // two exports at the very end; an App that shows its marker mid-answer is exported once per
  // poll interval for the rest of the answer.
  async waitForCompletion(allowBusy: boolean, sentText: string): Promise<"busy" | "complete"> {
    const { reveal, generating, notices = [] } = this.contract.completion;
    const deadline = this.now().getTime() + this.timings.completionTimeoutMs;
    // The marker alone is not proof: some Apps show their answer controls while the answer is
    // still being written (real device, Yuanbao 2.92.0: the copy control was there mid-answer).
    // The screen must also be the same on two looks one poll apart.
    let settled: string | undefined;
    let busyLastPoll = false;
    for (;;) {
      await this.assertHealthy();
      // A notice in place of the answer can end the wait before the deadline. Only
      // here, after the question was sent: the same words in an older conversation say nothing
      // about this one. A declined question is an ordinary timeout for the control plane, so
      // another device may ask it; the cause tells it apart in the log.
      // Kimi 3.2 shows this account limit instead of an answer, with no action
      // row. Do not wait five minutes or retry a quota as a generic timeout.
      const quota = "额度已用尽 去升级";
      if (
        this.contract.platformCode === "kimi" &&
        sentText.trim() !== quota &&
        (await this.visible({ className: "android.widget.TextView", text: quota })) &&
        !(await this.visible(this.contract.completion.marker))
      ) {
        const nodes = [...descendants(await this.snapshot())];
        const question = nodes.findIndex(
          (n) => n.packageName === this.contract.package && squash(n.text) === squash(sentText),
        );
        if (
          question >= 0 &&
          !nodes.some((n) => n.className === "android.webkit.WebView") &&
          nodes
            .slice(question + 1)
            .find((n) => n.packageName === this.contract.package && n.text.trim())?.text === quota
        )
          throw new AppChannelError("rate_limited", "post_send", "notice_rate_limited");
      }
      let busy = false;
      for (const notice of notices) {
        // A previous turn's decline stays visible. Account limits are always global.
        if (this.qwenTurn && notice.as === "declined") continue;
        if (!(await this.visible(notice.marker))) continue;
        if (notice.as === "rate_limited")
          throw new AppChannelError("rate_limited", undefined, "notice_rate_limited");
        if (!allowBusy || !isQwenBusyNotice(notice.marker.text))
          throw new AppChannelError("collection_timeout", undefined, "platform_declined");
        busy = true;
      }
      // Only pay for turn tracking on the original question if a busy notice appeared.
      // An old bubble, a streaming placeholder or one transient poll cannot authorize a send.
      if (busy) this.qwenTurn = new QwenTurn(sentText);
      else await this.runSteps(reveal);
      const stillGenerating = generating !== undefined && (await this.visible(generating));
      const root = this.qwenTurn ? await this.snapshot() : undefined;
      const turn = root && this.qwenTurn?.inspect(root, this.contract);
      if (turn === "declined")
        throw new AppChannelError("collection_timeout", undefined, "platform_declined");
      const busyNow = turn === "busy" && !stillGenerating;
      if (busyNow && busyLastPoll) return "busy";
      busyLastPoll = busyNow;
      if (
        !stillGenerating &&
        (turn === undefined || turn === "complete") &&
        (await this.endVisible(undefined, root))
      ) {
        const layout = this.wenxin
          ? await this.wenxin.observe()
          : layoutSignature(root ?? (await this.snapshot()));
        if (layout !== undefined && layout === settled) return "complete";
        settled = layout;
      } else settled = undefined;
      await this.dismissPopups();
      if (this.now().getTime() >= deadline)
        throw new AppChannelError("collection_timeout", undefined, "completion_deadline");
      await this.pause(this.timings.completionPollMs);
    }
  }
  // Qwen can export the action row while it is still behind the composer.
  async endVisible(timeoutMs?: number, root?: UiNode): Promise<boolean> {
    const { marker, awayFromEnd } = this.contract.completion;
    const found =
      timeoutMs === undefined
        ? await this.visible(marker)
        : await this.waitFor(this.qwenTurn ? { ...marker, pick: "last" } : marker, timeoutMs);
    if (!found || (awayFromEnd && (await this.visible(awayFromEnd)))) return false;
    return (
      !this.qwenTurn ||
      this.qwenTurn.inspect(root ?? (await this.snapshot()), this.contract) === "complete"
    );
  }
  // Brings the end of the answer back on screen after reading scrolled away from it.
  async revealEnd(): Promise<boolean> {
    const { reveal } = this.contract.completion;
    for (let round = 0; round < REVEAL_ROUNDS; round += 1) {
      if (await this.endVisible()) return true;
      if (reveal.length === 0) return false;
      await this.runSteps(reveal);
    }
    return this.endVisible();
  }

  // After the App's copy control is used, Android shows its clipboard preview over the lower
  // part of the screen for a few seconds and the automation framework no longer sees the views
  // under it (real device, DeepSeek: the source entry was "not there" right after a copy). Wait
  // until the control is visible again; if it stays hidden the caller's own checks decide.
  async settleAfterCopy(): Promise<void> {
    const answer = this.contract.answer;
    if (answer.method === "copy")
      await this.waitFor(
        this.qwenTurn ? { ...answer.copy, pick: "last" } : answer.copy,
        COPY_SETTLE_MS,
      );
  }

  async readAnswer(
    sentText: string,
    lastCopy?: string,
  ): Promise<{ text: string; snapshots: UiNode[] }> {
    const answer = this.contract.answer;
    if (answer.method !== "hierarchy") {
      if (this.wenxin) {
        this.searchPages = await this.wenxin.searchPages();
        this.sourceRowSeen = this.searchPages.length > 0;
        this.searchPageDetails = this.searchPages.map((title, index) => ({
          title,
          position: index + 1,
          url: null,
          urlStatus: "missing",
          method: null,
        }));
        if (!(await this.endVisible(this.timings.stepTimeoutMs)))
          throw changed("answer_end_not_visible");
      }
      // A delayed copy or a covered button can leave an unrelated value on the clipboard,
      // even on the first attempt in a fresh process.
      const baseline =
        this.wenxin ||
        this.contract.platformCode === "tencent_yuanbao" ||
        this.contract.platformCode === "qwen"
          ? (await this.driver.readClipboard()).trim()
          : undefined;
      if (answer.method === "wenxin") await this.wenxin!.copy();
      else {
        if (this.qwenTurn && !(await this.endVisible())) throw changed("answer_end_not_visible");
        await this.driver.tap(
          await this.require(this.qwenTurn ? { ...answer.copy, pick: "last" } : answer.copy),
        );
      }
      for (let read = 1; ; read += 1) {
        const text = (await this.driver.readClipboard()).trim();
        const stale = text === baseline || text === lastCopy || text === this.lastLink;
        if (text && !stale) {
          if (this.wenxin) {
            await this.pause(this.timings.lookupPollMs);
            await this.assertHealthy();
            if (isWebLink(text) || (await this.driver.readClipboard()).trim() !== text)
              throw changed("wenxin_clipboard_unstable");
          }
          return { text, snapshots: [] };
        }
        if (read >= CLIPBOARD_READS) {
          if (text) throw changed("clipboard_unchanged");
          return { text, snapshots: [] };
        }
        await this.pause(this.timings.lookupPollMs);
      }
    }
    const first = await this.snapshot();
    const snapshots = [first];
    let window = answerWindow(first, answer, sentText);
    if (!window) throw changed("answer_container_missing");
    let texts = window.texts;
    if (answer.stitch && !window.sawQuestion) {
      // Scroll back until the sent question shows: only then is the start of the answer known.
      // A list that stops moving before that, or needs more swipes than allowed, is never read
      // as a shortened answer.
      let reachedStart = false;
      let unmoved = 0;
      for (let swipe = 0; swipe < (answer.maxSwipes ?? 20) && !reachedStart; swipe += 1) {
        await this.driver.swipe("down", 1, window.bounds ?? undefined);
        const root = await this.snapshot();
        snapshots.push(root);
        const earlier = answerWindow(root, answer, sentText);
        if (!earlier) throw changed("answer_container_missing");
        // An unchanged hierarchy is not proof that the list did not move: an answer held in one
        // text view taller than the screen reports the same clipped bounds and the same text
        // wherever it is scrolled (real device, Doubao 15.7.0). Only several unchanged swipes in
        // a row count as a list that no longer moves.
        // Doubao exposes the complete text of a long answer in one clipped TextView.
        // Swiping through its middle need not change any text or bounds. Keep seeking
        // the actual question bubble up to the contract's swipe limit in this case.
        const singleDoubaoText =
          this.contract.platformCode === "doubao" && earlier.texts.length === 1;
        if (!earlier.sawQuestion && !singleDoubaoText && earlier.signature === window.signature) {
          unmoved += 1;
          if (unmoved >= ANSWER_UNMOVED_SWIPES) throw changed("answer_list_not_moving");
        } else unmoved = 0;
        texts = mergeOverlap(earlier.texts, texts);
        window = earlier;
        reachedStart = earlier.sawQuestion;
      }
      if (!reachedStart) throw changed("answer_start_not_reached");
    }
    return { text: texts.join("\n").trim(), snapshots };
  }
  // What can be read of an answer that did not complete. Never throws.
  async partialAnswer(sentText: string): Promise<string | null> {
    const answer = this.contract.answer;
    if (answer.method !== "hierarchy") return null;
    try {
      const window = answerWindow(await this.snapshot(), answer, sentText);
      return window?.texts.join("\n").trim() || null;
    } catch {
      return null;
    }
  }

  private async citationEntry(
    contract: SourcePath,
    sentText: string,
  ): Promise<UiElement | undefined> {
    if (!contract.entryAfterQuestion) return this.waitFor(contract.entry, 0);
    const root = await this.snapshot();
    const questions = [...descendants(root)].filter(
      (node) => node.text === sentText && node.parent?.clickable,
    );
    if (questions.length !== 1) return undefined;
    const bubble = questions[0]!.parent!;
    const messages = bubble.parent?.children ?? [];
    const answer = messages[messages.indexOf(bubble) + 1];
    if (!answer || answer.clickable || answer.children.length < 2) return undefined;
    const summary = answer.children[0];
    if (!summary?.clickable || summary.children.length !== 1) return undefined;
    const title = summary.children[0]!;
    if (!title.text.trim() || !matchesSelector(title, contract.entry)) return undefined;
    return this.waitFor({ ...contract.entry, text: title.text }, 0);
  }

  // Reads one source path of the contract, from looking for its entry to leaving its screens.
  // Throws when there is a source entry but its list cannot be read whole; the caller decides
  // what that means for the attempt.
  async readCitations(
    contract: SourcePath,
    sentText: string,
    sheetRows: Citation[] = [],
    answerSnapshots: readonly UiNode[] = [],
  ): Promise<Sources> {
    this.statedSources = undefined;
    if (this.sourceTabUnclosed) throw changed("source_tab_not_closed");
    this.observedQueries = null;
    this.queryStates = [];
    const none = { citations: [], searchQueries: null };
    let entry = await this.citationEntry(contract, sentText);
    // Doubao's reference title can be visible while stitching the answer, then vanish
    // from live lookups. Retry at the question before leaving it; never tap a saved node.
    const sawEntry =
      !entry &&
      this.contract.platformCode === "doubao" &&
      !contract.entryAfterQuestion &&
      answerSnapshots.some((root) => findNodes(root, contract.entry).length > 0);
    if (sawEntry) entry = await this.waitFor(contract.entry, this.timings.stepTimeoutMs);
    if (!entry && (await this.revealEnd())) entry = await this.citationEntry(contract, sentText);
    const { entrySwipe } = contract;
    // With `stopWhenUnmoved` the hierarchy is exported around every swipe; without it the
    // screen is only looked at for the entry.
    let layout: string | undefined;
    let unmoved = 0;
    for (let swipe = 0; !entry && swipe < (entrySwipe?.max ?? 0); swipe += 1) {
      // Without a summary, stop at the current turn. Going farther can bring an
      // older question's footnotes into view or lose the start of a source-free answer.
      if (
        this.qwenTurn &&
        contract.inlineFootnotes?.searchSummary &&
        findNodes(await this.snapshot(), contract.inlineFootnotes.textView).some(
          (node) => node.packageName === this.contract.package && node.text === sentText,
        )
      )
        break;
      if (entrySwipe!.stopWhenUnmoved !== undefined)
        layout ??= layoutSignature(await this.snapshot());
      await this.driver.swipe(entrySwipe!.swipe, 1);
      entry = await this.citationEntry(contract, sentText);
      if (entry || entrySwipe!.stopWhenUnmoved === undefined) continue;
      const later = layoutSignature(await this.snapshot());
      unmoved = later === layout ? unmoved + 1 : 0;
      layout = later;
      // The list no longer moves: it is at its end and the entry is not on it.
      if (unmoved >= entrySwipe!.stopWhenUnmoved) break;
    }
    // A search count is not a citation count. If the summary is absent, only a scan
    // starting at this question can distinguish no footnotes from a missed entry.
    if (contract.inlineFootnotes?.searchSummary) {
      if (entry) this.sourceRowSeen = true;
      else {
        const root = await this.snapshot();
        const questions = findNodes(root, contract.inlineFootnotes.textView).filter(
          (node) => node.packageName === this.contract.package && node.text === sentText,
        );
        if (questions.length !== 1) throw changed("footnote_start_missing");
      }
      return this.readInlineFootnotes(contract, contract.inlineFootnotes, sheetRows, sentText);
    }
    if (!entry && sawEntry) throw changed("citation_entry_disappeared");
    // No source entry: this answer shows no sources.
    if (!entry) return { ...none, status: "absent" };
    const entryText = shown(entry);
    if (contract.count?.from === "entry") this.noteStated(contract, entryText);
    if (contract.inlineFootnotes)
      return this.readInlineFootnotes(contract, contract.inlineFootnotes, sheetRows);
    const opened = await this.openSourcePanel(contract, contract.via?.panel ?? contract.panel, () =>
      this.driver.tap(entry!),
    );
    // A target opened by a panel entry does not establish the list's stated count. Keep
    // the observed URL as partial evidence, then use the usual missing-panel recovery.
    if (opened.address && !contract.via) {
      this.sourceRowSeen = true;
      sheetRows.push({ title: null, site: null, url: opened.address });
    }
    if (!opened.ready) throw changed("source_panel_not_opened");
    if (contract.via) return this.readThrough(contract, contract.via, entryText);
    const reopen = contract.links && this.reopenRule(contract.links);
    const read = await this.readPanelSources(
      contract,
      entryText,
      reopen
        ? () => this.reopenCitationPanel(contract, sentText, entryText, reopen.backIf)
        : undefined,
    );
    // Not on the panel: the back key is not pressed for it here, where nothing says what it
    // would land on. The caller's clean-up looks first.
    if (read.links?.leftOpen) return read;
    // Pages were opened and left for minutes since the panel was last looked at for a crash or
    // blocker (a rate-limit notice can show over the panel): the panel is not closed under one,
    // and the back key is not pressed on one. Without links the panel was just read; as before.
    if (read.links) await this.assertHealthy();
    if ("back" in contract.close) await this.backOutOf(contract.panel, read.links !== undefined);
    else await this.driver.tap(await this.requireControl(contract.close));
    if (!(await this.waitGone(contract.panel, this.timings.stepTimeoutMs)))
      throw changed("source_panel_not_closed");
    return read;
  }

  // The number of sources the App states for the list being read, for a task with a
  // `citationRule`: a list that was not read to its end is then judged by it.
  private noteStated(contract: SourcePath, text: string): void {
    if (!this.citationRule || contract.searchResultsOnly || !contract.count) return;
    const stated = new RegExp(contract.count.pattern, "u").exec(text)?.[1];
    if (stated && Number.isSafeInteger(Number(stated))) this.statedSources = Number(stated);
  }

  private reopenRule(links: SourceLinks): { backIf?: Selector } | undefined {
    if ("browserAddress" in links)
      return this.contract.platformCode === "deepseek" ? {} : undefined;
    return links.reopenFromAnswer;
  }

  private async reopenCitationPanel(
    contract: SourcePath,
    sentText: string,
    entryText: string,
    backIf?: Selector,
  ): Promise<boolean> {
    const deadline = this.now().getTime() + this.timings.stepTimeoutMs;
    let backed = false;
    const doubao = this.contract.platformCode === "doubao";
    let swipes = 0;
    for (;;) {
      await this.assertHealthy();
      if (this.stopping?.aborted) return false;
      if (contract.links && (await this.visible(contract.links.page))) {
        // Doubao's article can outlive the Back animation. Do not tap through it or
        // press Back again: wait for a verified panel/answer within the original budget.
        if (
          this.contract.platformCode !== "doubao" ||
          this.stopping?.aborted ||
          this.now().getTime() >= deadline
        )
          return false;
        await this.pause(this.timings.lookupPollMs);
        continue;
      }
      if (await this.visible(contract.panel)) return true;
      if (backIf && !backed && (await this.visible(backIf))) {
        await this.backFromView(backIf, [contract.panel, this.contract.completion.marker]);
        backed = true;
      } else if (
        (await this.visible(this.contract.completion.marker)) ||
        swipes > 0 ||
        // Returning to the top can show the original question and its reference
        // entry together, while the completion control is several screens below.
        (doubao &&
          !!sentText &&
          (await this.visible(contract.entry)) &&
          [...descendants(await this.snapshot())].some(
            (node) => node.text === sentText && node.packageName === this.contract.package,
          ))
      ) {
        const entry = await this.citationEntry(contract, sentText);
        if (entry && shown(entry) === entryText) {
          await this.assertHealthy();
          return (
            await this.openSourcePanel(contract, contract.panel, () => this.driver.tap(entry))
          ).ready;
        }
        // A source can return to the bottom of a long answer, with its references
        // above the viewport. Only start at a verified completion marker, use the
        // reviewed entry search and never scroll past the question or a different list.
        if (doubao && entry) return false;
        if (doubao && contract.entrySwipe && swipes < Math.min(3, contract.entrySwipe.max)) {
          const root = await this.snapshot();
          if (
            findNodes(root, this.contract.completion.marker).length &&
            ![...descendants(root)].some((node) => node.text === sentText)
          ) {
            if (this.now().getTime() >= deadline || this.stopping?.aborted) return false;
            await this.assertHealthy();
            if (contract.links && (await this.visible(contract.links.page))) return false;
            if (await this.visible(contract.panel)) return true;
            await this.driver.swipe(contract.entrySwipe.swipe, 1);
            swipes += 1;
          }
        }
      }
      if (this.stopping?.aborted || this.now().getTime() >= deadline) return false;
      await this.pause(this.timings.lookupPollMs);
    }
  }

  private async readPanelSources(
    contract: SourcePath,
    entryText: string,
    restorePanel?: () => Promise<boolean>,
  ): Promise<Sources> {
    const { items, partial } = await this.readOpenList(contract, entryText);
    // Only open rows after the source list has passed its count check.
    const linked =
      contract.links && items.length
        ? await this.readLinks(contract, contract.links, items, restorePanel)
        : undefined;
    return {
      citations: linked?.items ?? items,
      searchQueries: this.observedQueries,
      queryAvailability: this.observedAvailability,
      status: items.length ? "read" : "absent",
      ...(partial ? { partial, stated: this.statedSources } : {}),
      ...(linked ? { links: linked.read } : {}),
    };
  }

  private async readInlineFootnotes(
    contract: SourcePath,
    rule: NonNullable<SourcePath["inlineFootnotes"]>,
    citations: Citation[],
    sentText?: string,
  ): Promise<Sources> {
    if (!this.driver.screenshotBytes || !this.driver.tapPoint)
      throw changed("footnote_driver_missing");
    // A span can be clipped in one window and become readable in the next. Never
    // downgrade an unexplained object or a missing text region to zero citations.
    const unresolved = new Set<string>();
    const recognized = new Set<string>();
    let sawText = false;
    const badges = async () => {
      const root = await this.snapshotAtRest();
      const header = findNodes(root, rule.header)[0]?.bounds;
      const composer = findNodes(root, rule.composer)[0]?.bounds;
      if (!header || !composer) return undefined;
      const image = decodeFootnoteScreen(await this.driver.screenshotBytes!());
      const reply = this.qwenTurn?.replyNodes(root, this.contract);
      if (this.qwenTurn && !reply) throw changed("footnote_start_missing");
      const current = reply && new Set(reply);
      return findNodes(root, rule.textView).flatMap((node) => {
        if (current && !current.has(node)) return [];
        if (node.packageName !== this.contract.package || !node.bounds) return [];
        const { left, top, right, bottom } = node.bounds;
        const region = {
          left,
          right,
          top: Math.max(top, header.bottom + Math.round(rule.diameterPx / 2)),
          bottom: Math.min(bottom, composer.top - rule.diameterPx * 4),
        };
        if (region.bottom <= region.top) return [];
        const objects = node.text.split("\uFFFC").length - 1;
        if (rule.searchSummary && node.text.trim() && node.text !== sentText) sawText = true;
        if (!node.hasClickableSpan && !(rule.searchSummary && objects)) return [];
        const centers = footnoteCenters(image, region, rule.diameterPx, rule.fill, rule.shape);
        if (rule.searchSummary) {
          const reply = rule.searchSummary.replyAction;
          const isReply = reply && objects === 1 && matchesSelector(node, reply);
          if (node.hasClickableSpan && centers.length >= Math.max(1, objects))
            recognized.add(node.text);
          else if (!isReply) unresolved.add(node.text);
        }
        if (!node.hasClickableSpan) return [];
        return centers.map(({ x, y }) => ({
          x,
          y,
          key: JSON.stringify([node.text, x, y - top]),
        }));
      });
    };
    let linkRead: LinkRead | undefined;
    let elapsedMs = 0;
    for (let window = 0; window < rule.maxWindows; window++) {
      await this.assertHealthy();
      const opened = new Set<string>();
      for (let sheet = 0; ; sheet++) {
        if (sheet >= 60) throw changed("footnote_scan_limit");
        await this.assertHealthy();
        const visible = await badges();
        if (!visible) throw changed("footnote_viewport_missing");
        const point = visible.find((badge) => !opened.has(badge.key));
        if (!point) break;
        opened.add(point.key);
        const openedSheet = await this.openSourcePanel(contract, contract.panel, () =>
          this.driver.tapPoint!(point.x, point.y),
        );
        if (openedSheet.address) {
          const item = { title: null, site: null, url: openedSheet.address };
          if (!citations.some((kept) => sameCitation(kept, item))) citations.push(item);
          // A badge can open a sheet containing several rows; a direct jump cannot
          // establish its completeness. The caller retains these observed rows.
        }
        if (!openedSheet.ready) throw changed("source_panel_not_opened");
        const restorePanel = async () => {
          // On Qwen 7.7.6 closing an article returns directly to this answer. Reopen only
          // the badge on the same text span, after checking the conversation and its pixels.
          await this.assertHealthy();
          if (
            (await this.visible(contract.panel)) ||
            (contract.links && (await this.visible(contract.links.page)))
          )
            return false;
          const matches = (await badges())?.filter((badge) => badge.key === point.key);
          if (matches?.length !== 1) return false;
          return (
            await this.openSourcePanel(contract, contract.panel, () =>
              this.driver.tapPoint!(matches[0]!.x, matches[0]!.y),
            )
          ).ready;
        };
        const sheetSources = await this.readPanelSources(contract, "", restorePanel);
        if (!sheetSources.citations.length) throw changed("footnotes_unreadable");
        for (const item of sheetSources.citations)
          if (!citations.some((kept) => sameCitation(kept, item))) citations.push(item);
        if (sheetSources.links) {
          elapsedMs += sheetSources.links.elapsedMs;
          linkRead = { ...sheetSources.links, elapsedMs };
          // The link reader can stop while an article still covers the sheet. Return the
          // rows already observed and let the normal source cleanup restore the conversation.
          if (linkRead.leftOpen)
            return { ...sheetSources, citations, links: linkRead, partial: true };
        }
        await this.assertHealthy();
        if ("back" in contract.close) await this.backOutOf(contract.panel, true);
        else await this.driver.tap(await this.require(contract.close));
        if (!(await this.waitGone(contract.panel, this.timings.stepTimeoutMs)))
          throw changed("source_panel_not_closed");
        await this.pause(450);
      }
      // On the final window the action row may still be rendering. Do not swipe
      // into an unscanned window or accept a different turn's completion marker.
      const lastWindow = window + 1 === rule.maxWindows;
      if (await this.endVisible(lastWindow ? this.timings.stepTimeoutMs : undefined)) {
        if (rule.searchSummary) {
          if (!sawText || [...unresolved].some((text) => !recognized.has(text)))
            throw changed("footnotes_unreadable");
          if (!citations.length) return { citations, searchQueries: null, status: "absent" };
        } else if (!citations.length) throw changed("footnotes_unreadable");
        this.sourceRowSeen = true;
        return {
          citations,
          searchQueries: this.observedQueries,
          queryAvailability: this.observedAvailability,
          status: "read",
          ...(linkRead ? { links: linkRead } : {}),
        };
      }
      if (!lastWindow) await this.driver.swipe("up", 1);
    }
    throw changed("footnote_scan_limit");
  }

  // The link of every source of an open list that was read whole (contract `links`; design of
  // task 11-24, §3). Each title is tapped, the page it opens is shared with "copy link", the
  // clipboard is read through the driver and the page is left for the panel again (real device,
  // Doubao 15.7.0). The clipboard is never read by bringing another App to the front: leaving
  // the App closed its page and the panel behind it.
  //
  // A source whose link is not got keeps its title and the URL the panel showed, with the cause
  // in `link`; nothing here fails the list. Only a crash or a blocker throws (its own class),
  // and a failed driver command, which the caller treats as a failed source read. Every tap is
  // preceded by a look for a crash or blocker, and every back press on a page by another
  // (`backOutOf` with `lookFirst`): the key is never pressed on a login, verification,
  // rate-limit or emulator notice.
  private async readLinks(
    contract: SourcePath,
    links: SourceLinks,
    items: readonly Citation[],
    restorePanel?: () => Promise<boolean>,
  ): Promise<{ items: Citation[]; read: LinkRead }> {
    const started = this.now().getTime();
    const requireUrls = !contract.searchResultsOnly;
    const budgetMs = (links.budgetSeconds ?? LINK_BUDGET_SECONDS) * 1_000;
    let deadline = started + budgetMs;
    const result = items.map((item) => ({ ...item }));
    const outcome: (CitationLink | undefined)[] = items.map(() => undefined);
    const saveCopy = (index: number, copied: string) => {
      const restored = restoreLink(copied, "browserAddress" in links ? {} : links);
      const url = requireUrls ? storableCitationUrl(restored.url, copied) : restored.url;
      result[index] = { ...result[index]!, url: url ?? copied };
      outcome[index] = {
        copied,
        restored: url === restored.url ? restored.restored : url !== null && url !== copied,
      };
    };
    // Every source from `from` on that has no outcome yet gets `issue`.
    const rest = (from: number, issue: LinkIssue) => {
      for (let index = from; index < items.length; index += 1) {
        if (requireUrls && isStorableCitationUrl(result[index]!.url)) continue;
        outcome[index] ??= { issue };
      }
    };
    let stoppedBy: LinkStop | undefined;
    let driver: ReturnType<typeof driverDetail> | undefined;
    let leftOpen = false;
    // The first source not yet handled.
    let next = 0;
    // Diagnostics only: nothing here decides what the read does.
    const screens: LinkScreen[] = [];
    let screensDropped = 0;
    let listStop: ListStop | undefined;
    const noteScreen = (screen: LinkScreen) => {
      screens.push(screen);
      if (screens.length > MAX_LINK_SCREENS) {
        screens.shift();
        screensDropped += 1;
      }
    };
    const finish = async () => {
      // Whatever ended the read, it leaves the panel on screen; where it does not, the caller's
      // clean-up decides what to press.
      if (!leftOpen && !(await this.waitForControl(contract.panel, this.timings.stepTimeoutMs)))
        leftOpen = true;
      outcome.forEach((link, index) => {
        if (link !== undefined) result[index] = { ...result[index]!, link };
      });
      return {
        items: result,
        read: {
          elapsedMs: this.now().getTime() - started,
          ...(stoppedBy ? { stoppedBy } : {}),
          ...(driver ? { driver } : {}),
          leftOpen,
          screens,
          screensDropped,
          ...(listStop ? { listStop } : {}),
        },
      };
    };
    // Checked before every source is opened.
    const halt = (): LinkStop | undefined =>
      this.stopping?.aborted
        ? "stop_requested"
        : this.now().getTime() >= deadline
          ? "time_budget"
          : undefined;
    const stop = (from: number, reason: LinkStop) => {
      stoppedBy = reason;
      rest(from, reason === "time_budget" ? "time_budget" : "not_attempted");
    };
    if (requireUrls && result.every((source) => isStorableCitationUrl(source.url))) return finish();
    if (halt()) {
      stop(0, halt()!);
      return finish();
    }
    // A failed driver command ends the read of the links, not that of the list (PRD R3): the
    // titles and the links read by then are kept, the source at hand and those after it are
    // not attempted. Where the screen was left is unknown, so nothing more is pressed here: the
    // caller's clean-up looks for a crash or blocker first, and fails the attempt where a page or
    // the panel stays. A crash, a blocker and an aborted run keep their own class.
    // `finish` is awaited inside: a failed driver command while it looks for the panel ends the
    // read the same way.
    try {
      // What the clipboard holds before the first copy: a copy that leaves it so did nothing.
      let previous = "";
      if (!("browserAddress" in links)) {
        previous = (await this.driver.readClipboard()).trim();
        this.lastLink = previous;
      }

      // Back to the top of the list, which was read to its end. On a list that is already at its
      // top, a swipe towards the start drags the panel itself, and a bottom sheet can close under
      // it: the swipes end as soon as the first source is the first title on screen.
      let view = await this.linkTitles(contract, false);
      for (
        let swipe = 0, unmoved = 0;
        swipe < (contract.maxSwipes ?? 10) + SOURCE_LIST_END_SWIPES &&
        unmoved < SOURCE_LIST_END_SWIPES &&
        view.all.length > 0 &&
        alignWindow(items, view.window, 0) !== 0;
        swipe += 1
      ) {
        await this.driver.swipe("down", 1, view.bounds);
        const later = await this.linkTitles(contract, false);
        unmoved = later.signature === view.signature ? unmoved + 1 : 0;
        view = later;
      }

      // Screen by screen, from the first source not yet handled.
      let offset = 0;
      let unmoved = 0;
      let signature: string | undefined;
      // The source first not handled when the last wait for the clipboard preview was made.
      let waitedAt: number | undefined;
      for (let screen = 0; next < items.length; screen += 1) {
        view = await this.linkTitles(contract, true);
        unmoved = view.signature === signature ? unmoved + 1 : 0;
        signature = view.signature;
        const at = alignWindow(items, view.window, offset);
        const seen: LinkScreen = {
          all: view.all.length,
          whole: view.whole.length,
          at: at === undefined ? null : at + 1,
          next: next + 1,
          opened: 0,
          waited: false,
        };
        noteScreen(seen);
        // A list that looks unmoved with sources left is not yet at its end: for a few seconds
        // after a copy, Android's clipboard preview swallows a swipe, and can hide the last rows
        // (real device, Doubao 15.7.0: right after "copy link" a swipe did nothing, the same
        // swipe some 12 s later scrolled the list; design §13). So the preview is given its time
        // once, until a source still to be handled shows or the time is up, and the list is
        // swiped once more. The next look decides: a list that moved, or now shows other rows,
        // goes on as usual; one that is the same counts as at its end. Once per stop: the wait
        // and the swipe are made again only after a source was handled since. The time and a
        // stop request are looked at before both.
        if (unmoved >= SOURCE_LIST_END_SWIPES && view.all.length > 0 && waitedAt !== next) {
          waitedAt = next;
          const before = halt();
          if (before) {
            stop(next, before);
            return await finish();
          }
          seen.waited = true;
          await this.waitForTitle(
            contract,
            new Set(items.slice(next).flatMap(({ title }) => (title ? [title] : []))),
          );
          const after = halt();
          if (after) {
            stop(next, after);
            return await finish();
          }
          await this.driver.swipe("up", 1, view.bounds);
          continue;
        }
        // The list no longer moves, or will not show the rest: those sources are not reached.
        if (
          view.all.length === 0 ||
          unmoved >= SOURCE_LIST_END_SWIPES ||
          screen > items.length + SOURCE_LIST_END_SWIPES
        ) {
          // The screen as it is now, before anything else is done on it, for finding out why
          // the rest was not reached (design §12.2). Once per attempt.
          if (this.recordDirectory !== undefined && this.linkStop === undefined)
            this.linkStop = await this.captureLinkStop(this.recordDirectory);
          listStop =
            view.all.length === 0
              ? "no_titles"
              : unmoved >= SOURCE_LIST_END_SWIPES
                ? "unmoved"
                : "screen_limit";
          stoppedBy = "list_not_moving";
          rest(next, "not_reached");
          return await finish();
        }
        let nextRowVisible = false;
        for (let position = 0; at !== undefined && position < view.window.length; position += 1) {
          const index = at + position;
          if (index < next) continue;
          // Sources the list went past without showing them whole.
          for (let skipped = next; skipped < index; skipped += 1)
            if (!requireUrls || !isStorableCitationUrl(items[skipped]!.url))
              outcome[skipped] ??= { issue: "not_reached" };
          if (requireUrls && isStorableCitationUrl(items[index]!.url)) {
            next = index + 1;
            continue;
          }
          const reason = halt();
          if (reason) {
            stop(index, reason);
            return await finish();
          }
          seen.opened += 1;
          // Store the observed address before navigation back. A close command or the driver
          // may fail after a successful copy, which must not erase that source's evidence.
          const observe = (url: string, copied: boolean) => {
            if (copied) saveCopy(index, url);
            else {
              result[index] = { ...result[index]!, url };
              outcome[index] = undefined;
            }
          };
          let copyUnconfirmed = false;
          let waitForArticle = false;
          const openRow = async (clipboard: string, verifyCopy: boolean, onObserved = observe) => {
            const got = await this.readLink(
              contract,
              links,
              view.whole[position]!,
              view.all.map(({ node }) => node),
              clipboard,
              verifyCopy,
              (url, copied) => {
                if (requireUrls || !copied) onObserved(url, copied);
              },
              waitForArticle,
            );
            if (got.issue === "clipboard_unchanged" || got.copyUnconfirmed) copyUnconfirmed = true;
            if (restorePanel && !this.sourceTabUnclosed && !halt()) {
              // A browser handoff can reset even a still-open sheet to its first row.
              // Other readers need realignment only when the panel was actually reopened.
              const reopen = this.reopenRule(links);
              if (got.closed) {
                if (!("browserAddress" in links) || !reopen) return got;
              } else if (!(await restorePanel())) return got;
              if (!reopen) return { ...got, closed: true };
              const acquired =
                got.issue === undefined &&
                (!requireUrls || isStorableCitationUrl(result[index]!.url));
              const resumeAt = acquired && index + 1 < items.length ? index + 1 : index;
              const closed = await this.findReopenedRow(contract, items, resumeAt);
              nextRowVisible = closed && resumeAt !== index;
              return { ...got, closed };
            }
            return got;
          };
          const readRow = async (clipboard: string, verifyCopy = false) => {
            if (!this.sourceCopyUnconfirmed) return openRow(clipboard, verifyCopy);
            // An earlier row's unconfirmed copy can arrive after this row's own baseline.
            // A browser address is bound to the page; a clipboard change needs confirmation
            // on an independent visit to this row before the URL can enter its evidence.
            const first = await openRow(clipboard, verifyCopy, (url, copied) => {
              if (!copied) observe(url, false);
            });
            if (first.issue || first.address || !isWebLink(first.clipboard)) return first;
            if (!first.closed || this.sourceTabUnclosed || halt())
              return { ...first, issue: "clipboard_unchanged" as const };
            const again = await openRow(first.clipboard, true, (url, copied) => {
              if (!copied || url === first.clipboard) observe(url, copied);
            });
            if (!again.issue && !again.address && again.clipboard !== first.clipboard)
              return { ...again, issue: "clipboard_unchanged" as const };
            return again;
          };
          let got = await readRow(previous);
          if (
            requireUrls &&
            !this.sourceTabUnclosed &&
            got.closed &&
            !isStorableCitationUrl(result[index]!.url) &&
            !halt()
          ) {
            // The source list is back in the foreground. Rebind the row and try once more on
            // its own page, using the latest clipboard so stale text cannot become its URL.
            waitForArticle = got.issue === "copy_missing" || got.issue === "not_a_link";
            got = await readRow(got.clipboard, got.issue === "clipboard_unchanged");
          }
          previous = got.clipboard;
          if (!got.issue && !got.address && isWebLink(got.clipboard))
            this.sourceCopyUnconfirmed = false;
          else if (copyUnconfirmed || got.issue === "clipboard_unchanged")
            this.sourceCopyUnconfirmed = true;
          if (!("browserAddress" in links)) this.lastLink = previous;
          next = index + 1;
          if (got.address !== undefined) result[index] = { ...result[index]!, url: got.address };
          if (!got.closed || this.sourceTabUnclosed) {
            // Nothing more is opened over a page that stayed or without the panel it leads back to.
            if (!requireUrls || !isStorableCitationUrl(result[index]!.url))
              outcome[index] ??= { issue: "page_not_closed" };
            stoppedBy = "page_not_closed";
            rest(next, "not_attempted");
            leftOpen = true;
            return await finish();
          }
          if (got.issue !== undefined) outcome[index] = { issue: got.issue };
          else if (!requireUrls && got.address === undefined) saveCopy(index, got.clipboard);
          // Long lists can exceed one whole-list budget even while every source succeeds.
          // Give the next missing URL its own time after verified progress. The screen count,
          // row retries and stop signals still bound a list that cannot make progress.
          if (requireUrls && isStorableCitationUrl(result[index]!.url))
            deadline = this.now().getTime() + budgetMs;
          if (nextRowVisible) break;
        }
        if (at !== undefined) offset = at;
        if (next >= items.length) break;
        if (nextRowVisible) {
          // The restored screen already contains the next source; use its fresh row handles.
          signature = undefined;
          unmoved = 0;
          continue;
        }
        // Also before every swipe: a list whose screens give no source to open is not swiped
        // through to its end once the time is up or a stop was requested.
        const halted = halt();
        if (halted) {
          stop(next, halted);
          return await finish();
        }
        await this.driver.swipe("up", 1, view.bounds);
      }
    } catch (error) {
      if (!(error instanceof DriverError)) throw error;
      stoppedBy = "driver_error";
      driver = driverDetail(error);
      rest(next, "not_attempted");
      leftOpen = true;
    }
    return finish();
  }
  // A reopened citation panel can reset to the first screen. Restore the row's position
  // against the original ordered list before any later row is tapped.
  private async findReopenedRow(
    contract: SourcePath,
    items: readonly Citation[],
    index: number,
  ): Promise<boolean> {
    for (let swipe = 0; swipe <= (contract.maxSwipes ?? 10); swipe++) {
      await this.assertHealthy();
      let view = await this.linkTitles(contract, true);
      let at = alignWindow(items, view.window, 0);
      // A reopened sheet sometimes exposes placeholder titles before the real rows.
      // Re-read, never reuse a stale row handle or assume the previous offset.
      const settleUntil = this.now().getTime() + this.timings.stepTimeoutMs;
      while (
        at === undefined &&
        this.contract.platformCode === "doubao" &&
        !this.stopping?.aborted &&
        this.now().getTime() < settleUntil
      ) {
        await this.pause(this.timings.lookupPollMs);
        await this.assertHealthy();
        if (
          !(await this.visible(contract.panel)) ||
          (contract.links && (await this.visible(contract.links.page)))
        )
          return false;
        view = await this.linkTitles(contract, true);
        at = alignWindow(items, view.window, 0);
      }
      if (at === undefined || this.stopping?.aborted) return false;
      if (index >= at && index < at + view.window.length) return true;
      if (swipe === (contract.maxSwipes ?? 10)) break;
      await this.driver.swipe(index < at ? "down" : "up", 1, view.bounds);
    }
    return false;
  }

  // The title views of the open panel: all of them, those the list does not cut with the source
  // each shows, the place of these on screen, and their bounds. `atRest`: taken once the screen
  // has stopped changing. Android's clipboard preview hides the views under it for a few seconds
  // after a copy (real device: it covers the lower part of the screen), so a screen without a
  // title is given that long to show one.
  private async linkTitles(contract: SourcePath, atRest: boolean) {
    const look = () => (atRest ? this.snapshotAtRest() : this.snapshot());
    let all = titleItems(await look(), contract);
    if (all.length === 0 && contract.cards) {
      const deadline = this.now().getTime() + COPY_SETTLE_MS;
      while (all.length === 0 && this.now().getTime() < deadline) {
        await this.pause(this.timings.lookupPollMs);
        all = titleItems(await look(), contract);
      }
    } else if (
      all.length === 0 &&
      contract.itemTitle &&
      (await this.waitFor({ ...contract.itemTitle, pick: "first" }, COPY_SETTLE_MS))
    ) {
      all = titleItems(await look(), contract);
    }
    const whole = contract.cards ? all : uncutTitles(all);
    return {
      all,
      whole,
      window: whole.map(({ item }) => item),
      signature: JSON.stringify(
        whole.map(({ node, item }) => [item.title, item.site, node.bounds]),
      ),
      bounds: unionBounds(all.map(({ node }) => node)),
    };
  }
  private beginSourceTab(stack: AsyncDisposableStack) {
    return this.driver
      .beginExternalTab?.("com.android.browser")
      .then((tab) => {
        if (tab) stack.adopt(tab, (observation) => observation.dispose().catch(() => {}));
        return tab;
      })
      .catch(() => undefined);
  }

  private browserRead(rule: BrowserAddressRule) {
    return {
      driver: this.driver,
      app: this.contract.package,
      rule,
      find: (selector: Selector) => this.waitFor(selector, 0),
      healthy: (allowed: string) => this.linkHealth(allowed),
    };
  }

  // A DeepSeek card can open a reader, the resolver or the browser itself. Do not
  // tap a toolbar behind a redirect prompt, or tap the row again during a handoff.
  private async deepSeekDestination(
    contract: SourcePath,
    links: Extract<SourceLinks, { browserAddress: BrowserAddressRule }>,
    phase: "opening" | "returning",
  ) {
    const rule = links.browserAddress;
    const deadline = this.now().getTime() + this.timings.stepTimeoutMs;
    let dismissed = false;
    for (;;) {
      const pkg = await this.driver.foregroundPackage();
      if (pkg === rule.package || pkg === "android") {
        // Activation is asynchronous. The old foreground can linger for several frames.
        if (phase === "opening") return "external";
      } else if (pkg === this.contract.package) {
        await this.assertHealthy();
        if (rule.externalPrompt && (await this.visible(rule.externalPrompt))) {
          if (!dismissed) {
            await dismissExternalPrompt(this.browserRead(rule));
            dismissed = true;
          }
        } else if (rule.open && (await this.visible(links.page))) {
          if (phase === "returning" || (await this.visible(rule.open))) return "reader";
        } else if (phase === "returning") {
          if (await this.visible(contract.panel)) return "panel";
          if (await this.visible(this.contract.completion.marker)) return "answer";
        }
      } else if (pkg !== null) return "foreign";
      if (this.now().getTime() >= deadline || (phase === "opening" && this.stopping?.aborted)) {
        if (dismissed && rule.externalPrompt && (await this.visible(rule.externalPrompt)))
          throw changed("popup_not_dismissed");
        return "timeout";
      }
      await this.pause(this.timings.lookupPollMs);
    }
  }

  private async readSourceAddress(
    rule: BrowserAddressRule,
    tab?: ExternalTabObservation,
    observe?: (address: string) => void,
  ) {
    const expires = this.now().getTime() + Math.max(this.timings.stepTimeoutMs, 20_000);
    let timeout = false;
    const address = await browserAddress({
      ...this.browserRead(rule),
      resolverAddress:
        this.contract.platformCode === "deepseek" &&
        this.contract.package === "com.deepseek.chat" &&
        rule.package === "com.android.browser" &&
        this.driver.deepSeekResolverAddress
          ? () => this.driver.deepSeekResolverAddress!()
          : undefined,
      expired: () => this.now().getTime() >= expires || this.stopping?.aborted === true,
      onBrowserTimeout: () => {
        timeout = true;
      },
      pause: () => this.pause(this.timings.lookupPollMs),
    });
    if (address) observe?.(address);
    let closed: boolean | void = undefined;
    if (
      tab &&
      (address || timeout) &&
      !this.stopping?.aborted &&
      (await this.driver.foregroundPackage()) === rule.package &&
      (await this.linkHealth(rule.package))
    ) {
      closed = await tab.closeOwned(address).catch(() => undefined);
      if (closed === false) this.sourceTabUnclosed = true;
    }
    return { address, closed };
  }

  // An undeclared browser opened by a source action is evidence only after its new target
  // is verified. Return directly to the collecting App even if an existing tab was reused.
  private async unexpectedSource(tab?: ExternalTabObservation, observe?: (url: string) => void) {
    const pkg = "com.android.browser";
    if (
      !this.driver.beginExternalTab ||
      this.stopping?.aborted ||
      this.signal?.aborted ||
      (await this.driver.foregroundPackage()) !== pkg
    )
      return;
    const result =
      tab &&
      (await this.readSourceAddress({ package: pkg, address: { id: pkg + ":id/url" } }, tab));
    const address = typeof result?.closed === "boolean" ? result.address : undefined;
    if (address) observe?.(address);
    const foreground = await this.driver.foregroundPackage();
    if (foreground === pkg && (await this.linkHealth(pkg)))
      await this.driver.activateApp(this.contract.package);
    return {
      address,
      restored: (await this.driver.foregroundPackage()) === this.contract.package,
    };
  }

  private async openSourcePanel(contract: SourcePath, panel: Selector, open: () => Promise<void>) {
    await using stack = new AsyncDisposableStack();
    if (this.sourceTabUnclosed) throw changed("source_tab_not_closed");
    const links = contract.links;
    const rule =
      links &&
      ("browserAddress" in links
        ? links.browserAddress
        : links.openWith && "browser" in links.openWith
          ? links.openWith.browser
          : undefined);
    const scoped =
      this.driver.beginExternalTab && (!rule || rule.package === "com.android.browser");
    const tab = scoped ? await this.beginSourceTab(stack) : undefined;
    let ready: UiControl | undefined;
    try {
      await open();
      ready = await this.waitForControl(panel, this.timings.stepTimeoutMs);
    } catch (error) {
      if (tab && error instanceof DriverError) await this.unexpectedSource(tab).catch(() => {});
      throw error;
    }
    if (ready && (!scoped || (await this.driver.foregroundPackage()) === this.contract.package))
      return { ready: true };
    const source = scoped ? await this.unexpectedSource(tab) : undefined;
    return { ready: false, address: source?.address };
  }
  // The link of one source, from the panel back to the panel. `closed`: the panel is on screen
  // again and nothing of the page is. `clipboard`: what the clipboard holds afterwards.
  private async readLink(
    contract: SourcePath,
    links: SourceLinks,
    title: { node: UiNode; item: Citation },
    titles: readonly UiNode[],
    previous: string,
    verifyCopy: boolean,
    observe?: (url: string, copied: boolean) => void,
    waitForArticle = false,
  ): Promise<{
    issue?: LinkIssue;
    clipboard: string;
    closed: boolean;
    address?: string;
    copyUnconfirmed?: boolean;
  }> {
    // A repeated URL can be a real second citation or a missed copy. Confirm a fresh
    // clipboard transition in the reviewed share sheet; titles and sites cannot distinguish them.
    const copyBaseline = async (allowed?: string): Promise<string | undefined> => {
      if (!(await this.linkHealth(allowed))) return undefined;
      const baseline = (await this.driver.readClipboard()).trim();
      if (
        !verifyCopy ||
        !isWebLink(baseline) ||
        baseline !== previous ||
        !this.driver.writeClipboardMarker
      )
        return baseline;
      const sheetPackage = allowed ?? this.contract.package;
      if ((await this.driver.foregroundPackage()) !== sheetPackage) return undefined;
      const marker = `citation-copy-${randomUUID()}`;
      await this.driver.writeClipboardMarker(marker);
      if (
        (await this.driver.readClipboard()) !== marker ||
        !(await this.linkHealth(allowed)) ||
        (await this.driver.foregroundPackage()) !== sheetPackage
      )
        return undefined;
      return marker;
    };
    const leave = async (issue: LinkIssue | undefined, clipboard = previous, foreign = false) => {
      if (canObserve && this.driver.beginExternalTab) {
        const source = await this.unexpectedSource(externalTab, (url) => observe?.(url, false));
        if (source) {
          const closed =
            source.restored &&
            ((await this.visible(links.page))
              ? await this.leaveLinkPage(contract, links)
              : Boolean(await this.waitForControl(contract.panel, this.timings.stepTimeoutMs)));
          return {
            issue: source.address ? undefined : issue,
            clipboard,
            closed,
            address: source.address,
          };
        }
      }
      if (!foreign) return { issue, clipboard, closed: await this.leaveLinkPage(contract, links) };
      await this.backToApp();
      const closed = (await this.visible(links.page))
        ? await this.leaveLinkPage(contract, links)
        : Boolean(await this.waitForControl(contract.panel, this.timings.stepTimeoutMs));
      return { issue, clipboard, closed };
    };
    const leaveForeign = (issue: LinkIssue | undefined, clipboard = previous) =>
      leave(issue, clipboard, true);
    // A row tapped right after a page was left, or under the preview of a copy, can miss (real
    // device, Doubao 15.7.0). Whether the page opened is looked at; a page that did not is given
    // one more tap once the panel is at rest.
    const chooser = "openWith" in links ? links.openWith : undefined;
    const chooserBrowser = chooser && "browser" in chooser ? chooser.browser : undefined;
    const rule = "browserAddress" in links ? links.browserAddress : chooserBrowser;
    const browser = rule ? this.browserRead(rule) : undefined;
    const deepSeek = this.contract.platformCode === "deepseek" && "browserAddress" in links;
    const canObserve = !rule || rule.package === "com.android.browser";
    const beginTab = canObserve && this.driver.beginExternalTab;
    let resolverOpened = false;
    let page: UiControl | undefined;
    let externalTab: ExternalTabObservation | undefined;
    await using observations = new AsyncDisposableStack();
    const read = async (): Promise<{
      issue?: LinkIssue;
      clipboard: string;
      closed: boolean;
      address?: string;
      copyUnconfirmed?: boolean;
    }> => {
      for (let tap = 1; tap <= 2 && !page; tap += 1) {
        if (tap > 1) {
          // The first tap may have opened another App instead of a page (design §11.1).
          if (!(await this.linkHealth())) return leaveForeign("left_app");
          await this.snapshotAtRest();
          if (!(await this.linkHealth())) return leaveForeign("left_app");
        } else await this.assertHealthy();
        // The page may have come after all.
        if (tap > 1 && (await this.visible(links.page))) break;
        // A default-browser row may open its tab on the tap itself. Each real retry gets a
        // fresh baseline; a late destination discovered above keeps the original one.
        const row = await this.linkRow(contract, title, titles);
        if (!row) {
          if (tap > 1) break;
          return { issue: "row_not_found", clipboard: previous, closed: true };
        }
        if (beginTab) externalTab = await this.beginSourceTab(observations);
        await this.driver.tap(row);
        if (deepSeek) {
          const destination = await this.deepSeekDestination(contract, links, "opening");
          if (destination === "foreign") return leaveForeign("left_app");
          if (destination === "timeout") {
            const closed =
              (await this.linkHealth()) &&
              !(await this.visible(links.page)) &&
              (await this.visible(contract.panel));
            return { issue: "page_not_opened", clipboard: previous, closed };
          }
          resolverOpened = destination === "external";
          break;
        }
        const marker = chooser && ("marker" in chooser ? chooser.marker : chooser);
        if (
          marker &&
          (await this.waitForControl(marker, PANEL_BACK_WAIT_MS)) &&
          (await this.driver.foregroundPackage()) === "android" &&
          (await this.linkHealth("android"))
        ) {
          if (chooserBrowser) {
            resolverOpened = true;
            break;
          }
          await this.backFromPackage("android");
        }
        page = await this.waitForControl(links.page, PAGE_OPEN_MS);
        if ("browserAddress" in links && !links.browserAddress.open) {
          const pkg = await this.driver.foregroundPackage();
          if (
            (pkg === "android" || pkg === links.browserAddress.package) &&
            (await this.linkHealth(pkg))
          ) {
            resolverOpened = true;
            break;
          }
        }
        // With a default browser, Android skips the resolver. Accept only the reviewed browser
        // reached by this row's tap, after checking the same blocker markers as the chooser.
        if (
          !page &&
          chooserBrowser &&
          (await this.driver.foregroundPackage()) === chooserBrowser.package &&
          (await this.linkHealth(chooserBrowser.package))
        ) {
          resolverOpened = true;
          break;
        }
        if (!page && browser && "browserAddress" in links) {
          await dismissExternalPrompt(browser);
          page = await this.waitForControl(links.page, PAGE_OPEN_MS);
        }
      }
      if (!resolverOpened && !page && !(await this.visible(links.page))) {
        if (!(await this.linkHealth())) return leaveForeign("left_app");
        // Nothing opened: the panel must still be there for the next source.
        const panel = await this.waitForControl(contract.panel, this.timings.stepTimeoutMs);
        return { issue: "page_not_opened", clipboard: previous, closed: panel !== undefined };
      }
      if (!resolverOpened && !(await this.linkHealth())) return leaveForeign("left_app");
      if (browser && (resolverOpened || "browserAddress" in links)) {
        const addressRule = resolverOpened ? { ...browser.rule, open: undefined } : browser.rule;
        const { address } = await this.readSourceAddress(addressRule, externalTab, (value) =>
          observe?.(value, false),
        );
        externalTab = undefined;
        // A redirect can add browser history or put another package in front. Press back
        // only in the reviewed browser and resolver, then restore the App that owns the list.
        for (let n = 0; n < FOREIGN_BACK_PRESSES; n++) {
          const pkg = await this.driver.foregroundPackage();
          if (pkg !== browser.rule.package && pkg !== "android") break;
          // The exact tab was closed or could not be proved. Back might now dismiss a user's tab.
          if (pkg === browser.rule.package && (beginTab || deepSeek)) break;
          if (!(await this.linkHealth(pkg))) break;
          await this.backFromPackage(pkg, pkg === "android" ? browser.rule.package : "android");
        }
        if ((await this.driver.foregroundPackage()) !== this.contract.package) {
          await this.linkHealth();
          await this.driver.activateApp(this.contract.package);
          if (
            !deepSeek &&
            beginTab &&
            (await this.driver.foregroundPackage()) !== this.contract.package
          ) {
            return {
              clipboard: previous,
              closed: false,
              ...(address ? { address } : { issue: "not_a_link" }),
            };
          }
        }
        if (deepSeek) {
          const returned = await this.deepSeekDestination(contract, links, "returning");
          const closed =
            returned === "reader"
              ? await this.leaveLinkPage(contract, links)
              : returned === "panel";
          return {
            clipboard: previous,
            closed,
            ...(address ? { address } : { issue: "not_a_link" }),
          };
        }
        await dismissExternalPrompt(browser);
        const returned = await leaveForeign(address ? undefined : "not_a_link");
        return { ...returned, ...(address ? { address } : {}) };
      }
      if (!("share" in links)) throw changed("source_link_mode");
      // A reader can draw an enabled share button before it knows the article URL.
      // Give only the existing retry extra time. A stalled page can still share its
      // real address; the spinner alone never proves that a citation is unavailable.
      if (waitForArticle && links.loading) {
        const until = this.now().getTime() + 2 * this.timings.stepTimeoutMs;
        while (this.now().getTime() < until && (await this.visible(links.loading))) {
          if (this.stopping?.aborted) return leave("copy_missing");
          if (!(await this.linkHealth())) return leaveForeign("left_app");
          await this.pause(this.timings.lookupPollMs);
        }
        if (!(await this.linkHealth())) return leaveForeign("left_app");
        if (!(await this.visible(links.page)))
          return {
            issue: "page_not_opened",
            clipboard: previous,
            closed: await this.visible(contract.panel),
          };
      }
      const share = await this.waitForControl(links.share, this.timings.stepTimeoutMs);
      if (!share) {
        if (!(await this.linkHealth())) return leaveForeign("left_app");
        return leave("share_missing");
      }
      if (beginTab) externalTab = await this.beginSourceTab(observations);
      await this.driver.tap(share);
      // The share control can open the App's own sheet or Android's (real device, Doubao 15.7.0 on
      // Android 15: once in 12 sources, `com.android.intentresolver`). Whichever copy control
      // shows first is used; the package of Android's sheet is tolerated in front only from here
      // until the clipboard is read.
      const system = links.systemShare;
      const sheet = await this.shareSheet(links);
      if (sheet === "foreign") return leaveForeign("share_external");
      if (sheet === "none") return leave("copy_missing");
      if (sheet === "system") {
        // As the App's sheet: tapped once at rest, and the clipboard must have changed.
        const sheet = await this.snapshotAtRest();
        const copy = await this.waitForControl(system!.copy, this.timings.stepTimeoutMs, sheet);
        if (!copy || !(await this.linkHealth(system!.package)))
          return leaveForeign("share_external");
        const baseline = await copyBaseline(system!.package);
        if (baseline === undefined) return leaveForeign("share_external");
        await this.driver.tap(copy);
        let text = await this.clipboardAfterCopy(baseline);
        if (text === baseline) {
          const again = await this.waitForControl(system!.copy, 0);
          if (again) {
            await this.driver.tap(again);
            text = await this.clipboardAfterCopy(baseline);
          }
        }
        if (text === baseline) {
          // The same failure class is used for an undeclared chooser where no copy was
          // attempted. Only this path actually pressed Android's reviewed copy control.
          const returned = await leaveForeign(
            isWebLink(text) ? "clipboard_unchanged" : "share_external",
            text,
          );
          return { ...returned, copyUnconfirmed: true };
        }
        if (isWebLink(text)) observe?.(text, true);
        // The sheet usually closes itself after the copy; one that stays takes one back press,
        // after a look for a crash or blocker.
        if (
          (await this.driver.foregroundPackage()) === system!.package &&
          (await this.linkHealth(system!.package))
        ) {
          await this.backFromPackage(system!.package);
        }
        return leaveForeign(isWebLink(text) ? undefined : "not_a_link", text);
      }
      // The App's own sheet also offers "more", which opens Android's sheet; the smoke of
      // 2026-11-25 could not tell whether that is how Android's sheet came. Another package in
      // front after the App's sheet showed is left with the back key as above, not taken for a
      // crash (PRD R9); a link already copied is kept. `leaveForeign` looks for a crash or blocker
      // before every press.
      const leaveSheet = async (issue: LinkIssue | undefined, clipboard = previous) => {
        const foreground = await this.driver.foregroundPackage();
        if (foreground === null || foreground === this.contract.package)
          return leave(issue, clipboard);
        return leaveForeign(
          issue === "copy_missing" || issue === "clipboard_unchanged" ? "share_external" : issue,
          clipboard,
        );
      };
      // A tap while the share sheet still slides in lands nowhere (real device, Doubao 15.7.0):
      // "copy link" is tapped once the sheet is at rest.
      const settled = await this.snapshotAtRest();
      const copy = await this.waitForControl(links.copy, this.timings.stepTimeoutMs, settled);
      if (!copy) return leaveSheet("copy_missing");
      const baseline = await copyBaseline();
      if (baseline === undefined) return leaveSheet("clipboard_unchanged");
      await this.driver.tap(copy);
      let text = await this.clipboardAfterCopy(baseline);
      if (text === baseline) {
        // The sheet still showing means the tap missed it.
        const again = await this.waitForControl(links.copy, 0);
        if (again) {
          await this.driver.tap(again);
          text = await this.clipboardAfterCopy(baseline);
        }
      }
      if (text === baseline) return leaveSheet("clipboard_unchanged", text);
      if (isWebLink(text)) observe?.(text, true);
      return leaveSheet(isWebLink(text) ? undefined : "not_a_link", text);
    };
    // Keep this row's observation alive until every asynchronous return path finishes.
    // A driver can report a failed tap after Android already launched the source.
    try {
      return await read();
    } catch (error) {
      if (externalTab && error instanceof DriverError) {
        await this.unexpectedSource(externalTab, (url) => observe?.(url, false)).catch(() => {});
      }
      throw error;
    }
  }
  // After a tap on a page's share control: which sheet shows its copy control, the App's own or
  // Android's (where the contract declares it). "foreign": another package is in front instead,
  // or Android's sheet is but its copy control did not show; "none": this App is in front and
  // neither shows.
  private async shareSheet(
    links: Exclude<SourceLinks, { browserAddress: unknown }>,
  ): Promise<"app" | "system" | "foreign" | "none"> {
    const system = links.systemShare;
    const deadline = this.now().getTime() + this.timings.stepTimeoutMs;
    for (;;) {
      if (await this.visible(links.copy)) return "app";
      if (system && (await this.visible(system.copy))) return "system";
      if (!(await this.linkHealth(system?.package))) return "foreign";
      if (this.now().getTime() >= deadline) return (await this.linkHealth()) ? "none" : "foreign";
      await this.pause(this.timings.lookupPollMs);
    }
  }
  // The health check of the link read (design of task 11-24, §11.1). A system dialog and a
  // blocker throw their class first, as in `assertHealthy`; another package in front is not a
  // crash here but returns false, for the caller to leave with the back key. `allow`: a package
  // that may be in front as well (Android's share sheet, while its copy is used).
  private async linkHealth(allow?: string): Promise<boolean> {
    const guard = await this.guardPresence();
    if (guard !== false) {
      if (await this.systemDialog())
        throw new AppChannelError("app_crashed", undefined, "system_dialog");
      if ((await this.driver.foregroundPackage()) !== "com.android.browser")
        await this.assertNoBlocker(guard);
    }
    const foreground = await this.driver.foregroundPackage();
    return foreground === null || foreground === this.contract.package || foreground === allow;
  }
  // Presses back, a bounded number of times, until this App is in front again. Every press is
  // preceded by `linkHealth`: nothing is pressed on a blocker or a system dialog. An App that
  // stays in front is a crash, as it is outside the link read.
  private async backToApp(): Promise<void> {
    let origin: string | null = null;
    for (let press = 1; press <= FOREIGN_BACK_PRESSES; press += 1) {
      if (await this.linkHealth()) return;
      if (this.features.earlyBackReturn) origin ??= await this.driver.foregroundPackage();
      await this.backFromPackage(origin);
    }
    if (!(await this.linkHealth()))
      throw new AppChannelError("app_crashed", undefined, "foreground_other");
  }
  // Up to the time Android's clipboard preview stays (`COPY_SETTLE_MS`), whether a title of
  // `titles` shows on the panel.
  private async waitForTitle(contract: SourcePath, titles: ReadonlySet<string>): Promise<void> {
    const deadline = this.now().getTime() + COPY_SETTLE_MS;
    for (;;) {
      const visible = contract.itemTitle
        ? (await this.driver.find(contract.itemTitle)).map((element) => shown(element).trim())
        : titleItems(await this.snapshot(), contract).map(({ item }) => item.title);
      if (visible.some((text) => text !== null && titles.has(text))) return;
      if (this.now().getTime() >= deadline) return;
      await this.pause(this.timings.lookupPollMs);
    }
  }
  // The row of `title` on the panel now. A title is known by its place where the screen still
  // has a view there with its text, else as the n-th view with its text, n counted in the export
  // it was found in. Up to the time Android's clipboard preview may hide it.
  private async linkRow(
    contract: SourcePath,
    title: { node: UiNode; item: Citation },
    titles: readonly UiNode[],
  ): Promise<UiElement | undefined> {
    if (contract.cards) {
      // Returning from a page can shift the sheet. Bind the current clickable view to
      // the same fitted card, including its site. An ambiguous match is never opened.
      const panel = await this.snapshot();
      const matches = titleItems(panel, contract).filter(({ item }) =>
        sameCitation(item, title.item),
      );
      const atBounds = matches.filter(
        ({ node }) =>
          node.bounds && JSON.stringify(node.bounds) === JSON.stringify(title.node.bounds),
      );
      const match =
        atBounds.length === 1 ? atBounds[0] : matches.length === 1 ? matches[0] : undefined;
      if (!match?.node.bounds) return undefined;
      const node = match.node;
      const selector = { className: node.className, clickable: true };
      const candidates =
        this.features.targetedReads && this.driver.inSnapshot
          ? this.driver.inSnapshot(panel, selector, true)
          : await this.driver.find(selector, this.features.targetedReads);
      const rows = candidates.filter(
        (row) =>
          JSON.stringify(row.bounds) === JSON.stringify(node.bounds) &&
          row.desc === node.desc &&
          row.text === node.text &&
          row.resourceId === node.resourceId,
      );
      return rows.length === 1 ? rows[0] : undefined;
    }
    const text = shown(title.node).trim();
    // When the target still occupies its previous bounds, a narrow native selector is
    // sufficient. A changed or duplicated row takes the full current-screen matching path.
    if (this.features.targetedReads && this.driver.findAt) {
      const row = await this.driver.findAt(contract.itemTitle!, title.node);
      if (row) return row;
    }
    const nth = titles.filter((node) => shown(node).trim() === text).indexOf(title.node);
    const deadline = this.now().getTime() + COPY_SETTLE_MS;
    for (;;) {
      const found = (
        await this.driver.find(contract.itemTitle!, this.features.targetedReads)
      ).filter((element) => shown(element).trim() === text);
      if (this.features.targetedReads && found.length > 1) {
        const atBounds = found.filter(
          (element) =>
            title.node.bounds &&
            JSON.stringify(element.bounds) === JSON.stringify(title.node.bounds),
        );
        return atBounds.length === 1 ? atBounds[0] : undefined;
      }
      const row =
        found.find(
          (element) => JSON.stringify(element.bounds) === JSON.stringify(title.node.bounds),
        ) ?? found[nth];
      if (row || this.now().getTime() >= deadline) return row;
      await this.pause(this.timings.lookupPollMs);
    }
  }
  // Some clipboard providers briefly return an empty string during a copy. It cannot
  // be the required URL. Keep the original baseline through that gap: a return to
  // the previous row's URL must still count as an unchanged copy, not a fresh one.
  private async clipboardAfterCopy(previous: string): Promise<string> {
    for (let read = 1; ; read += 1) {
      const text = (await this.driver.readClipboard()).trim();
      if (text && text !== previous) return text;
      if (read >= LINK_CLIPBOARD_READS) return text || previous;
      await this.pause(this.timings.lookupPollMs);
    }
  }
  // Leaves a source's page for the panel. The back key from the page leads straight back to the
  // panel as it was left (real device, Doubao 15.7.0); a share sheet still open takes a press of
  // its own. Returns whether the page is gone and the panel back.
  private async leaveLinkPage(contract: SourcePath, links: SourceLinks): Promise<boolean> {
    let gone = false;
    if (!("back" in links.close)) {
      const close = await this.waitForControl(links.close, 0);
      if (close) {
        // As every press of the back key below: nothing is tapped on a crash or blocker.
        await this.assertHealthy();
        await this.driver.tap(close);
        gone = await this.waitGone(links.page, this.timings.stepTimeoutMs);
      }
    }
    if (!gone && (await this.visible(links.page)))
      await this.backOutOf(links.page, true, [contract.panel, this.contract.completion.marker]);
    // The first close can land on the share-sheet animation. Recover here, not
    // in final cleanup (which also closes the list and abandons all remaining rows).
    if (
      this.contract.platformCode === "doubao" &&
      !("back" in links.close) &&
      !this.stopping?.aborted &&
      (await this.visible(links.page))
    ) {
      await this.assertHealthy();
      const close = await this.waitForControl(links.close, 0);
      if (close && (await this.visible(links.page)) && !(await this.visible(contract.panel))) {
        await this.assertHealthy();
        await this.driver.tap(close);
        await this.waitGone(links.page, this.timings.stepTimeoutMs);
      }
    }
    if (await this.visible(links.page)) return false;
    if (this.reopenRule(links)) return this.visible(contract.panel);
    return (await this.waitForControl(contract.panel, this.timings.stepTimeoutMs)) !== undefined;
  }
  // The open source list, read to its end, and the keyword line of its panel.
  private async readOpenList(
    contract: SourcePath,
    entryText: string,
  ): Promise<{ items: Citation[]; partial?: true }> {
    let root = await this.snapshot();
    const stateIndex = this.queryStates.length;
    this.queryStates.push(contract.searchQueries ? "unreadable" : "unknown");
    const observeQueries = (panel: UiNode) => {
      const queries = searchQueries(panel, contract);
      if (queries === null) return;
      this.queryStates[stateIndex] = queries.length ? "available" : "empty";
      this.rememberQueries(
        queries,
        contract.via !== undefined || contract.inlineFootnotes !== undefined,
      );
    };
    let items = citationItems(root, contract);
    observeQueries(root);
    // A panel can show its title before its list. An entry that opened a panel leads to sources:
    // a list that stays unreadable is not saved as "this answer shows no sources". Only an App
    // that states the number itself can say there are none (the count check below).
    const countedDoubao =
      this.contract.platformCode === "doubao" &&
      contract.count?.from === "entry" &&
      Number(new RegExp(contract.count.pattern, "u").exec(entryText)?.[1]) > 0;
    const listDeadline =
      this.now().getTime() + this.timings.stepTimeoutMs * (countedDoubao ? 2 : 1);
    while (items.length === 0 && this.now().getTime() < listDeadline) {
      await this.pause(this.timings.lookupPollMs);
      if (countedDoubao) {
        await this.assertHealthy();
        if (this.stopping?.aborted || !(await this.visible(contract.panel))) break;
      }
      root = await this.snapshot();
      items = citationItems(root, contract);
      observeQueries(root);
    }
    if (items.length === 0 && !contract.count) throw changed("source_list_empty");
    // The stated number is read while the panel is still at its top: where the App shows it in
    // a row of the list itself, that row has scrolled away by the time the list is read to its
    // end (real device, Doubao 15.7.0).
    const statedIn = (tree: UiNode, selector: Selector) => {
      const node = findNodes(tree, selector)[0];
      return node ? shown(node) : "";
    };
    const statedAtTop =
      contract.count?.from === "panel" ? statedIn(root, contract.count.selector) : "";
    if (statedAtTop) this.noteStated(contract, statedAtTop);
    // Scroll the list until swipes no longer move it. One swipe without effect is not the end
    // of the list (a drag can land while a panel is still settling), two in a row are.
    let complete = items.length === 0;
    let unmoved = 0;
    for (let swipe = 0; swipe < (contract.maxSwipes ?? 10) && !complete; swipe += 1) {
      await this.driver.swipe(
        "up",
        1,
        unionBounds(
          contract.cards
            ? cardNodes(root, contract.cards.from)
            : findNodes(root, contract.itemTitle!),
        ),
      );
      const later =
        this.contract.platformCode === "doubao" && contract.count
          ? await this.snapshotAtRest()
          : await this.snapshot();
      if (layoutSignature(later) === layoutSignature(root)) {
        unmoved += 1;
        complete = unmoved >= SOURCE_LIST_END_SWIPES;
        // A paged list can look stationary twice while the next slice is loading.
        // Allow one more settled read, still inside the reviewed maxSwipes budget.
        if (
          complete &&
          countedDoubao &&
          this.statedSources !== undefined &&
          items.length < this.statedSources &&
          !this.stopping?.aborted
        ) {
          await this.pause(this.timings.completionPollMs);
          await this.assertHealthy();
          if (!(await this.visible(contract.panel))) throw changed("source_panel_not_opened");
          const refreshed = await this.snapshotAtRest();
          const merged = mergeWindows(items, citationItems(refreshed, contract), sameCitation);
          if (merged.length > items.length) {
            items = merged;
            root = refreshed;
            unmoved = 0;
            complete = false;
            continue;
          }
        }
      } else {
        unmoved = 0;
        items = mergeWindows(items, citationItems(later, contract), sameCitation);
      }
      root = later;
    }
    // A task with a `citationRule` keeps the part that was read: the App's own number says how
    // much of the list it is. More rows than that number is still a list read wrongly.
    if (contract.count?.from === "panel" && !statedAtTop)
      this.noteStated(contract, statedIn(root, contract.count.selector));
    if (this.statedSources !== undefined && items.length > 0) {
      if (items.length === this.statedSources) complete = true;
      else if (items.length < this.statedSources) return { items, partial: true };
    }
    // A list that is still growing after the allowed swipes is not saved as if it were whole.
    if (!complete) throw changed("source_list_still_moving");
    // Nor is a list whose length differs from the number the App itself states.
    if (contract.count) {
      const stated =
        contract.count.from === "entry"
          ? entryText
          : statedAtTop || statedIn(root, contract.count.selector);
      const number = new RegExp(contract.count.pattern, "u").exec(stated)?.[1];
      if (number === undefined || Number(number) !== items.length)
        throw new AppChannelError("app_contract_changed", undefined, "citation_count", {
          stated: number === undefined ? -1 : Number(number),
          read: items.length,
        });
    }
    return { items };
  }
  // The source entry opened a screen in between (the tool steps of the answer) whose rows lead
  // to one source list each: every such row is opened, its list read to its end and left again,
  // and the lists are joined. Every back press on the way is preceded by a look for a crash or
  // blocker.
  private async readThrough(
    contract: SourcePath,
    via: NonNullable<SourcePath["via"]>,
    entryText: string,
  ): Promise<Sources> {
    const close = async (
      screen: { panel: Selector; close: typeof via.close },
      // Leaving a list must bring the screen in between back.
      back?: Selector,
    ) => {
      if ("back" in screen.close)
        await this.backOutOf(screen.panel, true, [back ?? this.contract.completion.marker]);
      else await this.driver.tap(await this.require(screen.close));
      if (
        !(await this.waitGone(screen.panel, this.timings.stepTimeoutMs)) ||
        (back !== undefined && !(await this.waitFor(back, this.timings.stepTimeoutMs)))
      )
        throw changed("source_panel_not_closed");
    };
    // From here on a back key or a close control is used on the way back to the conversation.
    this.sourceStepsOpened = true;
    if (via.expandEntry) await this.expandToolSummary(contract.entry, via, entryText);
    // The rows as the screen shows them once it has opened, each text once. The screen is not
    // scrolled: a row that is further down is not opened. A screen can show its title before
    // its rows, as a source panel can, so the rows are taken from an export of the screen at
    // rest: read from the first look, rows that were not there yet would be left out, and with
    // none there the answer would be recorded as showing no sources.
    const allRows = [
      ...new Set(
        findNodes(await this.snapshotAtRest(), via.item)
          .map((node) => node.text)
          .filter((text) => text.trim() !== ""),
      ),
    ];
    const rows = allRows.slice(0, via.maxItems ?? VIA_ITEMS);
    if (via.queryPrefix !== undefined) {
      const prefix = via.queryPrefix;
      const keywords = allRows
        .filter((row) => row.trim().startsWith(prefix))
        .map((row) => row.trim().slice(prefix.length).trim())
        .filter(Boolean);
      if (keywords.length) this.rememberQueries(keywords, true);
    }
    // Steps, but none that leads to sources: this answer shows none.
    if (rows.length === 0) {
      await close(via);
      return { citations: [], searchQueries: null, status: "absent" };
    }
    // A row that leads to sources is there: the answer was written with a web search, whatever
    // becomes of reading the lists.
    this.sourceRowSeen = true;
    const citations: Citation[] = [];
    for (const row of rows) {
      // Lists were opened and left since the screen was last looked at for a crash or blocker
      // (a notice can answer just that): a row is not tapped on or under one.
      await this.assertHealthy();
      const element = await this.sourceRow(via.item, row);
      if (
        !(await this.openSourcePanel(contract, contract.panel, () => this.driver.tap(element)))
          .ready
      )
        throw changed("source_panel_not_opened");
      const list = await this.readOpenList(contract, "");
      // A source that several lists show is kept once.
      for (const item of list.items)
        if (!citations.some((kept) => sameCitation(kept, item))) citations.push(item);
      await close(contract, via.panel);
    }
    await close(via);
    return {
      citations,
      searchQueries: this.observedQueries,
      queryAvailability: this.observedAvailability,
      status: citations.length ? "read" : "absent",
      partial: allRows.length > rows.length,
    };
  }
  // Kimi reopens its thinking sheet at the last scroll position. Its sticky header is
  // over the list: a text exported under that header cannot yet be tapped.
  private async expandToolSummary(
    entry: Selector,
    via: NonNullable<SourcePath["via"]>,
    entryText: string,
  ): Promise<void> {
    const summary = { ...entry, text: entryText };
    if (!entryText.trim()) throw changed("required_view_missing");
    let root = await this.snapshotAtRest();
    for (let swipes = 0; ; swipes += 1) {
      const panels = findNodes(root, via.panel);
      const header = panels.length === 1 ? panels[0]!.parent : undefined;
      const sheet = header?.parent?.bounds;
      const top = header?.bounds?.bottom;
      if (!sheet || top === undefined || sheet.bottom <= top)
        throw changed("required_view_missing");
      const inBody = (node: UiNode) =>
        node.bounds !== null && (node.bounds.top + node.bounds.bottom) / 2 > top;
      if (findNodes(root, via.item).some(inBody)) return;
      if (findNodes(root, summary).some(inBody)) {
        await this.driver.tap(await this.require(summary));
        return;
      }
      if (swipes >= (via.expandSwipeMax ?? 0)) throw changed("required_view_missing");
      await this.assertHealthy();
      await this.driver.swipe("down", 1, { ...sheet, top });
      const next = await this.snapshotAtRest();
      if (layoutSignature(next) === layoutSignature(root)) throw changed("required_view_missing");
      root = next;
    }
  }
  // One export of a screen that has just opened, taken once it has stopped changing: two
  // exports one lookup interval apart that show the same views at the same places. When the
  // step time is up the last export is taken as it is.
  private async snapshotAtRest(timeoutMs = this.timings.stepTimeoutMs): Promise<UiNode> {
    const deadline = this.now().getTime() + timeoutMs;
    let root = await this.snapshot();
    for (;;) {
      await this.pause(this.timings.lookupPollMs);
      const later = await this.snapshot();
      if (layoutSignature(later) === layoutSignature(root) || this.now().getTime() >= deadline)
        return later;
      root = later;
    }
  }
  // The row of the screen between entry and source list that shows `text`: the first view the
  // contract's `item` selector finds whose text is exactly that (rows with the same text were
  // taken once). The row's text comes from the screen and is compared here; it is never made
  // part of a lookup expression, where a backslash or a quote in a search keyword would have to
  // survive the quoting of the device's selector syntax.
  private async sourceRow(item: Selector, text: string): Promise<UiElement> {
    const look = async (): Promise<UiElement | undefined> => {
      const deadline = this.now().getTime() + this.timings.stepTimeoutMs;
      for (;;) {
        const row = (await this.driver.find(item)).find((element) => element.text === text);
        if (row || this.now().getTime() >= deadline) return row;
        await this.pause(this.timings.lookupPollMs);
      }
    };
    // As with any required view (`require`): a crash or blocker has its own class, a declared
    // popup is closed, and only then is the missing row a contract change.
    let row = await look();
    if (!row) {
      await this.assertHealthy();
      if (await this.dismissPopups()) row = await look();
    }
    if (!row) throw changed("required_view_missing");
    return row;
  }
  private async waitForBackInterval(): Promise<void> {
    const remaining = this.lastBackAt + PANEL_BACK_WAIT_MS - this.now().getTime();
    if (remaining > 0) await this.pause(remaining);
  }

  // A later return, even from a different page, must recheck what is still in front after
  // the interval. A slow or unsuccessful observation can never authorize a second keypress.
  private async backAndWait(
    canPress: () => Promise<boolean>,
    arrived: () => Promise<boolean>,
    healthyAfter: () => Promise<unknown>,
  ): Promise<void> {
    if (!this.features.earlyBackReturn) {
      await this.driver.back();
      await this.pause(PANEL_BACK_WAIT_MS);
      return;
    }
    await this.waitForBackInterval();
    if (!(await canPress())) return;
    await this.driver.back();
    this.lastBackAt = this.now().getTime();
    for (;;) {
      if (await arrived()) break;
      const remaining = this.lastBackAt + PANEL_BACK_WAIT_MS - this.now().getTime();
      if (remaining <= 0) break;
      await this.pause(Math.min(this.timings.lookupPollMs, remaining));
    }
    await healthyAfter();
  }

  private async backFromView(view: Selector, expected: readonly Selector[]): Promise<void> {
    await this.backAndWait(
      async () => {
        await this.assertHealthy();
        return this.visible(view);
      },
      async () => {
        if (await this.visible(view)) return false;
        for (const marker of expected) if (await this.visible(marker)) return true;
        return false;
      },
      () => this.assertHealthy(),
    );
  }

  private async backFromPackage(origin: string | null, intermediate?: string): Promise<void> {
    const check = async () => {
      await this.linkHealth(); // Crash and blocker classification also applies in the resolver.
      const foreground = await this.driver.foregroundPackage();
      if (
        foreground !== null &&
        foreground !== this.contract.package &&
        foreground !== origin &&
        foreground !== intermediate
      )
        throw new AppChannelError("app_crashed", undefined, "foreground_other");
      return foreground;
    };
    await this.backAndWait(
      async () => origin !== null && origin !== this.contract.package && (await check()) === origin,
      async () => {
        const foreground = await this.driver.foregroundPackage();
        return foreground === this.contract.package || foreground === intermediate;
      },
      check,
    );
  }

  // Some panels need one press to collapse and a second to close. Early return requires the
  // covering view to disappear and a reviewed marker of the destination to come back.
  private async backOutOf(
    panel: Selector,
    lookFirst = false,
    expected: readonly Selector[] = [this.contract.completion.marker],
  ): Promise<void> {
    for (let press = 1; press <= PANEL_BACK_PRESSES; press += 1) {
      if (!this.features.earlyBackReturn && lookFirst) await this.assertHealthy();
      await this.backFromView(panel, expected);
      if (!(await this.visible(panel))) return;
    }
  }
  // After the read of a source path that failed, or a read of its links that did not end on its
  // panel: leaves what the read left open, by the contract's own way of closing it and then by
  // the back key: a source's page first where the path reads links, then the path's source
  // panel, then the screen between entry and panel where it declares one. The screens of the
  // contract's other paths are not this read's to leave. Nothing is pressed while neither is on
  // screen, and the back key is not pressed on a crash or blocker screen (the caller has looked
  // for one right before this; every press looks again, since seconds pass between them). Best
  // effort, never throws: whether both are gone and the conversation back is decided by the
  // caller. Returns whether one of them was on screen, that is whether something was done and
  // time has passed.
  async closeSourcePanel(contract: SourcePath): Promise<boolean> {
    let found = false;
    try {
      // A source's page, where links are read, is over the panel and is left first.
      const screens = [
        ...(contract.links ? [{ panel: contract.links.page, close: contract.links.close }] : []),
        contract,
        ...(contract.via ? [contract.via] : []),
      ];
      for (const [index, screen] of screens.entries()) {
        // The screen in between needs a moment to show again after the panel over it was left.
        const shown = found
          ? await this.waitFor({ ...screen.panel, pick: "first" }, this.timings.stepTimeoutMs)
          : await this.visible(screen.panel);
        if (!shown) continue;
        found = true;
        if (!("back" in screen.close)) {
          const close = await this.waitForControl(screen.close, 0);
          if (close) {
            if (this.features.earlyBackReturn) await this.assertHealthy();
            await this.driver.tap(close);
            if (await this.waitGone(screen.panel, this.timings.stepTimeoutMs)) continue;
          }
        }
        await this.backOutOf(screen.panel, true, [
          screens[index + 1]?.panel ?? this.contract.completion.marker,
        ]);
        // A source panel that stays is on top of whatever else is open: nothing more is pressed.
        if (await this.visible(screen.panel)) break;
      }
    } catch {
      // The caller's own checks decide.
      return true;
    }
    return found;
  }
  // Whether a source panel, or a screen between entry and panel, of any of the contract's
  // source paths is on screen. The views of the conversation under an open panel can still be
  // in the hierarchy, so "the end of the answer is visible" does not answer this.
  async sourcePanelOpen(): Promise<boolean> {
    for (const path of sourcePaths(this.contract))
      if (
        (await this.visible(path.panel)) ||
        (path.via !== undefined && (await this.visible(path.via.panel))) ||
        (path.links !== undefined && (await this.visible(path.links.page)))
      )
        return true;
    return false;
  }

  private processPanelTapped = false;

  // A separate tool history at the *start* of a Yuanbao answer. Never follow links
  // here: the footer source list is the only authority for citations.
  async readProcessQueries(sentText: string): Promise<string[]> {
    const rule = this.contract.searchState?.processPanel;
    if (!rule) return [];
    const panel = { text: rule.panel, className: "android.widget.TextView" };
    const expand = { desc: rule.expand, className: "android.view.View" };
    const detail = { desc: rule.detail, className: "android.view.View" };
    const count = new RegExp(`^(?:${rule.count})$`, "u");
    const query = new RegExp(`^(?:${rule.query})$`, "u");
    const unique = (root: UiNode, selector: Selector) => {
      const matches = findNodes(root, selector);
      return matches.length === 1 ? matches[0] : undefined;
    };
    // Do not act on a stale sheet or on another message's tool header.
    await this.assertHealthy();
    if (await this.visible(panel)) throw changed("answer_end_not_visible");
    // A tall answer can export identical text and clipped bounds on many consecutive
    // screens. Only check for a stationary layout once the sent question itself is visible.
    let atQuestion: string | undefined;
    for (let swipe = 0; ; swipe++) {
      await this.assertHealthy();
      const root = await this.snapshot();
      const texts = [...descendants(root)].filter((node) => node.text.trim());
      const question = texts.findIndex((node) => squash(node.text) === squash(sentText));
      if (question >= 0) {
        const layout = layoutSignature(root);
        if (layout === atQuestion || swipe === rule.maxSwipes) {
          const summary = unique(root, {
            text: rule.summary,
            className: "android.widget.TextView",
          });
          if (!summary?.parent?.clickable || texts[question + 1] !== summary) return [];
          const toggle = unique(root, expand);
          if (toggle?.parent === summary.parent) {
            await this.assertHealthy();
            await this.driver.tap(await this.requireControl(expand));
            if (!(await this.waitForControl(detail, this.timings.stepTimeoutMs))) return [];
          }
          break;
        }
        atQuestion = layout;
      }
      if (swipe >= rule.maxSwipes) return [];
      await this.driver.swipe("down", 1);
    }
    await this.assertHealthy();
    const root = await this.snapshotAtRest();
    const entry = unique(root, detail);
    if (!entry?.parent?.clickable) return [];
    const counts = entry.parent.children.flatMap(
      (node) => count.exec(node.text.trim())?.slice(1) ?? [],
    );
    const expected = Number(counts[0]);
    if (counts.length !== 1 || !Number.isSafeInteger(expected) || expected < 1 || expected > 32)
      return [];
    await this.assertHealthy();
    const button = await this.requireControl(detail);
    this.processPanelTapped = true;
    await this.driver.tap(button);
    if (!(await this.waitForControl(panel, this.timings.stepTimeoutMs))) return [];
    await this.assertHealthy();
    const sheet = await this.snapshotAtRest();
    const heading = unique(sheet, panel);
    if (!heading) return [];
    const nodes = [...descendants(sheet)];
    const terms: string[] = [];
    for (const node of nodes.slice(nodes.indexOf(heading) + 1)) {
      if (node.className !== "android.widget.TextView" || node.clickable || node.parent?.clickable)
        continue;
      const text = node.text.trim();
      const term = query.exec(text)?.[1]?.trim();
      if (term && !count.test(text) && term.length <= 500) terms.push(term);
    }
    return terms.length === expected ? [...new Set(terms)] : [];
  }

  async restoreAfterProcess(): Promise<void> {
    const rule = this.contract.searchState?.processPanel;
    if (!rule) return;
    const panel = { text: rule.panel, className: "android.widget.TextView" };
    await this.assertHealthy();
    if (await this.visible(panel)) {
      if (!this.processPanelTapped) throw changed("answer_end_not_visible");
      await this.backFromView(panel, [{ desc: rule.detail }]);
      if (!(await this.waitGone(panel, this.timings.stepTimeoutMs)))
        throw changed("answer_end_not_visible");
    }
    await this.assertHealthy();
    if (!(await this.revealEnd()) && !(await this.endVisible(this.timings.stepTimeoutMs)))
      throw changed("answer_end_not_visible");
    if (await this.visible(panel)) throw changed("answer_end_not_visible");
  }

  searchState(
    roots: readonly UiNode[],
    queries: string[] | null,
    availability: AppQueryAvailability,
  ): NonNullable<AppRecord["searchState"]> {
    const markers = this.contract.searchState;
    const shown = (selector: Selector | undefined) =>
      selector !== undefined && roots.some((root) => findNodes(root, selector).length > 0);
    const state = (on: Selector | undefined, off: Selector | undefined) =>
      shown(on) ? "on" : shown(off) ? "off" : "unknown";
    const webSearch =
      this.sourceRowSeen || (markers?.processPanel && queries?.length)
        ? "on"
        : state(markers?.webSearchOn, markers?.webSearchOff);
    let queryAvailability = availability;
    if (queryAvailability === "unknown") {
      if (markers?.queriesNotExposed) queryAvailability = "not_exposed";
      else if (webSearch === "off") queryAvailability = "empty";
    }
    return {
      webSearch,
      deepThinking: state(markers?.deepThinkingOn, markers?.deepThinkingOff),
      searchQueries: queries?.length ? queries : queryAvailability === "empty" ? [] : null,
      queryAvailability,
    };
  }

  // A driver command failed: is the device gone, the App gone, or did the screen change?
  async classifyDriverFailure(): Promise<AppFailureCode> {
    try {
      const foreground = await this.driver.foregroundPackage();
      return foreground !== null && foreground !== this.contract.package
        ? "app_crashed"
        : "app_contract_changed";
    } catch {
      return "device_offline";
    }
  }
  // Pre-recording checks and the login probe have no attempt record. Still classify a missing
  // view against the visible gate before deciding how to leave the session.
  async preflightFailure(error: unknown): Promise<AppFailureCode | undefined> {
    const code =
      error instanceof AppChannelError
        ? error.code
        : error instanceof DriverError
          ? await this.classifyDriverFailure()
          : undefined;
    return code === "app_contract_changed" ? ((await this.blockingState())?.code ?? code) : code;
  }
  // The crash or blocker the screen shows right now, if any. Asked before a failure is recorded
  // as a contract change: a view goes missing just the same when a rate-limit notice, a
  // verification screen or the launcher has taken the place of the conversation. A screen that
  // cannot be looked at keeps the class it had. Visibility only.
  async blockingState(): Promise<AppChannelError | undefined> {
    if (this.observedBlocker) return this.observedBlocker;
    try {
      await this.assertHealthy();
      return undefined;
    } catch (error) {
      return error instanceof AppChannelError ? error : undefined;
    }
  }
  // After `app_crashed`: close the App through the system dialog when it shows one, otherwise
  // stop it, so the next attempt starts it fresh.
  async closeCrashedApp(): Promise<void> {
    if (this.observedBlocker) return;
    try {
      const dialog = await this.systemDialog();
      if (dialog?.close) await this.driver.tap(dialog.close);
      else await this.driver.terminateApp(this.contract.package);
    } catch {
      // Best effort: the next attempt's own checks decide.
    }
  }
  // Screenshot and hierarchy of the final or failing screen. Best effort: a part that cannot be
  // taken is null.
  async capture(directory: string, screenshotName: "final.png" | "failure.png") {
    let screenshot: FileEvidence | null = null;
    let uiDump: FileEvidence | null = null;
    let root: UiNode | undefined;
    try {
      const path = join(directory, screenshotName);
      await this.driver.screenshot(path);
      screenshot = await fileEvidence(path);
    } catch {
      screenshot = null;
    }
    try {
      const xml = await this.driver.hierarchy();
      const path = join(directory, "ui.xml");
      await writeFile(path, xml, { mode: 0o600, flag: "wx" });
      uiDump = await fileEvidence(path);
      root = parseHierarchy(xml);
    } catch {
      root = undefined;
    }
    return { screenshot, uiDump, root };
  }
  // The screen and hierarchy where the link read stopped because the list did not move, as
  // `links-stop.png` and `links-stop.xml` in the record directory: private, created once, never
  // replaced (as `capture`). Best effort: a part that cannot be taken is null, and nothing here
  // fails the read or the sample.
  async captureLinkStop(directory: string): Promise<NonNullable<AppRecord["linkStop"]>> {
    let screenshot: FileEvidence | null = null;
    let hierarchy: FileEvidence | null = null;
    try {
      const path = join(directory, "links-stop.png");
      await this.driver.screenshot(path);
      screenshot = await fileEvidence(path);
    } catch {
      screenshot = null;
    }
    try {
      const path = join(directory, "links-stop.xml");
      await writeFile(path, await this.driver.hierarchy(), { mode: 0o600, flag: "wx" });
      hierarchy = await fileEvidence(path);
    } catch {
      hierarchy = null;
    }
    return { screenshot, hierarchy };
  }
  async leave(failure?: AppFailureCode | null): Promise<void> {
    // HOME is an input too. Keep a known gate on screen for the operator, even when a later
    // failure writing evidence obscures its original classification.
    if (!this.observedBlocker && !BLOCKER_ORDER.some((code) => code === failure))
      await this.driver.home().catch(() => undefined);
    await this.driver.close().catch(() => undefined);
  }
}

interface Prepared {
  serial: string;
  actual: DeviceActual;
  appVersion: string;
  contract: AppContract;
  driver: DeviceDriver;
}
interface Progress {
  // The task's answer mode passed its last look before the send. Stays false without a mode.
  answerModeConfirmed: boolean;
  sendIntentStarted: boolean;
  attemptedTap: boolean;
  sentAt: Date | null;
  completedAt: Date | null;
  answerText: string | null;
  citations: Citation[];
  searchQueries: string[] | null;
  queryAvailability: AppQueryAvailability;
  citationsPartial: boolean;
  // How the source read ended; null until it has ended. `lists` only where the contract
  // declares several source paths: how each of them ended, in the order they were read.
  // `failed`: the read of a path, or of one of several, did not get through.
  sources: {
    status: NonNullable<AppRecord["citationsStatus"]>;
    issue?: string;
    lists?: CitationList[];
    // One path of a task with a `citationRule` that was not read to its end.
    stated?: number;
    failed: boolean;
  } | null;
  snapshots: UiNode[];
}

// Self-check reasons that are not failure classes map to the class that stops the binding.
function checkFailure(reason: CheckReason | undefined): AppFailureCode {
  return reason === undefined || reason === "app_not_installed" || reason === "login_probe_failed"
    ? "app_contract_unverified"
    : reason;
}

export class AppAdapter {
  private readonly timings: AdapterTimings;
  private readonly now: () => Date;
  private readonly sleep: Sleep;
  private readonly newAnswerId: () => string;
  private readonly log: Log;
  // Device -> the text this run last read from its clipboard. The clipboard is one per device
  // and outlives a conversation and an App, so a copy control that did nothing leaves the text
  // of an earlier answer there.
  private readonly lastCopied = new Map<string, string>();

  constructor(private readonly options: AppAdapterOptions) {
    this.timings = { ...DEFAULT_TIMINGS, ...options.timings };
    this.now = options.now ?? (() => new Date());
    this.sleep = options.sleep ?? realSleep;
    this.newAnswerId = options.newAnswerId ?? randomUUID;
    this.log = options.log ?? (() => undefined);
  }

  // Device online and as declared, installed version reviewed, contract usable, session open.
  // A failure here means no attempt: nothing is recorded and nothing is sent.
  private async prepare(
    binding: ResolvedBinding,
    leased: boolean,
    lockedSerial?: string,
    answerMode?: AppAnswerMode,
  ): Promise<Prepared> {
    const { inspector } = this.options;
    let serial: string;
    let installedAppVersion: string;
    let actual: DeviceActual = binding.device;
    if (leased) {
      // Already leased. Only inspect the target and use its real facts; a trial-specific
      // difference in timezone, ABI etc. is not a reason to reject a task.
      const device = (await inspector.inspectAll(binding.device.id)).get(binding.device.id);
      if (!device?.serial || !device.actual)
        throw new AppChannelError("device_offline", "pre_send");
      actual = device.actual;
      serial = device.serial;
      if (lockedSerial !== undefined && serial !== lockedSerial)
        throw new AppChannelError("device_offline", "pre_send");
      const installed = await inspector.installedAppVersion(
        binding.device.id,
        binding.package,
        serial,
      );
      if (!installed || !binding.enabled)
        throw new AppChannelError("app_contract_unverified", "pre_send");
      installedAppVersion = installed;
    } else {
      const [result] = await checkBindings({ bindings: [binding], inspector });
      if (!result || result.status !== "pass" || !result.adbSerial || !result.installedAppVersion)
        throw new AppChannelError(checkFailure(result?.reason), "pre_send");
      serial = result.adbSerial;
      installedAppVersion = result.installedAppVersion;
    }
    const contract = await this.options.contracts.verified(binding, {
      installedAppVersion,
      deviceLocale: actual.locale,
      now: this.now(),
    });
    // The control plane hands a task with a mode only to a binding that reported the control,
    // so this is a contract that lost its `answerModes` since the last report. The App is not
    // opened for a question that could not be sent.
    if (answerMode !== undefined && contract.answerModes === undefined)
      throw new AppChannelError("answer_mode_unconfirmed", "pre_send", "answer_modes_undeclared");
    try {
      const driver = await this.options.drivers.open({
        deviceId: binding.device.id,
        serial,
        ...(lockedSerial !== undefined ? { lockedSerial } : {}),
      });
      return {
        serial,
        actual,
        appVersion: installedAppVersion,
        contract,
        driver,
      };
    } catch (error) {
      if (!(error instanceof DriverError)) throw error;
      // The device answers adb but no automation session could be opened on it.
      this.log({
        event: "app_driver_session_failed",
        device: binding.device.id,
        platform: binding.platformCode,
      });
      throw new AppChannelError("device_offline", "pre_send");
    }
  }

  readonly collect: AttemptRunner = async (request) => {
    const { binding, batchId, questionText } = request;
    const { store } = this.options;
    const identity = { batchId, device: binding.device.id, platform: binding.platformCode };

    let prepared: Prepared;
    try {
      prepared = await this.prepare(
        binding,
        request.task !== undefined,
        request.lockedSerial,
        request.answerMode,
      );
    } catch (error) {
      if (request.task && error instanceof AppSetupError && error.code === "adb_unavailable") {
        this.log({ event: "app_attempt_skipped", ...identity, failureCode: "device_offline" });
        return {
          answerId: null,
          status: "failed",
          failureCode: "device_offline",
          phase: "pre_send",
        };
      }
      if (!(error instanceof AppChannelError)) throw error;
      this.log({
        event: "app_attempt_skipped",
        ...identity,
        failureCode: error.code,
        ...(error.cause !== undefined ? { cause: error.cause } : {}),
      });
      return {
        answerId: null,
        status: "failed",
        failureCode: error.code,
        phase: "pre_send",
        ...(error.cause !== undefined ? { failureCause: error.cause } : {}),
      };
    }
    const { serial, actual, appVersion, contract, driver } = prepared;
    const screen = new Screen(
      driver,
      contract,
      this.timings,
      this.now,
      this.sleep,
      request.signal,
      request.task ? request.signal : request.stopping,
      this.options.features,
    );
    const screenshotSkip = !this.options.features?.longScreenshot
      ? "disabled"
      : !contract.longScreenshot
        ? "layout_missing"
        : contract.locale !== actual.locale || !contract.appVersions.includes(appVersion)
          ? "layout_mismatch"
          : null;
    if (!screenshotSkip && contract.longScreenshot) {
      screen.longScreenshot = new LongScreenshot(
        screen,
        contract.longScreenshot,
        request.stopping ? AbortSignal.any([request.signal, request.stopping]) : request.signal,
      );
    }
    let restarted = false;
    const retryBeforeSend = async (work: () => Promise<void>, progress?: Progress) => {
      try {
        await work();
      } catch (error) {
        if (
          restarted ||
          progress?.sendIntentStarted ||
          request.signal.aborted ||
          request.stopping?.aborted ||
          !screen.driver.sessionInvalid ||
          !screen.driver.restartSession
        )
          throw error;
        restarted = true;
        // The same question retains its last Back time and recording directory. AppiumDriver
        // supplies a fresh handle, so even pre-send elements and window bounds are gone.
        screen.driver = await screen.driver.restartSession();
        // ask() normally runs after a warm-up, including when the recorder is disabled.
        if (progress) await screen.warmUp();
        await work();
      }
    };

    // An App that does not come up is like a failed pre-check: nothing was recorded or sent, so
    // there is no record and no answer ID.
    try {
      await retryBeforeSend(() => screen.warmUp());
    } catch (error) {
      const failureCode = await screen.preflightFailure(error);
      if (failureCode === "app_crashed") await screen.closeCrashedApp();
      await screen.leave(failureCode);
      if (failureCode === undefined) throw error;
      const cause =
        error instanceof AppChannelError
          ? (error.cause ?? null)
          : `driver_${(error as DriverError).kind}`;
      this.log({ event: "app_attempt_skipped", ...identity, failureCode, cause });
      return {
        answerId: null,
        status: "failed",
        failureCode,
        phase: "pre_send",
        ...(cause !== null ? { failureCause: cause } : {}),
      };
    }

    const answerId = request.answerId ?? this.newAnswerId();
    const startedAt = this.now();
    // The approved question as it is: nothing is put before or after it.
    const sentText = questionText;
    const progress: Progress = {
      answerModeConfirmed: false,
      sendIntentStarted: false,
      attemptedTap: false,
      sentAt: null,
      completedAt: null,
      answerText: null,
      citations: [],
      searchQueries: null,
      queryAvailability: "unknown",
      citationsPartial: false,
      sources: null,
      snapshots: [],
    };
    const base = {
      answerId,
      batchId,
      ...(request.task
        ? {
            sampleClass: "control_plane" as const,
            task: request.task,
            leasedAt: timestampPair(request.assignedAt),
            ...(request.citationRule ? { citationRule: request.citationRule } : {}),
          }
        : { sampleClass: "local_trial" as const, scheduledAt: timestampPair(request.assignedAt) }),
      channel: "consumer_app",
      scriptRevision: this.options.scriptRevision,
      questionText,
      sentText,
      platformCode: binding.platformCode,
      package: binding.package,
      appVersion,
      deviceId: binding.device.id,
      adbSerial: serial,
      androidVersion: actual.androidVersion,
      abi: actual.abi,
      deviceLocale: actual.locale,
      deviceTimezone: actual.timezone,
      accountLabel: binding.accountLabel,
      startedAt: timestampPair(startedAt),
    } satisfies Partial<AppRecord>;
    // Only for a task that names an answer mode: the mode and how far its confirmation got.
    const modeEvidence = (): Pick<AppRecord, "answerMode"> =>
      request.answerMode !== undefined
        ? { answerMode: { requested: request.answerMode, confirmed: progress.answerModeConfirmed } }
        : {};
    let failureCause: string | null = null;
    const finish = async (record: AppRecord): Promise<AttemptOutcome> => {
      await store.writeRecord({ ...record, finishedAt: timestampPair(this.now()) });
      this.log({
        event: "app_attempt_finished",
        ...identity,
        answerId,
        at: this.now().toISOString(),
        status: record.status,
        failureCode: record.failureCode,
        phase: record.phase,
        ...(record.evidenceIssue ? { evidenceIssue: record.evidenceIssue } : {}),
        answerChars: record.answerText?.length ?? 0,
        citations: record.citations.length,
        ...(record.citationsStatus ? { citationsStatus: record.citationsStatus } : {}),
      });
      return {
        answerId,
        status: record.status,
        failureCode: record.failureCode,
        phase: record.phase,
        ...(record.evidenceIssue ? { evidenceIssue: record.evidenceIssue } : {}),
        ...(record.failureCode !== null && failureCause !== null ? { failureCause } : {}),
        ...(record.citationCounts ? { citationCounts: record.citationCounts } : {}),
      };
    };

    this.log({
      event: "app_attempt_started",
      ...identity,
      answerId,
      at: startedAt.toISOString(),
    });
    let directory: string;
    let recording: ActiveRecording;
    try {
      directory = await store.recordDirectory(batchId, answerId);
    } catch (error) {
      await screen.driver.close().catch(() => undefined);
      throw error;
    }
    screen.recordDirectory = directory;
    try {
      recording = await this.options.recorder.start({ serial, answerId, directory });
    } catch (error) {
      if (!(error instanceof AppChannelError)) {
        await screen.driver.close().catch(() => undefined);
        throw error;
      }
      // A recorder that does not start no longer stops the question (2026-12-11, the collector
      // judges as little as possible): it is asked anyway and the record has no video, so a
      // sample ends as `evidence_incomplete` instead of not being taken.
      this.log({ event: "app_recording_unavailable", ...identity, answerId });
      recording = {
        answerId,
        startedAt: startedAt.toISOString(),
        isRecording: () => true,
        stop: async () => ({ complete: false, issue: "recorder_exited", video: null }),
      };
    }

    // Always release the session, including when writing evidence fails.
    let failure: AppFailureCode | null = null;
    try {
      let citationFailureCause: string | undefined;
      let citationCounts: CitationCounts | undefined;
      let fatal: { error: unknown } | undefined;
      try {
        await retryBeforeSend(
          () => this.ask(screen, request, { answerId, sentText }, progress),
          progress,
        );
      } catch (error) {
        if (error instanceof AppChannelError) {
          failure = error.code;
          if (failure === "citation_incomplete") {
            citationFailureCause = error.cause;
            citationCounts = request.citationRule && citationCountsOf(error);
          }
        } else if (error instanceof DriverError) failure = await screen.classifyDriverFailure();
        else fatal = { error };
        // A contract change is what is left when the screen shows no state with its own class.
        const seen = failure === "app_contract_changed" ? await screen.blockingState() : undefined;
        if (seen) failure = seen.code;
        // Which check gave the class; fixed words only, never text read from the screen.
        if (failure !== null) {
          failureCause = seen
            ? (seen.cause ?? null)
            : error instanceof AppChannelError
              ? (error.cause ?? null)
              : `driver_${(error as DriverError).kind}`;
          this.log({
            event: "app_attempt_failure_cause",
            ...identity,
            answerId,
            failureCode: failure,
            cause: failureCause,
            ...driverDetail(error),
          });
        }
      }
      if (failure === "collection_timeout" && progress.sentAt && progress.answerText === null)
        progress.answerText = await screen.partialAnswer(sentText);
      const captured = await screen.capture(
        directory,
        failure === null && !fatal ? "final.png" : "failure.png",
      );
      if (failure === "app_crashed") await screen.closeCrashedApp();

      // The recording is stopped in every case, also when the run is about to end on an error.
      let outcome: RecordingOutcome;
      try {
        outcome = await recording.stop({
          sentAt: progress.sentAt?.toISOString() ?? null,
          completedAt: progress.completedAt?.toISOString() ?? null,
        });
      } catch (error) {
        throw fatal?.error ?? error;
      }
      // Not a classified failure (for example the evidence directory became unwritable): the
      // run ends and nothing is recorded as a sample.
      if (fatal) throw fatal.error;

      // final.png remains local. A long screenshot is optional, including on a trial; never
      // substitute a partial panel, a diagnostic image, or a screen from another conversation.
      let longScreenshot: AppRecord["longScreenshot"] = null;
      if (failure === null && screenshotSkip) {
        this.log({
          event: "app_screenshot_skipped",
          ...identity,
          answerId,
          reason: screenshotSkip,
        });
      } else if (failure === null && screen.longScreenshot) {
        try {
          const { answer } = contract;
          const text = progress.answerText ?? "";
          const bytes = await screen.longScreenshot.render(sentText, (root) => {
            if (answer.method !== "hierarchy") return {};
            const window = answerWindow(root, answer, sentText);
            const { firstBody, lastBody } = window ?? {};
            return {
              top:
                window?.sawQuestion && firstBody && text.startsWith(firstBody.text.trim())
                  ? firstBody.bounds?.top
                  : undefined,
              bottom:
                lastBody && text.endsWith(lastBody.text.trim())
                  ? lastBody.bounds?.bottom
                  : undefined,
            };
          });
          await writeFile(join(directory, "answer.png"), bytes, {
            flag: "wx",
            mode: 0o600,
            flush: true,
          });
          longScreenshot = {
            file: "answer.png",
            sha256: createHash("sha256").update(bytes).digest("hex"),
            bytes: bytes.length,
          };
          this.log({ event: "app_screenshot_ready", ...identity, answerId, bytes: bytes.length });
        } catch (error) {
          const gate = await screen.blockingState();
          if (gate && BLOCKER_ORDER.some((code) => code === gate.code)) {
            failure = gate.code;
            failureCause = gate.cause ?? null;
          }
          this.log({
            event: "app_screenshot_skipped",
            ...identity,
            answerId,
            reason: screenshotIssue(error),
          });
        }
      }
      const evidenceIssue: EvidenceIssue | undefined =
        outcome.issue ??
        (failure === null && captured.screenshot === null ? "screenshot_failed" : undefined);
      const status: AppRecord["status"] =
        failure !== null ? "failed" : evidenceIssue !== undefined ? "evidence_incomplete" : "valid";
      const keepSourceEvidence = status !== "failed" || failure === "citation_incomplete";
      const result = await finish({
        ...base,
        ...modeEvidence(),
        sentAt: progress.sentAt ? timestampPair(progress.sentAt) : null,
        completedAt: progress.completedAt ? timestampPair(progress.completedAt) : null,
        status,
        failureCode: failure,
        ...(citationFailureCause ? { citationFailureCause } : {}),
        ...(citationCounts && failure === "citation_incomplete" ? { citationCounts } : {}),
        phase: status === "valid" ? null : progress.attemptedTap ? "post_send" : "pre_send",
        answerText: progress.answerText,
        citations: progress.citations,
        ...(screen.searchPages && (keepSourceEvidence || progress.answerText)
          ? { searchPages: screen.searchPages, searchPageDetails: screen.searchPageDetails }
          : {}),
        searchState: !keepSourceEvidence
          ? null
          : screen.searchState(
              captured.root ? [...progress.snapshots, captured.root] : progress.snapshots,
              progress.searchQueries,
              progress.queryAvailability,
            ),
        // A source failure retains the observed lists and query evidence for the same answer.
        ...(keepSourceEvidence && progress.sources
          ? {
              citationsStatus: progress.sources.status,
              ...(progress.citationsPartial ? { citationsPartial: true } : {}),
              ...(progress.sources.issue !== undefined
                ? { citationsIssue: progress.sources.issue }
                : {}),
              ...(progress.sources.stated !== undefined
                ? { citationsStated: progress.sources.stated }
                : {}),
              ...(progress.sources.lists ? { citationLists: progress.sources.lists } : {}),
            }
          : {}),
        video: outcome.video,
        screenshot: captured.screenshot,
        longScreenshot,
        uiDump: captured.uiDump,
        ...(screen.linkStop ? { linkStop: screen.linkStop } : {}),
        ...(evidenceIssue !== undefined ? { evidenceIssue } : {}),
      });

      const at = this.now();
      if (!request.task && failure === "rate_limited") {
        // The binding stops for the rest of the day, across restarts.
        await store.markBindingRateLimited(binding.key, at, answerId);
        this.options.gate?.noteRateLimited(binding.key, at);
      }
      if (!request.task && failure === "emulator_rejected")
        await store.markPlatformUnavailable(binding.platformCode, {
          failureCode: failure,
          at,
          batchId,
          answerId,
        });
      return result;
    } finally {
      await screen.leave(failure);
    }
  };

  // From opening the App to the read answer. Throws the failure class; `progress` keeps what
  // was reached.
  private async ask(
    screen: Screen,
    request: AttemptRequest,
    attempt: { answerId: string; sentText: string },
    progress: Progress,
  ): Promise<void> {
    const { contract, driver } = screen;
    const { binding, batchId, questionText } = request;
    await screen.open(this.options.features?.singleActivation && this.options.recorder.disabled);

    await screen.restoreKimiDrawer();
    await screen.restoreSources();
    // A new conversation without history.
    if (screen.wenxin) {
      await screen.openLoginMarker();
      if (!(await screen.waitFor(contract.loggedIn.marker, this.timings.stepTimeoutMs))) {
        await screen.assertHealthy();
        throw new AppChannelError("login_required");
      }
      await screen.assertHealthy();
    }
    await screen.runSteps(contract.newConversation.steps);
    const { emptyMarker, alternateEmptyMarker, emptyWhenAbsent } = contract.newConversation;
    if (emptyMarker) await screen.requireEmptyMarker(emptyMarker, alternateEmptyMarker);
    // A view every conversation with a message shows is still there: this is not a new one.
    for (const selector of emptyWhenAbsent ?? [])
      if (!(await screen.waitGone(selector, this.timings.stepTimeoutMs)))
        throw changed("conversation_not_empty");

    // Fill the composer with the question as it is and read it back. Whitespace is not compared
    // (2026-12-11): Apps trim, fold line breaks or show spaces differently, and that used to fail
    // the same question on every device. Different characters still mean the wrong text is there.
    if (screen.wenxin) {
      await screen.wenxin.verifyEmpty();
      if (await driver.readText(await screen.require(contract.composer.input)))
        throw changed("wenxin_draft");
    }
    await screen.runSteps(contract.composer.prepare);
    // A task that names an answer mode: switch to it and see its marker before anything is
    // typed. Without a mode none of this runs and the switch is neither looked at nor touched.
    const mode = request.answerMode;
    if (mode !== undefined) {
      await screen.ensureAnswerMode(mode);
      this.log({
        event: "app_answer_mode_confirmed",
        batchId,
        device: binding.device.id,
        platform: binding.platformCode,
        answerId: attempt.answerId,
        mode,
      });
    }
    // Right before the send, and before anything says that a send was intended: the App must
    // not show the other mode. A failure here leaves the attempt at `pre_send`, nothing sent.
    const holdAnswerMode = async (held: AppAnswerMode) => {
      await screen.assertAnswerModeHeld(held);
      progress.answerModeConfirmed = true;
    };
    await driver.setText(await screen.require(contract.composer.input), attempt.sentText);
    const matchesInput = async () => {
      const filled = await driver.readText(await screen.require(contract.composer.input));
      return squash(filled) === squash(attempt.sentText);
    };
    if (!(await matchesInput())) {
      // Some composers publish their text one UI update late. Re-read once, never retype
      // or click through a mismatch. This is still before any durable send intent.
      await screen.pause(this.timings.lookupPollMs);
      await screen.assertHealthy();
      if (!(await matchesInput())) throw changed("composer_readback_differs");
    }
    const send = screen.wenxin
      ? await screen.require(contract.composer.send)
      : await screen.requireControl(contract.composer.send);
    if (screen.wenxin) {
      await screen.assertHealthy();
      if (!("bounds" in send) || !screen.wenxin.rightControl(send.bounds))
        throw changed("wenxin_send_position");
      if (!(await screen.visible(contract.newConversation.emptyMarker!)) || !(await matchesInput()))
        throw changed("conversation_not_empty");
    }

    // A question is never sent after a stop request. A recorder that ended on its own no longer
    // holds the send back (2026-12-11): the record only lacks a complete video.
    if (request.signal.aborted || request.stopping?.aborted)
      throw new AppChannelError("collection_timeout");
    if (request.task) {
      if (!request.onSendIntent || !request.onConfirmedSend) throw new Error("send_hooks_required");
      const onSendIntent = request.onSendIntent;
      // Appium can take time to revalidate the target. Check the lease after that
      // lookup, at the last boundary before issuing the irreversible click.
      await driver.tap(send, async () => {
        if (mode !== undefined) await holdAnswerMode(mode);
        progress.sendIntentStarted = true;
        await onSendIntent();
        if (request.signal.aborted) throw new AppChannelError("collection_timeout");
        progress.attemptedTap = true;
      });
    }
    const sentAt = this.now();
    const entry: LedgerEntry = {
      answerId: attempt.answerId,
      batchId,
      deviceId: binding.device.id,
      platformCode: binding.platformCode,
      sentAt: sentAt.toISOString(),
    };
    if (request.task) {
      progress.sentAt = sentAt;
      await request.onConfirmedSend!(entry.sentAt);
      await this.options.store.appendLedger(entry);
    } else {
      // The attended local trial conservatively counts the send before tapping.
      if (!this.options.gate) throw new Error("trial_rate_gate_required");
      if (mode !== undefined) await holdAnswerMode(mode);
      progress.sendIntentStarted = true;
      await this.options.store.appendLedger(entry);
      this.options.gate.noteSent(entry);
      progress.sentAt = sentAt;
      progress.attemptedTap = true;
      request.onSent();
    }
    this.log({
      event: "app_attempt_sent",
      batchId,
      device: binding.device.id,
      platform: binding.platformCode,
      answerId: attempt.answerId,
      at: entry.sentAt,
    });
    if (!request.task) await driver.tap(send);
    if (screen.wenxin && screen.longScreenshot) {
      try {
        await screen.longScreenshot.rememberWenxinQuestion(attempt.sentText);
      } catch {
        // Screenshot failure does not invalidate an answer. A genuine guard still wins.
        const gate = await screen.blockingState();
        if (gate) throw gate;
      }
    }
    const followUp =
      request.task && contract.platformCode === "qwen" && contract.answer.method === "copy"
        ? request.qwenFollowUp
        : undefined;
    let turnText = attempt.sentText;
    let retries = 0;
    while ((await screen.waitForCompletion(!!followUp, turnText)) === "busy") {
      this.log({
        event: "app_qwen_busy_confirmed",
        answerId: attempt.answerId,
        followUps: retries,
      });
      const next = QWEN_FOLLOW_UPS[retries];
      const declined = () =>
        new AppChannelError("collection_timeout", "post_send", "platform_declined");
      if (!followUp || !next || questionText === next) throw declined();
      const check = async (phase: "after_wait" | "before_tap") => {
        if (request.signal.aborted || request.stopping?.aborted)
          throw new AppChannelError("collection_timeout", "post_send");
        followUp.guard();
        await screen.assertHealthy();
        for (const notice of contract.completion.notices ?? [])
          if (notice.as === "rate_limited" && (await screen.visible(notice.marker)))
            throw new AppChannelError("rate_limited", "post_send", "notice_rate_limited");
        // Reacquire the anchor from scratch. A turn seen before the cooldown is not
        // evidence that this is still its conversation, even if a copy button is present.
        const root = await screen.snapshot();
        // Punctuation alone cannot identify a conversation after a long wait. Check
        // the original question before opening the keyboard can scroll it offscreen.
        if (phase === "after_wait" && retries > 0) {
          const history = new QwenTurn(questionText).replyNodes(root, contract);
          if (
            !history?.some(
              (n) => n.text === turnText && !matchesSelector(n, contract.composer.input),
            )
          )
            throw declined();
        }
        const current = new QwenTurn(turnText);
        const state = current.inspect(root, contract);
        const { generating } = contract.completion;
        if (state === "declined") throw declined();
        if (
          generating &&
          findNodes(root, generating).length > 0 &&
          current.replyNodes(root, contract)
        )
          return "generating";
        if (state === "waiting") throw declined();
        return state;
      };
      await followUp.wait();
      if ((await check("after_wait")) !== "busy") {
        // The platform replaced the notice while the send clocks were running. Require
        // normal completion and source checks, with no second cooldown or composer edit.
        if ((await screen.waitForCompletion(false, turnText)) !== "complete") throw declined();
        this.log({
          event: "app_qwen_reply_recovered",
          answerId: attempt.answerId,
          followUps: retries,
        });
        break;
      }
      await screen.runSteps(contract.composer.prepare);
      const input = await screen.require(contract.composer.input);
      const draft = await driver.readText(input);
      if (draft) {
        // On Qwen 7.8.7 the focused field reports its hint as the live text. A
        // matching literal alone is never enough to clear a real user's draft.
        const fields = findNodes(await screen.snapshot(), contract.composer.input);
        const field = fields[0];
        if (
          fields.length !== 1 ||
          !field?.showingHint ||
          field.packageName !== contract.package ||
          field.className !== "android.widget.EditText" ||
          field.text !== draft ||
          (await driver.readText(input)) !== draft
        )
          throw changed("qwen_draft");
        followUp.guard();
        await screen.assertHealthy();
      }
      await driver.setText(input, next);
      if ((await driver.readText(await screen.require(contract.composer.input))) !== next)
        throw changed("composer_readback_differs");
      const control = await screen.requireControl(contract.composer.send);
      await driver.tap(control, async () => {
        if ((await check("before_tap")) !== "busy") throw declined();
        if ((await driver.readText(await screen.require(contract.composer.input))) !== next)
          throw changed("composer_readback_differs");
        if (mode !== undefined) await holdAnswerMode(mode);
        // Count the physical send before the irreversible tap, including on restart.
        // Do not overwrite the task's original sentAt or send a second API notification.
        const sentAt = this.now().toISOString();
        await this.options.store.appendLedger({ ...entry, sentAt });
        if (request.signal.aborted || request.stopping?.aborted)
          throw new AppChannelError("collection_timeout", "post_send");
        followUp.guard();
        followUp.noteSent(sentAt);
      });
      turnText = next;
      screen.qwenTurn = new QwenTurn(next);
      this.log({ event: "app_qwen_follow_up_sent", answerId: attempt.answerId, retry: ++retries });
    }
    progress.completedAt = this.now();

    // Retain the observed rows even if returning from a source page later fails.
    const collectedCitations: Citation[] = [];
    progress.citations = collectedCitations;
    screen.citationRule = request.citationRule;

    // Record the reason for an unreadable list and restore the conversation before reading
    // the answer. Evaluate every required list once the local evidence is complete.
    const readPath = async (path: SourcePath): Promise<Sources> => {
      let sources: Sources;
      const sheetRows: Citation[] = [];
      const retain = (rows: Citation[]) => {
        for (const row of rows)
          collectedCitations.push(path.label === undefined ? row : { ...row, list: path.label });
      };
      try {
        sources = await screen.readCitations(path, turnText, sheetRows, progress.snapshots);
      } catch (error) {
        // A later footnote may fail after several native sheets were read. Keep those
        // original rows even if a blocker prevents returning to the conversation.
        retain(sheetRows);
        const issue =
          error instanceof DriverError
            ? `driver_${error.kind}`
            : error instanceof AppChannelError && error.code === "app_contract_changed"
              ? (error.cause ?? "contract_changed")
              : undefined;
        if (issue === undefined) throw error;
        // A crash or a blocker (login, verification, rate limit, emulator refused) is not a
        // source problem: it keeps its own class and fails the attempt.
        const seen = await screen.blockingState();
        if (seen) throw seen;
        this.log({
          event: "app_citations_unreadable",
          batchId,
          device: binding.device.id,
          platform: binding.platformCode,
          answerId: attempt.answerId,
          // Which of several source lists; a contract with one path names none.
          ...(path.label !== undefined ? { list: path.label } : {}),
          cause: issue,
          ...driverDetail(error),
        });
        if (await screen.closeSourcePanel(path)) {
          // Leaving the panel took seconds. What follows swipes and taps on this screen, so it
          // is looked at once more: a crash or blocker that showed meanwhile is left alone.
          const now = await screen.blockingState();
          if (now) throw now;
        }
        // A panel that would not close covers the conversation even where the views under it
        // are still in the hierarchy: nothing is tapped or copied through it, no further path
        // is started under it, and no sample is saved with it on screen.
        if (await screen.sourcePanelOpen()) throw changed("answer_end_not_visible");
        // Kept rows of a list whose size the App states are judged by that size (`citationRule`).
        const stated = path.searchResultsOnly ? undefined : screen.statedSources;
        const kept = stated !== undefined && sheetRows.length > 0;
        return {
          citations: sheetRows,
          ...(sheetRows.length ? { partial: true } : {}),
          ...(stated !== undefined ? { stated } : {}),
          searchQueries: screen.observedQueries,
          queryAvailability:
            screen.observedAvailability === "unknown" &&
            (path.searchQueries || path.via?.queryPrefix)
              ? "unreadable"
              : screen.observedAvailability,
          ...(kept
            ? { status: "read" as const, interrupted: true as const }
            : { status: "unreadable" as const, issue }),
        };
      }
      retain(sources.citations);
      if (sources.links) {
        logLinks(path, sources.citations, sources.links);
        // The read of the links ended on a page that stayed, without the panel, or on a failed
        // driver command, after which nothing says what is on screen. The list was
        // read whole and its sources keep what was read of them; what is open is left as after
        // a failed read, and with a page or panel still on screen nothing is saved.
        if (sources.links.leftOpen) {
          screen.linkPageLeftOpen = true;
          // A panel that did not come back can be one a blocker took the place of (a
          // verification after a source's page): as after a failed read, it keeps its own class,
          // before anything is pressed, swiped or revealed on it.
          const seen = await screen.blockingState();
          if (seen) throw seen;
          if (await screen.closeSourcePanel(path)) {
            const now = await screen.blockingState();
            if (now) throw now;
          }
          if (await screen.sourcePanelOpen()) throw changed("answer_end_not_visible");
        }
      }
      return sources;
    };
    // One line per source whose link was not got and one per list: positions (from 1, in the
    // order of the list), cause words and counts, never a title or a link.
    const logLinks = (path: SourcePath, citations: readonly Citation[], read: LinkRead) => {
      const list = path.label !== undefined ? { list: path.label } : {};
      citations.forEach((source, index) => {
        if (source.link && "issue" in source.link)
          this.log({
            event: "app_citation_link_missing",
            answerId: attempt.answerId,
            ...list,
            index: index + 1,
            issue: source.link.issue,
          });
      });
      const copied = citations.filter((source) => source.link && "copied" in source.link);
      this.log({
        event: "app_citation_links",
        answerId: attempt.answerId,
        ...list,
        total: citations.length,
        withUrl: citations.filter((source) => source.url !== null).length,
        restored: copied.filter(
          (source) => source.link && "copied" in source.link && source.link.restored,
        ).length,
        elapsedMs: read.elapsedMs,
        ...(read.stoppedBy ? { stoppedBy: read.stoppedBy } : {}),
        // The failed command's name and protocol error code, as in other failure lines.
        ...(read.driver ? { driver: read.driver } : {}),
        // How each screen of the list went, where the read ended early or left a source not
        // reached (design §12.1); a read that got through has the line it always had.
        ...(read.stoppedBy !== undefined ||
        citations.some(
          (source) => source.link && "issue" in source.link && source.link.issue === "not_reached",
        )
          ? {
              screens: read.screens,
              ...(read.screensDropped > 0 ? { screensDropped: read.screensDropped } : {}),
              ...(read.listStop ? { listStop: read.listStop } : {}),
            }
          : {}),
      });
    };
    const endVisible = () => screen.endVisible(this.timings.stepTimeoutMs);
    // Reads the contract's source paths one after the other, in the order written: a path whose
    // read failed has left its screens by then and does not keep the next one from being read.
    // Returns whether the end of the answer is back on screen afterwards.
    const readSources = async () => {
      const paths = sourcePaths(contract);
      const lists: Sources[] = [];
      for (const path of paths) {
        if (lists.length > 0) {
          // The path before this one opened and left screens since the last look for a crash or
          // blocker. Finding this path's entry swipes and taps on what is on screen now, so it
          // is looked at first: nothing is done on a crash or blocker.
          const seen = await screen.blockingState();
          if (seen) throw seen;
          // Nor is an entry looked for and tapped on a screen that is not the conversation. A
          // read that failed was left by its clean-up, and a screen between entry and list by
          // the back key: a press too many leaves the conversation as well, for a screen of the
          // same App on which neither a source screen nor a crash is to be seen. After either,
          // the end of the answer must be back before the next path is begun, as it must be
          // before the sample is saved.
          if (
            (lists.at(-1)!.status === "unreadable" ||
              lists.at(-1)!.interrupted ||
              screen.sourceStepsOpened ||
              screen.linkPageLeftOpen) &&
            !(await screen.revealEnd()) &&
            !(await endVisible())
          )
            throw changed("answer_end_not_visible");
        }
        lists.push(await readPath(path));
      }
      // Retry only an empty, recoverable read on the same answer. Never add rows to
      // a partial list, use search results, or send another message for missing links.
      const doubao = contract.platformCode === "doubao";
      const qwen = contract.platformCode === "qwen" && !!request.citationRule;
      const canRetry = lists.every(
        (list, i) =>
          paths[i]!.searchResultsOnly ||
          (!list.citations.length &&
            !list.partial &&
            (list.status === "absent" ||
              (list.status === "unreadable" &&
                (doubao
                  ? list.issue === "citation_count" || list.issue === "citation_entry_disappeared"
                  : list.issue === "footnote_scan_limit")))),
      );
      if (
        (doubao || qwen) &&
        canRetry &&
        paths.some((path) => !path.searchResultsOnly) &&
        !request.stopping?.aborted &&
        !request.signal.aborted
      ) {
        await screen.pause(this.timings.completionPollMs);
        await screen.assertHealthy();
        if (await screen.sourcePanelOpen()) throw changed("answer_end_not_visible");
        progress.snapshots.push(await screen.snapshot());
        if (!(await screen.revealEnd()) && !(await endVisible()))
          throw changed("answer_end_not_visible");
        await screen.assertHealthy();
        progress.snapshots.push(await screen.snapshot());
        const search = screen.searchState(
          progress.snapshots,
          screen.observedQueries,
          screen.observedAvailability,
        );
        this.log({
          event: doubao ? "app_doubao_citation_recheck" : "app_qwen_citation_recheck",
          answerId: attempt.answerId,
          webSearch: search.webSearch,
        });
        for (const [index, path] of paths.entries()) {
          if (path.searchResultsOnly) continue;
          const retry = await readPath(path);
          if (retry.status !== "absent" || lists[index]!.status !== "unreadable")
            lists[index] = retry;
        }
      }
      // Several paths: every source names its list, and a source that two lists show is kept
      // once for each. One path: the record is what that path gave, as it always was.
      const several = Array.isArray(contract.citations);
      progress.citations = collectedCitations;
      // Several paths: each keyword once, in the order the paths gave them. One path: its
      // keywords as it gave them; a panel that names a keyword twice is recorded as it is.
      const observed = lists.flatMap((list) =>
        list.searchQueries === null ? [] : [list.searchQueries],
      );
      const queries = observed.flat();
      progress.searchQueries =
        observed.length === 0 ? null : several ? [...new Set(queries)] : queries;
      progress.queryAvailability = combinedAvailability(
        lists.map((list) => list.queryAvailability),
      );
      const citationLists = lists.filter((_, index) => !paths[index]!.searchResultsOnly);
      progress.citationsPartial =
        citationLists.some((list) => list.partial) ||
        (citationLists.some((list) => list.citations.length > 0) &&
          citationLists.some((list) => list.status === "unreadable"));
      progress.sources = {
        ...(paths.length === 0 ? { status: "not_declared" as const } : overallCitations(lists)),
        ...(several
          ? {
              lists: lists.map((list, index) => ({
                label: paths[index]!.label!,
                ...(paths[index]!.searchResultsOnly ? { searchResultsOnly: true as const } : {}),
                ...(list.partial ? { partial: true } : {}),
                status: list.status,
                ...(list.issue !== undefined ? { issue: list.issue } : {}),
                count: list.citations.length,
                ...(list.stated !== undefined ? { stated: list.stated } : {}),
              })),
            }
          : lists[0]?.stated !== undefined
            ? { stated: lists[0].stated }
            : {}),
        failed: lists.some((list) => list.status === "unreadable" || list.interrupted),
      };
      // The copy control and the final screenshot need the end of the answer on screen.
      return screen.revealEnd();
    };
    // A copy hides the screen behind the system's clipboard preview for a while, so with that
    // method the sources are read first and the copy comes last.
    const copies = contract.answer.method !== "hierarchy";
    // The copy control is chosen among the visible matches of its selector. Without the end of
    // the answer on screen that could be the control of something else (a code block, another
    // message), so nothing is copied then.
    if (copies && !(await readSources()) && !(await endVisible()))
      throw changed("answer_end_not_visible");

    const answer = await screen.readAnswer(turnText, this.lastCopied.get(binding.device.id));
    progress.snapshots = answer.snapshots;
    // An empty read or the question coming back is not an answer. Apps re-space the text they
    // show (see `answerWindow`), so whitespace is not compared here either.
    if (
      answer.text === "" ||
      squash(answer.text) === squash(questionText) ||
      (screen.qwenTurn && /^[？?\s]+$/u.test(answer.text))
    )
      throw changed("answer_empty_or_echo");
    // A transient decline may scroll away before the completion poll. Do not treat a
    // quoted notice, a substring, or an arbitrary selector as an answer-text filter.
    if (
      contract.platformCode === "qwen" &&
      contract.completion.notices?.some(
        (notice) => notice.as === "declined" && notice.marker.text === answer.text,
      )
    )
      throw new AppChannelError("collection_timeout", undefined, "platform_declined");
    if (copies) this.lastCopied.set(binding.device.id, answer.text);
    progress.answerText = answer.text;
    rejectUnrequestedDoubaoPricing(contract.platformCode, attempt.sentText, answer.text);

    if (screen.wenxin && screen.searchPageDetails)
      await screen.wenxin.readLinks(screen.searchPageDetails);
    if (copies) await screen.settleAfterCopy();
    // After a source read that failed (of the one path, or of any of several), the conversation
    // must be back: a sample whose final screen is a source panel that would not close is not
    // saved. The same holds, however the read ended, once the screen between entry and source
    // list of a path was opened: every screen on the way back is left by the back key, and a
    // press too many leaves the conversation as well (the answer text is read by then; the
    // sample would be saved over whatever screen the press led to).
    else if (
      !(await readSources()) &&
      (progress.sources?.failed || screen.sourceStepsOpened || screen.linkPageLeftOpen) &&
      !(await endVisible())
    )
      throw changed("answer_end_not_visible");
    // A panel that did not show in time when its entry was tapped may show later. The last look
    // before the final screenshot: a failed source read never leaves its panel on a sample, nor
    // does a read of links that had to be cleaned up its page.
    if ((progress.sources?.failed || screen.linkPageLeftOpen) && (await screen.sourcePanelOpen()))
      throw changed("answer_end_not_visible");
    if (request.citationRule)
      judgeAppCitations(
        {
          citations: progress.citations,
          citationLists: progress.sources?.lists,
          citationsStatus: progress.sources?.status,
          citationsPartial: progress.citationsPartial,
          citationsStated: progress.sources?.stated,
        },
        request.citationRule,
      );
    else
      prepareAppCitations(
        progress.citations,
        progress.sources?.lists,
        progress.sources?.status,
        progress.citationsPartial,
        contract.platformCode,
      );
    // Only after the complete answer and its real citations are safe. A missing tool
    // row must not change either; a blocker or a lost conversation still fails closed.
    if (contract.searchState?.processPanel && !progress.searchQueries?.length) {
      let terms: string[] = [];
      try {
        terms = await screen.readProcessQueries(attempt.sentText);
      } catch (error) {
        if (
          !(error instanceof DriverError) &&
          !(error instanceof AppChannelError && error.code === "app_contract_changed")
        )
          throw error;
        await screen.assertHealthy();
      }
      await screen.restoreAfterProcess();
      if (terms.length) {
        progress.searchQueries = terms;
        progress.queryAvailability = "available";
      } else if (progress.queryAvailability === "unknown") {
        progress.queryAvailability = "unreadable";
      }
    }
  }
}

export interface LoginProbeOptions {
  contracts: Pick<ContractSource, "verified">;
  drivers: Pick<DriverProvider, "open">;
  timings?: Partial<AdapterTimings>;
  now?: () => Date;
  sleep?: Sleep;
  // Aborted: remaining bindings are not probed.
  signal?: AbortSignal;
  log?: Log;
}
// Self-check plug-in (check.ts): is the binding's account logged in? Opens the App and looks at
// the contract's logged-in marker; it never types, sends, records or touches a login or
// verification screen.
export function createLoginProbe(options: LoginProbeOptions): LoginProbe {
  const timings = { ...DEFAULT_TIMINGS, ...options.timings };
  const now = options.now ?? (() => new Date());
  return async (binding, device) => {
    if (device.serial === null || device.actual === null) return "device_offline";
    if (options.signal?.aborted) throw new Error("stopped");
    let contract: AppContract;
    try {
      contract = await options.contracts.verified(binding, {
        // The probe is not told the installed version; check.ts reports it next to the reviewed
        // one, and a version difference no longer refuses the contract anyway.
        installedAppVersion: binding.reviewedAppVersion,
        deviceLocale: device.actual.locale,
        now: now(),
      });
    } catch (error) {
      if (error instanceof AppChannelError) return error.code;
      throw error;
    }
    let driver: DeviceDriver;
    try {
      driver = await options.drivers.open({ deviceId: binding.device.id, serial: device.serial });
    } catch (error) {
      if (error instanceof DriverError) return "device_offline";
      throw error;
    }
    const screen = new Screen(
      driver,
      contract,
      timings,
      now,
      options.sleep ?? realSleep,
      options.signal,
    );
    let failureCode: AppFailureCode | undefined;
    try {
      await screen.open();
      await screen.openLoginMarker();
      if (!(await screen.waitFor(contract.loggedIn.marker, timings.stepTimeoutMs))) {
        // A blocker or crash has its own class; otherwise the account is not logged in.
        await screen.assertHealthy();
        failureCode = "login_required";
        return failureCode;
      }
      await screen.runSteps(contract.loggedIn.close);
      return "logged_in";
    } catch (error) {
      failureCode = await screen.preflightFailure(error);
      if (failureCode === undefined) throw error;
      options.log?.({
        event: "app_login_probe_failed",
        device: binding.device.id,
        platform: binding.platformCode,
        failureCode,
        cause:
          error instanceof AppChannelError
            ? (error.cause ?? null)
            : `driver_${(error as DriverError).kind}`,
        ...driverDetail(error),
      });
      return failureCode;
    } finally {
      await screen.leave(failureCode);
    }
  };
}
