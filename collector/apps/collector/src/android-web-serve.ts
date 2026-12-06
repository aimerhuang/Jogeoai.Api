import { readFile } from "node:fs/promises";
import { configSchema } from "./android-web/contracts.ts";
import { serve } from "./android-web/node.ts";
async function main() {
  const path = process.argv[2],
    token = process.env.ANDROID_WEB_NODE_TOKEN,
    key = process.env.COLLECTOR_SPOOL_KEY;
  if (!path || !token || !key)
    throw new Error("missing config path, ANDROID_WEB_NODE_TOKEN or COLLECTOR_SPOOL_KEY");
  const bytes = /^[a-f\d]{64}$/iu.test(key) ? Buffer.from(key, "hex") : Buffer.from(key, "base64");
  if (bytes.length !== 32) throw new Error("invalid spool key");
  const config = configSchema.parse(JSON.parse(await readFile(path, "utf8")));
  const stop = new AbortController();
  process.once("SIGINT", () => stop.abort());
  process.once("SIGTERM", () => stop.abort());
  await serve(config, token, bytes, stop.signal);
}
main().catch(() => {
  console.error("android_web_start_failed");
  process.exitCode = 1;
});
