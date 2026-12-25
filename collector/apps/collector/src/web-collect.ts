import { randomBytes } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { hostname } from "node:os";
import path from "node:path";
import { createInterface } from "node:readline/promises";
import { appPlatformCodeSchema } from "@aivc/contracts";
import { activateTerminal, AppControlPlaneClient } from "./app-channel/control-plane.ts";
import {
  initIdentity,
  openAccount,
  WEB_PLATFORM_URLS,
  webDataRoot,
  type WebAccount,
} from "./web-channel/browser.ts";
import { runTrial } from "./web-channel/trial.ts";
import { WebNode } from "./web-channel/node.ts";

// Web node commands (collector/docs/12-19-web-camoufox-cn/prd.md §4.3):
//   init <platform> <alias>     generate the account's fixed identity (once)
//   login <platform> <alias>    open the account's window; the operator logs in, then presses Enter here
//   trial <platform> <alias> [--send]   check only unless explicitly sending one fixed test question
//   activate                    exchange WEB_NODE_ACTIVATION_CODE for this computer's node credential
//   serve                       lease and run web_node tasks for WEB_NODE_ACCOUNTS
// Logins, CAPTCHAs and device verification are always done by a person in the window.

const nodeFile = () => path.join(webDataRoot(), "node.json");
const apiUrl = () => {
  const value = process.env.JOGEOAI_API_URL;
  if (!value) throw new Error("Set JOGEOAI_API_URL");
  return value;
};

function account(platform: string | undefined, alias: string | undefined): WebAccount {
  const code = appPlatformCodeSchema.parse(platform);
  if (!alias || !/^[a-z0-9_-]{1,64}$/u.test(alias))
    throw new Error("alias must be 1-64 of a-z 0-9 _ -");
  return { platform: code, alias };
}

function accounts(): WebAccount[] {
  const value = process.env.WEB_NODE_ACCOUNTS ?? "";
  return value
    .split(",")
    .map((item) => item.trim())
    .filter(Boolean)
    .map((item) => {
      const [platform, alias] = item.split(":");
      return account(platform, alias);
    });
}

const log = (event: string, detail: Record<string, unknown> = {}) =>
  console.log(JSON.stringify({ at: new Date().toISOString(), event, ...detail }));

async function main() {
  const [command, platform, alias] = process.argv.slice(2);
  if (command === "trial") {
    const target = account(platform, alias);
    const args = process.argv.slice(5);
    if (args.length > 1 || (args.length === 1 && args[0] !== "--send"))
      throw new Error("Usage: trial <platform> <alias> [--send]");
    const result = await runTrial(target, args[0] === "--send");
    log("trial", { platform, ...result });
    if (result.status === "blocked" || result.status === "failed") process.exitCode = 1;
    return;
  }
  if (command === "init") {
    const result = await initIdentity(account(platform, alias), {
      maxWidth: Number(process.env.WEB_NODE_SCREEN_MAX_WIDTH ?? 1728),
      maxHeight: Number(process.env.WEB_NODE_SCREEN_MAX_HEIGHT ?? 1117),
    });
    log("identity", { alias, created: result.created, digest: result.digest.slice(0, 12) });
    return;
  }
  if (command === "login") {
    const target = account(platform, alias);
    const { context } = await openAccount(target);
    const page = context.pages()[0] ?? (await context.newPage());
    await page
      .goto(WEB_PLATFORM_URLS[target.platform], { waitUntil: "domcontentloaded" })
      .catch(() => undefined);
    const rl = createInterface({ input: process.stdin, output: process.stdout });
    await rl.question("Log in in the browser window, then press Enter here to save and close. ");
    rl.close();
    await context.close();
    log("login_window_closed", { alias });
    return;
  }
  if (command === "activate") {
    const code = process.env.WEB_NODE_ACTIVATION_CODE;
    if (!code) throw new Error("Set WEB_NODE_ACTIVATION_CODE");
    const installationId = randomBytes(18).toString("base64url");
    const credential = await activateTerminal(
      apiUrl(),
      {
        code,
        installationId,
        hostname: hostname().slice(0, 128),
        collectorBuildRevision: revision(),
      },
      30_000,
      AbortSignal.timeout(60_000),
    );
    mkdirSync(webDataRoot(), { recursive: true, mode: 0o700 });
    writeFileSync(
      nodeFile(),
      JSON.stringify({ nodeId: credential.nodeId, token: credential.token, installationId }),
      {
        mode: 0o600,
      },
    );
    log("activated", { nodeId: credential.nodeId, maxDevices: credential.maxDevices });
    return;
  }
  if (command === "serve") {
    if (!existsSync(nodeFile())) throw new Error("Run activate first");
    const node = JSON.parse(readFileSync(nodeFile(), "utf8")) as { nodeId: string; token: string };
    const controlPlane = new AppControlPlaneClient({
      apiUrl: apiUrl(),
      nodeToken: node.token,
      timeoutMs: 30_000,
    });
    const web = new WebNode(
      {
        nodeId: node.nodeId,
        revision: revision(),
        accounts: accounts(),
        maxBrowsers: Number(process.env.WEB_NODE_MAX_BROWSERS ?? 3),
        leaseSeconds: 300,
        pollMs: Number(process.env.WEB_NODE_POLL_MS ?? 15_000),
        log,
      },
      controlPlane,
    );
    const stop = new AbortController();
    process.once("SIGINT", () => stop.abort());
    process.once("SIGTERM", () => stop.abort());
    const active = await web.reportBindings(stop.signal);
    log("bindings_reported", { active });
    while (!stop.signal.aborted) {
      await web.flushSpool(stop.signal);
      await web.tick(stop.signal);
      await new Promise((resolve) =>
        setTimeout(resolve, Number(process.env.WEB_NODE_POLL_MS ?? 15_000)),
      );
    }
    log("stopped");
    return;
  }
  throw new Error("Usage: web-collect <init|login|trial|activate|serve> [platform alias]");
}

function revision() {
  return (process.env.COLLECTOR_BUILD_REVISION ?? "web-node-dev").slice(0, 128);
}

main().catch((error: unknown) => {
  log("fatal", { error: error instanceof Error ? error.message.slice(0, 200) : "unknown" });
  process.exitCode = 1;
});
