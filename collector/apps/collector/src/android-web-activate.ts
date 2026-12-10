import { readFile } from "node:fs/promises";
import {
  activateNode,
  activationUsage,
  NodeSetupError,
  spoolKey,
} from "./android-web/activation.ts";
import { configSchema } from "./android-web/contracts.ts";
import { activationRuntime } from "./runtime-intervals.ts";

async function main() {
  const switchTerminal = process.argv.includes("--switch-terminal");
  const argv = process.argv.slice(2).filter((value) => value !== "--switch-terminal");
  const flag = argv.indexOf("--api");
  const apiArgument = flag < 0 ? undefined : argv[flag + 1];
  const [path, code, ...rest] = flag < 0 ? argv : argv.toSpliced(flag, 2);
  if (!path || !code || rest.length || (flag >= 0 && !apiArgument))
    throw new NodeSetupError("invalid_command", activationUsage);
  let config;
  try {
    config = configSchema.parse(JSON.parse(await readFile(path, "utf8")));
  } catch {
    throw new NodeSetupError("config_invalid", "The configuration file is missing or not valid.");
  }
  const api = apiArgument ?? config.api;
  if (!api) throw new NodeSetupError("invalid_command", activationUsage);
  const stop = new AbortController();
  process.once("SIGINT", () => stop.abort());
  process.once("SIGTERM", () => stop.abort());
  const result = await activateNode({
    spool: config.spool,
    key: spoolKey(process.env.COLLECTOR_SPOOL_KEY),
    api,
    code,
    configuredNodeId: config.nodeId,
    switchTerminal,
    signal: stop.signal,
  });
  console.log(
    JSON.stringify({
      event: "android_web_node_activated",
      api: result.api,
      nodeId: result.nodeId,
      name: result.name,
      maxDevices: result.maxDevices,
      ...(result.switched ? { switchedTerminal: true } : {}),
      runtime: activationRuntime(result.runtime, (line) => console.log(JSON.stringify(line))),
    }),
  );
  const skew = Date.now() - Date.parse(result.serverTime);
  if (Math.abs(skew) > 30_000)
    console.log(
      JSON.stringify({ event: "android_web_clock_skew", seconds: Math.round(skew / 1000) }),
    );
  // Either would keep the old identity in use after this activation.
  if (process.env.ANDROID_WEB_NODE_TOKEN || (config.nodeId && config.nodeId !== result.nodeId))
    console.log(
      JSON.stringify({
        event: "android_web_environment_override",
        hint: "Unset ANDROID_WEB_NODE_TOKEN and remove api and nodeId from the configuration for serve to use this activation.",
      }),
    );
}
main().catch((error: unknown) => {
  console.error(
    JSON.stringify({
      event: "android_web_activate_failed",
      reason: error instanceof NodeSetupError ? error.reason : "unexpected",
      ...(error instanceof NodeSetupError && error.hint ? { hint: error.hint } : {}),
    }),
  );
  process.exitCode = 1;
});
