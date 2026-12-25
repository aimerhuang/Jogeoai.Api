import { createHash } from "node:crypto";
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import path from "node:path";
import { launchOptions } from "camoufox-js";
import { installedVerStr, launchPath } from "camoufox-js/dist/pkgman.js";
import { firefox, type BrowserContext } from "playwright-core";
import type { AppPlatformCode } from "@aivc/contracts";

// One browser account = one persistent Camoufox profile with one fixed device identity, generated
// once and passed unchanged on every launch (T0–T3, collector/docs/12-19-web-camoufox-cn/verification.md).

export const WEB_PLATFORM_URLS: Record<AppPlatformCode, string> = {
  doubao: "https://www.doubao.com/chat/",
  deepseek: "https://chat.deepseek.com/",
  qwen: "https://www.qianwen.com/",
  kimi: "https://www.kimi.com/",
  tencent_yuanbao: "https://yuanbao.tencent.com/",
  ernie: "https://wenxin.baidu.com/",
  zhipu_qingyan: "https://chatglm.cn/",
};

export interface WebAccount {
  platform: AppPlatformCode;
  /** Account alias, e.g. deepseek-01: the binding's device id and account label. No account data. */
  alias: string;
}

interface StoredIdentity {
  platform: AppPlatformCode;
  alias: string;
  createdAt: string;
  camoufoxBrowser: string;
  env: Record<string, string>;
  firefoxUserPrefs: Record<string, unknown>;
  args: string[];
}

/** Root of account profiles and identities (outside Git). Overridable with WEB_NODE_DATA_DIR. */
export const webDataRoot = () =>
  process.env.WEB_NODE_DATA_DIR ?? path.join(homedir(), "Library/Application Support/aivc/web");

const paths = (account: WebAccount) => {
  const base = path.join(webDataRoot(), account.platform);
  return {
    profile: path.join(base, account.alias),
    identity: path.join(base, `${account.alias}.identity.json`),
  };
};

// Firefox's baseline fingerprinting protection draws a new canvas key per session; off, so the
// seeded Camoufox canvas stays the same across restarts (T0 finding 2).
const CANVAS_STABLE_PREFS = {
  "privacy.fingerprintingProtection.overrides":
    "-CanvasRandomization,-EfficientCanvasRandomization",
  "privacy.baselineFingerprintingProtection.overrides":
    "-CanvasRandomization,-EfficientCanvasRandomization",
};
// Only these host variables reach the browser (T0 finding 1: launchOptions copies process.env).
const ENV_ALLOW = ["PATH", "HOME", "TMPDIR", "USER", "LOGNAME", "SHELL", "LANG"];

export function identityDigest(
  identity: Pick<StoredIdentity, "env" | "firefoxUserPrefs" | "args">,
) {
  return createHash("sha256")
    .update(
      JSON.stringify({ env: identity.env, prefs: identity.firefoxUserPrefs, args: identity.args }),
    )
    .digest("hex");
}

/** Generates the account's identity once. Refuses to overwrite one. */
export async function initIdentity(
  account: WebAccount,
  screen: { maxWidth: number; maxHeight: number },
): Promise<{ digest: string; created: boolean }> {
  const file = paths(account).identity;
  if (existsSync(file)) return { digest: identityDigest(loadIdentity(account)), created: false };
  const options = await launchOptions({
    os: "macos",
    webgl_config: ["Apple", "Apple M1, or similar"],
    screen: { minWidth: 1280, minHeight: 800, ...screen },
    locale: "zh-CN",
    config: { timezone: "Asia/Shanghai" },
    humanize: false,
    block_webrtc: true,
    env: {},
    headless: false,
    i_know_what_im_doing: true,
  });
  const env = Object.fromEntries(
    Object.entries(options.env as Record<string, string>).filter(([key]) =>
      key.startsWith("CAMOU_CONFIG_"),
    ),
  );
  const identity: StoredIdentity = {
    platform: account.platform,
    alias: account.alias,
    createdAt: new Date().toISOString(),
    camoufoxBrowser: installedVerStr(),
    env,
    firefoxUserPrefs: {
      ...(options.firefoxUserPrefs as Record<string, unknown>),
      ...CANVAS_STABLE_PREFS,
    },
    args: (options.args as string[] | undefined) ?? [],
  };
  mkdirSync(path.dirname(file), { recursive: true, mode: 0o700 });
  writeFileSync(file, JSON.stringify(identity, null, 2), { mode: 0o600 });
  chmodSync(file, 0o600);
  return { digest: identityDigest(identity), created: true };
}

export function loadIdentity(account: WebAccount): StoredIdentity {
  return JSON.parse(readFileSync(paths(account).identity, "utf8")) as StoredIdentity;
}

/** Opens the account's persistent, always-headed browser with its stored identity. */
export async function openAccount(
  account: WebAccount,
): Promise<{ context: BrowserContext; digest: string }> {
  const identity = loadIdentity(account);
  if (identity.camoufoxBrowser !== installedVerStr())
    throw new Error("identity_mismatch: Camoufox version changed; reset the identity");
  const profile = paths(account).profile;
  mkdirSync(profile, { recursive: true, mode: 0o700 });
  const hostEnv = Object.fromEntries(
    ENV_ALLOW.flatMap((key) => (process.env[key] ? [[key, process.env[key]]] : [])),
  ) as Record<string, string>;
  const context = await firefox.launchPersistentContext(profile, {
    executablePath: launchPath(),
    // Headed only: device pixel ratio differs between headed and headless (T0 finding 3).
    headless: false,
    args: identity.args,
    env: { ...hostEnv, ...identity.env },
    firefoxUserPrefs: {
      ...(identity.firefoxUserPrefs as Record<string, string | number | boolean>),
      // On Windows, a fully covered window can stop acknowledging pointer events
      // until uncovered. Keep rendering without bringing the window to the front.
      // This is a host launch preference, not part of the stored account identity.
      ...(process.platform === "win32" && {
        "widget.windows.window_occlusion_tracking.enabled": false,
      }),
    },
    viewport: null,
  });
  return { context, digest: identityDigest(identity) };
}
