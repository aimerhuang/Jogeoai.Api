import { performance } from "node:perf_hooks";
import type { BrowserContext, Page } from "playwright";

// Starts independent, side-effect-free reads together. The caller still awaits and judges them
// in its original order, so a later read that fails first never replaces an earlier verdict.
export function together<T extends readonly Promise<unknown>[]>(...reads: T): T {
  for (const read of reads) read.catch(() => {});
  return reads;
}

// Reads that are judged in the given order. On a link that gains from it they are all sent at
// once; otherwise each starts only when it is asked for, exactly as a chain of awaits would.
export function inOrder<T>(sendTogether: boolean, reads: readonly (() => Promise<T>)[]) {
  if (!sendTogether) return [...reads];
  return together(...reads.map((read) => read())).map((read) => () => read);
}

// Whether reads on one DevTools link finish sooner when sent together is a property of the
// link. A hop that passes small writes straight through answers a burst in about one round
// trip. A hop that coalesces them (Nagle with delayed ACK) holds every burst back for tens of
// milliseconds, longer than the same reads take one by one. `adb forward` can be either, so
// the link is timed once per device and process with a browser-level command that touches no
// page.
export type PageReads = "auto" | "sequential" | "together";
const BURST = 4;
const ROUNDS = 3;
// Together must be clearly faster: equal timings keep the one-by-one order.
const GAIN = 0.8;
const measured = new Map<string, boolean>();
const burstContexts = new WeakSet<BrowserContext>();

export const sentTogether = (page: Page) => burstContexts.has(page.context());

const median = (values: number[]) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)]!;
async function elapsed(work: () => Promise<unknown>) {
  const start = performance.now();
  await work();
  return performance.now() - start;
}

export async function choosePageReads(
  context: BrowserContext,
  link: string,
  mode: PageReads = "auto",
): Promise<void> {
  let burst = mode === "auto" ? measured.get(link) : mode === "together";
  if (burst === undefined) {
    try {
      const session = await context.browser()!.newBrowserCDPSession();
      try {
        const probe = () => session.send("Browser.getVersion");
        const oneByOne: number[] = [];
        const atOnce: number[] = [];
        for (let round = 0; round < ROUNDS; round += 1) {
          oneByOne.push(
            await elapsed(async () => {
              for (let read = 0; read < BURST; read += 1) await probe();
            }),
          );
          atOnce.push(
            await elapsed(() => Promise.all(Array.from({ length: BURST }, () => probe()))),
          );
        }
        const sequentialMs = median(oneByOne);
        const togetherMs = median(atOnce);
        burst = togetherMs < sequentialMs * GAIN;
        measured.set(link, burst);
        console.warn(
          JSON.stringify({
            event: "android_web_page_reads",
            link,
            mode: burst ? "together" : "sequential",
            sequentialMs: Math.round(sequentialMs * 10) / 10,
            togetherMs: Math.round(togetherMs * 10) / 10,
          }),
        );
      } finally {
        await session.detach().catch(() => {});
      }
    } catch {
      // A link that cannot be timed keeps the one-by-one order and is timed again next time.
      burst = false;
    }
  }
  if (burst) burstContexts.add(context);
}
