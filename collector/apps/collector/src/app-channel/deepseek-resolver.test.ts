import { describe, expect, it } from "vitest";
import { deepSeekResolverAddress } from "./deepseek-resolver.ts";

const chooser = "android/com.android.internal.app.ResolverActivity";
const record = `ActivityRecord{abc u0 ${chooser} t8}`;
const url = "https://example.org/item?a=1&b=2";
const intent = `Intent { act=android.intent.action.VIEW dat=${url} flg=0x800000 cmp=${chooser} }`;
const snapshot = `  * Hist #1: ${record}
   launchedFromUid=12345 launchedFromPackage=com.deepseek.chat userId=0
   app=ProcessRecord{abc}
   ${intent}
  * Hist #0: ActivityRecord{a12 u0 com.deepseek.chat/.MainActivity t8}
   Intent { act=android.intent.action.MAIN }
  mResumedActivity: ${record}
  * Hist #0: ActivityRecord{bbb u0 ${chooser} t9}
   ${intent.replace(url, "https://old.example/")}`;

describe("DeepSeek handoff", () => {
  it("takes only the exact frontmost chooser's VIEW URL", () => {
    expect(deepSeekResolverAddress(snapshot)).toBe(url);
  });
  it.each([
    snapshot.replace("com.deepseek.chat", "another.app"),
    snapshot.replace("mResumedActivity", "mLastPausedActivity"),
    snapshot.replace(record, record.replace("abc", "bbb")),
    snapshot.replace(intent, `${intent}\n${intent}`),
    snapshot.replace(intent, ""),
    snapshot.replace(url, "https://example.org/..."),
    snapshot.replace(url, "https://user:pass@example.org/"),
    snapshot.replace(url, "https://example.org/?__cf_chl_rt_tk=secret"),
    snapshot.replace(url, "https://127.0.0.1/"),
    snapshot.replace(url, "file:///tmp/doc"),
  ])("ignores stale, ambiguous and unsafe handoffs (%#)", (dump) => {
    expect(deepSeekResolverAddress(dump)).toBeUndefined();
  });
});
