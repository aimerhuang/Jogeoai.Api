import { z } from "zod";
import type { ExternalTabObservation } from "./driver.ts";
import { descendants, parseHierarchy, type UiNode } from "./hierarchy.ts";
import { type Sleep } from "./time.ts";

// mobile:getContexts does the socket discovery and reads /json/list on the Appium host.
// The guest need not connect to a Windows loopback CDP port or enter a web context.
const mapping = z.object({
  proc: z.string().regex(/^@webview_devtools_remote_[1-9]\d*$/u),
  webviewName: z.string(),
  info: z.object({ "Android-Package": z.string() }),
  pages: z.array(
    z.object({
      type: z.string(),
      id: z.string().min(1),
      url: z.string(),
      title: z.string(),
      description: z.string(),
    }),
  ),
});
const visibility = z.object({ attached: z.boolean(), visible: z.boolean() });
interface BrowserCommands {
  contexts(): Promise<unknown>;
  foreground(): Promise<string | null>;
  hierarchy(): Promise<string>;
  addressField(requireFocus: boolean): Promise<string | undefined>;
  leaveAddressEditor(): Promise<void>;
  tap(node: UiNode, guard: () => Promise<boolean>): Promise<void>;
  sleep: Sleep;
}

async function snapshot(commands: BrowserCommands, pkg: string) {
  const contexts = await commands.contexts();
  if (!Array.isArray(contexts)) return;
  const matching = contexts.filter(
    (item) => item?.webviewName === "WEBVIEW_" + pkg || item?.info?.["Android-Package"] === pkg,
  );
  if (matching.length !== 1) return;
  const context = mapping.safeParse(matching[0]);
  if (
    !context.success ||
    context.data.info["Android-Package"] !== pkg ||
    context.data.webviewName !== "WEBVIEW_" + pkg
  )
    return;
  const pages = context.data.pages.filter((p) => p.type === "page");
  if (new Set(pages.map((p) => p.id)).size !== pages.length) return;
  return { socket: context.data.proc, pages };
}
type Snapshot = NonNullable<Awaited<ReturnType<typeof snapshot>>>;

function visibleTarget(current: Snapshot) {
  const visible = current.pages.filter((p) => {
    const state = visibility.parse(JSON.parse(p.description));
    return state.attached && state.visible;
  });
  return unique(visible);
}

function sourceAddress(raw: string) {
  const url = URL.parse(raw);
  if (!url || !["https:", "http:"].includes(url.protocol) || url.username || url.password) return;
  return url.href;
}

function browserScreen(xml: string, pkg: string) {
  const all = [...descendants(parseHierarchy(xml))];
  if (
    all.some(
      (n) =>
        n.resourceId === "android:id/alertTitle" || n.packageName.endsWith(".permissioncontroller"),
    )
  )
    return;
  const nodes = all.filter((n) => n.packageName === pkg);
  const editing =
    !!unique(nodes.filter((n) => n.resourceId === pkg + ":id/stop")) &&
    !!unique(nodes.filter((n) => n.resourceId === pkg + ":id/url"));
  if (
    (!editing && !nodes.some((n) => n.className === "android.webkit.WebView")) ||
    nodes.some(
      (n) =>
        n.resourceId === pkg + ":id/tab_view" ||
        n.resourceId === pkg + ":id/closetab" ||
        /连接不是私密|隐私错误|your connection is not private|net::ERR_(?:CERT_|SSL_|BAD_SSL_CLIENT_AUTH_CERT)/iu.test(
          n.text + " " + n.desc,
        ),
    )
  )
    return;
  return {
    editing,
    switcher: unique(
      nodes.filter((n) => n.resourceId === pkg + ":id/tab_switcher" && n.clickable && n.bounds),
    ),
    error: nodes.some((n) =>
      /\bnet::ERR_(?:CLEARTEXT_NOT_PERMITTED|EMPTY_RESPONSE|NAME_NOT_RESOLVED|CONNECTION_REFUSED|CONNECTION_TIMED_OUT|INTERNET_DISCONNECTED)\b/u.test(
        n.text + " " + n.desc,
      ),
    ),
  };
}

function unique<T>(items: T[]): T | undefined {
  return items.length === 1 ? items[0] : undefined;
}
function tabCards(xml: string, pkg: string, title: string, exactAddress?: string) {
  const id = (name: string) => pkg + ":id/" + name;
  const nodes = [...descendants(parseHierarchy(xml))].filter((n) => n.packageName === pkg);
  const overview = unique(nodes.filter((n) => n.resourceId === id("nav_screen")));
  if (!overview) return;
  const scroller = unique(
    [...descendants(overview)].filter((n) => n.resourceId === id("scroller")),
  );
  if (!scroller?.bounds) return;
  const viewport = scroller.bounds;
  const tree = [...descendants(scroller)];
  const cards = tree.filter((n) => n.resourceId === id("main"));
  const layout = JSON.stringify(
    cards.map((card) => [
      card.bounds,
      ...[...descendants(card)].filter((n) => n.resourceId === id("title")).map((n) => n.text),
    ]),
  );
  const width = viewport.right - viewport.left,
    height = viewport.bottom - viewport.top;
  if (width <= 0 || height <= 0) return;
  // The native switcher scrolls horizontally in landscape and vertically in portrait.
  // Distance only orders previews; the preview must reactivate the observed CDP target.
  return cards
    .flatMap((card) => {
      const bounds = card.bounds;
      if (
        !bounds ||
        bounds.right <= viewport.left ||
        bounds.left >= viewport.right ||
        bounds.bottom <= viewport.top ||
        bounds.top >= viewport.bottom
      )
        return [];
      const contents = [...descendants(card)];
      if (contents.some((n) => n.resourceId === id("main"))) return [];
      const labels = contents.filter((n) => n.resourceId === id("title"));
      if (labels.length > 1) return [];
      const named = labels[0];
      const label = named?.text.trim() ?? "";
      const addressLabel =
        !!exactAddress &&
        (label === exactAddress || label === exactAddress.replace(/^https?:\/\//u, ""));
      const byTitle = !!label && named?.text === title && !addressLabel;
      // An untitled page may display its URL in the switcher or omit the label entirely.
      // These are preview candidates only. The WebView ID must match before closing.
      if (!byTitle && !(exactAddress && (!label || addressLabel))) return [];
      const close = unique(
        (named?.parent?.children ?? contents).filter(
          (n) => n.resourceId === id("closetab") && n.clickable && n.bounds,
        ),
      );
      const preview = unique(
        contents.filter((n) => n.resourceId === id("tab_view") && n.clickable && n.bounds),
      );
      if (!close || !preview) return [];
      const dx = (bounds.left + bounds.right - viewport.left - viewport.right) / width;
      const dy = (bounds.top + bounds.bottom - viewport.top - viewport.bottom) / height;
      return [{ preview, close, layout, byTitle, distance: dx * dx + dy * dy }];
    })
    .sort((a, b) => Number(b.byTitle) - Number(a.byTitle) || a.distance - b.distance);
}
function sameControl(a: UiNode | undefined, b: UiNode) {
  return (
    !!a &&
    a.resourceId === b.resourceId &&
    a.desc === b.desc &&
    !!a.bounds &&
    !!b.bounds &&
    a.bounds.left === b.bounds.left &&
    a.bounds.right === b.bounds.right &&
    a.bounds.top === b.bounds.top &&
    a.bounds.bottom === b.bounds.bottom
  );
}

export async function observeExternalTab(
  commands: BrowserCommands,
  pkg: string,
): Promise<ExternalTabObservation | undefined> {
  // This native tab switcher has only been reviewed in the LDPlayer browser.
  if (pkg !== "com.android.browser") return;
  const before = await snapshot(commands, pkg).catch(() => undefined);
  // A cold start can restore existing native tabs, including one with this exact URL.
  if (!before?.pages.length) return;
  let available = true;
  return {
    async dispose() {
      available = false;
    },
    async closeOwned(address) {
      if (!available) return;
      available = false;
      const expected = address === undefined ? undefined : sourceAddress(address);
      if ((address !== undefined && !expected) || (await commands.foreground()) !== pkg) return;
      const opened = await snapshot(commands, pkg);
      if (!opened || opened.socket !== before.socket) return;
      const first = visibleTarget(opened);
      if (
        !first ||
        before.pages.some((p) => p.id === first.id) ||
        before.pages.some(
          (old) => old.url === first.url && !opened.pages.some((p) => p.id === old.id),
        )
      )
        return;
      if (opened.pages.filter((p) => !before.pages.some((old) => old.id === p.id)).length !== 1)
        return;
      const url = sourceAddress(first.url);
      if ((!first.title.trim() || first.title === first.url) && (!expected || url !== expected))
        return;
      const chromeError = first.url === "chrome-error://chromewebdata/";
      if (expected && chromeError) {
        if ((await commands.addressField(false)) !== address) return;
      } else if (expected && url !== expected) {
        // A redirect can commit after the last address read while the focused editor
        // still shows that exact URL. Associate it only with this newly visible WebView.
        if (!url || (await commands.addressField(true)) !== address) return;
      } else if (!url && !chromeError) return;
      let attributed = !!expected && !chromeError;
      const front = async () => {
        const current = await snapshot(commands, pkg);
        if (current?.socket === opened.socket && (await commands.foreground()) === pkg)
          return visibleTarget(current);
      };
      let dismissedEditor = false;
      const exactAddressFor = (target: NonNullable<typeof first>) =>
        sourceAddress(target.url) === expected ? expected : undefined;
      const showCards = async (target: NonNullable<typeof first>, labels = target) => {
        const samePage = async () => {
          const current = await front();
          return (
            current?.id === target.id &&
            current.url === target.url &&
            current.title === target.title
          );
        };
        if (!(await samePage())) return;
        let screen = browserScreen(await commands.hierarchy(), pkg);
        // Focusing the address field to read a citation hides the tab switcher. Back is
        // allowed once to exit that editor, only while it still holds this exact URL.
        if (
          screen?.editing &&
          !screen.switcher &&
          target.id === first.id &&
          expected &&
          !dismissedEditor
        ) {
          if (
            !(await samePage()) ||
            (await commands.addressField(true)) !== address ||
            (await commands.foreground()) !== pkg
          )
            return;
          dismissedEditor = true;
          await commands.leaveAddressEditor();
          for (let i = 0; i < 3; i++) {
            await commands.sleep(150);
            screen = browserScreen(await commands.hierarchy(), pkg);
            if (!screen || screen.switcher) break;
          }
        }
        if (
          !screen?.switcher ||
          (target.id === first.id && (!expected || chromeError) && !screen.error)
        )
          return;
        if (target.id === first.id && screen.error) attributed = true;
        await commands.tap(screen.switcher, samePage);
        for (let i = 0; i < 3; i++) {
          await commands.sleep(150);
          const cards = tabCards(
            await commands.hierarchy(),
            pkg,
            labels.title,
            exactAddressFor(labels),
          );
          if (cards?.length) return cards;
        }
      };
      const stableCardControl = async (
        target: NonNullable<typeof first>,
        node: UiNode,
        name: "preview" | "close",
        layout: string,
      ) => {
        const cards = tabCards(
          await commands.hierarchy(),
          pkg,
          target.title,
          exactAddressFor(target),
        );
        return (
          cards?.filter((c) => c.layout === layout && sameControl(c[name], node)).length === 1 &&
          (await commands.foreground()) === pkg
        );
      };
      const closeSource = async () => {
        const initial = await showCards(first);
        if (!initial) return;
        let confirmed:
          | { close: UiNode; target: NonNullable<typeof first>; cardCount: number; layout: string }
          | undefined;
        let availableCards = initial;
        for (const candidate of initial) {
          const match = unique(
            availableCards.filter((c) => sameControl(c.preview, candidate.preview)),
          );
          if (!match) continue;
          await commands.tap(match.preview, () =>
            stableCardControl(first, match.preview, "preview", match.layout),
          );
          await commands.sleep(200);
          const selected = await front();
          if (!selected) return;
          if (selected.id !== first.id) {
            if (!opened.pages.some((p) => p.id === selected.id)) return;
            availableCards = (await showCards(selected, first)) ?? [];
            if (!availableCards.length) return;
            continue;
          }
          if (
            (!match.byTitle || !selected.title.trim()) &&
            (!expected || selected.url !== first.url || sourceAddress(selected.url) !== expected)
          )
            return;
          const own = selected.url === first.url || (!!expected && !!sourceAddress(selected.url));
          if (!own) return;
          availableCards = (await showCards(selected)) ?? [];
          if (!availableCards.length) return;
          let checked =
            match.layout === availableCards[0]?.layout
              ? unique(availableCards.filter((c) => sameControl(c.close, match.close)))
              : availableCards[0];
          if (
            checked &&
            (initial.length > 1 || availableCards.length > 1 || match.layout !== checked.layout)
          ) {
            // Opening the switcher after a preview may re-center the strip. The same X
            // coordinate can now belong to an adjacent card with an identical title.
            const recentered = checked;
            await commands.tap(recentered.preview, () =>
              stableCardControl(selected, recentered.preview, "preview", recentered.layout),
            );
            await commands.sleep(200);
            const verified = await front();
            if (
              verified?.id !== first.id ||
              verified.url !== selected.url ||
              verified.title !== selected.title
            )
              return;
            availableCards = (await showCards(verified)) ?? [];
            checked = unique(
              availableCards.filter(
                (c) => c.layout === recentered.layout && sameControl(c.close, recentered.close),
              ),
            );
          }
          if (!checked) return;
          confirmed = {
            close: checked.close,
            target: selected,
            cardCount: availableCards.length,
            layout: checked.layout,
          };
          break;
        }
        if (!confirmed) return;
        const { close, target, cardCount, layout } = confirmed;
        const inSwitcher = await snapshot(commands, pkg);
        const wasListed =
          inSwitcher?.socket === opened.socket && inSwitcher.pages.some((p) => p.id === first.id);
        await commands.tap(close, () => stableCardControl(target, close, "close", layout));
        // One native close only. A following tab is never a fallback target.
        const deadline = performance.now() + 3000;
        for (let attempt = 0; attempt < 8 && performance.now() < deadline; attempt++) {
          await commands.sleep(Math.min(375, deadline - performance.now()));
          const after = await snapshot(commands, pkg);
          if (after?.socket !== opened.socket || after.pages.some((p) => p.id === first.id))
            continue;
          if (wasListed) return true;
          // A frozen WebView can disappear from CDP while the native card remains. When
          // the switcher stays open, the removed title must have left that screen too.
          const xml = await commands.hierarchy();
          const cards = tabCards(xml, pkg, target.title, exactAddressFor(target));
          if (cards ? cards.length < cardCount : !!browserScreen(xml, pkg)?.switcher) return true;
        }
        return false;
      };
      try {
        return (await closeSource()) ?? (attributed ? false : undefined);
      } catch {
        return attributed ? false : undefined;
      }
    },
  };
}
