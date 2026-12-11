import { expect, it, vi } from "vitest";
import { observeExternalTab } from "./external-tab.ts";
import { AppiumDriver, type AppiumClient } from "./appium-driver.ts";
import type { UiNode } from "./hierarchy.ts";

const pkg = "com.android.browser";
const address = "https://source.example/articles/one?lang=zh#body";
const page = (id: string, url: string, visible: boolean) => ({
  type: "page",
  id,
  url,
  title: "Synthetic source",
  description: JSON.stringify({ attached: visible, visible }),
});
const previous = page("old", "https://reader.example/", false);
const article = page("current", address, true);
const contexts = (pages = [previous, article], pid = 123) => [
  {
    proc: "@webview_devtools_remote_" + pid,
    info: { "Android-Package": pkg },
    webviewName: "WEBVIEW_" + pkg,
    pages,
  },
];
const xml = (extra = "") =>
  '<hierarchy><node package="' +
  pkg +
  '" class="android.webkit.WebView"/><node package="' +
  pkg +
  '" resource-id="' +
  pkg +
  ':id/tab_switcher" clickable="true" bounds="[0,0][100,100]"/>' +
  extra +
  "</hierarchy>";
const overview = (duplicate = false, wrongCenter = false) => {
  const node = (id: string, attrs: string, children = "") =>
    '<node package="' +
    pkg +
    '" resource-id="' +
    pkg +
    ":id/" +
    id +
    '" ' +
    attrs +
    ">" +
    children +
    "</node>";
  const card = node(
    "main",
    'bounds="' + (wrongCenter ? "[100,0][450,700]" : "[455,0][825,700]") + '"',
    node(
      "titlebar",
      "",
      node("title", 'text="Synthetic source"') +
        node("closetab", 'clickable="true" bounds="[790,0][825,35]"'),
    ) + node("tab_view", 'clickable="true" bounds="[455,60][825,700]"'),
  );
  return (
    "<hierarchy>" +
    node(
      "nav_screen",
      'bounds="[0,0][1280,900]"',
      node("scroller", 'bounds="[0,0][1280,900]"', card + (duplicate ? card : "")),
    ) +
    "</hierarchy>"
  );
};
const commands = () => {
  let cards = false;
  const c = {
    contexts: vi
      .fn<() => Promise<unknown>>()
      .mockResolvedValue(contexts())
      .mockResolvedValueOnce(contexts([previous])),
    foreground: vi.fn(async () => pkg),
    addressField: vi
      .fn<(focused: boolean) => Promise<string | undefined>>()
      .mockResolvedValue(address),
    leaveAddressEditor: vi.fn(async () => {}),
    page: xml(),
    cards: overview(),
    hierarchy: vi.fn(async (): Promise<string> => (cards ? c.cards : c.page)),
    closeTab: vi.fn(async () => {}),
    tap: vi.fn(async (node: UiNode, guard: () => Promise<boolean>) => {
      if (!(await guard())) throw new Error("stale_element");
      if (node.resourceId.endsWith("/tab_switcher")) cards = true;
      else if (node.resourceId.endsWith("/tab_view")) cards = false;
      else if (node.resourceId.endsWith("/closetab")) await c.closeTab();
      else throw new Error("unexpected_native_action");
    }),
    sleep: vi.fn(async () => {}),
  };
  return c;
};

it("sends a single native close only to the matching current source and verifies its removal", async () => {
  const c = commands();
  c.closeTab.mockImplementation(async () => {
    c.cards = overview().replace('text="Synthetic source"', 'text="Another source"');
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  const tab = await observeExternalTab(c, pkg);
  await tab?.closeOwned(address);
  await tab?.closeOwned(address);
  expect(c.closeTab).toHaveBeenCalledOnce();
  expect(c.tap.mock.calls.map(([node]) => node.resourceId.split("/").at(-1))).toEqual([
    "tab_switcher",
    "tab_view",
    "tab_switcher",
    "closetab",
  ]);
});

it.each([
  ["", address],
  ["", address.replace("https://", "")],
  ["", ""],
  ["", undefined],
  ["Synthetic source", address],
  [address, address],
] as const)(
  "closes the exact new target for page title %j and native label %j",
  async (title, label) => {
    const c = commands();
    c.contexts.mockResolvedValue(contexts([previous, { ...article, title }]));
    c.cards =
      label === undefined
        ? overview().replace(/<node[^>]*:id\/title"[^>]*><\/node>/u, "")
        : overview().replace('text="Synthetic source"', 'text="' + label + '"');
    c.closeTab.mockImplementation(async () => {
      c.contexts.mockResolvedValue(contexts([previous]));
    });
    expect(await (await observeExternalTab(c, pkg))?.closeOwned(address)).toBe(true);
    expect(c.closeTab).toHaveBeenCalledOnce();
  },
);

it.each([
  "unknown address",
  "address differs",
  "preexisting",
  "two new targets",
  "unrelated label",
  "preview redirected",
  "preview replaced",
] as const)("preserves an untitled card when attribution fails: %s", async (situation) => {
  const c = commands();
  const source = { ...article, title: "" };
  const opened =
    situation === "preexisting" ? [{ ...source, id: previous.id }] : [previous, source];
  if (situation === "two new targets")
    opened.push(page("concurrent", "https://reader.example/two", false));
  c.contexts.mockResolvedValue(contexts(opened));
  c.cards = overview().replace(
    'text="Synthetic source"',
    situation === "unrelated label" ? 'text="Unrelated"' : 'text=""',
  );
  const tap = c.tap.getMockImplementation()!;
  c.tap.mockImplementation(async (node, guard) => {
    await tap(node, guard);
    if (!node.resourceId.endsWith("/tab_view")) return;
    if (situation === "preview redirected")
      c.contexts.mockResolvedValue(
        contexts([previous, { ...source, url: address + "-different" }]),
      );
    if (situation === "preview replaced")
      c.contexts.mockResolvedValue(contexts([previous, { ...source, id: "different" }]));
  });
  await (
    await observeExternalTab(c, pkg)
  )?.closeOwned(
    situation === "unknown address"
      ? undefined
      : situation === "address differs"
        ? address + "-different"
        : address,
  );
  expect(c.closeTab).not.toHaveBeenCalled();
});

it.each([
  ["pre-existing target", contexts([page("old", address, true)])],
  ["two visible targets", contexts([{ ...previous, description: article.description }, article])],
  [
    "two new targets, even with an exact source address",
    contexts([previous, article, page("extra", "https://another.example/", false)]),
  ],
  ["new target is in the background", contexts([previous, page("current", address, false)])],
  ["different process", contexts([previous, article], 456)],
  ["another URL on the same site", contexts([previous, { ...article, url: address + "-other" }])],
  ["no browser mapping", []],
])("leaves the browser alone on %s", async (_label, changed) => {
  const c = commands();
  c.addressField.mockResolvedValue(undefined);
  c.contexts.mockResolvedValue(changed);
  const tab = await observeExternalTab(c, pkg);
  await tab?.closeOwned(address);
  expect(c.closeTab).not.toHaveBeenCalled();
});

it("never closes a second card when the native close was not confirmed", async () => {
  const c = commands(),
    tab = await observeExternalTab(c, pkg);
  expect(await tab!.closeOwned(address)).toBe(false);
  await tab?.closeOwned(address);
  expect(c.closeTab).toHaveBeenCalledOnce();
});

it.each(["same address", "changed address", "focus lost", "editor stayed"] as const)(
  "exits only the current verified address editor: %s",
  async (situation) => {
    const c = commands();
    c.page =
      '<hierarchy><node package="' +
      pkg +
      '" resource-id="' +
      pkg +
      ':id/stop"/><node package="' +
      pkg +
      '" resource-id="' +
      pkg +
      ':id/url"/></hierarchy>';
    if (situation === "changed address") c.addressField.mockResolvedValue(address + "/elsewhere");
    if (situation === "focus lost") c.addressField.mockResolvedValue(undefined);
    c.leaveAddressEditor.mockImplementation(async () => {
      if (situation !== "editor stayed") c.page = xml();
    });
    c.closeTab.mockImplementation(async () => {
      c.cards = overview().replace('text="Synthetic source"', 'text="Another source"');
      c.contexts.mockResolvedValue(contexts([previous]));
    });
    await (await observeExternalTab(c, pkg))?.closeOwned(address);
    expect(c.leaveAddressEditor).toHaveBeenCalledTimes(
      situation === "same address" || situation === "editor stayed" ? 1 : 0,
    );
    expect(c.closeTab).toHaveBeenCalledTimes(situation === "same address" ? 1 : 0);
  },
);

it.each([
  ["a system dialog", '<node package="android" resource-id="android:id/alertTitle"/>', address],
  [
    "a certificate error despite a matching address",
    '<node package="' + pkg + '" text="net::ERR_CERT_DATE_INVALID"/>',
    address,
  ],
  [
    "the tab switcher",
    '<node package="' + pkg + '" resource-id="' + pkg + ':id/tab_view"/>',
    address,
  ],
  ["a missing address without an error page", "", undefined],
] as const)("protects %s", async (_label, node, readAddress) => {
  const c = commands();
  c.hierarchy.mockResolvedValue(xml(node));
  const tab = await observeExternalTab(c, pkg);
  await tab?.closeOwned(readAddress);
  expect(c.closeTab).not.toHaveBeenCalled();
});

it("matches an unreadable address only with a recognized error on the current source", async () => {
  const c = commands();
  c.page = xml('<node package="' + pkg + '" text="net::ERR_CLEARTEXT_NOT_PERMITTED"/>');
  c.closeTab.mockImplementation(async () => {
    c.cards = overview().replace('text="Synthetic source"', 'text="Another source"');
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  await (await observeExternalTab(c, pkg))?.closeOwned();
  expect(c.closeTab).toHaveBeenCalledOnce();
});

it.each(["article navigation", "sign-in dialog", "sign-in form", "sign-in landing page"] as const)(
  "distinguishes %s on a matching destination",
  async (situation) => {
    const c = commands();
    const text =
      '<node package="' +
      pkg +
      '" text="An accessible article with a full paragraph about the destination, visible beneath its navigation."/>';
    const login = '<node package="' + pkg + '" clickable="true" text="Sign in"/>';
    const body =
      situation === "sign-in dialog"
        ? text + '<node class="android.app.Dialog">' + login + "</node>"
        : situation === "sign-in form"
          ? text +
            login +
            '<node package="' +
            pkg +
            '" class="android.widget.EditText" text="Email address"/>'
          : situation === "sign-in landing page"
            ? login
            : text + login;
    c.page = xml().replace(
      'class="android.webkit.WebView"/>',
      'class="android.webkit.WebView">' + body + "</node>",
    );
    c.closeTab.mockImplementation(async () => {
      c.cards = overview().replace('text="Synthetic source"', 'text="Another source"');
      c.contexts.mockResolvedValue(contexts([previous]));
    });
    await (await observeExternalTab(c, pkg))?.closeOwned(address);
    expect(c.closeTab).toHaveBeenCalledOnce();
  },
);

it.each(["observed error", "only generic title", "address changed"] as const)(
  "associates a chrome error target with the native address: %s",
  async (situation) => {
    const c = commands();
    c.contexts.mockResolvedValue(
      contexts([previous, { ...article, url: "chrome-error://chromewebdata/" }]),
    );
    c.page = xml(
      situation === "only generic title"
        ? ""
        : '<node package="' + pkg + '" text="net::ERR_EMPTY_RESPONSE"/>',
    );
    if (situation === "address changed")
      c.addressField.mockResolvedValue("https://different.example/");
    c.closeTab.mockImplementation(async () => {
      c.cards = overview().replace('text="Synthetic source"', 'text="Another source"');
      c.contexts.mockResolvedValue(contexts([previous]));
    });
    await (await observeExternalTab(c, pkg))?.closeOwned(address);
    expect(c.closeTab).toHaveBeenCalledTimes(situation === "observed error" ? 1 : 0);
  },
);

it("uses preview target identity to distinguish a centered source from an adjacent card of the same title", async () => {
  const c = commands();
  c.cards = overview(true)
    .replace("[455,0][825,700]", "[85,0][455,700]")
    .replace("[455,60][825,700]", "[85,60][455,700]")
    .replace("[790,0][825,35]", "[420,0][455,35]");
  c.closeTab.mockImplementation(async () => {
    c.cards = overview();
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  await (await observeExternalTab(c, pkg))?.closeOwned(address);
  expect(c.closeTab).toHaveBeenCalledOnce();
});

it("protects a target that changed foreground during the native hierarchy read", async () => {
  const c = commands();
  c.foreground.mockResolvedValueOnce(pkg).mockResolvedValue("com.example.other");
  await (await observeExternalTab(c, pkg))?.closeOwned(address);
  expect(c.closeTab).not.toHaveBeenCalled();
});

it("disposes without trying to close anything", async () => {
  const c = commands(),
    tab = await observeExternalTab(c, pkg);
  await tab?.dispose();
  await tab?.closeOwned(address);
  expect(c.contexts).toHaveBeenCalledOnce();
  expect(c.closeTab).not.toHaveBeenCalled();
});

it("does not click two cards with indistinguishable control bounds", async () => {
  const c = commands();
  c.cards = overview(true);
  await (await observeExternalTab(c, pkg))?.closeOwned(address);
  expect(c.closeTab).not.toHaveBeenCalled();
});

const portrait = () => {
  const nav = "com.android.browser:id/";
  const card = (y: number, end: number) =>
    '<node resource-id="' +
    nav +
    'main" package="' +
    pkg +
    '" bounds="[163,' +
    y +
    "][556," +
    end +
    ']">' +
    '<node package="' +
    pkg +
    '"><node package="' +
    pkg +
    '" resource-id="' +
    nav +
    'title" text="Register - Alibaba.com"/>' +
    '<node package="' +
    pkg +
    '" resource-id="' +
    nav +
    'closetab" bounds="[520,' +
    y +
    "][556," +
    (y + 32) +
    ']" clickable="true"/></node>' +
    '<node package="' +
    pkg +
    '" resource-id="' +
    nav +
    'tab_view" bounds="[163,' +
    (y + 35) +
    "][556," +
    end +
    ']" clickable="true"/></node>';
  return (
    '<hierarchy><node package="' +
    pkg +
    '" resource-id="' +
    nav +
    'nav_screen"><node package="' +
    pkg +
    '" resource-id="' +
    nav +
    'scroller" bounds="[0,36][720,1280]">' +
    card(36, 163) +
    card(163, 493) +
    card(493, 823) +
    "</node></node></hierarchy>"
  );
};
it("closes the captured registration destination in a portrait list of identically titled cards", async () => {
  const c = commands(),
    url = "https://source.example/register/new";
  c.contexts.mockResolvedValue(
    contexts([previous, { ...article, url, title: "Register - Alibaba.com" }]),
  );
  c.page = xml('<node package="' + pkg + '" password="true"/>');
  c.cards = portrait();
  const clicks: number[] = [];
  c.closeTab.mockImplementation(async () => {
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  const tap = c.tap.getMockImplementation()!;
  c.tap.mockImplementation(async (n, guard) => {
    if (n.resourceId.endsWith("/closetab")) clicks.push(n.bounds!.top);
    await tap(n, guard);
  });
  expect(await (await observeExternalTab(c, pkg))?.closeOwned(url)).toBe(true);
  expect(clicks).toEqual([493]);
});
it("uses the sole native card at the end of the list after proving its target in the preview", async () => {
  const c = commands();
  c.cards = overview(false, true);
  c.closeTab.mockImplementation(async () => {
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  expect(await (await observeExternalTab(c, pkg))?.closeOwned(address)).toBe(true);
});
it("does not close the adjacent duplicate that occupies the original X after the overview re-centers", async () => {
  const c = commands(),
    title = "Register - Alibaba.com";
  c.cards = portrait();
  c.contexts.mockResolvedValue(contexts([previous, { ...article, title }]));
  const tap = c.tap.getMockImplementation()!;
  let previews = 0;
  c.tap.mockImplementation(async (node, guard) => {
    await tap(node, guard);
    if (!node.resourceId.endsWith("/tab_view")) return;
    if (++previews === 1) c.cards = portrait().replace("[163,36][556,163]", "[163,36][556,150]");
    else
      c.contexts.mockResolvedValue(
        contexts([{ ...previous, description: article.description, title, url: address }]),
      );
  });
  expect(await (await observeExternalTab(c, pkg))?.closeOwned(address)).toBe(false);
  expect(previews).toBe(2);
  expect(c.closeTab).not.toHaveBeenCalled();
});
it("waits read-only for the native close to be reflected by discovery", async () => {
  const c = commands();
  c.closeTab.mockImplementation(async () => {
    c.contexts.mockResolvedValue(contexts([previous]));
    for (let i = 0; i < 4; i++) c.contexts.mockResolvedValueOnce(contexts());
  });
  expect(await (await observeExternalTab(c, pkg))?.closeOwned(address)).toBe(true);
  expect(c.closeTab).toHaveBeenCalledOnce();
});
it("closes the observed target when its redirect committed while the original address was still focused", async () => {
  const c = commands();
  c.contexts.mockResolvedValue(
    contexts([previous, { ...article, url: "https://destination.example/register/new" }]),
  );
  c.closeTab.mockImplementation(async () => {
    c.contexts.mockResolvedValue(contexts([previous]));
  });
  expect(await (await observeExternalTab(c, pkg))?.closeOwned(address)).toBe(true);
  expect(c.addressField).toHaveBeenCalledWith(true);
});
it.each([
  ["stopped browser", []],
  ["no live tabs", contexts([])],
] as const)(
  "preserves a destination restored without an initial browser baseline (%s)",
  async (_label, initial) => {
    const c = commands();
    c.contexts
      .mockReset()
      .mockResolvedValue(contexts([article, page("restored", "https://earlier.example/", false)]))
      .mockResolvedValueOnce(initial);
    c.closeTab.mockImplementation(async () => {
      c.contexts.mockResolvedValue(contexts([previous]));
    });
    const obs = await observeExternalTab(c, pkg);
    expect(await obs?.closeOwned(address)).toBeUndefined();
    expect(c.closeTab).not.toHaveBeenCalled();
  },
);
it("leaves the card if reopening its preview activates a different WebView target", async () => {
  const c = commands();
  const tap = c.tap.getMockImplementation()!;
  c.tap.mockImplementation(async (node, guard) => {
    await tap(node, guard);
    if (node.resourceId.endsWith("/tab_view"))
      c.contexts.mockResolvedValue(contexts([previous, { ...article, id: "replacement" }]));
  });
  await (await observeExternalTab(c, pkg))?.closeOwned(address);
  expect(c.closeTab).not.toHaveBeenCalled();
});
it("observes on the Appium host without switching context or pressing a shortcut", async () => {
  const executeScript = vi.fn(async (command: string) => {
    if (command === "mobile: getContexts") return contexts([previous]);
    if (command === "mobile: getCurrentPackage") return pkg;
    throw new Error("unexpected command");
  });
  const client = { executeScript, getPageSource: async () => xml() } as unknown as AppiumClient;
  expect(new AppiumDriver(client).beginExternalTab).toBeUndefined();
  const driver = new AppiumDriver(client, async () => {}, false, true);
  await (await driver.beginExternalTab!(pkg))?.closeOwned(address);
  expect(executeScript).toHaveBeenCalledWith("mobile: getContexts", [{ waitForWebviewMs: 0 }]);
  expect(
    executeScript.mock.calls.every(([name]) =>
      ["mobile: getCurrentPackage", "mobile: getContexts"].includes(name),
    ),
  ).toBe(true);
});
