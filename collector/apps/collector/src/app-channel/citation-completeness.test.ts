import { describe, expect, it } from "vitest";
import { isStorableCitationUrl, prepareAppCitations } from "./citation-completeness.ts";

const citation = (url: string | null, title = "来源") => ({ title, site: null, url });

describe("App citation completeness", () => {
  it("keeps every cited address including duplicates and unreachable destinations", () => {
    const url = "https://unreachable.example/document";
    const cited = Array.from({ length: 18 }, (_, n) => ({
      ...citation(url, `来源${n + 1}`),
      list: "cited",
    }));
    const search = { ...citation(null), list: "search" };
    expect(
      prepareAppCitations(
        [...cited, search],
        [
          { label: "search", status: "read", count: 1, searchResultsOnly: true },
          { label: "cited", status: "read", count: 18 },
        ],
      ),
    ).toEqual(cited);
    expect(prepareAppCitations([...cited.slice(0, 6), citation(null), ...cited.slice(7)])).toEqual([
      ...cited.slice(0, 6),
      ...cited.slice(7),
    ]);
  });

  it.each([
    [4, 3, false],
    [5, 4, true],
    [9, 7, false],
    [9, 8, true],
    [10, 8, true],
    [11, 9, true],
    [19, 15, false],
    [20, 16, true],
    [99, 79, false],
  ] as const)(
    "counts storable links without rounding: %i rows, %i valid",
    (total, valid, accepted) => {
      const rows = Array.from({ length: total }, (_, i) =>
        citation(i < valid ? `https://source.example/${i}` : i === valid ? null : "file:///bad"),
      );
      if (accepted) expect(prepareAppCitations(rows)).toHaveLength(valid);
      else expect(() => prepareAppCitations(rows)).toThrow("citation_incomplete");
    },
  );

  it("counts fallback copies, not invalid addresses or search-only rows, across lists", () => {
    const rows = Array.from({ length: 8 }, () => ({ ...citation("https://a.example"), list: "a" }));
    const copied = "https://b.example";
    const other = { ...citation(null), list: "b", link: { copied, restored: false } };
    const sources = [
      ...rows,
      other,
      { ...citation("http://localhost"), list: "b" },
      { ...citation(null), list: "hits" },
    ];
    const lists = [
      { label: "a", count: 8, status: "read" },
      { label: "b", count: 2, status: "read" },
      { label: "hits", count: 1, status: "read", searchResultsOnly: true },
    ] as const;
    expect(prepareAppCitations(sources, [...lists])).toEqual([
      ...rows,
      { ...citation(copied), list: "b" },
    ]);
    expect(sources).toHaveLength(11);
  });

  it("requires every declared citation list and allows a confirmed empty list", () => {
    expect(() =>
      prepareAppCitations(
        [citation("https://a.example")],
        [
          { label: "cited", status: "read", count: 1 },
          { label: "other", status: "unreadable", count: 0 },
        ],
      ),
    ).toThrow("citation_incomplete");
    expect(() => prepareAppCitations([], undefined, "unreadable")).toThrow("citation_incomplete");
    expect(prepareAppCitations([], undefined, "absent")).toEqual([]);
  });

  it("accepts a URL as the only evidence and requires a link for a site-only or empty row", () => {
    const urlOnly = { title: null, site: null, url: "https://news.example/story" };
    expect(prepareAppCitations([urlOnly])).toEqual([{ ...urlOnly, list: null }]);
    for (const site of ["报社", null]) {
      expect(() => prepareAppCitations([{ ...urlOnly, site, url: null }])).toThrow(
        "citation_incomplete",
      );
    }
  });

  it("rejects a known partial citation list even when every captured row has a URL", () => {
    const source = { ...citation("https://news.example/story"), list: "cited" };
    const cited = { label: "cited", status: "read" as const, count: 1 };
    const search = { ...cited, label: "search", searchResultsOnly: true as const, partial: true };
    expect(prepareAppCitations([source], [cited, search])).toEqual([source]);
    expect(() => prepareAppCitations([source], [{ ...cited, partial: true }, search])).toThrow(
      "citation_incomplete",
    );
    expect(() => prepareAppCitations([source], undefined, "read", true)).toThrow(
      "citation_incomplete",
    );
  });

  it("refuses overflow of either control-plane citation limit instead of truncating a list", () => {
    const url = "https://a.example/a";
    expect(() => prepareAppCitations(Array.from({ length: 101 }, () => citation(url)))).toThrow(
      "citation_incomplete",
    );
    const large = { ...citation(url.padEnd(750, "x"), "标".repeat(512)), site: "站".repeat(255) };
    expect(() => prepareAppCitations(Array(100).fill(large))).toThrow("citation_incomplete");
  });

  it("keeps a genuinely copied public redirect when the restored address is too long", () => {
    const copied = "https://redirect.example/abc";
    const item = {
      ...citation("https://a.example/".padEnd(751, "x")),
      link: { copied, restored: true },
    };
    expect(prepareAppCitations([item])[0]?.url).toBe(copied);
    expect(isStorableCitationUrl(item.url!.slice(0, 750))).toBe(true);
  });

  const login = (target: string) =>
    `https://login.alibaba.com/mini_login.htm?isMobile=true&return_url=${encodeURIComponent(target)}`;
  const jump = `/_____tmd_____/page/login_jump?rand=a&_lgt_=${"x".repeat(655)}&uuid=b`;
  const product = "https://chinese.alibaba.com/product-detail/Example-Item-1234567890123.html";
  const replay = (copied: string) =>
    prepareAppCitations([{ ...citation(copied), link: { copied, restored: false } }]);

  it("recovers an oversized Alibaba product login jump from recorded copy evidence only", () => {
    const copied = login(product + jump);
    expect(replay(copied)).toEqual([{ ...citation(product), list: null }]);
    expect(() => prepareAppCitations([citation(copied)])).toThrow("citation_incomplete");
    const short = login(product + jump.replace("x".repeat(655), "x"));
    expect(replay(short)[0]?.url).toBe(short);
  });

  it.each([
    login(product + jump).replace("login.alibaba.com", "login.alibaba.com.example"),
    login(product + jump) + "&return_url=another",
    login(product.replace("chinese.alibaba.com", "www.alibaba.com.example") + jump),
    login(product.replace("chinese", "user@chinese") + jump),
    login(product.replace("https:", "http:") + jump),
    login(product.replace("product-detail", "other") + jump),
    login(product + jump.replace("login_jump", "other")),
    login(product + jump + "&extra=value"),
    login(product.replace("Example", "x".repeat(750)) + jump),
  ])("does not guess a product URL for an unrecognized or oversized target (%#)", (copied) => {
    expect(() => replay(copied)).toThrow("citation_incomplete");
  });

  it.each([
    null,
    "",
    "https://a.example/".padEnd(751, "x"),
    "https://a.example/" + "鱼".repeat(90),
    "https://127.0.0.1/a",
    "http://svc.internal/a",
    "https://user:pw@a.example/",
    "https://%61.example/x",
    "https://a..example/x",
    "https://" + "a.".repeat(126) + "example/x",
    "https://a。example/x",
    "https://a.example/".padEnd(749, "x") + "|",
    "weixin://article/1",
  ])("rejects addresses the citation store cannot keep (%#)", (url) => {
    expect(isStorableCitationUrl(url)).toBe(false);
    expect(() => prepareAppCitations([citation(url)])).toThrow("citation_incomplete");
  });
});
