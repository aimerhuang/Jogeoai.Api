import type { Page } from "playwright";
import { z } from "zod";
import {
  ConsumerWebAdapter,
  pageContractSchema as sharedSchema,
  contractLoader,
} from "./consumer-web.ts";

export const KIMI_URL = "https://www.kimi.com/";

export const kimiPageContractSchema = sharedSchema.extend({
  origin: z.literal("https://www.kimi.com"),
  samplingMode: z.literal("default_conversation"),
});
export type KimiPageContract = z.infer<typeof kimiPageContractSchema>;

export const loadKimiPageContract = contractLoader(kimiPageContractSchema);

export class KimiAdapter extends ConsumerWebAdapter {
  constructor(
    page: Page,
    contract?: KimiPageContract,
    timing?: { pollMs: number; stableMs: number; timeoutMs: number },
  ) {
    super(
      page,
      contract,
      "kimi",
      KIMI_URL,
      ["kimi.com", "www.kimi.com"],
      timing,
      undefined,
      true,
      15_000,
      undefined,
      undefined,
      true,
    );
  }
}
