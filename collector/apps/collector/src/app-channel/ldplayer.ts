import { lstat, readFile } from "node:fs/promises";
import { z } from "zod";
import { AppSetupError } from "./failure.ts";

const stopReason = z.enum(["login_required", "challenge_required", "emulator_rejected"]);
const holds = z.record(
  z.string().regex(/^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\/[a-z0-9_-]+$/u),
  stopReason,
);
export type ManualStops = ReadonlyMap<string, z.infer<typeof stopReason>>;

// Operator-managed, read once at startup. Bad or missing data must never clear a stop.
export async function readManualStops(path: string): Promise<ManualStops> {
  try {
    const info = await lstat(path);
    if (!info.isFile() || info.size > 65536) throw new Error();
    const entries = holds.parse(JSON.parse(await readFile(path, "utf8")));
    return new Map(Object.entries(entries));
  } catch {
    throw new AppSetupError("environment_invalid", [
      { path: "JOGEO_LDPLAYER_HOLDS", message: "cannot read a valid local stop list" },
    ]);
  }
}
