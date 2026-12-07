import { z } from "zod";
import {
  leaseSchema,
  nodeBindingsSchema,
  type Config,
  type Binding,
  type Device,
  type Lease,
} from "./contracts.ts";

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
  // The node's own bindings as registered by an administrator. An API older than this route
  // answers 404.
  async bindings(signal?: AbortSignal) {
    const timeout = AbortSignal.timeout(12000);
    try {
      const r = await fetch(new URL("/internal/collector/android-web/bindings", this.config.api), {
        redirect: "error",
        headers: { Authorization: "Bearer " + this.token },
        signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
      });
      if (!r.ok) throw new WebApiError(r.status);
      return nodeBindingsSchema.parse(await r.json()).bindings;
    } catch (error) {
      signal?.throwIfAborted();
      if (error instanceof WebApiError) throw error;
      throw new WebApiError();
    }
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
