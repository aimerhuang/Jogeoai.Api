// CPU cost of reading one exported UI hierarchy the way the App adapter does per look at the
// screen: parse, a few selector lookups (one with a text pattern) and the layout signature.
// usage: pnpm exec tsx tests/perf/bench-hierarchy.ts [rounds]
import { performance } from "node:perf_hooks";
import {
  descendants,
  findNodes,
  layoutSignature,
  parseHierarchy,
} from "../../apps/collector/src/app-channel/hierarchy.ts";

// A synthetic export shaped like a chat screen: nested layouts 24 deep around 40 message rows,
// each holding a few text views. No real App content.
function syntheticExport(rows: number, depth: number): string {
  const view = (cls: string, attrs: string, inner = "") =>
    // The attribute set UiAutomator2 writes for every view.
    `<${cls} index="0" package="com.example.synthetic" class="${cls}" ${attrs} checkable="false" checked="false" enabled="true" focusable="false" focused="false" long-clickable="false" password="false" scrollable="false" selected="false" bounds="[0,0][1080,2400]" displayed="true">${inner}</${cls}>`;
  let body = "";
  for (let row = 0; row < rows; row += 1) {
    let cell = "";
    for (let part = 0; part < 6; part += 1)
      cell += view(
        "android.widget.TextView",
        `resource-id="com.example.synthetic:id/text_${part}" text="合成测试 第 ${row} 行 第 ${part} 段 &amp; 使用 ${row} 个工具" content-desc="" clickable="${part % 2 === 0}"`,
      );
    body += view(
      "android.view.ViewGroup",
      `resource-id="" text="" content-desc="" clickable="true"`,
      cell,
    );
  }
  for (let level = 0; level < depth; level += 1)
    body = view(
      "android.widget.FrameLayout",
      `resource-id="" text="" content-desc="" clickable="false"`,
      body,
    );
  return `<?xml version='1.0' encoding='UTF-8' standalone='yes' ?><hierarchy rotation="0">${body}</hierarchy>`;
}

const rounds = Number(process.argv[2] ?? 300);
const xml = syntheticExport(40, 24);
const root = parseHierarchy(xml);
const nodes = [...descendants(root)].length;
const selectors = [
  { id: "com.example.synthetic:id/text_3" },
  { textMatches: "合成测试 第 [0-9]+ 行 第 2 段.*" },
  { className: "android.widget.TextView", textContains: "第 7 行" },
  { descMatches: "使用 [0-9]+ 个工具.*" },
] as const;

function measure(label: string, work: () => unknown) {
  for (let warm = 0; warm < 30; warm += 1) work();
  const start = performance.now();
  for (let round = 0; round < rounds; round += 1) work();
  const each = (performance.now() - start) / rounds;
  console.log(`${label.padEnd(34)} ${each.toFixed(3)} ms`);
  return each;
}

console.log(`nodes=${nodes} xmlBytes=${Buffer.byteLength(xml)} rounds=${rounds}`);
measure("parseHierarchy", () => parseHierarchy(xml));
measure("findNodes x4 (2 with patterns)", () =>
  selectors.map((selector) => findNodes(root, selector).length),
);
measure("layoutSignature", () => layoutSignature(root).length);
measure("one look (parse + 4 finds + sig)", () => {
  const tree = parseHierarchy(xml);
  for (const selector of selectors) findNodes(tree, selector);
  return layoutSignature(tree).length;
});
