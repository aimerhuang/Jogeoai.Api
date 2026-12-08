import { lstat, readdir, readFile } from "node:fs/promises";
import { join } from "node:path";
import { parseArgs } from "node:util";
import { platformCodeSchema } from "@aivc/contracts";
import { appRecordSchema } from "../../apps/collector/src/app-channel/evidence.ts";
import { storableCitationUrl } from "../../apps/collector/src/app-channel/citation-completeness.ts";
import { timestampPairSchema } from "../../apps/collector/src/app-channel/time.ts";

type Evidence = "app_trial" | "app_control_plane" | "android_web_local" | "android_web_audit";
type Timings = Partial<
  Record<
    | "leased"
    | "scheduled"
    | "started"
    | "intent"
    | "sent"
    | "completed"
    | "sourcesRead"
    | "receipt"
    | "finished",
    number
  >
>;
type AppQuality = {
  requiredRows: number;
  usableUrls: number;
  incompleteList: boolean;
  citationFailure: boolean;
};
type Attempt = {
  identity: string;
  evidence: Evidence;
  platform: string;
  times: Timings;
  quality?: AppQuality;
};
type Inputs = { app?: string[]; web?: string[]; exports?: string[] };

const stages = {
  leaseToIntent: ["leased", "intent"],
  intentToSend: ["intent", "sent"],
  completeToReceipt: ["completed", "receipt"],
  leaseToReceipt: ["leased", "receipt"],
  leaseToSend: ["leased", "sent"],
  scheduleToSend: ["scheduled", "sent"],
  startToSend: ["started", "sent"],
  sendToComplete: ["sent", "completed"],
  completeToSourcesRead: ["completed", "sourcesRead"],
  completeToFinish: ["completed", "finished"],
  sendToFinish: ["sent", "finished"],
  leaseToFinish: ["leased", "finished"],
  scheduleToFinish: ["scheduled", "finished"],
} as const;

const uuid = /^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/iu;

function object(value: unknown): Record<string, unknown> {
  if (value === null || typeof value !== "object" || Array.isArray(value))
    throw new Error("invalid_record");
  return value as Record<string, unknown>;
}

function stamp(value: unknown, paired = false) {
  if (value === undefined || value === null) return undefined;
  const date = paired
    ? timestampPairSchema.parse(value).utc
    : timestampPairSchema.shape.shanghai.parse(value);
  return Date.parse(date);
}

async function stat(path: string) {
  try {
    return await lstat(path);
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw error;
  }
}

async function entries(path: string) {
  const found = await stat(path);
  if (!found) return [];
  if (!found.isDirectory()) throw new Error("invalid_directory");
  return readdir(path, { withFileTypes: true });
}

async function json(path: string) {
  if (!(await stat(path))?.isFile()) throw new Error("invalid_file");
  return object(JSON.parse((await readFile(path, "utf8")).replace(/^\uFEFF/u, "")));
}

function webAttemptId(row: Record<string, unknown>) {
  if (
    typeof row.taskId !== "string" ||
    !uuid.test(row.taskId) ||
    !Number.isSafeInteger(row.leaseVersion) ||
    Number(row.leaseVersion) < 1
  )
    throw new Error("invalid_attempt");
  return row.taskId.toLowerCase() + "." + String(row.leaseVersion);
}

function add(
  attempts: Map<string, Attempt>,
  id: string,
  source: Evidence,
  value: unknown,
  times: Timings,
  quality?: AppQuality,
) {
  const platform = platformCodeSchema.parse(value);
  const key = source + "/" + id;
  const previous = attempts.get(key);
  if (previous && previous.platform !== platform) throw new Error("inconsistent_attempt");
  const merged = previous?.times ?? {};
  // Repeated audit exports may contain successively more facts for the same lease.
  for (const name of Object.keys(times) as (keyof Timings)[]) {
    const time = times[name];
    if (time === undefined) continue;
    if (merged[name] !== undefined && merged[name] !== time)
      throw new Error("inconsistent_timestamp");
    merged[name] = time;
  }
  if (previous?.quality && JSON.stringify(previous.quality) !== JSON.stringify(quality))
    throw new Error("inconsistent_app_quality");
  const identity =
    (source === "app_trial" || source === "app_control_plane" ? "app/" : "web/") + id;
  attempts.set(key, { identity, evidence: source, platform, times: merged, quality });
}

function appQuality(record: Record<string, unknown>): AppQuality {
  const fields = appRecordSchema.shape;
  const lists = fields.citationLists.parse(record.citationLists);
  const searchOnly = new Set(
    lists?.filter((list) => list.searchResultsOnly).map((list) => list.label),
  );
  const required = fields.citations
    .parse(record.citations)
    .filter((row) => !row.list || !searchOnly.has(row.list));
  const usable = required.filter((row) =>
    storableCitationUrl(row.url, row.link && "copied" in row.link ? row.link.copied : undefined),
  );
  return {
    requiredRows: required.length,
    usableUrls: usable.length,
    incompleteList:
      record.citationsPartial === true ||
      (lists
        ? lists.some(
            (list) => !list.searchResultsOnly && (list.partial || list.status === "unreadable"),
          )
        : record.citationsStatus === "unreadable"),
    citationFailure: fields.failureCode.parse(record.failureCode) === "citation_incomplete",
  };
}

async function readApp(root: string, attempts: Map<string, Attempt>) {
  if (!(await stat(root))?.isDirectory()) throw new Error("invalid_directory");
  const batches = join(root, "batches");
  for (const batch of await entries(batches)) {
    if (!batch.isDirectory()) continue;
    const records = join(batches, batch.name, "records");
    for (const item of await entries(records)) {
      if (!item.isDirectory() || !uuid.test(item.name)) continue;
      const file = join(records, item.name, "record.json");
      if (!(await stat(file))) continue; // An interrupted attempt can leave an empty directory.
      const record = await json(file);
      if (
        record.answerId !== item.name ||
        record.batchId !== batch.name ||
        record.channel !== "consumer_app" ||
        (record.sampleClass !== "local_trial" && record.sampleClass !== "control_plane")
      )
        throw new Error("invalid_app_record");
      const source = record.sampleClass === "local_trial" ? "app_trial" : "app_control_plane";
      add(
        attempts,
        item.name,
        source,
        record.platformCode,
        {
          leased: stamp(record.leasedAt, true),
          scheduled: stamp(record.scheduledAt, true),
          started: stamp(record.startedAt, true),
          sent: stamp(record.sentAt, true),
          completed: stamp(record.completedAt, true),
          finished: stamp(record.finishedAt, true),
        },
        appQuality(record),
      );
    }
  }
}

async function readWeb(root: string, attempts: Map<string, Attempt>) {
  if (!(await stat(root))?.isDirectory()) throw new Error("invalid_directory");
  const directory = join(root, "timings");
  for (const file of await entries(directory)) {
    if (!file.isFile() || !file.name.endsWith(".json")) continue;
    const row = await json(join(directory, file.name));
    const id = webAttemptId(row);
    if (file.name.toLowerCase() !== id + ".json") throw new Error("invalid_web_record");
    add(attempts, id, "android_web_local", row.platformCode, {
      leased: stamp(row.leasedAt),
      intent: stamp(row.intentAt),
      receipt: stamp(row.receiptAt),
      sent: stamp(row.sentAt),
      completed: stamp(row.completedAt),
      sourcesRead: stamp(row.sourcesReadAt),
      finished: stamp(row.finishedAt),
    });
  }
}

async function readAudit(path: string, attempts: Map<string, Attempt>) {
  const { checks } = await json(path);
  if (!Array.isArray(checks)) throw new Error("invalid_web_export");
  for (const value of checks) {
    const check = object(value);
    if (!Array.isArray(check.attempts)) throw new Error("invalid_web_export");
    for (const item of check.attempts) {
      const row = object(item);
      add(attempts, webAttemptId(row), "android_web_audit", check.platform, {
        leased: stamp(row.startedAt),
        intent: stamp(row.intentAt),
        sent: stamp(row.sentAt),
        finished: stamp(row.endedAt),
      });
    }
  }
}

function summary(
  times: (Timings & { platform?: string })[],
  from: keyof Timings,
  to: keyof Timings,
) {
  const values: number[] = [];
  const platformCounts = new Map<string, number>();
  let reversed = 0;
  for (const time of times) {
    const platform = time.platform ?? ""; // Per-platform groups have only one population.
    if (!platformCounts.has(platform)) platformCounts.set(platform, 0);
    const begin = time[from],
      end = time[to];
    if (begin === undefined || end === undefined) continue;
    if (end < begin) reversed++;
    else {
      values.push(end - begin);
      platformCounts.set(platform, platformCounts.get(platform)! + 1);
    }
  }
  values.sort((a, b) => a - b);
  const n = values.length;
  return {
    n,
    status:
      n > 0 && [...platformCounts.values()].every((count) => count >= 20)
        ? "measured"
        : "awaiting_20_samples",
    missing: times.length - n - reversed,
    reversed,
    medianMs: n ? (values[Math.floor((n - 1) / 2)]! + values[Math.floor(n / 2)]!) / 2 : null,
    p90Ms: n ? values[Math.ceil(0.9 * n) - 1]! : null,
  };
}

function appMetrics(rows: Attempt[]) {
  const app = rows.filter(
    (row): row is Attempt & { quality: AppQuality } => row.quality !== undefined,
  );
  const required = app.reduce((sum, row) => sum + row.quality.requiredRows, 0);
  const usable = app.reduce((sum, row) => sum + row.quality.usableUrls, 0);
  const incompleteListAttempts = app.filter((row) => row.quality.incompleteList).length;
  const observedFraction = required ? usable / required : null;
  const failures = app.filter((row) => row.quality.citationFailure).length;
  // Trial dispatch and receipt of a formal lease are each the entry point for their own mode.
  const dispatch = app.map(({ evidence, platform, times }) => ({
    ...times,
    platform,
    leased: evidence === "app_trial" ? times.scheduled : times.leased,
  }));
  const doubaoWithLinks = app.filter(
    (row) => row.platform === "doubao" && row.quality.requiredRows > 0,
  );
  return {
    dispatchToSend: summary(dispatch, "leased", "sent"),
    startToSend: summary(
      app.map((row) => ({ ...row.times, platform: row.platform })),
      "started",
      "sent",
    ),
    doubaoWithRequiredRowsSendToFinish: summary(
      doubaoWithLinks.map((row) => row.times),
      "sent",
      "finished",
    ),
    requiredCitationUrls: {
      usable,
      observedRequiredRows: required,
      observedFraction,
      fraction: incompleteListAttempts ? null : observedFraction,
      incompleteListAttempts,
    },
    citationIncompleteFailures: {
      failures,
      attempts: app.length,
      fraction: app.length ? failures / app.length : null,
    },
  };
}

export async function historyReport({ app = [], web = [], exports = [] }: Inputs) {
  const attempts = new Map<string, Attempt>();
  for (const root of app) await readApp(root, attempts);
  for (const root of web) await readWeb(root, attempts);
  for (const file of exports) await readAudit(file, attempts);
  const groups = Map.groupBy(attempts.values(), (row) => row.evidence + "/" + row.platform);
  return {
    inputs: { appRoots: app.length, webSpools: web.length, webExports: exports.length },
    attempts: new Set([...attempts.values()].map((row) => row.identity)).size,
    app: appMetrics([...attempts.values()]),
    groups: [...groups.keys()].sort().map((key) => {
      const rows = groups.get(key)!;
      const { evidence, platform } = rows[0]!;
      const times = rows.map((row) => row.times);
      return {
        evidence,
        platform,
        attempts: rows.length,
        ...(rows[0]!.quality ? { app: appMetrics(rows) } : {}),
        stages: Object.fromEntries(
          Object.entries(stages).map(([name, [from, to]]) => [name, summary(times, from, to)]),
        ),
      };
    }),
  };
}

// Explicit inputs only. Never open a collector, credential file, encrypted journal or evidence lock.
if (import.meta.main) {
  try {
    const { values } = parseArgs({
      options: {
        app: { type: "string", multiple: true },
        web: { type: "string", multiple: true },
        "web-export": { type: "string", multiple: true },
      },
    });
    if (!values.app && !values.web && !values["web-export"]) {
      console.error(
        "Usage: pnpm exec tsx tests/perf/history.ts [--app <evidence>] [--web <spool>] [--web-export <results.json>] (repeatable)",
      );
      process.exitCode = 2;
    } else {
      console.log(
        JSON.stringify(
          await historyReport({ app: values.app, web: values.web, exports: values["web-export"] }),
          null,
          2,
        ),
      );
    }
  } catch {
    // Filesystem and JSON errors can contain private paths, evidence text or identifiers.
    console.error("history_read_failed");
    process.exitCode = 1;
  }
}
