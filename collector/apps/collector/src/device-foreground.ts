import { createServer } from "node:net";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
// The OS releases the named pipe on process exit on Windows. App node processes must name the
// lock by the presently resolved transport, not by an account, so two of them never drive one device.
export async function lockDevice(serial: string): Promise<(() => Promise<void>) | undefined> {
  const key = createHash("sha256").update(serial).digest("hex").slice(0, 24);
  const name =
    process.platform === "win32"
      ? "\\\\.\\pipe\\jogeoai-foreground-" + key
      : join(tmpdir(), "jogeoai-foreground-" + key + ".sock");
  const server = createServer((socket) => socket.destroy());
  const acquired = await new Promise<boolean>((ok, fail) => {
    server.once("error", (e: NodeJS.ErrnoException) => {
      if (e.code === "EADDRINUSE" || e.code === "EACCES") ok(false);
      else fail(e);
    });
    server.listen(name, () => ok(true));
  });
  if (!acquired) return;
  return () => new Promise<void>((ok, fail) => server.close((e) => (e ? fail(e) : ok())));
}
