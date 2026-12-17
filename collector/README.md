# AI Visibility Collector

This repository runs a control plane and regional collectors for monitoring questions across consumer AI platforms.

| Mode        | How it runs                                                                                                                                                                                                                                                                      |
| ----------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Mock Web    | The default Compose stack schedules synthetic questions across ten platforms. Two regional collectors exercise leases, recovery and idempotent submission without opening a browser.                                                                                             |
| Real Web    | An operator uses a dedicated browser profile and a reviewed page contract. The task guard admits eight platforms. Gemini supports login and readiness probes only. Claude has no native Web adapter. The optional account pool manages several authorized profiles per platform. |
| Android App | `collector:app:run` runs an attended local trial. Once an operator starts it with terminal credentials, `collector:app:serve` runs unattended and takes its tasks from the Jogeoai control plane.                                                                                |

The App node [counts first leases separately from retries](docs/runbooks/app-channel-node.md#logs).
A new backfill task counts once as new work, even if an earlier task for that question failed.

All App platforms [check citation links per answer](docs/runbooks/app-channel-local.md#links-read-by-opening-sources).
At least 80% of cited rows must have storable URLs. The collector retains all local rows,
submits only usable links and flags a reduced submission as partial. Missing lists still fail.
Doubao rechecks the search state and source entry on the same answer. Zero cited rows fail
both live collection and outbox replay. The [App node](docs/runbooks/app-channel-node.md#stopping)
keeps renewing through result delivery and retries the original payload, not the question.
DeepSeek reads the current Android handoff or browser address, then resumes the same source list.
A missing Kimi control [pauses only that binding](docs/runbooks/app-channel-node.md#stopping).
The API, not this node, chooses first leases before retries on the same platform. Yuanbao closes a
leftover source reader or list before starting the next conversation.

The [Wenxin App reader](docs/runbooks/app-channel-local.md#wenxin-visual-reader) (`ernie`)
copies plain-text answers and keeps ordered search titles, including repeated titles.
An optional second pass reads article addresses from the in-app browser. Missing addresses
stay null. These search results are local evidence, not citations. The reader requires
a private visual contract and remains disabled by default.

[App answer long screenshots](docs/runbooks/app-answer-screenshot.md) are opt-in per reviewed
layout (`APP_COLLECTOR_LONG_SCREENSHOT=on`). Trials keep the redacted PNG local; `serve`
queues it separately after the API accepts the answer (migration 086). Diagnostic screenshots
are never uploaded. On 2026-12-16 one live node enabled eight reviewed device/App layouts
after local checks on existing conversations. Registration and leasing succeeded; screenshot
storage still needs a receipt from a new accepted task.

The Android browser mode (`collector:android-web:*`) was removed on 2026-12-11; the LDPlayer emulators now serve the Android App channel only.

Real accounts require an explicitly authorized run. A login, CAPTCHA or device-verification screen requires an operator.

## Requirements

- Node.js 24.22.3 (WebdriverIO, used by the App channel, declares 24.22.1 as its minimum on the 24 line)
- pnpm 10.34.5
- Docker 29+ with Compose
- PostgreSQL 18 (provided by Compose)

Playwright is pinned to 1.62.1; no browser is launched by the Mock Collector. See [real Doubao smoke setup](docs/runbooks/real-doubao-smoke.md) for the isolated API 4314 path. Do not point a real Collector at the 4311 Mock queue or the 4312 development fixture queue.

## Browser question prefix

The Web and App collectors send the approved question verbatim, including whitespace.
Only the resident Qwen App node may [continue a busy conversation](docs/runbooks/app-channel-node.md#qwen-busy-replies)
on the original lease. A complete answer without citations is submitted with an empty list.
A platform can answer without searching. For recovery of older Web results, questions
sent between the introduction of the prefix on 2026-10-23 and its removal on 2026-11-16
included a fixed instruction to clear context, treat the question independently and search
the web, followed by two newlines and the question. Match the original outgoing message
when inspecting those conversations. Retrieve the exact historical text with
`git show 12e9513:apps/collector/src/web-question.ts` (`WEB_QUESTION_PREFIX`).

## Runbooks

- [Local development](docs/runbooks/local-development.md): regions and service tokens, resetting fixture data, the collector spool.
- Native Web setup and page review: [Doubao](docs/runbooks/real-doubao-smoke.md), [Ernie](docs/runbooks/real-ernie-smoke.md), [Qingyan](docs/runbooks/real-qingyan-smoke.md), [Qwen](docs/runbooks/real-qwen-smoke.md), [DeepSeek](docs/runbooks/real-deepseek-smoke.md), [Tencent Yuanbao](docs/runbooks/real-yuanbao-smoke.md), [ChatGPT](docs/runbooks/real-chatgpt-smoke.md), [Gemini](docs/runbooks/real-gemini-smoke.md). Kimi uses the shared Web flow and has no separate runbook.
- [Account pool and challenge cooldown](docs/runbooks/account-pool.md): several accounts per platform, quotas, breaker, the pool supervisor.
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
