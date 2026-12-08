import { describe, expect, it, vi } from "vitest";
import { AppiumDriver, toUiSelector, type AppiumClient } from "./appium-driver.ts";
import { parseHierarchy } from "./hierarchy.ts";

const cls = "android.widget.TextView";
const selector = { className: cls };
const row = (index: number) => ({
  text: `来源${index}`,
  desc: "",
  id: "source",
  bounds: `[0,${index * 10}][40,${index * 10 + 10}]`,
});

function device(otherRows = 0) {
  const rows = Array.from({ length: 1 + otherRows }, (_, index) => row(index));
  const source = vi.fn(
    async () =>
      "<hierarchy>" +
      rows
        .map(
          (r) =>
            `<v class="${cls}" text="${r.text}" content-desc="${r.desc}" resource-id="${r.id}" bounds="${r.bounds}"/>`,
        )
        .join("") +
      "</hierarchy>",
  );
  const find = vi.fn(async (_using: string, query: string) =>
    rows.flatMap((r, i) => {
      const match =
        query === toUiSelector(selector) ||
        query === toUiSelector({ id: r.id }) ||
        query === toUiSelector({ ...selector, id: r.id, text: r.text });
      return match ? [{ ELEMENT: String(i) }] : [];
    }),
  );
  const attribute = vi.fn(async (ref: string, name: string) => {
    const r = rows[Number(ref)]!;
    return (
      { text: r.text, class: cls, "resource-id": r.id, "content-desc": r.desc, bounds: r.bounds }[
        name
      ] ?? null
    );
  });
  const click = vi.fn<(ref: string) => Promise<void>>().mockResolvedValue(undefined);
  const protocol: Pick<
    AppiumClient,
    "findElements" | "getElementAttribute" | "getPageSource" | "elementClick"
  > = {
    findElements: find,
    getElementAttribute: attribute,
    getPageSource: source,
    elementClick: click,
  };
  return {
    driver: new AppiumDriver(protocol as AppiumClient, async () => {}, true),
    rows,
    source,
    find,
    attribute,
    click,
    calls: () => [source, find, attribute, click].reduce((n, spy) => n + spy.mock.calls.length, 0),
  };
}

describe("targeted App reads", () => {
  it("adds at most one command per unrelated same-class row, including validation and click", async () => {
    const cost = async (extra: number) => {
      const d = device(extra);
      const target = (await d.driver.find(selector)).find((el) => el.text === "来源0")!;
      await d.driver.tap(target);
      expect(d.click.mock.calls).toEqual([["0"]]);
      return d.calls();
    };
    expect((await cost(20)) - (await cost(0))).toBeLessThanOrEqual(20);
  });
  it("reads only the bounds of unrelated same-class views on an entirely unlabeled screen", async () => {
    const cost = async (extra: number) => {
      const d = device(extra);
      for (const r of d.rows) {
        r.id = "";
        r.text = "";
      }
      const [target] = await d.driver.find({ ...selector, unlabeled: true });
      await d.driver.tap(target!);
      expect(d.click.mock.calls).toEqual([["0"]]);
      return d.calls();
    };
    expect((await cost(20)) - (await cost(0))).toBe(20);
  });

  it.each(["moved", "changed", "obscured", "duplicated"] as const)(
    "refuses a %s row after discovery, before recording intent or clicking",
    async (change) => {
      const d = device(2);
      const [target] = await d.driver.find(selector);
      const r = d.rows[0]!;
      if (change === "moved") r.bounds = "[0,41][40,51]";
      if (change === "changed") r.text = "其他目标";
      if (change === "obscured") r.desc = "其他描述";
      if (change === "duplicated") d.rows.push({ ...r });
      const intent = vi.fn(async () => {});
      await expect(d.driver.tap(target!, intent)).rejects.toMatchObject({ kind: "stale_element" });
      expect(intent).not.toHaveBeenCalled();
      expect(d.click).not.toHaveBeenCalled();
    },
  );

  it("rechecks a normal native control for unique membership without exporting the screen", async () => {
    const d = device();
    const [target] = await d.driver.findControls({ id: "source" });
    d.rows.push(row(1));
    await expect(d.driver.tap(target!)).rejects.toMatchObject({ kind: "stale_element" });
    expect(d.click).not.toHaveBeenCalled();
    expect(d.source).not.toHaveBeenCalled();
  });

  it("keeps Android's regexp and empty-export fallback authoritative", async () => {
    const d = device();
    d.find.mockResolvedValue([{ ELEMENT: "0" }]);
    d.rows[0]!.text = "５０";
    const pattern = { textMatches: "\\d+" };
    expect((await d.driver.find(pattern))[0]?.text).toBe("５０");
    expect(d.find).toHaveBeenCalledWith("-android uiautomator", toUiSelector(pattern));
    expect(d.source).not.toHaveBeenCalled();
    d.source.mockResolvedValue("<hierarchy/>");
    expect((await d.driver.find(selector))[0]?.text).toBe("５０");
    d.source.mockResolvedValue("malformed");
    expect((await d.driver.find(selector))[0]?.text).toBe("５０");
  });

  it("rebinds a known source row without a hierarchy export and rejects movement before click", async () => {
    const d = device(20);
    const expected = {
      className: cls,
      text: "来源0",
      desc: "",
      resourceId: "source",
      bounds: { left: 0, top: 0, right: 40, bottom: 10 },
    };
    const target = await d.driver.findAt(selector, expected);
    expect(target).toBeDefined();
    expect(d.source).not.toHaveBeenCalled();
    d.rows[0]!.bounds = "[0,42][40,52]";
    await expect(d.driver.tap(target!)).rejects.toMatchObject({ kind: "stale_element" });
    expect(await d.driver.findAt(selector, expected)).toBeUndefined();
    expect(d.click).not.toHaveBeenCalled();
  });
  it("compares quoted and delimited page labels as values on the unique target", async () => {
    const d = device();
    const r = d.rows[0]!;
    Object.assign(r, { text: '引用");new UiSelector()', desc: "合成\\路径", id: "test;tag" });
    const observed = {
      className: cls,
      text: r.text,
      desc: r.desc,
      resourceId: r.id,
      bounds: { left: 0, top: 0, right: 40, bottom: 10 },
    };
    const target = await d.driver.findAt(selector, observed);
    expect(target).toBeDefined();
    await d.driver.tap(target!);
    r.text = "变更";
    await expect(d.driver.tap(target!)).rejects.toMatchObject({ kind: "stale_element" });
    expect(d.click).toHaveBeenCalledTimes(1);
    expect(d.find.mock.calls.every(([, q]) => q === toUiSelector(selector))).toBe(true);
    expect(await d.driver.findAt(selector, { ...observed, className: "" })).toBeUndefined();
    expect(await d.driver.findAt(selector, { ...observed, className: "null" })).toBeUndefined();
  });
  it.each(["snapshot", "fallback"] as const)(
    "revalidates even a lone position-based %s row",
    async (kind) => {
      const d = device();
      const [target] =
        kind === "snapshot"
          ? d.driver.inSnapshot(parseHierarchy(await d.source()), selector, true)
          : await d.driver.find(selector, true);
      d.rows[0]!.bounds = "[1,10][5,15]";
      await expect(d.driver.tap(target!)).rejects.toMatchObject({ kind: "stale_element" });
      expect(d.click).not.toHaveBeenCalled();
    },
  );

  it("groups native guard queries and keeps quoted, escaped or positional rules out of the batch", async () => {
    const d = device();
    const guards = [{ id: "android:id/aerr_close" }, { textContains: "需要验证" }];
    d.find.mockResolvedValue([{ ELEMENT: "0" }]);
    expect(await d.driver.anyPresent(guards)).toBe(true);
    expect(d.find.mock.calls).toEqual([
      ["-android uiautomator", guards.map(toUiSelector).join(";")],
    ]);
    for (const value of ['被引用的"字符', "反斜线\\", '文字");new UiSelector().text("其他']) {
      expect(await d.driver.anyPresent([...guards, { textContains: value }])).toBeUndefined();
    }
    expect(
      await d.driver.anyPresent([{ className: cls, row: { size: 2, at: 0 } }]),
    ).toBeUndefined();
    expect(d.find).toHaveBeenCalledTimes(1);
  });
});
