import { z } from "zod";

// App-channel collector interface of the Jogeoai control plane, routes under
// /internal/collector/app/ (Jogeoai.Api task 11-16-app-channel-monitoring-api, contract.md §9,
// v0.5 plus the device-v1 dispatch extension). Nullable fields are written as null by the control plane.
// Identifiers are matched as GUID-shaped strings: the control plane mixes MySQL UUID() values and
// .NET Guid values, so no version or variant bits are assumed.

const id = z.guid();
const nodeId = z.string().trim().min(1).max(128);
// Times from the control plane end in Z; an explicit zero offset is accepted as well.
const instant = z.iso.datetime({ offset: true });
const utcInstant = z.iso
  .datetime({ offset: true })
  .refine((value) => value.endsWith("Z") || value.endsWith("+00:00"), "must be UTC");
export const APP_DISPATCH_PROTOCOL = "device-v1" as const;
const dispatchProtocol = z.literal(APP_DISPATCH_PROTOCOL);

export const appPlatformCodeSchema = z.enum([
  "doubao",
  "ernie",
  "zhipu_qingyan",
  "qwen",
  "kimi",
  "deepseek",
  "tencent_yuanbao",
]);
export type AppPlatformCode = z.infer<typeof appPlatformCodeSchema>;

// The answer mode a task may name (Jogeoai.Api task 12-12-app-answer-mode-deep): `deep` asks with
// the App's deep thinking on, `fast` with it off. Either is confirmed on screen before the send.
export const appAnswerModeSchema = z.enum(["fast", "deep"]);
export type AppAnswerMode = z.infer<typeof appAnswerModeSchema>;

// §9.2: why a binding is stopped. The collector may report all but `disabled_by_operator`.
export const appBindingStopReasonSchema = z.enum([
  "device_offline",
  "version_mismatch",
  "contract_unverified",
  "login_required",
  "challenge_required",
  "contract_changed",
  "emulator_rejected",
  "disabled_by_operator",
]);
export type AppBindingStopReason = z.infer<typeof appBindingStopReasonSchema>;
export const appBindingHealthSchema = z.enum([
  "ok",
  ...appBindingStopReasonSchema.exclude(["disabled_by_operator"]).options,
]);
export type AppBindingHealth = z.infer<typeof appBindingHealthSchema>;

// The control plane's current heartbeat and web-probe intervals, last member of the activation,
// binding-report and web responses. Its values are checked by the collector, which ignores one out
// of range instead of refusing the whole response.
export const collectorRuntimeSchema = z.unknown().optional();

// Terminal activation is anonymous. The installation identity is retained across retries.
export const appActivationRequestSchema = z
  .object({
    code: z.string().min(1).max(256),
    installationId: z.string().regex(/^[A-Za-z0-9_-]{16,64}$/u),
    hostname: z.string().max(128).nullable().optional(),
    collectorBuildRevision: z.string().max(128).nullable().optional(),
  })
  .strict();
export const appActivationResponseSchema = z.object({
  nodeId,
  name: z.string().min(1).max(128),
  token: z.string().regex(/^[A-Za-z0-9_-]{43}$/u),
  maxDevices: z.number().int().nonnegative(),
  serverTime: instant,
  runtime: collectorRuntimeSchema,
});

// ---- §9.2 POST bindings/report

export const appBindingReportItemSchema = z
  .object({
    deviceId: z.string().trim().min(1).max(128),
    platformCode: appPlatformCodeSchema,
    accountLabel: z.string().trim().min(1).max(128),
    appPackage: z.string().trim().min(1).max(255),
    reviewedAppVersion: z.string().max(64).nullable(),
    installedAppVersion: z.string().max(64).nullable(),
    androidVersion: z.string().max(32).nullable(),
    health: appBindingHealthSchema,
    // true: the reviewed contract of this platform declares `answerModes`, so this binding can
    // put the App in a named answer mode and confirm it. Left out otherwise, which the control
    // plane reads as false.
    answerModeControl: z.boolean().optional(),
    // The binding's channel (Jogeoai migration 090): "app" (default when left out) for an App on
    // an emulator, "web" for one browser account on a web node. A registered binding keeps its channel.
    channel: z.enum(["app", "web"]).optional(),
  })
  .strict();
export const appDeviceDetailStateSchema = z.enum([
  "ready",
  "booting",
  "not_running",
  "ambiguous",
  "adb_unavailable",
]);
export type AppDeviceDetailState = z.infer<typeof appDeviceDetailStateSchema>;
export const appDeviceReportRejectionCodeSchema = z.enum([
  "INVALID_DEVICE",
  "UNKNOWN_DEVICE_STATE",
  "DUPLICATE_DEVICE",
  "DEVICE_NOT_REGISTERED",
]);
export const appBindingReportRequestSchema = z
  .object({
    nodeId,
    collectorBuildRevision: z.string().trim().min(1).max(128),
    bindings: z.array(appBindingReportItemSchema).max(200),
    terminal: z
      .object({
        runId: z.string().regex(/^[A-Za-z0-9_-]{16,64}$/u),
        uptimeSeconds: z.number().int().min(0).max(31_536_000),
        // The heartbeat interval this node uses (`runtime.heartbeatIntervalSeconds`).
        heartbeatIntervalSeconds: z.number().int().min(1).max(86_400).optional(),
      })
      .strict()
      .optional(),
    devices: z
      .array(
        z
          .object({
            deviceId: z.string().min(1).max(128),
            state: appDeviceDetailStateSchema,
            observedAgeSeconds: z.number().int().min(0).max(86_400),
          })
          .strict(),
      )
      .max(64)
      .optional(),
  })
  .strict();
export const appRegisteredBindingSchema = z.object({
  deviceId: z.string().min(1),
  platformCode: appPlatformCodeSchema,
  bindingId: id,
  status: z.enum(["active", "stopped"]),
  stopReason: appBindingStopReasonSchema.nullable(),
  cooldownUntil: instant.nullable(),
  minIntervalSeconds: z.number().int().positive(),
  dailyQuota: z.number().int().positive().nullable(),
});
export const appBindingRejectionSchema = z.object({
  // Echoes of the request: null when the request left the field out.
  deviceId: z.string().nullable(),
  platformCode: z.string().nullable(),
  code: z.string().min(1),
  message: z.string(),
});
export const appBindingReportResponseSchema = z.object({
  dispatchProtocol,
  bindings: z.array(appRegisteredBindingSchema),
  rejected: z.array(appBindingRejectionSchema),
  terminalAccepted: z.boolean().optional(),
  ignoredDevices: z
    .array(z.object({ deviceId: z.string().nullable(), code: z.string() }))
    .optional(),
  runtime: collectorRuntimeSchema,
  // Wait mode v1 (Jogeoai.Api 12-12-app-collector-idle-dispatch, contract §1). Absent: none.
  // Unknown words are kept and ignored.
  capabilities: z.array(z.string().max(64)).max(64).optional(),
});

// ---- Wait mode v1: capability words, terminal heartbeat, candidate wait (contract §1–§3)

export const APP_CAPABILITY = {
  candidateWait: "candidate-wait-v1",
  terminalHeartbeat: "terminal-heartbeat-v1",
  failureDetail: "failure-detail-v1",
} as const;
const runIdSchema = z.string().regex(/^[A-Za-z0-9_-]{16,64}$/u);

// POST terminal/heartbeat: keeps the node and its approved bindings seen without a device scan.
export const appTerminalHeartbeatRequestSchema = z
  .object({
    nodeId,
    runId: runIdSchema,
    collectorBuildRevision: z.string().trim().min(1).max(128),
    uptimeSeconds: z.number().int().min(0).max(31_536_000),
    heartbeatIntervalSeconds: z.number().int().min(1).max(86_400),
    // First 16 lowercase hex characters of the SHA-256 of the reported binding inventory.
    inventoryRevision: z.string().regex(/^[0-9a-f]{16}$/u),
  })
  .strict();
export const appTerminalHeartbeatResponseSchema = z.object({
  runtime: collectorRuntimeSchema,
  // true: the control plane wants a full `bindings/report` now (unknown run or inventory).
  resync: z.boolean().optional().default(false),
});

export const appCandidateKindSchema = z.enum(["lease", "recheck"]);
export type AppCandidateKind = z.infer<typeof appCandidateKindSchema>;
// POST tasks/wait: one long-poll per terminal; a hint is not a lease.
export const appTaskWaitRequestSchema = z
  .object({
    nodeId,
    runId: runIdSchema,
    capabilityVersion: z.literal(APP_CAPABILITY.candidateWait),
    waitSeconds: z.number().int().min(1).max(25),
    capacity: z.number().int().min(0).max(64),
    unavailable: z
      .array(
        z
          .object({
            deviceId: z.string().trim().min(1).max(128),
            // null: the whole device.
            platformCode: appPlatformCodeSchema.nullable(),
          })
          .strict(),
      )
      .max(256),
  })
  .strict();
export const appTaskWaitResponseSchema = z.object({
  // `kind` and `platformCode` are read loosely: an unknown value drops that one hint, not the
  // whole response.
  candidates: z
    .array(
      z.object({
        bindingId: id,
        deviceId: z.string().min(1).max(128),
        platformCode: z.string().min(1).max(64),
        kind: z.string().min(1).max(32),
        expiresInSeconds: z.number().int().nonnegative().nullable().optional(),
      }),
    )
    .max(64),
  retryAfterSeconds: z.number().int().nonnegative().nullable().optional(),
});
export type AppTaskWaitResponse = z.infer<typeof appTaskWaitResponseSchema>;

// ---- §9.3 POST leases

// PRD 4.4 of Jogeoai.Api task 12-23-domestic-channel-unify: an answer counts only when at least one
// source is shown and this share of the shown sources has a usable address. Named by the lease of a
// task the rule applies to; the control plane judges every result again.
export const appCitationRuleSchema = z.object({
  minUsablePercent: z.number().int().min(1).max(100),
});
export type AppCitationRule = z.infer<typeof appCitationRuleSchema>;
export const APP_CITATION_COUNT_MAX = 10_000;
const citationCount = z.number().int().min(0).max(APP_CITATION_COUNT_MAX);

export const appLeaseRequestSchema = z
  .object({
    nodeId,
    bindingId: id,
    leaseSeconds: z.number().int().min(5).max(900),
    dispatchProtocol,
    deviceOnline: z.literal(true),
  })
  .strict();
export const appLeasedTaskSchema = z.object({
  id,
  tenantId: id,
  runId: id,
  checkId: id,
  brandProjectId: id,
  platformCode: appPlatformCodeSchema,
  platformEntryCode: z.string().min(1),
  // The question's identifier (not a question version), as on the Web channel.
  questionVersionId: id,
  questionText: z.string().min(1),
  region: z.string().min(1),
  language: z.string().min(1),
  channel: z.literal("consumer_app"),
  promptRuleVersion: z.number().int(),
  deadlineAt: instant,
  leaseVersion: z.number().int().positive(),
  leaseExpiresAt: instant,
  bindingId: id,
  // Origin of this run, not a request to reset an existing lease. Older APIs omit it.
  backfill: z.boolean().optional(),
  // The mode the App must be confirmed in before the question is sent. Absent or null: the mode
  // is not controlled and the question is asked in whatever mode the App is in.
  answerMode: appAnswerModeSchema.nullable().optional(),
  // Absent or null: the task keeps the rules it was made under, and the new count fields are
  // neither checked nor sent.
  citationRule: appCitationRuleSchema.nullable().optional(),
});
export type AppLeasedTask = z.infer<typeof appLeasedTaskSchema>;
// In the control plane's order of evaluation.
export const appLeaseEmptyReasonSchema = z.enum([
  "binding_stopped",
  "binding_cooldown",
  "device_busy",
  "device_cooldown",
  "device_offline",
  "binding_interval",
  "binding_quota",
  "platform_paused",
  "platform_unavailable",
  "platform_interval",
  "platform_daily_cap",
  "credit_insufficient",
  "no_task",
]);
export type AppLeaseEmptyReason = z.infer<typeof appLeaseEmptyReasonSchema>;
export const appLeaseResponseSchema = z
  .object({
    task: appLeasedTaskSchema.nullable(),
    reason: appLeaseEmptyReasonSchema.nullable(),
    retryAfterSeconds: z.number().int().nonnegative().nullable(),
  })
  .refine((value) => (value.task === null) === (value.reason !== null), {
    message: "exactly one of task and reason",
    path: ["reason"],
  });
// A web node's lease (Jogeoai migration 090): the same route and shape, but the task is a web_node
// task. An App node keeps rejecting consumer_web tasks and a web node rejects App tasks.
export const webLeasedTaskSchema = appLeasedTaskSchema.extend({
  channel: z.literal("consumer_web"),
});
export type WebLeasedTask = z.infer<typeof webLeasedTaskSchema>;
export const webLeaseResponseSchema = z
  .object({
    task: webLeasedTaskSchema.nullable(),
    reason: appLeaseEmptyReasonSchema.nullable(),
    retryAfterSeconds: z.number().int().nonnegative().nullable(),
  })
  .refine((value) => (value.task === null) === (value.reason !== null), {
    message: "exactly one of task and reason",
    path: ["reason"],
  });
export type WebLeaseResponse = z.infer<typeof webLeaseResponseSchema>;
export type AppLeaseResponse = z.infer<typeof appLeaseResponseSchema>;

// ---- §9.4 POST heartbeats

export const appHeartbeatRequestSchema = z
  .object({
    nodeId,
    taskId: id,
    leaseVersion: z.number().int().positive(),
    extendSeconds: z.number().int().min(5).max(900),
  })
  .strict();
export const appHeartbeatResponseSchema = z.object({ leaseExpiresAt: instant });

// device-v1: physical send acknowledgement, not the lease time or the result submission time.
export const appSentRequestSchema = z
  .object({
    nodeId,
    bindingId: id,
    taskId: id,
    leaseVersion: z.number().int().positive(),
    sentAt: utcInstant,
  })
  .strict();
export const appSentResponseSchema = z.object({
  disposition: z.enum(["accepted", "duplicate", "stale"]),
});
export const appSendStateSchema = z.enum(["not_sent", "sent", "unknown"]);
export type AppSendState = z.infer<typeof appSendStateSchema>;

// ---- §9.5 POST failures

export const appControlPlaneFailureCodeSchema = z.enum([
  "login_required",
  "challenge_required",
  "rate_limited",
  "emulator_rejected",
  "contract_changed",
  "contract_unverified",
  "version_mismatch",
  "device_offline",
  "app_crashed",
  "collection_timeout",
  // The task named an answer mode and the App could not be confirmed in it. Only ever reported
  // as `pre_send`: the question was not sent.
  "answer_mode_unconfirmed",
  // Only with `failure-detail-v1`: handled like `collection_timeout` but kept apart. Without
  // the capability both are sent as `collection_timeout`.
  "citation_incomplete",
  "recording_failed",
]);
export type AppControlPlaneFailureCode = z.infer<typeof appControlPlaneFailureCodeSchema>;
// `failure-detail-v1`: which check produced the class, from a closed list (Jogeoai.Api
// 12-12-app-collector-wait-api design §5). A cause word outside the list is sent as `other`.
export const appFailureDetailSchema = z.enum([
  "required_view_missing",
  "selector_ambiguous",
  "answer_container_missing",
  "conversation_not_empty",
  "composer_readback_differs",
  "clipboard_unchanged",
  "citation_list_unreadable",
  "citation_list_partial",
  "citation_limit",
  "citation_url_unusable",
  "citation_url_missing",
  // Only for a task with a `citationRule`: the platform showed no source.
  "no_citations",
  "completion_deadline",
  "platform_declined",
  "other",
]);
export type AppFailureDetail = z.infer<typeof appFailureDetailSchema>;
export const appFailureRequestSchema = z
  .object({
    nodeId,
    bindingId: id,
    failureCode: appControlPlaneFailureCodeSchema,
    phase: z.enum(["probe", "pre_send", "post_send"]),
    sendState: appSendStateSchema.optional(),
    sentAt: utcInstant.optional(),
    task: z.object({ taskId: id, leaseVersion: z.number().int().positive() }).strict().optional(),
    failureDetail: appFailureDetailSchema.optional(),
    // Only with `citation_incomplete` of a task with a `citationRule`, and only when the number
    // of shown sources is known: shown and usable sources, each source counted once.
    citationsDisplayed: citationCount.optional(),
    citationsUsable: citationCount.optional(),
  })
  .strict()
  .refine((value) => (value.phase === "probe") === (value.task === undefined), {
    message: "probe carries no task; pre_send and post_send must",
    path: ["task"],
  })
  .refine(
    (v) =>
      v.phase === "probe"
        ? v.sendState === undefined
        : v.phase === "pre_send"
          ? v.sendState === "not_sent"
          : v.sendState === "sent" || v.sendState === "unknown",
    {
      path: ["sendState"],
      message: "send state must match task phase",
    },
  )
  .refine((v) => (v.sendState === "sent") === (v.sentAt !== undefined), {
    path: ["sentAt"],
    message: "set only for a confirmed send",
  })
  .refine((v) => v.failureCode !== "answer_mode_unconfirmed" || v.phase === "pre_send", {
    path: ["phase"],
    message: "an unconfirmed answer mode is reported before the send only",
  })
  .refine(
    (v) =>
      (v.failureCode !== "citation_incomplete" && v.failureCode !== "recording_failed") ||
      v.phase !== "probe",
    { path: ["phase"], message: "an attempt-level failure always names its task" },
  );
export type AppFailureRequest = z.infer<typeof appFailureRequestSchema>;
export const appFailureResponseSchema = z.object({
  bindingStatus: z.enum(["active", "stopped"]),
  stopReason: appBindingStopReasonSchema.nullable(),
  cooldownUntil: instant.nullable(),
  taskDisposition: z.enum(["requeued", "failed", "stale"]).nullable(),
  platformPaused: z.boolean(),
  platformUnavailable: z.boolean(),
});
export type AppFailureResponse = z.infer<typeof appFailureResponseSchema>;

// ---- §9.6 POST results

const sourceListLabel = z.string().regex(/^[a-z][a-z0-9_]{0,19}$/u);
export const appQueryAvailabilitySchema = z.enum([
  "available",
  "empty",
  "not_exposed",
  "unreadable",
  "unknown",
]);
export type AppQueryAvailability = z.infer<typeof appQueryAvailabilitySchema>;

const visibleState = z.enum(["on", "off", "unknown"]);
export const APP_RESULT_LIMITS = {
  answerBytes: 1024 * 1024,
  citations: 100,
  citationsEstimatedBytes: 262_144,
  titleChars: 512,
  siteChars: 255,
  urlChars: 2048,
  searchQueries: 32,
  searchQueryChars: 500,
} as const;
// A source without a name must still identify a publicly usable link.
export function isUsableAppSourceUrl(value: string | null): boolean {
  if (!value) return false;
  try {
    const url = new URL(value);
    const host = url.hostname.replace(/\.$/u, "");
    return (
      ["http:", "https:"].includes(url.protocol) &&
      !url.username &&
      !url.password &&
      url.href.length <= 750 &&
      host.includes(".") &&
      !/^[0-9.]+$/u.test(host) &&
      !/\.(?:local|localhost|internal|intranet|invalid)$/iu.test(host)
    );
  } catch {
    return false;
  }
}

export const appResultCitationSchema = z
  .object({
    title: z.string().trim().min(1).max(APP_RESULT_LIMITS.titleChars).nullish().default(null),
    site: z.string().max(APP_RESULT_LIMITS.siteChars).nullable(),
    url: z.string().max(APP_RESULT_LIMITS.urlChars).nullable(),
    list: sourceListLabel.nullable(),
  })
  .strict()
  .refine(
    (source) => !!source.title || !!source.site?.trim() || isUsableAppSourceUrl(source.url),
    "source needs a title, site or public URL",
  );
export const appResultSubmissionSchema = z
  .object({
    nodeId,
    taskId: id,
    leaseVersion: z.number().int().positive(),
    idempotencyKey: z.string().min(8).max(191),
    collectorBuildRevision: z.string().trim().min(1).max(128),
    sentAt: utcInstant,
    completedAt: utcInstant,
    answerText: z.string().refine((value) => value.trim().length > 0, "must not be blank"),
    citations: z.array(appResultCitationSchema).max(APP_RESULT_LIMITS.citations),
    citationsPartial: z.boolean().optional(),
    // Only for a task with a `citationRule`. How many sources the platform showed, each counted
    // once, and how many usable ones the limits of `citations` left out.
    citationsDisplayed: citationCount.optional(),
    citationsOmitted: citationCount.optional(),
    citationsStatus: z.enum(["read", "absent", "unreadable", "not_declared"]),
    citationsIssue: z
      .string()
      .regex(/^[a-z][a-z0-9_]{0,63}$/u)
      .nullable(),
    searchState: z
      .object({
        webSearch: visibleState,
        deepThinking: visibleState,
        queryAvailability: appQueryAvailabilitySchema.optional(),
        searchQueries: z
          .array(z.string().trim().min(1).max(APP_RESULT_LIMITS.searchQueryChars))
          .max(APP_RESULT_LIMITS.searchQueries)
          .nullable(),
      })
      .strict()
      .nullable(),
    device: z
      .object({
        deviceId: z.string().trim().min(1).max(128),
        androidVersion: z.string().trim().min(1).max(32),
        abi: z.string().max(32).nullable(),
      })
      .strict(),
    app: z
      .object({
        package: z.string().trim().min(1).max(255),
        version: z.string().trim().min(1).max(64),
      })
      .strict(),
    screenshotSha256: z
      .string()
      .regex(/^[0-9a-fA-F]{64}$/u)
      .nullable(),
    // Sent when the task named an answer mode: the mode whose marker was seen on screen before
    // the send tap. Not derived from `searchState.deepThinking`, which stays an observation.
    confirmedAnswerMode: appAnswerModeSchema.optional(),
  })
  .strict()
  .superRefine((value, context) => {
    const state = value.searchState;
    if (
      state?.queryAvailability !== undefined &&
      ((state.queryAvailability === "available") !== (state.searchQueries?.length ?? 0) > 0 ||
        (state.queryAvailability === "empty" && state.searchQueries === null))
    )
      context.addIssue({
        code: "custom",
        path: ["searchState", "queryAvailability"],
        message: "inconsistent with the observed queries",
      });
    if ((value.citationsStatus === "unreadable") !== (value.citationsIssue !== null))
      context.addIssue({
        code: "custom",
        path: ["citationsIssue"],
        message: "set exactly when the sources were unreadable",
      });
    if ((value.citationsStatus === "read") !== value.citations.length > 0)
      context.addIssue({
        code: "custom",
        path: ["citations"],
        message: "non-empty exactly when the sources were read",
      });
    if (Buffer.byteLength(value.answerText, "utf8") > APP_RESULT_LIMITS.answerBytes)
      context.addIssue({ code: "custom", path: ["answerText"], message: "longer than 1 MiB" });
    if (estimatedJsonBytes(value.citations) > APP_RESULT_LIMITS.citationsEstimatedBytes)
      context.addIssue({ code: "custom", path: ["citations"], message: "too large" });
  });
export type AppResultSubmission = z.infer<typeof appResultSubmissionSchema>;
// Jogeoai.Api migration 086. Only the final, redacted bytes may be declared and uploaded.
export const APP_SCREENSHOT_LIMITS = {
  bytes: 20 * 1024 * 1024,
  width: 4096,
  height: 30000,
} as const;
export const appScreenshotUploadSchema = z
  .object({
    taskId: id,
    leaseVersion: z.number().int().positive(),
    sha256: z.string().regex(/^[0-9a-f]{64}$/u),
    content: z
      .instanceof(Uint8Array)
      .refine((bytes) => bytes.length > 0 && bytes.length <= APP_SCREENSHOT_LIMITS.bytes),
  })
  .strict();
export type AppScreenshotUpload = z.infer<typeof appScreenshotUploadSchema>;
export const appScreenshotResponseSchema = z.object({
  disposition: z.enum(["stored", "duplicate"]),
  checkId: id,
  sha256: z.string().regex(/^[0-9a-f]{64}$/u),
  contentType: z.enum(["image/png", "image/jpeg", "image/webp"]),
  byteSize: z.number().int().positive().max(APP_SCREENSHOT_LIMITS.bytes),
  width: z.number().int().positive().max(APP_SCREENSHOT_LIMITS.width),
  height: z.number().int().positive().max(APP_SCREENSHOT_LIMITS.height),
});
export type AppScreenshotResponse = z.infer<typeof appScreenshotResponseSchema>;

export const appResultResponseSchema = z.object({
  disposition: z.enum(["accepted", "duplicate", "stale"]),
  sampleId: id.nullable(),
  // Why the answer was not taken (`citation_unqualified`) and the counts it was judged by. For
  // logs only: a value of another shape must not turn a final answer into one to send again.
  reason: z.string().max(64).nullish().catch(null),
  citations: z
    .object({
      displayed: z.number().int().nonnegative().nullable(),
      usable: z.number().int().nonnegative().nullable(),
      minUsablePercent: z.number().int(),
    })
    .nullish()
    .catch(null),
});
export type AppResultResponse = z.infer<typeof appResultResponseSchema>;

// The control plane's size estimate (§9.6 limits): UTF-8 bytes of the serialized value plus the
// number of commas and colons in it, those inside strings included. Never lower than the real size.
export function estimatedJsonBytes(value: unknown): number {
  const text = JSON.stringify(value);
  let separators = 0;
  for (const character of text) if (character === "," || character === ":") separators += 1;
  return Buffer.byteLength(text, "utf8") + separators;
}

// ---- Errors (§9.1): every listed error has this body.

export const appControlPlaneErrorSchema = z.object({
  error: z.object({ code: z.string().min(1), message: z.string() }),
});
