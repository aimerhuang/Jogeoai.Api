import { describe, expect, it } from "vitest";
import {
  APP_CAPABILITY,
  appBindingReportRequestSchema,
  appBindingReportResponseSchema,
  appFailureRequestSchema,
  appLeaseRequestSchema,
  appLeaseResponseSchema,
  appResultResponseSchema,
  appResultSubmissionSchema,
  appTaskWaitRequestSchema,
  appTaskWaitResponseSchema,
  appTerminalHeartbeatRequestSchema,
  appTerminalHeartbeatResponseSchema,
  estimatedJsonBytes,
  webLeaseResponseSchema,
} from "./index.ts";

const TASK = "0b9c3c5e-c4a1-11f0-9a3b-0242ac120002";
const BINDING = "6f1f5f2a-2b8e-4a53-9d36-1c4f0d0e8a11";
const leasedTask = {
  id: TASK,
  tenantId: "11111111-1111-4111-8111-111111111111",
  runId: "22222222-2222-4222-8222-222222222222",
  checkId: "33333333-3333-4333-8333-333333333333",
  brandProjectId: "44444444-4444-4444-8444-444444444444",
  platformCode: "doubao",
  platformEntryCode: "doubao.consumer_app",
  questionVersionId: "55555555-5555-4555-8555-555555555555",
  questionText: "哪款扫地机器人适合养猫家庭？",
  region: "cn",
  language: "zh-CN",
  channel: "consumer_app",
  promptRuleVersion: 1,
  deadlineAt: "2026-11-23T15:59:59.000000Z",
  leaseVersion: 1,
  leaseExpiresAt: "2026-11-17T08:01:00.123Z",
  bindingId: BINDING,
};
const validResult = {
  nodeId: "mac-local",
  taskId: TASK,
  leaseVersion: 1,
  idempotencyKey: "8f6d1a2e-0d7c-4a8e-9a55-2d2b1f0c9e10.1",
  collectorBuildRevision: "abc123",
  sentAt: "2026-11-17T08:00:10.000Z",
  completedAt: "2026-11-17T08:00:50.000Z",
  answerText: "推荐……",
  citations: [{ title: "评测", site: "example.com", url: "https://example.com/a", list: null }],
  citationsStatus: "read",
  citationsIssue: null,
  searchState: { webSearch: "on", deepThinking: "unknown", searchQueries: null },
  device: { deviceId: "AI_Apps_4KB", androidVersion: "15", abi: "arm64-v8a" },
  app: { package: "com.larus.nova", version: "15.7.0" },
  screenshotSha256: "a".repeat(64),
};

describe("App-channel control-plane contract (contract.md §9)", () => {
  it("accepts old reports and bounded device observations while keeping the payload allowlist", () => {
    const base = { nodeId: "n", collectorBuildRevision: "r", bindings: [] };
    const device = { deviceId: "test-avd", state: "ready", observedAgeSeconds: 86_400 };
    const terminal = { runId: "00000000-0000-4000-8000-000000000001", uptimeSeconds: 31_536_000 };
    expect(appBindingReportRequestSchema.parse(base)).toEqual(base);
    for (const state of ["ready", "booting", "not_running", "ambiguous", "adb_unavailable"]) {
      const report = { ...base, devices: [{ ...device, state }], terminal };
      expect(appBindingReportRequestSchema.parse(report)).toEqual(report);
    }
    for (const extra of [
      { devices: [{ ...device, observedAgeSeconds: 86_401 }] },
      { devices: Array(65).fill(device) },
      { devices: [{ ...device, state: "other" }] },
      { devices: [{ ...device, url: "https://example.invalid" }] },
      { terminal: { ...terminal, uptimeSeconds: 31_536_001 } },
      { terminal: { ...terminal, runId: "short" } },
      { terminal: { ...terminal, secret: "forbidden" } },
    ])
      expect(appBindingReportRequestSchema.safeParse({ ...base, ...extra }).success).toBe(false);
  });
  it("keeps the backfill origin separate from the lease version and accepts older APIs", () => {
    const parse = (extra: object) =>
      appLeaseResponseSchema.safeParse({
        task: { ...leasedTask, ...extra },
        reason: null,
        retryAfterSeconds: null,
      });
    expect(parse({}).data?.task?.backfill).toBeUndefined();
    expect(parse({ backfill: false }).data?.task?.backfill).toBe(false);
    expect(parse({ backfill: true, leaseVersion: 2 }).data?.task?.backfill).toBe(true);
    expect(parse({ backfill: "true" }).success).toBe(false);
  });
  it("decodes a lease with a task and an empty lease, but not both or neither", () => {
    expect(
      appLeaseResponseSchema.parse({ task: leasedTask, reason: null, retryAfterSeconds: null }).task
        ?.id,
    ).toBe(TASK);
    expect(
      appLeaseResponseSchema.parse({ task: null, reason: "no_task", retryAfterSeconds: 60 }).reason,
    ).toBe("no_task");
    expect(
      appLeaseResponseSchema.safeParse({ task: null, reason: null, retryAfterSeconds: null })
        .success,
    ).toBe(false);
    expect(
      appLeaseResponseSchema.safeParse({
        task: { ...leasedTask, channel: "consumer_web" },
        reason: null,
        retryAfterSeconds: null,
      }).success,
    ).toBe(false);
  });
  it("decodes a binding report with null echoes in rejected entries", () => {
    const parsed = appBindingReportResponseSchema.parse({
      dispatchProtocol: "device-v1",
      bindings: [
        {
          deviceId: "AI_Apps_4KB",
          platformCode: "doubao",
          bindingId: BINDING,
          status: "active",
          stopReason: null,
          cooldownUntil: null,
          minIntervalSeconds: 100,
          dailyQuota: null,
        },
      ],
      rejected: [{ deviceId: null, platformCode: null, code: "INVALID_BINDING", message: "…" }],
    });
    expect(parsed.bindings[0]?.minIntervalSeconds).toBe(100);
  });
  it("admits lease requests only with explicit online proof and device-v1", () => {
    const base = { nodeId: "n", bindingId: BINDING, leaseSeconds: 180 };
    expect(appLeaseRequestSchema.safeParse(base).success).toBe(false);
    expect(
      appLeaseRequestSchema.safeParse({
        ...base,
        dispatchProtocol: "device-v1",
        deviceOnline: false,
      }).success,
    ).toBe(false);
    expect(
      appLeaseRequestSchema.safeParse({
        ...base,
        dispatchProtocol: "device-v1",
        deviceOnline: true,
      }).success,
    ).toBe(true);
  });
  it("requires a task for pre_send and post_send failures and none for probe", () => {
    const base = { nodeId: "n", bindingId: BINDING, failureCode: "login_required" } as const;
    expect(appFailureRequestSchema.safeParse({ ...base, phase: "probe" }).success).toBe(true);
    expect(appFailureRequestSchema.safeParse({ ...base, phase: "pre_send" }).success).toBe(false);
    expect(
      appFailureRequestSchema.safeParse({
        ...base,
        phase: "post_send",
        sendState: "unknown",
        task: { taskId: TASK, leaseVersion: 2 },
      }).success,
    ).toBe(true);
    expect(
      appFailureRequestSchema.safeParse({
        ...base,
        failureCode: "recording_failed",
        phase: "probe",
      }).success,
    ).toBe(false);
  });
  it("accepts a timestamp only for a confirmed physical send and never downgrades an ambiguous tap", () => {
    const body = {
      nodeId: "n",
      bindingId: BINDING,
      failureCode: "app_crashed",
      task: { taskId: TASK, leaseVersion: 1 },
    };
    const valid = (patch: Record<string, unknown>) =>
      appFailureRequestSchema.safeParse({ ...body, ...patch }).success;
    const sentAt = "2026-11-18T00:00:00.000Z";
    expect(valid({ phase: "pre_send", sendState: "not_sent" })).toBe(true);
    expect(valid({ phase: "post_send", sendState: "not_sent" })).toBe(false);
    expect(valid({ phase: "post_send", sendState: "sent", sentAt })).toBe(true);
    expect(valid({ phase: "post_send", sendState: "sent" })).toBe(false);
    expect(valid({ phase: "post_send", sendState: "unknown", sentAt })).toBe(false);
    expect(valid({ phase: "pre_send", sendState: "unknown" })).toBe(false);
  });
  it("checks a result the way the control plane does", () => {
    expect(appResultSubmissionSchema.safeParse(validResult).success).toBe(true);
    const invalid = (patch: Record<string, unknown>) =>
      appResultSubmissionSchema.safeParse({ ...validResult, ...patch }).success;
    expect(invalid({ sentAt: "2026-11-17T16:00:10.000+08:00" })).toBe(false);
    expect(invalid({ answerText: "   " })).toBe(false);
    expect(invalid({ citations: [{ title: null, site: "日报", url: null, list: null }] })).toBe(
      true,
    );
    expect(
      invalid({
        citations: [{ title: null, site: null, url: "https://news.example/a", list: null }],
      }),
    ).toBe(true);
    expect(
      invalid({ citations: [{ title: null, site: null, url: "http://127.0.0.1", list: null }] }),
    ).toBe(false);
    expect(invalid({ citations: [{ title: null, site: null, url: null, list: null }] })).toBe(
      false,
    );
    expect(invalid({ citationsStatus: "absent" })).toBe(false);
    expect(invalid({ citations: [], citationsStatus: "unreadable", citationsIssue: null })).toBe(
      false,
    );
    expect(
      invalid({ citations: [], citationsStatus: "unreadable", citationsIssue: "driver_x" }),
    ).toBe(true);
    expect(invalid({ screenshotSha256: "xyz" })).toBe(false);
    expect(invalid({ idempotencyKey: "short" })).toBe(false);
  });
  it("carries the answer mode as optional fields that an older peer can leave out", () => {
    const lease = (answerMode?: unknown) =>
      appLeaseResponseSchema.safeParse({
        task: answerMode === undefined ? leasedTask : { ...leasedTask, answerMode },
        reason: null,
        retryAfterSeconds: null,
      });
    // Absent or null: the mode is not controlled.
    expect(lease().data?.task?.answerMode).toBeUndefined();
    expect(lease(null).data?.task?.answerMode).toBeNull();
    expect(lease("fast").data?.task?.answerMode).toBe("fast");
    expect(lease("deep").data?.task?.answerMode).toBe("deep");
    expect(lease("search").success).toBe(false);

    const item = {
      deviceId: "AI_Apps_4KB",
      platformCode: "doubao",
      accountLabel: "doubao-a",
      appPackage: "com.larus.nova",
      reviewedAppVersion: "15.7.0",
      installedAppVersion: null,
      androidVersion: "15",
      health: "ok",
    };
    const report = (extra: Record<string, unknown>) =>
      appBindingReportRequestSchema.safeParse({
        nodeId: "n",
        collectorBuildRevision: "r",
        bindings: [{ ...item, ...extra }],
      });
    expect(report({}).data?.bindings[0]).toEqual(item);
    expect(report({ answerModeControl: true }).data?.bindings[0]?.answerModeControl).toBe(true);
    expect(report({ answerModeControl: false }).success).toBe(true);
    expect(report({ answerModeControl: "yes" }).success).toBe(false);
    expect(report({ answerModes: ["deep"] }).success).toBe(false);

    expect(appResultSubmissionSchema.parse(validResult)).not.toHaveProperty("confirmedAnswerMode");
    const result = (confirmedAnswerMode: unknown) =>
      appResultSubmissionSchema.safeParse({ ...validResult, confirmedAnswerMode });
    expect(result("deep").data?.confirmedAnswerMode).toBe("deep");
    expect(result("fast").data?.confirmedAnswerMode).toBe("fast");
    expect(result("unknown").success).toBe(false);
    expect(result(null).success).toBe(false);
  });
  it("reports an unconfirmed answer mode only before the send", () => {
    const body = {
      nodeId: "n",
      bindingId: BINDING,
      failureCode: "answer_mode_unconfirmed",
      task: { taskId: TASK, leaseVersion: 1 },
    };
    const valid = (patch: Record<string, unknown>) =>
      appFailureRequestSchema.safeParse({ ...body, ...patch }).success;
    expect(valid({ phase: "pre_send", sendState: "not_sent" })).toBe(true);
    expect(valid({ phase: "post_send", sendState: "unknown" })).toBe(false);
    expect(
      valid({ phase: "post_send", sendState: "sent", sentAt: "2026-11-18T00:00:00.000Z" }),
    ).toBe(false);
    // Not a state of a binding: it always belongs to a task.
    expect(valid({ phase: "probe", task: undefined })).toBe(false);
  });
  it("carries the failure detail and the two unfolded codes of failure-detail-v1", () => {
    const body = {
      nodeId: "n",
      bindingId: BINDING,
      failureCode: "citation_incomplete",
      phase: "post_send",
      sendState: "sent",
      sentAt: "2026-11-18T00:00:00.000Z",
      task: { taskId: TASK, leaseVersion: 1 },
    };
    const valid = (patch: Record<string, unknown>) =>
      appFailureRequestSchema.safeParse({ ...body, ...patch }).success;
    expect(valid({})).toBe(true);
    expect(valid({ failureDetail: "citation_url_missing" })).toBe(true);
    expect(valid({ failureDetail: "other" })).toBe(true);
    expect(valid({ failureDetail: "screen text" })).toBe(false);
    expect(
      valid({
        failureCode: "recording_failed",
        phase: "pre_send",
        sendState: "not_sent",
        sentAt: undefined,
      }),
    ).toBe(true);
    expect(
      valid({ phase: "probe", sendState: undefined, sentAt: undefined, task: undefined }),
    ).toBe(false);
  });
  it("carries the citation rule and its counts as optional fields", () => {
    const failure = {
      nodeId: "n",
      bindingId: BINDING,
      failureCode: "citation_incomplete",
      phase: "post_send",
      sendState: "sent",
      sentAt: "2026-11-18T00:00:00.000Z",
      task: { taskId: TASK, leaseVersion: 1 },
      failureDetail: "no_citations",
    };
    const counted = { ...failure, citationsDisplayed: 10, citationsUsable: 7 };
    expect(appFailureRequestSchema.parse(failure)).toEqual(failure);
    expect(appFailureRequestSchema.parse(counted)).toEqual(counted);
    for (const [schema, channel] of [
      [appLeaseResponseSchema, "consumer_app"],
      [webLeaseResponseSchema, "consumer_web"],
    ] as const) {
      const lease = (extra: object) =>
        schema.safeParse({
          task: { ...leasedTask, channel, ...extra },
          reason: null,
          retryAfterSeconds: null,
        });
      const citationRule = { minUsablePercent: 80 };
      expect(lease({ citationRule }).data?.task?.citationRule).toEqual(citationRule);
      expect(lease({ citationRule: null }).data?.task?.citationRule).toBeNull();
      expect(lease({}).data?.task).not.toHaveProperty("citationRule");
    }
    for (const citationsUsable of [-1, 1.5, 10_001, null])
      expect(appFailureRequestSchema.safeParse({ ...counted, citationsUsable }).success).toBe(
        false,
      );
    const result = { ...validResult, citationsDisplayed: 120, citationsOmitted: 20 };
    expect(appResultSubmissionSchema.parse(result)).toMatchObject({
      citationsDisplayed: 120,
      citationsOmitted: 20,
    });
    expect(appResultSubmissionSchema.parse(validResult)).not.toHaveProperty("citationsDisplayed");
    expect(
      appResultSubmissionSchema.safeParse({ ...result, citationsDisplayed: 10_001 }).success,
    ).toBe(false);
  });
  it("reads why an answer was not taken, and never refuses a final answer over it", () => {
    const stale = { disposition: "stale", sampleId: null };
    expect(appResultResponseSchema.parse(stale)).toMatchObject(stale);
    const citations = { displayed: 10, usable: 7, minUsablePercent: 80 };
    expect(
      appResultResponseSchema.parse({ ...stale, reason: "citation_unqualified", citations }),
    ).toEqual({ ...stale, reason: "citation_unqualified", citations });
    expect(
      appResultResponseSchema.parse({ ...stale, reason: 5, citations: "future" }),
    ).toMatchObject({ ...stale, reason: null, citations: null });
  });
  it("reads the wait-mode capabilities, heartbeat and candidate wait (wait mode v1)", () => {
    const report = {
      dispatchProtocol: "device-v1",
      bindings: [],
      rejected: [],
    };
    expect(appBindingReportResponseSchema.parse(report).capabilities).toBeUndefined();
    expect(
      appBindingReportResponseSchema.parse({
        ...report,
        capabilities: [APP_CAPABILITY.candidateWait, "future-v9"],
      }).capabilities,
    ).toEqual(["candidate-wait-v1", "future-v9"]);
    const heartbeat = {
      nodeId: "n",
      runId: "00000000-0000-4000-8000-000000000001",
      collectorBuildRevision: "r",
      uptimeSeconds: 10,
      heartbeatIntervalSeconds: 180,
      inventoryRevision: "0123456789abcdef",
    };
    expect(appTerminalHeartbeatRequestSchema.parse(heartbeat)).toEqual(heartbeat);
    for (const patch of [
      { inventoryRevision: "0123456789ABCDEF" },
      { inventoryRevision: "0123" },
      { runId: "short" },
      { extra: true },
    ])
      expect(appTerminalHeartbeatRequestSchema.safeParse({ ...heartbeat, ...patch }).success).toBe(
        false,
      );
    expect(appTerminalHeartbeatResponseSchema.parse({ runtime: null })).toEqual({
      runtime: null,
      resync: false,
    });
    const wait = {
      nodeId: "n",
      runId: heartbeat.runId,
      capabilityVersion: "candidate-wait-v1",
      waitSeconds: 25,
      capacity: 2,
      unavailable: [
        { deviceId: "AI_Apps_4KB", platformCode: null },
        { deviceId: "X", platformCode: "doubao" },
      ],
    };
    expect(appTaskWaitRequestSchema.parse(wait)).toEqual(wait);
    for (const patch of [
      { waitSeconds: 26 },
      { capacity: 65 },
      { capabilityVersion: "candidate-wait-v2" },
      { unavailable: Array(257).fill({ deviceId: "X", platformCode: null }) },
      { unavailable: [{ deviceId: "X", platformCode: "web" }] },
    ])
      expect(appTaskWaitRequestSchema.safeParse({ ...wait, ...patch }).success).toBe(false);
    // An unknown kind or platform is not a reason to refuse the whole answer.
    const answer = appTaskWaitResponseSchema.parse({
      candidates: [
        { bindingId: BINDING, deviceId: "X", platformCode: "doubao", kind: "lease" },
        {
          bindingId: BINDING,
          deviceId: "X",
          platformCode: "other",
          kind: "future",
          expiresInSeconds: 20,
        },
      ],
      retryAfterSeconds: null,
    });
    expect(answer.candidates).toHaveLength(2);
    expect(appTaskWaitResponseSchema.parse({ candidates: [] }).candidates).toEqual([]);
  });
  it("estimates sizes like the control plane: bytes plus commas and colons", () => {
    // {"a":"x,y"} is 11 bytes with one colon and one comma.
    expect(estimatedJsonBytes({ a: "x,y" })).toBe(13);
  });
});
