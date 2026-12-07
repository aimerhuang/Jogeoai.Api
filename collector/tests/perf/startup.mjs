// Start-up time and memory of each collector entry process, measured inside the process itself
// (tests/perf/exit-probe.mjs). Every entry is started without its configuration, so it loads its
// whole module graph and stops at its first configuration error.
// usage: node tests/perf/startup.mjs [runs=5]        (from the collector directory)
import { spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { fileURLToPath } from "node:url";

const runs = Number(process.argv[2] ?? 5);
const probe = fileURLToPath(new URL("./exit-probe.mjs", import.meta.url));
const source = (name) => ["--import", "tsx", "--import", probe, `apps/collector/src/${name}.ts`];
const built = (name) => ["--import", probe, `apps/collector/dist/${name}.js`];
const entries = [
  ["android-web-serve (tsx)", source("android-web-serve")],
  ["app-collect (tsx)", source("app-collect")],
  ["main (tsx)", source("main")],
  ["pool (tsx)", source("pool")],
  ["login (tsx)", source("login")],
  ["android-web-serve (built)", built("android-web-serve")],
  ["main (built)", built("main")],
];
const median = (values) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)];
for (const [label, args] of entries) {
  if (!existsSync(args.at(-1))) continue;
  const samples = [];
  for (let run = 0; run < runs; run += 1) {
    const line = spawnSync(process.execPath, args, { encoding: "utf8" }).stderr.match(
      /PROBE (.*)/u,
    );
    if (line) samples.push(JSON.parse(line[1]));
  }
  if (!samples.length) continue;
  const pick = (key) => median(samples.map((sample) => sample[key]));
  console.log(
    `${label.padEnd(28)} start=${pick("ms")}ms rss=${pick("rssMB")}MB heapUsed=${pick("heapUsedMB")}MB`,
  );
}
