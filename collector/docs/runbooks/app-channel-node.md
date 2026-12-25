# App channel node: control-plane mode (`collector:app:serve`)

Explicit opt-in. Once an operator starts it, the node runs unattended: it leases App-channel tasks
from the Jogeoai control plane, asks each task's question in the App on the binding's emulator, and
submits the answer. Dispatch contract: `device-v1`, specified in
[the device dispatch design](../../.trellis/tasks/11-18-app-device-dispatch-retry/design.md).

Devices, `app-bindings.json`, operator-reviewed contracts, the evidence directory and failure
classes are the same as for the local trial: see [app-channel-local.md](app-channel-local.md).

The resident process reads four independent App throughput settings at startup. All default to
`off`. For the environment variables and their effects, see [App read options](app-channel-local.md#app-read-options).

With session reuse enabled, shutdown waits up to ten seconds for foreground locks held by other
collectors. If a lock stays busy, the node kills its own Appium server process. On that device
the Appium helper may remain until the next operator or collector takes the lock.

## What it does and does not do

- It starts each leased task verbatim in a new conversation. Only [Qwen busy replies](#qwen-busy-replies)
  allow additional messages. It never sends anything from the approved-question file.
- Login, CAPTCHA and device verification are recognised, never handled. The binding is reported
  (`login_required` / `challenge_required`) and the control plane stops it until an operator has
  dealt with it on the emulator and resumed the binding. What happens to the task is listed under
  [Failures](#failures).
- No fingerprint, stealth or humanized-input changes; no device property is changed.
- Diagnostic screenshots, UI dumps and records stay local. Only a reviewed, masked `answer.png`
  may be uploaded, after result acceptance and explicit opt-in. See [App answer screenshots](app-answer-screenshot.md).
- The operator starts the emulator and manages its language and time zone. The node reports
  `device_offline` until it sees the emulator online and Android has finished booting. A lost
  login shows up when a task opens the assigned App.

## Prerequisites

1. Drain old App nodes and reconcile their in-flight leases and pending results before
   switching. The Jogeoai API must support `device-v1` and its database must have migration
   `db/migrations/051_app_device_dispatch.sql` (per-attempt send history; no historical
   backfill). A binding report must advertise `device-v1` before the collector can
   lease. Do not mix old and new dispatchers on one queue.
2. Apply Jogeoai API migration 053. In device management, an administrator creates a terminal
   activation code with a name and device quota. On the collector computer run the activation
   command from this checkout. A successful activation prints the terminal name and quota.

   ```bash
   pnpm --silent collector:app:activate --api http://127.0.0.1:5260 <activation-code>
   ```

   The `--silent` flag suppresses pnpm’s command echo so the code stays out of its output.
   Use the API origin supplied by the administrator and use HTTPS for remote access. The
   command saves an installation ID before contacting the API, so a lost response can be
   retried with the same code and installation. If the code is invalid or expired, request a
   new code. Reauthorization of an existing terminal uses a code issued for that terminal.
   Restart `serve` after activation. Keep the evidence directory and credential file across
   restarts. A clock warning over 30 seconds is informational.

   A failed activation prints `app_collect_failed` with one of these messages:

   | Code                      | Message says                                                          | Cause and action                                                                                                                                                                                                                     |
   | ------------------------- | --------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
   | `activation_code_invalid` | Ask the administrator to generate a new activation code.              | The API refused the code (HTTP 403 `ACTIVATION_CODE_INVALID`): wrong, used or expired. Not retried.                                                                                                                                  |
   | `activation_unavailable`  | The API answered in an unexpected format; the versions may not match. | A success reply the collector cannot read. Not retried, because every accepted activation issues a new token and invalidates the one before it. No credential was stored; align the collector and API versions, then activate again. |
   | `activation_unavailable`  | The API has not been upgraded for terminal activation.                | HTTP 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`: the API reports that its migration for terminal activation is missing. Not retried.                                                                                                      |
   | `activation_unavailable`  | Check the API address and code, then retry the activation command.    | Any other refusal (including a 403 that is not the API's, for example a reverse proxy's), or no usable answer after three attempts: network errors, timeouts, other 5xx and 429 are retried, honouring `Retry-After`.                |

   A code issued for a different terminal than the one already activated on this computer is
   refused with `activation_terminal_mismatch` and nothing is written. Answers and reports
   still pending in the evidence directory belong to the stored terminal and are only delivered
   under it, so reauthorize that terminal instead. To move the computer to the other terminal
   on purpose, rerun the same command with `--switch-terminal` while the code is valid; the
   pending items of the old terminal are then not submitted.

3. Set `Collector:AppTenantIds` in both the Jogeoai API and Worker for the intended tenant, and
   enable weekly App targets for the intended site. The node does not filter leases by brand or
   run. For a single-brand trial, verify that no other eligible App tasks or targets can feed it
   before starting `serve`. Newly enabled App targets first become due the next day; read back the
   plan's anchor and time zone to confirm the first slot.
4. Configure the intended emulators and bindings. `serve` can start with all emulators offline
   and report their status until one boots. Operators can run `collector:app:check` for a diagnostic.
   Run the first authorized real collection in the foreground with an operator present.

## Environment

| Variable                        | Required | Notes                                                                                                    |
| ------------------------------- | -------- | -------------------------------------------------------------------------------------------------------- |
| `APP_COLLECTOR_API_URL`         | override | Jogeoai API, e.g. `http://127.0.0.1:5260`. Ports 4311 (Mock queue) and 4312 (fixture queue) are refused. |
| `APP_COLLECTOR_NODE_ID`         | override | The registered node ID.                                                                                  |
| `APP_COLLECTOR_NODE_TOKEN`      | override | Secret. Never in Git, logs or shell history.                                                             |
| `APP_COLLECTOR_EVIDENCE_DIR`    | yes      | Reuse the node's private directory outside Git with an `aivc/` component; its ledger survives restarts.  |
| `APP_COLLECTOR_CONTRACT_DIR`    | yes      | Operator-reviewed contracts.                                                                             |
| `APP_COLLECTOR_LEASE_SECONDS`   | no       | Default 180 (60–900); renew after one third, at most 60 s, earlier for short grants.                      |
| `APP_COLLECTOR_HTTP_TIMEOUT_MS` | no       | Default 15000. Lease heartbeat: at most 10000 ms. Result submission: at least 60000 ms.                  |
| `APP_COLLECTOR_DISPATCH_MODE`   | no       | `wait` (default) or `legacy`. See [Wait mode](#wait-mode).                                               |

`APP_COLLECTOR_NODE_ID` and `APP_COLLECTOR_NODE_TOKEN` are one identity: set both or neither.
Only one of them is refused at startup (`environment_invalid`). When both are set they are used
instead of the activated credential, and nothing else is taken from the credential file, so
`APP_COLLECTOR_API_URL` must be set as well. `APP_COLLECTOR_API_URL` alone overrides only the
address of an activated terminal. Existing env-configured nodes can keep their settings.

**Before reauthorizing an env-configured node, remove both identity variables** from the
environment `serve` starts in (for example the env file a launchd agent sources). Otherwise the
old token keeps winning after a successful activation and `serve` gets 401 again. `serve` prints
`credentialSource` in `app_serve_started`, and `app_terminal_environment_override` when it uses
the variables although an activated credential is stored; `activate` prints the same event when
it runs where the variables are set.

`APP_COLLECTOR_CREDENTIALS_FILE` defaults to
`~/.config/aivc/app-terminal/credentials.json`. Use a dedicated directory outside the checkout,
mode 0700, and a regular file owned by the operator, mode 0600. The activation command writes
it atomically. If a hard-killed activation left `.collector.lock` beside this file, inspect its
owner PID and remove only a confirmed stale lock before rerunning activation.

Keep the remaining settings in a private env file, for example `~/.config/aivc/app-node.env` (mode 600):

```bash
set -a; source ~/.config/aivc/app-node.env; set +a
export PATH=/opt/homebrew/opt/node@24/bin:$PATH
pnpm collector:app:serve
```

To use the compiled entry on this host, run `pnpm --filter @aivc/collector build` from the workspace root after installing the workspace dependencies and after a code update. Start the node with `pnpm collector:app:serve:built` using the same environment. The compiled node uses the host's Appium, UiAutomator2 driver, WebdriverIO client and bindings file. Keep the build in `apps/collector/dist` alongside the package installation.

## Running it as a resident process (macOS)

A launchd agent restarts it after a crash or reboot. Example
`~/Library/LaunchAgents/com.aivc.app-node.plist` (adjust the paths):

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>com.aivc.app-node</string>
  <key>ProgramArguments</key><array>
    <string>/bin/zsh</string><string>-c</string>
    <string>set -a; source ~/.config/aivc/app-node.env; set +a; export PATH=/opt/homebrew/opt/node@24/bin:$PATH; cd /Library/Project/Ai-visiblility-collector &amp;&amp; exec pnpm collector:app:serve</string>
  </array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ExitTimeOut</key><integer>660</integer>
  <key>StandardOutPath</key><string>/Users/YOU/Library/Logs/aivc-app-node.log</string>
  <key>StandardErrorPath</key><string>/Users/YOU/Library/Logs/aivc-app-node.log</string>
</dict></plist>
```

`launchctl bootstrap gui/$(id -u) <plist>` starts it; `launchctl bootout gui/$(id -u)/com.aivc.app-node`
stops it. `ExitTimeOut` gives the in-flight question its grace period (10 minutes) before launchd kills the process.

## LDPlayer host setup

The Linux guest on a Windows LDPlayer installation uses `JOGEO_LDPLAYER_HOLDS` (absolute
path to a private, regular JSON file). Preserve its existing value, the ADB bridge, approved
contracts, inventory, terminal identity and evidence directory when upgrading. The file is a map
from `deviceId/platformCode` to `login_required`, `challenge_required` or `emulator_rejected`.
`serve` reads it at startup and refuses an unreadable or invalid file. Never replace it with an
empty map to get past a stop. Both dispatch modes respect these holds even if the API replies
`active`. A person must resolve the issue and update the local file and server before resuming.

With that variable set, the driver uses the guest's fixed host Appium bridge (`10.0.2.2:24723`),
not a local server. It never stops the shared server or reuses its sessions. The installed
version must match the binding's reviewed version both before leasing and before opening the App.
The bridge must be available only to the trusted guest. A normal local installation should leave
this variable unset. Only `serve` with an explicit inventory path accepts a fully empty inventory
(`version: 1`, empty `devices`, `bindings` and `platforms`); partial inventories still fail validation.

For an upgrade, verify the old Android Web scheduler is disabled, the old process is gone and
there are no in-flight Android Web tasks in the target database. Do not delete evidence. Finish
App deliveries before switching builds. Do not run two resident nodes against the same inventory.
Check the running revision and the negotiated mode separately; a successful build proves neither.

## Terminal send limits

Both `serve` (wait and legacy) and attended `run` enforce these **additional** limits.
Set whole seconds in the collector process environment and restart after changing them.
`app_node_started.pacing` reports the effective settings for `serve`.

| Variable | Default | Range | Applies to |
| --- | ---: | ---: | --- |
| `APP_COLLECTOR_DEVICE_INTERVAL_SECONDS` | 300 | 100–86400 | One device across all Apps |
| `APP_COLLECTOR_PLATFORM_INTERVAL_SECONDS` | 120 | 10–86400 | One platform across all devices of this terminal |
| `APP_COLLECTOR_DISPATCH_JITTER_SECONDS` | 60 | 0–3600 | Extra seconds from zero to this value; 0 disables only the extra delay |

For each send, both clocks use the same extra delay derived from its random answer ID.
For example, a 20-second offset blocks the device for 320 seconds and the platform for
140 seconds. Restoring the ledger from the same evidence directory reproduces that offset.
The first send on a fresh device and platform has no local delay. This does not coordinate
separate terminals. Existing server holds, quotas and local stops can only extend the wait.

`serve` waits **before** leasing and admits at most one ongoing lease attempt per platform
on this terminal. It counts confirmed sends from the tap, treats an uncertain tap as a send
at failure, and does not count a known pre-send failure. Pending send facts are checked at
startup as well. A long answer can use up the interval. Heartbeats and outbox delivery
continue; no App input, screen navigation or device identity is changed. Lower throughput
can leave tasks pending until their deadline; check queue age after rollout.

## What happens while it runs

`serve` requests [wait mode](#wait-mode) by default. The periodic device monitor below applies
only to explicit or negotiated **legacy** operation.

- Every 15 seconds the read-only monitor checks emulator-console AVD names and the boot property of uniquely matched declarations. Once per heartbeat interval it reports all declared devices, including declarations without enabled bindings. It reports changes immediately and serializes overlapping reports.
- The heartbeat interval comes from the control plane: the activation and every binding report answer with `runtime: { heartbeatIntervalSeconds, webProbeIntervalSeconds }` (Jogeoai migration 068; `webProbeIntervalSeconds` is kept for compatibility and unused since the Android browser mode was removed on 2026-12-11; administrators set it under 设备管理 → 采集参数, 15–300 seconds). A change applies from the next report, without a restart, and is logged once as `collector_runtime_changed`. A value outside 15–300 is ignored and logged once as `collector_runtime_ignored`; the last accepted value stays in force. An API without `runtime` keeps the node at 60 seconds. The value is held in memory: after a restart the node starts at 60 seconds and switches as soon as its first report is answered. The activation prints the `runtime` it received; it does not store it. Each report's `terminal.heartbeatIntervalSeconds` tells the control plane which interval the node actually uses.
- The outbox retry poll, the pause after a 401, and the wait after a 429 without `Retry-After` stay at 60 seconds whatever the heartbeat interval is. Device checks (15 s), immediate reports of a state change and lease renewals do not change either.
- `ready` means Android finished booting. `booting` means the uniquely identified emulator is still starting. `not_running` means no usable transport has the declared name. A transport listed as offline or unauthorized cannot be identified. `ambiguous` means the name appears more than once. `adb_unavailable` means the device could not be checked: `adb devices` failed (every device shows it; check ADB on this terminal), its boot query failed or timed out (a stuck emulator; only that device shows it), or an emulator did not answer the name query and the declaration was not found among the ones that did. A healthy emulator stays `ready` and keeps taking tasks while another one cannot be checked. The monitor only uses `adb devices`, the emulator-console name query and `getprop sys.boot_completed`.
- Recovery to `ready` takes one scan. A transition to another non-ready state requires two consecutive samples differing from the published state. The later sample supplies the new value. The separate lease check blocks a device immediately when it cannot confirm that the target is ready. All enabled bindings on a non-ready emulator report `device_offline`.
- Each report includes a random program run ID, monotonic uptime and the age of each observation. A legacy control plane may ignore them. `app_device_state_changed` records a device and its new state. `app_device_report_ignored` records a device and a reason code when that rejection first appears, and may recur after it clears. `DEVICE_NOT_REGISTERED` is expected for a declaration that has never registered an enabled binding. The program keeps polling.
- One serial loop per `(nodeId, deviceId)`; other devices can run in parallel. A device may
  serve different authorized brands and Apps. Each task retains its own brand, batch and platform.
- The API enforces one **100-second interval per device**, starting at the actual send. Time
  spent collecting the answer counts toward the interval. Taking a lease or failing before
  sending does not start the clock. If the send state is unknown the interval starts at the
  failure report; if an attempt ends with no report at all it starts when the lease ran out.
- A device must also be online, hold no other task and pass the [terminal send limits](#terminal-send-limits).
  The device-v1 API does not use the trial binding file's intervals or daily quotas.
  Switches an operator or a safety stop has set still apply, each to its own binding or
  platform only: a stopped binding, a binding cooling down after a rate limit, a paused platform
  and a disabled platform entry.
- The API decides whether to issue a newer lease after a failed attempt. The same device
  can take an ordinary failure again only with confirmed, acknowledged evidence that it
  never sent the question. See [Restart without asking twice](#restart-without-asking-twice).
- Respect empty leases and their `retryAfterSeconds`. A busy or cooling device cannot switch
  Apps to start sooner. The separate platform limit applies even on another device. Without the control plane, do not send.
- New answers declare the final long screenshot hash or null. If the control plane is unreachable, the answer
  stays pending in `<evidence>/control-plane/tasks/` and is retried (on the outbox timer, after reports and at
  stop). A retry waits until the control plane has acknowledged the original device, platform and
  account label in this run. If `app_result_waiting_for_binding` appears after an account change,
  restore the original login and label before retrying. A late answer to an expired lease is
  `stale`: it is kept for audit and doesn't overwrite anything.
- For every App platform, each submitted citation must carry a public HTTP(S) address the control plane
  can store. The collector accepts original share links and does not check destination
  reachability. Even if an article displays a 404, the App's copy action may still supply its
  source URL. A reviewed link route opens rows missing an address and renews the link-read
  budget as it collects URLs. A long list can occupy the device for several minutes after
  the answer is complete. Heartbeats continue renewing the lease during collection.
- If neither the restored address nor the copied link fits, the collector recognizes one
  oversized Alibaba mobile login redirect. It takes the explicit HTTPS product path on
  `www.alibaba.com` or `chinese.alibaba.com` from the copied return address, without opening
  it or forwarding login parameters. The original copy stays in local evidence. The product
  URL must pass the same storage checks. Unrecognized redirects and unreadable lists still
  fail if the required evidence is incomplete. This does not resubmit previously failed tasks.
- The next two points describe a task without a `citationRule`. For a task with one, see
  [Source requirement](#source-requirement-citationrule).
- All App platforms require storable URLs on at least 80% of the cited rows in an answer,
  without rounding. The node keeps all local evidence and sends the usable rows in order,
  setting `citationsPartial: true` if it dropped any cited rows. Search-only rows count
  toward neither the numerator nor the denominator. A partial or unreadable required list
  still fails even if every observed row has a URL.
- If coverage falls below 80%, including after an interrupted link read, the local
  attempt records `citation_incomplete`. The node reports `collection_timeout` with the
  original send state, or `citation_incomplete` with a `failureDetail` once the control plane
  offers `failure-detail-v1` (see [Wait mode](#wait-mode)). The same check applies when replaying an older pending answer.
  The source rows and link diagnostics remain in local evidence. If a later footnote sheet
  fails, the record keeps the URLs already read from earlier sheets and marks the citation
  evidence partial. A failure report closes this attempt. Lists explicitly marked
  `searchResultsOnly: true` stay out of the submitted citations. For the Qwen 7.7.6.3122 and
  7.8.7.3135 reviews and the distinction between search hits and inline citations, see [Links read by opening sources](app-channel-local.md#links-read-by-opening-sources).

### Qwen busy replies

On a leased Qwen App task, only the reviewed, exact `declined` notice beginning with
「当前访问人数过多」 allows a continuation. Two consecutive completion polls (normally 3 seconds
apart) must see a busy reply with the current message and its action row, and no generation
indicator. A transient notice alone does not start a cooldown. The collector keeps the conversation
and sends 「？？」, then 「？？？」 only if the same notice returns. Each send waits for both terminal
clocks (normally 300–360 seconds per device), occupies the Qwen slot and counts in the
ledger. Lease renewal continues. A stop, expired lease, changed conversation, login,
verification, quota notice or unconfirmed send prevents further input. Local trials do not
continue. A non-empty editor blocks a follow-up unless the single matching native EditText
explicitly reports that it is showing a hint, and the hint and both live text reads agree.
An actual draft, even if it matches the hint literally, is never cleared for a follow-up.

After waiting, the current message must still be visible. For the second wait the original question
must also appear before 「？？」; punctuation alone cannot establish the conversation. If the reply
has completed or is generating, the collector resumes the normal completion and citation checks
without typing or sending again. An ambiguous conversation is not used as a result.

`app_qwen_busy_confirmed` records the number of prior follow-ups (0, 1 or 2). Compare it with
`app_qwen_follow_up_wait`, `app_qwen_follow_up_sent` and `app_qwen_reply_recovered` (a late
reply reached completion, not proof of valid citations or server acceptance). Check the final
`app_result_submitted` disposition separately.

Only the latest turn supplies the answer and footnotes. There is one task, one original
question, one `sentAt` report and at most one accepted result. Persistent busy replies
use `platform_declined`. On this failure, the terminal counts the original refusal and each
follow-up refusal in the platform streak (`app_platform_backoff`): with no prior streak, three
refusals delay new Qwen leases on this terminal for 8 minutes, not 2. The cap is 15 minutes.
Other platforms and the control plane's retry budget are unchanged. For a task without a
`citationRule`, a completed Qwen answer with no
citations is valid (`citationsStatus: "absent"`, `citations: []`), including when the App
shows a search summary but no inline citations. Missing required URLs, unresolved footnotes
and incomplete lists are not evidence of zero citations.

### Doubao answer and source checks

A matching question bubble establishes which conversation was read, not whether the reply
is relevant. A Doubao subscription or membership price sheet at the start of an unrelated
reply (renewal terms plus a price) fails after the send, including on outbox replay. The
local cause is `doubao_unrequested_pricing`; the control plane receives `collection_timeout`
with the original send state. Only the control plane can schedule a new attempt. This is a
narrow check for unsolicited plan pricing, not a general relevance score.

For Doubao, if a direct reference entry seen in the answer hierarchy goes missing, the
collector looks for it again before leaving the question. If the normal scan also misses it,
the list is `unreadable` (`citation_entry_disappeared`), not `absent`. For a clean miss the node
waits one completion poll, rechecks App health, search markers and the live entry on the same
answer (`app_doubao_citation_recheck`). Search-only results are not citations. If no cited rows
remain, record `citation_incomplete / doubao_no_citations` after the send, also on replay of
older pending results (`no_citations` for a task with a `citationRule`). A missing marker is not
evidence that search was off. Keep the original answer and its sources together. A later trial cannot replace an accepted sample or reuse its lease.

To verify a deployed node on an authorized App run, find the accepted sample ID in
`app_result_submitted`. Compare the citation count in that sample with the usable cited
rows in its local record, and confirm each saved row has a URL. This checks the path through
storage even when a destination page is unavailable.

### Source requirement (`citationRule`)

Status 2026-12-23: implemented and covered by unit tests with synthetic screens and a fake control
plane. Not tried on a real device, nor against an API that sends the field.

The lease of a task can carry `citationRule: { "minUsablePercent": 80 }`. The task then counts only
if the App shows at least one source **and** the sources with a storable URL are at least that share
of the sources shown. Whole numbers are compared, nothing is rounded: 8 of 10 passes, 7 of 10 fails.
The rule holds on every App platform. A task without the field, or with `null`, keeps the rules above
and sends none of the new fields. The local trial has no lease and so never applies it.

How sources are counted:

- Each source counts once: a storable URL by its stored form, another web address by itself, the
  rest by title and site.
- Rows of a list marked `searchResultsOnly: true` count on neither side. Every other source counts,
  however its address was read. **DeepSeek App sources count as usual**; do not mark its source list
  `searchResultsOnly`, or those sources stop counting. A contract with only such lists is rejected.
- A list that was not read to its end is judged by the number the App states, where the contract
  declares `citations.count`: 4 rows with URLs of 5 stated pass, 3 of 5 fail. Without a stated number
  the attempt fails `citation_list_partial` or `citation_list_unreadable`.
- Usable sources beyond the size limits of a result are left out of the submission, not counted as
  unread. Such an answer no longer fails `citation_limit`.
- A contract without a source section finds no sources, so every task with the rule fails.

What is sent:

| Outcome      | Request                                                                                                                                                                                       |
| ------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Rule met     | The result, with `citationsDisplayed` (sources shown, each once) and `citationsOmitted` (usable ones left out by the limits). `citationsPartial: true` if fewer were sent than shown.         |
| Rule not met | A failure `citation_incomplete` with its `failureDetail` (`no_citations` when nothing was shown) and, where the number shown is known, `citationsDisplayed` and `citationsUsable`. No result. |

`citation_incomplete` of such a task keeps its own code even when the API has not offered
`failure-detail-v1`: sent as `collection_timeout`, the question could be asked again on the same
channel. The rule is stored with the record and the task state, so a replay after a restart is judged
and sent the same way.

The API judges every result again and has the last word. An answer it turns down comes back `stale`
with `reason: "citation_unqualified"`; `app_result_submitted` logs the reason, and the node neither
sends the answer again nor asks the question again. Whether the task then moves to the other channel
is the API's decision.

**Upgrade order: the Jogeoai API and Worker first, then the nodes.** Until the API sends the field an
upgraded node works as before. A node that was not upgraded ignores the field and submits as it
always did; the API judges those results too.

**Before a rollback, empty the outbox**, whichever side is rolled back. Stop issuing new leases and
let the node deliver until no file in `<evidence>/control-plane/tasks/` has `pendingSent`,
`pendingSubmit` or `failure.pending` set.

- API: an older one refuses the `no_citations` detail with HTTP 400, and the report stays pending. The
  node itself can stay on the new build.
- Node: delivering is necessary but **not sufficient**. Task states and records of tasks with the rule
  keep the new fields after delivery, and an older build stops with `evidence_corrupt` on them, as
  described under [Wait mode](#wait-mode), Rollback. Do not start an older build on that evidence
  directory. Do not delete the files to get around it: they are the record of what was asked.

## Wait mode

Status 2026-12-12: implemented and covered by tests against a fake control plane and fake devices
on a virtual clock (`apps/collector/src/app-channel/node.wait.test.ts`). It has not run against a
real Jogeoai API, a real terminal or a real device.

In `legacy` mode every enabled binding asks for a lease in turn and the monitor scans
the devices every 15 seconds, also while there is nothing to do. With
`APP_COLLECTOR_DISPATCH_MODE=wait` (default) a negotiated idle terminal touches no device: it sends a light
`terminal/heartbeat` at the heartbeat interval and keeps one `tasks/wait` long poll open, and the
control plane names a binding when it has a task that binding could take.

**Prerequisites.** Verify the deployed API's `bindings/report` response, not just a release name.
Both `candidate-wait-v1` and `terminal-heartbeat-v1` must be advertised. `failure-detail-v1` is
independent. The proposed server switch is `AppChannel:CandidateWait:Enabled`; confirm the
actual switch and migration on the target server. The .NET controller checked at `596cc41` did
not expose these two routes and that checkout did not include migration 079. Do not infer the
state of a remote deployment from it. Gateways need a read timeout above 40 seconds for `tasks/wait`.

On the first successful report the node logs `app_dispatch_mode` with `mode: "wait"` and
`reason: "negotiated"`, or `mode: "legacy"` and `reason: "capability_missing"`. The latter is
**not silent**: upgrade/enable the API and restart the node to negotiate again. Explicit `legacy`
skips negotiation. Check `collector_runtime_changed` and the actual interval on the terminal;
180 seconds is a rollout target configured by the administrator, not a hard-coded override.
Changing the terminal heartbeat does not change an active lease renewal or the server's 100-second
send interval.

**What it does.**

- At start: one device scan and one binding report, as before. No further scan.
- Idle: `app_terminal_heartbeat` once per heartbeat interval (the control plane's `runtime`, 60
  seconds until it says otherwise) and one wait at a time, held up to 25 seconds by the server.
  No ADB, Appium, foreground lock, screen, clipboard or `/leases` request.
- A `lease` hint: only the hinted device is checked: online (`getprop sys.boot_completed`), then
  the installed App version and the reviewed contract, the same calls the adapter makes before an
  attempt (the version is remembered for 10 minutes per device and App, and read again after a
  failure, an offline device, a changed transport or a changed/unreadable contract file). If a check fails, nothing is leased and
  that binding is left out of the next waits for 1, 5, then 15 minutes (`app_preflight_failed`
  with `code` and `retryInSeconds`). If they pass, the foreground lock, `/leases` and the attempt
  follow exactly as in legacy mode.
- An offline hinted device: the binding report is sent again from the samples at hand (`health`
  `device_offline`), and the device is left out of the waits for 1, 2, then 5 minutes
  (`app_candidate_device_offline`). The control plane later sends a `recheck` hint for it: only
  the online check runs and the bindings are reported again (`app_candidate_rechecked`).
- A hint of an unknown kind, or for a binding the last report did not confirm (for example after
  a lease answered `binding_stopped`), is ignored (`app_candidate_ignored`) and that binding is
  left out of the waits for 30 seconds; an unconfirmed binding also triggers one binding report.
- A heartbeat answer with `resync: true` triggers one binding report, without a device scan.
- A hint cannot override a local pause, operator hold, pending failure or stopped binding. A
  `recheck` may verify an offline device but cannot lease. Admission is checked again after taking
  the foreground lock, including the hint lifetime.
- Three consecutive `app_contract_changed` failures before sending on one binding in ten minutes
  pause that binding for 15 minutes (`app_contract_paused`). This guard is per process; durable
  cross-device and per-task budgets remain the server's responsibility. It never clears a server stop.
- Pending sends, results and failures retry on the outbox timer (60 seconds by default) or after
  a report, even with a longer terminal heartbeat. An idle, drained node does not rescan task
  history on each heartbeat. A binding with an undelivered login, verification, rate-limit or
  emulator-refusal failure stays out of the waits until that report was delivered.
- Unreachable control plane or a 5xx: the wait is repeated after 1, 2, 4 … up to 60 seconds
  (`app_wait_failed` with `retryInSeconds`); a 429 waits at least as long as `Retry-After`. The
  node never falls back to asking every binding.
- Answers and failures are reported as in legacy mode. With `failure-detail-v1`,
  `citation_incomplete` and `recording_failed` keep their own codes instead of
  `collection_timeout`, and a failure carries `failureDetail`, a word from a closed list derived
  from the local cause (`other` when the cause is not on the list). `citation_incomplete` of a task
  with a [`citationRule`](#source-requirement-citationrule) does so without `failure-detail-v1` too.

**Idle log.** After `app_node_started`, `app_bindings_reported` and `app_dispatch_mode`, an idle
terminal writes one `app_terminal_heartbeat` line per interval and nothing else. Repeated
`app_wait_failed` or `app_terminal_heartbeat_failed` lines mean the control plane is not answering.

**When the control plane withdraws it.** If a later report no longer offers the two words, or the
heartbeat or wait route answers 404 (switch turned off), the node logs
`app_dispatch_mode_downgrade_required` once, takes no new task, keeps sending binding reports at
the heartbeat interval and delivers what is pending. Restart `serve` to continue; it then picks
the mode again.

**Rollback.** Set `APP_COLLECTOR_DISPATCH_MODE=legacy` explicitly and restart `serve`; the API
switch can stay on, since the node then never calls the new routes. Turning the API switch off
alone also works, but nodes in wait mode stop taking tasks until they are restarted. A task state
file written while `failure-detail-v1` was offered can hold `citation_incomplete`,
`recording_failed` and a `detail` field that collector builds from before this change cannot read.
Such a build reads every task state file at start, delivered ones included, and stops with
`evidence_corrupt` on the first one it cannot read, so delivering the pending reports first is not
enough: do not install an older build on a node whose evidence directory holds such files.

## Answer mode (deep thinking)

Status 2026-12-12: implemented and covered by unit tests on the mock driver only. No real App
has been reviewed for it and no real contract declares `answerModes`.

A leased task can name an answer mode in `answerMode`: `deep` asks with the App's deep thinking
on, `fast` with it off. A task without the field, or with `null`, is asked as before: the node
neither looks at the switch nor touches it. The dispatch protocol stays `device-v1`; every field
below is optional.

### The contract section

A platform takes part only when its reviewed contract declares `answerModes`. Both modes are
required: an App keeps the last mode across conversations, so a `fast` task needs deep thinking
switched off and confirmed just as a `deep` task needs it on. The selectors below are
placeholders, not values of any App:

```json
"answerModes": {
  "fast": {
    "ensure": [{ "tap": { "id": "<switch>" }, "unless": { "id": "<marker while off>" } }],
    "confirm": { "id": "<marker while off>" }
  },
  "deep": {
    "ensure": [{ "tap": { "id": "<switch>" }, "unless": { "id": "<marker while on>" } }],
    "confirm": { "id": "<marker while on>" }
  }
}
```

- `ensure`: the ordinary contract steps (`tap`, `waitFor`, `swipe`, `back`; at most 8, may be
  empty) that put the App in the mode. Give a tap on a switch `unless` with the mode's own
  marker, so an App that is already in the mode is left alone. A control a step names that is
  not on screen fails as `app_contract_changed`, like in any other step.
- `confirm`: a view that is visible only while that mode is in force. The two modes need
  different markers; a contract with the same marker for both, or with one mode only, is rejected
  as a whole (`app_contract_unverified`), so every attempt on that platform then fails before
  the send until the file is corrected.
- Where a deep answer shows its reasoning inside the answer container, put that block into
  `answer.exclude`: the reasoning must not become answer text.
- `searchState.deepThinkingOn` / `deepThinkingOff` are unchanged. They describe the finished
  answer screen and are submitted as an observation; they do not confirm a mode.

What to establish on the device before writing the section, for each App: where the switch is
and its selector; a marker for either state that the hierarchy actually exports; whether the
mode survives a new conversation, the App going to the background and a restart; whether either
marker is still on screen once the question is typed; how long a deep answer takes against
`APP_COLLECTOR_COLLECTION_TIMEOUT_SECONDS` and the lease; and whether the reasoning block can be
excluded and the source entry is where it was. An App whose switch state cannot be read gets no
`answerModes`.

### What the node does for a task with a mode

1. After the new conversation and `composer.prepare`, before anything is typed, it runs the
   mode's `ensure`.
2. It waits for the mode's `confirm` (the step time, 10 seconds). A missing marker is first
   checked against a crash, a blocker and a declared popup, which keep their own class.
3. It types the question. Right before the send tap, and before the send intent is written to
   the task state, it looks once more: the _other_ mode's `confirm` must not be on screen.

If step 2 or 3 fails, the attempt ends as `answer_mode_unconfirmed` and nothing is sent: the
failure is reported with phase `pre_send` and send state `not_sent`, like any other failure
before the send, and the node does not stop the binding. A mode is never downgraded: a `deep`
task is not asked in `fast`. The log line `app_attempt_failure_cause` names the check:

| Cause                        | Meaning                                                                                                       |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `answer_mode_marker_missing` | the mode's marker did not show after `ensure`                                                                 |
| `answer_mode_other_visible`  | the other mode's marker was on screen right before the send                                                   |
| `answer_modes_undeclared`    | the task names a mode and the contract declares none; the App is not opened (logged in `app_attempt_skipped`) |

A successful switch logs `app_answer_mode_confirmed` with the mode. The local record keeps
`answerMode: { requested, confirmed }`, and the result carries `confirmedAnswerMode` with the
mode that was confirmed. A task without a mode writes and submits neither.

### Reporting the control, and the upgrade order

Each binding report carries `answerModeControl: true` for a binding whose contract file fits
the binding (platform, package, reviewed App version) and declares `answerModes`. The file is
read again for every report, so a re-review is picked up without a restart. A binding without
it reports the body it always did, with no such field. By the control plane's design
(Jogeoai.Api task `12-12-app-answer-mode-deep`) a task with a mode is handed only to a binding
that reported the control, on a platform whose switch an operator has turned on.

1. Deploy the Jogeoai API and Worker that know the answer mode first (migration 075), with every
   platform switch off.
2. Upgrade the node. With no `answerModes` in its contracts it reports and collects as before.
3. Per platform, after the review on the device: back up the private contract, add
   `answerModes` and update `reviewedAt`. A file the schema rejects shows as
   `app_contract_rejected` with the validator paths at the next attempt or `collector:app:check`.
4. Only then turn that platform's switch on in the control plane.

To withdraw a platform, turn its switch off in the control plane first. Removing `answerModes`
from a contract stops the node reporting the control at its next report; a task with a mode
that is still leased to it then fails `answer_mode_unconfirmed` without opening the App.

## Failures

A failure report carries the task ID, lease version, binding, failure code and send state. It
ends that attempt. After an ordinary failure, the API can requeue the task under a new lease.
The original device can continue with other tasks. A stale report cannot release a newer lease.

The safety stops are the only exceptions:

| Screen or signal                                       | Binding                                                 | Task                                                    |
| ------------------------------------------------------ | ------------------------------------------------------- | ------------------------------------------------------- |
| Login required                                         | Stopped until an operator has logged in and resumed it. | Back to the queue, like any other failure.              |
| CAPTCHA, device verification, App refuses the emulator | Stopped until an operator has dealt with it.            | Closed as not collected. Never moved to another device. |
| Rate limit from the platform                           | Cools down until the end of the Beijing day.            | Closed as not collected. Never moved to another device. |

The platform breaker is unchanged: it pauses a platform when several of its bindings report
login or verification failures inside its window, and an operator resumes it.

`answer_mode_unconfirmed` is an ordinary failure, always before the send: the task named an
answer mode and the App could not be confirmed in it. See
[Answer mode](#answer-mode-deep-thinking) for its causes.

A stopped binding is never resumed automatically, and nothing here permits handling a login,
CAPTCHA or device verification by automation.

A `platform_declined` timeout delays new leases for that platform across this terminal's
local devices for 2, 4, 8, then at most 15 minutes (`app_platform_backoff`). A valid answer
on that platform or a node restart resets this escalation, not the ledger. This is not a daily quota or an
account stop. It does not recall leases already in progress or delay other platforms.
Repeated pre-send contract errors pause the affected binding locally for 15 minutes
(`app_contract_paused`). Kimi `required_view_missing` is stricter: the first pre-send failure
pauses that binding for 15 minutes, the second for an hour, then three hours per failure.
A post-send outcome, valid answer or process restart resets the escalation. One Back is
allowed on a confirmed Kimi history drawer (Search and Message Center together, no editor
or WebView); an unidentified WebView does not authorize Back. Inspect it manually.
After sending, Kimi's exact `额度已用尽 去升级` notice immediately after the current question,
without a completed answer or WebView, follows the existing `rate_limited` stop rather than
waiting for the completion timeout.
These per-binding pauses do not replace the API's cross-device task delay. Check `GET /api/v1/admin/collector-app/alerts` and the failed UI
evidence before re-enabling a stopped binding. Do not reset send history to force a retry.

To trace one task, `GET /api/v1/admin/collector-app/tasks/{taskId}/attempts` returns its status
and outcome and, for every attempt, the device, account label, lease version, send state, send
time, failure code and whether its answer was the accepted one.

## Restart without asking twice

Keep the node's private task states, answer records and send ledger together. Recover by
**task ID and lease version**, not task ID alone:

| Local evidence                                               | Recovery                                                                                                                                                                                                          |
| ------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Full answer, upload not acknowledged                         | Replay the saved result with the original answer ID, lease and source. Do not ask again or put it under another device's lease. If the task has been leased again in the meantime the replay comes back `stale`.  |
| Confirmed failure before send                                | Report `not_sent`. A newer lease is asked on any device, the same one included: since Jogeoai.Api 2026-12-15 the API grants it to the same device five minutes after that device's last attempt.       |
| Confirmed send at `sentAt`, failure before a complete answer | Report `sent` and the original timestamp. Only a new lease can authorize resending the original question. A Qwen busy continuation is not a replay.                                                |
| Click may have happened, no confirmation                     | Report `unknown`. Do not click again in this attempt and do not report it as `not_sent`. The API may lease the task to another device.                                                                            |

A lease that runs out with no report counts as a failed attempt: the API may lease the task to
another device. Lease expiry is not evidence that no question was sent, so the device's interval
is counted from the end of that lease.

If a send remains unconfirmed, the server can impose 100 seconds after the last possible
send. The collector may wait longer under its own limits. Keep the evidence directory on a filesystem supporting
directory sync. Lease and heartbeat responses supply server time through the HTTP `Date` header.
The node uses a monotonic deadline for sending and preserves its actual local UTC send timestamp.
The deadline is 3 seconds before the lease expiry: the header is cut to whole seconds, the
server's clock for it can lag by about a second, and the tap takes time.

Renewals continue during evidence writes, submission and retry waits. Missed renewals retry
at 1, 2, 4, 8 and then 15 seconds, earlier near expiry, subject to terminal rate limits.
`app_heartbeat_recovered` records recovery. Two consecutive unavailable binding reports or
terminal heartbeats pause new work (`app_admission_paused`); the next successful report or
terminal heartbeat resumes admission. Existing renewals and deliveries remain independent.

For a live result, a transport error, 5xx, malformed success response, 408 or 429 triggers
`app_result_retry` with the same backoff and original body, lease version and idempotency key.
A 429 also enforces `Retry-After`. No new fast retry starts beyond the confirmed lease window
or after ten minutes of retries. On stop or loss of that window, unacknowledged results stay
in the durable outbox. Only `accepted` or `duplicate` with a sample ID counts as delivered.
The server's overall lease cap and task deadline still apply. A longer lease gives transient
outages more room, at the cost of slower recovery after a crash.

For rollback, stop issuing new leases first. Drain or reconcile pending sends, answers and failures;
preserve the evidence directory, attempt history and settlements. Do not reset completed tasks.

Bindings that the old rules stopped after an ordinary failure are not resumed by the switch to
device-v1. Check each one and resume it by hand.

## Stopping

SIGINT / SIGTERM stops new leases and blocks new send intents. An already sent question
keeps its lease renewals and required citation reads during the grace period (10 minutes
by default). Lease loss and the hard deadline still abort collection. The attended local
trial can still interrupt its source read on a soft stop. Before maintenance, check for
in-flight work first; a long citation list may outlast the grace period.
The node makes a final delivery attempt for pending answers and failure reports. If the API is
unreachable, keep the evidence directory for the next start; a clean exit alone does not confirm
that the control plane received a result.

## Logs

JSON lines with identifiers, codes and counts only, never question or answer text. Useful
events: `app_bindings_reported` (active / stopped / unhealthy bindings), `app_task_leased`,
`app_task_attempted`, `app_sent_reported` (`disposition`), `app_sent_report_failed` (`kind`,
`code`), `app_result_submitted` (`disposition`, `sampleId`), `app_failure_reported`,
`app_lease_failed`, `app_result_submit_failed` (`kind`, `code`), `app_node_stopped`. For a task
that names an answer mode, `app_answer_mode_confirmed` (`mode`) precedes the send.

Count `app_task_admitted` events, not raw lease responses. `kind: "new"` is the first lease
of a task ID, including `backfill: true` for new backfill work. `kind: "retry"` is a later
lease of that ID, even on another device. `runId` identifies the batch. An older API gives
`backfill: null` (unknown origin). A duplicate lease or outbox replay is not another admission.
At shutdown `newBackfillTasks` is a subset of `newTasks`; `retryAttempts` is separate.
`leases` still counts raw nonempty responses. No counter implies a send or result acceptance.

A healthy task shows `app_sent_reported` with `accepted` a few seconds after the send, then
`app_result_submitted` with `accepted` and a `sampleId`.

On HTTP 401, `app_terminal_reauthorization_required` tells the operator to obtain a new code,
activate this terminal and restart `serve`. Pending sends, failures and answers survive the
restart. A disabled node (403) checks back at the heartbeat interval. A rate-limited node (429)
waits for `Retry-After`. With `credentialSource` `environment` the 401 message also says to
remove the two identity variables.

When the node is disabled while a question is in flight, that attempt is aborted at its next
heartbeat time (at most a third of the requested lease or 60 seconds under normal conditions), whichever request learned of it first. Its failure
report is kept in the task state and delivered after the node is enabled again.

The node retries a captured answer while the control plane is unreachable or refuses the node
itself (401, 403, 429), until it receives `accepted`, `duplicate`, `stale` or HTTP 409. A
refusal of the answer's own body is not retried: HTTP 400, 404, 413 or 422, or a body the
collector's contract rejects before sending (for example an answer over the size limit). The
node logs `app_result_submit_abandoned` once with the reason, records it under
`deliveryConflicts.result` in the task state and keeps the record on disk for an operator to
inspect.

`INVALID_SENT_AT` (HTTP 409) indicates incompatible send facts for this lease, such as two
different timestamps or a previous `not_sent` report. Check the saved task state, original
record and lease version. The node records the conflict in `deliveryConflicts` and keeps the
original evidence. The server uses its own timestamps for lease decisions.

### Search evidence in an accepted result

Deploy a Jogeoai API that accepts `searchState.queryAvailability` and `citationsPartial`
before upgrading nodes. The node submits observed terms with `available`, an empty array
with confirmed `empty`, and `null` terms for `unknown`, `not_exposed` or `unreadable`.
An older record with an empty keyword array and no availability is `unknown`.
See the private contract rules in the [local trial runbook](app-channel-local.md#citation-status).

New App results require a storable public URL for each submitted citation. A required list marked
partial or unreadable stays in local failure evidence with the recorded cause. The node
checks pending records against the same rule before sending them. A list explicitly marked
`searchResultsOnly: true` supplies search evidence and is excluded from the citation count.
For a task with a `citationRule`, a partial list can pass when the App states its size; see
[Source requirement](#source-requirement-citationrule).

On a Windows LDPlayer host, the App node was checked on-device with a local article and
a local connection that returned an empty response. In both cases it read the destination
from the browser address bar, closed the source through the native tab manager, and
retained the pre-existing tab. These checks used local links and placed no model question.

A separate device check used two local registration pages with the same title. The
source opened through an HTTP redirect. On both AI-01 in landscape and AI-02 in
portrait, the collector read the redirected address and closed only the newly opened
tab. The previously opened registration page was still present. On AI-02 all five
browser targets present before the check were also verified after cleanup. AI-02
also closed a page without an HTML title, for which the browser displayed the URL.
