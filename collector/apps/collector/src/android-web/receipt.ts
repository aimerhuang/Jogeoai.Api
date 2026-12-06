import { z } from "zod";
import { hash } from "./contracts.ts";
import type { Journal, State } from "./journal.ts";
import type { WebApi } from "./api.ts";
type Answer = NonNullable<State["answer"]>;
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
  const parts: (string | number | null)[] = [
    body.answerText,
    body.sourceStatus,
    body.reportedCitationCount ?? null,
    body.queryAvailability,
    body.citations.length,
  ];
  for (const c of body.citations) parts.push(c.url, c.title, c.position);
  parts.push(body.searchQueries?.length ?? null, ...(body.searchQueries ?? []));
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
export async function upload(api: WebApi, state: State, journal: Journal) {
  if (!state.answer) throw new Error("answer_incomplete");
  const body = deliveryBody(state.answer),
    expected = resultHash(body);
  const raw = await api.task(state.task, "results", {
    ...body,
    idempotencyKey: state.idempotencyKey,
    collectorBuildRevision: "android-browser-v1",
  });
  try {
    verifyReceipt(raw, state, expected);
  } catch {
    const ack = await api.task(state.task, "fail", {
      code: "receipt_unverified",
      phase: "upload",
      sendState: "sent",
      clickObserved: state.clicked === true,
    });
    if (
      !z
        .object({
          disposition: z.enum(["accepted", "duplicate"]),
          resultDisposition: z.literal("review_required"),
        })
        .safeParse(ack).success
    )
      throw new Error("receipt_unverified");
    await journal.retainForReview(state.task);
    return;
  }
  await journal.clear(state.task);
}
