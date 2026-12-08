import { execFile } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { promisify } from "node:util";
import { resultSubmissionSchema } from "@aivc/contracts";
import { chromium } from "playwright";
import ts from "typescript";
import { afterAll, beforeAll, expect, it } from "vitest";
import { allowlistedEnvironment } from "../../apps/collector/src/session-profile.ts";
import { collectorEnv, fixtureTask } from "../../apps/collector/src/test-fixtures.ts";

const exec = promisify(execFile);
const root = fileURLToPath(new URL("../../", import.meta.url));
const app = join(root, "apps", "collector");
const env = allowlistedEnvironment();
const directories: string[] = [];
let output: string;

beforeAll(async () => {
  // Build the unchanged release entry list. Compile the synthetic harness separately so
  // its exports cannot affect production chunk boundaries or keep unused code alive.
  output = await mkdtemp(join(app, ".test-build-"));
  directories.push(output);
  const tsup = join(root, "node_modules/tsup/dist/cli-default.js");
  await exec(process.execPath, [tsup, "--config", "tsup.config.ts", "--out-dir", output], {
    cwd: app,
    env,
  });
  await exec(
    process.execPath,
    [
      tsup,
      "../../tests/infrastructure/fixtures/app-serve-round.ts",
      "--config",
      "tsup.config.ts",
      "--out-dir",
      join(output, "fixtures"),
    ],
    { cwd: app, env },
  );
}, 30_000);
afterAll(async () => {
  for (const directory of directories) await rm(directory, { recursive: true, force: true });
});

it("dispatches the serve CLI from source and from the built file", async () => {
  for (const argv of [
    ["--import", "tsx", join(app, "src/app-collect.ts")],
    [join(output, "app-collect.js")],
  ]) {
    await expect(
      exec(process.execPath, [...argv, "serve", "--unknown"], { cwd: root, env }),
    ).rejects.toMatchObject({ code: 1, stderr: expect.stringContaining("invalid_command") });
  }
});

it.skipIf(process.platform === "win32")(
  "completes the same App lease, send and acknowledged result from both entries",
  async () => {
    // The App evidence store checks POSIX directory ownership and permission bits.
    const run = (entry: string, loader: string[] = []) =>
      exec(process.execPath, [...loader, join(output, "fixtures/app-serve-round.js"), entry], {
        cwd: root,
        env,
        timeout: 45_000,
      }).then(({ stdout }) => JSON.parse(stdout));
    const source = await run(join(app, "src/app-collect.ts"), ["--import", "tsx"]);
    expect(await run(join(output, "app-collect.js"))).toEqual(source);
  },
  100_000,
);

it("spawns the matching pool child and submits the same mock task with one profile", async () => {
  const temp = await mkdtemp(join(tmpdir(), "collector-pool-round-"));
  directories.push(temp);
  const task = {
    ...fixtureTask(),
    questionText: "合成账号池问题",
    sessionProfileId: collectorEnv.COLLECTOR_SESSION_PROFILE_ID,
  };
  const results: unknown[] = [];
  const routes: string[] = [];
  const errors: unknown[] = [];
  async function respond(req: IncomingMessage, res: ServerResponse) {
    expect(req.headers.authorization).toBe("Bearer " + collectorEnv.COLLECTOR_SERVICE_TOKEN);
    expect(req.method).toBe("POST");
    const parts: Buffer[] = [];
    for await (const part of req) parts.push(part);
    const body = JSON.parse(Buffer.concat(parts).toString());
    routes.push(req.url!);
    res.setHeader("content-type", "application/json");
    if (req.url === "/internal/collector/leases") {
      expect(body).toMatchObject({
        nodeId: "test-node-66666666",
        sessionProfileId: task.sessionProfileId,
        supportedPlatformCodes: ["doubao"],
      });
      res.end(JSON.stringify({ tasks: [task] }));
    } else if (req.url === "/internal/collector/heartbeats") {
      expect(body).toMatchObject({ taskId: task.id, leaseVersion: task.leaseVersion });
      res.end(JSON.stringify({ leaseExpiresAt: task.leaseExpiresAt }));
    } else if (req.url === "/internal/collector/results") {
      const { completedAt, ...submission } = resultSubmissionSchema.parse(body);
      expect(Date.parse(completedAt)).toBeGreaterThan(0);
      expect(submission).toMatchObject({
        nodeId: "test-node-66666666",
        taskId: task.id,
        answerText: expect.stringContaining(task.questionText),
      });
      results.push(submission);
      res.end(JSON.stringify({ disposition: "accepted", sampleId: task.id }));
    } else throw new Error("Unexpected route: " + req.url);
  }
  const server = createServer((req, res) => {
    void respond(req, res).catch((error) => {
      errors.push(error);
      res.writeHead(500).end();
    });
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  try {
    const preload = join(temp, "startup.mjs");
    await writeFile(
      preload,
      "console.log(JSON.stringify({ entry: process.argv[1], execArgs: process.execArgv }));",
    );
    const launch = `
      import { pathToFileURL } from "node:url";
      const { spawnCollectorProcess, childEnvironment } = await import(pathToFileURL(process.argv[2]).href);
      const entry = JSON.parse(process.argv[3]);
      const env = childEnvironment(entry, process.env, process.env.COLLECTOR_NODE_ID);
      env.NODE_OPTIONS = "--import=" + process.argv[4];
      const child = spawnCollectorProcess(entry, env);
      const timeout = setTimeout(() => child.kill("SIGTERM"), 15_000);
      try { process.exitCode = (await child.exited).code ?? 1; } finally { clearTimeout(timeout); }
    `;
    for (const built of [false, true]) {
      const entry = {
        sessionProfileId: task.sessionProfileId,
        platform: "doubao",
        profileDirectory: join(temp, "profile"),
        spoolDirectory: join(temp, built ? "compiled" : "source"),
      };
      const pool = built ? join(output, "pool.js") : join(app, "src/pool.ts");
      const loader = built ? [] : ["--import", "tsx"];
      const { stdout } = await exec(
        process.execPath,
        [
          ...loader,
          "--input-type=module",
          "-e",
          launch,
          "test-pool-round",
          pool,
          JSON.stringify(entry),
          pathToFileURL(preload).href,
        ],
        {
          cwd: root,
          env: {
            ...env,
            ...collectorEnv,
            COLLECTOR_MODE: "mock",
            COLLECTOR_API_URL: `http://127.0.0.1:${(server.address() as AddressInfo).port}`,
          },
        },
      ).catch((error) => {
        throw errors[0] ?? new Error(String(error.stdout) + String(error.stderr), { cause: error });
      });
      const events = stdout
        .trim()
        .split(/\r?\n/u)
        .map((line) => JSON.parse(line));
      expect(events).toContainEqual({
        entry: built ? join(output, "main.js") : join(app, "src/main.ts"),
        execArgs: loader,
      });
      expect(events).toContainEqual(
        expect.objectContaining({ mode: "mock", event: "collector_finished", processed: 1 }),
      );
      expect(await readdir(entry.spoolDirectory)).toEqual([]);
    }
    expect(errors).toEqual([]);
    expect(routes).toEqual(
      Array(2)
        .fill([
          "/internal/collector/leases",
          "/internal/collector/heartbeats",
          "/internal/collector/results",
        ])
        .flat(),
    );
    expect(results).toHaveLength(2);
    expect(results[1]).toEqual(results[0]);
  } finally {
    server.closeAllConnections();
    await new Promise<void>((resolve) => server.close(() => resolve()));
  }
}, 45_000);

it("evaluates the built Markdown function inside Chromium on a synthetic answer", async () => {
  // Playwright transfers only the function's source to the page. Extract that exact text
  // from main.js or one of its statically imported chunks, without exposing a test export.
  const chunks = new Set([pathToFileURL(join(output, "main.js")).href]);
  const converters: string[] = [];
  for (const chunk of chunks) {
    const text = await readFile(new URL(chunk), "utf8");
    const js = ts.createSourceFile(chunk, text, ts.ScriptTarget.Latest, false, ts.ScriptKind.JS);
    for (const statement of js.statements) {
      if (ts.isFunctionDeclaration(statement) && statement.name?.text === "answerToMarkdown")
        converters.push(statement.getText(js));
      if (
        ts.isImportDeclaration(statement) &&
        ts.isStringLiteral(statement.moduleSpecifier) &&
        statement.moduleSpecifier.text.startsWith(".")
      )
        chunks.add(new URL(statement.moduleSpecifier.text, chunk).href);
    }
  }
  expect(converters).toHaveLength(1);
  const edge = "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe";
  const browser = await chromium.launch({
    headless: true,
    ...(process.platform === "win32" && !existsSync(chromium.executablePath()) && existsSync(edge)
      ? { executablePath: edge }
      : {}),
  });
  try {
    const page = await browser.newPage();
    await page.setContent(
      '<article><h3>合成标题</h3><p>正文<strong>加粗</strong><span class="chip">忽略</span></p><ul><li>要点</li></ul></article>',
    );
    const markdown = await page
      .locator("article")
      .evaluate(
        (element, source) =>
          new Function("root", "ignore", `return (${source})(root, ignore);`)(element, ".chip"),
        converters[0]!,
      );
    expect(markdown).toBe("### 合成标题\n\n正文**加粗**\n\n- 要点");
  } finally {
    await browser.close();
  }
}, 30_000);
