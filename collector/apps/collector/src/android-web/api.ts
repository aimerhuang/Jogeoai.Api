import { z } from "zod";
import {
  leaseSchema,
  nodeBindingsSchema,
  type Config,
  type Binding,
  type Device,
  type Lease,
} from "./contracts.ts";

// The online heartbeat's answer. Not strict: a newer API may add members. `webProtocol` is left
// out by an API that predates site declarations (treated as 1).
export const heartbeatResultSchema = z.object({
  serverTime: z.string().optional(),
  runtime: z.unknown().optional(),
  ignoredDevices: z
    .array(z.object({ deviceId: z.string().nullish(), code: z.string() }))
    .optional()
    .catch([]),
  webProtocol: z.number().int().optional().catch(undefined),
  ignoredSites: z
    .array(
      z.object({
        deviceId: z.string().nullish(),
        platformCode: z.string().nullish(),
        reason: z.string(),
      }),
    )
    .optional()
    .catch([]),
});
export type HeartbeatResult = z.infer<typeof heartbeatResultSchema>;

export class WebApiError extends Error {
  readonly retryable: boolean;

  constructor(
    readonly status?: number,
    readonly apiCode?: string,
  ) {
    super(
      status === 401 || status === 403
        ? "node_forbidden"
        : status === 409
          ? "stale_lease"
          : "node_request_failed",
    );
    this.retryable = status === undefined || status === 408 || status === 429 || status >= 500;
  }
}

export class WebApi {
  constructor(
    private readonly config: Config,
    private readonly token: string,
  ) {
    if (!token) throw new Error("node_credential_missing");
  }
  async post(path: string, body: Record<string, unknown>, signal?: AbortSignal): Promise<unknown> {
    const timeout = AbortSignal.timeout(12000);
    try {
      const r = await fetch(new URL("/internal/collector/android-web/" + path, this.config.api), {
        method: "POST",
        redirect: "error",
        headers: { Authorization: "Bearer " + this.token, "Content-Type": "application/json" },
        body: JSON.stringify({ nodeId: this.config.nodeId, ...body }),
        signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
      });
      if (!r.ok) {
        if (!path.endsWith("/results") || r.status < 400 || r.status >= 500)
          throw new WebApiError(r.status);
        const errorBody = await r.json().catch(() => null);
        const parsed = z
          .object({ error: z.object({ code: z.string().regex(/^[A-Z][A-Z0-9_]{0,63}$/u) }) })
          .safeParse(errorBody);
        throw new WebApiError(r.status, parsed.success ? parsed.data.error.code : undefined);
      }
      if (r.status === 204) return {};
      try {
        return await r.json();
      } catch (error) {
        // A complete but malformed result receipt must pass through receipt verification.
        // An interrupted response body can still recover its original receipt on replay.
        if (path.endsWith("/results") && error instanceof SyntaxError) return null;
        throw error;
      }
    } catch (error) {
      signal?.throwIfAborted();
      if (error instanceof WebApiError) throw error;
      throw new WebApiError();
    }
  }
  // The node's own bindings, registered from its heartbeat or by an administrator, and the
  // current intervals. An API older than this route answers 404.
  async bindings(signal?: AbortSignal) {
    const timeout = AbortSignal.timeout(12000);
    try {
      const r = await fetch(new URL("/internal/collector/android-web/bindings", this.config.api), {
        redirect: "error",
        headers: { Authorization: "Bearer " + this.token },
        signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
      });
      if (!r.ok) throw new WebApiError(r.status);
      return nodeBindingsSchema.parse(await r.json());
    } catch (error) {
      signal?.throwIfAborted();
      if (error instanceof WebApiError) throw error;
      throw new WebApiError();
    }
  }
  // The online heartbeat: sent with or without bindings. An older API answers 404.
  async heartbeat(body: Record<string, unknown>, signal?: AbortSignal) {
    return heartbeatResultSchema.parse(await this.post("heartbeat", body, signal));
  }
  async probe(d: Device, b: Binding, version: string, revision: string, state: string) {
    return await this.post("probe", {
      deviceId: d.deviceId,
      bindingId: b.bindingId,
      browserPackage: d.browserPackage,
      browserVersion: version,
      platformCode: b.platformCode,
      contractVersion: revision,
      observedAt: new Date().toISOString(),
      state,
    });
  }
  async lease(d: Device, b: Binding, recovery?: Pick<Lease, "taskId" | "leaseVersion">) {
    const raw = await this.post("leases", {
      deviceId: d.deviceId,
      bindingId: b.bindingId,
      leaseSeconds: 180,
      recoveryTaskId: recovery?.taskId,
      recoveryLeaseVersion: recovery?.leaseVersion,
    });
    return z.object({ task: leaseSchema.nullable() }).parse(raw).task;
  }
  task(
    t: Lease,
    action: "intent" | "sent" | "heartbeat" | "results" | "fail",
    body: Record<string, unknown> = {},
    signal?: AbortSignal,
  ) {
    return this.post(
      "tasks/" + t.taskId + "/" + action,
      { deviceId: t.deviceId, bindingId: t.bindingId, leaseVersion: t.leaseVersion, ...body },
      signal,
    );
  }
}
