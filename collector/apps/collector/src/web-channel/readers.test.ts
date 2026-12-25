import { chromium, type Browser, type Page } from "playwright";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { createWebHumanizer } from "./humanize.ts";
import { WEB_READERS } from "./readers.ts";

describe("web answer readers", () => {
  let browser: Browser;
  let page: Page;
  const humanizer = () => createWebHumanizer({ mode: "off" });

  beforeAll(async () => {
    browser = await chromium.launch({ headless: true });
  });

  beforeEach(async () => {
    page = await browser.newPage();
  });

  afterAll(async () => {
    await browser.close();
  });

  it.each([
    [
      "deepseek",
      '<div class="ds-message">合成问题</div><div class="ds-message"><div class="ds-assistant-message-main-content">BODY</div><span>搜索到 12 个网页</span></div>',
      "thinking-container",
    ],
    [
      "kimi",
      '<div class="chat-content-item-user"><div class="segment-content-box">合成问题</div></div><div class="chat-content-item-assistant"><div class="segment-assistant"><div class="markdown">BODY</div></div><div class="toolcall-web_search"><button class="toolcall-trigger" aria-expanded="false">12 个网页</button></div></div>',
      "toolcall-container",
    ],
    [
      "qwen",
      '<div class="message-select-wrapper-question">合成问题</div><div class="message-select-wrapper-answer"><div class="qk-markdown">BODY</div><button class="reference-wrap">12 篇来源</button></div>',
      "source-item",
    ],
    [
      "tencent_yuanbao",
      '<div class="agent-chat__list__item--human">合成问题</div><div class="agent-chat__list__item--ai"><div class="hyc-common-markdown">BODY</div><button aria-label="引用12篇资料作为参考">资料</button></div>',
      "hyc-common-markdown__ref-list",
    ],
    [
      "ernie",
      '<div class="conversation-flow-question-container">合成问题</div><div class="conversation-flow-answer-container"><div class="ai-markdown"><div class="cosd-markdown-content">BODY</div></div></div>',
      "ai-agent-process",
    ],
    [
      "zhipu_qingyan",
      '<div class="user-message-item__text-content">合成问题</div><div class="assistant-message-item"><div class="part-bubble"><div class="markdown-body">BODY</div></div><div class="source-list-container"><button class="source-list-trigger">12 个来源</button></div></div>',
      "source-list-container",
    ],
  ] as const)(
    "%s: reads one answer link, not other content or an external panel",
    async (platform, html, excluded) => {
      const body = `合成回答 <a href="https://source.example/body">来源</a>
      <a href="#detail">详情</a><a href="/menu">导航</a>
      <div class="${excluded}"><a href="https://other.example/extra">非正文</a></div>`;
      await page.setContent(`<base href="https://chat.example/"><a href="https://other.example/help">帮助</a>
      ${html.replace("BODY", body)}<script>document.addEventListener('click',()=>document.body.dataset.clicked='yes');</script>`);
      const result = await WEB_READERS[platform](page, "合成问题", humanizer(), false);
      expect(result.ownership).toBe(true);
      expect(result.citations).toMatchObject([
        { list: "inline", url: "https://source.example/body" },
      ]);
      expect(await page.locator("body").getAttribute("data-clicked")).toBeNull();
    },
  );

  it("keeps Doubao answer structure as Markdown", async () => {
    await page.setContent(`
      <div data-testid="send_message">合成问题</div>
      <div data-testid="receive_message">
        <div data-testid="message_text_content">
          <h2>推荐结论</h2>
          <p>正文<strong>重点</strong></p>
          <ol><li>第一项</li><li>第二项</li></ol>
        </div>
      </div>
    `);

    const result = await WEB_READERS.doubao(page, "合成问题", humanizer());

    expect(result.answerText).toBe("## 推荐结论\n\n正文**重点**\n\n1. 第一项\n2. 第二项");
  });

  it("reads Doubao copyable citations without requesting their destinations or counting unrelated cards", async () => {
    const requests: string[] = [];
    await page.route("**/*", (route) => {
      requests.push(route.request().url());
      return route.abort();
    });
    await page.setContent(`
      <div data-testid="receive_message"><div data-testid="message_text_content">
        <span data-message-reference data-copy-href="https://old.example/">旧</span>
      </div></div>
      <div data-testid="send_message">合成问题</div><div data-testid="receive_message">
      <div data-testid="message_text_content">
        <span data-message-reference data-copy-href=" https://ref.example/404 " data-copy-label="正文来源">1</span>
        <a href="https://ref.example/404">同一来源</a>
        <a href="https://ref.example/2">普通链接</a>
        <span data-copy-href="https://other.example/">其他</span>
        <span data-message-reference data-copy-href="javascript:void(0)">按钮</span>
        <div data-testid="carousel-item"><span data-message-reference data-copy-href="https://card.example/">卡片</span></div>
        <div data-plugin-identifier="search_query_result_block">
          <div data-copy-ignore style="cursor:pointer" onclick="this.nextElementSibling.innerHTML='<a href=&quot;https://ref.example/3&quot;>面板</a>'">参考 27 篇资料</div>
          <div></div>
        </div>
      </div></div>`);
    const result = await WEB_READERS.doubao(page, "合成问题", humanizer());
    expect(result).toMatchObject({
      declaredSources: 27,
      sourceClicks: 1,
      panelRows: 1,
      inlineMarkers: 2,
      citations: [
        { list: "inline", title: "正文来源", url: "https://ref.example/404" },
        { list: "inline", url: "https://ref.example/2" },
        { list: "search_results", url: "https://ref.example/3" },
      ],
    });
    expect(requests).toEqual([]);
  });

  it("collects each Doubao group before the next one collapses it, including delayed rows and previews", async () => {
    await page.setContent(`
      <a href="https://nav.example/">导航</a>
      <div data-testid="send_message">合成问题</div>
      <div data-testid="receive_message"><div data-testid="message_text_content">合成答案</div>
        <div data-plugin-identifier="search_query_result_block" id="first">
          <button data-copy-ignore aria-expanded="false" onclick="this.setAttribute('aria-expanded','true');setTimeout(()=>document.getElementById('later').hidden=false,450)">参考 2 篇资料</button>
          <div>“合成词”</div><a href="https://ref.example/1">预览</a>
          <div id="later" hidden></div>
        </div>
        <div data-plugin-identifier="search_query_result_block">参考 2 篇资料
          <a href="https://ref.example/2">重复来源</a>
          <button onclick="document.getElementById('first').replaceChildren();this.outerHTML='<a href=&quot;https://ref.example/3&quot;>第三条</a>'">展开更多</button>
        </div>
      </div>
      <script>document.querySelector('#first button').addEventListener('click',()=>setTimeout(()=>{
        document.querySelector('#later').innerHTML='<a href="https://ref.example/2">第二条</a>';
      },500))</script>`);
    const result = await WEB_READERS.doubao(page, "合成问题", humanizer());
    expect(result).toMatchObject({
      declaredSources: 4,
      panelRows: 4,
      searchRead: 3,
      searchQueries: ["合成词"],
      ownership: true,
    });
    expect(result.citations.map((row) => row.url)).toEqual(
      [1, 2, 3].map((i) => `https://ref.example/${i}`),
    );
  });

  it("opens a stalled Doubao preview once when there is no expanded state", async () => {
    await page.setContent(`<div data-testid="send_message">合成问题</div><div data-testid="receive_message">
      <div data-testid="message_text_content">合成答案</div>
      <div data-plugin-identifier="search_query_result_block"><button data-copy-ignore onclick="this.nextElementSibling.href='https://ref.example/2';this.disabled=true">参考 2 篇资料</button><a href="https://ref.example/1">预览</a></div></div>`);
    const result = await WEB_READERS.doubao(page, "合成问题", humanizer());
    expect(result.citations.map((row) => row.url)).toEqual([
      "https://ref.example/1",
      "https://ref.example/2",
    ]);
  });

  it("keeps earlier virtual Doubao rows without inflating counts across snapshots", async () => {
    await page.setContent(`
      <div data-testid="receive_message"><div data-plugin-identifier="search_query_result_block"><a href="https://other.example/">旧</a></div></div>
      <div data-testid="send_message">合成问题</div><div data-testid="receive_message">
      <div data-testid="message_text_content">合成答案</div>
      <div data-plugin-identifier="search_query_result_block">参考 3 篇资料
        <div style="height:40px;overflow-y:auto" onscroll="this.querySelector('a').href='https://ref.example/3'">
          <div style="height:160px"><a href="https://ref.example/1">甲</a><a href="https://ref.example/2">乙</a></div>
        </div>
      </div></div>`);
    const result = await WEB_READERS.doubao(page, "合成问题", humanizer());
    expect(result).toMatchObject({ declaredSources: 3, panelRows: 3, searchRead: 3 });
    expect(result.citations.map((row) => row.url)).toEqual(
      [1, 2, 3].map((i) => `https://ref.example/${i}`),
    );
  });

  it("does not turn a permanently incomplete Doubao preview into a complete list", async () => {
    await page.setContent(`<div data-testid="send_message">合成问题</div><div data-testid="receive_message">
      <div data-testid="message_text_content">合成答案</div>
      <div data-plugin-identifier="search_query_result_block">参考 52 篇资料<a href="https://ref.example/1">甲</a></div></div>`);
    expect(await WEB_READERS.doubao(page, "合成问题", humanizer())).toMatchObject({
      declaredSources: 52,
      panelRows: 1,
      searchRead: 1,
    });
  });

  it("keeps Yuanbao answer structure as Markdown", async () => {
    await page.setContent(`
      <div class="agent-chat__list__item--human">合成问题</div>
      <div class="agent-chat__list__item--ai">
        <div class="hyc-common-markdown">
          <h3>答案</h3>
          <p><em>说明</em></p>
          <ul><li>要点</li></ul>
        </div>
      </div>
    `);

    const result = await WEB_READERS.tencent_yuanbao(page, "合成问题", humanizer());

    expect(result.answerText).toBe("### 答案\n\n*说明*\n\n- 要点");
  });

  it("counts repeated Zhipu panel rows without counting navigation or discarding inline URLs", async () => {
    await page.setContent(`
      <a href="https://other.example/nav">Navigation</a>
      <div class="user-message-item__text-content">合成问题</div>
      <div class="assistant-message-item">
        <div class="part-bubble"><div class="markdown-body">
          <p>正文 <a href="https://source.example/a">来源</a></p>
        </div></div>
        <div class="source-list-container"><button class="source-list-trigger"
          onclick="document.querySelector('aside').hidden=false">2 个来源</button></div>
      </div>
      <aside hidden>
        <a href="https://source.example/a">First</a>
        <a href="https://source.example/a">Second</a>
        <a href="https://chatglm.cn/menu">Menu</a>
      </aside>
    `);
    const result = await WEB_READERS.zhipu_qingyan(page, "合成问题", humanizer());
    expect(result).toMatchObject({ panelRows: 2, searchRead: 1, inlineMarkers: 1 });
    expect(result.citations.map((c) => c.url)).toEqual([
      "https://source.example/a",
      "https://source.example/a",
    ]);
  });

  it("removes Zhipu source URLs from the answer but keeps them as citations", async () => {
    await page.setContent(`
      <div class="user-message-item__text-content">合成问题</div>
      <div class="assistant-message-item">
        <div class="part-bubble"><div class="markdown-body">
          <p>推荐来自 <a href="https://www.srodcn.com/a">www.srodcn.com</a> 的产品。</p>
        </div></div>
      </div>
    `);

    const result = await WEB_READERS.zhipu_qingyan(page, "合成问题", humanizer());

    expect(result.answerText).toBe("推荐来自 的产品。");
    expect(result.answerText).not.toContain("srodcn.com");
    expect(result.citations).toEqual([
      {
        title: "www.srodcn.com",
        site: "www.srodcn.com",
        url: "https://www.srodcn.com/a",
        list: "inline",
      },
    ]);
  });
});
