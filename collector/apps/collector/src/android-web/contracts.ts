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
    tenantId: z.uuid(),
    siteId: z.uuid(),
    platformCode: platform,
    contract: z.string().min(1),
  })
  .strict();
export const deviceSchema = z
  .object({
    deviceId: id,
    index: z.int().nonnegative(),
    instanceUuid: z.string().regex(/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/iu),
    browserPackage: z.literal("com.android.browser"),
    bindings: z.array(bindingSchema).min(1),
  })
  .strict();
export const configSchema = z
  .object({
    api: z.url().refine((s) => {
      const u = new URL(s);
      return (
        (u.protocol === "https:" ||
          (u.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(u.hostname))) &&
        !controlPlaneUrlProblem(s) &&
        u.pathname === "/"
      );
    }),
    nodeId: id,
    adb: z.string().min(1),
    ldconsole: z.string().min(1),
    vmRoot: z.string().min(1),
    spool: z.string().min(1),
    diagnosticScreenshots: z.boolean().optional(),
    devices: z.array(deviceSchema).min(1),
  })
  .strict()
  .refine(
    (c) =>
      [
        c.devices.map((d) => d.deviceId),
        c.devices.map((d) => d.index),
        c.devices.map((d) => d.instanceUuid.toLowerCase()),
        c.devices.flatMap((d) => d.bindings.map((b) => b.bindingId.toLowerCase())),
      ].every((keys) => new Set<string | number>(keys).size === keys.length),
    "duplicate device or binding",
  );
export type Config = z.infer<typeof configSchema>;
export type Device = z.infer<typeof deviceSchema>;
export type Binding = z.infer<typeof bindingSchema>;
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
  c: Contract,
  now = Date.now(),
) {
  if (
    task.bindingId !== b.bindingId ||
    task.deviceId !== device.deviceId ||
    task.browserPackage !== device.browserPackage ||
    task.tenantId !== b.tenantId ||
    task.siteId !== b.siteId ||
    task.platformCode !== b.platformCode ||
    task.entryCode !== b.platformCode + ".consumer_web" ||
    task.contractVersion !== c.version ||
    task.promptSha256 !== hash(task.promptText) ||
    Date.parse(task.executionDeadlineAt) <= now ||
    Date.parse(task.leaseUntil) <= now
  )
    throw new Error("lease_mismatch");
}
export function verifyContract(
  c: Contract,
  b: Pick<Binding, "platformCode">,
  version: string,
  now = Date.now(),
) {
  const age = now - Date.parse(c.reviewedAt);
  if (
    c.platformCode !== b.platformCode ||
    c.browserVersion !== version ||
    age < 0 ||
    age > 7 * 86_400_000
  )
    throw new Error("contract_invalid");
}
