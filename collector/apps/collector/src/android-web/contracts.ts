import { createHash } from "node:crypto";
import { z } from "zod";
import { controlPlaneUrlProblem } from "../app-channel/control-plane.ts";
import { DOUBAO_URL } from "../adapters/doubao.ts";
import { ERNIE_URL } from "../adapters/ernie.ts";
import { KIMI_URL } from "../adapters/kimi.ts";
import { QWEN_URL } from "../adapters/qwen.ts";
import { DEEPSEEK_URL } from "../adapters/deepseek.ts";
import { QINGYAN_URL } from "../adapters/qingyan.ts";
import { YUANBAO_URL } from "../adapters/yuanbao.ts";

export const sites = {
  doubao: DOUBAO_URL,
  ernie: ERNIE_URL,
  kimi: KIMI_URL,
  qwen: QWEN_URL,
  deepseek: DEEPSEEK_URL,
  zhipu_qingyan: QINGYAN_URL,
  tencent_yuanbao: YUANBAO_URL,
} as const;
const platform = z.enum(sitesKeys());
function sitesKeys(): [keyof typeof sites, ...(keyof typeof sites)[]] {
  return Object.keys(sites) as [keyof typeof sites, ...(keyof typeof sites)[]];
}
const id = z.string().regex(/^[A-Za-z0-9_.-]{1,128}$/u);
export const bindingSchema = z
  .object({
    bindingId: z.uuid(),
    // Left out by a binding all brands share; one that has them takes only that brand's tasks.
    tenantId: z.uuid().optional(),
    siteId: z.uuid().optional(),
    platformCode: platform,
    contract: z.string().min(1),
  })
  .strict();
// The web protocol this collector speaks: 2 declares each device's sites in the heartbeat and
// reads shared bindings and the `page_unreadable` probe state.
export const WEB_PROTOCOL = 2;
// An account label names one real account of a platform. Two devices signed in to the same account
// carry the same label and share its quota. `auto:` is reserved for the label the control plane
// gives a device that declares none.
export const accountLabelSchema = z
  .string()
  .trim()
  .min(1)
  .max(128)
  .refine((s) => !/\p{Cc}/u.test(s), "an account label has no control characters")
  .refine(
    (s) => !s.toLowerCase().startsWith("auto:"),
    "the prefix auto: is reserved for labels the control plane assigns",
  );
export const siteDeclarationSchema = z
  .object({ platform, accountLabel: accountLabelSchema.optional() })
  .strict();
export type SiteDeclaration = z.infer<typeof siteDeclarationSchema>;
export const deviceSchema = z
  .object({
    deviceId: id,
    index: z.int().nonnegative(),
    instanceUuid: z.string().regex(/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/iu),
    browserPackage: z.literal("com.android.browser"),
    // Left out: the node takes this device's bindings from the control plane.
    bindings: z.array(bindingSchema).min(1).optional(),
    // The sites this device declares in its heartbeat, each with the account it is signed in to.
    // Left out: the platforms of `bindings`, or else every reviewed contract in `contractDir`.
    sites: z
      .array(siteDeclarationSchema)
      .max(16)
      .refine(
        (list) => new Set(list.map((site) => site.platform)).size === list.length,
        "a platform is declared once per device",
      )
      .optional(),
  })
  .strict();
// A control plane a node may talk to: HTTPS, or HTTP on this computer.
export const apiOrigin = z.url().refine((s) => {
  // The refinement also runs on a value that is not a URL at all.
  if (!URL.canParse(s)) return false;
  const u = new URL(s);
  return (
    (u.protocol === "https:" ||
      (u.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(u.hostname))) &&
    !controlPlaneUrlProblem(s) &&
    u.pathname === "/"
  );
});
// Service readiness expires at five minutes, or three probe intervals once those are longer. The
// control plane's `webProbeIntervalSeconds` replaces this local value as soon as it arrives.
export const DEFAULT_PROBE_INTERVAL_SECONDS = 120;
export const configSchema = z
  .object({
    // Both left out: the identity stored by `collector:android-web:activate` is used.
    api: apiOrigin.optional(),
    nodeId: id.optional(),
    // Reviewed contracts as <platformCode>.json, for devices that declare no bindings.
    contractDir: z.string().min(1).optional(),
    adb: z.string().min(1),
    ldconsole: z.string().min(1),
    vmRoot: z.string().min(1),
    spool: z.string().min(1),
    diagnosticScreenshots: z.boolean().optional(),
    // How page reads are sent over the forwarded DevTools link. Default "auto": timed once per
    // device, then together or one by one, whichever that link answers sooner.
    pageReads: z.enum(["auto", "sequential", "together"]).optional(),
    // Pause after each binding before the next one of the same device is looked at.
    bindingIntervalMs: z.int().min(500).max(60_000).optional(),
    idleLeaseFirst: z.boolean().default(false),
    periodicProbes: z.boolean().default(false),
    pacedIdlePolling: z.boolean().default(false),
    cacheIdleIdentity: z.boolean().default(false),
    probeIntervalSeconds: z.int().min(1).max(300).default(DEFAULT_PROBE_INTERVAL_SECONDS),
    devices: z.array(deviceSchema).min(1),
  })
  .strict()
  .refine(
    (c) =>
      [
        c.devices.map((d) => d.deviceId),
        c.devices.map((d) => d.index),
        c.devices.map((d) => d.instanceUuid.toLowerCase()),
        c.devices.flatMap((d) => (d.bindings ?? []).map((b) => b.bindingId.toLowerCase())),
      ].every((keys) => new Set<string | number>(keys).size === keys.length),
    "duplicate device or binding",
  )
  .refine(
    (c) => c.contractDir !== undefined || c.devices.every((d) => d.bindings),
    "contractDir is required by a device without bindings",
  );
// The on-disk file can omit settings that acquire defaults during parsing.
export type ConfigFile = z.input<typeof configSchema>;
// `enabled` is known only for a binding read from the control plane.
export type Binding = z.infer<typeof bindingSchema> & { enabled?: boolean };
// `synced`: no bindings were declared, the node keeps them in step with the control plane.
export type Device = Omit<z.infer<typeof deviceSchema>, "bindings"> & {
  bindings: Binding[];
  synced?: boolean;
};
// The configuration a node runs with: the file plus the identity it was started under.
export type Config = Omit<ConfigFile, "api" | "nodeId" | "devices"> & {
  api: string;
  nodeId: string;
  devices: Device[];
};
export const resolveConfig = (
  file: ConfigFile,
  identity: Pick<Config, "api" | "nodeId">,
): Config => ({
  ...file,
  api: identity.api,
  nodeId: identity.nodeId,
  devices: file.devices.map((d) => ({
    ...d,
    bindings: d.bindings ?? [],
    synced: d.bindings === undefined,
  })),
});
// Every web binding the control plane holds for this node, paused ones included. A binding all
// brands share has no tenant and brand. `runtime`: the current heartbeat and probe intervals.
export const nodeBindingsSchema = z.object({
  runtime: z.unknown().optional(),
  bindings: z.array(
    z.object({
      bindingId: z.uuid(),
      tenantId: z.uuid().optional(),
      siteId: z.uuid().optional(),
      deviceId: z.string(),
      platformCode: z.string(),
      enabled: z.boolean(),
    }),
  ),
});
export type NodeBinding = z.infer<typeof nodeBindingsSchema>["bindings"][number];
const selector = z.string().min(1).max(500);
export const contractSchema = z
  .object({
    platformCode: platform,
    version: id,
    reviewedAt: z.iso.datetime({ offset: true }),
    browserVersion: id,
    composerKind: z.enum(["plain", "slate"]).optional(),
    answerWaitSeconds: z.int().positive().max(3600).optional(),
    scrollAnswer: z.boolean().optional(),
    selectors: z
      .object({
        signedIn: selector,
        login: selector,
        challenge: selector,
        rateLimited: selector,
        mode: selector,
        newChat: selector.optional(),
        composer: selector,
        send: selector,
        user: selector,
        assistant: selector,
        body: selector,
        complete: selector,
        expandAnswer: selector.optional(),
        generating: selector,
        sourcesToggle: selector.optional(),
        sourceRows: selector.optional(),
        sourceAnchor: selector.optional(),
        sourceTitle: selector.optional(),
        sourceCount: selector.optional(),
        sourceCountAttribute: z.literal("aria-label").optional(),
        sourceUrlAttribute: z.enum(["data-copy-href", "data-url"]).optional(),
        emptySources: selector.optional(),
        sourceContainer: selector.optional(),
        searchQueries: selector.optional(),
      })
      .strict(),
  })
  .strict();
export type Contract = z.infer<typeof contractSchema>;
const stamp = z.iso.datetime({ offset: true });
export const leaseSchema = z.object({
  taskId: z.uuid(),
  checkId: z.uuid(),
  runId: z.uuid(),
  tenantId: z.uuid(),
  siteId: z.uuid(),
  promptId: z.uuid(),
  promptVersionId: z.uuid().nullish(),
  promptText: z.string().min(1),
  promptSha256: z.string().regex(/^[0-9a-f]{64}$/u),
  platformCode: platform,
  entryCode: z.string(),
  bindingId: z.uuid(),
  deviceId: id,
  browserPackage: z.string(),
  contractVersion: id,
  leaseVersion: z.int().positive(),
  leaseUntil: stamp,
  queueDeadlineAt: stamp,
  executionDeadlineAt: stamp,
  recoveryOnly: z.boolean(),
});
export type Lease = z.infer<typeof leaseSchema>;
export const hash = (value: string) => createHash("sha256").update(value, "utf8").digest("hex");
export function verifyLease(
  task: Lease,
  device: Device,
  b: Binding,
  c: Pick<Contract, "version">,
  now = Date.now(),
) {
  if (
    task.bindingId !== b.bindingId ||
    task.deviceId !== device.deviceId ||
    task.browserPackage !== device.browserPackage ||
    // A shared binding takes every brand's tasks; one with an original brand only that brand's.
    (b.tenantId !== undefined && task.tenantId !== b.tenantId) ||
    (b.siteId !== undefined && task.siteId !== b.siteId) ||
    task.platformCode !== b.platformCode ||
    task.entryCode !== b.platformCode + ".consumer_web" ||
    task.contractVersion !== c.version ||
    task.promptSha256 !== hash(task.promptText) ||
    Date.parse(task.executionDeadlineAt) <= now ||
    Date.parse(task.leaseUntil) <= now
  )
    throw new Error("lease_mismatch");
}
// A review does not expire with time: a browser update is caught by the version check and a
// changed page by the contract's page checks. Only a review dated in the future is refused.
export function verifyContract(
  c: Contract,
  b: Pick<Binding, "platformCode">,
  version: string,
  now = Date.now(),
) {
  if (
    c.platformCode !== b.platformCode ||
    c.browserVersion !== version ||
    Date.parse(c.reviewedAt) > now
  )
    throw new Error("contract_invalid");
}
