// The heartbeat and web-probe intervals the Jogeoai control plane hands out in a `runtime` object
// (activation, App binding report, web bindings list, web heartbeat). An older API leaves the
// object out: the last value received stays in force, before any the local default. A value outside
// the server's own range is ignored and logged once, so a wrong setting can never stop a node.

type Log = (line: Record<string, unknown>) => void;

export const DEFAULT_HEARTBEAT_SECONDS = 60;
export const DEFAULT_WEB_PROBE_SECONDS = 120;
const RANGES = {
  heartbeatIntervalSeconds: [15, 300],
  webProbeIntervalSeconds: [60, 300],
} as const;
type Field = keyof typeof RANGES;

export class RuntimeIntervals {
  heartbeatMs: number;
  webProbeMs: number;
  // Last refused value per field: the same refusal is logged once, not on every report.
  private readonly refused = new Map<Field, unknown>();

  constructor(
    private readonly log: Log,
    initial: { heartbeatMs?: number; webProbeMs?: number } = {},
  ) {
    this.heartbeatMs = initial.heartbeatMs ?? DEFAULT_HEARTBEAT_SECONDS * 1000;
    this.webProbeMs = initial.webProbeMs ?? DEFAULT_WEB_PROBE_SECONDS * 1000;
  }

  // `source` names the response the object came from; it only appears in the log.
  update(runtime: unknown, source: string) {
    if (typeof runtime !== "object" || runtime === null) return;
    for (const field of Object.keys(RANGES) as Field[]) {
      const value = (runtime as Record<string, unknown>)[field];
      if (value === undefined || value === null) continue;
      const [min, max] = RANGES[field];
      if (typeof value !== "number" || !Number.isInteger(value) || value < min || value > max) {
        if (this.refused.get(field) !== value)
          this.log({
            event: "collector_runtime_ignored",
            field,
            source,
            value: typeof value === "number" ? value : typeof value,
          });
        this.refused.set(field, value);
        continue;
      }
      this.refused.delete(field);
      const key = field === "heartbeatIntervalSeconds" ? "heartbeatMs" : "webProbeMs";
      if (this[key] === value * 1000) continue;
      this[key] = value * 1000;
      this.log({ event: "collector_runtime_changed", field, seconds: value, source });
    }
  }

  // The values in use, as whole seconds for a self-report (1–86400 on the server).
  get heartbeatSeconds() {
    return Math.min(86_400, Math.max(1, Math.round(this.heartbeatMs / 1000)));
  }
  get webProbeSeconds() {
    return Math.min(86_400, Math.max(1, Math.round(this.webProbeMs / 1000)));
  }
}

// The intervals an activation answered with, for the operator's log line; undefined from an older
// API. Activation stores nothing of it: serve receives the same object from its first report.
export function activationRuntime(runtime: unknown, log: Log) {
  if (typeof runtime !== "object" || runtime === null) return undefined;
  const intervals = new RuntimeIntervals(log);
  intervals.update(runtime, "activation");
  return {
    heartbeatIntervalSeconds: intervals.heartbeatSeconds,
    webProbeIntervalSeconds: intervals.webProbeSeconds,
  };
}
