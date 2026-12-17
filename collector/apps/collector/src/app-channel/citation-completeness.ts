import { isIP } from "node:net";
import { APP_RESULT_LIMITS, estimatedJsonBytes, type AppResultSubmission } from "@aivc/contracts";
import type { AppRecord } from "./evidence.ts";
import { AppChannelError } from "./failure.ts";

const MIN_CITATION_URL_PERCENT = 80;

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
  // System.Uri also percent-escapes these characters (and stray percent signs) in AbsoluteUri.
  const storedLength = url.href.replace(/%(?![0-9a-f]{2})|[|^`{}]/giu, encodeURIComponent).length;
  return (
    /^[a-z0-9_-]+(?:\.[a-z0-9_-]+)+$/iu.test(host) &&
    host.replace(/^www\./u, "").length <= 253 &&
    !isIP(host) &&
    !/\.(?:local|localhost|internal|intranet|invalid)$/u.test(host) &&
    storedLength <= 750
  );
}

function incomplete(cause: string): never {
  throw new AppChannelError("citation_incomplete", "post_send", cause);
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
