import { readFileSync } from "node:fs";
import { z } from "zod";
import { appPlatformCodeSchema } from "@aivc/contracts";
import { platformRoutes } from "./platform-routes.ts";

// Only accept an exported GET /api/v1/admin/platform-routes response. The collector
// never needs an administrator session or writes to the control plane's route settings.
const channel = z.enum(["web", "app"]);
const snapshot = z.object({
  platforms: z.array(
    z.object({
      platformKey: appPlatformCodeSchema,
      version: z.number().int().positive(),
      trial: z.boolean(),
      primaryChannel: channel,
      backupChannel: channel.nullable(),
    }),
  ),
});

export function planRouteUpdates(input: unknown) {
  const { platforms } = snapshot.parse(input);
  const byKey = new Map(platforms.map((row) => [row.platformKey, row]));
  if (byKey.size !== platforms.length || byKey.size !== appPlatformCodeSchema.options.length)
    throw new Error("Expected one entry for each domestic platform");

  return appPlatformCodeSchema.options.flatMap((key) => {
    const current = byKey.get(key)!;
    const desired = platformRoutes[key];
    if (
      current.primaryChannel === desired.primaryChannel &&
      current.backupChannel === desired.backupChannel
    )
      return [];
    return [
      {
        method: "PUT",
        path: `/api/v1/admin/platform-routes/${key}`,
        body: { expectedVersion: current.version, ...desired, trial: current.trial },
      },
    ];
  });
}

if (import.meta.main) {
  try {
    if (process.stdin.isTTY) throw new Error();
    const input: unknown = JSON.parse(readFileSync(0, "utf8").trim());
    console.log(JSON.stringify(planRouteUpdates(input), null, 2));
  } catch {
    console.error("Pipe a complete JSON response from GET /api/v1/admin/platform-routes to stdin.");
    process.exitCode = 1;
  }
}
