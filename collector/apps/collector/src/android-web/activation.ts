import { createCipheriv, createDecipheriv, randomBytes, randomUUID } from "node:crypto";
import { mkdir, readFile } from "node:fs/promises";
import { hostname } from "node:os";
import { join } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { z } from "zod";
import { appActivationRequestSchema, appActivationResponseSchema } from "@aivc/contracts";
import { activateTerminal, AppControlPlaneError } from "../app-channel/control-plane.ts";
import { writeJsonAtomic } from "../app-channel/evidence.ts";
import { apiOrigin, type ConfigFile } from "./contracts.ts";

// A web node is the same terminal as a native App node: an administrator's activation code is
// exchanged for the terminal's ID and token. They are kept in the spool under the spool key, so
// the host needs neither a token variable nor `api` and `nodeId` in its configuration.
export const activationUsage =
  "pnpm --silent collector:android-web:activate <config.json> [--api <API origin>] <activation code> [--switch-terminal]";

// Reasons are stable codes for the operator; `hint` never carries a code, a token or a key.
export class NodeSetupError extends Error {
  constructor(
    readonly reason: string,
    readonly hint?: string,
  ) {
    super(reason);
  }
}

export function spoolKey(value: string | undefined) {
  const bytes = /^[a-f\d]{64}$/iu.test(value ?? "")
    ? Buffer.from(value!, "hex")
    : Buffer.from(value ?? "", "base64");
  if (bytes.length !== 32)
    throw new NodeSetupError(
      "spool_key_invalid",
      "Set COLLECTOR_SPOOL_KEY to this node's 32-byte key (64 hex characters or Base64).",
    );
  return bytes;
}

const credentialSchema = z
  .object({
    api: apiOrigin,
    nodeId: appActivationResponseSchema.shape.nodeId,
    token: appActivationResponseSchema.shape.token,
  })
  .strict();
const storedSchema = z
  .object({
    // Saved before the first request: a lost answer is retried as the same installation.
    installationId: appActivationRequestSchema.shape.installationId,
    credential: credentialSchema.optional(),
  })
  .strict();
type Stored = z.infer<typeof storedSchema>;
export type Credential = z.infer<typeof credentialSchema>;
const AAD = Buffer.from("android-web-node-credential");
const file = (spool: string) => join(spool, "node-credential.enc");

async function read(spool: string, key: Buffer): Promise<Stored | undefined> {
  let raw: string;
  try {
    raw = await readFile(file(spool), "utf8");
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return;
    throw new NodeSetupError("credential_unreadable", "The spool directory cannot be read.");
  }
  try {
    const { iv, tag, data } = JSON.parse(raw) as Record<string, string>;
    const cipher = createDecipheriv("aes-256-gcm", key, Buffer.from(iv!, "base64"));
    cipher.setAAD(AAD);
    cipher.setAuthTag(Buffer.from(tag!, "base64"));
    return storedSchema.parse(
      JSON.parse(
        Buffer.concat([cipher.update(Buffer.from(data!, "base64")), cipher.final()]).toString(
          "utf8",
        ),
      ),
    );
  } catch {
    throw new NodeSetupError(
      "credential_unreadable",
      "The stored activation was written under a different COLLECTOR_SPOOL_KEY. Restore that key, or delete node-credential.enc in the spool and activate again with a reauthorization code.",
    );
  }
}
async function write(spool: string, key: Buffer, value: Stored) {
  try {
    await mkdir(spool, { recursive: true, mode: 0o700 });
    const iv = randomBytes(12),
      cipher = createCipheriv("aes-256-gcm", key, iv);
    cipher.setAAD(AAD);
    const data = Buffer.concat([cipher.update(JSON.stringify(value), "utf8"), cipher.final()]);
    await writeJsonAtomic(file(spool), {
      iv: iv.toString("base64"),
      tag: cipher.getAuthTag().toString("base64"),
      data: data.toString("base64"),
    });
  } catch {
    throw new NodeSetupError(
      "credential_storage_unavailable",
      "The spool directory is not writable.",
    );
  }
}
export const readCredential = async (spool: string, key: Buffer) =>
  (await read(spool, key))?.credential;

export interface ActivationOptions {
  spool: string;
  key: Buffer;
  api: string;
  code: string;
  // The node ID the configuration still names, if any.
  configuredNodeId?: string;
  // Replace the identity of another terminal (`--switch-terminal`).
  switchTerminal?: boolean;
  signal?: AbortSignal;
  request?: typeof fetch;
  pause?: (ms: number) => Promise<unknown>;
}
export async function activateNode(options: ActivationOptions) {
  const { spool, key } = options;
  if (!apiOrigin.safeParse(options.api).success)
    throw new NodeSetupError(
      "api_invalid",
      "Specify the control-plane origin: HTTPS, or HTTP on this computer, without a path.",
    );
  const api = new URL(options.api).href;
  const signal = options.signal ?? new AbortController().signal;
  const pause = options.pause ?? ((ms: number) => wait(ms, undefined, { signal }));
  // A stored activation this key cannot open stops the command: replacing it is the operator's call.
  let state = await read(spool, key);
  if (!state) {
    state = { installationId: randomUUID() };
    await write(spool, key, state);
  }
  const body = {
    code: options.code,
    installationId: state.installationId,
    hostname: hostname().slice(0, 128),
  };
  for (let attempt = 1; ; attempt++) {
    let response;
    try {
      response = await activateTerminal(new URL(api).origin, body, 15_000, signal, options.request);
    } catch (error) {
      if (!(error instanceof AppControlPlaneError)) throw error;
      if (error.status === 403 && error.code === "ACTIVATION_CODE_INVALID")
        throw new NodeSetupError(
          "activation_code_invalid",
          "The code is wrong, used or expired. Ask the administrator for a new one.",
        );
      // Never repeated: every activation the API accepts issues a new token and ends the one before.
      if (error.status !== null && error.status >= 200 && error.status < 300)
        throw new NodeSetupError(
          "activation_unavailable",
          "The API answered in an unexpected format; the collector and API versions may not match. Nothing was stored.",
        );
      if (error.status === 503 && error.code === "APP_CHANNEL_SCHEMA_NOT_MIGRATED")
        throw new NodeSetupError(
          "activation_unavailable",
          "The API has not been upgraded for terminal activation.",
        );
      if ((error.kind !== "unavailable" && error.status !== 429) || attempt >= 3 || signal.aborted)
        throw new NodeSetupError(
          "activation_unavailable",
          "Check the API address and the code, then run the command again.",
        );
      await pause(error.retryAfterMs ?? 1000 * attempt);
      continue;
    }
    // The spool's task records are sealed under the node ID. Under another terminal they could
    // neither be read nor delivered, so nothing is written unless the operator asks for it.
    const previous = state.credential?.nodeId ?? options.configuredNodeId;
    const switched = previous !== undefined && previous !== response.nodeId;
    if (switched && !options.switchTerminal)
      throw new NodeSetupError(
        "activation_terminal_mismatch",
        "This code belongs to a different terminal than the one this spool was used under. Use a reauthorization code of that terminal, or rerun with --switch-terminal while the code is valid; task records still pending for the old terminal are then not delivered.",
      );
    await write(spool, key, {
      installationId: state.installationId,
      credential: { api, nodeId: response.nodeId, token: response.token },
    });
    return {
      api,
      nodeId: response.nodeId,
      name: response.name,
      maxDevices: response.maxDevices,
      serverTime: response.serverTime,
      runtime: response.runtime,
      switched,
    };
  }
}

// The node ID and its token come from one place: the token variable with the configuration's
// `api` and `nodeId`, or the stored activation. The variable wins, as it did before activation
// existed; `activationIgnored` tells the operator that a reauthorization then has no effect.
export async function resolveIdentity(config: ConfigFile, key: Buffer, token: string | undefined) {
  if (token) {
    if (!config.api || !config.nodeId)
      throw new NodeSetupError(
        "identity_incomplete",
        "ANDROID_WEB_NODE_TOKEN needs api and nodeId in the configuration. Unset the variable to use the activated identity.",
      );
    const stored = await readCredential(config.spool, key).catch(() => undefined);
    return {
      api: config.api,
      nodeId: config.nodeId,
      token,
      source: "environment" as const,
      activationIgnored: stored !== undefined,
    };
  }
  const stored = await readCredential(config.spool, key);
  if (!stored)
    throw new NodeSetupError("not_activated", "Activate this node first: " + activationUsage);
  if (config.nodeId && config.nodeId !== stored.nodeId)
    throw new NodeSetupError(
      "identity_mismatch",
      "The configuration names a different nodeId than the activated terminal. Remove nodeId from the configuration.",
    );
  return {
    api: config.api ?? stored.api,
    nodeId: stored.nodeId,
    token: stored.token,
    source: "activation" as const,
    activationIgnored: false,
  };
}
