# AI Visibility Collector

This repository runs a control plane and regional collectors for monitoring questions across consumer AI platforms.

| Mode        | How it runs                                                                                                                                                                                                                                                                                                                     |
| ----------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Mock Web    | The default Compose stack schedules synthetic questions across ten platforms. Two regional collectors exercise leases, recovery and idempotent submission without opening a browser.                                                                                                                                            |
| Real Web    | Being rebuilt (2026-12-19): Camoufox, several accounts with one fixed identity each, the seven domestic platforms from a CN egress, results shaped like the App channel. See [the new Web PRD](docs/12-19-web-camoufox-cn/prd.md). The old adapters and their runbooks are withdrawn; the code stays only until it is replaced. |
| Android App | `collector:app:run` runs an attended local trial. Once an operator starts it with terminal credentials, `collector:app:serve` runs unattended and takes its tasks from the Jogeoai control plane.                                                                                                                               |

The [seven-platform routing table](docs/12-19-web-camoufox-cn/default-channel-routing.md) puts
DeepSeek, Qwen, Kimi and Doubao on Web first, Qingyan and Yuanbao on App first, and Wenxin on
Web only. Nodes prioritize their primary platforms when polling. Only the API assigns a task's
channel or switches it to a backup. Compare an exported admin route list with these preferences
using `pnpm -s collector:routes:plan` on stdin; it never changes the server.

The App node [counts first leases separately from retries](docs/runbooks/app-channel-node.md#logs).
A new backfill task counts once as new work, even if an earlier task for that question failed.

All App platforms [check citation links per answer](docs/runbooks/app-channel-local.md#links-read-by-opening-sources).
At least 80% of cited rows must have storable URLs. The collector retains all local rows,
submits only usable links and flags a reduced submission as partial. Missing lists still fail.
A leased task that carries a `citationRule` is stricter, on the App and the Web channel: the
platform must show at least one source, and the counts are reported. See
[Source requirement](docs/runbooks/app-channel-node.md#source-requirement-citationrule) (App) and
[the Web PRD](docs/12-19-web-camoufox-cn/prd.md) section 3.1. Upgrade the Jogeoai API first.
This is covered by unit tests only, not by a run on a real device or page.
Doubao rechecks the search state and source entry on the same answer. Zero cited rows fail
both live collection and outbox replay. The [App node](docs/runbooks/app-channel-node.md#stopping)
keeps renewing through result delivery and retries the original payload, not the question.
DeepSeek reads the current Android handoff or browser address, then resumes the same source list.
A missing Kimi control [pauses only that binding](docs/runbooks/app-channel-node.md#stopping).
The API, not this node, chooses first leases before retries on the same platform. Yuanbao closes a
leftover source reader or list before starting the next conversation.

The [historical Wenxin App reader](docs/runbooks/app-channel-local.md#wenxin-visual-reader)
is retained for reference only. Keep `ernie` App bindings disabled. Its historical search
results are local evidence, not citations.

[App answer long screenshots](docs/runbooks/app-answer-screenshot.md) are opt-in per reviewed
layout (`APP_COLLECTOR_LONG_SCREENSHOT=on`). New images include the verified question box
and answer body, not the action row. Citation lists are read as data, not
photographed. Trials keep the redacted PNG local; `serve` queues it separately after the API
accepts the answer (migration 086). Diagnostic screenshots are never uploaded. A binding
without a reviewed layout still collects answers and logs `layout_missing` when enabled.

[Web answer screenshots](docs/12-19-web-camoufox-cn/prd.md#33-网页回答长截图) are automatic
on all seven Camoufox platforms, including backup routes. `collector:web:trial --send` saves the
question-and-answer PNG locally; `collector:web:serve` declares its hash and sends the image only after result
acceptance. This is independent of the App switch. Keep `WEB_NODE_DATA_DIR` private and outside Git.

The Android browser mode (`collector:android-web:*`) was removed on 2026-12-11; the LDPlayer emulators now serve the Android App channel only.

Real accounts require an explicitly authorized run. A login, CAPTCHA or device-verification screen requires an operator.

## Requirements

- Node.js 24.22.3 (WebdriverIO, used by the App channel, declares 24.22.1 as its minimum on the 24 line)
- pnpm 10.34.5
- Docker 29+ with Compose
- PostgreSQL 18 (provided by Compose)

Playwright is pinned to 1.62.1; no browser is launched by the Mock Collector. Do not point a real Collector at the 4311 Mock queue or the 4312 development fixture queue.

## Browser question prefix

The Web and App collectors send the approved question verbatim, including whitespace.
Only the resident Qwen App node may [continue a busy conversation](docs/runbooks/app-channel-node.md#qwen-busy-replies)
on the original lease. It confirms the busy reply twice, checks for a late answer before sending
again, and counts each refused turn when backing off after a failed task.
Web tasks always require a usable citation link. Doubao includes its reference
list. Wenxin combines inline links with the current answer's
reference cards and sources under 「任务规划执行完成 → 调用工具 → 搜索网页」, without copying the
tool narration into the answer. The other five Web platforms use inline links only.
On the App channel without a `citationRule`, a complete answer without citations is
submitted with an empty list (except for Doubao, where it fails).
A platform can answer without searching. For recovery of older Web results, questions
sent between the introduction of the prefix on 2026-10-23 and its removal on 2026-11-16
included a fixed instruction to clear context, treat the question independently and search
the web, followed by two newlines and the question. Match the original outgoing message
when inspecting those conversations. Retrieve the exact historical text with
`git show 12e9513:apps/collector/src/web-question.ts` (`WEB_QUESTION_PREFIX`).

## Runbooks

- [Local development](docs/runbooks/local-development.md): regions and service tokens, resetting fixture data, the collector spool.
- Web channel: the per-platform smoke runbooks and the account-pool runbook were withdrawn on 2026-12-19. The [new Web PRD](docs/12-19-web-camoufox-cn/prd.md) holds the plan and test stages; new runbooks follow the implementation.
- [App channel on local emulators](docs/runbooks/app-channel-local.md): the `collector:app:*` commands, limits, contracts, failure classes.
- [App channel node (control-plane mode)](docs/runbooks/app-channel-node.md): `collector:app:activate` enrolls a terminal with an administrator code. `collector:app:serve` starts the resident node that leases App tasks from Jogeoai and submits answers. By default `serve` requests [wait mode](docs/runbooks/app-channel-node.md#wait-mode). After one startup scan a negotiated node waits without touching devices. If the API does not advertise both required capabilities the node logs `capability_missing` and uses legacy polling. See [LDPlayer host setup](docs/runbooks/app-channel-node.md#ldplayer-host-setup) before replacing a customized build.

Both App commands apply [terminal send limits](docs/runbooks/app-channel-node.md#terminal-send-limits) before starting new work: by default 300 seconds per device and 120 seconds per platform, plus 0–60 seconds to spread load. Existing server and trial limits still apply.

To run the App node or account pool from compiled JavaScript, build once with `pnpm --filter @aivc/collector build` after installing dependencies or changing the collector. Use `pnpm collector:app:serve:built` or `pnpm collector:pool:built` with the same host setup and configuration as the corresponding source command.

## Local setup

```bash
cp .env.example .env
npx -y pnpm@10.34.5 install --frozen-lockfile
docker compose up -d postgres
DATABASE_URL=postgres://ai_visibility:local-development-only@localhost:55432/ai_visibility npx -y pnpm@10.34.5 db:migrate
DATABASE_URL=postgres://ai_visibility:local-development-only@localhost:55432/ai_visibility npx -y pnpm@10.34.5 db:seed
DATABASE_URL=postgres://ai_visibility:local-development-only@localhost:55432/ai_visibility npx -y pnpm@10.34.5 db:schedule
```

The database schema is defined by the numbered SQL files in `packages/database/migrations`. The fixture is explicitly synthetic: one tenant, one brand project, ten stable platform entries, and thirty Chinese questions prefixed with `【合成测试】`. Scheduling the same Shanghai calendar date repeatedly reports 300 planned tasks and inserts no duplicates after the first run.

Start the complete Mock topology:

```bash
docker compose --env-file .env up -d --build
npx -y pnpm@10.34.5 compose:health
```

Compose builds separate API, Worker and Collector images with each application's production dependencies. Both regions use the same Collector image. The App node and its Appium tools run on the configured device host.

Local endpoints use non-default ports:

- API health: `http://127.0.0.1:4311/health`
- PostgreSQL: `127.0.0.1:55432`

## Quality gates

The [collector throughput baseline](docs/12-08-collector-throughput-w0-baseline/implement.md) gives the offline Doubao App command budget, Android Web idle simulation, and commands for summarizing historical task timings.

Choose checks for the changed behavior. Run a unit suite by file with
`pnpm exec vitest run --config vitest.config.ts <path-to-test>`. For documentation-only changes,
verify the affected commands, links and formatting. The workspace provides these checks:

```bash
npx -y pnpm@10.34.5 format:check
npx -y pnpm@10.34.5 lint
npx -y pnpm@10.34.5 typecheck
npx -y pnpm@10.34.5 test
npx -y pnpm@10.34.5 test:integration
npx -y pnpm@10.34.5 test:infrastructure
npx -y pnpm@10.34.5 secrets:check
npx -y pnpm@10.34.5 compose:config
```

The integration suite truncates and reseeds tables between cases. Use a disposable PostgreSQL database. It defaults to the local Compose database on port `55432` and accepts a `DATABASE_URL` override.

## Security boundary

Web collectors authenticate with a region-specific service token. The API rejects cross-region
leases, heartbeats and results. A resident App node authenticates to Jogeoai with its terminal
credential. Collectors receive no PostgreSQL credentials. Keep real credentials, browser
profiles, reviewed contracts and collected evidence outside Git and images. The values in
`.env.example` are for local development.
