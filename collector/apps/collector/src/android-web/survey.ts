import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { lockDevice } from "../device-foreground.ts";
import { identify, connectDevice, sitePages, assertForeground } from "./device.ts";
import { sites, contractSchema, verifyContract, type Device } from "./contracts.ts";
import { checkPage } from "./page.ts";

export async function survey(index: number, platform: keyof typeof sites, contractFile?: string) {
  if (!Number.isInteger(index) || index < 0 || !(platform in sites))
    throw new Error("invalid_site_or_index");
  const home = process.env.LDPLAYER_HOME;
  const adb = process.env.ANDROID_ADB;
  if (!home || !adb) throw new Error("LDPLAYER_HOME_and_ANDROID_ADB_required");
  const root = join(home, "vms"),
    instance = join(root, "leidian" + index, "leidian.vbox");
  const uuid = (await readFile(instance, "utf8")).match(
    /<Machine\b[^>]*?\buuid="\{([\da-f-]+)\}"/iu,
  )?.[1];
  if (!uuid) throw new Error("identity_mismatch");
  const d: Device = {
    index,
    instanceUuid: uuid,
    browserPackage: "com.android.browser",
    deviceId: "ld-" + index,
    bindings: [],
  };
  const id = await identify({ vmRoot: root, adb, ldconsole: join(home, "ldconsole.exe") }, d);
  const release = await lockDevice(id.serial);
  if (!release) throw new Error("device_busy");
  const entry = sites[platform],
    started = new Date().toISOString();
  try {
    await id.adb(
      "shell",
      "am",
      "start",
      "-a",
      "android.intent.action.VIEW",
      "-d",
      entry,
      "-p",
      d.browserPackage,
    );
    await wait(2300);
    const attached = await connectDevice(id, d);
    try {
      for (let i = 0; i < 8; i++) {
        const found = [];
        for (const p of sitePages(attached.context.pages(), entry))
          if (await p.evaluate("document.visibilityState === 'visible'")) found.push(p);
        if (found.length === 1) {
          const p = found[0]!;
          await assertForeground(id, d, p, entry);
          const loginRoute = /\/(?:sign_in|login)(?:\/|$)/u.test(new URL(p.url()).pathname);
          const visible = async (selector: string) =>
            (await p.locator(selector).filter({ visible: true }).count()) > 0;
          const phoneField = await visible(
            'input[type=tel],input[placeholder*="手机号"],input[placeholder*="验证码"]',
          );
          const modalLogin = await visible(
            '[role=dialog]:has-text("登录"),[aria-modal=true]:has-text("登录")',
          );
          const challenge = await visible(
            'iframe[title*="CAPTCHA" i],iframe[title*="人机验证"],[role=dialog]:has-text("安全验证"),[role=dialog]:has-text("请完成验证")',
          );
          const loginEntry = await visible('button:text-is("登录"),[role=button]:text-is("登录")');
          let positive = false;
          const editor = await visible("textarea:not([readonly]),[contenteditable=true]");
          let state = challenge
            ? "challenge_required"
            : loginRoute || phoneField || modalLogin
              ? "login_required"
              : loginEntry
                ? "login_entry_present"
                : "undetermined";
          let reviewed = false;
          if (contractFile)
            try {
              const c = contractSchema.parse(JSON.parse(await readFile(contractFile, "utf8")));
              verifyContract(c, { platformCode: platform }, id.version);
              positive = await visible(c.selectors.signedIn);
              await checkPage(p, c);
              reviewed = true;
              state = "reviewed_probe_passed";
            } catch (e) {
              if (
                e instanceof Error &&
                [
                  "login_required",
                  "challenge_required",
                  "rate_limited",
                  "contract_invalid",
                  "page_unreadable",
                ].includes(e.message)
              )
                state = e.message;
            }
          return {
            index,
            platform,
            started,
            observedAt: new Date().toISOString(),
            browserPackage: d.browserPackage,
            browserVersion: id.version,
            dom: true,
            editor,
            loginRoute,
            phoneField,
            modalLogin,
            loginEntry,
            challenge,
            signedInMarker: positive,
            reviewed,
            state,
          };
        }
        await wait(500);
      }
      throw new Error("site_not_in_foreground");
    } finally {
      await attached.close();
    }
  } finally {
    await release();
  }
}
