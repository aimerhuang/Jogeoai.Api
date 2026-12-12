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

- It sends only the question text of a task it leased, as it is, in a new conversation. It never
  sends anything from the approved-question file.
- Login, CAPTCHA and device verification are recognised, never handled. The binding is reported
  (`login_required` / `challenge_required`) and the control plane stops it until an operator has
  dealt with it on the emulator and resumed the binding. What happens to the task is listed under
  [Failures](#failures).
- No fingerprint, stealth or humanized-input changes; no device property is changed.
- Screenshots, UI dumps and records stay in the local evidence directory. Only the screenshot's
  SHA-256 is submitted.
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
| `APP_COLLECTOR_LEASE_SECONDS`   | no       | Default 180 (60–900); renewed every third of it.                                                         |
| `APP_COLLECTOR_HTTP_TIMEOUT_MS` | no       | Default 15000.                                                                                           |
| `APP_COLLECTOR_DISPATCH_MODE`   | no       | `legacy` (default) or `wait`. See [Wait mode](#wait-mode).                                               |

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

## What happens while it runs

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
- A device gets a task when it is online, holds no other task and its interval is over. Binding
  intervals, platform intervals and daily question quotas are not used for device-v1 dispatch.
  Switches an operator or a safety stop has set still apply, each to its own binding or
  platform only: a stopped binding, a binding cooling down after a rate limit, a paused platform
  and a disabled platform entry.
- The API decides whether to issue a newer lease after a failed attempt. The same device
  can take an ordinary failure again only with confirmed, acknowledged evidence that it
  never sent the question. See [Restart without asking twice](#restart-without-asking-twice).
- Respect empty leases and their `retryAfterSeconds`. A busy or cooling device cannot switch
  Apps to start sooner; it does not delay another device. Without the control plane, do not send.
- Each answer is submitted with the screenshot hash. If the control plane is unreachable, the answer
  stays pending in `<evidence>/control-plane/tasks/` and is retried (every report cycle and at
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
- If a read ends with a required URL missing, including after a stop request, the local
  attempt records `citation_incomplete`. The node reports `collection_timeout` with the
  original send state, or `citation_incomplete` with a `failureDetail` once the control plane
  offers `failure-detail-v1` (see [Wait mode](#wait-mode)). The same check applies when replaying an older pending answer.
  The source rows and link diagnostics remain in local evidence. If a later footnote sheet
  fails, the record keeps the URLs already read from earlier sheets and marks the citation
  evidence partial. A failure report closes this attempt. Lists explicitly marked
  `searchResultsOnly: true` stay out of the submitted citations. For the Qwen 7.7.6.3122
  device review and local failure evidence, see [Links read by opening sources](app-channel-local.md#links-read-by-opening-sources).

To verify a deployed node on an authorized App run, find the accepted sample ID in
`app_result_submitted`. Compare the citation count in that sample with the required source
rows in its local record, and confirm each saved row has a URL. This checks the path through
storage even when a destination page is unavailable.

## Wait mode

Status 2026-12-12: implemented and covered by tests against a fake control plane and fake devices
on a virtual clock (`apps/collector/src/app-channel/node.wait.test.ts`). It has not run against a
real Jogeoai API, a real terminal or a real device.

In the default `legacy` mode every enabled binding asks for a lease in turn and the monitor scans
the devices every 15 seconds, also while there is nothing to do. With
`APP_COLLECTOR_DISPATCH_MODE=wait` an idle terminal touches no device: it sends a light
`terminal/heartbeat` at the heartbeat interval and keeps one `tasks/wait` long poll open, and the
control plane names a binding when it has a task that binding could take.

**Prerequisites.** The Jogeoai API must offer it: `AppChannel:CandidateWait:Enabled=true` makes
`bindings/report` answer with the capabilities `candidate-wait-v1` and `terminal-heartbeat-v1`;
migration 079 adds `failure-detail-v1`. Gateways in front of the API need a read timeout above
40 seconds for `tasks/wait`. The node picks the mode once, from its first successful report: with
the switch on and both words offered it logs `app_dispatch_mode` `{ mode: "wait", reason:
"negotiated" }`; otherwise `{ mode: "legacy", reason: "capability_missing" }` and it works exactly
as in legacy mode. With the switch off nothing changes and no such line is written.

**What it does.**

- At start: one device scan and one binding report, as before. No further scan.
- Idle: `app_terminal_heartbeat` once per heartbeat interval (the control plane's `runtime`, 60
  seconds until it says otherwise) and one wait at a time, held up to 25 seconds by the server.
  No ADB, Appium, foreground lock, screen, clipboard or `/leases` request.
- A `lease` hint: only the hinted device is checked: online (`getprop sys.boot_completed`), then
  the installed App version and the reviewed contract, the same calls the adapter makes before an
  attempt (the version is remembered for 10 minutes per device and App, and read again after a
  failure, an offline device or a changed contract file). If a check fails, nothing is leased and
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
- Pending sends, results and failure reports are still retried after every heartbeat, without
  waiting for the next task. A binding with an undelivered login, verification, rate-limit or
  emulator-refusal failure stays out of the waits until that report was delivered.
- Unreachable control plane or a 5xx: the wait is repeated after 1, 2, 4 … up to 60 seconds
  (`app_wait_failed` with `retryInSeconds`); a 429 waits at least as long as `Retry-After`. The
  node never falls back to asking every binding.
- Answers and failures are reported as in legacy mode. With `failure-detail-v1`,
  `citation_incomplete` and `recording_failed` keep their own codes instead of
  `collection_timeout`, and a failure carries `failureDetail`, a word from a closed list derived
  from the local cause (`other` when the cause is not on the list).

**Idle log.** After `app_node_started`, `app_bindings_reported` and `app_dispatch_mode`, an idle
terminal writes one `app_terminal_heartbeat` line per interval and nothing else. Repeated
`app_wait_failed` or `app_terminal_heartbeat_failed` lines mean the control plane is not answering.

**When the control plane withdraws it.** If a later report no longer offers the two words, or the
heartbeat or wait route answers 404 (switch turned off), the node logs
`app_dispatch_mode_downgrade_required` once, takes no new task, keeps sending binding reports at
the heartbeat interval and delivers what is pending. Restart `serve` to continue; it then picks
the mode again.

**Rollback.** Set `APP_COLLECTOR_DISPATCH_MODE=legacy` (or remove it) and restart `serve`; the API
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

There is no breaker for repeated ordinary failures. If an App's UI changes, that binding keeps
taking tasks and failing before send until an operator intervenes. The alerts view
(`GET /api/v1/admin/collector-app/alerts`) and the daily report list a binding whose last three
attempts all failed before send; disable it by hand. Nothing stops it automatically.

To trace one task, `GET /api/v1/admin/collector-app/tasks/{taskId}/attempts` returns its status
and outcome and, for every attempt, the device, account label, lease version, send state, send
time, failure code and whether its answer was the accepted one.

## Restart without asking twice

Keep the node's private task states, answer records and send ledger together. Recover by
**task ID and lease version**, not task ID alone:

| Local evidence                                               | Recovery                                                                                                                                                                                                          |
| ------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Full answer, upload not acknowledged                         | Replay the saved result with the original answer ID, lease and source. Do not ask again or put it under another device's lease. If the task has been leased again in the meantime the replay comes back `stale`.  |
| Confirmed failure before send                                | Report `not_sent`. A newer lease may return an ordinary failure to the same device only when the prior state is `reported`, no `sentAt` exists, the failure was acknowledged and there are no delivery conflicts. |
| Confirmed send at `sentAt`, failure before a complete answer | Report `sent` and the original timestamp. Only a new lease from the API can authorize another device to ask.                                                                                                      |
| Click may have happened, no confirmation                     | Report `unknown`. Do not click again in this attempt and do not report it as `not_sent`. The API may lease the task to another device.                                                                            |

A lease that runs out with no report counts as a failed attempt: the API may lease the task to
another device. Lease expiry is not evidence that no question was sent, so the device's interval
is counted from the end of that lease.

If a send remains unconfirmed, the device may wait up to 100 seconds after the last possible
send before taking a different task. Keep the evidence directory on a filesystem supporting
directory sync. Lease and heartbeat responses supply server time through the HTTP `Date` header.
The node uses a monotonic deadline for sending and preserves its actual local UTC send timestamp.
The deadline is 3 seconds before the lease expiry: the header is cut to whole seconds, the
server's clock for it can lag by about a second, and the tap takes time.

For rollback, stop issuing new leases first. Drain or reconcile pending sends, answers and failures;
preserve the evidence directory, attempt history and settlements. Do not reset completed tasks.

Bindings that the old rules stopped after an ordinary failure are not resumed by the switch to
device-v1. Check each one and resume it by hand.

## Stopping

SIGINT / SIGTERM stops new leases and gives the question in flight up to 10 minutes to finish.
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

A healthy task shows `app_sent_reported` with `accepted` a few seconds after the send, then
`app_result_submitted` with `accepted` and a `sampleId`.

On HTTP 401, `app_terminal_reauthorization_required` tells the operator to obtain a new code,
activate this terminal and restart `serve`. Pending sends, failures and answers survive the
restart. A disabled node (403) checks back at the heartbeat interval. A rate-limited node (429)
waits for `Retry-After`. With `credentialSource` `environment` the 401 message also says to
remove the two identity variables.

When the node is disabled while a question is in flight, that attempt is aborted at its next
heartbeat time (a third of the lease), whichever request learned of it first. Its failure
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

New App results require a storable public URL for each citation. A required list marked
partial or unreadable stays in local failure evidence with the recorded cause. The node
checks pending records against the same rule before sending them. A list explicitly marked
`searchResultsOnly: true` supplies search evidence and is excluded from the citation count.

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
