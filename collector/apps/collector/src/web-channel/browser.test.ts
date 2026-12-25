import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { expect, it, vi } from "vitest";
import { identityDigest, openAccount } from "./browser.ts";

const launch = vi.hoisted(() => vi.fn().mockResolvedValue({}));
vi.mock("playwright-core", () => ({ firefox: { launchPersistentContext: launch } }));
vi.mock("camoufox-js", () => ({ launchOptions: vi.fn() }));
vi.mock("camoufox-js/dist/pkgman.js", () => ({
  installedVerStr: () => "test",
  launchPath: () => "test-browser",
}));

it.each(["win32", "darwin", "linux"])(
  "applies covered-window rendering only on Windows (%s)",
  async (platform) => {
    const root = mkdtempSync(path.join(tmpdir(), "web-launch-"));
    const account = { platform: "doubao", alias: "test" } as const;
    const identity = {
      ...account,
      camoufoxBrowser: "test",
      env: {},
      args: [],
      firefoxUserPrefs: { "test.pref": 7 },
    };
    const file = path.join(root, account.platform, `${account.alias}.identity.json`);
    try {
      mkdirSync(path.dirname(file));
      writeFileSync(file, JSON.stringify(identity));
      vi.stubGlobal("process", { platform, env: { WEB_NODE_DATA_DIR: root } });
      const result = await openAccount(account);
      expect(result.digest).toBe(identityDigest(identity));
      expect(readFileSync(file, "utf8")).toBe(JSON.stringify(identity));
      expect(launch).toHaveBeenLastCalledWith(
        path.join(root, account.platform, account.alias),
        expect.objectContaining({
          headless: false,
          firefoxUserPrefs:
            platform === "win32"
              ? { "test.pref": 7, "widget.windows.window_occlusion_tracking.enabled": false }
              : identity.firefoxUserPrefs,
        }),
      );
    } finally {
      vi.unstubAllGlobals();
      rmSync(root, { recursive: true, force: true });
    }
  },
);
