import { chmod, lstat, readFile, rm, symlink } from "node:fs/promises";
import { dirname, join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { runAppCollect } from "../app-collect.ts";
import { resolveTerminal } from "./activation.ts";
import { loadAppChannelEnv } from "./env.ts";
import { evidenceDirectory } from "./test-fixtures.ts";

const directories: string[] = [];
afterEach(async () => {
  for (const path of directories.splice(0)) await rm(path, { recursive: true, force: true });
});
const origin = "http://127.0.0.1:5260";
const code = "FIXTU-RE123-45678";
const token = "A".repeat(43);
const serverTime = "2026-11-28T08:00:00.000Z";
const ok = () =>
  Response.json({
    nodeId: "test-terminal",
    name: "Test terminal",
    token,
    maxDevices: 2,
    serverTime,
  });
async function fixture() {
  const path = join(await evidenceDirectory(directories), "credentials.json");
  const env = { APP_COLLECTOR_CREDENTIALS_FILE: path, APP_COLLECTOR_SCRIPT_REVISION: "test" };
  const lines: unknown[] = [];
  const waits: number[] = [];
  const run = (request: typeof fetch) =>
    runAppCollect({
      argv: ["activate", "--api", origin, code],
      env,
      fetch: request,
      now: () => new Date(Date.parse(serverTime) + 67000),
      sleep: async (ms) => {
        waits.push(ms);
      },
      log: (l) => lines.push(l),
      logError: (l) => lines.push(l),
    });
  return { path, env, run, lines, waits };
}
describe("terminal activation", () => {
  it("persists a private identity before sending, retries a dropped activation response, and loads per-setting overrides", async () => {
    const { path, env, run, lines, waits } = await fixture();
    const identities: string[] = [];
    expect(
      await run(async (url, init) => {
        expect(String(url)).toBe(`${origin}/internal/collector/app/activate`);
        expect(new Headers(init?.headers).has("authorization")).toBe(false);
        expect(init?.redirect).toBe("error");
        const body = JSON.parse(String(init?.body)) as { installationId: string; code: string };
        expect(body.code).toBe(code);
        expect(JSON.parse(await readFile(path, "utf8"))).toEqual({
          installationId: body.installationId,
        });
        identities.push(body.installationId);
        if (identities.length === 1) throw new TypeError("lost reply");
        return ok();
      }),
    ).toBe(0);
    expect(waits).toEqual([1000]);
    expect(new Set(identities).size).toBe(1);
    expect((await lstat(dirname(path))).mode & 0o777).toBe(0o700);
    expect((await lstat(path)).mode & 0o777).toBe(0o600);
    expect(JSON.stringify(lines)).not.toContain(token);
    expect(JSON.stringify(lines)).not.toContain(code);
    expect(lines).toEqual([
      { event: "app_terminal_activated", name: "Test terminal", maxDevices: 2 },
      { event: "app_terminal_clock_skew", seconds: 67 },
    ]);
    // The activated identity with only the API address overridden.
    expect(
      await resolveTerminal(
        loadAppChannelEnv({ ...env, APP_COLLECTOR_API_URL: "http://127.0.0.1:5999" }),
      ),
    ).toMatchObject({
      credentialSource: "activation",
      activationIgnored: false,
      env: {
        APP_COLLECTOR_API_URL: "http://127.0.0.1:5999",
        APP_COLLECTOR_NODE_ID: "test-terminal",
        APP_COLLECTOR_NODE_TOKEN: token,
      },
    });
  });
  it("never mixes an environment identity with the activated one and says when the activation is ignored", async () => {
    const { env, run, lines } = await fixture();
    expect(await resolveTerminal(loadAppChannelEnv(env))).toEqual({
      env: loadAppChannelEnv(env),
      activationIgnored: false,
    });
    expect(await run(async () => ok())).toBe(0);
    // One half of the pair would send a node ID with another terminal's token.
    for (const [key, missing] of [
      ["APP_COLLECTOR_NODE_ID", "APP_COLLECTOR_NODE_TOKEN"],
      ["APP_COLLECTOR_NODE_TOKEN", "APP_COLLECTOR_NODE_ID"],
    ] as const)
      await expect(
        resolveTerminal(loadAppChannelEnv({ ...env, [key]: "B".repeat(43) })),
      ).rejects.toMatchObject({ code: "environment_invalid", issues: [{ path: missing }] });
    const other = "B".repeat(43);
    const overridden = {
      ...env,
      APP_COLLECTOR_NODE_ID: "env-terminal",
      APP_COLLECTOR_NODE_TOKEN: other,
    };
    const resolved = await resolveTerminal(loadAppChannelEnv(overridden));
    expect(resolved).toMatchObject({ credentialSource: "environment", activationIgnored: true });
    // Nothing of the activation is borrowed, not even its API address.
    expect(resolved.env).toEqual(loadAppChannelEnv(overridden));
    // Activating where the variables are set warns that serve will not use the result.
    lines.length = 0;
    expect(
      await runAppCollect({
        argv: ["activate", "--api", origin, code],
        env: overridden,
        fetch: async () => ok(),
        log: (l) => lines.push(l),
        logError: (l) => lines.push(l),
      }),
    ).toBe(0);
    expect(lines.map((line) => (line as { event: string }).event)).toContain(
      "app_terminal_environment_override",
    );
    expect(JSON.stringify(lines)).not.toContain(other);
    expect(JSON.stringify(lines)).not.toContain(token);
  });
  it("refuses a code of another terminal unless told to switch, and writes nothing when it refuses", async () => {
    const { path, env, run, lines } = await fixture();
    expect(await run(async () => ok())).toBe(0);
    const before = await readFile(path, "utf8");
    const otherToken = "C".repeat(43);
    const otherTerminal = async () =>
      Response.json({
        nodeId: "other-terminal",
        name: "Other terminal",
        token: otherToken,
        maxDevices: 1,
        serverTime,
      });
    lines.length = 0;
    let calls = 0;
    expect(
      await run(async () => {
        calls += 1;
        return otherTerminal();
      }),
    ).toBe(1);
    expect(calls).toBe(1);
    expect(lines).toEqual([
      expect.objectContaining({
        event: "app_collect_failed",
        code: "activation_terminal_mismatch",
        issues: [expect.objectContaining({ path: "code" })],
      }),
    ]);
    expect(JSON.stringify(lines)).toContain("--switch-terminal");
    expect(JSON.stringify(lines)).not.toContain(otherToken);
    expect(await readFile(path, "utf8")).toBe(before);
    // A reauthorization code of the same terminal is not a switch.
    lines.length = 0;
    expect(await run(async () => ok())).toBe(0);
    expect(lines[0]).toEqual({
      event: "app_terminal_activated",
      name: "Test terminal",
      maxDevices: 2,
    });
    lines.length = 0;
    for (const argv of [
      ["activate", "--switch-terminal", "--api", origin, code],
      ["activate", "--api", origin, code, "--switch-terminal"],
    ])
      expect(
        await runAppCollect({
          argv,
          env,
          fetch: otherTerminal,
          log: (l) => lines.push(l),
          logError: (l) => lines.push(l),
        }),
      ).toBe(0);
    // The second run is already the stored terminal.
    expect(
      lines.filter((line) => (line as { event: string }).event === "app_terminal_activated"),
    ).toEqual([
      {
        event: "app_terminal_activated",
        name: "Other terminal",
        maxDevices: 1,
        switchedTerminal: true,
      },
      { event: "app_terminal_activated", name: "Other terminal", maxDevices: 1 },
    ]);
    expect((await resolveTerminal(loadAppChannelEnv(env))).env).toMatchObject({
      APP_COLLECTOR_NODE_ID: "other-terminal",
      APP_COLLECTOR_NODE_TOKEN: otherToken,
    });
    expect(
      await runAppCollect({
        argv: ["activate", "--switch-terminal", "--switch-terminal", "--api", origin, code],
        env,
        fetch: otherTerminal,
        log: () => undefined,
        logError: (l) => lines.push(l),
      }),
    ).toBe(1);
    expect(lines.at(-1)).toMatchObject({ code: "invalid_command" });
  });
  it("does not retry an invalid code and keeps its identity on the next invocation", async () => {
    const { path, run, lines, waits } = await fixture();
    expect(
      await run(async () =>
        Response.json(
          { error: { code: "ACTIVATION_CODE_INVALID", message: "invalid" } },
          { status: 403 },
        ),
      ),
    ).toBe(1);
    expect(waits).toEqual([]);
    expect(JSON.stringify(lines)).toContain("generate a new activation code");
    const before = await readFile(path, "utf8");
    expect(
      await run(async (_, init) => {
        expect(JSON.parse(String(init?.body)).installationId).toBe(
          JSON.parse(before).installationId,
        );
        return ok();
      }),
    ).toBe(0);
  });
  const expectLines = (lines: unknown[], message: RegExp) =>
    expect(lines).toEqual([
      {
        event: "app_collect_failed",
        code: "activation_unavailable",
        issues: [{ path: "activation", message: expect.stringMatching(message) }],
      },
    ]);
  it.each([
    ["is not JSON", () => new Response("<html>gateway</html>")],
    // The API has issued a token; it is in a body of another version's shape.
    ["has another shape", () => Response.json({ terminalId: "test-terminal", token })],
  ])(
    "fails at once, without a retry, on a success reply that %s and stores nothing of it",
    async (_, reply) => {
      const { path, run, lines, waits } = await fixture();
      let calls = 0;
      const malformed = async () => {
        calls += 1;
        return reply();
      };
      expect(await run(malformed)).toBe(1);
      expect(calls).toBe(1);
      expect(waits).toEqual([]);
      expectLines(lines, /unexpected format.*versions may not match/u);
      expect(JSON.stringify(lines)).not.toContain(token);
      expect(JSON.stringify(lines)).not.toContain(code);
      expect(Object.keys(JSON.parse(await readFile(path, "utf8")))).toEqual(["installationId"]);
      // A stored credential is left as it is as well.
      expect(await run(async () => ok())).toBe(0);
      const stored = await readFile(path, "utf8");
      expect(await run(malformed)).toBe(1);
      expect(calls).toBe(2);
      expect(await readFile(path, "utf8")).toBe(stored);
    },
  );
  it.each([
    [
      "an API that has not been upgraded",
      503,
      { error: { code: "APP_CHANNEL_SCHEMA_NOT_MIGRATED", message: "not migrated" } },
      /has not been upgraded for terminal activation/u,
    ],
    ["a 403 of a reverse proxy", 403, "<html>Forbidden</html>", /Check the API address and code/u],
    [
      "a 403 with another error code",
      403,
      { error: { code: "APP_NODE_DISABLED", message: "disabled" } },
      /Check the API address and code/u,
    ],
  ])("does not retry %s and does not ask for a new code", async (_, status, body, message) => {
    const { run, lines, waits } = await fixture();
    let calls = 0;
    expect(
      await run(async () => {
        calls += 1;
        return typeof body === "string"
          ? new Response(body, { status })
          : Response.json(body, { status });
      }),
    ).toBe(1);
    expect(calls).toBe(1);
    expect(waits).toEqual([]);
    expectLines(lines, message);
    expect(JSON.stringify(lines)).not.toContain("new activation code");
  });
  it.each([
    [500, "Internal Server Error"],
    [503, { error: { code: "SERVICE_UNAVAILABLE", message: "busy" } }],
  ])("still retries HTTP %i three times before giving up", async (status, body) => {
    const { run, lines, waits } = await fixture();
    let calls = 0;
    expect(
      await run(async () => {
        calls += 1;
        return typeof body === "string"
          ? new Response(body, { status })
          : Response.json(body, { status });
      }),
    ).toBe(1);
    expect(calls).toBe(3);
    expect(waits).toEqual([1000, 2000]);
    expectLines(lines, /Check the API address and code/u);
  });
  it("refuses an exposed or symlinked credential without requesting or leaking it", async () => {
    const { path, env, run } = await fixture();
    expect(await run(async () => ok())).toBe(0);
    await chmod(path, 0o644);
    await expect(resolveTerminal(loadAppChannelEnv(env))).rejects.toMatchObject({
      code: "activation_storage_unavailable",
    });
    await chmod(path, 0o600);
    const link = join(dirname(path), "link.json");
    await symlink(path, link);
    await expect(
      resolveTerminal(loadAppChannelEnv({ ...env, APP_COLLECTOR_CREDENTIALS_FILE: link })),
    ).rejects.toMatchObject({ code: "activation_storage_unavailable" });
  });
  it("honours activation throttling before retrying", async () => {
    const { run, waits } = await fixture();
    let calls = 0;
    expect(
      await run(async () =>
        ++calls === 1
          ? Response.json(
              { error: { code: "RATE_LIMITED", message: "wait" } },
              { status: 429, headers: { "Retry-After": "27" } },
            )
          : ok(),
      ),
    ).toBe(0);
    expect(waits).toEqual([27000]);
  });
});
