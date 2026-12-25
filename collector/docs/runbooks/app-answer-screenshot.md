# App answer screenshots (API migration 086)

`APP_COLLECTOR_LONG_SCREENSHOT=off` is the default. Turning it on **does not** enable real collection or authorize a run. It allows capture on a reviewed platform/version/locale only. In `run` the image is local. In `serve` the node also uploads accepted answers' prepared images, including previously queued uploads for this node. The API keeps each image permanently; treat this as a change in what leaves the machine.

## Review before enabling

1. Keep the switch off. Confirm migration 086, API deployment, private object storage, tenant access and an upload path accepting at least 21 MiB at the gateway. No Worker change is required for screenshots. See the [API contract](../../../docx/app-channel.md).
2. Start with one reviewed Doubao binding. Add the optional `longScreenshot` **inside its private App contract**, outside Git. There is no global fallback layout. The following JSON is synthetic, not a deployable platform rule. Repeat review for every App and layout. Omit the whole section on unreviewed Apps.

```json
{
  "longScreenshot": {
    "width": 720,
    "height": 1600,
    "maxSwipes": 22,
    "question": { "id": "synthetic:id/sent_bubble" },
    "conversation": {
      "marker": { "id": "synthetic:id/chat_list" },
      "viewport": { "left": 8, "top": 160, "right": 712, "bottom": 1370 },
      "masks": [{ "left": 8, "top": 160, "right": 48, "bottom": 1370 }],
      "hide": [{ "id": "synthetic:id/account_avatar" }]
    }
  }
}
```

If the same platform contract covers several devices, replace `longScreenshot` with `longScreenshotByDevice`. Each key is the exact device ID from the bindings file, and each value is a complete layout like the object above. Use **one** of the two fields, never both. A device without an entry still collects answers but does not capture or upload new screenshots. The collector never borrows another device's layout or rescales masks. Recheck the App version, locale, physical dimensions and private regions on each device before adding it.

3. Use physical PNG pixels, not Android density-independent units. Right and bottom are exclusive. Exclude status/notification bars, fixed headers, composer, scrollbars and other conversations. `marker` must identify this surface uniquely on every frame. For native answers (see the Wenxin exception below), `question` must identify the actual question bubble, not a repeating page title; its text or description must equal the sent question apart from whitespace. Allow some space above the full question. The `completion.marker` must identify the controls below the answer. New images include the masked question box above the answer and stop before the controls. Pixels next to the question are white. Before upgrading, review the question region for private information and check that masks do not cover the text (`blank_question` if the box is uniform). Where the native text reader can confirm the first and last answer views against the collected text, their bounds further narrow the answer crop. A control starting below the crop requires a confirmed in-crop last answer view. Never expand the privacy crop to find it.
   - On split screens exclude the entire history rail from the viewport. Repeated question labels are ignored only if their horizontal bounds prove they are wholly outside the chat column. Duplicate matches inside it still block the image.
   - If a floating control appears only after leaving the end, set `conversation.scrollBottom` to a reviewed exclusive bottom above that control (at least 64 pixels below the top and strictly inside the viewport). Subsequent crops and screenshot drags use the shorter viewport. `maxSwipes` is 1–40.
   - For a translucent shadow cast onto scrolling content only, `conversation.topShadow` specifies a reviewed number of physical rows (default 0, at most 10% of the effective crop height, including `scrollBottom`). These rows do not count towards the 20% alignment requirement. At a join they are retained from the upper frame. The first view can still show the shadow: **this is not a privacy mask**. Keep fixed headers outside the crop.
4. Explicitly review `masks` (opaque white rectangles in screen coordinates) and `hide` (white out **every matching** UI element's bounds). A missing selector masks nothing. This is not OCR or automatic PII detection. Exclude private regions by crop or rectangle if their nodes are unreliable. If that is impossible, leave the platform off. Omit `longScreenshot.sources`; previous valid layouts with this field still load, but their source crops are unused. Do not remove the separate `citations` reader configuration.
5. In an explicitly authorized attended `run`, review local `answer.png` for short, long, no-source and multi-source answers. Check first/last lines, joins, redaction, duration and absence of citation panels before enabling `serve`. Do not send screenshots, UI exports or account details to logs or Git.

## Wenxin visual boundaries

`answer.method=wenxin` has no native question node. Keep the [Wenxin reader checks](app-channel-local.md#wenxin-visual-reader) and use `question: { wenxinBubble: { right, rgb, minHeight, maxHeight } }` **instead of** a text selector. Review the exclusive right edge (including the tail), six-digit RGB fill without `#`, and the range of fully visible bubble heights in physical pixels. The marker must identify the unique Wenxin WebView. Match the reader dimensions, stay inside the WebView, include the entire toolbar and use `scrollBottom` above any floating control. Omit `sources`: search results are not citations.

- Immediately after the single confirmed send into a verified empty chat with exact composer readback, the collector binds the masked bubble's geometry and pixels to that question in memory for the current attempt only. A late or unstable first render permits one read-only retry. A title, similar background colour or idle composer alone never authorizes a crop. The bubble may move vertically. Its horizontal bounds and height must match and every channel of every pixel must agree within two levels to account for WebView background texture; no row or character may be skipped. This is not OCR.
- The end frame must match the settled WebView fingerprint and unique pair of action icons used by the answer reader. Only the toolbar, not the composer below it, sets the crop end. For WebView texture noise only, a join needs at least eight distinct exact rows and 20% exact rows in the overlap before checking per-channel differences up to two levels. No animated-preview fallback. Unverified boundaries or joins omit the screenshot without resending.

## Capture and recovery

- Only the conversation is captured. The normal citation reader still checks titles, links and completeness. An accepted partial citation result does not veto the body image; a failed answer is still ineligible. Separate, specifically identified citation entries are masked. For a label inside a compact clickable row with no other text or controls, the mask includes the row's icons. Check for leftover icons at both ends during review. Inline footnote numbers embedded in answer pixels are not rewritten. An open source sheet or a persistent overlay blocks capture. On the first frame a transient Android toast allows four read-only 500 ms waits for it to disappear.
- The conversation pass begins at the confirmed end and swipes toward the sent question. A unique overlap of at least 20% is required. If a native join has no match, a second guarded capture at the same position first checks for an exact join after a delayed repaint. Otherwise it can identify a small animated preview (at most 1/3 width and 1/6 height). It must lie away from the seam, leave at least 20% stable overlap, and yield one unambiguous alignment. Only masked crops are joined, in reading order. No extra source opening or question is used.
- Safety bounds: at most 5 million pixels per device frame, 24 million retained composite pixels per attempt, and a 45-second additional capture budget checked between reads (not a hard timeout on an in-flight driver call). The node scales the whole PNG before hashing to fit 4096 × 30000 and 20 MiB, or omits it. It never truncates the answer to fit. Unconfirmed seams, unstable screens or a capture error yield no upload, not a replacement diagnostic image. Normal login, verification and rate-limit stops still apply.
- For missing images, join `app_screenshot_skipped` by `answerId` to submitted tasks. `disabled` means capture is off, `layout_missing` means no reviewed layout for the binding, `layout_mismatch` means version or locale mismatch. Count only accepted results and duplicates with a sample ID. A ready image on a stale lease is not an upload failure. Earlier versions silently skipped unconfigured bindings.
- `answer.png` is a separate private file next to `record.json`. The new `longScreenshot` field is null when unavailable. `final.png`, `failure.png`, link stops, UI dumps and videos stay local. Old pending records lacking the new field replay their original hash to preserve idempotency but never upload the old image. Historical hash-only records can still appear as `pending` on the API.
- `results` declares the final PNG's SHA-256. Only `accepted`, or a replayed `duplicate` with a sample ID, queues `screenshotUpload` in the original task state. One background sender checks the file and hash and PUTs the unchanged bytes with the same node, task, lease and `X-Content-Sha256`. `stored` and `duplicate` both finish delivery. A missing or changed file is never substituted. Task success and screenshot delivery are independent.
- Look for `app_screenshot_ready`, `app_screenshot_skipped` (fixed reason), `app_screenshot_refused` (HTTP status) and `app_screenshot_upload` (`pending`, `stored`, `abandoned`). A node restart resumes pending images after registration without re-asking. Network/server failures, 408, 429 and transport hash corruption back off from 30 seconds up to six hours, respecting Retry-After, at most 36 attempts. Node authorization stops still apply. The server enforces its upload window (normally seven days). 404/409/410/413/415 and invalid dimensions are terminal: **never re-encode a declared image**. A permanently undelivered image stays `pending` on the API.
- To pause both capture and upload, restart with the switch off. Keep the private evidence directory intact. Do not downgrade to a strict pre-086 reader with new-format records or task states; use this switch for rollback. Local PNGs are not removed by video pruning. Monitor free space.

## Historical checks before body-only capture (2026-12-16)

The following checks used the old composite format, not the new body crop.

### Doubao attended check (2026-12-16)

Three existing conversations in Doubao 16.2.0 on LDPlayer produced private PNGs: a single screen (700 × 473), a 13-frame answer (700 × 6092) and an answer with 18 sources (880 × 5104). The stored question and answer matched the native text; the source titles matched in order. The check used the real driver, list reader and screenshot renderer in an isolated copy. It did not send a question, follow source addresses, change the live contract, or test the API upload and display. Different screen sizes required different local review rules; do not reuse a single layout across sizes. Real account details and review files remain outside this repository.

### Other attended checks (2026-12-16)

One historical conversation per successful App, with temporary per-layout rules and no new prompt, external source navigation, upload or service changes. Results are local screenshot checks, not collection pass rates. Qwen was excluded.

| App                      | Local PNG  | Source check                                                                                                           |
| ------------------------ | ---------- | ---------------------------------------------------------------------------------------------------------------------- |
| Tencent Yuanbao 2.95.0   | 882 × 5357 | All 13 titles in recorded order. Retested with header shadow handling.                                                 |
| Zhipu Qingyan 3.8.9      | 878 × 5938 | All 15 titles in recorded order. A partial question at the top was not accepted.                                       |
| Kimi 3.2.0               | 520 × 2994 | Four rows visible and captured. No historical source list (`not_declared`) to compare.                                 |
| DeepSeek 2.10.0          | 720 × 5562 | All 15 titles in recorded order. Diagnostic only: the historical attempt lacked a citation URL and remains ineligible. |
| Wenxin 5.24.0.10 (trial) | 704 × 2814 | Six frames. 15 search titles matched in order for identification only; no search sheet in the PNG.                     |

For Wenxin the test took the bubble reference from the verified existing chat, returned to the settled end, then captured back to the same bubble. It did not exercise immediate post-send timing on a live account. Fresh-send binding, late rendering and stop conditions were tested with synthetic screens only. Keep the live switch off pending a fresh attended run.
