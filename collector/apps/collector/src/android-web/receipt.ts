import { z } from "zod";
import { hash } from "./contracts.ts";
import type { Journal, State } from "./journal.ts";
import { WebApiError, type WebApi } from "./api.ts";
type Answer = NonNullable<State["answer"]>;
// The web node build reported with each result and in the online heartbeat.
export const WEB_BUILD_REVISION = "android-browser-v1";
const acknowledged = z.enum(["accepted", "duplicate"]);
// The API accepted the failure report and ended the attempt.
export const endedReceipt = z.object({ disposition: acknowledged, attemptEnded: z.literal(true) });
const reviewReceipt = z.object({
  disposition: acknowledged,
  resultDisposition: z.literal("review_required"),
});
export function deliveryBody(answer: Answer) {
  const searchQueries =
    answer.searchQueries === undefined
      ? null
      : [...new Set(answer.searchQueries.map((q) => q.trim()).filter(Boolean))];
  return {
    ...answer,
    citations: answer.citations.map((v, i) => ({
      url: v.url,
      title: v.title?.trim() || null,
      position: i + 1,
    })),
    searchQueries,
    queryAvailability:
      searchQueries === null ? "not_exposed" : searchQueries.length ? "available" : "empty",
  };
}
export function resultHash(body: ReturnType<typeof deliveryBody>) {
  // The API trims each title and query with .NET String.Trim before hashing.
  // Keep the original wire payload unchanged for retries of existing journals.
  const serverTrim = (value: string) => value.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, "");
  const parts: (string | number | null)[] = [
    body.answerText,
    body.sourceStatus,
    body.reportedCitationCount ?? null,
    body.queryAvailability,
    body.citations.length,
  ];
  for (const c of body.citations) parts.push(c.url, serverTrim(c.title ?? "") || null, c.position);
  parts.push(body.searchQueries?.length ?? null, ...(body.searchQueries ?? []).map(serverTrim));
  return hash(
    parts
      .map((v) => (v === null ? "-1:" : Buffer.byteLength(String(v), "utf8") + ":" + v))
      .join(""),
  );
}
export function verifyReceipt(raw: unknown, state: State, expectedHash: string) {
  const parsed = z
    .object({
      disposition: z.enum(["accepted", "duplicate", "stale"]),
      originalDisposition: z.enum(["accepted", "stale"]),
      checkId: z.uuid().nullable(),
      idempotencyKey: z.string(),
      resultHash: z.string().regex(/^[0-9a-f]{64}$/u),
    })
    .safeParse(raw);
  if (!parsed.success) throw new Error("receipt_unverified");
  const r = parsed.data;
  if (
    r.idempotencyKey !== state.idempotencyKey ||
    r.resultHash !== expectedHash ||
    (r.disposition !== "duplicate" && r.disposition !== r.originalDisposition) ||
    (r.originalDisposition === "accepted" ? r.checkId !== state.task.checkId : r.checkId !== null)
  )
    throw new Error("receipt_unverified");
  return r.originalDisposition;
}
async function submit(api: WebApi, state: State, answer: Answer) {
  const body = deliveryBody(answer);
  const failUpload = (code: string) =>
    api.task(state.task, "fail", {
      code,
      phase: "upload",
      sendState: "sent",
      clickObserved: state.clicked === true,
    });
  let raw: unknown;
  try {
    raw = await api.task(state.task, "results", {
      ...body,
      idempotencyKey: state.idempotencyKey,
      collectorBuildRevision: WEB_BUILD_REVISION,
    });
  } catch (error) {
    if (
      !(error instanceof WebApiError) ||
      error.retryable ||
      error.status === 401 ||
      error.status === 403
    )
      throw error;
    console.warn(
      JSON.stringify({
        event: "result_rejected",
        apiCode: error.apiCode ?? `HTTP_${error.status}`,
      }),
    );
    if (!endedReceipt.safeParse(await failUpload("result_rejected")).success)
      throw new Error("receipt_unverified");
    return "result_rejected";
  }
  try {
    return verifyReceipt(raw, state, resultHash(body));
  } catch {
    if (!reviewReceipt.safeParse(await failUpload("receipt_unverified")).success)
      throw new Error("receipt_unverified");
    return "receipt_unverified";
  }
}

export async function upload(api: WebApi, state: State, journal: Journal) {
  if (!state.answer) throw new Error("answer_incomplete");
  let outcome;
  try {
    // Even after the deadline the original key can recover a previously accepted receipt.
    outcome = await submit(api, state, state.answer);
  } catch (error) {
    if (Date.now() < Date.parse(state.task.executionDeadlineAt)) throw error;
    outcome = "delivery_deadline";
  }
  // Only a verified result receipt supplies a receipt time (also on replay of a duplicate).
  if (outcome === "accepted") await journal.clear(state.task, new Date().toISOString());
  else {
    await journal.retainForReview(
      state.task,
      outcome === "stale" ? new Date().toISOString() : undefined,
    );
    console.warn(JSON.stringify({ event: outcome, checkId: state.task.checkId, archived: true }));
  }
}
