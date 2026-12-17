import { describe, expect, it, vi } from "vitest";
import type { AppControlPlane, AppControlPlaneError } from "./control-plane.ts";
import { AppControlPlaneClient, controlPlaneUrlProblem, waitTimeoutMs } from "./control-plane.ts";

const BINDING = "6f1f5f2a-2b8e-4a53-9d36-1c4f0d0e8a11";
const config = {
  apiUrl: "http://127.0.0.1:5260",
  nodeToken: "node-token-secret",
  timeoutMs: 1_000,
};

function fakeFetch(status: number, body: unknown) {
  const seen: { url: string; init: RequestInit }[] = [];
  const request = (async (url: URL | string, init?: RequestInit) => {
    seen.push({ url: String(url), init: init! });
    return new Response(typeof body === "string" ? body : JSON.stringify(body), { status });
  }) as typeof fetch;
  return { request, seen };
}
const signal = new AbortController().signal;
const lease = {
  nodeId: "mac-local",
  bindingId: BINDING,
  leaseSeconds: 180,
  dispatchProtocol: "device-v1",
  deviceOnline: true,
} as const;

describe("App control-plane client", () => {
  it("sends detailed reports to a device-v1 server that ignores them and then reads a lease", async () => {
    const oldReport = fakeFetch(200, { dispatchProtocol: "device-v1", bindings: [], rejected: [] });
    const oldLease = fakeFetch(200, { task: null, reason: "no_task", retryAfterSeconds: 60 });
    const client = new AppControlPlaneClient(config, (url, init) =>
      String(url).endsWith("/leases") ? oldLease.request(url, init) : oldReport.request(url, init),
    );
    const body = {
      nodeId: "n",
      collectorBuildRevision: "r",
      bindings: [],
      devices: [{ deviceId: "synthetic", state: "ready" as const, observedAgeSeconds: 2 }],
      terminal: { runId: "test-run-00000001", uptimeSeconds: 10 },
    };
    await expect(client.reportBindings(body, signal)).resolves.toMatchObject({
      dispatchProtocol: "device-v1",
    });
    expect(JSON.parse(String(oldReport.seen[0]?.init.body))).toEqual(body);
    await expect(client.lease(lease, signal)).resolves.toMatchObject({
      task: null,
      reason: "no_task",
    });
    expect(oldLease.seen).toHaveLength(1);
  });
  it("does not accept a legacy registration response as proof the server supports device-v1", async () => {
    const { request } = fakeFetch(200, { bindings: [], rejected: [] });
    await expect(
      new AppControlPlaneClient(config, request).reportBindings(
        { nodeId: "n", collectorBuildRevision: "r", bindings: [] },
        signal,
      ),
    ).rejects.toMatchObject({ kind: "unavailable" });
  });
  it("posts the confirmed send to its own idempotent endpoint with the task, attempt and timestamp", async () => {
    const { request, seen } = fakeFetch(200, { disposition: "duplicate" });
    const body = {
      nodeId: "n",
      bindingId: BINDING,
      taskId: "11111111-1111-4111-8111-111111111111",
      leaseVersion: 2,
      sentAt: "2026-11-18T08:10:11.112Z",
    };
    expect(await new AppControlPlaneClient(config, request).reportSent(body, signal)).toEqual({
      disposition: "duplicate",
    });
    expect(seen[0]!.url).toBe("http://127.0.0.1:5260/internal/collector/app/sent");
    expect(JSON.parse(String(seen[0]!.init.body))).toEqual(body);
  });
  it("posts to /internal/collector/app/<route> with the node token and decodes the response", async () => {
    const { request, seen } = fakeFetch(200, {
      task: null,
      reason: "no_task",
      retryAfterSeconds: 60,
    });
    const response = await new AppControlPlaneClient(config, request).lease(lease, signal);
    expect(response.reason).toBe("no_task");
    expect(seen[0]!.url).toBe("http://127.0.0.1:5260/internal/collector/app/leases");
    expect(seen[0]!.init.redirect).toBe("error");
    expect((seen[0]!.init.headers as Record<string, string>).authorization).toBe(
      "Bearer node-token-secret",
    );
    expect(JSON.parse(String(seen[0]!.init.body))).toEqual(lease);
  });
  it("classifies errors: 409 stale, 4xx rejected with its code, 5xx and bad bodies unavailable", async () => {
    const error = async (status: number, body: unknown) =>
      new AppControlPlaneClient(config, fakeFetch(status, body).request).lease(lease, signal).then(
        () => undefined,
        (caught: unknown) => caught as AppControlPlaneError,
      );
    expect(await error(409, { error: { code: "STALE_LEASE", message: "" } })).toMatchObject({
      kind: "stale",
      code: "STALE_LEASE",
    });
    expect(await error(403, { error: { code: "APP_NODE_DISABLED", message: "" } })).toMatchObject({
      kind: "rejected",
      status: 403,
      code: "APP_NODE_DISABLED",
    });
    // A framework 400 without the agreed shape is still a refusal.
    expect(await error(400, "not json")).toMatchObject({ kind: "rejected", code: null });
    expect(await error(500, "Internal Server Error")).toMatchObject({ kind: "unavailable" });
    // Only a 2xx with an unusable body keeps its 2xx status: the server acted on the request.
    expect(await error(200, { unexpected: true })).toMatchObject({
      kind: "unavailable",
      status: 200,
    });
    expect(await error(201, "not json")).toMatchObject({ kind: "unavailable", status: 201 });
  });
  it("maps network failures to unavailable and never sends a body the contract refuses", async () => {
    const throwing = (async () => {
      throw new TypeError("fetch failed");
    }) as typeof fetch;
    await expect(
      new AppControlPlaneClient(config, throwing).lease(lease, signal),
    ).rejects.toMatchObject({ kind: "unavailable" });
    const { request, seen } = fakeFetch(200, {});
    await expect(
      new AppControlPlaneClient(config, request).lease({ ...lease, leaseSeconds: 1_000 }, signal),
    ).rejects.toMatchObject({ kind: "invalid_request" });
    expect(seen).toHaveLength(0);
  });
  it("identifies a transport failure without leaking the request or error", async () => {
    const cause = Object.assign(new Error("private address"), { code: "EAI_AGAIN" });
    const client = new AppControlPlaneClient(config, async () => {
      throw new TypeError(config.nodeToken, { cause });
    });
    await expect(client.lease(lease, signal)).rejects.toMatchObject({
      kind: "unavailable",
      code: "EAI_AGAIN",
      message: "unavailable:EAI_AGAIN",
    });
  });
  it("budgets a short heartbeat and a longer idempotent result submission", async () => {
    const timeouts = vi.spyOn(AbortSignal, "timeout");
    try {
      const sentAt = new Date().toISOString();
      const client = new AppControlPlaneClient(
        { ...config, timeoutMs: 15_000 },
        fakeFetch(503, {}).request,
      );
      await expect(
        client.heartbeat(
          { nodeId: "n", taskId: BINDING, leaseVersion: 1, extendSeconds: 180 },
          signal,
        ),
      ).rejects.toMatchObject({ status: 503 });
      expect(timeouts).toHaveBeenLastCalledWith(10_000);
      await expect(
        client.submitResult(
          {
            nodeId: "n",
            taskId: BINDING,
            leaseVersion: 1,
            idempotencyKey: BINDING,
            collectorBuildRevision: "r",
            sentAt,
            completedAt: sentAt,
            answerText: "test",
            citations: [],
            citationsStatus: "absent",
            citationsIssue: null,
            searchState: null,
            device: { deviceId: "d", androidVersion: "10", abi: null },
            app: { package: "p", version: "1" },
            screenshotSha256: null,
          },
          signal,
        ),
      ).rejects.toMatchObject({ status: 503 });
      expect(timeouts).toHaveBeenLastCalledWith(60_000);
    } finally {
      timeouts.mockRestore();
    }
  });
  it("computes a conservative monotonic heartbeat deadline from server Date and fails closed without it", async () => {
    const server = new Date("2020-02-02T02:02:02Z");
    const expires = new Date(+server + 12000).toISOString();
    for (const header of [server.toUTCString(), null]) {
      const client = new AppControlPlaneClient(config, async () =>
        Response.json({ leaseExpiresAt: expires }, { headers: header ? { date: header } : {} }),
      );
      const start = performance.now();
      const receipt = await client.heartbeat(
        { nodeId: "n", taskId: BINDING, leaseVersion: 1, extendSeconds: 60 },
        signal,
      );
      if (header) {
        // 12 s of lease less the 3 s margin, counted from the start of the request.
        expect(receipt.deadlineMs).toBeGreaterThanOrEqual(start + 8999);
        expect(receipt.deadlineMs).toBeLessThanOrEqual(performance.now() + 9001);
      } else expect(receipt.deadlineMs).toBe(-Infinity);
    }
  });
  it("applies the same 3 s margin to the deadline of a leased task", async () => {
    const server = new Date("2020-02-02T02:02:02Z");
    const task = {
      id: "11111111-1111-4111-8111-111111111111",
      tenantId: "11111111-1111-4111-8111-111111111111",
      runId: "22222222-2222-4222-8222-222222222222",
      checkId: "33333333-3333-4333-8333-333333333333",
      brandProjectId: "44444444-4444-4444-8444-444444444444",
      platformCode: "doubao",
      platformEntryCode: "doubao.consumer_app",
      questionVersionId: "55555555-5555-4555-8555-555555555555",
      questionText: "合成租户提问",
      region: "cn",
      language: "zh-CN",
      channel: "consumer_app",
      promptRuleVersion: 1,
      deadlineAt: "2020-02-02T15:59:59.000Z",
      leaseVersion: 1,
      leaseExpiresAt: new Date(+server + 180_000).toISOString(),
      bindingId: BINDING,
    };
    const client: AppControlPlane = new AppControlPlaneClient(config, async () =>
      Response.json(
        { task, reason: null, retryAfterSeconds: null },
        { headers: { date: server.toUTCString() } },
      ),
    );
    const start = performance.now();
    const leased = await client.lease(lease, signal);
    expect(leased.task?.id).toBe(task.id);
    expect(leased.deadlineMs).toBeGreaterThanOrEqual(start + 176_999);
    expect(leased.deadlineMs).toBeLessThanOrEqual(performance.now() + 177_001);
  });
  it("retains Retry-After milliseconds for a 429", async () => {
    const client = new AppControlPlaneClient(
      config,
      async () => new Response(null, { status: 429, headers: { "Retry-After": "17" } }),
    );
    await expect(client.lease(lease, signal)).rejects.toMatchObject({
      status: 429,
      retryAfterMs: 17000,
    });
  });
  it("posts the terminal heartbeat and the candidate wait, the wait with its own timeout", async () => {
    const timeouts = vi.spyOn(AbortSignal, "timeout");
    try {
      const heartbeat = fakeFetch(200, {
        runtime: { heartbeatIntervalSeconds: 180, webProbeIntervalSeconds: 120 },
        resync: true,
      });
      const heartbeatBody = {
        nodeId: "n",
        runId: "test-run-00000001",
        collectorBuildRevision: "r",
        uptimeSeconds: 12,
        heartbeatIntervalSeconds: 180,
        inventoryRevision: "0123456789abcdef",
      };
      expect(
        await new AppControlPlaneClient(config, heartbeat.request).terminalHeartbeat(
          heartbeatBody,
          signal,
        ),
      ).toEqual({
        runtime: { heartbeatIntervalSeconds: 180, webProbeIntervalSeconds: 120 },
        resync: true,
      });
      expect(heartbeat.seen[0]!.url).toBe(
        "http://127.0.0.1:5260/internal/collector/app/terminal/heartbeat",
      );
      expect(JSON.parse(String(heartbeat.seen[0]!.init.body))).toEqual(heartbeatBody);
      expect(timeouts).toHaveBeenLastCalledWith(config.timeoutMs);

      const wait = fakeFetch(200, { candidates: [] });
      const waitBody = {
        nodeId: "n",
        runId: "test-run-00000001",
        capabilityVersion: "candidate-wait-v1" as const,
        waitSeconds: 25,
        capacity: 2,
        unavailable: [{ deviceId: "AI_Apps_4KB", platformCode: null }],
      };
      expect(
        await new AppControlPlaneClient(config, wait.request).waitForCandidates(waitBody, signal),
      ).toEqual({ candidates: [] });
      expect(wait.seen[0]!.url).toBe("http://127.0.0.1:5260/internal/collector/app/tasks/wait");
      expect(JSON.parse(String(wait.seen[0]!.init.body))).toEqual(waitBody);
      // waitSeconds + 10 s, not the 1 s ordinary request timeout of this client.
      expect(timeouts).toHaveBeenLastCalledWith(35_000);
      expect(waitTimeoutMs(5)).toBe(15_000);
    } finally {
      timeouts.mockRestore();
    }
  });
  it("classifies a 404 of the wait-mode routes as rejected, the server having the switch off", async () => {
    const off = fakeFetch(404, { error: { code: "NOT_FOUND", message: "" } });
    const client = new AppControlPlaneClient(config, off.request);
    await expect(
      client.waitForCandidates(
        {
          nodeId: "n",
          runId: "test-run-00000001",
          capabilityVersion: "candidate-wait-v1",
          waitSeconds: 25,
          capacity: 1,
          unavailable: [],
        },
        signal,
      ),
    ).rejects.toMatchObject({ kind: "rejected", status: 404 });
    await expect(
      client.terminalHeartbeat(
        {
          nodeId: "n",
          runId: "test-run-00000001",
          collectorBuildRevision: "r",
          uptimeSeconds: 0,
          heartbeatIntervalSeconds: 60,
          inventoryRevision: "0123456789abcdef",
        },
        signal,
      ),
    ).rejects.toMatchObject({ kind: "rejected", status: 404 });
  });
  it("refuses the Mock and fixture queues and URLs with credentials", () => {
    expect(controlPlaneUrlProblem("http://127.0.0.1:5260")).toBeUndefined();
    expect(controlPlaneUrlProblem("http://127.0.0.1:4311")).toMatch(/Mock/u);
    expect(controlPlaneUrlProblem("http://localhost:4312/")).toMatch(/fixture/u);
    expect(controlPlaneUrlProblem("http://user:pass@example.com")).toMatch(/credentials/u);
    expect(controlPlaneUrlProblem("ftp://example.com")).toMatch(/http/u);
  });
});

describe("App long screenshot upload (086)", () => {
  const body = {
    taskId: BINDING,
    leaseVersion: 7,
    sha256: "a".repeat(64),
    content: Buffer.from([0, 1, 2, 255]),
  };
  const receipt = {
    checkId: BINDING,
    sha256: body.sha256,
    contentType: "image/png",
    width: 800,
    height: 20000,
    byteSize: 4,
  };
  it.each(["stored", "duplicate"])(
    "PUTs only the exact binary under the original lease: %s",
    async (disposition) => {
      const { request, seen } = fakeFetch(200, { ...receipt, disposition });
      const client = new AppControlPlaneClient(config, request);
      await expect(client.uploadScreenshot(body, signal)).resolves.toEqual({
        ...receipt,
        disposition,
      });
      expect(seen[0]!.url).toBe(
        `${config.apiUrl}/internal/collector/app/results/${BINDING}/screenshot?leaseVersion=7`,
      );
      expect(seen[0]!.init).toMatchObject({
        method: "PUT",
        redirect: "error",
        headers: {
          authorization: `Bearer ${config.nodeToken}`,
          "X-Content-Sha256": body.sha256,
          "content-type": "image/png",
        },
      });
      expect(seen[0]!.init.body).toEqual(body.content);
    },
  );
  it("rejects a bad lease before sending, and a mismatched receipt after sending", async () => {
    const { request, seen } = fakeFetch(200, {
      ...receipt,
      disposition: "stored",
      sha256: "b".repeat(64),
    });
    const client = new AppControlPlaneClient(config, request);
    await expect(
      client.uploadScreenshot({ ...body, leaseVersion: 0 }, signal),
    ).rejects.toMatchObject({ kind: "invalid_request" });
    await expect(
      client.uploadScreenshot({ ...body, content: Buffer.alloc(20 * 1024 * 1024 + 1) }, signal),
    ).rejects.toMatchObject({ kind: "invalid_request" });
    expect(seen).toHaveLength(0);
    await expect(client.uploadScreenshot(body, signal)).rejects.toMatchObject({
      kind: "unavailable",
    });
  });
});
