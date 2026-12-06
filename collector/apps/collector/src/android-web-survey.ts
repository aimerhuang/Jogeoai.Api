import type { sites } from "./android-web/contracts.ts";
import { survey } from "./android-web/survey.ts";
const [index, platform, contractFile] = process.argv.slice(2);
try {
  console.log(
    JSON.stringify(await survey(Number(index), platform as keyof typeof sites, contractFile)),
  );
} catch (e) {
  const known = [
    "invalid_site_or_index",
    "LDPLAYER_HOME_and_ANDROID_ADB_required",
    "device_offline",
    "device_busy",
    "identity_mismatch",
    "contract_invalid",
    "site_not_in_foreground",
  ];
  console.log(
    JSON.stringify({
      index,
      platform,
      dom: false,
      state: e instanceof Error && known.includes(e.message) ? e.message : "probe_failed",
    }),
  );
  process.exitCode = 1;
}
