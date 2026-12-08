import { createCipheriv, createDecipheriv, randomBytes } from "node:crypto";
import { mkdir, readFile, rename, unlink } from "node:fs/promises";
import { join } from "node:path";
import { z } from "zod";
import { writeJsonAtomic } from "../app-channel/evidence.ts";
import { leaseSchema, type Lease } from "./contracts.ts";
const response = z.object({
  answerText: z.string().min(1),
  completedAt: z.iso.datetime({ offset: true }).optional(),
  sourceStatus: z.enum(["complete", "empty", "partial", "unreadable", "not_exposed"]),
  citations: z.array(z.object({ url: z.url(), title: z.string().nullable() })),
  reportedCitationCount: z.number().optional(),
  searchQueries: z.array(z.string()).optional(),
});
export const stateSchema = z.object({
  nodeId: z.string(),
  task: leaseSchema,
  targetId: z.string().min(1),
  conversationHash: z.string().optional(),
  initialUrlHash: z.string().optional(),
  clicked: z.boolean().optional(),
  intent: z.boolean(),
  intentAcknowledged: z.boolean().optional(),
  sent: z.boolean(),
  answer: response.optional(),
  idempotencyKey: z.string(),
  resultHash: z.string().optional(),
});
export type State = z.infer<typeof stateSchema>;
const phaseTimes = z.object({
  leasedAt: z.iso.datetime().optional(),
  intentAt: z.iso.datetime().optional(),
  sentAt: z.iso.datetime().optional(),
  completedAt: z.iso.datetime().optional(),
  sourcesReadAt: z.iso.datetime().optional(),
  receiptAt: z.iso.datetime().optional(),
  finishedAt: z.iso.datetime().optional(),
});
export class Journal {
  constructor(
    private readonly directory: string,
    private readonly key: Buffer,
    private readonly nodeId: string,
  ) {
    if (key.length !== 32) throw new Error("invalid_spool_key");
  }
  private file(bindingId: string) {
    return join(this.directory, z.uuid().parse(bindingId) + ".web.enc");
  }
  // The binding's journal lock serializes updates, including recovery in another process.
  // Keep only observed milestones. A replay must never replace the first observation.
  async recordTimes(task: Lease, times: z.infer<typeof phaseTimes>) {
    try {
      const directory = join(this.directory, "timings");
      const taskId = z.uuid().parse(task.taskId);
      const leaseVersion = z.int().positive().parse(task.leaseVersion);
      const path = join(directory, `${taskId}.${leaseVersion}.json`);
      let previous;
      try {
        previous = phaseTimes.parse(JSON.parse(await readFile(path, "utf8")));
      } catch (error) {
        if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
      }
      await mkdir(directory, { recursive: true, mode: 0o700 });
      await writeJsonAtomic(path, {
        taskId,
        leaseVersion,
        platformCode: task.platformCode,
        ...phaseTimes.parse(times),
        ...previous,
      });
    } catch {
      // Timing evidence must not interrupt a lease, a verified receipt or journal cleanup.
      console.warn("android_web_timing_unavailable");
    }
  }
  async read(bindingId: string): Promise<State | undefined> {
    let raw: string;
    try {
      raw = await readFile(this.file(bindingId), "utf8");
    } catch (e) {
      if ((e as NodeJS.ErrnoException).code === "ENOENT") return;
      throw e;
    }
    const { iv, tag, data } = JSON.parse(raw) as Record<string, string>;
    const cipher = createDecipheriv("aes-256-gcm", this.key, Buffer.from(iv!, "base64"));
    cipher.setAAD(Buffer.from(this.nodeId + "/" + bindingId));
    cipher.setAuthTag(Buffer.from(tag!, "base64"));
    const state = stateSchema.parse(
      JSON.parse(
        Buffer.concat([cipher.update(Buffer.from(data!, "base64")), cipher.final()]).toString(
          "utf8",
        ),
      ),
    );
    if (state.task.bindingId !== bindingId || state.nodeId !== this.nodeId)
      throw new Error("identity_mismatch");
    return state;
  }
  async put(value: State) {
    const checked = stateSchema.parse(value);
    await mkdir(this.directory, { recursive: true, mode: 0o700 });
    const iv = randomBytes(12),
      cipher = createCipheriv("aes-256-gcm", this.key, iv);
    cipher.setAAD(Buffer.from(this.nodeId + "/" + checked.task.bindingId));
    const data = Buffer.concat([cipher.update(JSON.stringify(checked), "utf8"), cipher.final()]);
    await writeJsonAtomic(this.file(checked.task.bindingId), {
      iv: iv.toString("base64"),
      tag: cipher.getAuthTag().toString("base64"),
      data: data.toString("base64"),
    });
  }
  async clear(task: Lease, receiptAt?: string) {
    await this.recordTimes(task, { receiptAt, finishedAt: new Date().toISOString() });
    await unlink(this.file(task.bindingId));
  }
  async retainForReview(task: Lease, receiptAt?: string) {
    await this.recordTimes(task, { receiptAt, finishedAt: new Date().toISOString() });
    const directory = join(this.directory, "review");
    await mkdir(directory, { recursive: true, mode: 0o700 });
    await rename(
      this.file(task.bindingId),
      join(directory, `${task.bindingId}.${task.taskId}.${task.leaseVersion}.web.enc`),
    );
  }
}
