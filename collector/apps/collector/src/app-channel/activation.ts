import { randomUUID } from "node:crypto";
import { constants } from "node:fs";
import { lstat, open } from "node:fs/promises";
import { homedir, hostname } from "node:os";
import { dirname, join } from "node:path";
import { z } from "zod";
import { appActivationRequestSchema, appActivationResponseSchema } from "@aivc/contracts";
import { lockProfile, secureDirectory } from "../session-profile.ts";
import { activateTerminal, AppControlPlaneError, controlPlaneUrlProblem } from "./control-plane.ts";
import type { AppChannelEnv } from "./env.ts";
import { writeJsonAtomic } from "./evidence.ts";
import { AppSetupError } from "./failure.ts";
import type { Sleep } from "./time.ts";

export const activationUsage =
  "pnpm --silent collector:app:activate --api <API origin> <activation code>";
const credentialsSchema = z
  .object({
    installationId: appActivationRequestSchema.shape.installationId,
    credential: appActivationResponseSchema
      .pick({ nodeId: true, token: true })
      .extend({
        apiUrl: z.string().refine((value) => !controlPlaneUrlProblem(value)),
      })
      .strict()
      .optional(),
  })
  .strict();
const storageError = () =>
  new AppSetupError("activation_storage_unavailable", [
    {
      path: "APP_COLLECTOR_CREDENTIALS_FILE",
      message: "Use a private file in a dedicated aivc directory outside the checkout.",
    },
  ]);
const filePath = (env: AppChannelEnv) =>
  env.APP_COLLECTOR_CREDENTIALS_FILE ??
  join(homedir(), ".config", "aivc", "app-terminal", "credentials.json");

async function readState(path: string) {
  try {
    const before = await lstat(path);
    if (!before.isFile()) throw storageError();
    await secureDirectory(dirname(path));
    const handle = await open(
      path,
      constants.O_RDONLY | constants.O_NONBLOCK | constants.O_NOFOLLOW,
    );
    try {
      const stat = await handle.stat();
      if (
        !stat.isFile() ||
        stat.ino !== before.ino ||
        stat.dev !== before.dev ||
        stat.nlink !== 1 ||
        stat.uid !== process.getuid?.() ||
        (stat.mode & 0o777) !== 0o600 ||
        stat.size > 8192
      )
        throw storageError();
      return credentialsSchema.parse(JSON.parse(await handle.readFile("utf8")));
    } finally {
      await handle.close();
    }
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw storageError();
  }
}
async function persist(path: string, state: z.infer<typeof credentialsSchema>) {
  try {
    await writeJsonAtomic(path, state);
    const directory = await open(
      dirname(path),
      constants.O_RDONLY | constants.O_DIRECTORY | constants.O_NOFOLLOW,
    );
    try {
      await directory.sync();
    } finally {
      await directory.close();
    }
  } catch {
    throw storageError();
  }
}

// Where `serve` takes the terminal identity from. The node ID and its token always come from the
// same place: an ID from one source with a token from the other is a different terminal's secret.
export type CredentialSource = "environment" | "activation";
export interface ResolvedTerminal {
  env: AppChannelEnv;
  // Undefined: neither the environment nor an activation supplies an identity.
  credentialSource?: CredentialSource;
  // The environment identity is used while an activated credential is stored on this computer.
  // A reauthorization then has no effect until both variables are removed.
  activationIgnored: boolean;
}
export const identityOverrideSet = (env: AppChannelEnv) =>
  env.APP_COLLECTOR_NODE_ID !== undefined || env.APP_COLLECTOR_NODE_TOKEN !== undefined;

export async function resolveTerminal(env: AppChannelEnv): Promise<ResolvedTerminal> {
  const id = env.APP_COLLECTOR_NODE_ID;
  const token = env.APP_COLLECTOR_NODE_TOKEN;
  if ((id === undefined) !== (token === undefined))
    throw new AppSetupError("environment_invalid", [
      {
        path: id === undefined ? "APP_COLLECTOR_NODE_ID" : "APP_COLLECTOR_NODE_TOKEN",
        message:
          "Set APP_COLLECTOR_NODE_ID and APP_COLLECTOR_NODE_TOKEN together, or unset both to use the activated credential.",
      },
    ]);
  if (id !== undefined) {
    // The environment identity never borrows the activated API address either. An unreadable
    // credential file does not stop a node that does not use it.
    const stored = await readState(filePath(env)).catch(() => undefined);
    return {
      env,
      credentialSource: "environment",
      activationIgnored: stored?.credential !== undefined,
    };
  }
  const cached = (await readState(filePath(env)))?.credential;
  if (!cached) return { env, activationIgnored: false };
  return {
    env: {
      ...env,
      APP_COLLECTOR_API_URL: env.APP_COLLECTOR_API_URL ?? cached.apiUrl,
      APP_COLLECTOR_NODE_ID: cached.nodeId,
      APP_COLLECTOR_NODE_TOKEN: cached.token,
    },
    credentialSource: "activation",
    activationIgnored: false,
  };
}

export async function activate(
  env: AppChannelEnv,
  apiUrl: string,
  code: string,
  revision: string,
  signal: AbortSignal,
  sleep: Sleep,
  request?: typeof fetch,
  // Replace the stored credential of another terminal (`--switch-terminal`).
  switchTerminal = false,
) {
  if (controlPlaneUrlProblem(apiUrl) || new URL(apiUrl).pathname !== "/")
    throw new AppSetupError("invalid_command", [
      { path: "--api", message: "Specify an http(s) control-plane origin." },
    ]);
  const origin = new URL(apiUrl).origin;
  const path = filePath(env);
  let unlock;
  try {
    unlock = await lockProfile(dirname(path));
  } catch {
    throw storageError();
  }
  try {
    let state = await readState(path);
    if (!state) {
      state = { installationId: randomUUID() };
      await persist(path, state);
    }
    const body = {
      code,
      installationId: state.installationId,
      hostname: hostname().slice(0, 128),
      collectorBuildRevision: revision,
    };
    for (let attempt = 1; ; attempt++) {
      try {
        if (signal.aborted) throw new AppSetupError("activation_unavailable");
        const response = await activateTerminal(
          origin,
          body,
          env.APP_COLLECTOR_HTTP_TIMEOUT_MS,
          signal,
          request,
        );
        // A code of another terminal would replace this computer's identity: answers and reports
        // still pending for the stored terminal are only delivered under that terminal. Nothing
        // is written; the same code can be retried with --switch-terminal while it is valid.
        const previous = state.credential?.nodeId;
        const switched = previous !== undefined && previous !== response.nodeId;
        if (switched && !switchTerminal)
          throw new AppSetupError("activation_terminal_mismatch", [
            {
              path: "code",
              message:
                "This code belongs to a different terminal than the one activated on this computer. Use a reauthorization code of the existing terminal, or rerun with --switch-terminal to replace it; answers still pending for the existing terminal will then not be submitted.",
            },
          ]);
        await persist(path, {
          installationId: state.installationId,
          credential: { apiUrl: origin, nodeId: response.nodeId, token: response.token },
        });
        return {
          name: response.name,
          maxDevices: response.maxDevices,
          serverTime: response.serverTime,
          runtime: response.runtime,
          switched,
        };
      } catch (error) {
        if (!(error instanceof AppControlPlaneError)) throw error;
        // Only the API's own refusal of the code asks for a new one; a 403 from anything in
        // between (a reverse proxy) falls through to the generic message below.
        if (error.status === 403 && error.code === "ACTIVATION_CODE_INVALID")
          throw new AppSetupError("activation_code_invalid", [
            { path: "code", message: "Ask the administrator to generate a new activation code." },
          ]);
        // A 2xx whose body cannot be used is never repeated: every activation the API accepts
        // issues a new token and invalidates the one before it.
        if (error.status !== null && error.status >= 200 && error.status < 300)
          throw new AppSetupError("activation_unavailable", [
            {
              path: "activation",
              message:
                "The API answered in an unexpected format; the collector and API versions may not match. No credential was stored.",
            },
          ]);
        if (error.status === 503 && error.code === "APP_CHANNEL_SCHEMA_NOT_MIGRATED")
          throw new AppSetupError("activation_unavailable", [
            {
              path: "activation",
              message:
                "The API has not been upgraded for terminal activation. Ask the administrator to upgrade it, then retry the activation command.",
            },
          ]);
        if (
          (error.kind !== "unavailable" && error.status !== 429) ||
          attempt >= 3 ||
          signal.aborted
        )
          throw new AppSetupError("activation_unavailable", [
            {
              path: "activation",
              message: "Check the API address and code, then retry the activation command.",
            },
          ]);
        await sleep(error.retryAfterMs ?? 1000 * attempt, signal);
      }
    }
  } finally {
    await unlock();
  }
}
