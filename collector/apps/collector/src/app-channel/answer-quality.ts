import { AppChannelError } from "./failure.ts";

// A verified question bubble does not guarantee that Doubao answered it. Reject only
// an unsolicited first-party price sheet, not arbitrary short or uncited answers.
export function rejectUnrequestedDoubaoPricing(platform: string, question: string, answer: string) {
  if (platform !== "doubao") return;
  const compact = (value: string) => value.normalize("NFKC").replace(/[\s\u200b]/gu, "");
  const prompt = compact(question);
  if (/豆包|doubao|订阅|会员|续费|AI套餐|AI工具|大模型|生成式AI/iu.test(prompt)) return;

  const text = compact(answer);
  if (
    /^[^\p{L}\p{N}]*豆包(?:App)?(?:订阅|会员|付费套餐)/iu.test(text) &&
    /连续包[月年]|自动续费/u.test(text) &&
    /¥\d|\d元\/(?:月|年)|\d元每[月年]/u.test(text)
  ) {
    // Like a declined answer: the send stands and only the control plane may retry.
    throw new AppChannelError("collection_timeout", "post_send", "doubao_unrequested_pricing");
  }
}
