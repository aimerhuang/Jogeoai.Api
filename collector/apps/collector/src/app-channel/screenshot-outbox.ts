import { AppControlPlaneError, type AppControlPlane } from "./control-plane.ts";
import type { EvidenceStore, TaskState } from "./evidence.ts";

type Upload = NonNullable<TaskState["screenshotUpload"]>;

/** Shared by both collectors using the node screenshot endpoint. */
export function screenshotRetryDelay(error: AppControlPlaneError, attempts: number) {
  const { status, code } = error;
  const retry =
    error.kind === "unavailable" ||
    status === 408 ||
    status === 429 ||
    status === 401 ||
    status === 403 ||
    (status === 400 && code === "APP_SCREENSHOT_CORRUPTED");
  if (!retry || attempts >= 36) return null;
  return Math.max(
    Math.min(error.retryAfterMs ?? 0, 7 * 86400_000),
    Math.min(6 * 3600_000, 30_000 * 2 ** (attempts - 1)),
  );
}
interface Dependencies {
  nodeId: string;
  client: AppControlPlane;
  store: Pick<EvidenceStore, "readTaskState" | "writeTaskState" | "readRecord"> &
    Partial<Pick<EvidenceStore, "readLongScreenshot">>;
  allowed: () => boolean;
  signal: AbortSignal;
  now: () => Date;
  log: (line: Record<string, unknown>) => void;
  forTask: (id: string, work: () => Promise<void>) => Promise<void>;
  refused: (error: AppControlPlaneError) => void;
}

// Only queue references. The accepted task state is the durable outbox, written atomically with
// the result receipt. A crash after PUT but before the local write just yields duplicate next time.
export class ScreenshotOutbox {
  private readonly queue = new Map<string, TaskState>();
  private active?: Promise<void>;
  private deferUntil = 0;
  constructor(private readonly deps: Dependencies) {}

  add(state: TaskState) {
    if (
      state.nodeId === this.deps.nodeId &&
      state.state === "submitted" &&
      state.screenshotUpload?.status === "pending"
    )
      this.queue.set(`${state.taskId}.${state.leaseVersion}`, state);
  }
  kick() {
    if (!this.active && this.queue.size && this.deps.allowed())
      this.active = this.drain().finally(() => {
        this.active = undefined;
      });
  }
  async settled() {
    await this.active;
  }

  private async drain() {
    const { now, signal, allowed, forTask, store, log } = this.deps;
    for (const [key, state] of this.queue) {
      const time = now().getTime();
      if (signal.aborted || !allowed() || time < this.deferUntil) return;
      const upload = state.screenshotUpload!;
      if (Date.parse(upload.nextAt) > time) continue;
      const { taskId, leaseVersion } = state;
      try {
        const next = await this.transfer(state, upload);
        if (signal.aborted) return;
        // Never hold the task lock through a file read or PUT. Merge an independently delivered
        // sent-time receipt rather than overwriting it with the snapshot we queued.
        await forTask(taskId, async () => {
          const current = await store.readTaskState(taskId, leaseVersion);
          if (
            !current ||
            current.nodeId !== state.nodeId ||
            current.answerId !== state.answerId ||
            current.screenshotUpload?.status !== "pending" ||
            current.screenshotUpload.sha256 !== upload.sha256
          ) {
            this.queue.delete(key);
            return;
          }
          const updated = { ...current, screenshotUpload: next, updatedAt: now().toISOString() };
          await store.writeTaskState(updated);
          if (next.status === "pending") this.add(updated);
          else this.queue.delete(key);
          log({
            event: "app_screenshot_upload",
            task: taskId,
            leaseVersion,
            status: next.status,
            attempts: next.attempts,
          });
        });
      } catch {
        // Keep the disk receipt pending. Do not take down the node if a local update fails.
        this.deferUntil = now().getTime() + 60_000;
        log({ event: "app_screenshot_state_unavailable", task: taskId, leaseVersion });
        return;
      }
    }
  }

  private async transfer(state: TaskState, upload: Upload): Promise<Upload> {
    const { client, store, signal, now, refused, log } = this.deps;
    const { taskId, leaseVersion, batchId, answerId } = state;
    const { sha256 } = upload;
    const attempts = upload.attempts + 1;
    const stopped = { ...upload, attempts, status: "abandoned" as const };
    if (!client.uploadScreenshot || !store.readLongScreenshot) return stopped;
    let content: Buffer<ArrayBuffer>;
    try {
      const record = await store.readRecord(batchId, answerId);
      if (
        record?.task?.taskId.toLowerCase() !== taskId.toLowerCase() ||
        record.task.leaseVersion !== leaseVersion ||
        record.longScreenshot?.sha256 !== sha256 ||
        record.longScreenshot.file !== "answer.png"
      )
        return stopped;
      content = await store.readLongScreenshot(batchId, answerId, sha256);
    } catch {
      log({ event: "app_screenshot_file_unavailable", task: taskId, leaseVersion });
      return stopped;
    }
    try {
      if (signal.aborted || !this.deps.allowed()) return upload;
      await client.uploadScreenshot({ taskId, leaseVersion, sha256, content }, signal);
      return { ...upload, attempts, status: "stored" };
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) return stopped;
      const { status } = error;
      if (status === 401 || status === 403) refused(error);
      log({ event: "app_screenshot_refused", task: taskId, leaseVersion, status });
      const delay = screenshotRetryDelay(error, attempts);
      if (delay === null) return stopped;
      const nextAt = new Date(now().getTime() + delay).toISOString();
      if (status === 429) this.deferUntil = Date.parse(nextAt);
      return { status: "pending", sha256, attempts, nextAt };
    }
  }
}
