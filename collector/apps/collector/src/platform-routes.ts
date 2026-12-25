import type { AppPlatformCode } from "@aivc/contracts";

// Local admission order, not permission to create a task or switch a leased task's channel.
type Route =
  | { primaryChannel: "web"; backupChannel: "app" | null }
  | { primaryChannel: "app"; backupChannel: "web" };

export const platformRoutes = {
  deepseek: { primaryChannel: "web", backupChannel: "app" },
  qwen: { primaryChannel: "web", backupChannel: "app" },
  kimi: { primaryChannel: "web", backupChannel: "app" },
  doubao: { primaryChannel: "web", backupChannel: "app" },
  ernie: { primaryChannel: "web", backupChannel: null },
  zhipu_qingyan: { primaryChannel: "app", backupChannel: "web" },
  tencent_yuanbao: { primaryChannel: "app", backupChannel: "web" },
} as const satisfies Record<AppPlatformCode, Route>;

export function webOnly(platform: AppPlatformCode): boolean {
  const route = platformRoutes[platform];
  return route.primaryChannel === "web" && route.backupChannel === null;
}

// Stable within a tier: keep operator order for accounts and server order for candidate hints.
export function primaryFirst<T>(
  items: readonly T[],
  channel: Route["primaryChannel"],
  platformOf: (item: T) => AppPlatformCode | undefined,
): T[] {
  const primary: T[] = [];
  const rest: T[] = [];
  for (const item of items) {
    const platform = platformOf(item);
    if (platform && platformRoutes[platform].primaryChannel === channel) primary.push(item);
    else rest.push(item);
  }
  return primary.concat(rest);
}
