import { spawn, type ChildProcess } from "node:child_process";
import { randomUUID } from "node:crypto";
import { existsSync, rmSync, utimesSync } from "node:fs";
import type * as FsPromises from "node:fs/promises";
import { createConnection, createServer, type Server } from "node:net";
import { afterEach, describe, expect, it, vi } from "vitest";

const hooks = vi.hoisted(() => ({
  afterUnlink: undefined as ((path: string) => Promise<void>) | undefined,
}));
vi.mock("node:fs/promises", async (importOriginal) => {
  const actual = await importOriginal<typeof FsPromises>();
  return {
    ...actual,
    unlink: async (path: string) => {
      await actual.unlink(path);
      await hooks.afterUnlink?.(path);
    },
  };
});

const { deviceLockPath, lockDevice } = await import("./device-foreground.ts");

// A child that binds the socket and dies by SIGKILL leaves the file behind, like a crashed node.
async function leaveStaleSocket(path: string): Promise<void> {
  const child = spawn(process.execPath, [
    "-e",
    "require('node:net').createServer().listen(process.argv[1], () => process.kill(process.pid, 'SIGKILL'))",
    path,
  ]);
  await new Promise((ok) => child.once("exit", ok));
  expect(existsSync(path)).toBe(true);
}

// A live holder in another process, as an app node driving the device would be.
async function holdInChild(path: string): Promise<ChildProcess> {
  const child = spawn(
    process.execPath,
    [
      "-e",
      "require('node:net').createServer((s) => s.destroy()).listen(process.argv[1], () => console.log('ready'))",
      path,
    ],
    { stdio: ["ignore", "pipe", "inherit"] },
  );
  await new Promise<void>((ok, fail) => {
    child.stdout!.once("data", () => ok());
    child.once("exit", (code) => fail(new Error("holder exited " + code)));
  });
  return child;
}

function connectable(path: string): Promise<boolean> {
  return new Promise((ok) => {
    const socket = createConnection(path);
    socket.once("connect", () => (socket.destroy(), ok(true)));
    socket.once("error", () => ok(false));
  });
}

describe.skipIf(process.platform === "win32")("device foreground lock on Unix sockets", () => {
  const cleanup: (() => unknown)[] = [];
  afterEach(async () => {
    hooks.afterUnlink = undefined;
    for (const step of cleanup.splice(0).reverse()) await step();
  });
  const freshPath = () => {
    const serial = randomUUID();
    const path = deviceLockPath(serial);
    cleanup.push(() => rmSync(path, { force: true }));
    return { serial, path };
  };

  it("reclaims a socket left behind by a crashed holder", async () => {
    const { serial, path } = freshPath();
    await leaveStaleSocket(path);

    const unlock = await lockDevice(serial);
    expect(unlock).toBeDefined();
    expect(await connectable(path)).toBe(true);
    expect(await lockDevice(serial)).toBeUndefined();

    await unlock!();
    const again = await lockDevice(serial);
    expect(again).toBeDefined();
    await again!();
  });

  it("stays busy and leaves the socket alone while another process holds it", async () => {
    const { serial, path } = freshPath();
    const holder = await holdInChild(path);
    cleanup.push(() => holder.kill("SIGKILL"));

    expect(await lockDevice(serial)).toBeUndefined();
    expect(await lockDevice(serial)).toBeUndefined();
    expect(existsSync(path)).toBe(true);
    expect(await connectable(path)).toBe(true);
  });

  it("reports busy when another process takes the path between removal and the retry", async () => {
    const { serial, path } = freshPath();
    await leaveStaleSocket(path);
    let interloper: Server | undefined;
    hooks.afterUnlink = async (removed) => {
      if (removed !== path) return;
      interloper = createServer((s) => s.destroy());
      await new Promise<void>((ok) => interloper!.listen(path, ok));
    };
    cleanup.push(() => new Promise((ok) => (interloper ? interloper.close(ok) : ok(undefined))));

    expect(await lockDevice(serial)).toBeUndefined();
    expect(interloper?.listening).toBe(true);
    expect(await connectable(path)).toBe(true);
  });

  it("lets only one of two concurrent reclaimers take a stale socket", async () => {
    const { serial, path } = freshPath();
    await leaveStaleSocket(path);

    const results = await Promise.all([lockDevice(serial), lockDevice(serial)]);
    const held = results.filter((unlock) => unlock !== undefined);
    expect(held).toHaveLength(1);
    expect(await connectable(path)).toBe(true);
    await held[0]!();
  });

  it.skipIf(process.platform === "linux")(
    "clears a reclaim guard left by a crash once it is old, staying busy meanwhile",
    async () => {
      const { serial, path } = freshPath();
      const guard = path.replace(/\.sock$/, ".r.sock");
      cleanup.push(() => rmSync(guard, { force: true }));
      await leaveStaleSocket(path);
      await leaveStaleSocket(guard);

      expect(await lockDevice(serial)).toBeUndefined();
      expect(existsSync(guard)).toBe(true);

      const old = new Date(Date.now() - 60_000);
      utimesSync(guard, old, old);
      expect(await lockDevice(serial)).toBeUndefined();
      expect(existsSync(guard)).toBe(false);

      const unlock = await lockDevice(serial);
      expect(unlock).toBeDefined();
      await unlock!();
    },
  );
});
