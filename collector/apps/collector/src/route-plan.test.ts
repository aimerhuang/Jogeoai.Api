import { describe, expect, it } from "vitest";
import { planRouteUpdates } from "./route-plan.ts";

const platforms = [
  ["deepseek", "web", "app"],
  ["qwen", "web", "app"],
  ["kimi", "web", "app"],
  ["doubao", "web", "app"],
  ["ernie", "web", null],
  ["zhipu_qingyan", "app", "web"],
  ["tencent_yuanbao", "app", "web"],
].map(([platformKey, primaryChannel, backupChannel]) => ({
  platformKey,
  primaryChannel,
  backupChannel,
  version: 4,
  trial: false,
}));

describe("offline platform route plan", () => {
  it("needs no writes for the requested seven routes", () => {
    expect(planRouteUpdates({ platforms })).toEqual([]);
  });

  it("reverses only the two differing 093 routes and preserves the current version and trial", () => {
    const initial = platforms.map((row) =>
      row.platformKey === "deepseek" || row.platformKey === "doubao"
        ? { ...row, primaryChannel: "app", backupChannel: "web", trial: true, changedBy: "private" }
        : row,
    );
    const plan = planRouteUpdates({ platforms: initial });
    expect(plan).toHaveLength(2);
    for (const key of ["deepseek", "doubao"])
      expect(plan).toContainEqual({
        method: "PUT",
        path: `/api/v1/admin/platform-routes/${key}`,
        body: { expectedVersion: 4, primaryChannel: "web", backupChannel: "app", trial: true },
      });
  });

  it("explicitly clears a Wenxin backup and refuses partial or duplicate inventories", () => {
    const stale = platforms.map((row) =>
      row.platformKey === "ernie" ? { ...row, backupChannel: "app" } : row,
    );
    expect(planRouteUpdates({ platforms: stale })).toMatchObject([
      { path: "/api/v1/admin/platform-routes/ernie", body: { backupChannel: null } },
    ]);
    expect(() => planRouteUpdates({ platforms: platforms.slice(1) })).toThrow();
    expect(() => planRouteUpdates({ platforms: [...platforms, platforms[0]] })).toThrow();
  });
});
