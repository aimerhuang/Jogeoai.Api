import { isStorableCitationUrl } from "./citation-completeness.ts";

// Only the resumed Android chooser launched from DeepSeek. dumpsys also lists old
// browser tasks, base intents and other apps; never scan them for a plausible URL.
export function deepSeekResolverAddress(dump: string): string | undefined {
  const resumed = [
    ...dump.matchAll(
      /^\s*mResumedActivity:\s+(ActivityRecord\{\w+ u0 android\/com\.android\.internal\.app\.ResolverActivity t\d+\})\s*$/gmu,
    ),
  ];
  if (resumed.length !== 1) return;
  const rows = dump
    .split(/^\s*\* Hist #\d+: /mu)
    .slice(1)
    .filter((row) => row.split(/\r?\n/u, 1)[0]?.trim() === resumed[0]![1]);
  if (rows.length !== 1) return;
  const record = rows[0]!.split(
    /^\s*(?:Task id #|\* TaskRecord|mResumedActivity:|Stack #)/mu,
    1,
  )[0]!;
  if (
    !/^\s*launchedFromUid=\d+ launchedFromPackage=com\.deepseek\.chat userId=0\s*$/mu.test(record)
  )
    return;
  const intents = record
    .split(/\r?\n/u)
    .map((line) => line.trim())
    .filter((line) => line.startsWith("Intent {"));
  if (intents.length !== 1) return;
  const url =
    /^Intent \{ act=android\.intent\.action\.VIEW dat=(https?:\/\/[^\s\\]+) (?:flg=0x[\da-f]+ )?cmp=android\/com\.android\.internal\.app\.ResolverActivity \}$/u.exec(
      intents[0]!,
    )?.[1];
  if (!url || url.includes("...") || url.includes("…") || !isStorableCitationUrl(url)) return;
  if (
    [...new URL(url).searchParams.keys()].some((key) =>
      /^(?:__cf_chl_|access_token$|token$|sessionid$|auth_token$)/iu.test(key),
    )
  )
    return;
  return url;
}
