import type { loadSessionConfig } from "@aivc/config";
import type { Page } from "playwright";
import type { ConsumerWebAdapter } from "./consumer-web.ts";
import { DOUBAO_URL, DoubaoAdapter, loadPageContract } from "./doubao.ts";
import { ERNIE_URL, ErnieAdapter, loadErniePageContract } from "./ernie.ts";
import { QINGYAN_URL, QingyanAdapter, loadQingyanPageContract } from "./qingyan.ts";
import { QWEN_URL, QwenAdapter, loadQwenPageContract } from "./qwen.ts";
import { KIMI_URL, KimiAdapter, loadKimiPageContract } from "./kimi.ts";
import { DEEPSEEK_URL, DeepSeekAdapter, loadDeepSeekPageContract } from "./deepseek.ts";
import { YUANBAO_URL, YuanbaoAdapter, loadYuanbaoPageContract } from "./yuanbao.ts";
import { CHATGPT_URL, ChatGptAdapter, loadChatGptPageContract } from "./chatgpt.ts";
import { GEMINI_URL, GeminiAdapter, loadGeminiPageContract } from "./gemini.ts";

type SessionConfig = ReturnType<typeof loadSessionConfig>;
type ContractPath = Extract<keyof SessionConfig, `${string}_PAGE_CONTRACT_PATH`>;
// One real platform: its entry URL, and its adapter built from the reviewed page contract.
const platform = <C>(
  url: string,
  Adapter: new (page: Page, contract?: C) => ConsumerWebAdapter,
  load: (path: string | undefined) => Promise<C | undefined>,
  path: ContractPath,
) => ({
  url,
  create: async (page: Page, config: SessionConfig) => new Adapter(page, await load(config[path])),
});
const platforms = {
  doubao: platform(DOUBAO_URL, DoubaoAdapter, loadPageContract, "DOUBAO_PAGE_CONTRACT_PATH"),
  ernie: platform(ERNIE_URL, ErnieAdapter, loadErniePageContract, "ERNIE_PAGE_CONTRACT_PATH"),
  zhipu_qingyan: platform(
    QINGYAN_URL,
    QingyanAdapter,
    loadQingyanPageContract,
    "QINGYAN_PAGE_CONTRACT_PATH",
  ),
  qwen: platform(QWEN_URL, QwenAdapter, loadQwenPageContract, "QWEN_PAGE_CONTRACT_PATH"),
  kimi: platform(KIMI_URL, KimiAdapter, loadKimiPageContract, "KIMI_PAGE_CONTRACT_PATH"),
  deepseek: platform(
    DEEPSEEK_URL,
    DeepSeekAdapter,
    loadDeepSeekPageContract,
    "DEEPSEEK_PAGE_CONTRACT_PATH",
  ),
  tencent_yuanbao: platform(
    YUANBAO_URL,
    YuanbaoAdapter,
    loadYuanbaoPageContract,
    "YUANBAO_PAGE_CONTRACT_PATH",
  ),
  chatgpt: platform(
    CHATGPT_URL,
    ChatGptAdapter,
    loadChatGptPageContract,
    "CHATGPT_PAGE_CONTRACT_PATH",
  ),
  gemini: platform(GEMINI_URL, GeminiAdapter, loadGeminiPageContract, "GEMINI_PAGE_CONTRACT_PATH"),
} satisfies Record<SessionConfig["COLLECTOR_SUPPORTED_PLATFORMS"], unknown>;

function selected(config: SessionConfig) {
  const found: (typeof platforms)[keyof typeof platforms] | undefined =
    platforms[config.COLLECTOR_SUPPORTED_PLATFORMS];
  if (!found) throw new Error("unsupported_real_platform");
  return found;
}
export function realPlatformUrl(config: SessionConfig): string {
  return selected(config).url;
}
export async function createRealAdapter(page: Page, config: SessionConfig) {
  return selected(config).create(page, config);
}
