import { readFile } from "node:fs/promises";
import { NodeSetupError, resolveIdentity, spoolKey } from "./android-web/activation.ts";
import { configSchema, resolveConfig } from "./android-web/contracts.ts";
import { serve } from "./android-web/node.ts";
async function main() {
  const path = process.argv[2];
  if (!path) throw new Error("missing config path");
  const key = spoolKey(process.env.COLLECTOR_SPOOL_KEY);
  const file = configSchema.parse(JSON.parse(await readFile(path, "utf8")));
  const identity = await resolveIdentity(file, key, process.env.ANDROID_WEB_NODE_TOKEN);
  // Which control plane and terminal this host serves. Neither is a secret.
  console.log(
    JSON.stringify({
      event: "android_web_node_started",
      api: identity.api,
      nodeId: identity.nodeId,
      credentialSource: identity.source,
    }),
  );
  if (identity.activationIgnored)
    console.warn(
      JSON.stringify({
        event: "android_web_environment_override",
        hint: "ANDROID_WEB_NODE_TOKEN takes precedence over the activated identity. Unset it for a reauthorization to take effect.",
      }),
    );
  const stop = new AbortController();
  process.once("SIGINT", () => stop.abort());
  process.once("SIGTERM", () => stop.abort());
  await serve(resolveConfig(file, identity), identity.token, key, stop.signal);
}
main().catch((error: unknown) => {
  if (error instanceof NodeSetupError)
    console.error(
      JSON.stringify({ reason: error.reason, ...(error.hint ? { hint: error.hint } : {}) }),
    );
  console.error("android_web_start_failed");
  process.exitCode = 1;
});
