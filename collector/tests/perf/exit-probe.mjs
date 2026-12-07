// Preload: prints the entry process's own memory and module count when it exits.
// usage: node --import tsx --import ./tests/perf/exit-probe.mjs <entry.ts>
import { performance } from "node:perf_hooks";
process.on("exit", () => {
  const m = process.memoryUsage();
  const loaded = process.moduleLoadList?.length ?? 0;
  process.stderr.write(
    `PROBE ${JSON.stringify({
      ms: Math.round(performance.now()),
      rssMB: +(m.rss / 1048576).toFixed(1),
      heapUsedMB: +(m.heapUsed / 1048576).toFixed(1),
      externalMB: +(m.external / 1048576).toFixed(1),
      builtins: loaded,
    })}\n`,
  );
});
