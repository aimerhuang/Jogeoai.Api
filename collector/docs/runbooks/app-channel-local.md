# App channel on local emulators (attended, explicit opt-in)

> The control-plane mode (`collector:app:serve`), which leases tasks from Jogeoai and runs
> unattended, has its own runbook: [app-channel-node.md](app-channel-node.md). This runbook covers
> the local trial (`check`, `run`, `report`, `prune`); devices, contracts and failure classes are
> the same in both.

## Status and boundary

A local script asks operator-approved questions in the Android Apps of the domestic AI
platforms on two emulators and keeps the answer, the visible sources, a screenshot and the UI
hierarchy of every attempt, and a screen recording when recording is switched on. It is a local
trial slice of the parent PRD's FR-14: nothing is sent to the control plane, and no sample
enters formal metrics.

Since v1.1 (2026-11-16) the goal is to get "ask, answer, collect" working first:

- the text sent is the approved question itself, with nothing before it (the Web channel
  dropped its prefix on the same day);
- every sample needs the complete answer and a storable URL for every
  citation when sources are present. See [Citation status](#citation-status).
- screen recording is off by default (`APP_COLLECTOR_RECORD_SCREEN`).

The attended batches `smoke-v11-20261116` and `full-v11-20261116` recorded 24 valid
samples on 2026-11-16, six each for Doubao, DeepSeek, Tencent Yuanbao and Qwen. Kimi and
Qingyan were checked in separate batches. The table summarizes the collection and source behavior observed in those trials. [Device trial records](../../.trellis/tasks/11-15-local-emulator-app-collection/research/driver-spike.md)

| Platform        | Status                    | Note                                                                                                                                                                                                  |
| --------------- | ------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Doubao          | collected (v1.1)          | answer read from the hierarchy, sources by title; the App appends its own promotion text                                                                                                              |
| DeepSeek        | collected (v1.1)          | answer by the App's copy control, sources by site and title                                                                                                                                           |
| Tencent Yuanbao | collected (v1.1)          | answer by copy, sources by site and title                                                                                                                                                             |
| Qwen            | collected (v1.1)          | answer by copy; contract without a source section (the panel stays blank on the emulator)                                                                                                             |
| Kimi            | collected (v1.1)          | answer by copy (Markdown text); two source lists: `cited` (the sources entry at the end of the answer) and `search` (web-search results behind the tool steps at its start, with the search keywords) |
| Zhipu Qingyan   | collected (v1.1)          | answer by copy (plain text; a chart is copied as its source text); sources by title and link, no site name                                                                                            |
| ERNIE           | web only, no App fallback | [Wenxin visual reader](#wenxin-visual-reader): historical trials only; keep App bindings disabled                                                                                                     |

The two example ERNIE bindings still describe the old Android 15 trial. They are not
approval to enable those devices or to reuse another device’s visual profile.
Zhipu Qingyan was enabled on 2026-11-16 after its smoke (batch `smoke-qingyan-20261116`: one
question per device, two valid samples; a first attempt was counted as sent without asking
anything, see "Reviewing a contract" on its composer). It is not part of the 24 samples above.
Kimi was enabled on 2026-11-16 after its smoke (batch `smoke-kimi-v11-20261116`). Its home
screen plays an animation that keeps the emulator's CPU busy, so run it while the host is
otherwise idle, and keep recording off for it: with recording on it stopped responding at start.

Never, in any configuration:

- hide emulator properties or change device identifiers;
- solve, tap through or automate a login, CAPTCHA or device verification;
- randomize input timing to look human;
- record the screen through the emulator console (`adb emu screenrecord`): it crashed the
  emulator process on 2026-11-16.

An App that refuses the emulator or asks for device verification is marked unavailable and left
alone.

## Prerequisites

- Node 24.22.1 or later within 24.x (WebdriverIO's declared minimum; `.node-version` pins
  24.22.3) and pnpm 10.34.5. The Appium binary runs through the `node` found on `PATH`, so
  `node -v` must report 24.
- Android SDK with `adb` on `PATH`, `ANDROID_HOME` or `ANDROID_SDK_ROOT` set, and a JDK
  (`JAVA_HOME`).
- `ffprobe`, only when screen recording is switched on.
- Both emulators running and every App logged in by hand.
- `pnpm install --frozen-lockfile` done in this repository.

The automation driver installs three helper packages on each device
(`io.appium.settings`, `io.appium.uiautomator2.server`, `io.appium.uiautomator2.server.test`).
At every session start it also relaxes the device's hidden-API policy and restores it when the
session ends. Remove the helpers with:

```bash
adb -s <serial> uninstall io.appium.settings
```

and the same for the other two packages.

## Devices

Devices are identified by AVD name, not by serial. The declared properties are in
`apps/collector/app-bindings.json`; a device whose real properties differ is not used.

Start an emulator (same arguments for both, name and port differ):

```bash
emulator -avd AI_Apps_4KB -port 5556 -no-snapshot -no-boot-anim -memory 4096 -no-metrics -crash-report-mode never
```

Every emulator start resets the time zone to the host's. Set it again after each start; the
script only checks it:

```bash
adb -s emulator-5556 shell cmd alarm set-timezone Asia/Shanghai
```

The example AVDs use `zh-Hans-CN`. Match the actual language to the reviewed contract.
If Android reports the literal `null` for `system_locales`, the inspector reads `persist.sys.locale`. An App with its own language setting (Kimi) must be
switched to Chinese inside the App.

Run batches while the host is otherwise idle. Under host load the Apps start slowly and Android
shows "isn't responding"; the script answers that dialog with "wait" at most five times during a
start and then counts the App as crashed.

## Private directories

Both must be absolute, outside every Git checkout, and contain an `aivc/` path component.

| Variable                     | Content                                                              |
| ---------------------------- | -------------------------------------------------------------------- |
| `APP_COLLECTOR_EVIDENCE_DIR` | batches, records, screenshots, videos if recorded, the send ledger   |
| `APP_COLLECTOR_CONTRACT_DIR` | one reviewed contract per platform, `<platformCode>.json`, mode 0600 |

Screenshots and videos show the screen as it was, including an account nickname or avatar.
They stay in the evidence directory and are never uploaded or committed. Do not open the
evidence directory while a batch runs. An optional [long screenshot](app-answer-screenshot.md)
can also be reviewed locally with `run`; only `serve` can upload that separate masked file.

Limits are counted from the ledger in the evidence directory. Always use the same directory;
a second directory starts a second ledger.

Optional settings (collection timeout, recording size and bit rate, Appium port, tool paths,
free-space floor) and their defaults are defined in `apps/collector/src/app-channel/env.ts`.

## App read options

Each setting accepts `on` or `off` and defaults to `off`. Set the desired variables in the
process environment before starting a trial or resident node. Restart the process after changing
them. Real-device comparison requires separate approval.

| Variable                          | Effect when enabled                                                                                                                                          |
| --------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `APP_COLLECTOR_TARGETED_READS`    | Uses native presence checks and binds a source card to a live element immediately before tapping it.                                                         |
| `APP_COLLECTOR_REUSE_SESSION`     | Reuses an Appium session on the same device across tasks. Each task verifies the installed App version and gets fresh element handles and screen dimensions. |
| `APP_COLLECTOR_EARLY_BACK_RETURN` | Continues as soon as the expected screen is visible after Back. Consecutive Back presses stay at least two seconds apart.                                    |
| `APP_COLLECTOR_SINGLE_ACTIVATION` | Activates the App once before the question when recording is off. With recording on, the recorder starts between the two activations.                        |

## Screen recording

`APP_COLLECTOR_RECORD_SCREEN` is `off` by default; set it to `on` to record every attempt.

- `off`: no recorder is started and `ffprobe` is not needed. A record's `video` is `null` and a
  valid sample needs the completion screenshot only. A recorder left on a device by an earlier
  run is not ended. The free-space floor is still checked before a batch.
- `on`: every attempt is recorded inside the emulator into `<answerId>.mp4`
  (`APP_COLLECTOR_RECORD_SIZE`, `APP_COLLECTOR_RECORD_BIT_RATE`), `ffprobe` checks the video, a
  question is not sent without a running recorder (`recording_failed`), and a sent question whose
  video is missing, unplayable or too short is `evidence_incomplete`. An App whose start screen
  is animated can stop responding while it is recorded (Kimi, driver-spike.md section 15).

Records written with recording on, including those of v1.0, are read as before by `run`
(resume), `report` and `prune`.

## Commands

```bash
pnpm collector:app:check
```

Read-only check of every binding: device online, declared properties, App installed, installed
version equals the reviewed one. With `APP_COLLECTOR_CONTRACT_DIR` set it also opens each App to
look for the logged-in marker, and it may tap "wait" on Android's "isn't responding" dialog.
Never run it with a contract directory while a batch is running: it opens Apps on the same
devices. With a contract directory, an enabled binding whose platform has no valid contract
fails as `app_contract_unverified`; disabled bindings are reported with their reason and do not
fail the check.

```bash
pnpm collector:app:run --batch <id> [--platform <code>]... [--device <avd>]... [--question <text>]... [--limit <n>]
```

Runs or resumes a batch. A question × platform cell that already has a valid record is not
asked again. Questions come from `COLLECTOR_APPROVED_QUESTIONS_FILE` (with
`COLLECTOR_TENANT_ID` and `COLLECTOR_EXPECTED_PROJECT_ID`), or the built-in four smoke
questions when the file is unset. The script sends the question verbatim and records it in both `sentText` and
`questionText`. Older v1.0 records retain the prefix used at collection time.

```bash
pnpm collector:app:report --batch <id>
```

The report counts, per platform, the valid samples by the state of their sources (`read`,
`absent`, `unreadable`, `not_declared`). Samples written before v1.1 have no such state and are
in none of the four.

```bash
pnpm collector:app:prune --days 30
```

Deletes videos past the retention period. Records without a video are left as they are.

Exit codes: 0 finished; 1 usage, configuration or environment problem; 2 for `check`, an enabled
binding fails the self-check, and for `run`, no binding in scope can work and nothing was
attempted; 3 `run` was stopped by a signal.

## Limits

`collector:app:run` combines the [terminal send limits](app-channel-node.md#terminal-send-limits)
(default 300 s per device and 120 s per platform, plus 0–60 s for load spreading) with
the binding file defaults below. The latest deadline wins. Only dispatch is delayed;
input timing stays unchanged. Both sets of limits use the persistent send ledger.

| Level                      | Minimum interval | Hourly          | Daily           |
| -------------------------- | ---------------- | --------------- | --------------- |
| one binding (device × App) | 100 s            | none by default | none by default |
| one platform, both devices | 30 s             | -               | none by default |

`app-bindings.json` accepts `minIntervalSeconds` (minimum 60 s per binding and 10 s per
platform), optional `hourlyQuota` and `dailyQuota` per binding, and `dailyCap` per platform.
For `collector:app:serve`, the terminal limits and the API's device interval apply, not this table. See the
[resident node runbook](app-channel-node.md).

A question counts as sent from the moment before the send tap, also when the attempt then
fails. A rate-limit notice stops the binding for the rest of that day.

## Wenxin visual reader

**Historical procedure only.** The [2026-12-23 API routing decision](../12-19-web-camoufox-cn/default-channel-routing.md)
limits `ernie` to web collection. Do not enable App bindings or run App trials or backfills.

On 2026-12-15 an attended LDPlayer retest (Wenxin 5.24.0.10)
used the reader on five existing chats, not a fresh send or a control-plane lease.
All five answers matched ignoring whitespace (three exactly) and all 85 search titles
matched in order. Three lists finished the link pass without assistance. The reader
obtained 19 addresses before any interruption in each list, plus nine on a separate
continuation after an operator-confirmed return from a site prompt. A verification
screen stopped another list; two rows were not opened. All 27 previously reviewed
addresses matched by position, with one additional address. This is not a production
success rate. The embedded WebView still has no answer nodes. For optional answer
screenshots see [Wenxin visual boundaries](app-answer-screenshot.md#wenxin-visual-boundaries).
Search sheets stay out of the image; do not use the native idle control as its bottom.

1. Review `com.baidu.newapp` with a person present. Keep the private `ernie.json` and
   any images outside Git. Only an exact version and locale match with a non-future
   review is accepted. Use the dimensions of the actual foreground chat screenshot, not
   the emulator's configured resolution. On 2026-12-23 the same version opened in landscape
   rather than the previously reviewed portrait layout. If `wenxin_viewport` occurs, first
   check for an update dialog or open drawer, then compare the unobstructed WebView and
   screenshot to the reviewed orientation. Re-review both glyphs, search capsule and body
   crop together; never just swap width and height or weaken the guard. See the
   [local verification](../12-19-web-camoufox-cn/verification.md#文心一言主备渠道复核2026-12-23).
   The private inventory must use that reviewed version.
2. `loggedIn.open` is a single tap on the top-left drawer (skip if already open).
   Require a positive member marker there. `newConversation.steps` taps **新建对话**
   and should wait for the new-chat title. Declare a literal `emptyMarker.text` greeting,
   the login blockers, the input and send controls. Old messages, an existing draft, a
   missing greeting, or a send control outside the composer must not result in a send.
   Only the default chat mode is supported. Never automate account verification.
3. `completion.marker` identifies the idle composer control, not the visually similar
   button one position left during generation. Leave `completion.reveal` empty. Set
   `answer.method` to `wenxin`, with `width`, `height`, `size` (square crop, 16–80 px),
   `copy` and `companion` (each `{ x, mask }`), `search` (`left`, `right` exclusive,
   `height`) and `maxSwipes` (1–30). Crop the copy and adjacent audio glyphs at the
   same top edge. `x` is the crop's left edge. A mask is the base64 encoding of one
   byte per pixel, row-major, 1 for mean RGB below 170, 0 otherwise. Review the light
   search capsule on that same row. Recalibrate after changes to version, theme, size
   or density. Never commit a production mask or use a fixed answer Y coordinate.
4. The reader requires a unique row and two stable WebView frames. It tolerates a
   one-pixel difference between icon baselines, a narrower right-aligned capsule and
   late favicon updates. It checks the row again before tapping. Only a blank search
   region skips the panel. Match the count in `搜索网页N条` using overlapping pages;
   **keep repeated titles in order**. An ambiguous final order or a gap fails the read.
   The clipboard must change and remain stable; never resend on error.
5. This is a search list, **not a citation list**. Omit `citations`; the local record
   uses `citationsStatus=not_declared`. A positive panel reports web search on. The
   `searchPages` title array remains readable in old and new records. New records also
   have `searchPageDetails`, one row per original position (1-based). For example:

   ```json
   { "position": 1, "title": "Example", "url": null, "urlStatus": "missing", "method": null }
   ```

   A found row has `urlStatus: "found"` and `method: "address_bar"` or `"copy_link"`.
   Missing means **not obtained**, including unvisited rows. Neither titles nor URLs
   become citation or query fields in the submission. If actual attributed citations
   appear, stop and review a new contract.

6. To opt in to opening third-party articles **after** collecting the answer and titles,
   add `answer.links` in the private contract and review `blockers.challenge_required`
   (at least one marker required). Omit `links` for no page visits. Start with
   `{"maxPages":1,"shares":[]}` for native addresses only. `maxPages` bounds the
   first 1–50 rows; check device and lease time budgets before increasing it. The
   reader reopens the list, aligns the whole visible sequence, rechecks the position
   and taps only within the observed row. A non-unique match stops enrichment.
   It checks the foreground package and `BrowserActivity` before browser actions.
   Complete native top-bar URLs are read twice, never extracted from article text.
   Supported paths include Baike items, Sohu articles, Zhihu columns/questions and
   SMZDM posts. A Baike item must also contain the normalized title in its item name.
   Reject truncation, sign-in, unknown domains, and stale copies; remove query and
   fragment from accepted article addresses. No URL is built from the title.
7. For Baike or Sohu pages without an exposed address, review the page and the
   website's **复制链接** menu on the target device. Never select a recipient or
   launch a sharing App. Use two private full-screen PNGs, not resized screenshots.
   From the collector root, run the following offline helper. Each rectangle is
   `x,y,width,height` in pixels (16–512 px per side). The first two are the site
   logo and Share button on the page; the last is Copy Link on the menu. Center
   the two button rectangles on their respective safe tap targets.

   ```text
   pnpm exec tsx apps/collector/scripts/wenxin-share-profile.ts <baike|sohu> <page.png> <menu.png> <logo-rect> <share-rect> <copy-rect>
   ```

   Review and add the output object to `answer.links.shares` (up to four profiles).
   The helper only prints geometry and SHA-256 hashes of row-major RGBA crops; it
   neither edits contracts nor contacts a device. Keep profiles and screenshots
   outside Git. Both page crops must match twice and the menu's Copy Link crop
   must appear only after the Share tap and match twice. A copied URL must change,
   settle and belong to the matched site. Unknown layouts yield missing addresses,
   not blind taps. A blocker, unexpected foreground or unconfirmed return to the
   list stops the attempt; already captured text and rows stay local for diagnosis.

8. After operator approval, run `collector:app:check` and an attended, one-question
   `collector:app:run --batch <id> --device <id> --platform ernie --limit 1` using
   the existing private ledger and an isolated enabled binding, not a second node on
   a busy device. Verify long and short answers, no-search, search count, repeated new
   chats and account memory before rollout. The backend seed `ernie.consumer_app` is
   disabled (`APP_CONTENT_UNREADABLE`); the emulator-rejection restore endpoint does
   not enable it. Entry approval and node rollout are separate operations. Do not
   enable the entry if the consumer requires complete citation URLs. To stop a trial,
   disable its binding without deleting evidence or clearing manual stops.

## Reviewing a contract

A reviewed guide overlay may declare `dismiss: { "back": true }` only with a unique marker
that has a resource ID and an exact text or description. The target App must be in front before
and after the action. A login or verification blocker takes precedence; no generic Back fallback
is used. If composer read-back differs, the collector waits one lookup interval and checks once
more before any send intent. It does not retype; a persistent mismatch prevents sending.

A contract describes one App version in one language: how to open a new conversation, the
composer, what marks a finished answer, how the answer and the sources are read, and which
screens block. The schema is `apps/collector/src/app-channel/contract.ts`; the repository holds
only synthetic fixtures.

- Review on the real App with an authorized account. A contract is valid for the listed App
  versions only and does not expire with time; after an App update the binding stops until the
  contract and `reviewedAppVersion` in the bindings file are reviewed again. A screen that changes
  within the same version fails as `app_contract_changed`. Until 2026-12-09 a review also expired
  after seven days; that rule was removed.
- Prefer resource IDs. A blocker marker that is only a text can match answer text. The same
  holds for a `panel` marker that is only a text: after a failed source read every path's
  panel marker is looked for, and one that also occurs in the answer fails the attempt.
- Leave a blocker list empty when the screen was never seen. Do not invent markers.
- For two reviewed welcome layouts on the same App version, declare `newConversation.emptyMarker`
  and `alternateEmptyMarker`. Either positive marker is sufficient, but every `emptyWhenAbsent`
  check must still pass. Never use a generic input field as proof of an empty conversation.
- On Doubao, a collapsed editor may report an ellipsis and padding instead of the full input.
  After switching from voice to text, tap the reviewed editor in `composer.prepare`. Never
  bypass text comparison. Declare only the rating dialog's own close control in `popups`;
  live verification and its agreement screen belong in `blockers.challenge_required`.
  Roll out the updated reader before installing a private contract with new keys.
  On 2026-12-15, the local LDPlayer node moved from Doubao 15.9.0 to 16.2.0 (16020040).
  The existing selectors still worked: a draft was read back and cleared without sending,
  and an earlier answer and all 30 source titles matched in order. Only the first source
  was opened to check link copying. This did not verify all URLs or a new submission.
  Only the private contract version, review time and six binding versions changed.
  One previously challenged binding remained stopped; a version check is not a login check.
- A notice the App writes in place of an answer goes into `completion.notices`, not into
  `blockers`: `as: "rate_limited"` for an account that gets no more answers today,
  `as: "declined"` for a question the platform did not answer this time (a queue). Notices are
  looked for only while waiting for the answer to the question just sent, so the same words
  left in an older conversation never stop a binding. Match the whole notice with `textMatches`
  and `className`, not a word such as "upgrade" that an answer can contain. Kimi 3.1.8 writes
  both kinds as plain text views (11-19).
- On Qwen, an exact `text` marker on a `declined` notice also rejects a full copied
  answer equal to that text. A quotation within a longer answer is not an exact match.
  A mobile login form belongs in `blockers.login_required`, not in `popups`.
- `newConversation.restoreSources: {}` opts into recovery **before** starting a conversation.
  Yuanbao also runs this check without the key. A reviewed panel alone can remain open
  over the chat. Close it using its declared control or up to three declared Back presses,
  checking the foreground and blockers each time. Do not send if it stays open.
  A reader requires its page marker and an embedded WebView (including Yuanbao's reviewed
  Tencent WebView). Close the reader first, then the list. For a reviewed reader
  that lost its toolbar, `orphanTitleSha256` may hold the SHA-256 of the exact title in
  UTF-8. Only a nested, non-interactive WebView with that sole label can trigger one Back
  on a path that declares Back. Never use an arbitrary WebView as a dismissal marker.
  Keep digests and reviewed contracts private. Upgrade the reader before enabling the key;
  restore the prior contracts before rolling back the reader.
- Copying an answer polls up to five times for a nonempty value different from the prior
  answer and last source link. Yuanbao and Qwen also compare the clipboard immediately before
  tapping copy. An unchanged value fails the attempt; there is no second send.
- `completion.awayFromEnd` names a control that is visible while the last row is covered.
  Configure a matching `completion.reveal` action. A visible completion marker alone then
  cannot end the scan or authorize a copy, including after the source list was closed.
- Where the App states the number of sources, declare `citations.count`. A mismatch makes the
  list `unreadable`. For a required citation list this fails the attempt. The number is taken from
  the view's text or, when it has no text, from its content description.
- An App that draws its own screen (Zhipu Qingyan 3.8.7) gives its views no resource ID, puts
  every text into the content description, and shows its controls as image views without any
  label. Four selector conditions are for such screens:
  - `descMatches`: as `textMatches`, for the content description. Use it instead of
    `descContains` for anything that could also be a sentence: the answer is in the
    descriptions too, and "这3个来源" contains "个来源".
  - `clickable` (`true` or `false`): whether the view reacts to a tap. It tells a switch from a
    table cell with the same words.
  - `unlabeled: true`: the view has no text, no content description and no resource ID. It
    cannot be combined with an `id`, text or description condition.
  - `row: { "size": n, "at": k }` (`size` 2 to 6, `at` from 0): of the views that meet the
    selector's other conditions, those with the same top and bottom edge form a row; the view
    is the `k`-th from the left of a row of exactly `n`. A row of one more or one fewer does not
    match. "The first of the three icons below the answer" is
    `{ "className": "android.widget.ImageView", "unlabeled": true, "clickable": true, "row": { "size": 3, "at": 0 }, "pick": "last" }`.

  `unlabeled` and `row` need `className`. The device is asked for the views of that class (and
  `clickable`), and both conditions are then applied to what it returns, so such a lookup
  reads five attributes per candidate view; keep the class narrow. `row` cannot be used in
  `answer.end`, `itemTitle`, `searchQueries.after` or `searchQueries.exclude`.

  Look at every screen the selector is used on, not only the one it was written for: on
  Qingyan's home screen the first row of two icons is the composer's (attach and send), in a
  conversation it is the top bar's (new conversation and more). A step that taps "the first of
  a row of two" therefore carries `unless` with a view only the home screen shows.

- A text that the input reports back is not proof that the App has it. Qingyan's input takes
  a text only while it has the keyboard: set without it, the field's view reports the text
  while the App still shows its placeholder, and the icon at the right of the composer still
  switches to voice input. So `composer.prepare` taps the input first, and `composer.send` is
  what only the send icon is: the one image view that has no label and does not say that it
  takes a tap (`"clickable": false`, default `pick`). With the text missing there are several
  such views or none, and the attempt fails before anything is counted as sent. When reviewing
  a composer, type a text through the driver and look at the screen, not only at the readback.
- A selector that names one view (default `pick`) and finds several is given the step's time
  to find one, like a view that is not there yet; matches that stay are `selector_ambiguous`.
- Before a step that taps a view by class and place, wait for a labelled view that only the
  App's own screen shows (`{ "waitFor": S }`): such a selector fits a view of any screen, a
  login screen included, and Qingyan's contract declares no blocker markers.
- Where a source card is one view that describes itself (title, snippet lines and link as the
  lines of its content description), declare `cards.from: "desc"`. A slot with `many: true`
  takes every line between the slots before it and the slots after it, which are fitted from
  the end of the card: `[{ "name": "title" }, { "name": "snippet", "many": true, "optional": true }, { "name": "url", "pattern": "https?://\\S+" }]`.
  A template takes one such slot at most; it has no pattern, is not `title`, `site` or `url`,
  and every other optional slot of the template then needs a pattern. Keep the link required
  where every card shows one: a card without it does not fit, the count check then fails, and
  the list is left out instead of saved short.
- A selector can take `textMatches`: a regular expression that the whole text of the view must
  match, for a text with a changing part (`"使用 \\d+ 个工具.*"`). It is not a search inside
  the text. On the device the pattern is a Java one, with `.` also matching a line break;
  exported hierarchies are matched the same way. Keep to syntax that means the same in Java and
  JavaScript: `\d`, `\w` and `\b` differ for non-ASCII text, so write `[0-9]` for a digit. A
  pattern that does not compile, or that ends with a backslash, rejects the contract.
- `citations.entrySwipe` bounds the swipes that bring the source entry on screen, one at a time,
  with `max` up to 40. An entry at the start of a long answer needs many; an entry that is not
  reached is recorded as `absent`. The optional `stopWhenUnmoved` (2 to 10) ends the search
  once that many swipes in a row left the exported hierarchy unchanged. Leave it out where a
  whole answer sits in one text view, whose hierarchy stays the same while it scrolls (Doubao):
  there the search would stop inside the answer.
- Where the entry opens a screen in between instead of the source list (the tool steps of an
  answer), declare `citations.via`: `panel` (visible while that screen is open), `item` (the
  rows that lead to a source list), `close` (a control, or `{ "back": true }`), and optionally
  `queryPrefix` and `maxItems` (1 to 10, default 5). The rows are taken from the screen once it
  has come to rest, without scrolling it, each text once. Each is tapped as the view `item`
  finds with that text, after a look for a crash or a blocker; its list is
  read as `citations.panel` describes it and closed with `citations.close`, which must lead back
  to the screen in between. The lists are joined, and a source with the same title, site and URL
  is kept once. A row whose text starts with `queryPrefix` gives a search keyword (the rest of
  the text). No row means `absent`; at least one row sets the web-search state to `on`. `via`
  cannot be combined with `count`. A read that fails here uses the causes below:
  `source_panel_not_opened` when either screen does not open, `source_panel_not_closed` when
  either does not close or a list does not lead back; the clean-up leaves the list first, then
  the screen in between, and no sample is saved while one of them is still on screen. Once
  the screen in between was opened, the end of the answer must be back on screen whatever the
  source status, else the attempt fails `answer_end_not_visible`. With `via`
  the record holds the sources in the opened rows. When `maxItems` leaves rows unopened,
  the record marks `citationsPartial: true`.
- Where one answer shows several source lists behind different entries (the sources it cites
  at its end, the pages its search steps returned at its start), `citations` can be an array of
  2 to 3 paths instead of one object. Each path is a whole `citations` object (its own `entry`,
  `panel`, `close`, and `via`, `count` or `entrySwipe` where needed) plus a required `label`:
  a lowercase letter followed by lowercase letters, digits or `_`, at most 20 characters, unique
  in the array: `[{ "label": "cited", ... }, { "label": "search", ... }]`. A single object takes
  no `label`. The paths are read in the order written; put first the one whose entry is on
  screen when the answer completes. A path whose read fails is left out, its screens are
  closed, and the next path is still read. After a path that failed, or one that went through
  a screen in between (`via`), the end of the answer must be back on screen before the next
  path begins, else the attempt fails `answer_end_not_visible`; the next entry is then looked
  for from the end of the answer, so an entry elsewhere needs its own `entrySwipe`. In the record, `citations` holds the lists one after
  the other and every source carries `list` (the label of its path); a source that two lists
  show is kept once per list. `citationLists` records the label, status, count and any issue
  for each path in order. Set `searchResultsOnly: true` on a labeled path that lists search
  results. The record retains that flag, and the node excludes those rows from the citations
  it submits. The search keywords of all paths are merged, each once. A contract
  with a single `citations` object writes neither `list` nor `citationLists`, and keeps its
  keyword line as the panel shows it, a repeated keyword included.
- In a card template, require at least one `title`, `site` or `url` slot. A source can have
  a site or URL and a null title.
- In a card template, `cards.sameHeight: true` states that the cards of the list have one
  usual height. A card less than nine tenths as tall as the height most cards of the same
  export have (counted among the cards that have a card on either side; all of them when the
  export holds one or two) is then the half card at an edge of the list and is not read. The usual height is
  the measure, not the tallest: real cards differ by a pixel of rounding and the first and last
  card of a list carry its padding (Kimi 3.1.8: 105 px, one of 104 px, 126 px at both ends).
  Declare it where the template has an optional slot: a half card showing only its title
  otherwise fits as a source without a site and is read again, whole, after the next swipe. Do
  not declare it for a list whose cards really differ in height: the shorter ones would never
  be read.
- Where the end of the answer has to be brought back after the sources were read from the
  start of the answer, `completion.reveal` must work from there. An App's jump-to-end button
  can be hidden while the screen has not moved for a while (Kimi 3.1.8), so swipe once before
  tapping it: `[{ "swipe": "up", "count": 1 }, { "tap": S, "optional": true, "timeoutMs": 1500 }]`.
- Where suggested follow-ups appear below the answer without an ID, declare `answer.end`.
- With the hierarchy read method, `answer.question` is required: what tells the bubble that
  shows the sent text from the answer's text views. Its conditions are `id`, `className` and
  `withoutDesc: true` (the view has no content description); it is compared with exported
  hierarchies only. A contract without it is rejected (`app_contract_unverified`) and nothing is
  sent. By its text alone an answer line that repeats the question could be taken for the bubble
  while the real one is scrolled off screen, and the saved answer would start after that line.
  Doubao 15.7.0 gives neither view a resource ID; its answer view carries its text as content
  description and the bubble has none, so its contract uses
  `{ "className": "android.widget.TextView", "withoutDesc": true }`.
- Bring the end of the answer on screen with the App's own scroll-to-end control when it has
  one; some answer controls sit under the App's shortcut bar until then.
- An App whose deep thinking can be switched, with a visible marker for either state, can
  declare `answerModes` (`fast` and `deep`, each with `ensure` steps and a `confirm` marker).
  Only the resident node uses it, for a leased task that names a mode; the local trial never
  touches the switch. The section, what to establish on the device first and the upgrade order
  are in the [resident node runbook](app-channel-node.md#answer-mode-deep-thinking).
- Do not send a question only to discover selectors more than once per App. A discovery
  attempt is recorded as a failed attempt and counts against the limits.
- Where the source panel lists titles only, `links` in a source path has every source opened to
  read its link through the App's own share sheet: the title is tapped, the page it opens is
  shared with "copy link", the clipboard is read through the driver, and the page is left for
  the panel again. Doubao 15.7.0 (task 11-24, real device): a title opens the App's own page
  without an address bar; its top bar has a share control, and the share sheet has "复制链接".
  The values below are illustrative; review them on the App before you write them:

  ```json
  "links": {
    "page": { "id": "com.larus.nova:id/btn_back" },
    "share": { "id": "com.larus.nova:id/btn_share" },
    "copy": { "text": "复制链接" },
    "close": { "back": true },
    "budgetSeconds": 180,
    "unwrap": [{ "host": "link.wtturl.cn", "param": "target" }],
    "dropParams": ["use_xbridge3", "loader_name", "need_sec_link", "sec_link_scene", "theme"],
    "systemShare": {
      "package": "com.android.intentresolver",
      "copy": { "id": "com.android.intentresolver:id/copy" }
    }
  }
  ```

  - With `links`, the collector opens the matching `itemTitle` view or the clickable card
    described by `cards`. On a path with `inlineFootnotes`, it reads each numbered badge's
    native sheet and opens the sources missing URLs in that sheet. If closing an article
    returns directly to the answer, it checks the enclosing text and badge again before
    reopening the sheet. A `via` path reads panels reached through intermediate tool rows
    and cannot declare `links`.
  - For an in-App reader, optional `links.loading` identifies its progress indicator. If the
    share sheet offered no copy control or returned non-link text, the existing retry waits up
    to two step timeouts (20 s by default) for loading to finish before looking up Share again.
    A transient empty clipboard is not a new URL. `reopenFromAnswer: {}` allows recovery when
    the reader returned to the completed answer: the same source entry and original list must
    match before reading continues.
  - A reviewed `links.browserAddress` rule can read the focused address field in the
    declared browser. Its optional `open` selector identifies the article's browser button.
    Omit `open` when tapping the source itself brings up the default browser or Android's
    chooser. For DeepSeek, the collector first checks the foreground Android chooser and
    reads its current VIEW request twice via the locked device's `dumpsys activity activities`.
    The resumed activity, launching package and reviewed chooser controls must match. Only a
    stable, storable public link is used; task history and raw dumps are not saved. This path
    closes the chooser without visiting the page. Otherwise the ordinary browser path applies:
    select the reviewed browser for this visit only. Never proceed through a certificate warning.
    DeepSeek also accepts this direct route when `open` is configured. It cancels only the
    reviewed redirect prompt, waits for the reader or external handoff, then reads the
    focused address twice. On return it waits for the App, closes the reader if present,
    and reopens the original entry only on the completed answer if the list disappeared.
    It locates the expected row against the original ordered list before continuing.
  - On LDPlayer, source actions share the same tab cleanup, including a source row,
    share action or footnote that opens the built-in browser directly. The collector
    records the browser's live tabs before the source action. After reading an address,
    it uses the native tab switcher to preview the matching card and verify its browser
    target before closing it. In portrait or landscape, cards with the same title also
    require a second identity check after the switcher re-centers. This covers sources
    that redirect to an external registration page.
    If closing a known new tab fails, the reader keeps the address and stops opening
    further sources for that answer. A reused tab, or a tab whose ownership cannot be
    established after a cold browser start, stays open.
  - `budgetSeconds` accepts 30 to 600 seconds and defaults to 180. For required citation lists,
    the link reader renews this time after collecting a source address. A long list can therefore
    take more than one budget to finish. Search-only lists share one budget across the link read.
  - `unwrap` and `dropParams` restore the source's own address from the copied text, offline:
    the App can wrap the address in a redirect of its own (`target` holds it, URL-encoded) or
    append parameters of its own after the source's. Only the listed parameter names are
    removed; one wrapper layer is undone. Nothing is fetched and no short link is followed.
  - The clipboard is read through the driver only. Bringing another App to the front, even for
    a moment, closed Doubao's page and the panel behind it.
  - Android's clipboard preview covers the lower left of the screen for a few seconds after
    every copy, which is where the share sheet's "copy link" sits. The script waits for the
    sheet to stop moving before it taps, checks that the clipboard changed, and taps once more
    if it did not.
  - The same preview also swallows a swipe made while it shows (real device, 11-25: right after
    "copy link" a swipe left the source list where it was; the same swipe some 12 s later
    scrolled it), and it can hide the views under it. Before the read ends because the list no
    longer moves while sources are left, the script waits once for the preview to go and swipes
    once more; only a list that still does not move ends the read.
  - `systemShare` (optional): for some sources the page's share control brings up Android's own
    share sheet instead of the App's (smoke 11-25, Doubao 15.7.0, Android 15:
    `com.android.intentresolver`). Between the share tap and the clipboard read that package
    may be in front, and its copy button is used. Without `systemShare`, or when its copy fails,
    the collector leaves the sheet and records `share_external`. A missing URL after the
    last attempt counts against the answer's link coverage.
  - An App outside the packages declared for this step that comes to the front during the link read
    is left with the back key, at most twice, and the source gets `left_app`. A blocker or a
    system dialog is looked for first and keeps its own class; the back key is never pressed on
    one. An App that will not give way is `app_crashed` as before.
  - Without `links`, the collector uses the addresses supplied by the panel. If a required
    citation panel supplies only titles, the required URLs are missing and the attempt fails.

## Failure classes and what to do

| Class                                      | Meaning                                                                | Action                                                                                                                  |
| ------------------------------------------ | ---------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------- |
| `device_offline`, `device_config_mismatch` | device gone, or time zone/language/version differ                      | restart or correct the device, run `check`                                                                              |
| `app_crashed`                              | App left the foreground or stopped responding                          | usually host load; rerun when idle                                                                                      |
| `login_required`, `challenge_required`     | the App asks for login or verification                                 | do it by hand in the emulator                                                                                           |
| `rate_limited`                             | the App showed a rate-limit notice                                     | binding rests until the next day                                                                                        |
| `emulator_rejected`                        | the App refuses the emulator                                           | platform is marked unavailable; do not work around it                                                                   |
| `app_contract_unverified`                  | contract missing, dated in the future, or for another version/language | review the contract                                                                                                     |
| `app_contract_changed`                     | the screen is not what the contract describes                          | the log line `app_attempt_failure_cause` names the check; review with `failure.png`, `ui.xml` and the video if recorded |
| `citation_incomplete`                      | list incomplete, under 80% usable links, or result limit exceeded      | check the cause in `app_attempt_failure_cause` and the source rows in the local record                                  |
| `collection_timeout`                       | no finished answer within the time limit                               | check `failure.png` and `ui.xml`, and the video if recorded                                                             |
| `recording_failed`                         | recording is on and the recorder did not start; nothing was sent       | check the device                                                                                                        |
| `answer_mode_unconfirmed`                  | a leased task's answer mode was not confirmed; nothing was sent        | see [Answer mode](app-channel-node.md#answer-mode-deep-thinking); review the contract's `answerModes`                   |

A `collection_timeout` whose `app_attempt_failure_cause` is `platform_declined` ended early on a
declared `declined` notice: the platform did not answer, the binding keeps working, and in
control-plane mode the task goes back to the queue for another device. A `rate_limited` with cause
`notice_rate_limited` came from a `rate_limited` notice after the send.

A record with status `evidence_incomplete` was sent but its completion screenshot could not be
taken or, with recording on, its video is not usable; the cell is collected again on the next
run.

Causes of `app_contract_changed` that protect the data rather than point at a changed screen:

| Cause                    | Meaning                                                                                                                                             |
| ------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------- |
| `answer_empty_or_echo`   | nothing was read, or the answer is the question itself (spaces are not compared: Apps re-space the text they show)                                  |
| `clipboard_unchanged`    | the copy control gave the same text as the previous copy on that device: the tap probably missed                                                    |
| `answer_end_not_visible` | the end of the answer could not be brought on screen (also after a source read that failed and left its panel open), so nothing was copied or saved |
| `answer_list_not_moving` | scrolling back to the question changed nothing eight times in a row                                                                                 |

None of these saves a sample. Two identical answers in a row on one device (a canned refusal)
also end as `clipboard_unchanged`.

## Citation status

Each valid record describes how its sources were read in `citationsStatus`.

| Status         | Meaning                                                                                            |
| -------------- | -------------------------------------------------------------------------------------------------- |
| `read`         | at least one source, and as many as the App states where the contract declares a count             |
| `absent`       | the answer shows no source entry, or the App states that there are none                            |
| `unreadable`   | an entry was visible but its list could not be read whole; local evidence may retain observed rows |
| `not_declared` | the platform's contract has no source section                                                      |

An `unreadable` record carries the cause in `citationsIssue`, and the log has one
`app_citations_unreadable` line with the same word:

| Cause                      | Meaning                                                                             |
| -------------------------- | ----------------------------------------------------------------------------------- |
| `source_panel_not_opened`  | the entry was tapped but the panel did not show                                     |
| `source_list_empty`        | the panel opened but no source could be read                                        |
| `source_list_still_moving` | the list was still scrolling when the allowed swipes ran out                        |
| `citation_count`           | the number read differs from the number the App states; the log line carries both   |
| `source_panel_not_closed`  | the panel stayed open after the read                                                |
| `driver_<kind>`            | a driver command failed during the read; the log line names the command             |
| other words                | the contract check that failed during the read, for example `required_view_missing` |

An unreadable required citation list fails the attempt. A search-only list can retain
`unreadable` status in local evidence. If the panel is still visible, cleanup uses its
close control, then the back key, with at most three presses. The attempt fails when the panel
is still on screen after that or shows up later,
or the end of the answer does not come back (`answer_end_not_visible` in all three cases; with
the panel open nothing is copied and no sample is saved, also when the answer controls are still
in the hierarchy under it), or the answer cannot be read. A login, verification, rate-limit or
emulator notice that shows during the source read keeps its own class and stops the binding as
before; the back key is not pressed once such a notice is on screen.

For Yuanbao in copy mode, an optional reviewed `searchState.processPanel` rule reads
labeled terms in the process sheet after the answer and cited sources have been read.
Configure the exact `summary` text, `expand` and `detail` descriptions, `panel` heading,
`count` and `query` full-line patterns (one capture group each), and `maxSwipes` (1-40).
Use the tool summary directly after the current question. Check the number of search rows
before deduplication; never use the reference count or card titles as queries. A missing
or mismatched list yields `unreadable`. The collector must return to the end of the answer.
Do not enable this rule on other platforms or with `queriesNotExposed`.

A reviewed `citations.searchQueries` rule uses exactly one of `selector` and `after`.
Its optional `emptyMarker` identifies an explicit zero-keyword message. The local record
keeps the observed terms in `searchState.searchQueries`. Its `queryAvailability` records
`available` for observed terms, `empty` for confirmed zero and `unreadable` for terms the
configured rule could not read. Set `searchState.queriesNotExposed: true` in the private
contract only after confirming that the App version does not expose terms. Otherwise
missing evidence remains `unknown`. With several lists, terms read from one survive a
failure in another.

Where the contract declares several source lists (an array of `citations` paths), each list has
its own status in `citationLists`: `read`, `absent` or `unreadable`, with the cause in `issue`
and `count` 0 for a list that was not read. `citationsStatus` then describes all of them
together: `read` when any list was read, else `unreadable` when any was (`citationsIssue` is
the cause of the first such list), else `absent`. So a `read` record can still have a list that
is `unreadable`. If other lists yielded sources, `citationsPartial: true` flags that gap.
Check `citationLists` before comparing source counts. The
`app_citations_unreadable` log line names the list in `list`. The clean-up after a failed list
closes that list's screens only, and the checks above hold for the screens of every list: a
crash or blocker fails the attempt and stops the remaining lists, and no sample is saved while
a screen of any list is still open. The report counts by `citationsStatus` only. A `citation_incomplete`
record preserves the observed rows, list states and `citationFailureCause`.

### Links read by opening sources

With `links` in the contract, the collector reads the whole list and checks its count before
opening individual sources. It keeps URLs already supplied by the panel. For a
missing URL, it opens the source and reads its address using the reviewed contract. If a read
fails and the list is back on screen, the collector can reopen that row once within the time
budget. Both reads use the same answer.

Every submitted App citation needs a public HTTP(S) address that the control plane can store. If the
restored address cannot be stored, the collector also checks the original copied link. A
redirect or a destination that shows a 404 is acceptable when the App still supplies the
source address through its copy action or a reviewed address field. The collector makes no network
request to verify reachability. A labeled list explicitly marked `searchResultsOnly: true`
contains search results and is excluded from the submitted citations.

All App platforms attempt every row. At least **80%** of the cited rows across the answer
must have a storable URL after fallback. Count duplicates separately and exclude search-only
lists. Do not round: 4/5 and 8/10 pass, 7/9 and 79/99 fail. The local record retains every row;
the node submits only rows with usable URLs and sets `citationsPartial: true` if it omits any
cited rows. Below 80%, the attempt fails with `citation_incomplete`. The same failure applies
to a partial or unreadable required list or citations exceeding the result limits. An
answer with no source entry can still complete with `absent` status **except on Doubao**.
For a clean miss on Doubao the collector waits one completion poll, checks the App and search
markers, restores the end of the same reply and scans the reviewed citation paths once more.
It does not change the prompt, switch modes or tap a new send. If no cited rows are found,
`absent` describes the observation, not success: `citation_incomplete / doubao_no_citations`.
A hidden search marker remains unknown. A citation failure
ends attempts for that question and platform in the current local run. If an operator
resumes the batch later, cells without a valid sample are eligible again.

These are the rules of the local trial, and of leased tasks without a `citationRule`. A leased task
with one also fails on every platform when no source is shown (`no_citations`), counts repeated
sources once, and judges a partly read list by the number the App states. For such tasks the
contract matters in two ways: declare `citations.count` where the App states a number, and set
`searchResultsOnly: true` only on lists that are search results. The source list of the DeepSeek
App is not one; its sources count as usual. See
[Source requirement](app-channel-node.md#source-requirement-citationrule).

In a Kimi 3.2.0 device review on 2026-12-04 (Beijing time), the cited list showed six
title-and-site cards. On one source, the article displayed an error while the App's native
share control still offered “复制链接”. Selecting it replaced a different clipboard value
with the article's external HTTP(S) address. This verifies the copy action on that source.
The reviewed `links.reopenFromAnswer` rule handles a return through the article's error
screen. It permits one additional Back press on the configured `backIf` view, checks the
answer's completion marker and original citation entry, and reopens the list to locate the
next expected source.

On 2026-12-04 (Beijing time), operator review of an existing answer in Qwen 7.7.6.3122
found three references behind numbered footnotes. The native sheets displayed titles and
publisher domains. Tapping or holding a source opened an in-App page that remained on
“持续加载中…”. The only visible toolbar action was Back, which returned to the answer.
The source action exposed no copy option, address field or new Android VIEW link. This review
yielded no original URLs. With this contract and these screens the required citations remain
in the failed local record. A new contract needs a verified source-address action before
this route can produce a complete sample.

On Qwen 7.8.7.3135 the settings and new-chat actions moved to the sidebar. Update the private
contract and binding versions together. The welcome message itself can have a copy action.
A comparison poll is not a single completed answer: declare its exact prompt as a declined
notice and a nonempty-history marker. Never select a rating.

The research summary can include the extra word “了”. The detail view lists search hits,
not necessarily inline citations. A reviewed `inlineFootnotes.searchSummary` contract scans
from the summary (or the matching question) to the uncovered end of the answer. It may
distinguish a single reviewed quick-reply object with `replyAction`. Do not tap that action.
`shape: "publisher"` looks for an icon and site label in a rounded pill (`diameterPx` is
its height); the default `number` still reads numbered badges. Text and URLs always come
from the opened native sheets, not from the pixels. A scan finding no inline citations can
report web search on and citations absent. Unresolved spans and missing sheets still fail
the attempt. The same 80% rule applies to links on fully enumerated sheets.

In a local review on 2026-12-14 (Pacific time), one answer had a search summary but no
inline citations. A second answer yielded four titles and publishers. The sheets exposed
domains, not article URLs. Opening a source or holding its title gave an in-App page with
only a Back action. This does not verify original URL collection. A domain alone is not
an article address; do not mark publisher pills as search-only to admit incomplete samples.

For a source read through the clipboard, the local `link` field records the outcome:

- `{ "copied": "<clipboard text>", "restored": true }`: `url` is the source's address restored
  from the copied text.
- `{ "copied": "<clipboard text>", "restored": false }`: the text could not be restored by the
  contract's rules (an unknown wrapper, a wrapper without its parameter). `url` is the copied
  text as it is.
- `{ "issue": "<cause>" }` records where the link read stopped.

| Cause                 | Meaning                                                                                     |
| --------------------- | ------------------------------------------------------------------------------------------- |
| `page_not_opened`     | a tap on the title, and a second one once the panel was at rest, opened no page             |
| `share_missing`       | the page showed no share control                                                            |
| `copy_missing`        | the share sheet showed no "copy link"                                                       |
| `clipboard_unchanged` | after two copies the clipboard still held the previous link                                 |
| `not_a_link`          | the copy gave something that is not a web address                                           |
| `page_not_closed`     | the page, or the panel behind it, did not come back; no later source was opened             |
| `not_attempted`       | not opened: an earlier page did not close, a stop was requested, or a driver command failed |
| `not_reached`         | not opened: the list stopped moving before its row came on screen whole                     |
| `time_budget`         | not opened: `budgetSeconds` was used up                                                     |
| `row_not_found`       | its row was on screen but could not be found again to tap it                                |
| `share_external`      | the share control brought up another App's sheet (Android's), undeclared or its copy failed |
| `left_app`            | another App came to the front after the source was opened; it was left with the back key    |

An unchanged URL might already be on the clipboard because the operator copied the same
source or an earlier row used it. On a required row's retry, the driver writes a temporary
plain-text marker to the device clipboard and verifies it before tapping the reviewed copy
control again. Only an address copied after that marker can confirm the repeated value.

A page that does not close is handled like a source panel left open: the clean-up leaves it
(the contract's close, then the back key, never on a blocker), and the attempt fails
`answer_end_not_visible` while a page or panel is still on screen. A login, verification,
rate-limit or emulator notice on a page keeps its own class.

A stop request (Ctrl-C, or a stop in `serve`) ends the link read before the next source.
Remaining sources without a URL are marked `not_attempted` and count against the 80% threshold.

A failed driver command during the link read ends it too, without giving up the list: the titles
and the links read so far are kept, the source in hand and those after it are `not_attempted`,
and the clean-up then decides as for a page that did not close.

Log lines, without titles, links or any other screen text:

- `app_citation_link_missing`: one per source without a link: `answerId`, `list` (several
  lists only), `index` (from 1, in list order), `issue`.
- `app_citation_links`: one per list: `answerId`, `list` (several lists only), `total`,
  `withUrl`, `restored`, `elapsedMs`, and `stoppedBy` (`time_budget`, `stop_requested`,
  `page_not_closed`, `list_not_moving` or `driver_error`) when the read ended early. With
  `driver_error` it also carries `driver: { command, errorName }`.
  Where the read ended early or left a source `not_reached`, the line also carries `screens`:
  one entry per screen of the list (the last 30; `screensDropped` counts earlier ones), each
  `{ all, whole, at, next, opened, waited }` (title views seen, those not cut by the list's
  edge, the list position the screen aligned to or null, the first source not yet handled, how
  many were opened, whether the clipboard-preview wait ran). With `list_not_moving`, `listStop`
  says which condition held: `no_titles`, `unmoved` or `screen_limit`.

A read that ends with `list_not_moving` also saves `links-stop.png` and `links-stop.xml` in the
record directory, taken at that moment, and the record names them in `linkStop`. They show the
screen as it was, account nickname included: keep them in the evidence directory. They are not
uploaded. A capture that fails leaves `null` and does not affect the sample.

`collector:app:report` adds `links` to every platform: `sources` (sources of valid samples that
carry `link`), `withUrl`, `notRestored`, and `issues` by cause. Records without `link` are not
counted.

## After an interruption

- A process killed hard can leave `.collector.lock` in the evidence directory and an Appium
  process behind. Check that no `app-collect` or `appium` process runs, then remove the lock
  file by hand.
- With recording on, a recorder left on a device is ended by the next attempt on that device.
- A source panel left open by a failed attempt can cover the App's controls; press back in the
  emulator until the conversation shows.
