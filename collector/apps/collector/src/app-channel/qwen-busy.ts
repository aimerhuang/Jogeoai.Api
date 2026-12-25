import type { AppContract } from "./contract.ts";
import { descendants, matchesSelector, type UiNode } from "./hierarchy.ts";

// Different anchors let us identify the newest bubble even when both earlier refusals
// and their copy/regenerate buttons are still visible in the conversation.
export const QWEN_FOLLOW_UPS = ["？？", "？？？"] as const;

export type QwenFollowUp = {
  wait: () => Promise<void>;
  guard: () => void;
  noteSent: (sentAt: string) => void;
};

// Only an exact, operator-reviewed decline is retryable. Never infer a busy response
// from a substring in the answer, an account limit, or a generic timeout.
export function isQwenBusyNotice(text: string | undefined): boolean {
  return !!text?.startsWith("当前访问人数过多");
}

// A freshly sent turn must appear as a message, not as an unsent draft. Once seen,
// its bubble may scroll off the top of a long answer. Old controls alone never suffice.
export class QwenTurn {
  private seen = false;
  constructor(readonly text: string) {}

  replyNodes(root: UiNode, contract: AppContract) {
    const { composer } = contract;
    const nodes = [...descendants(root)].filter((node) => node.packageName === contract.package);
    const anchors = nodes.filter(
      (node) => node.text === this.text && !matchesSelector(node, composer.input),
    );
    if (anchors.length > 1) return undefined;
    const anchor = anchors[0];
    if (anchor) this.seen = true;
    if (!this.seen) return undefined;
    if (anchor) return nodes.slice(nodes.indexOf(anchor) + 1);
    // Scrolling back above our anchor must not expose an old refusal as an answer.
    if (
      nodes.some((node) =>
        contract.completion.notices?.some(
          (notice) => notice.as === "declined" && matchesSelector(node, notice.marker),
        ),
      )
    )
      return undefined;
    return nodes;
  }

  inspect(root: UiNode, contract: AppContract) {
    const { answer, completion } = contract;
    if (answer.method !== "copy") return "waiting";
    const reply = this.replyNodes(root, contract);
    if (!reply) return "waiting";
    const declines = completion.notices?.filter((notice) => notice.as === "declined") ?? [];
    const refusal = reply.find((node) =>
      declines.some(({ marker }) => matchesSelector(node, marker)),
    );
    if (refusal) {
      // A refusal is not the start of a long answer. Require the message again if
      // the notice disappears; unrelated copy controls cannot establish recovery.
      this.seen = false;
      if (!isQwenBusyNotice(refusal.text)) return "declined";
      const busy = declines.some(
        ({ marker }) => marker.text === refusal.text && matchesSelector(refusal, marker),
      );
      const firstText = reply.find((node) => node.text.trim());
      if (!busy || firstText !== refusal) return "declined";
    }
    const actions = reply.filter((node) => matchesSelector(node, completion.marker));
    const copies = reply.filter((node) => matchesSelector(node, answer.copy));
    if (actions.length !== 1 || copies.length !== 1) return "waiting";
    if (refusal && reply.indexOf(refusal) > reply.indexOf(copies[0]!)) return "declined";
    return refusal ? "busy" : "complete";
  }
}
