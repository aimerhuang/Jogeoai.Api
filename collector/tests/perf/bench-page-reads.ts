// Time the collector spends reading a page, on synthetic pages in a real headless Chromium that
// is reached through a local proxy delaying every CDP message. The delay stands in for a slow
// link (adb forward to an emulator, a remote Chrome); 0 measures the bare loopback connection.
// usage: pnpm exec tsx tests/perf/bench-page-reads.ts [delayMsPerDirection=5] [coalesce]
// `coalesce` leaves Nagle's algorithm on in the proxy, as on a hop that does not disable it.
import { createServer, connect, type AddressInfo } from "node:net";
import { performance } from "node:perf_hooks";
import { chromium } from "playwright";
import { KimiAdapter, type KimiPageContract } from "../../apps/collector/src/adapters/kimi.ts";
import {
  contractSchema,
  sites,
  type Lease,
} from "../../apps/collector/src/android-web/contracts.ts";
import { checkPage, readAnswer } from "../../apps/collector/src/android-web/page.ts";
import { fixtureTask } from "../../apps/collector/src/test-fixtures.ts";
import { choosePageReads } from "../../apps/collector/src/concurrent-reads.ts";

const delayMs = Number(process.argv[2] ?? 5);
const coalesce = process.argv[3] === "coalesce";
const listen = (server: ReturnType<typeof createServer>) =>
  new Promise<number>((ok) =>
    server.listen(0, "127.0.0.1", () => ok((server.address() as AddressInfo).port)),
  );
const freePort = async () => {
  const probe = createServer();
  const port = await listen(probe);
  await new Promise((ok) => probe.close(ok));
  return port;
};
const median = (values: number[]) => values.sort((a, b) => a - b)[Math.floor(values.length / 2)]!;
async function timed(runs: number, work: () => Promise<unknown>) {
  const samples: number[] = [];
  for (let run = 0; run < runs; run += 1) {
    const start = performance.now();
    await work();
    samples.push(performance.now() - start);
  }
  return median(samples);
}

const debugPort = await freePort();
const chrome = await chromium.launch({
  headless: true,
  args: [`--remote-debugging-port=${debugPort}`],
});
// Every chunk in either direction is held for `delayMs`; equal timers keep their order.
const proxy = createServer((client) => {
  const upstream = connect(debugPort, "127.0.0.1");
  // With Nagle on, small writes sent close together wait for a delayed ACK (about 40 ms).
  client.setNoDelay(!coalesce);
  upstream.setNoDelay(!coalesce);
  const relay = (from: typeof client, to: typeof client) => {
    from.on("data", (chunk) => setTimeout(() => to.write(chunk), delayMs));
    from.on("close", () => setTimeout(() => to.destroy(), delayMs));
    from.on("error", () => to.destroy());
  };
  relay(client, upstream);
  relay(upstream, client);
});
const browser = await chromium.connectOverCDP(`http://127.0.0.1:${await listen(proxy)}`);
const context = browser.contexts()[0]!;
try {
  // Android Web: the reviewed-marker check of every poll, and one whole read of a finished answer.
  const mobile = contractSchema.parse({
    platformCode: "kimi",
    version: "synthetic-v1",
    reviewedAt: new Date().toISOString(),
    browserVersion: "9",
    selectors: {
      signedIn: ".account",
      login: ".gate",
      challenge: ".challenge",
      rateLimited: ".limit",
      mode: ".mode",
      composer: "textarea",
      send: "button",
      user: ".user",
      assistant: ".assistant",
      body: ".body",
      complete: ".done",
      generating: ".stream",
    },
  });
  const mobilePage = await context.newPage();
  await mobilePage.route("**/*", (route) =>
    route.fulfill({
      contentType: "text/html; charset=utf-8",
      body: "<span class=account>account</span><span class=mode>mode</span><textarea></textarea><button>send</button><div class=user>合成示例</div><div class=assistant><div class=body>独立完整回答</div><span class=done>done</span></div>",
    }),
  );
  await mobilePage.goto(sites.kimi);
  const lease = {
    promptText: "合成示例",
    executionDeadlineAt: new Date(Date.now() + 600_000).toISOString(),
  } as Lease;
  const signal = new AbortController().signal;
  const readOnce = () => readAnswer(mobilePage, mobile, lease, async () => {}, signal);
  const oneByOne = [await timed(40, () => checkPage(mobilePage, mobile)), await timed(3, readOnce)];
  // What the node does after connecting: time the link, then send reads the faster way.
  const logged = console.warn;
  let chosen = "sequential";
  console.warn = (line: string) => {
    chosen = (JSON.parse(line) as { mode: string }).mode;
  };
  await choosePageReads(context, `bench-${delayMs}-${coalesce}`);
  console.warn = logged;
  const asChosen = [await timed(40, () => checkPage(mobilePage, mobile)), await timed(3, readOnce)];
  await mobilePage.close();

  // Desktop Web: one collection of an answer that carries 30 visible citation links.
  const desktop: KimiPageContract = {
    version: 2,
    origin: "https://www.kimi.com",
    samplingMode: "default_conversation",
    reviewedAt: new Date().toISOString(),
    verifiedOnAuthorizedPage: true,
    selectors: {
      authenticated: ".user-info",
      newConversation: ".new-chat-btn",
      composer: ".chat-input-editor",
      conversationActive: ".chat-input-editor-container",
      submit: ".send-button-container button",
      assistantMessage: ".chat-content-item-assistant",
      answerBody:
        ".segment-assistant .toolcall-rollup__part:not(:has(.thinking-container)) .markdown",
      generating: ".segment-assistant.is-generating",
      completed: ".segment-assistant-actions",
      citations: ".segment-assistant a[href]",
      loginRequired: ".login-button",
      regionRestricted: "body:has-text('暂不支持')",
      challengeRequired: "#captcha_container iframe",
      rateLimited: "body:has-text('请求过于频繁')",
    },
  };
  const links = Array.from(
    { length: 30 },
    (_, index) => `<a href="https://example.org/source-${index}">来源 ${index}</a>`,
  ).join(" ");
  const html = `<!doctype html><html><body><div class="user-info">synthetic</div>
<button class="new-chat-btn" onclick="document.querySelector('.chat-content-list').replaceChildren()">new</button>
<div class="chat-content-list"></div>
<div class="chat-input-editor-container"><div class="chat-input-editor" contenteditable="true"></div></div>
<div class="send-button-container"><button onclick="answer()">send</button></div>
<script>function answer(){document.querySelector('.chat-content-list').innerHTML='<div class="chat-content-item-assistant"><div class="segment-assistant"><div class="toolcall-rollup__part"><div class="markdown">Synthetic answer. ${links}</div></div><div class="segment-assistant-actions">done</div></div></div>'}</script>
</body></html>`;
  const collect = await timed(3, async () => {
    const page = await context.newPage();
    await page.route("**/*", (route) =>
      route.fulfill({ contentType: "text/html; charset=utf-8", body: html }),
    );
    const adapter = new KimiAdapter(page, desktop, {
      pollMs: 100,
      stableMs: 500,
      timeoutMs: 20_000,
    });
    const signal = new AbortController().signal;
    if ((await adapter.probe(signal)).status !== "ready") throw new Error("probe");
    const result = await adapter.collect(
      { ...fixtureTask(), platformCode: "kimi" as const },
      signal,
    );
    if (result.citations.length !== 30) throw new Error("citations");
    await page.close();
  });
  console.log(
    `delayMs=${delayMs} coalesce=${coalesce} android: oneByOne checkPage=${oneByOne[0]!.toFixed(1)}ms readAnswer=${oneByOne[1]!.toFixed(0)}ms | chosen=${chosen} checkPage=${asChosen[0]!.toFixed(1)}ms readAnswer=${asChosen[1]!.toFixed(0)}ms | desktopCollect30=${collect.toFixed(0)}ms`,
  );
} finally {
  await browser.close();
  await chrome.close();
  proxy.close();
}
