import { createConnection, createServer, type Server } from "node:net";
import { createHash } from "node:crypto";
import { lstat, unlink } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
// The OS releases the named pipe on process exit on Windows. App node processes must name the
// lock by the presently resolved transport, not by an account, so two of them never drive one device.
//
// On Linux / macOS the lock is a Unix socket file in tmpdir, which outlives a crashed holder.
// A socket nobody accepts on (ECONNREFUSED / ENOENT) is stale and is removed before one more
// listen. That removal runs under a reclaim guard: without it, two processes that both saw the
// stale file could each delete the other's fresh socket and both end up listening.
export async function lockDevice(serial: string): Promise<(() => Promise<void>) | undefined> {
  const key = lockKey(serial);
  if (process.platform === "win32") {
    const pipe = await tryListen("\\\\.\\pipe\\jogeoai-foreground-" + key);
    return "server" in pipe ? releaser(pipe.server) : undefined;
  }
  const path = socketPath(key);
  const first = await tryListen(path);
  if ("server" in first) return releaser(first.server);
  if (first.code !== "EADDRINUSE") return;
  return reclaimStale(path, key);
}

/** Socket path of the foreground lock on Linux / macOS (exported for tests). */
export function deviceLockPath(serial: string): string {
  return socketPath(lockKey(serial));
}

function lockKey(serial: string): string {
  return createHash("sha256").update(serial).digest("hex").slice(0, 24);
}

function socketPath(key: string): string {
  return join(tmpdir(), "jogeoai-foreground-" + key + ".sock");
}

async function reclaimStale(path: string, key: string): Promise<(() => Promise<void>) | undefined> {
  // Linux: an abstract-namespace socket, released by the kernel even if we crash mid-reclaim.
  // macOS has no abstract namespace; its guard is a socket file (kept short: sun_path is 104
  // bytes there) held for at most about a second.
  const abstract = process.platform === "linux";
  const guardName = abstract
    ? "\0jogeoai-foreground-reclaim-" + key
    : join(tmpdir(), "jogeoai-foreground-" + key + ".r.sock");
  const guard = await tryListen(guardName);
  if (!("server" in guard)) {
    // Another process is reclaiming this device right now, or (macOS only) one died inside
    // that second and left the guard file: clear it once it is old and dead, busy this round.
    if (!abstract && guard.code === "EADDRINUSE") await clearDeadGuard(guardName);
    return;
  }
  try {
    if ((await probe(path)) === "held") return;
    try {
      if (!(await lstat(path)).isSocket()) return;
      await unlink(path);
    } catch (e) {
      if ((e as NodeJS.ErrnoException).code !== "ENOENT") return;
    }
    // A plain lockDevice of another process may take the path between unlink and this listen:
    // it then holds the lock, and we report busy.
    const retry = await tryListen(path);
    return "server" in retry ? releaser(retry.server) : undefined;
  } finally {
    await close(guard.server).catch(() => {});
  }
}

// The age check keeps a reclaimer that read the old file from deleting a fresh guard.
const deadGuardAgeMs = 10_000;
async function clearDeadGuard(path: string): Promise<void> {
  const isOldSocket = async () => {
    const stat = await lstat(path).catch(() => undefined);
    return !!stat?.isSocket() && Date.now() - stat.mtimeMs > deadGuardAgeMs;
  };
  if (!(await isOldSocket()) || (await probe(path)) === "held" || !(await isOldSocket())) return;
  await unlink(path).catch(() => {});
}

type Listened = { server: Server } | { code: string };

function tryListen(name: string): Promise<Listened> {
  const server = createServer((socket) => socket.destroy());
  return new Promise<Listened>((ok, fail) => {
    server.once("error", (e: NodeJS.ErrnoException) => {
      if (e.code === "EADDRINUSE" || e.code === "EACCES") ok({ code: e.code });
      else fail(e);
    });
    server.listen(name, () => ok({ server }));
  });
}

// Only a refused or vanished socket counts as stale; anything else (accepted, EACCES, EAGAIN on
// a full backlog, no answer within a second) is treated as still held.
function probe(path: string): Promise<"stale" | "held"> {
  return new Promise((ok) => {
    const socket = createConnection(path);
    const done = (result: "stale" | "held") => {
      clearTimeout(timer);
      socket.destroy();
      ok(result);
    };
    const timer = setTimeout(() => done("held"), 1000);
    socket.once("connect", () => done("held"));
    socket.once("error", (e: NodeJS.ErrnoException) =>
      done(e.code === "ECONNREFUSED" || e.code === "ENOENT" ? "stale" : "held"),
    );
  });
}

function close(server: Server): Promise<void> {
  return new Promise<void>((ok, fail) => server.close((e) => (e ? fail(e) : ok())));
}

function releaser(server: Server): () => Promise<void> {
  return () => close(server);
}
