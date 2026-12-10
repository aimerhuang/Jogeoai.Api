import { expect, it } from "vitest";
import { activationRuntime, RuntimeIntervals } from "./runtime-intervals.ts";

it("starts from the local defaults and keeps the last value when an older API leaves runtime out", () => {
  const log: Record<string, unknown>[] = [];
  const intervals = new RuntimeIntervals((line) => log.push(line));
  expect([intervals.heartbeatMs, intervals.webProbeMs]).toEqual([60_000, 120_000]);
  intervals.update(undefined, "heartbeat");
  intervals.update(null, "heartbeat");
  intervals.update({}, "heartbeat");
  expect([intervals.heartbeatSeconds, intervals.webProbeSeconds]).toEqual([60, 120]);
  intervals.update({ heartbeatIntervalSeconds: 30, webProbeIntervalSeconds: 300 }, "heartbeat");
  intervals.update({ heartbeatIntervalSeconds: 30, webProbeIntervalSeconds: 300 }, "bindings");
  intervals.update(undefined, "heartbeat");
  expect([intervals.heartbeatSeconds, intervals.webProbeSeconds]).toEqual([30, 300]);
  // A change is logged once, not on every response that repeats it.
  expect(log).toEqual([
    {
      event: "collector_runtime_changed",
      field: "heartbeatIntervalSeconds",
      seconds: 30,
      source: "heartbeat",
    },
    {
      event: "collector_runtime_changed",
      field: "webProbeIntervalSeconds",
      seconds: 300,
      source: "heartbeat",
    },
  ]);
});

it("ignores a value outside the server's range and logs each refused value once", () => {
  const log: Record<string, unknown>[] = [];
  const intervals = new RuntimeIntervals((line) => log.push(line), { webProbeMs: 90_000 });
  for (const value of [14, 301, 30.5, "30"])
    intervals.update({ heartbeatIntervalSeconds: value }, "bindings_report");
  intervals.update({ heartbeatIntervalSeconds: 301 }, "bindings_report");
  intervals.update({ webProbeIntervalSeconds: 59 }, "heartbeat");
  intervals.update({ webProbeIntervalSeconds: 301 }, "heartbeat");
  expect([intervals.heartbeatMs, intervals.webProbeMs]).toEqual([60_000, 90_000]);
  expect(log.map((line) => [line.field, line.value])).toEqual([
    ["heartbeatIntervalSeconds", 14],
    ["heartbeatIntervalSeconds", 301],
    ["heartbeatIntervalSeconds", 30.5],
    ["heartbeatIntervalSeconds", "string"],
    ["heartbeatIntervalSeconds", 301],
    ["webProbeIntervalSeconds", 59],
    ["webProbeIntervalSeconds", 301],
  ]);
  expect(log.every((line) => line.event === "collector_runtime_ignored")).toBe(true);
  // The bounds themselves are accepted; one valid field applies beside a refused one.
  intervals.update({ heartbeatIntervalSeconds: 15, webProbeIntervalSeconds: 3600 }, "heartbeat");
  intervals.update({ heartbeatIntervalSeconds: 300, webProbeIntervalSeconds: 60 }, "heartbeat");
  expect([intervals.heartbeatSeconds, intervals.webProbeSeconds]).toEqual([300, 60]);
});

it("reports whole seconds in the server's range for a self-report", () => {
  const intervals = new RuntimeIntervals(() => {}, { heartbeatMs: 30 });
  expect(intervals.heartbeatSeconds).toBe(1);
  expect(new RuntimeIntervals(() => {}, { heartbeatMs: 20_400 }).heartbeatSeconds).toBe(20);
});

it("describes an activation's intervals, and nothing for an older API", () => {
  expect(activationRuntime(undefined, () => {})).toBeUndefined();
  expect(
    activationRuntime({ heartbeatIntervalSeconds: 45, webProbeIntervalSeconds: 999 }, () => {}),
  ).toEqual({ heartbeatIntervalSeconds: 45, webProbeIntervalSeconds: 120 });
});
