import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { chromium, firefox, type Browser, type BrowserContext } from "playwright";
import { WEB_PLATFORM_URLS } from "../../apps/collector/src/web-channel/browser.ts";
import { trialPage, TRIAL_QUESTION } from "../../apps/collector/src/web-channel/trial.ts";
import { currentTurn, type TURNS } from "../../apps/collector/src/web-channel/turn.ts";
import { captureAnswer } from "../../apps/collector/src/web-channel/answer-screenshot.ts";

// Synthetic pages only. Every request, including the country check, is intercepted.
const answer = "这是测试回答。";
const link = "https://source.example.org/visit";
const fixtures = {
  doubao: {
    editor: '<div contenteditable="true" class="ProseMirror"></div>',
    user: '<div data-testid="send_message">QUESTION</div>',
    reply: `<div data-testid="receive_message"><div data-testid="message_text_content">${answer}<div data-testid="carousel-item">图片</div></div>
      <div data-plugin-identifier="search_query_result_block">参考 1 篇资料<div>“预约”</div><a href="${link}">预约</a></div>
      <div data-plugin-identifier="search_query_result_block">参考 1 篇资料<a href="${link}/2">入馆</a></div></div>`,
  },
  qwen: {
    editor: '<div contenteditable="true"></div>',
    user: '<div class="message-select-wrapper-question">QUESTION</div>',
    reply: `<div class="message-select-wrapper-answer"><div class="qk-markdown">${answer}<button>建议问题</button></div><button class="reference-wrap" onclick="document.querySelector('aside').hidden=false">1 篇来源</button></div><aside hidden><div class="source-item" data-click-extra='{"url":"${link}","title":"预约"}'></div></aside>`,
  },
  tencent_yuanbao: {
    editor: '<div class="ql-editor" contenteditable="true"></div>',
    user: '<div class="agent-chat__list__item--human">QUESTION</div>',
    reply: `<div class="agent-chat__list__item--ai"><div class="hyc-common-markdown">${answer}<div class="hyc-common-markdown__ref-list">引用</div></div><button aria-label="引用1篇资料作为参考" onclick="document.querySelector('aside').className='t-drawer--open'">资料</button></div>
      <aside><div class="agent-dialogue-references"><div class="agent-dialogue-references__item"><div class="hyc-common-markdown__ref_card" data-url="${link}"><div class="hyc-common-markdown__ref_card-title">预约</div></div></div><div class="agent-dialogue-references__close"><button>关闭</button></div></div></aside>`,
  },
  kimi: {
    editor: '<div class="chat-input-editor" contenteditable="true"></div>',
    user: '<div class="chat-content-item-user"><div class="segment-content-box">QUESTION</div></div>',
    reply: `<div class="chat-content-item-assistant"><div class="segment-assistant"><div class="markdown">${answer}<div class="thinking-container">思考</div></div></div>${`<div class="toolcall-web_search"><button class="toolcall-trigger" aria-expanded="false" onclick="this.nextElementSibling.href='${link}'">1 个网页</button><a class="search-tool-detail-item">预约</a></div>`.repeat(2)}</div>`,
  },
  zhipu_qingyan: {
    editor:
      '<a href="https://unrelated.example.org/help">帮助</a><textarea class="el-textarea__inner"></textarea>',
    user: '<div class="user-message-item__text-content">QUESTION</div>',
    reply: `<div class="assistant-message-item"><div class="part-bubble"><div class="markdown-body">${answer}<button class="markdown-table-copy">复制</button></div></div><div class="source-list-container"><button class="source-list-trigger" onclick="document.querySelector('aside').hidden=false">1 个来源</button></div></div><aside hidden><a href="${link}">预约</a></aside>`,
  },
  ernie: {
    editor: '<textarea class="ci-textarea"></textarea>',
    user: '<div class="conversation-flow-question-container">QUESTION</div>',
    reply: `<div class="conversation-flow-answer-container"><div class="ai-markdown"><div class="cosd-markdown-content">${answer}<div class="ai-agent-process">过程</div></div></div><div class="_reference-item_x" data-long-press-ext-info='{"link":"${link}","linkTitle":"预约"}'></div></div>`,
  },
} satisfies Record<keyof typeof TURNS, { editor: string; user: string; reply: string }>;

type Platform = keyof typeof fixtures;
let browser: Browser;
let context: BrowserContext;
beforeAll(async () => {
  const executablePath = process.env.WEB_TEST_CAMOUFOX;
  browser = executablePath
    ? await firefox.launch({ headless: true, executablePath })
    : await chromium.launch({ headless: true });
});
afterEach(async () => {
  vi.restoreAllMocks();
  vi.useRealTimers();
  await context?.close();
});
afterAll(async () => {
  await browser?.close();
});

async function fixture(
  platform: Platform,
  extra = "",
  country = "CN",
  timezoneId = "Asia/Shanghai",
) {
  const { editor, user, reply } = fixtures[platform];
  context = await browser.newContext({ timezoneId, locale: "zh-CN", serviceWorkers: "block" });
  const unexpected: string[] = [];
  await context.route("**/*", async (route) => {
    const url = route.request().url();
    if (url === "https://ipinfo.io/country")
      return route.fulfill({ contentType: "text/plain", body: country });
    if (url !== WEB_PLATFORM_URLS[platform]) {
      unexpected.push(url);
      return route.abort();
    }
    return route.fulfill({
      contentType: "text/html; charset=utf-8",
      body: `<meta charset=utf-8><style>[contenteditable]{height:40px}</style>${editor}${extra}<output></output><script>
      document.addEventListener('keydown',e=>{if(e.key!=='Enter')return;e.preventDefault();const question=e.target.value??e.target.innerText;
      document.querySelector('output').textContent+='!';document.body.insertAdjacentHTML('beforeend',${JSON.stringify(user + reply)}.replace('QUESTION',question));});
      </script>`,
    });
  });
  const page = await context.newPage();
  page.setDefaultTimeout(1500);
  vi.useFakeTimers({ toFake: ["Date"] });
  vi.spyOn(page, "waitForTimeout").mockImplementation(async (ms) => {
    vi.setSystemTime(Date.now() + ms);
  });
  return { page, unexpected };
}

describe("web node trial without the control plane", () => {
  for (const platform of Object.keys(fixtures) as Platform[]) {
    it(`${platform}: sends only the fixed question once and reads the matching answer and sources`, async () => {
      const { page, unexpected } = await fixture(platform);
      const save = vi.fn();
      const result = await trialPage(page, platform, true, save);
      expect(save).toHaveBeenCalledWith(platform, expect.any(Buffer));
      expect(result).toMatchObject({
        status: "answered",
        screenshot: "saved",
        attempted: true,
        ownership: true,
        chars: answer.length,
        urls: platform === "doubao" ? 2 : 1,
        titledUrls: platform === "doubao" ? 2 : 1,
        partial: false,
        declared: platform === "ernie" ? null : ["doubao", "kimi"].includes(platform) ? 2 : 1,
      });
      if (platform === "doubao") expect(result).toMatchObject({ queryAvailability: "available" });
      expect(await page.locator("output").innerText()).toBe("!");
      expect(JSON.stringify(result)).not.toContain(TRIAL_QUESTION);
      expect(JSON.stringify(result)).not.toContain(link);
      expect(unexpected).toEqual([]);
    }, 15000);
    it(`${platform}: rejects an earlier answer even when the new user text matches`, async () => {
      const { page } = await fixture(
        platform,
        fixtures[platform].reply + fixtures[platform].user.replace("QUESTION", TRIAL_QUESTION),
      );
      await page.goto(WEB_PLATFORM_URLS[platform]);
      expect(await currentTurn(page, platform, TRIAL_QUESTION)).toEqual({ owned: false, text: "" });
    });
  }
  it("DeepSeek: stitches the question and every answer row across a nested scrollport and restores the page", async () => {
    context = await browser.newContext({
      viewport: { width: 600, height: 240 },
      deviceScaleFactor: 2,
    });
    await context.route("**/*", (route) =>
      route.fulfill({
        contentType: "text/html",
        body: `
      <style>body{margin:0} .private{background:red;height:50px} .line{height:111px}</style>
      <div style="height:120px;overflow:auto;transform:translateZ(0)">
        <div class="ds-message">old</div><div class="ds-message private">old answer</div>
        <div class="ds-message" style="width:240px;line-height:50px;background:lime">question<div class="private avatar"></div></div><div class="ds-message">
        <div class="ds-assistant-message-main-content" style="width:400px">
        <div class="private avatar"></div>${Array.from({ length: 11 }, (_, i) => `<div class="line" style="background:rgb(0,${i + 20},123)">line ${i}</div>`).join("")}
        <div class="ds-markdown-cite private">source</div></div></div></div>
        <div class="private" style="position:fixed;inset:0;z-index:99999">account</div>`,
      }),
    );
    const page = await context.newPage();
    await page.goto(WEB_PLATFORM_URLS.deepseek);
    const text = Array.from({ length: 11 }, (_, i) => `line ${i}`).join("\n");
    const before = await page.content();
    const png = await captureAnswer(page, "deepseek", "question", text);
    expect(png).not.toBeNull();
    expect(await page.content()).toEqual(before);
    const detail = await page.evaluate(`(async () => {
      const img = new Image(); img.src = 'data:image/png;base64,${png!.toString("base64")}'; await img.decode();
      const c=document.createElement('canvas'); c.width=img.width;c.height=img.height;
      const ctx=c.getContext('2d');ctx.drawImage(img,0,0);
      const rows=ctx.getImageData(350,62,1,1221).data;
      return [c.width,c.height,Array.from(ctx.getImageData(10,25,1,1).data),Array.from(ctx.getImageData(350,25,1,1).data),
        Array.from(rows).every((n,i)=>n===[0,20+Math.floor(i/444),123,255][i%4])];
    })()`);
    expect(detail).toEqual([400, 50 + 12 + 1221, [255, 255, 255, 255], [0, 255, 0, 255], true]);
    expect(await captureAnswer(page, "deepseek", "other", text)).toBeNull();
    expect(await captureAnswer(page, "deepseek", "question", "old answer")).toBeNull();
    await page.evaluate(
      `document.body.insertAdjacentHTML('beforeend','<div class="ds-message">question</div>')`,
    );
    expect(await captureAnswer(page, "deepseek", "question", text)).toBeNull();
  });
  it("discards a question that changes mid-capture even when the answer stays the same", async () => {
    const { page } = await fixture("qwen");
    await page.goto(WEB_PLATFORM_URLS.qwen);
    await page.setContent(fixtures.qwen.user.replace("QUESTION", "Q") + fixtures.qwen.reply);
    const screenshot = page.screenshot.bind(page);
    vi.spyOn(page, "screenshot").mockImplementationOnce(async (options) => {
      const data = await screenshot(options);
      await page.locator(".message-select-wrapper-question").evaluate((e) => {
        e.textContent = "other";
      });
      return data;
    });
    const skipped = vi.fn();
    expect(await captureAnswer(page, "qwen", "Q", answer, skipped)).toBeNull();
    expect(skipped).toHaveBeenCalledWith("question_mismatch");
    expect(page.screenshot).toHaveBeenCalledTimes(1);
    expect(await page.locator("style").count()).toBe(0);
  });
  it("does not type or send during preflight", async () => {
    const { page } = await fixture("doubao");
    expect(await trialPage(page, "doubao", false)).toEqual({
      status: "preflight_ok",
      attempted: false,
    });
    expect(await page.locator("body").innerText()).toBe("");
  });
  it("isolates multiple body blocks and discards a torn frame without losing the answer", async () => {
    const { page } = await fixture("qwen");
    await page.goto(WEB_PLATFORM_URLS.qwen);
    await page.setContent(`<div class="message-select-wrapper-question" style="width:320px;line-height:24px">Q</div>
      <div class="message-select-wrapper-answer">
        <div class="qk-markdown" style="width:360px;line-height:32px">First part</div>
        <div class="private" style="height:500px">Not the answer</div>
        <div class="qk-markdown" style="width:360px;line-height:28px">Second part</div>
      </div>`);
    const text = "First part\n\nSecond part";
    const image = await captureAnswer(page, "qwen", "Q", text);
    expect(image?.readUInt32BE(16)).toBe(360);
    expect(image?.readUInt32BE(20)).toBe(24 + 12 + 60);
    const screenshot = page.screenshot.bind(page);
    vi.spyOn(page, "screenshot").mockImplementationOnce(async (options) => {
      const data = await screenshot(options);
      await page.evaluate(`document.querySelector('.qk-markdown').textContent = 'changed'`);
      return data;
    });
    const skipped = vi.fn();
    expect(await captureAnswer(page, "qwen", "Q", text, skipped)).toBeNull();
    expect(skipped).toHaveBeenCalledWith("answer_changed");
    expect(page.screenshot).toHaveBeenCalledTimes(1);
    expect(await page.locator(".private").isVisible()).toBe(true);
    expect(await page.locator(".qk-markdown").first().innerText()).toBe("changed");
    expect(await page.locator("style").count()).toBe(0);
  });
  it.each(["a", "pre"])(
    "wraps a long unbroken %s in the original Wenxin body instead of losing the image",
    async (tag) => {
      const { page } = await fixture("ernie");
      await page.goto(WEB_PLATFORM_URLS.ernie);
      const text = "word".repeat(100);
      await page.setContent(`<div class="conversation-flow-question-container" style="width:250px">Q</div>
      <div class="conversation-flow-answer-container"><div class="ai-markdown">
      <div class="cosd-markdown-content" style="width:340px"><${tag}>${text}</${tag}></div></div></div>`);
      const before = await page.content();
      const image = await captureAnswer(page, "ernie", "Q", text);
      expect(image?.readUInt32BE(16)).toBe(340);
      expect(image?.readUInt32BE(20)).toBeGreaterThan(120);
      expect(await page.content()).toBe(before);
    },
  );
  it("restarts a transiently shifting Wenxin frame once, with the same question and answer", async () => {
    const { page } = await fixture("ernie");
    await page.goto(WEB_PLATFORM_URLS.ernie);
    await page.setContent(fixtures.ernie.user.replace("QUESTION", "Q") + fixtures.ernie.reply);
    const screenshot = page.screenshot.bind(page);
    vi.spyOn(page, "screenshot").mockImplementationOnce(async (options) => {
      const data = await screenshot(options);
      await page.locator(".cosd-markdown-content").evaluate((e) => e.classList.add("settled"));
      return data;
    });
    const skipped = vi.fn();
    expect(await captureAnswer(page, "ernie", "Q", answer, skipped)).toBeInstanceOf(Buffer);
    expect(page.screenshot).toHaveBeenCalledTimes(2);
    expect(skipped).not.toHaveBeenCalled();
    expect(await page.locator("style").count()).toBe(0);
  });
  it.each(["question", "answer"])(
    "rejects a persistently blank %s even when the other role paints",
    async (role) => {
      const { page } = await fixture("qwen");
      await page.goto(WEB_PLATFORM_URLS.qwen);
      await page.setContent(
        `<style>${role === "question" ? ".message-select-wrapper-question" : ".qk-markdown"}{opacity:0}</style>` +
          fixtures.qwen.user.replace("QUESTION", "Q") +
          fixtures.qwen.reply,
      );
      const skipped = vi.fn();
      vi.spyOn(page, "screenshot");
      expect(await captureAnswer(page, "qwen", "Q", answer, skipped)).toBeNull();
      expect(skipped).toHaveBeenCalledWith(`blank_${role}`);
      expect(page.screenshot).toHaveBeenCalledTimes(2);
      expect(await page.locator("style").count()).toBe(1);
    },
  );
  it("keeps a valid trial answer if local image storage fails", async () => {
    const { page } = await fixture("doubao");
    const result = await trialPage(page, "doubao", true, () => {
      throw new Error("private location");
    });
    expect(result).toMatchObject({ status: "answered", screenshot: "write_failed" });
    expect(JSON.stringify(result)).not.toContain("private location");
    expect(await page.locator("output").innerText()).toBe("!");
  });
  it.each([
    ["<button>登录</button>", "login_required"],
    ["<div>请完成安全验证</div>", "challenge_required"],
    ['<script>document.querySelector("textarea").value="草稿"</script>', "draft_present"],
    [fixtures.ernie.reply, "existing_conversation"],
  ])("refuses unsafe page %s", async (extra, reason) => {
    const { page } = await fixture("ernie", extra);
    expect(await trialPage(page, "ernie", true)).toEqual({
      status: "blocked",
      attempted: false,
      reason,
    });
    expect(await page.locator("output").innerText()).toBe("");
    if (reason === "draft_present")
      expect(await page.locator("textarea").inputValue()).toBe("草稿");
  });
  it("fails closed on non-CN egress", async () => {
    const { page } = await fixture("kimi", "", "US");
    expect(await trialPage(page, "kimi", true)).toMatchObject({
      attempted: false,
      reason: "egress_unconfirmed",
    });
    expect(page.url()).toBe("about:blank");
  });
  it("stops after one send when verification appears instead of accepting the reply", async () => {
    const { page } = await fixture(
      "qwen",
      '<script>document.addEventListener("keydown",e=>{if(e.key==="Enter")document.body.insertAdjacentHTML("beforeend","<div>安全验证</div>")})</script>',
    );
    expect(await trialPage(page, "qwen", true)).toMatchObject({
      status: "failed",
      attempted: true,
      reason: "challenge_required",
    });
    expect(await page.locator("output").innerText()).toBe("!");
  });
  it("does not send when the composer changes the question", async () => {
    const { page } = await fixture(
      "ernie",
      '<script>document.querySelector("textarea").oninput=e=>e.target.value="不同的内容"</script>',
    );
    expect(await trialPage(page, "ernie", true)).toMatchObject({
      status: "blocked",
      attempted: false,
      reason: "composer_readback_differs",
    });
    expect(await page.locator("output").innerText()).toBe("");
  });
  it("does not accept a stable error message as an answer", async () => {
    const { page } = await fixture(
      "qwen",
      `<script>window.addEventListener('keydown',e=>{if(e.key==='Enter')document.querySelector('.qk-markdown').textContent='网络异常，请稍后重试。'})</script>`,
    );
    expect(await trialPage(page, "qwen", true)).toMatchObject({
      status: "failed",
      attempted: true,
      reason: "answer_invalid",
    });
    expect(await page.locator("output").innerText()).toBe("!");
  });
});
