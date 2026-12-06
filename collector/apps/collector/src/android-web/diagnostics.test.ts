import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { randomBytes, randomUUID } from "node:crypto";
import { mkdtemp, readdir, rm, writeFile, mkdir, symlink, link } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { LocalDiagnostics } from "./diagnostics.ts";

const week = 7 * 86_400_000;
let root: string, key: Buffer;
beforeEach(async () => {
  root = await mkdtemp(join(tmpdir(), "web-diagnostic-test-"));
  key = randomBytes(32);
});
afterEach(async () => {
  await rm(root, { recursive: true, force: true });
});
it("does not create a directory or take a screenshot by default", async () => {
  const d = new LocalDiagnostics(root, "node", key, false),
    take = vi.fn();
  await d.capture(randomUUID(), take);
  await d.expire();
  expect(take).not.toHaveBeenCalled();
  expect(await readdir(root)).toEqual([]);
});
it("expires only authenticated regular files after seven days, including when capture was switched off", async () => {
  const d = new LocalDiagnostics(root, "node", key, true),
    now = Date.now(),
    take = vi.fn(async () => Buffer.from("fixture"));
  const id = randomUUID();
  await d.capture(id, take, now - week);
  const expired = (await readdir(d.directory))[0]!;
  await d.capture(id, take, now - 1000);
  expect(take).toHaveBeenCalledTimes(1);
  await d.capture(randomUUID(), take, now - week + 60_000);
  const fresh = (await readdir(d.directory)).find((n) => n !== expired)!;
  const unknown = expired.replace(id, randomUUID());
  await writeFile(join(d.directory, unknown), "someone else's file");
  await writeFile(join(d.directory, "notes.txt"), "unrelated");
  const off = new LocalDiagnostics(root, "node", key, false);
  await off.expire(now - 1);
  expect(await readdir(d.directory)).toContain(expired);
  await off.expire(now);
  expect((await readdir(d.directory)).sort()).toEqual([fresh, unknown, "notes.txt"].sort());
}, 15000);
it("refuses a redirected directory and leaves hardlinked files untouched", async () => {
  const d = new LocalDiagnostics(root, "node", key, true),
    now = Date.now(),
    other = join(root, "unrelated");
  await mkdir(other);
  await d.capture(randomUUID(), async () => Buffer.from("fixture"), now - week);
  const shot = (await readdir(d.directory))[0]!;
  await link(join(d.directory, shot), join(other, "keep.png"));
  await d.expire(now);
  expect(await readdir(d.directory)).toContain(shot);
  const second = new LocalDiagnostics(root, "node2", key, true);
  await symlink(other, second.directory, process.platform === "win32" ? "junction" : "dir");
  await expect(second.expire(now)).rejects.toThrow("diagnostic_path_invalid");
  expect(await readdir(other)).toEqual(["keep.png"]);
}, 15000);
