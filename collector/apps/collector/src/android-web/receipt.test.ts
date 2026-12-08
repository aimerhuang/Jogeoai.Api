import { randomUUID } from "node:crypto";
import { afterEach, expect, it, vi } from "vitest";
import { WebApi } from "./api.ts";
import { hash } from "./contracts.ts";
import { Journal, type State } from "./journal.ts";
import { deliveryBody, resultHash, upload } from "./receipt.ts";

const answer: NonNullable<State["answer"]> = {
  answerText: "answer",
  sourceStatus: "partial",
  reportedCitationCount: 1,
  citations: [
    { url: "https://example.com/a", title: "\u0085\ufeffTitle\ufeff\u0085" },
    { url: "https://example.com/b", title: "\u0085" },
  ],
  searchQueries: ["\u0085query\u0085", "query"],
};

function pendingUpload() {
  const nodeId = "test-node";
  const deadline = new Date(Date.now() + 60_000).toISOString();
  const state: State = {
    nodeId,
    task: {
      taskId: randomUUID(),
      checkId: randomUUID(),
      runId: randomUUID(),
      bindingId: randomUUID(),
      tenantId: randomUUID(),
      siteId: randomUUID(),
      promptId: randomUUID(),
      promptText: "question",
      promptSha256: hash("question"),
      platformCode: "kimi",
      entryCode: "kimi.consumer_web",
      deviceId: "device",
      browserPackage: "com.android.browser",
      contractVersion: "test",
      leaseVersion: 3,
      leaseUntil: deadline,
      queueDeadlineAt: deadline,
      executionDeadlineAt: deadline,
      recoveryOnly: true,
    },
    targetId: "original-target",
    intent: true,
    sent: true,
    answer,
    idempotencyKey: randomUUID(),
  };
  const api = new WebApi(
    {
      api: "http://localhost/",
      nodeId,
      adb: "unused",
      ldconsole: "unused",
      vmRoot: "unused",
      spool: "unused",
      devices: [],
    },
    "test",
  );
  const journal = new Journal("unused", Buffer.alloc(32), nodeId);
  const clear = vi.spyOn(journal, "clear").mockResolvedValue();
  const archive = vi.spyOn(journal, "retainForReview").mockResolvedValue();
  const log = vi.spyOn(console, "warn").mockImplementation(() => {});
  const fetch = vi.spyOn(globalThis, "fetch");
  return { state, api, journal, clear, archive, log, fetch };
}

afterEach(() => vi.restoreAllMocks());

it("verifies the .NET-normalized receipt without changing the original journal payload", async () => {
  const { api, state, journal, fetch, clear } = pendingUpload();
  // Produced with .NET String.Trim, UTF8 byte lengths and SHA256.
  const digest = "29c9e155acfa0d4a6aaa2d705fc0246730a64c5d2c87c3ebfbd6ed3ff081520d";
  expect(resultHash(deliveryBody(answer))).toBe(digest);
  fetch.mockResolvedValueOnce(
    Response.json({
      disposition: "duplicate",
      originalDisposition: "accepted",
      resultHash: digest,
      checkId: state.task.checkId,
      idempotencyKey: state.idempotencyKey,
    }),
  );
  await upload(api, state, journal);
  const submitted = JSON.parse(String(fetch.mock.calls[0]?.[1]?.body));
  expect(submitted.citations[0].title).toBe(answer.citations[0]!.title);
  expect(submitted.searchQueries).toEqual(answer.searchQueries);
  expect(submitted).not.toHaveProperty("completedAt");
  expect(clear).toHaveBeenCalledWith(state.task, expect.any(String));
});

it("requests review for a fully received but malformed success receipt", async () => {
  const { api, state, journal, fetch, archive } = pendingUpload();
  fetch.mockResolvedValueOnce(new Response("bad JSON")).mockResolvedValueOnce(
    Response.json({
      disposition: "accepted",
      attemptEnded: true,
      resultDisposition: "review_required",
    }),
  );
  await upload(api, state, journal);
  const failure = JSON.parse(String(fetch.mock.calls[1]?.[1]?.body));
  expect(failure).toMatchObject({
    code: "receipt_unverified",
    leaseVersion: state.task.leaseVersion,
  });
  expect(archive).toHaveBeenCalledWith(state.task, undefined);
});

it("keeps the original journal when the success response stream is interrupted", async () => {
  const { api, state, journal, fetch, archive, clear } = pendingUpload();
  const response = new Response();
  vi.spyOn(response, "json").mockRejectedValue(new TypeError("terminated"));
  fetch.mockResolvedValueOnce(response);
  await expect(upload(api, state, journal)).rejects.toMatchObject({ retryable: true });
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(archive).not.toHaveBeenCalled();
  expect(clear).not.toHaveBeenCalled();
});

it.each([401, 403, 408, 429])(
  "preserves a pending result when the API returns %i",
  async (status) => {
    const { api, state, journal, fetch, archive, clear } = pendingUpload();
    fetch.mockResolvedValueOnce(new Response(null, { status }));
    await expect(upload(api, state, journal)).rejects.toHaveProperty("status", status);
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(clear).not.toHaveBeenCalled();
    expect(archive).not.toHaveBeenCalled();
  },
);

it.each([
  ["RESULT_IDEMPOTENCY_CONFLICT", "RESULT_IDEMPOTENCY_CONFLICT"],
  ["unsafe text\nwith details", "HTTP_409"],
])("logs only the API rejection code or HTTP status", async (code, expected) => {
  const { api, state, journal, fetch, log } = pendingUpload();
  fetch
    .mockResolvedValueOnce(
      Response.json({ error: { code, message: "private details" } }, { status: 409 }),
    )
    .mockResolvedValueOnce(Response.json({ disposition: "accepted", attemptEnded: true }));
  await upload(api, state, journal);
  expect(JSON.parse(String(log.mock.calls[0]?.[0]))).toEqual({
    event: "result_rejected",
    apiCode: expected,
  });
  expect(JSON.stringify(log.mock.calls)).not.toContain("private details");
});
