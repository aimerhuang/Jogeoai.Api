import { z } from "zod";
import { leaseSchema, type Config, type Binding, type Device, type Lease } from "./contracts.ts";
export class WebApi {
  constructor(
    private readonly config: Config,
    private readonly token: string,
  ) {
    if (!token) throw new Error("node_credential_missing");
  }
  async post(path: string, body: Record<string, unknown>, signal?: AbortSignal): Promise<unknown> {
    const timeout = AbortSignal.timeout(12000);
    const r = await fetch(new URL("/internal/collector/android-web/" + path, this.config.api), {
      method: "POST",
      redirect: "error",
      headers: { Authorization: "Bearer " + this.token, "Content-Type": "application/json" },
      body: JSON.stringify({ nodeId: this.config.nodeId, ...body }),
      signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    });
    if (!r.ok)
      throw new Error(
        r.status === 409
          ? "stale_lease"
          : r.status === 403 || r.status === 401
            ? "node_forbidden"
            : "node_request_failed",
      );
    return r.status === 204 ? {} : await r.json();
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
