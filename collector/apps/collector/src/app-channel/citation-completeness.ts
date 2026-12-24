import { isIP } from "node:net";
import {
  APP_CITATION_COUNT_MAX,
  APP_RESULT_LIMITS,
  estimatedJsonBytes,
  type AppCitationRule,
  type AppResultSubmission,
} from "@aivc/contracts";
import type { AppRecord } from "./evidence.ts";
import { AppChannelError } from "./failure.ts";

const MIN_CITATION_URL_PERCENT = 80;

// System.Uri also percent-escapes these characters (and stray percent signs) in AbsoluteUri.
const storedForm = (url: URL) =>
  url.href.replace(/%(?![0-9a-f]{2})|[|^`{}]/giu, encodeURIComponent);

// Checks public HTTP(S) addresses for storage by AppResultRules.NormalizeCitationUrl.
// Its citation column holds 750 characters after URL escaping. Never fetch the destination.
export function isStorableCitationUrl(value: string | null): value is string {
  if (!value || value.length > APP_RESULT_LIMITS.urlChars || /[\r\n\t]/u.test(value)) return false;
  // Check the supplied authority too. WHATWG can decode a percent-encoded host or translate a
  // Unicode dot into an ASCII dot, while the receiving code checks the host in System.Uri.
  const authority = /^https?:\/\/([^/\\?#]+)(?:[/?#]|$)/iu.exec(value)?.[1];
  if (!authority || !authority.includes(".") || /[%@\s\u3002\uff0e\uff61]/u.test(authority))
    return false;
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return false;
  }
  const host = url.hostname.replace(/\.$/u, "");
  // WHATWG accepts punctuation and empty labels in hostnames that System.Uri rejects.
  const storedLength = storedForm(url).length;
  return (
    /^[a-z0-9_-]+(?:\.[a-z0-9_-]+)+$/iu.test(host) &&
    host.replace(/^www\./u, "").length <= 253 &&
    !isIP(host) &&
    !/\.(?:local|localhost|internal|intranet|invalid)$/u.test(host) &&
    storedLength <= 750
  );
}

function incomplete(cause: string, counts?: CitationCounts): never {
  throw new AppChannelError(
    "citation_incomplete",
    "post_send",
    cause,
    counts && { displayed: counts.displayed, usable: counts.usable },
  );
}

// A copied Alibaba login jump can exceed the citation column. Only recover the explicit
// product path from the observed HTTPS wrapper. Never request the URL or forward login data.
function alibabaProductUrl(copied: string): string | null {
  if (copied.length <= 750 || copied.length > APP_RESULT_LIMITS.urlChars) return null;
  const wrapper =
    /^https:\/\/login\.alibaba\.com\/mini_login\.htm\?isMobile=true&return_url=([^&#\s]+)$/u;
  const encoded = wrapper.exec(copied)?.[1];
  if (!encoded) return null;
  let target: string;
  try {
    target = decodeURIComponent(encoded);
  } catch {
    return null;
  }
  const product =
    /^https:\/\/((?:www|chinese)\.alibaba\.com)(?::443)?(\/product-detail\/[A-Za-z0-9-]+[_-]\d+\.html)\/_____tmd_____\/page\/login_jump\?rand=[^&#]+&_lgt_=[^&#]+&uuid=[^&#]+$/u;
  const match = product.exec(target);
  if (!match) return null;
  const url = `https://${match[1]}${match[2]}`;
  return isStorableCitationUrl(url) ? url : null;
}

export function storableCitationUrl(url: string | null, copied?: string): string | null {
  if (isStorableCitationUrl(url)) return url;
  if (!copied) return null;
  return isStorableCitationUrl(copied) ? copied : alibabaProductUrl(copied);
}

// The counts a failed judgement carries; none where the number of shown sources is unknown.
export function citationCountsOf(error: AppChannelError): CitationCounts | undefined {
  const { displayed, usable } = error.numbers ?? {};
  return displayed === undefined || usable === undefined ? undefined : { displayed, usable };
}

type WireCitation = AppResultSubmission["citations"][number];
export interface CitationCounts {
  // Sources the platform showed and those with a usable address, each source counted once.
  displayed: number;
  usable: number;
}
// The sources of a task with a `citationRule` (PRD 4.4), counted as the control plane counts them:
// a usable address identifies a source by its stored form, a web address that cannot be stored by
// itself (the text and the panel may name it differently), anything else by title and site (and
// the address it did show).
export function countCitations(rows: readonly WireCitation[]) {
  const usable = new Map<string, WireCitation>();
  const others = new Map<string, WireCitation>();
  const addOther = (key: string, row: WireCitation) => {
    if (!others.has(key)) others.set(key, row);
  };
  rows.forEach((row, index) => {
    if (isStorableCitationUrl(row.url)) {
      const key = storedForm(new URL(row.url));
      if (!usable.has(key)) usable.set(key, row);
    } else if (row.url && /^https?:\/\//iu.test(row.url)) addOther(row.url, row);
    else if (row.title || row.site || row.url)
      addOther(JSON.stringify([row.title, row.site, row.url]), row);
    // A shown row that says nothing cannot be recognised as a repetition of another one.
    else addOther(String(index), row);
  });
  return {
    usable: [...usable.values()],
    others: [...others.values()],
    distinct: usable.size + others.size,
  };
}
// Whole numbers only: 8 of 10 is enough at 80 percent, 7 of 9 is not.
export const meetsCitationRule = (counts: CitationCounts, rule: AppCitationRule) =>
  counts.displayed > 0 && counts.usable * 100 >= counts.displayed * rule.minUsablePercent;
// The part of `rows` a result may carry. What the limits leave out was still read.
export function withinCitationLimits(rows: readonly WireCitation[]): WireCitation[] {
  const kept: WireCitation[] = [];
  let bytes = estimatedJsonBytes([]);
  for (const row of rows.slice(0, APP_RESULT_LIMITS.citations)) {
    // Every row adds its own estimate and a separating comma, which the estimate counts twice.
    bytes += estimatedJsonBytes(row) + 2;
    if (bytes > APP_RESULT_LIMITS.citationsEstimatedBytes) break;
    kept.push(row);
  }
  return kept;
}
export const cappedCount = (value: number) => Math.min(value, APP_CITATION_COUNT_MAX);

function wireCitation(source: AppRecord["citations"][number]): WireCitation {
  const copied = source.link && "copied" in source.link ? source.link.copied : undefined;
  return {
    title: source.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null,
    site: source.site?.trim().slice(0, APP_RESULT_LIMITS.siteChars) || null,
    url: storableCitationUrl(source.url, copied) ?? (source.url?.trim() || copied || null),
    list: source.list ?? null,
  };
}

// The same decision for a task with a `citationRule`, on every App platform. A source the App
// showed only in a search-results list is no citation; everything else counts, whichever way its
// address was read (DeepSeek's come from the browser or the system's app chooser).
export function judgeAppCitations(
  record: Pick<
    AppRecord,
    "citations" | "citationLists" | "citationsStatus" | "citationsPartial" | "citationsStated"
  >,
  rule: AppCitationRule,
): CitationCounts & { citations: WireCitation[]; omitted: number } {
  const searchOnly = new Set(
    record.citationLists?.filter((list) => list.searchResultsOnly).map((list) => list.label),
  );
  const sources = record.citations.filter((source) => !source.list || !searchOnly.has(source.list));
  const lists = record.citationLists?.filter((list) => !list.searchResultsOnly) ?? [
    {
      status: record.citationsStatus,
      partial: record.citationsPartial,
      stated: record.citationsStated,
      count: sources.length,
    },
  ];
  // A list that was not read to its end can only be judged against the number the App states.
  let unread = 0;
  for (const list of lists) {
    if (list.status !== "unreadable" && !list.partial) continue;
    if (list.stated === undefined)
      incomplete(
        list.status === "unreadable" ? "citation_list_unreadable" : "citation_list_partial",
      );
    unread += Math.max(0, list.stated - list.count);
  }
  const rows = sources.map(wireCitation);
  const { usable, distinct } = countCitations(rows);
  const counts = { displayed: distinct + unread, usable: usable.length };
  if (counts.displayed === 0) incomplete("no_citations", counts);
  if (!meetsCitationRule(counts, rule)) {
    const failed = rows.find((row) => !isStorableCitationUrl(row.url));
    incomplete(
      unread > 0
        ? sources.length > 0
          ? "citation_list_partial"
          : "citation_list_unreadable"
        : failed?.url
          ? "citation_url_unusable"
          : "citation_url_missing",
      counts,
    );
  }
  const citations = withinCitationLimits(usable);
  return { ...counts, citations, omitted: usable.length - citations.length };
}

export function prepareAppCitations(
  sources: AppRecord["citations"],
  lists?: AppRecord["citationLists"],
  status?: AppRecord["citationsStatus"],
  partial = false,
  platform?: AppRecord["platformCode"],
): AppResultSubmission["citations"] {
  const searchOnly = new Set(
    lists?.filter((list) => list.searchResultsOnly).map((list) => list.label),
  );
  const required = sources.filter((source) => !source.list || !searchOnly.has(source.list));
  if (
    lists
      ? lists.some((list) => !list.searchResultsOnly && list.status === "unreadable")
      : status === "unreadable"
  )
    incomplete("citation_list_unreadable");
  if (partial || lists?.some((list) => !list.searchResultsOnly && list.partial))
    incomplete("citation_list_partial");
  // Search-only rows and an absent/undeclared list are not evidence for a Doubao answer.
  // Enforce this on durable replay as well as immediately after the live second look.
  if (platform === "doubao" && required.length === 0) incomplete("doubao_no_citations");
  if (required.length > APP_RESULT_LIMITS.citations) incomplete("citation_limit");
  const citations: AppResultSubmission["citations"] = [];
  let firstIssue: string | undefined;
  for (const source of required) {
    const title = source.title?.trim().slice(0, APP_RESULT_LIMITS.titleChars) || null;
    const site = source.site?.trim().slice(0, APP_RESULT_LIMITS.siteChars) || null;
    const copied = source.link && "copied" in source.link ? source.link.copied : undefined;
    const url = storableCitationUrl(source.url, copied);
    if (!url) {
      firstIssue ??=
        source.url?.trim() || copied ? "citation_url_unusable" : "citation_url_missing";
      continue;
    }
    citations.push({
      title,
      site,
      url,
      list: source.list ?? null,
    });
  }
  // Count all cited rows, including duplicates. Leave local evidence intact and do not
  // round up a near miss or send an unusable address.
  if (firstIssue && citations.length * 100 < required.length * MIN_CITATION_URL_PERCENT)
    incomplete(firstIssue);
  if (estimatedJsonBytes(citations) > APP_RESULT_LIMITS.citationsEstimatedBytes)
    incomplete("citation_limit");
  return citations;
}
