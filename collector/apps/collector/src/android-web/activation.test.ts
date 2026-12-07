import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomBytes } from "node:crypto";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { NodeSetupError } from "./activation.ts";
import { activateNode, readCredential, resolveIdentity, spoolKey } from "./activation.ts";
import { configSchema } from "./contracts.ts";

const origin = "https://collector.example.org";
const tokenA = "A".repeat(43),
  tokenB = "B".repeat(43);
const answer = (nodeId: string, token: string) =>
  new Response(
    JSON.stringify({
      nodeId,
      name: "synthetic host",
      token,
      maxDevices: 4,
      serverTime: new Date().toISOString(),
    }),
    { status: 200, headers: { "content-type": "application/json" } },
  );
const refusal = (status: number, code: string) =>
  new Response(JSON.stringify({ error: { code, message: "synthetic" } }), { status });
const reason = (code: string) =>
  expect.objectContaining({ reason: code }) as unknown as NodeSetupError;
const pause = () => Promise.resolve();

let spool: string, key: Buffer;
const file = () =>
  configSchema.parse({
    adb: "unused",
    ldconsole: "unused",
    vmRoot: "unused",
    spool,
    contractDir: "unused",
    devices: [
      {
        deviceId: "ai03",
        index: 2,
        instanceUuid: "10000000-0000-4000-8000-000000000001",
        browserPackage: "com.android.browser",
      },
    ],
  });
beforeEach(async () => {
  spool = await mkdtemp(join(tmpdir(), "android-web-activation-"));
  key = randomBytes(32);
});
afterEach(async () => {
  await rm(spool, { recursive: true, force: true });
});

it("exchanges a code for an identity sealed under the spool key", async () => {
  const request = vi.fn<typeof fetch>(() => Promise.resolve(answer("t-node-a", tokenA)));
  const result = await activateNode({
    spool,
    key,
    api: origin,
    code: "AAAAA-BBBBB-CCCCC",
    request,
  });
  expect(result).toMatchObject({ api: origin + "/", nodeId: "t-node-a", switched: false });
  expect(result).not.toHaveProperty("token");

  const [url, init] = request.mock.calls[0]!;
  expect(String(url)).toBe(origin + "/internal/collector/app/activate");
  expect(JSON.parse(init!.body as string)).toMatchObject({
    code: "AAAAA-BBBBB-CCCCC",
    installationId: expect.stringMatching(/^[A-Za-z0-9_-]{16,64}$/u) as unknown,
  });

  const stored = await readFile(join(spool, "node-credential.enc"), "utf8");
  expect(stored).not.toContain(tokenA);
  expect(stored).not.toContain("t-node-a");
  expect(await readCredential(spool, key)).toEqual({
    api: origin + "/",
    nodeId: "t-node-a",
    token: tokenA,
  });
  await expect(readCredential(spool, randomBytes(32))).rejects.toEqual(
    reason("credential_unreadable"),
  );
});

it("retries a lost answer as the same installation, then reauthorizes the same terminal", async () => {
  const request = vi
    .fn<typeof fetch>()
    .mockRejectedValueOnce(new Error("offline"))
    .mockResolvedValueOnce(refusal(503, "UNAVAILABLE"))
    .mockResolvedValueOnce(answer("t-node-a", tokenA))
    .mockResolvedValueOnce(answer("t-node-a", tokenB));
  await activateNode({ spool, key, api: origin, code: "first", request, pause });
  expect((await readCredential(spool, key))?.token).toBe(tokenA);
  const result = await activateNode({ spool, key, api: origin, code: "second", request, pause });
  expect(result.switched).toBe(false);
  expect((await readCredential(spool, key))?.token).toBe(tokenB);
  const installations = request.mock.calls.map(
    ([, init]) => (JSON.parse(init!.body as string) as { installationId: string }).installationId,
  );
  expect(new Set(installations).size).toBe(1);
});

it("keeps the stored terminal when a code belongs to another one, unless asked to switch", async () => {
  const request = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(answer("t-node-a", tokenA))
    .mockImplementation(() => Promise.resolve(answer("t-node-b", tokenB)));
  await activateNode({ spool, key, api: origin, code: "first", request });
  await expect(activateNode({ spool, key, api: origin, code: "other", request })).rejects.toEqual(
    reason("activation_terminal_mismatch"),
  );
  expect((await readCredential(spool, key))?.nodeId).toBe("t-node-a");
  const switched = await activateNode({
    spool,
    key,
    api: origin,
    code: "other",
    request,
    switchTerminal: true,
  });
  expect(switched).toMatchObject({ nodeId: "t-node-b", switched: true });
  expect((await readCredential(spool, key))?.token).toBe(tokenB);
});

it("protects a spool that was used under the node ID named in the configuration", async () => {
  const request = vi.fn<typeof fetch>(() => Promise.resolve(answer("t-node-b", tokenB)));
  await expect(
    activateNode({ spool, key, api: origin, code: "x", request, configuredNodeId: "ld9-windows" }),
  ).rejects.toEqual(reason("activation_terminal_mismatch"));
  expect(await readCredential(spool, key)).toBeUndefined();
});

it("tells a refused code from an API that cannot be used, and stores nothing", async () => {
  const refused = vi.fn<typeof fetch>(() =>
    Promise.resolve(refusal(403, "ACTIVATION_CODE_INVALID")),
  );
  await expect(
    activateNode({ spool, key, api: origin, code: "x", request: refused, pause }),
  ).rejects.toEqual(reason("activation_code_invalid"));
  expect(refused).toHaveBeenCalledTimes(1);

  const proxy = vi.fn<typeof fetch>(() => Promise.resolve(refusal(403, "FORBIDDEN")));
  await expect(
    activateNode({ spool, key, api: origin, code: "x", request: proxy, pause }),
  ).rejects.toEqual(reason("activation_unavailable"));
  expect(proxy).toHaveBeenCalledTimes(1);

  const down = vi.fn<typeof fetch>(() => Promise.reject(new Error("offline")));
  await expect(
    activateNode({ spool, key, api: origin, code: "x", request: down, pause }),
  ).rejects.toEqual(reason("activation_unavailable"));
  expect(down).toHaveBeenCalledTimes(3);

  // An accepted activation whose answer cannot be read has already replaced the token: no repeat.
  const unreadable = vi.fn<typeof fetch>(() =>
    Promise.resolve(new Response("{}", { status: 200 })),
  );
  await expect(
    activateNode({ spool, key, api: origin, code: "x", request: unreadable, pause }),
  ).rejects.toEqual(reason("activation_unavailable"));
  expect(unreadable).toHaveBeenCalledTimes(1);
  expect(await readCredential(spool, key)).toBeUndefined();
});

it("refuses a control plane a node must not talk to before sending the code", async () => {
  const request = vi.fn<typeof fetch>();
  for (const api of [
    "http://collector.example.org",
    "https://collector.example.org/api",
    "http://127.0.0.1:4311",
    "not a url",
  ])
    await expect(activateNode({ spool, key, api, code: "x", request })).rejects.toEqual(
      reason("api_invalid"),
    );
  expect(request).not.toHaveBeenCalled();
});

it("takes the identity from the token variable or from the activation, never a mix", async () => {
  const legacy = { ...file(), api: "https://legacy.example.org", nodeId: "ld9-windows" };
  expect(await resolveIdentity(legacy, key, "legacy-token")).toEqual({
    api: "https://legacy.example.org",
    nodeId: "ld9-windows",
    token: "legacy-token",
    source: "environment",
    activationIgnored: false,
  });
  await expect(resolveIdentity(file(), key, "legacy-token")).rejects.toEqual(
    reason("identity_incomplete"),
  );
  await expect(resolveIdentity(file(), key, undefined)).rejects.toEqual(reason("not_activated"));

  const request = vi.fn<typeof fetch>(() => Promise.resolve(answer("t-node-a", tokenA)));
  await activateNode({ spool, key, api: origin, code: "x", request });
  expect(await resolveIdentity(file(), key, undefined)).toEqual({
    api: origin + "/",
    nodeId: "t-node-a",
    token: tokenA,
    source: "activation",
    activationIgnored: false,
  });
  // `api` alone moves an activated node to another address of the same control plane.
  expect(
    await resolveIdentity({ ...file(), api: "https://moved.example.org" }, key, undefined),
  ).toMatchObject({ api: "https://moved.example.org", nodeId: "t-node-a", token: tokenA });
  await expect(resolveIdentity(legacy, key, undefined)).rejects.toEqual(
    reason("identity_mismatch"),
  );
  // The variable still wins, and says that the activation is being ignored.
  expect(await resolveIdentity(legacy, key, "legacy-token")).toMatchObject({
    nodeId: "ld9-windows",
    token: "legacy-token",
    activationIgnored: true,
  });
  // A stored activation the key cannot open is reported, not treated as missing.
  await expect(resolveIdentity(file(), randomBytes(32), undefined)).rejects.toEqual(
    reason("credential_unreadable"),
  );
});

it("accepts the spool key as hex or Base64 and nothing else", () => {
  expect(spoolKey(key.toString("hex"))).toEqual(key);
  expect(spoolKey(key.toString("base64"))).toEqual(key);
  for (const value of [undefined, "", "short", key.toString("hex").slice(2)])
    expect(() => spoolKey(value)).toThrow("spool_key_invalid");
});
