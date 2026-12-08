import { EventEmitter } from "node:events";
import { createConnection, type Socket } from "node:net";
import { afterEach, describe, expect, it, vi } from "vitest";
import { watchAdbTransports } from "./transport-watch.ts";

vi.mock("node:net", () => ({ createConnection: vi.fn() }));

class FakeSocket extends EventEmitter {
  write = vi.fn();
  destroy = vi.fn();
  setEncoding = vi.fn();
  setTimeout = vi.fn();
}
function nextSocket() {
  const socket = new FakeSocket();
  vi.mocked(createConnection).mockReturnValueOnce(socket as unknown as Socket);
  return socket;
}
function frame(list: string) {
  return list.length.toString(16).padStart(4, "0") + list;
}
const first = "emulator-5556 device product:synth transport_id:2\n";
const replacement = "emulator-5556 device product:synth transport_id:9\n";

afterEach(() => {
  vi.resetAllMocks();
  vi.useRealTimers();
});

describe("ADB host transport observation", () => {
  it("publishes complete snapshots and detects disconnects and reuse of the same serial", () => {
    const socket = nextSocket();
    const stop = new AbortController();
    const watch = watchAdbTransports(stop.signal);
    socket.emit("connect");
    expect(socket.write).toHaveBeenCalledWith("0014host:track-devices-l");
    expect(watch.snapshot()).toBeUndefined();
    socket.emit("data", "OK");
    socket.emit("data", "AY" + frame(first));
    const start = watch.snapshot();
    expect(start?.get("emulator-5556")).toBe("2");
    socket.emit("data", frame(first));
    expect(watch.snapshot()).toBe(start);
    const change = frame(replacement);
    socket.emit("data", change.slice(0, 5));
    expect(watch.snapshot()).toBeUndefined();
    socket.emit("data", change.slice(5));
    expect(watch.snapshot()?.get("emulator-5556")).toBe("9");
    expect(watch.snapshot()).not.toBe(start);
    socket.emit("data", frame("emulator-5556 offline transport_id:9\n"));
    expect(watch.snapshot()?.size).toBe(0);
    socket.emit("data", frame("emulator-5556 device\n"));
    expect(watch.snapshot()?.has("emulator-5556")).toBe(false);
    stop.abort();
    expect(socket.destroy).toHaveBeenCalled();
    expect(watch.snapshot()).toBeUndefined();
  });

  it("drops the old epoch on protocol or transport failure and observes a fresh list on reconnect", () => {
    vi.useFakeTimers();
    const socket = nextSocket();
    const retry = nextSocket();
    const failed = nextSocket();
    const watch = watchAdbTransports(new AbortController().signal);
    socket.emit("data", "OKAY" + frame(first));
    const previous = watch.snapshot();
    socket.emit("data", "xyz!");
    expect(watch.snapshot()).toBeUndefined();
    vi.advanceTimersByTime(5_000);
    expect(watch.snapshot()).toBeUndefined();
    retry.emit("data", "OKAY" + frame(first));
    expect(watch.snapshot()?.get("emulator-5556")).toBe("2");
    expect(watch.snapshot()).not.toBe(previous);
    retry.emit("end");
    expect(watch.snapshot()).toBeUndefined();
    vi.advanceTimersByTime(5_000);
    expect(watch.snapshot()).toBeUndefined();
    failed.emit("data", "FAIL");
    expect(failed.destroy).toHaveBeenCalled();
    watch.close();
    vi.advanceTimersByTime(10_000);
    expect(watch.snapshot()).toBeUndefined();
    expect(createConnection).toHaveBeenCalledTimes(3);
  });
});
