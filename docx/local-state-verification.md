# 本机状态核对

本文按日期保留证据，顶部为最近核对；历史进程、配置、库清单和测试结果不能外推为当前状态。功能合同仍在 [README](../README.md) 和各模块说明。

## 2026-12-29 再次只重建 API（前两条来自不同维度）

- **内容**：优先事项的第 2 条取其他维度里最严重的，规则见[官网诊断报告](site-reports.md)。没有迁移，Worker 没有变。
- **部署**：同下一条的副本，只叠加 `SiteCheckService` 与 `SiteDiagnosisRules`。API `768150169189`，`/health/live`、`/health/ready` 200，未登录 401，启动后没有错误。
- **真实试用**：szulink.com.cn 的前 2 条来自「品牌识别」和「内容可引用性」，5 条都是「重要」。
- **回滚**：先确认没有生成中的报告，再把 `jogeoai-api:pre-site-severity-20261229b`（即下一条的版本）重新打成 `:local`，`up -d --no-build --no-deps api`。

## 2026-12-29 只重建 API（优先事项按严重程度排序）

- **内容**：官网诊断的优先事项最严重的在前，PDF 改用「严重 / 重要 / 一般」，规则见[官网诊断报告](site-reports.md)。没有迁移，Worker 没有变。
- **部署**：由 `.local/site-check/deploy-src` 叠加 `SiteCheckService`、`SiteDiagnosisRules`、`SiteReportPdfRenderer` 三个文件构建（叠加前的在 `.local/site-severity/before.tgz`）。API `597fb4f73433`，`/health/live`、`/health/ready` 200，未登录 401，启动后没有错误。
- **真实试用**：szulink.com.cn 诊断完成并锁定，5 条依次为 4 条「重要」、1 条「一般」，未登录只返回前 2 条，日志里没有网址。PDF 没有在本机真实下载。
- **回滚**：先确认没有生成中的报告，再把 `jogeoai-api:pre-site-severity-20261229` 重新打成 `:local`，`up -d --no-build --no-deps api`。

## 2026-12-28 18:08 执行 097 并只重建 API（官网诊断报告）

- **内容**：首页锁定、报告管理、PDF 与 50 积分，见[官网诊断报告](site-reports.md)；同批带上谷歌新账号从诊断结果页注册后先回到结果页。Worker 没有变。
- **备份与迁移**：全库备份 `.backups/jogeoai-before-097-20261228180713.sql.gz`（完整性已核对），应用账号执行 097 用时约 1 秒；账本 5,525 行、合计与各团队余额执行前后一致。
- **部署**：由 `.local/site-check/deploy-src` 叠加构建（`ManagementStore.Onboarding`、`CreditUsageModels`、`CreditStore.Usage`、`Program.cs` 逐处补，不含未发布的 096 与主备渠道改动；叠加前的源码在 `.local/site-report/deploy-src-before.tgz`）。API `400bfe8c01e0`，`/health/ready` 200，未登录 401，启动后没有错误。
- **真实试用**：szulink 诊断 93 秒，未登录只返回 2 条做法、没有介绍和技术明细，进行中也没有带出；快照保存 7 天，日志里没有网址。登录后领取、付费生成与下载待用户登录后核对。
- **回滚**：先确认没有生成中的报告，再把 `jogeoai-api:pre-site-report-20261228` 重新打成 `:local`，`up -d --no-build --no-deps api`；前端须同时退回，097 保留即可。

## 2026-12-28 只重建 API（官网诊断第二版）

- **内容**：把 12 项检查改为六个维度的[官网诊断](site-readability-check.md)，内容分析使用本机已配置的模型网关。没有迁移，Worker 没有变。
- **部署**：仍由 `.local/site-check/deploy-src` 构建，API `883c1881afea`。`/health/ready` 200，未登录 401，日志里没有网址。
- **真实试用**：固德威 62 秒、szulink 73 秒，都有 6 个维度和 5 项优先提升。
- **回滚**：把 `jogeoai-api:pre-site-diagnosis-20261228`（即下一条的版本）重新打成 `:local`，再 `up -d --no-build --no-deps api`；前端须同时退回。

## 2026-12-28 12:01 只重建 API（首页官网 AI 可读性检测）

- **内容**：只含[官网 AI 可读性检测](site-readability-check.md)的新文件和 `Program.cs` 两处注册。没有迁移，Worker 没有变。
- **镜像由 `.local/site-check/deploy-src` 构建**：即下一条的 `deploy-src` 加本次文件，不含国内平台主备渠道与系统告警。执行 093 / 094 之前仍不要对当前源码运行 `up -d --build`。
- **部署**：API `9440d87ba7ca`；`.local/docker/compose.local.yml` 的 api 加了 `SiteCheck__Enabled: "true"`。`/health/live`、`/health/ready` 200，未登录 401，日志里没有网址。
- **真实试用**：经前端开发服务器检测有赞（12 项通过）、飞书（7 项有问题）、苏泊尔（拒绝访问）和不存在的域名，结果符合预期。
- **旧体检**：`FreeCheck__Enabled` 没有改，接口仍开着，只是新首页不再有入口。
- **回滚**：把 `jogeoai-api:pre-site-check-20261228` 重新打成 `:local`，去掉 compose 里的 `SiteCheck__Enabled`，再 `up -d --no-build --no-deps api`。

## 2026-12-24 16:17 重建 API / Worker（文章正文去掉引用与链接，v12）

- **内容**：只含 v12（见[内容管理说明](content-management.md)「按文章类型生成」）。没有迁移。
- **镜像由 `.local/typed-no-citation-20261224/deploy-src` 构建**：即下一条的 `deploy-src` 加本次改动的 4 个源码文件，不含国内平台主备渠道与系统告警。执行 093 / 094 之前仍不要对当前源码运行 `up -d --build`。
- **部署**：重建前没有在途文章任务。API `8ab114014722`、Worker `c2d4bf7fc23f`；`/health/live`、`/health/ready` 200，启动后没有错误日志。
- **测试**：在部署源码上定向测试 293 项通过、17 项因未设数据库连接跳过。
- **真实生成**：榜单型一篇（任务 d19a4af9 / 文章 36932aa6），gpt-6.3-astra 第 1 次写成，154 秒，约 6,900 字；正文没有编号、来源段落、资料入口列、链接或网址，版本仍存有 8 条来源；可用积分 10,140 → 10,040。正文见 [ranking.md](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/no-citation-20261224/ranking.md)。对比型和科普选购型没有真实生成。
- **回滚**：把两个 `pre-nocite-20261224` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-24 15:38 重建 API / Worker（链接追踪停止扣积分）

- **内容**：只含链接追踪停止扣费（见[内容管理说明](content-management.md)的「链接自动发现」）。没有迁移。
- **镜像不是由当前源码构建的**：当前源码还含国内平台主备渠道与系统告警，本机 `jogeoai` 未执行 093–095。镜像由 `.local/link-credit-removal/deploy-src` 构建，即 `.local/channel-unify/baseline-20261223/api`（PDB 源码哈希核对与上一版镜像一致）加本次改动的 8 个文件。执行 093 / 094 之前不要对当前源码运行 `up -d --build`。
- **部署**：先停旧 Worker，再启动新 API `ee6a08dfec61`、Worker `17632ad0e193`。`/health/live`、`/health/ready` 200，OpenAPI 已没有 `article-monitoring/billing`。
- **退回预占**：当天 99 条链接的 `held` 轮次改为 `released`，退回 990 积分；可用 9,150 → 10,140，预留 1,710 → 720，累计消耗不变。
- **回滚**：把两个 `pre-linkfree-20261224` 镜像重新打成 `:local`，再 `up -d --no-build api worker`；旧版会恢复每日扣费。

## 2026-12-23 11:05 同时重建 API / Worker（删除文章 v4–v9 的旧核查代码）

- **内容**：经用户同意删除参数卡与事实核查的源码 19 个文件、单测 11 个文件，备份在 `.local/typed-legacy-check-20261223/before-delete.tgz`。文章写法不变；只有一个写作模型时改由 480 秒总上限结束，见[定稿方案](../.trellis/tasks/12-22-article-typed-generation-p1-api/fix-design-9.md)。没有迁移。
- **部署**：重建前没有在途文章任务。镜像 API `b4207d55e0f8`、Worker `6218e43c49e8`；回滚镜像 `pre-legacy-removal-20261223`（即 10:33 的 v11）。`/health/live`、`/health/ready` 200，两个容器启动后没有错误日志。
- **测试**：构建 0 错误；定向测试 1249 项通过，1 项失败为已知无关的 `TenantFreezeEndpointTests.ExemptWriteEndpointsMatchTheReviewedList`；隔离库 `jogeoai_content_test_typed1222` 上 `ArticleStudioSubmitSqlTests` 4 项通过。
- **真实生成（11:12）**：对比型一篇，由 gpt-6.3-astra 一次写成，处理 183 秒，可用积分 10,350 → 10,250，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v11-skill-only-20261223.md)。11:46 从本机前端页面（3029）提交榜单型一篇，163 秒写成，可用积分 10,250 → 10,150。

## 2026-12-23 09:52 同时重建 API / Worker（文章生成 v11：只用 skill 原文，用户已确认采用）

- **部署**：没有新迁移。回滚镜像 `pre-typedv11-20261223`（即 v10）；当前镜像 API `163f469cdffd`、Worker `3757c4bbfe36`。`/health/ready` 200。
- **真实生成**：三种类型各成功一篇（科普选购型由 gpt-6.3-astra 写成，另两篇由备用的 deepseek-flash 写成），可用积分 10,950 → 10,650，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v11-skill-only-20261223.md)。
- **10:13 再次同时重建**（镜像 API `7e056f321d4b`、Worker `f3d6a655367f`）：整篇上限改为 480 秒，提问只用来识别关键词；后台把 gpt-6.3-astra 的单次超时改为 360 秒、思考开启。三种类型各成功一篇，都由 astra 写成，每篇 159–172 秒，可用积分 10,650 → 10,350。

- **10:33 定稿后再次同时重建**（镜像 API `4794813fdaf9`、Worker `2eaeb62585bd`）：带上独立复核确认的修复，健康检查 200。这次重建后没有再真实生成文章。
- **回滚到 v10**：文章任务跑完后，把两个 `pre-typedv11-20261223` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-23 00:14 同时重建 API / Worker（文章生成简化 v10）

用户同意后重建，没有新迁移。重建前没有待执行或执行中的文章任务；源码与上一次重建相比只有文章生成的改动。

- **部署**：回滚镜像 `jogeoai-api:pre-typedv10-20261223`（`685e965db466`）、`jogeoai-worker:pre-typedv10-20261223`（`986c1412eb63`）；新镜像 API `684e0085752d`、Worker `1e8cafcec802`，同时启动。
- **核对**：`/health/live`、`/health/ready` 200；两个容器里的程序集都含 `article-writing-v10`，不含 v9。
- **真实生成**：三种类型各一篇，都一次成功，每篇 87–93 秒（v9 为 263–284 秒）；可用积分 11,550 → 11,250，预留不变。两处产品名写错，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v10-20261223.md)。
- **换模型再测（08:57 起）**：用户在后台改为只启用 `grok-4.7`（思考开启），停用 gpt-6.2-sol 与 deepseek-flash；同样三个问题都成功，每篇 190–221 秒，榜单型超长约 1.8 倍，一处产品名写错；可用积分 11,250 → 10,950。见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v10-grok-20261223.md)。
- **未验证**：每种类型只生成一篇；超时、重启后续写没有真实触发；前端未接入，没有发布到其他环境。
- **回滚**：文章任务跑完后，把两个 `pre-typedv10-20261223` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 22:07 同时重建 API / Worker（文章第六轮修复 v9）

用户同意后重建，没有新迁移。重建前核对没有生效中的租约；源码与上一次重建相比只有文章生成的改动。

- **部署**：回滚镜像 `jogeoai-api:pre-typedv9-20261222`（`1d4a9adf208f`）、`jogeoai-worker:pre-typedv9-20261222`（`31dd5ce82388`）；新镜像 API `685e965db466`、Worker `986c1412eb63`，22:07:16 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v9`，不含 v8。
- **真实生成**：三种类型各一篇，都一次成功，由 gpt-6.2-sol 写成，可用积分 12,850 → 12,550，预留不变。没有数值抄错；官网两页数值不同没有指出，要先修改再用，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v9-20261222.md)。
- **未验证**：每种类型只生成一篇；前端未接入，没有发布到其他环境。
- **回滚**：文章任务跑完后，把两个 `pre-typedv9-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 17:36 同时重建 API / Worker（文章第五轮修复 v8）

- **授权**：用户 2026-12-22 同意复核完成后重建本机 API / Worker，并真实生成 3 篇文章。没有迁移，未备份数据库。
- **重建前**：10 张带租约的任务表都没有有效租约，文章任务没有在途。
- **部署**：回滚镜像 `jogeoai-api:pre-typedv8-20261222`（`5fb559b9c98d`）、`jogeoai-worker:pre-typedv8-20261222`（`dd843d2e4682`）；新镜像 API `1d4a9adf208f`、Worker `31dd5ce82388`，17:36:30 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v8`，不含 v7。
- **真实生成**：三种类型各一篇，都一次成功，由 gpt-6.2-sol 写成，可用积分 13,150 → 12,850，预留不变。数值和型号没有发现写错；对比型有一项参数名写错、误说资料有差异，部分内部用语写进正文，要先修改再用，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v8-20261222.md)。
- **未验证**：新代码上的下一轮每日监控（本机主轮 00:01）。
- **回滚**：文章任务跑完后，把两个 `pre-typedv8-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 16:08 同时重建 API / Worker（文章第四轮修复 v7）

- **授权**：用户 2026-12-22 同意重建本机 API / Worker，并真实生成 1 篇文章。没有迁移，未备份数据库。
- **重建前**：10 张带租约的任务表都没有有效租约，文章任务没有在途；14:54 之后 `src` 只有第四轮修复的 6 个文件有改动。
- **部署**：回滚镜像 `jogeoai-api:pre-typedv7-20261222`（`c53b4daf9ed1`）、`jogeoai-worker:pre-typedv7-20261222`（`48461846fecd`）；新镜像 API `5fb559b9c98d`、Worker `dd843d2e4682`，16:08:28 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v7`，不含 v6。
- **真实生成**：对比型一篇成功，由 gpt-6.2-sol 写成，可用积分 13,250 → 13,150，预留不变。竞品都写到了，但两处竞品参数写错，质量未通过，见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v7-20261222.md)。
- **未验证**：榜单型和科普选购型在 v7 上的真实生成；新代码上的下一轮每日监控（本机主轮 00:01）。
- **回滚**：文章任务跑完后，把两个 `pre-typedv7-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 14:55 同时重建 API / Worker（文章第三轮修复 v6）

- **授权**：用户 2026-12-22 同意重建本机 API / Worker，并真实生成 3 篇文章。没有迁移，未备份数据库。
- **重建前**：10 张带租约的任务表都没有有效租约，文章任务没有在途；13:18 之后 `src` 只有第三轮修复的 9 个文件有改动。
- **部署**：回滚镜像 `jogeoai-api:pre-typedv6-20261222`（`99cd7d0fc939`）、`jogeoai-worker:pre-typedv6-20261222`（`0f73e4778c9f`）；新镜像 API `c53b4daf9ed1`、Worker `48461846fecd`，14:55:05 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v6`，不含 v5。
- **真实生成**：三种类型都成功，都由 gpt-6.2-sol 写成，可用积分 13,550 → 13,250，预留不变。三篇可作初稿，见[复验记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v6-20261222.md)。
- **未验证**：新代码上的下一轮每日监控（本机主轮 00:01）。
- **回滚**：文章任务跑完后，把两个 `pre-typedv6-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 13:19 同时重建 API / Worker（文章第二轮修复 v5）

- **授权**：用户 2026-12-22 同意重建本机 API / Worker，并真实生成 3 篇文章。没有迁移，未备份数据库。
- **重建前**：10 张带租约的任务表都没有有效租约，文章任务没有在途；11:28 之后 `src` 只有第二轮修复的 16 个文件有改动。
- **部署**：回滚镜像 `jogeoai-api:pre-typedv5-20261222`（`a5da1a5363ef`）、`jogeoai-worker:pre-typedv5-20261222`（`cea0aed21c86`）；新镜像 API `99cd7d0fc939`、Worker `0f73e4778c9f`，13:18:59 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v5`，不含 v4。
- **真实生成**：三种类型都成功，可用积分 14,150 → 13,850，预留不变。对比型写错一家竞品的名字，质量未全部通过，见[复验记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v5-20261222.md)。
- **监控轮次**：本机主轮时刻是 00:01，当天的轮次在两次重建之前已完成；新代码上的下一轮未验证。
- **gpt-6.2-sol**：用户重新配置地址后，13:41 起真实生成三篇，都成功，可用积分 13,850 → 13,550；对比型和榜单型由 sol 写成，科普选购型退回 deepseek-flash。质量见[核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v5-sol-20261222.md)。没有重建，仍是 v5。
- **回滚**：文章任务跑完后，把两个 `pre-typedv5-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 10:21 真实生成三种类型文章各一篇（ulinktek）

- **授权**：用户 2026-12-22 同意生成 3 篇、消耗 300 积分，并在 3029 浏览器面板登录；提交走该登录会话。
- **结果**：榜单型（文章 `136d95ab…`）、对比型（`4e586885…`，自动判为榜单型后手动改）、科普选购型（`24ad4006…`）都一次成功，10:24 前全部完成；可用积分 14,650 → 14,350，预留不变。
- **模型**：首选 gpt-6.2-sol 的网关 TLS 握手失败，从宿主机直接连接同样失败，原因未查明；三篇都自动回退到 deepseek-flash。
- **质量**：没有「待补充」「待核」类占位；但有参数写错、26 处「未披露」、自家软文被当成第三方等问题，未通过。明细见 [核对记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-20261222.md)。
- **保留**：三篇文章留在该品牌的文章列表里，没有对外发布。

## 2026-12-22 11:28 同时重建 API / Worker（文章质量修复 v4）

- **授权**：用户 2026-12-22 同意重建本机 API / Worker，并真实生成 3 篇文章。没有迁移，未备份数据库。
- **重建前**：10 张带租约的任务表都没有有效租约，文章任务没有在途；09:57 之后 `src` 只有本次修复的 10 个文件有改动。
- **部署**：回滚镜像 `jogeoai-api:pre-typedv4-20261222`（`914daf06fda5`）、`jogeoai-worker:pre-typedv4-20261222`（`391e2c070803`）；新镜像 API `a5da1a5363ef`、Worker `cea0aed21c86`，11:28:16 同时启动。
- **核对**：`/health/live`、`/health/ready` 200，未登录 401；两个容器里的程序集都含 `article-writing-v4`，不含 v3。
- **真实生成**：榜单型、科普选购型成功，对比型失败并退回积分，可用积分 14,350 → 14,150。质量未通过，见[复验记录](../.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v4-20261222.md)。
- **未验证**：gpt-6.2-sol 的写作质量（仍连不上）。
- **回滚**：文章任务跑完后，把两个 `pre-typedv4-20261222` 镜像重新打成 `:local`，再 `up -d --no-build api worker`。

## 2026-12-22 09:58 执行 092，同时重建 API / Worker（文章按类型生成一期后端）

- **授权**：用户 2026-12-22 同意备份本机 `jogeoai`、执行 092，并同时重建 5260 的 API 和 Worker（Trellis `12-22-article-typed-generation-p1-api`）。真实生成文章未授权，未执行。
- **备份**：09:56 用 root 全库备份到 `.backups/jogeoai-db-pre-092-20261222-095619.sql.gz`（77 MB，权限 600，gzip 校验通过，dump 完整）。
- **迁移**：应用账号、utf8mb4 执行 092：`content_article_versions.sources_json` 已加、JSON 体积约束已含该列、临时过程无残留；既有 12 个版本的行数与内容校验和不变，来源列表均为空。
- **部署**：回滚镜像 `jogeoai-api:pre-092-20261222`（`dd857b486fa9`）、`jogeoai-worker:pre-092-20261222`（`97e6fddb5b0b`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `914daf06fda5`、Worker `391e2c070803`，两者 09:58:02 同时启动。上次构建之后，`src` 与 `db` 里只有本任务的改动。
- **在途任务**：重建前确认文章任务没有在途（成功 7、失败 4）。采集任务的租约检查因 SQL 列名写错，重建前没有查成，重建后补查：采集、分析、口碑、研究与知识库等任务表都没有残留租约，`provider_tasks` 在 09:40 之后没有更新，也没有非终态的可执行任务。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问 `collection-channels` 与 `article-studio/prepare` 401；OpenAPI 327 个路径，含 `articleType`、三种类型的可用性与版本 `sources` 的中文说明；启动日志只有既有的「078 未执行」和端口绑定两条警告。
- **未验证**（重建当时）：真实模型生成与登录会话下的真实返回（已于 10:21 补验，见上一节）；重建后的 12:01 监控轮次；前端未接入。
- **回滚**：等新类型的在途文章任务跑完，把两个 `pre-092-20261222` 镜像重新打成 `:local` 后 `up -d --no-build api worker`；需要时再执行 `rollback/092_article_version_sources_rollback.sql`（会丢失已保存的来源列表）。

## 2026-12-21 16:4x 按 PR #2 同步后同时重建 API / Worker，关闭「网页采集」

- **授权**：用户 2026-12-21 要求「重建 5260 并关闭网页采集开关」。
- **重建前**：没有租约中的任务；排队中的 App 任务 87 条、旧桌面网页（`domestic_collector`，2026-10）任务 14 条，没有在途的网页端（`web_collector`）任务。
- **部署**：回滚镜像 `jogeoai-api:pre-590sync-20261221`（`5f224e7db300`）、`jogeoai-worker:pre-590sync-20261221`（`2c7b0d19a669`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `dd857b486fa9`、Worker `97e6fddb5b0b`，两者同时启动。代码为本地按公开仓库 PR #2（`88129bc`）同步后的工作树，含远端 `590aa83`（App 首领优先与失败退避），无新迁移。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问 `/api/v1/admin/collection-channels` 401；OpenAPI 327 个路径；启动日志只有既有的「078 未执行」警告。
- **关闭开关**：3029（`jogeoai-web-real-3029`，新前端代码）系统管理员会话在「模型配置 → 总控」关闭「网页采集」，确认框显示「当前有 2 个品牌启用了该渠道」与「已勾选的网页端配置保留」。之后接口返回 `web` 为关闭，品牌目标接口不再返回网页端行；库里 `collection_channel_switches.web=0`，两个品牌的 4 个网页端目标仍为启用（保留），在途网页端任务 0 条。
- **回滚**：把两个 `pre-590sync-20261221` 镜像重新打成 `:local` 后 `up -d --no-build api worker`；重新打开开关在后台「总控」操作。

## 2026-12-21 14:01 执行 091，同时重建 API / Worker（国内模型监控配置增加网页端采集，T5），即时时隙真实采集通过

- **授权**：用户 2026-12-21 同意备份并执行 091、重建 5260，打开「网页采集」开关，狮心格斗俱乐部勾网页端并采集（Trellis `12-21-web-channel-monitoring`）；优联科技勾 DeepSeek 网页端由用户另行指定；网页节点由用户要求启动、之后要求停止。
- **备份**：14:01 全库备份到 `.backups/jogeoai-db-pre-091-20261221-140148.sql.gz`。
- **迁移**：应用账号、utf8mb4 执行 091（开关表约束加 `web`、写入 `web` = 关闭、给已保存的团队默认补网页端单元格，不改 `site_targets`）。
- **部署**：回滚镜像 `jogeoai-api:pre-091-20261221`（`c4946779e0ef`）、`jogeoai-worker:pre-091-20261221`（`93d16a1fcdcc`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `5f224e7db300`、Worker `2c7b0d19a669`，两者同时启动。
- **核对**：`/health/live`、`/health/ready` 200；未登录 401；OpenAPI 327 个路径。
- **真实页面与采集**（3029 `jogeoai-web-real-3029` → 5260，新前端代码）：后台打开「网页采集」；狮心格斗俱乐部勾 DeepSeek / 元宝 / 千问网页端，预估约 30 积分/天、明细三行；优联科技勾 DeepSeek 网页端（12 题）。即时时隙展开 15 条 `consumer_web` + `web_node` 任务，两笔预留 30 + 120 积分。启动网页节点（终端 `t-krvc98f0c2`，账号 deepseek-01 / tencent_yuanbao-01 / qwen-01）后 15 次领取、15 次提交全部 accepted，没有重复发题；引用 150 / 13 / 9 / 4 条入库；两笔预留 captured 共 150 积分，两次运行 succeeded。回答记录页显示「网页」标签与「DeepSeek · 网页 · 快速」。
- **当前状态**：网页节点已停止；「网页采集」开关仍为开启，两个品牌的网页端仍勾选。按设计，之后的 12:01 轮次会为这两个品牌生成网页时隙并预留积分；网页节点不运行时，这些任务到截止（下一轮前 30 分钟）按未采集收尾、退回积分——这一点尚未在真实轮次上观察到。
- **未验证**：真实 12:01 常规轮次；补采与截止扫尾在真实后端；文心 / 豆包 / Kimi / 智谱网页端（无绑定）；前端夹具全量走查；生产量级执行计划（领取、截止、待执行时隙排序的文件排序）；同平台多账号并发派单；App 终端在新代码上的领取。
- **回滚**：后台关闭「网页采集」→ 执行 `db/migrations/rollback/091_web_channel_monitoring_pre_rollback.sql` → 把两个 `pre-091-20261221` 镜像重新打成 `:local` 后 `up -d --no-build api worker` → 再执行一次 pre_rollback → 需要时执行 `rollback/091_web_channel_monitoring_rollback.sql`（有在途网页监控任务时拒绝）。
- **清理**（用户 2026-12-21 确认）：本任务经用户同意建的 12 个隔离库 `jogeoai_admin_monitoring_test`、`jogeoai_admin_tenants_test`、`jogeoai_admin_tenants_test_wc1221a`、`jogeoai_admin_tenants_test_wc1221old`、`jogeoai_answer_mode_test_wc1221f`、`jogeoai_app_channel_test_wc1221a` / `c` / `d` / `e`、`jogeoai_collection_channel_wc1221b`、`jogeoai_prompt_scope_wc1221a`、`jogeoai_team_monitoring_test_wc1221a`（各 162 张表）已撤销应用账号授权后删除；Compose MySQL 现有 `jogeoai` 与 `jogeoai_schema_probe_test`。网页节点已停止；「网页采集」开关已于 16:4x 关闭（见上一节），两个品牌的网页端配置保留。
- **后续同步**：公开仓库 PR #2（分支 `web-channel-monitoring-t5`，提交 `88129bc`）在本任务与 089 信源管理之外三方合并了远端 `590aa83`（App 首领优先与失败退避）；本地后端已于同日按该提交同步 21 个文件（原文件备份 `.backups/sync-88129bc-20261221/`），构建与 App 定向测试 163 项通过。本机 5260 已于 16:4x 按同步后的代码重建（见上一节），本地采集端仍比公开仓库旧（37 个文件，未同步）。

## 2026-12-20 22:11 执行 090，同时重建 API / Worker（网页节点接入 API），端到端通过

- **授权**：用户 2026-12-20 同意备份后在本机执行 090、同时重建 API / Worker 并做端到端（Trellis `12-20-web-node-api`）。
- **备份**：22:11 用 root 全库备份到 `.backups/jogeoai-db-pre-090-20261220-221139.sql.gz`（76 MB，权限 600，dump 完整）。
- **迁移**：应用账号、utf8mb4 执行 090：`ck_android_web_executor` 已含 web_node，`collector_app_bindings.channel` 已加（现有 13 条绑定全部为 app），账号唯一键为 (channel, platform_code, account_label)。
- **部署**：回滚镜像 `jogeoai-api:pre-090-20261220`（`5813a44f652c`）、`jogeoai-worker:pre-090-20261220`（`3cc4dcbe245a`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `2df4cf205551`、Worker `881afe1d6010`，两者同时启动。12-18 部署之后工作树里只有本任务的改动。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问 `/api/v1/admin/collector-app/nodes` 401；OpenAPI 含 `requiredWebExecutor` 与绑定 `channel` 的中文说明；两个容器启动日志无错误。
- **端到端**（用户放行临时系统管理员会话后执行，会话行与本地令牌用后已删除，旧令牌 401）：为网页节点发激活码（终端 `t-krvc98f0c2`，设备上限 9），采集端 `collector:web:activate` / `serve`（账号 deepseek-01、tencent_yuanbao-01、qwen-01）。
  - 第一次运行 `485d71b4-…`（ulinktek 1 题 × DeepSeek / 元宝 / 千问）暴露两个缺陷：采集端每轮清理本地暂存时把仍在进行的任务当成中断，发出 post_send 失败；后端把网页任务的发后失败重新排队。三条结果因此被判 stale、任务被重派，**元宝第二次发出同一问题**。处理：停节点；修采集端（不碰进行中的任务）与后端（网页任务发后失败直接结束，只有未发失败才重排），补测试；同时重建 API `c4946779e0ef` / Worker `93d16a1fcdcc`；元宝任务按 id 窄更新为 retryable_failed 后，三条任务都经网页节点领取并上报 unknown，由系统按未采集关闭（terminal_failed，检测 cancelled / APP_NOT_COLLECTED_FAILED，运行 cancelled），未再发题、不计费。
  - 第二次运行 `db60e3f8-…`：三个账号各领 1 次、各发 1 次，全部 accepted；任务与检测 succeeded，capture_mode=scraped、provider=domestic_collector，引用 15 / 11 / 14 条全部入库，积分记录 0，运行 succeeded；回答详情接口返回 channel=web、captureMode=scraped、引用数一致。
- **未验证**：长截图（采集端未生成）、断网与重启恢复、多账号同平台并发派单、深度思考模式。
- **回滚**：把两个 `pre-090-20261220` 镜像重新打成 `:local` 后 `up -d --no-build api worker`；090 的列与约束对旧代码无影响可保留，需要回滚时按 `db/migrations/rollback/090_web_node_channel_rollback.sql`（存在网页绑定或 web_node 任务时拒绝）。
- **清理**（用户 2026-12-21 确认）：删除隔离库 `jogeoai_app_channel_test_web1220`（161 张表，按旧编号建，未用）与 `jogeoai_app_channel_test_web1220b`（162 张表），两者都没有额外授权；临时管理员会话行与本地令牌已在端到端后删除。2026-12-21 为公开仓库提交（分支 `web-node-t4`，PR #1）另建并跑定向测试的隔离库 `jogeoai_app_channel_test_pub1221`（161 张表，001–088、090，无额外授权）也经用户确认删除。Compose MySQL 现有 `jogeoai` 与 `jogeoai_schema_probe_test`。

## 2026-12-18 18:34 执行 089，同时重建 API / Worker（信源管理）

- **授权**：用户 2026-12-18 同意在本机执行 089 并同时重建 API / Worker 做真实验证（Trellis `12-18-source-management`）。
- **备份**：18:33 用 root 全库备份到 `.backups/jogeoai-db-pre-089-20261218-183349.sql.gz`（76 MB，权限 600，dump 完整）。
- **迁移**：应用账号、utf8mb4 执行 089，表数 155 → 156，新增 `site_owned_domain_notes`（结构与 CHECK、外键已核对）。
- **部署**：回滚镜像 `jogeoai-api:pre-089-20261218`（`9b78ccd3e318`）、`jogeoai-worker:pre-089-20261218`（`0f8e2210dd4f`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `5813a44f652c`、Worker `3cc4dcbe245a`，两者同时启动。构建取整个工作树，同批带上 12-17「全局补采 / 补采不受采集端状态影响」的未发布 API 代码（无迁移，最后修改 12-17 11:23）。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问 `/sources`、`/owned-domains`、`/source-imports/template` 401；OpenAPI 327 个路径，含 7 个新路径；两个容器启动后日志无错误。用户在 3029（`jogeoai-web-real-3029` → 5260）登录 owner 账号后只读核对品牌「优联科技（ulinktek）」：`/sources` 99 条（自动发现 90、导入 9，平台生成文章 8 篇均无有效链接），已被引用 69，耗时约 150 ms，与 SQL 统计的有效链接数和来源分布一致；按 chatgpt 筛选 27 条且未被引用为 0；`ownership=external` 8 条抖音导入链接；非法排序 400 `INVALID_FILTER`；模板下载（`信源导入模板.xlsx`）再上传解析得到示例行；导入预览逐行返回 already_tracked / invalid_url / ok / duplicate_in_batch / invalid_date，未写库。页面：信源清单统计「共 99 条 · 已被 AI 引用 69 条 · 命中率 69.7%」，首行「数据详情」列出 7 条回答与行内 7 次一致；自有域名 szulink.com.cn（主域名）68 篇 / 784 次；`/content` 只剩 8 篇平台生成文章且无「导入链接」。
- **未验证**：真实写操作（导入确认、添加 / 删除域名及其后的全站重算与自动发现计费、备注保存、移除信源）均未在本机执行；viewer 真实会话、执行计划与生产量级未核对；前端未发布。
- **回滚**：把两个 `pre-089-20261218` 镜像重新打成 `:local` 后 `up -d --no-build api worker`；089 的表可保留（旧代码不读写），需要删表时先备份再执行 `db/migrations/rollback/089_site_owned_domain_notes_rollback.sql`。
- **清理**（用户确认）：撤销应用账号对隔离库 `jogeoai_content_test_src1218` 的授权并删除该库（162 张表），删除脚本目录 `.local/source-mgmt-1218/`；Compose MySQL 现有 `jogeoai` 与 `jogeoai_schema_probe_test`。

## 2026-12-16 15:56 单轮三档切换：旧版 087 回滚 → 同时重建 API / Worker → 新版 087 → 088

- **授权**：用户在得知「重建会带上当前源码里全部未发布代码」后同意按切换顺序在本机部署（Trellis `12-16-monitoring-three-rounds`）。起因：3000 开发前端（新源码）保存「每日监控时刻」时，旧 5260 API 返回「三个时刻都必须是 HH:mm 格式」。
- **备份**：15:56 用 root 全库备份到 `.backups/jogeoai-db-pre-088-20261216-155643.sql.gz`（76 MB，权限 600，dump 完整）。
- **回滚旧版 087**：核对设置行为 12:01 / 00:05 / 21:11、主计划 5 个与 App 计划 2 个为 12:01、凌晨计划 1 个停用；应用账号、utf8mb4 执行新版 `rollback/087`（兼容三列表），表已删除。
- **部署**：回滚镜像 `jogeoai-api:pre-088-20261216`（`c3368ae439bd`）、`jogeoai-worker:pre-088-20261216`（`028b7135b811`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `9b78ccd3e318`、Worker `0f8e2210dd4f`，两者同时启动。构建取整个工作树，同批仍带着 086 后端（086 未执行）、同设备 5 分钟重领等未发布代码。
- **迁移**：应用账号执行新版 087（设置行 12:01）；root 执行 088 并重放一次，无报错。执行前只有 1 条已停用的 `twice_daily` 站点目标、无 `every_other_day`、团队默认全为 daily、凌晨计划 1 个已停用、无 App 晚间计划；执行后站点目标 daily 65 / weekly 1，两个 CHECK 为三值，凌晨计划仍停用（`next_slot_at` 为空），主计划与 App 计划仍为 12:01。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问 `/monitoring/round-times`、`/admin/system-settings/monitoring-round-times` 401；OpenAPI 319 个路径，时刻请求 / 视图只有 `mainLocalTime`；API / Worker 5 分钟内日志无错误。
- **回滚**：先执行 `rollback/088`（root，放宽 CHECK）→ `docker tag jogeoai-api:pre-088-20261216 jogeoai-api:local`、`docker tag jogeoai-worker:pre-088-20261216 jogeoai-worker:local`，`up -d --no-build api worker` → 执行新版 `rollback/087`（时刻须为 12:01）→ 重新执行旧版三列 087（需从旧代码副本取脚本）。被改写的那 1 条目标不会恢复为 `twice_daily`（必要时从备份取）。
- **未验证**：管理员会话下真实保存时刻与页面（交用户在 3000 上重试）、单轮代码下真实 12:01 轮次。

## 2026-12-16 11:43 执行 087，同时重建 API / Worker（监控轮次时刻可配置）

- **授权**：用户选择「本机真实验证」，并在得知重建会一起带上未发布改动后选择「一起带上重建」「赶在 12:01 前」。同批带上：086 App 长截图后端代码（本机未执行 086，上传与读图按设计 503）、同一设备 5 分钟后可重领（AGENTS 规定先升级采集端）、12-16 09:06 的 `ContentImageService` / `IKnowledgeStore` 改动。
- **核对 SQL**：App 计划下非 1201 / 2111 / 0911 的 13 位键 0 条；系统计划主计划 5 个、App 计划 2 个为 12:01，凌晨计划 1 个 00:05（停用），没有 App 晚间计划。
- **备份**：11:43 用 root 全库备份到 `.backups/jogeoai-db-pre-087-20261216-114317.sql.gz`（75 MB，权限 600，dump 完整）。
- **迁移**：应用账号、utf8mb4 执行 [087](../db/migrations/087_monitoring_round_times.sql) 并重放一次，无报错；设置行为默认值。
- **部署**：回滚镜像 `jogeoai-api:pre-087-20261216`（`b69716d4f39d`）、`jogeoai-worker:pre-087-20261216`（`92ed2e949b27`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，新镜像 API `c3368ae439bd`、Worker `028b7135b811`，11:44:59 启动。
- **核对**：`/health/live`、`/health/ready` 200；未登录访问两个新接口 401；OpenAPI 319 个路径；日志无错误。12:01 轮次在新代码上执行：2 个 App 时隙 completed 并生成运行（87 个任务，截止次日 12:01），5 个主时隙 2 个 completed（`CHANNEL_TARGETS_SKIPPED`）、3 个 skipped（渠道关闭 / 体验版套餐规则，原有口径），下一次均为 2026-12-17 04:01 UTC。
- **往返修改**（3029 预览，Vite 源码代理 5260，使用浏览器中已有的系统管理员会话）：PUT 主轮 12:31 → 200，对齐 7 个计划、87 个任务截止移到次日 12:31，当天没有多生成时隙；用旧 `expectedUpdatedAt` 再保存 409，凌晨 00:05 + 主轮 00:30 返回 400；租户接口立即读到 12:31。随后在 `/admin/system-settings` 页面填 12:01 → 确认框（说明影响）→ 成功提示「对齐了 7 个系统监控计划，87 个……」；设置、计划、任务截止全部回到原值，两条审计 `monitoring_round_times.update` 带原因与计数。之后停掉 3029 预览。
- **回滚**：先在后台把时刻改回默认（当前已是默认），再 `docker tag jogeoai-api:pre-087-20261216 jogeoai-api:local`、`docker tag jogeoai-worker:pre-087-20261216 jogeoai-worker:local`，`up -d --no-build api worker`；最后可执行 087 回滚脚本。
- **未验证**：非默认时刻下真实跑一轮；凌晨轮 / 晚间轮的真实修改；租户 PATCH 锁定（只有测试）；租户侧时刻文案的真实页面。

## 2026-12-15 16:04 只重建 API（品牌智能识别：官网换 www 重读、无引用搜索摘要仍采用）

- **授权**：用户选择「重建并验收」。14:23 构建之后 `src`、`db` 只有本任务（Trellis `12-15-brand-recognition-search-fallback`）的 3 个文件有改动，没有带上别的未发布代码。没有迁移，没有改动数据。
- **部署**：回滚镜像 `jogeoai-api:pre-brand-search-20261215`（`33569a448fa3`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps api`，新镜像 `371e3dd2dc04`。Worker 没有重建。
- **核对**：`/health/live`、`/health/ready` 200；未登录调用识别接口 401；启动日志没有错误。3001 预览 `/team/brands/new` 填写「巨鼎医疗 + clearofchina.com」：裸域名读取失败 → 换成 www 后返回 403 → 联网搜索 → 提取，补出 146 字简介，提示「资料网页未能读取（网页拒绝了读取请求）」，参考来源 1 条；没有创建品牌。
- **回滚**：`docker tag jogeoai-api:pre-brand-search-20261215 jogeoai-api:local` 后执行 `up -d --no-build --no-deps api`。
- **再次重建（16:1x）**：用户在页面上复现「模型介绍摘录核对失败、介绍留空」，追加多段摘录核对与搜索摘要兜底后，再次 `up -d --build --no-deps api`（新镜像 `dae9eebe1dda`，只多了本任务的两个文件）。健康检查 200；3001 预览同样输入恰好复现摘录失败，兜底补出简介，提示「品牌介绍取自联网搜索摘要，请核对后再创建。」。回滚方式不变。

## 2026-12-15 14:22 执行 085，只重建 API（谷歌账号登录）

- **授权**：用户选择「现在就重建 API，一起带上」，同意备份、执行 085、只重建 API；同批带上另一个会话未完成的「打开模型时补采当天任务」代码（`ModelVisibilityController.BackfillToday` 等，冻结豁免清单当时尚未登记，Worker 未重建）。
- **备份**：14:22 用 root 全库备份到 `.backups/jogeoai-db-pre-085-20261215-142211.sql.gz`（75 MB，权限 600，dump 完整）。
- **迁移**：预检三张新表不存在、084 已执行；用应用账号、utf8mb4 执行 [085](../db/migrations/085_auth_external_identities.sql) 并重放一次，均无报错。三张表的主键、唯一键、外键与 CHECK 齐全；审计目标类型约束仍是 076 形态（本机未执行 078），085 没有改动它；没有残留的 `jogeoai_085*` 存储过程。
- **部署**：回滚镜像 `jogeoai-api:pre-085-20261215`（`1f944a5d562a`）；`up -d --build api`，新镜像 `33569a448fa3`。Worker 未重建。
- **核对**：`/health/live`、`/health/ready` 200；OpenAPI 315 个路径；`/auth/providers` 为 false（配置前）；未登录访问后台配置 401；发起地址 302 到相对地址 `/login?authError=GOOGLE_LOGIN_UNAVAILABLE`；借用 API 容器网络访问 `accounts.google.com` 发现文档与 JWKS 200，令牌端点 400（无参数，可达）。
- **配置**：用户在后台「登录方式」页面填写真实 OAuth 客户端、密钥与回调地址 `http://localhost:3000/api/v1/auth/google/callback`；三条审计记录为 `feature_flag` / `auth_provider.google`，不含密钥。
- **真实验收**（隐私窗口，北京时间）：
  - 14:39 用 `ai***@gmail.com`（与已有账号 `fa482a1e-…` 同邮箱）谷歌登录：自动绑定并新建会话，原密码保留。
  - 14:46 用另一个 Gmail 新注册：用户 `abf6de59-…`，占位密码、邮箱已验证、显示名取自谷歌、团队 owner、500 积分、体验版、进入引导。
  - 解绑 `fa482a1e-…`（日志 `ExternalIdentityUnlinked`），15:37 重新绑定成功。两次中途放弃的授权（14:49）10 分钟后过期，无副作用。
  - API 日志中邮箱、密钥、令牌、verifier 出现 0 次。
- **顺带发现**：新账号引导的「智能识别」失败，原因是 `research_provider_settings.openai-compatible.api_url` 在 12-14 23:56 被改成 `https://cpa.amamiya.cnv1/chat/completions`（少一个 `/`）。经用户同意于 14:56 改为 `https://cpa.amamiya.cn/v1/chat/completions`，模型调用恢复；官网 `clearofchina.com` 读取失败与品牌介绍未补全另开会话处理。
- **未验证**：谷歌注册账号设置密码后用密码登录、带邀请码的谷歌注册、拒绝分支；前端未发布。
- **回滚**：后台关闭谷歌登录；必要时把 `jogeoai-api:pre-085-20261215` 打成 `:local` 后 `up -d --no-build api`；数据库回滚前先统计 `password_hash='!external-only'` 的账号并备份。
- **测试库**：谷歌登录实施时重建的隔离库 `jogeoai_admin_users_test`（001–085），验收后经用户同意撤销 `jogeoai_app` 授权并删除（删除前没有连接）。Compose MySQL 现在只剩 `jogeoai` 和空库 `jogeoai_schema_probe_test`。

## 2026-12-15 10:11 执行 084，只重建 API（自助找回密码与修改密码）

- **授权**：用户在会话中同意「开始验收」（备份、执行 084、重建 5260、用其指定账号收发真实邮件）。
- **重建前核对**：2026-12-14 22:56 重建之后，`src/` 和 `db/migrations/` 里只有本任务（Trellis `12-15-password-selfservice`）的改动，没有带上其他未发布代码。
- **备份**：10:11 用 root 全库备份到 `.backups/jogeoai-db-pre-084-20261215-101102.sql.gz`（75 MB，权限 600，dump 完整）。
- **迁移**：预检 045、073 的表存在、084 未执行；用应用账号、utf8mb4 执行 [084](../db/migrations/084_auth_password_self_service.sql) 并重放一次，均无报错。核对结果：`origin` 列 `varchar(16)` 默认 `admin`，新 CHECK 与索引存在，`ck_auth_login_throttle_scope` 为 `account` / `pwd_change`，已有的 1 条重置行为 `admin`，没有残留的 `jogeoai_084*` 存储过程。
- **部署**：回滚镜像 `jogeoai-api:pre-084-20261215`（`fe9366c0aa00`）；`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api`，新镜像 `1f944a5d562a`。Worker 未重建（仍是 `71949563a6bd`）。
- **核对**：`/health/live`、`/health/ready` 200；OpenAPI 309 个路径（新增 2 个）；未登录调用修改密码 401；启动日志只有端口绑定提示。
- **真实验收**（用户指定的普通账号 `ai***@gmail.com`）：
  - 未注册邮箱申请：202，`{"resendAfterSeconds":60}`，54 ms；没有写行，日志 `outcome=SkippedUnknown`。
  - 该账号申请：202，响应头（不计 Date）与响应体与上一条逐字节相同；新增一行 `origin=self` 并已送达，日志 `outcome=Sent`，只有用户 ID。
  - 用户按邮件链接在 10:18:23 设置新密码；随后在两个浏览器用新密码登录，得到两个会话（10:22、10:23）。
  - 在其中一个会话修改密码：先输错一次（日志 `PasswordChangeRejected reason=invalid_current_password`），再成功。10:25:35 另一个会话被吊销，发起修改的会话保留，`pwd_change` 计数清零；另一个浏览器刷新后回到登录页；用户确认收到「密码已修改」邮件，日志没有 4206。
  - API 日志里邮箱、令牌、密码出现 0 次。
- **遇到的问题**：用户浏览器原本登录着管理员账号，重置成功后点「去登录」直接进入了管理员账号，测试账号没有新会话；改用两个隐私窗口重新登录后继续。已记入 [自助找回密码说明](password-self-service.md) 的已知限制。
- **未验证**：重置后用旧密码登录失败；真实环境的修改密码锁定；前端未发布。
- **回滚**：把 `jogeoai-api:pre-084-20261215` 打成 `jogeoai-api:local` 后 `up -d --no-build api`。旧代码不读新列，不需要回滚数据库。
- **测试库**：经用户同意，验收后撤销 `jogeoai_app` 的授权并删除隔离库 `jogeoai_admin_users_test`（删除前没有连接）。Compose MySQL 现在只剩 `jogeoai` 和空库 `jogeoai_schema_probe_test`。需要重跑 SQL 测试时按 [自助找回密码说明](password-self-service.md)「测试」一节重建并执行 001–084。

## 2026-12-14 测试库与测试容器清理（经用户逐项同意）

- 撤销应用账号 `jogeoai_app` 的 24 条测试库授权（其中 13 条指向早已不存在的库），然后删除 12 个隔离库：`jogeoai_admin_users_test`、`jogeoai_android_web_test_shared`、`jogeoai_answer_mode_deep075`、`jogeoai_app_channel_test_deep075`、`jogeoai_app_channel_test_pre075`、`jogeoai_cloro_device_migration_test`、`jogeoai_device_auth_1128_test`、`jogeoai_free_check_deep075_test`、`jogeoai_prompt_scope_20261111`、`jogeoai_public_ranking_test`、`jogeoai_repcheck_20261030a`、`jogeoai_team_monitoring_deep075`。删除前已确认这些库没有活动连接。
- 删除 3 个独立测试容器及其匿名卷：`jogeoai-citation-candidates-test-1212`、`jogeoai-coverage-test-1207`、`aivc-collector-device-auth-test-1128-c`（采集端的 Postgres）。
- Compose MySQL 现在只剩 `jogeoai` 和空库 `jogeoai_schema_probe_test`（`SchemaProbeCacheSqlTests` 专用，保留）。下文较早各节写着「保留」的库都已不存在，需要时按各自任务的 verification 重新创建。
- 随后经用户同意，又删除了两个已停止的旧测试容器 `jogeoai-article-test-20261025`、`jogeoai-citation-test-20261023`，连同数据卷一起删除。现在已没有名字里带 test 的容器。

## 2026-12-14 22:56 同时重建 API 与 Worker（体验版只能采集国内大模型，无迁移）

- **授权**：用户在会话中明确要求「重建 API 和 Worker」。
- **重建前核对**：`provider_tasks` 只有 9 条历史遗留 `submission_unknown`；App `collector_tasks` 82 条 pending、没有 leased。构建取整个工作树，同批带上了邀请奖励（Trellis `12-14-invite-referral-credits`）未发布的后端代码；**082 未执行**，按其设计注册时忽略邀请码，「我的邀请」两个接口返回 503 `REFERRAL_SCHEMA_NOT_MIGRATED`（已读源码确认缺表时回到保存点，注册照常）。
- **回滚镜像**：`jogeoai-api:pre-plan-models-20261214`（`68b30884c343`）、`jogeoai-worker:pre-plan-models-20261214`（`3d86e187500c`）。
- **部署**：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，两个容器同在 22:56:08 启动；API 镜像 `fe9366c0aa00`，Worker 镜像 `71949563a6bd`。
- **核对**：`/health/live`、`/health/ready` 200；OpenAPI 307 个路径（多出的 2 个为邀请接口）；未登录 `/api/v1/plans`、`/api/v1/collection-targets` 401。API 日志只有端口绑定提示；Worker 运行超过 60 秒，只有「078 未执行」这一条既有警告。只读核对：3 个 `free_trial` 租户、1 个 `pro`，3 个系统租户没有订阅行（不受限制）；体验版租户 `16a7e7fd-…` 启用了 1 个 ChatGPT 目标，从下一个时隙起剔除、不预留积分。
- **未验证**：登录后体验版租户的目标目录与监控配置页；2026-12-15 12:01 时隙对该 ChatGPT 目标的实际剔除说明；邀请接口与带邀请码注册在真实请求下的表现。
- **回滚**：把两个 `pre-plan-models-20261214` 镜像重新打成 `:local` 并 `up -d --no-build api worker`。没有数据变更需要回滚。

## 2026-12-14 21:04 执行 083（基础版 ¥88 / 每月 6,400 积分，专业版 ¥189 / 每月 16,800 积分）

- **授权**：用户在会话中明确要求「备份后执行 083」。
- **执行前现值**：已记录到 `.backups/plan-catalog-pre-083-20261214.txt`（权限 600）。基础版 ¥189 / 42,000，专业版未定价 / 1,250,000，与 081 执行后一致，期间没有后台修改。
- **备份**：21:04 用 root 全库备份到 `.backups/jogeoai-db-pre-083-20261214-210446.sql.gz`（74 MB，权限 600，dump 完整）。
- **迁移**：应用账号、utf8mb4 执行 [083](../db/migrations/083_plan_price_credits.sql)，无报错；重放一次，目录不变。`tenant_subscriptions` 执行前后逐行相同。082（邀请奖励）仍**未执行**。纯数据变更，API / Worker 没有重建。
- **影响**：ulinktek（`pro`）本周期（到 2026-12-20 08:59 UTC）保留 1,250,000 额度；周期结束时 Worker 清零剩余可用积分，下一周期按 16,800 发放。本周期截至执行时已用 27,210。
- **未验证**：登录后套餐页的显示；2026-12-20 的真实结转。
- **回滚**：执行 [083 回滚](../db/migrations/rollback/083_plan_price_credits_rollback.sql)（恢复 081 之后的值）；已结转的周期不会被追回。

## 2026-12-14 15:55 执行 081，同时重建 API 与 Worker（套餐目录三档与展示价格）

- **授权**：用户在会话中明确要求「先备份再执行 081」（同一问题包含重建 API / Worker）。
- **执行前现值**：已记录到 `.backups/plan-catalog-pre-081-20261214.txt`（权限 600）。原目录：免费体验版 1 品牌 / 20 提问，入门版 1 / 100，基础版 3 / 不限，标准版 3 / 不限，专业版 20 / 不限，五档都启用。订阅：`free_trial` 3 个租户，`pro` 1 个，没有租户在入门版或标准版。
- **执行后超额（保持原状）**：ulinktek（`pro`）4 个启用品牌，超过新上限 3；租户 `20ae9302-…`（`free_trial`）20 条启用提问，超过新上限 10。只拦新增与重新启用，现有品牌和提问照常运行。
- **只读预检**：`provider_tasks` 没有在途任务（9 条 `submission_unknown` 为历史遗留）；App `collector_tasks` 82 条 pending，没有 leased。
- **备份**：15:54 用 root 全库备份到 `.backups/jogeoai-db-pre-081-20261214-155455.sql.gz`（74 MB，权限 600，dump 完整）。
- **回滚镜像**：`jogeoai-api:pre-081-20261214`（`19a9e13e7d3f`）、`jogeoai-worker:pre-081-20261214`（`7ae1a9bd6714`）。
- **迁移**：应用账号、utf8mb4 执行 [081](../db/migrations/081_plan_catalog_pricing.sql)，无报错。重放一次，目录逐字段不变；没有残留存储过程，约束 `ck_subscription_plans_pricing` 存在。目录核对与 README「套餐目录改为体验版 / 基础版 / 专业版」一致。078、079 仍**未执行**。
- **部署**：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，两个容器同在 15:56:49 启动（API 镜像 `68b30884c343`，Worker 镜像 `3d86e187500c`）。构建取整个工作树，与 10:29 的构建相比只多了 081 相关的套餐代码。
- **核对**：`/health/live`、`/health/ready` 200；OpenAPI 305 个路径，含 `PlanPricingView`；未登录 `GET /api/v1/plans` 401。用新代码的套餐列清单直接查询本机库，结果与目录一致。API 日志只有端口绑定提示；Worker 运行超过一个 60 秒订阅周期，只有「078 未执行」这一条既有警告。
- **未验证**：登录后 `GET /api/v1/plans` 的真实响应与套餐页渲染（前端未重新发布）；后台修改价格；其他环境。
- **回滚**：先把两个 `pre-081-20261214` 镜像重新打成 `:local` 并 `up -d --no-build api worker`，再执行 [081 回滚](../db/migrations/rollback/081_plan_catalog_pricing_rollback.sql)。回滚恢复的是 024 / 031 默认值，与执行前现值一致（见上方记录文件）。

## 2026-12-14 10:29 执行 080，同时重建 API 与 Worker（每日监控轮次改 12:01）

- **授权**：用户在会话中明确要求「执行 080 并重建」。
- **只读预检**（10:2x）：没有 pending 时隙；`provider_tasks` 没有在途任务（9 条 `submission_unknown` 为历史遗留）；App `collector_tasks` 72 条 pending（旧运行，没有整轮预留，领取时仍逐条预留）。当天 `20261214T0901` 主时隙与 `20261214T0911` App 时隙都已处理（其中一个品牌的主时隙为 `CREDIT_INSUFFICIENT`）。执行前 5 个主计划 09:01、1 个 App 计划 09:11，下一个时隙都在 2026-12-15 01:01 / 01:11 UTC；凌晨计划 1 个（停用）。
- **备份**：10:29 用 root 全库备份到 `.backups/jogeoai-db-pre-080-20261214-102903.sql.gz`（74 MB，权限 600，dump 完整）。
- **回滚镜像**：`jogeoai-api:pre-080-20261214`（`0d99aae73017`）、`jogeoai-worker:pre-080-20261214`（`e919bcd1d09d`）。
- **迁移**：应用账号、utf8mb4 执行 [080](../db/migrations/080_monitoring_round_1201.sql)，无报错。核对：5 个主计划与 1 个 App 计划都是 12:01，`next_slot_at` 都是 2026-12-15 04:01 UTC（北京时间 12:01），version +1；凌晨计划未变；没有残留存储过程。078、079 仍**未执行**。
- **部署**：10:30 `docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，两个容器同在 10:30:51 启动；API 镜像 `19a9e13e7d3f`、Worker 镜像 `7ae1a9bd6714`。构建取整个工作树，除本任务外还包含 Trellis `12-12-app-collector-wait-api`（079）的未发布代码：`AppChannel:CandidateWait:Enabled`、`AppChannel:RetryPolicy:Enabled` 在 `.env` 中没有设置，按默认关闭；079 未执行时按该任务设计降级。
- **核对**：`/health/live`、`/health/ready` 200；`/openapi/v1.json` 305 个路径；两个容器启动日志无错误，Worker 只有一条「078 未执行，引用来源识别跳过」警告（与执行前状态一致）。重建后没有新时隙、没有新积分流水。
- **未验证**：2026-12-15 12:01 的第一个真实轮次（合并积分判断、App 整轮预留、扣费与结算）；回答记录页的状态条与采集完成度在真实会话里的表现；前端未重新发布。
- **回滚**：先把两个 `pre-080-20261214` 镜像重新打成 `:local` 并 `up -d --no-build api worker`，再执行 [080 回滚](../db/migrations/rollback/080_monitoring_round_1201_rollback.sql)。

## 2026-12-12 15:37 执行 076、077，同时重建 API 与 Worker（公开品牌榜 + M4）

- **授权**：用户逐项同意迁移、重建、`.env` 写入与真实采集一期（公开品牌榜会话执行，M4 会话知情并暂停对 5260 的操作）。
- **重建前**：共享库没有在途的 API 任务（`provider_tasks` 无 pending / leased，9 条 `submission_unknown` 为历史遗留）；App `collector_tasks` 82 条 pending 在排队。
- **迁移**：应用账号、`--default-character-set=utf8mb4` 依次执行 076（公开品牌榜）、077（M4 `admin_view_sessions`）。075（App 回答模式）、078 **未执行**。
- **配置**：`.env` 追加 `PublicRanking__Worker__Enabled=true`、`PublicRanking__ContactEmail=appeal@example.test`（本机测试地址）；原文件备份在 `/tmp/jogeoai-env-backup-before-ranking`。
- **部署**：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`，两个容器同在 15:37:40 启动；API 镜像 `0d99aae73017`、Worker 镜像 `e919bcd1d09d`。构建取整个工作树，包含 M4 三个子任务、App 回答模式会话（075 未执行，按未迁移处理）等未发布的改动。
- **核对**：`/health/live`、`/health/ready` 200；OpenAPI 303 个路径；未登录访问后台接口 401；`/blog`、`/sitemap.xml` 200；日志无错误。
- **公开品牌榜**：录入审定内容并启用 `smartphone`；「国内 API 提问」渠道开关（12-07 起关闭）在 15:42:34–15:42:47 临时打开以建出榜单轮次，随即关回，期间没有客户轮次；2026-12-07 当周一期真实采集 250 条（豆包因方舟账号欠费 `AccountOverdueError` 全部失败），17:47 计算，抽查并追加三星元器件排除词后重算，17:58 发布，下线 / 重新发布验证通过，当前为已发布（仅本机可见）。详见[公开行业品牌榜说明](public-geo-brand-ranking.md)。
- **M4 真实后端走查**（M4 会话，3001 预览，管理员会话，约 15:45–16:15）：
  - 前端类型已从 5260 重新生成（294 → 303 个路径，只有新增）。
  - 任务大盘四个接口 200，耗时约 10 毫秒以内；不含系统租户时，今天的已完成 37 / 失败 12 / 未采集 72 / 排队 82 / 执行中 0 与品牌目录（剔除 3 个系统租户）逐项相等；逾期计划 0 条。
  - 只读视角：经用户同意从后台进入 ulinktek（16:14 进入、16:15 退出）。11 个页面共 65 个请求全部 200，只带 `X-Admin-View-Tenant-Id`；`prompt-monitoring` 只有 GET；带只读头请求 `/credits` 与后台接口得 403 `ADMIN_VIEW_NOT_AVAILABLE`，不存在的租户得 404（同时证明本机 vite 代理透传该请求头）。
  - 零副作用：走查前后只读查询 ulinktek 的轮次 186、检测 4209、时隙 166、计划 5、积分账本 3618、积分预留 11，计数与最大时间完全相同；开发库只多了 1 条 `admin_view_sessions` 与 2 条 `impersonation` 审计。
  - 没有核对：真实运行态下带只读头的写请求（自动审批拦下了对真实租户的 POST，只有隔离库与进程内证据）；普通浏览器的多标签页与弹窗拦截；服务器网关透传；大盘执行计划。
- **当前遗留状态**：渠道开关「国内 API 提问」仍为关闭；榜单 `smartphone` 已于 19:20 经用户决定暂停（不再每周建期，已发布的一期照常公开），Worker 开关保持开启。

## 2026-12-12 11:32 只重建 API（可见度分析矩阵接口）

- **部署**：经用户确认，只重建 API：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps api`，Worker 未动（仍是 00:27:49 启动的 `5127e53b3517`）。没有执行迁移，没有改动数据。
  - 改动前镜像另打标签 `jogeoai-api:pre-prompt-matrix-20261212`（`f9169bfc8c19`）；新镜像 `jogeoai-api:local` = `6ea3a2f22941`，容器 11:32:13 启动。回滚：把旧标签重新标为 `jogeoai-api:local`，再 `up -d --no-build --no-deps api`。
  - 构建取的是当时的整个工作树：除新增的 `analytics/prompt-matrix` 外，还带上了其他会话未完成的改动（App 深度思考开关、公开榜单、后台监控等）。本机库**未执行 075 / 076**（只读核对：`answer_mode_control` 列 0 个、`public_ranking%` 表 0 张）；源码中 075 按列存在与否降级，076 的接口返回 503 `SchemaNotMigrated`。这些改动本身未在本机核对。
- **核对**（11:32–11:35）：`/health/live`、`/health/ready` 200；`/openapi/v1.json` 294 个路径，含 `prompt-matrix`；未登录调用该接口 401（重建前 404）；启动后日志无错误。经用户会话在前端 3031 打开「可见度分析」：优联近 30 天 12 个问题、14 个平台（另 7 个无回答平台在前端隐藏），汇总提及率 46.7%、首位率 19.6%、曝光分 37，与 brand-dashboard 一致。

## 2026-12-12 安卓网页采集下线：核对无在途任务，同时重建 API 与 Worker

- **部署**：经用户确认。没有数据库迁移，没有改动任何数据，所以没有做库备份。
  - 执行前只读预检（00:26，应用账号）：[下线 PRD](remove-android-web-collection-prd.md) 第 4 节的查询返回空；`collector_tasks` 里 `required_web_executor='android_browser'` 的行（含历史）为 0；`collector_android_web_bindings`、`_accounts`、`_attempts`、`_routes` 均为 0 行，`_circuits` 7 行；验证租户下没有任务。其余在途任务：`consumer_app` 72 条 `pending`，`consumer_web`（桌面）10 条 `pending`、4 条 `retryable_failed`，没有 `leased` / `collecting`；`schedule_slots` 没有 `pending`；`tenants` 6 行全部 `active`。
  - 旧 Worker 容器没有 `AndroidWeb` 环境变量，自 12-11 15:53 启动以来日志里没有安卓相关行；本机没有安卓网页节点进程。没有绑定就不会生成验证题，所以没有执行「旧版 Worker 关验证题并重启、等待约 45 分钟」这一步。
  - 工作树核对：上一次 `dotnet build`（12-11 23:15）之后 `src`、`db/migrations`、`deploy`、`.local/docker` 没有改动；`db/migrations` 最新仍是 074。
  - 改动前镜像另打标签 `jogeoai-api:pre-androidweb-removal-20261212`（`ef481b8186b4`）、`jogeoai-worker:pre-androidweb-removal-20261212`（`ec712a094522`）。
  - 00:26:52 重建并同时重启两个容器：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`。新镜像 `jogeoai-api:local` = `f9169bfc8c19`，`jogeoai-worker:local` = `5127e53b3517`，两个容器同在 00:27:49 启动。构建取的是当时的整个工作树。
- **核对**（00:28–00:29）：
  - `/health/live`、`/health/ready` 均为 200，一分半钟后复查仍为 200。
  - `/openapi/v1.json` 共 272 个路径（重建前 298 个），没有 `android-web` / `web-collection` 路径，没有 `AndroidWeb` 结构；`/api/v1/admin/tenants`、`/api/v1/admin/sites`、`/api/v1/admin/users`、`/api/v1/admin/audit-logs`、`/api/v1/admin/collector-runtime-settings` 都在。
  - 已下线接口抽查 5 个，均为 404：`POST /internal/collector/android-web/heartbeat`、`GET /internal/collector/android-web/bindings`、`GET /api/v1/admin/web-collection/bindings`、`POST /api/v1/admin/web-collection/bindings/batch`、`GET /api/v1/sites/{siteId}/web-collection/availability`。
  - 不带会话请求 `GET /api/v1/admin/collector-runtime-settings`、`/api/v1/admin/collector-app/nodes`、`/api/v1/admin/tenants`、`/api/v1/sites`，均为 401。
  - 两个容器启动后的日志各 18 行，没有 `fail` / `crit` / 异常，没有安卓相关行；Worker 每 30 秒的心跳日志正常。
  - 重建后复查：在途任务的数量与重建前相同，冻结中的租户仍为 0。
- **没有核对**：管理员会话下的任何接口与页面（设备管理页、只带心跳间隔的采集参数保存）；真实 App 终端的心跳、领题与发题；历史回答详情与全渠道统计页面；App 告警与每日汇报。本机库没有安卓历史样本，「历史安卓运行仍可读」在本机无从核对。

## 2026-12-11 安卓网页采集下线：代码已合并进工作区，容器未重建

- **代码**：公开仓库提交 `edf2c5f`（下线安卓网页采集）在 23 点前后合并进本机 `Jogeoai.Api` 与采集端工作区，合并基准是上一次公开的 `eb2455f`；本机未公开的 072 / 073 / 租户目录改动保留，074 绑定简化的代码随下线删除。前端 `Jogeoai.web` 同步删除了网页采集相关页面。合并前被改动或删除的文件备份在 `.backups/sync-edf2c5f-20261211/`。
- **运行态没有变化**（23:35 只读核对）：`jogeoai-local-app-api-1`、`jogeoai-local-app-worker-1` 仍是 15:53:58 启动的容器，镜像 `jogeoai-api:local` = `ef481b8186b4`、`jogeoai-worker:local` = `ec712a094522`；5260 的 `/health/live` 为 200，`/openapi/v1.json` 仍是 298 个路径，其中 26 个是安卓网页相关路径。也就是说本机运行的 API / Worker 还带着安卓网页采集，自动验证题等后台逻辑照旧。
- **数据库**：没有执行任何迁移或数据改动；066 / 067 / 070 / 071 / 074 的表原样保留。
- **新构建只做过临时核对**：用工作区的新构建在 5280 端口临时启动 API，`/health/live` 200，OpenAPI 272 个路径、没有安卓网页路径，核对后已停止；没有用新构建跑过 Worker。
- **重建前要做的事**：按[下线 PRD](remove-android-web-collection-prd.md) 第 4 节，先停宿主机上的安卓网页节点，让当前（旧版）Worker 把在途安卓任务收尾并用只读查询确认，再同时重建 API 与 Worker。这一步当时没有做，已于 12-12 00:27 完成，见上一节。

## 2026-12-11 后台租户与品牌目录：无迁移，同时重建 API 与 Worker

- **部署**：Trellis `12-11-admin-tenant-brand-directory`，经用户确认。没有数据库迁移，所以没有做库备份。
  - 执行前只读预检（15:52）：`tenants` 6 行全部是 `active`，没有冻结的租户；`collector_tasks` 没有 `leased` / `collecting`（82 条 `pending` 在等采集端领取）；`schedule_slots` 没有 `pending`；最早的下一个计划时隙是 12-12 09:01（北京时间）。
  - 工作树核对：上一次重建（09:48）之后改过的 `src` 源码文件共 58 个，全部属于本任务；`db/migrations` 最新仍是 074。
  - 改动前镜像另打标签 `jogeoai-api:pre-m3-20261211`（`2b499b1dcebd`）、`jogeoai-worker:pre-m3-20261211`（`9242087c4d94`）。
  - 15:53 重建并同时重启两个容器：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`。新镜像 `jogeoai-api:local` = `ef481b8186b4`，`jogeoai-worker:local` = `ec712a094522`，两个容器同在 15:53:58 启动。构建取的是当时的整个工作树。
- **核对**：
  - `/health/live`、`/health/ready` 均为 200；两个容器启动后的日志里没有 `fail` / `crit` / 异常，Worker 每 30 秒的心跳日志正常。
  - `/openapi/v1.json` 共 298 个路径，含 `/api/v1/admin/tenants`、`/api/v1/admin/tenants/{tenantId}`、`…/status`、`…/members`、`…/members/{userId}` 和 `/api/v1/admin/sites`。
  - 不带会话请求这 6 个接口（3 个写接口带了请求体、租户标识是不存在的占位 GUID），均返回 401 `AUTHENTICATION_REQUIRED`。
- **管理员会话只读核对**（17:52–17:54，用户在 3001 预览里登录系统管理员账号；请求经 3001 的开发代理转到 5260，耗时含代理）：
  - `GET /api/v1/admin/tenants?limit=50`：连续 5 次均为 200，耗时 54.6 / 11.8 / 9.1 / 14.2 / 10.5 毫秒；返回 6 条，全部 `active`，`nextCursor` 为空。
  - `GET /api/v1/admin/tenants/{tenantId}`：同一租户连续 5 次均为 200，耗时 34.4 / 13.8 / 9.8 / 9.6 / 8.9 毫秒。另取一个有所有者和套餐的租户，200（33 毫秒），成员数、品牌数、可用积分、预占积分与列表里同一租户的值一致。不存在的租户标识返回 404 `TENANT_NOT_FOUND`。
  - `GET /api/v1/admin/sites?limit=50`：连续 5 次均为 200，耗时 35.6 / 15.0 / 14.2 / 17.2 / 15.7 毫秒；返回 9 条，分属 6 个租户，其中 7 条有最近采集时间，`nextCursor` 为空。
  - `memberEmail` 格式不合法时返回 400 `INVALID_QUERY`。
  - 与主库只读计数对照：`tenants` 6 行全部 `active`，`sites` 9 行全部 `active`，每个租户的品牌数、活跃成员数与列表返回一致。
  - 前端页面（只读）：`/admin/tenants` 显示 6 行；打开一个租户的详情抽屉，详情请求 200，基础信息、订阅与配额、积分、成员、旗下品牌、特性各分区正常显示；`/admin/sites` 显示 9 行。页面没有报错，没有点任何操作按钮。
  - 核对之后：冻结中的租户仍为 0，`admin_audit_events` 里没有 `tenant.*` 行，API 日志没有错误。
  - 数据量只有 6 个租户、9 个品牌，这些耗时不能说明数据量大时的表现。
- **真实冻结 → 恢复**（18:11–18:15，经用户同意，对象是用户登录账号所在的团队；冻结和恢复都通过 3001 预览里的后台页面操作）：
  - 冻结前基线：两个不会改动数据的对照写请求（修改不存在的标签、删除不存在的 MCP 令牌）分别返回 400 `CONFIG_VERSION_REQUIRED` 和 404 `MCP_TOKEN_NOT_FOUND`；会话里的团队状态是 `active`。
  - 18:11:12 在租户详情抽屉点「冻结团队」并填写原因：`PUT /api/v1/admin/tenants/{tenantId}/status` 返回 200，抽屉显示「已冻结」和冻结时间、原因、操作人。
  - 冻结期间：两个对照写请求都返回 403 `TENANT_FROZEN`（「团队已被冻结，暂时无法进行修改，请联系客服」）；`GET /api/v1/sites`、`GET /api/v1/credits` 仍为 200；`GET /api/v1/auth/me` 里的 `tenantStatus` 变为 `frozen`；租户列表按 `status=frozen` 筛选只返回这一个团队；操作人自己就在被冻结的团队里，后台接口照常可用。
  - 租户侧页面：打开 `/overview`，顶部出现横幅「当前团队已被冻结，暂时只能查看，无法进行修改。如需恢复请联系客服。」，页面的 32 个读取请求全部成功；后台页面不显示横幅。
  - 18:15:08 点「恢复团队」并填写原因：返回 200。恢复后对照写请求回到 400 / 404，`tenantStatus` 回到 `active`，详情里的冻结信息为空，冻结筛选返回 0 条。
  - 主库只读快照对比（冻结前 / 冻结中 / 恢复后）：`tenants.status` 依次是 `active`、`frozen`、`active`；该团队 5 个采集计划（4 个启用）的启用状态、版本和下次时隙时间没有变化，时隙没有新增；带 `tenant_id` 的 88 张表里，行数有变化的只有 `admin_audit_events`（+2）、`analytics_snapshots`（4 → 10）、`analytics_snapshot_projections`（1 → 2）。后两张表的新行来自冻结期间打开概览页（投影的创建时间是 18:12:22），是读取请求触发的分析缓存。
  - 审计：`tenant.freeze`（18:11:12）和 `tenant.unfreeze`（18:15:08）各一条，`before` / `after` 只有 `status`；`GET /api/v1/admin/audit-logs` 按该团队筛选能查到这两条。
  - 冻结窗口约 4 分钟，其间没有到期的时隙（下一个是 12-12 09:01），API 与 Worker 日志没有错误。
- **未验证**：
  - 非管理员会话的 403。
  - 成员调整的真实写入（改角色、停用、恢复、加入成员）：只有隔离库测试。
  - 冻结期间到期的时隙被跳过、恢复后从下一个时隙继续、低频 App 目标恢复后补采一次、MCP 令牌在冻结期间不可用（该团队没有令牌）、在途任务在冻结期间的结算：窗口内都没有发生，仍然只有隔离库测试。
  - 前端：成员操作的写入、在租户侧页面里真实提交一次写操作之后的提示，没有在本机 5260 上核对过。页面在重建之后才实现（`Jogeoai.web` 的 `/admin/tenants`、`/admin/sites`、冻结横幅），17:10 复核 `vue-tsc -b` 通过、7 个相关测试文件 167 个用例通过。
- **清理**（20:55，列出对象后经用户确认）：本任务建的 6 个隔离测试库 `jogeoai_admin_tenants_test`、`jogeoai_stage1_20260926`、`jogeoai_app_channel_test_m3`、`jogeoai_answer_mode_m3`、`jogeoai_content_test_m3`、`jogeoai_subscription_20261019` 已先收回应用账号的授权再删除。删除后核对：6 个库都不存在，授权没有残留；主库 `jogeoai` 和其他测试库未受影响。重跑这些 SQL 测试前要先重建并迁移。
- **回滚**：
  - 先确认没有冻结中的租户（`SELECT COUNT(*) FROM tenants WHERE status = 'frozen'`，当前为 0）；有的话先逐个恢复。
  - 把 `pre-m3-20261211` 的两个镜像重新标为 `:local`，再 `up -d --no-build`。没有结构回滚。

## 2026-12-11 网页采集绑定简化：执行 074，重建 API 与 Worker

- **部署**：Trellis `12-11-web-collection-binding-simplify`，经用户确认。
  - 执行前只读预检：没有暂停中的平台（`collector_android_web_circuits.paused_at` 全为空）；`pause_source` 列不存在；审计目标类型白名单为原来的 9 项；`collector_android_web_bindings` 0 行；没有 `leased` / `collecting` 的采集任务。
  - 09:46 用 root 全库备份到 `.backups/jogeoai-db-pre-074-20261211-094634.sql.gz`（69 MB，权限 600）。
  - 改动前镜像另打标签 `jogeoai-api:pre-074-20261211`（`c58cedcec741`）、`jogeoai-worker:pre-074-20261211`（`6d9157ad8c6e`）。
  - 用应用账号、utf8mb4 对 `jogeoai` 执行 [074](../db/migrations/074_android_web_batch_admin.sql)，无报错。核对结果：
    - `pause_source` 列为 `varchar`、可空；CHECK `ck_android_web_circuit_pause_source` 在；
    - 审计白名单已含 `collector`，原有 5 条审计记录不变；
    - 没有残留存储过程。
  - 09:48 重建并同时重启两个容器：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`。新镜像 `jogeoai-api:local` = `2b499b1dcebd`，`jogeoai-worker:local` = `9242087c4d94`。构建取的是当时的整个工作树。
- **核对**：
  - `/health/live`、`/health/ready` 均为 200；两个容器启动后的日志里没有错误或异常。
  - `/openapi/v1.json` 共 292 个路径，含 `bindings/batch` 与 `platforms/{platform}/paused`。
  - 不带会话请求矩阵、批量和平台暂停接口，均返回 401 `AUTHENTICATION_REQUIRED`。
- **未验证**：
  - 系统管理员会话下的真实接口：3001 预览没有登录会话（可能被同主机 3028 夹具预览的会话 cookie 覆盖），用户决定跳过这次只读核对。
  - 批量与平台暂停的真实写入：本机网页绑定为 0 行，只有隔离库测试作证。
  - 新前端没有连真实 API。
  - 采集端未升级，`undeclaredSites` 没有真实终端上报。
- **清理**：12-11 经用户同意，删除了隔离库 `jogeoai_android_web_test_1211` 及应用账号在该库上的授权，以及采集端改动前的临时副本 `/tmp/collector-orig-1211/`。`jogeoai_android_web_test_shared` 不是本次新建的，保留。
- **回滚**：
  - 先恢复管理员暂停的平台（当前没有）。
  - 把 `pre-074-20261211` 的两个镜像重新标为 `:local`，再 `up -d --no-build`。
  - 结构回滚执行 `db/migrations/rollback/074_android_web_batch_admin_rollback.sql`：审计表里已有 `collector` 行时，只删 `pause_source`，保留审计白名单。

## 2026-12-11 设置新密码：真实邮件端到端（到改密为止）

- **过程**：经用户同意，测试账号由用户指定（普通启用账号，不是发信的管理员）。08:53（北京时间）管理员在本机 3000 前端的后台发送重置邮件（审计记录的 User-Agent 为浏览器），用户从邮件链接打开 `/reset-password` 并设置新密码。前端是本机 vite（3000，代理到 5260），API 镜像仍是 `c58cedcec741`，没有重建。
- **只读 SQL 核对**（`jogeoai`；没有读取令牌哈希或密码哈希）：
  - `auth_password_resets` 中该账号只有这一行：登记后约 1.9 秒标记送达，送达后约 41 秒标记已使用，未作废，有效期正好 1800 秒。
  - 账号仍为 `active`。`auth_users.updated_at` 与已使用时间相差不到 1 毫秒，符合改密和标记已使用在同一事务内完成。
  - `admin_audit_events` 有一条 `user.password_reset.send`：`after_json` 只有 `expiresAt`，没有原因、邮箱或令牌。用户自己确认改密不写审计，这里也没有对应记录。
  - API 容器的全部日志中没有 `reset-password#`、`#token=` 或该邮箱。验收期间没有 4203 警告，日志里唯一一条是下文重建后用无效令牌做匿名核对时留下的。
- **没有验证**：
  - 用新密码重新登录：用户决定不做，重置后该账号没有新会话。
  - 改密时吊销会话：账号当时没有有效会话（唯一一条旧会话 11-13 已吊销），「吊销全部会话」仍只有隔离库测试和夹具作证。
  - 用户浏览器里片段被清掉、成功提示与跳转登录页：只在夹具预览中核对过。

## 2026-12-11 后台用户管理：执行 073，只重建 API

- **部署**：Trellis `12-10-admin-user-management`，经用户确认。
  - 预检：`jogeoai` 中没有 `auth_password_resets`，`admin_audit_events`（072）和 `auth_login_throttle`（045）都已存在。073 只新建一张空表、不改已有数据，所以没有做全库备份。
  - 00:00 用应用账号、utf8mb4 执行 [073](../db/migrations/073_auth_password_resets.sql)。结果：8 列，4 个索引，排序规则 `utf8mb4_0900_ai_ci`；辅助存储过程已删除，表内 0 行。
  - 重建前确认：自上次构建（12-10 11:38）以来改过的源码只有本次改动。
  - 旧镜像另打标签 `jogeoai-api:pre-073-20261211`（`d173777eab2c`）。只重建了 API：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps api`，新镜像 `jogeoai-api:local` = `c58cedcec741`。
  - Worker 容器没有重建：它不调用这些接口。
  - 容器是 Development 环境，重置链接的站点地址取 `appsettings.Development.json` 里的 `http://localhost:3000`。
- **重建后核对**：
  - `/health/live`、`/health/ready` 都是 200，启动日志无错误。
  - 匿名 `GET /api/v1/admin/users` 返回 401。
  - 匿名确认接口：无效令牌返回 400 `PASSWORD_RESET_TOKEN_INVALID`，带 `Cache-Control: no-store`；短密码返回 400 `INVALID_PASSWORD`。日志 4203 只有 `reason=token_invalid` 和 IP。
- **只读核对**（`jogeoai-web` 预览，3001 被另一个 vite 占用所以落在 3002；浏览器已带系统管理员会话；只发 GET 请求）：
  - 列表 4 个用户，全部 active，1 个系统管理员，0 个锁定，3 个有最近活跃时间，按注册时间倒序。
  - `limit=1` 两页是不同用户。`isSystemAdmin=true&status=active` 返回 1 个。用大写搜索词能搜到自己。
  - 详情：30 个有效会话中恰好 1 个标为当前会话；会话字段不含令牌或哈希，整个响应里没有 `hash` / `pbkdf2` 字样；频控为 0，没有重置记录，MCP 令牌数为 0。
  - 错误码：`INVALID_LIMIT`、`INVALID_CURSOR`、`INVALID_STATUS`、不存在的用户 404 `USER_NOT_FOUND`、非法 GUID 返回框架 400。
- **未做**：没有对真实账号执行任何写操作（禁用 / 踢下线 / 解锁 / 授权），也没有发真实重置邮件，用户决定等前端「设置新密码」页完成后再做。写操作只有隔离库测试作为证据。
- 隔离库 `jogeoai_admin_users_test` 按用户要求保留到前端完成。

## 2026-12-10 后台审计日志：执行 072，只重建 API

- **部署**：Trellis `12-10-admin-audit-log`（已归档），经用户确认。测试库已于同日删除。
  - 预检：`jogeoai` 中没有 `admin_audit_events`，071 已执行。072 只新建一张表、不改动已有数据，所以没有做全库备份。
  - 11:39 用应用账号、utf8mb4 执行 [072](../db/migrations/072_admin_audit_events.sql)。表的排序规则为 `utf8mb4_0900_ai_ci`，7 个索引都已建好。
  - 重建前确认：自上次构建（12-10 00:11）以来改过的源码只有本次审计改动。
  - 旧镜像另打标签 `jogeoai-api:pre-072-20261210`（`9fcb504267ca`）。只重建了 API：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps api`，新镜像 `jogeoai-api:local` = `d173777eab2c`。
  - Worker 容器没有重建，仍是 070/071 时的镜像：它不调用这些后台写操作。
- **重建后核对**：`/health/live`、`/health/ready` 都是 200，启动日志无错误，匿名请求 `/api/v1/admin/audit-logs` 返回 401。
- **端到端**（3001 预览，用户以系统管理员身份登录）：
  - 生成 1 张 basic 卡密的批次 `a269f056…`，再作废这张卡密 `e6c31f97…`。审计表恰好新增 2 条记录（`plan_code.batch_create`、`plan_code.revoke`），操作人、原因、UA、before/after 都正确。
  - 响应里找不到卡密明文、去掉连字符的明文和末 4 位。
  - 不带请求体再次作废返回 200，没有新增审计记录。
  - 筛选条件（动作码、操作人、目标、时间区间）、`limit=1` 翻页（第 2 页的 `nextCursor` 为 null），以及 `INVALID_LIMIT`、`INVALID_CURSOR`、`INVALID_TARGET_TYPE`、`INVALID_TIME_RANGE` 都符合预期。
  - 记录的 `clientIp` 是 `172.25.0.1`：本机经 Docker 端口转发进来，`ForwardedHeaders` 没有配置受信代理，记录的就是网桥网关地址。服务器上要拿到真实 IP，需要按授权规范配置受信代理。
  - 剩下的 5 个动作（指派订阅、改套餐、发积分、两个开关）这次没有在本机发起真实操作，只有隔离库 SQL 测试作为证据。
- **残留**：批次 `a269f056…` 里有一张已作废的卡密，备注为“审计端到端验证（已作废）”；审计表里有 2 条验证记录。按只追加的约定，这些记录不删除。
- **回滚**：把 `jogeoai-api:pre-072-20261210` 重新打成 `:local` 标签，执行 `up -d --no-build --no-deps api`。表可以保留，旧代码不读写它；如需删表，先备份再执行回滚脚本。

## 2026-12-10 网页采集免登记与跨品牌共享：执行 070 / 071，重建 API 与 Worker

- **部署**：Trellis `12-09-zero-touch-web-onboarding`，经用户确认。
  - 执行前只读预检：`collector_android_web_bindings` 0 行、`collector_android_web_routes` 0 行、`collector_app_nodes` 2 行，没有需要合并的重复绑定。
  - 00:09 用 root 全库备份到 `.backups/jogeoai-db-pre-070-20261210-000951.sql.gz`（68 MB，权限 600）。
  - 改动前镜像另打标签 `jogeoai-api:pre-070-20261210`（`de59d25547b0`）、`jogeoai-worker:pre-070-20261210`（`4b901dd97183`）。
  - 用应用账号、utf8mb4 对 `jogeoai` 执行 [070](../db/migrations/070_android_web_shared_bindings.sql)、[071](../db/migrations/071_android_web_verification_tenant.sql)，无报错。绑定表新增的 5 个标志列都在；`collector_android_web_accounts` 0 行；验证租户存在；验证提问读回为「最近一周国内有哪些值得关注的科技新闻？请列出来源。」（不是乱码）；定向任务 0 条。
  - 重建并同时重启两个容器：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build api worker`。`jogeoai-api:local` = `9fcb504267ca`，`jogeoai-worker:local` = `6d9157ad8c6e`。构建取的是当时的整个工作树。
- **核对**：`/health/live`、`/health/ready` 200；两个容器启动后 5 分钟内日志没有错误或异常；`/openapi/v1.json` 共 281 个路径，含 `/api/v1/admin/web-collection/` 下的 `bindings`、`bindings/{bindingId}/enabled`、`bindings/{bindingId}/reverify`、`accounts`、`accounts/{accountId}`、`metrics`；不带会话 `GET /api/v1/admin/web-collection/bindings` 返回 401。
- **真实接口核对**（00:5x，用户已在 3001 真实接口预览登录系统管理员；只读，没有点任何写操作）：`GET /api/v1/admin/web-collection/bindings`、`accounts`、`metrics` 都是 200。矩阵只列出 1 个终端 `mac-local`（另一个终端凭证已吊销，按设计不列），状态 active、失联 7 天、`webProtocol` 为空，两台模拟器 `AI_Apps_4KB`、`AI_Apps_4KB_2` 的 7 个格子都是「未上报 · 终端离线」；没有告警和熔断；网页账号与 14 天实绩为空；优联科技 7 个平台路由都显示「开启」（没有路由行视为开启），首个等待原因「绑定不可用」。浏览器控制台没有错误。
- **未验证**：本机没有网页绑定，采集端尚未升级，心跳登记、自动验证和共享领取都没有真实终端证据。
- **回滚**：把 `pre-070-20261210` 镜像重新标为 `:local` 后 `up -d --no-build`；回退代码前先执行 `db/migrations/rollback/070_android_web_shared_bindings_rollback_data.sql`。结构回滚脚本见 README 迁移清单。

## 2026-12-09 采集参数（心跳间隔与网页探测间隔）：执行 068，重建 API 与 Worker

- **部署**：Trellis `12-09-zero-touch-heartbeat-interval`，经用户确认。
  - 16:38 先用 root 全库备份到 `.backups/jogeoai-db-pre-068-20261209-163758.sql.gz`（68 MB，141 张表）。
  - 再用应用账号、utf8mb4 对 `jogeoai` 执行 [068](../db/migrations/068_collector_runtime_settings.sql)：新增 `collector_runtime_settings`（一行，60 / 120）；`collector_app_nodes` 新增 `reported_heartbeat_seconds`、`reported_web_probe_seconds`，现有 2 个终端均为 NULL。表数 141 → 142。
  - 16:39 重建并重启两个容器：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build`。镜像 `jogeoai-api:local` 为 `de59d25547b0`，`jogeoai-worker:local` 为 `4b901dd97183`。
  - 构建取的是当时的整个工作树，除本任务外还包含同日其他任务已在源码里的改动。
- **核对**：
  - `/health/live`、`/health/ready` 为 200；两个容器启动日志没有错误。
  - `/openapi/v1.json` 共 275 个路径，含 `/api/v1/admin/collector-runtime-settings` 和 `/internal/collector/android-web/heartbeat`。
  - 不带会话请求 `GET /api/v1/admin/collector-runtime-settings` 返回 401 `AUTHENTICATION_REQUIRED`（只带 `X-Tenant-Id` 同样是 401）；不带节点令牌请求网页心跳返回 401。
- **带系统管理员会话的核对**（16:58，用户在 3001 的真实接口预览里登录；没有插入临时会话行）：
  - 读取 200，60 / 120，`updatedAt` 为微秒精度。
  - 在页面上保存 45 / 120 成功，再保存回 60 / 120 成功；库里最终是 60 / 120。
  - 旧 `expectedUpdatedAt` 返回 409 `COLLECTOR_RUNTIME_SETTINGS_CONFLICT`；心跳 10 和 30.5 都返回 400，值不变。
  - `collector_app_events` 新增 2 条 `runtime_settings_changed`（60 → 45、45 → 60），操作者是最后修改人。这 2 条事件保留在库里。
- **未验证**：
  - 真实终端：采集端尚未升级，两个终端没有自报间隔；改间隔后的上报节奏没有观察。
- **回滚**：
  - 改动前的镜像已另打标签 `jogeoai-api:pre-068-20261209`（`1324479a8769`）、`jogeoai-worker:pre-068-20261209`（`b347f17242f3`）。把它们重新标为 `:local` 后用同一文件执行 `up -d --no-build`。
  - 旧镜像不读 068 的对象，结构可以保留；要删除时执行 `db/migrations/rollback/068_collector_runtime_settings_rollback.sql`。

## 2026-12-09 API 与 Worker 效率第二批（只重建 Worker）

- **部署**：Trellis 父任务 `12-09-eff2-collection-analysis-write-path`，依次部署 W2、W3、W1、W4、W6。没有执行迁移。
  - 每次只重建 worker：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps worker`。
  - API 容器没有重建，仍是 12-09 00:03 的镜像。本批改动只在 Worker 执行。
- **数据变更**：W6 心跳清理经用户确认启用。Worker 启动后第一轮删除 `collector_attempts` 里 452 行超过 30 天的心跳（2026-10-21 至 10-30）。其余 1,807 行的行数与校验值前后一致。没有其他业务数据写入。
- **核对**：
  - 每次重建后 `/health/live`、`/health/ready` 为 200，Worker 日志无错误。
  - 整批空载 10 分钟，语句累计 2,343.6 ms、7,444 条（第一批终点 5,062 ms、21,172 条）。
- **回滚**：
  - W3：`IdlePolling__MaxDelaySeconds=2`；
  - W6：`CollectorHeartbeatCleanup__Enabled=false`；
  - W1、W2、W4：用上一个构建重启 Worker。
  - 都不需要修数据。
- **未验证**：本机没有分析流量和网页采集流量，写回、领取和恢复扫描在真实任务上的表现，以隔离库测试为准。
- **隔离库**：经用户确认，先撤销应用账号授权再删除。本批 9 个（stage1/2/3、reputation、knowledge、content、collector、app_channel、collector_pool）已全部删除。

## 2026-12-07 API 提速与代码压缩（20:23 北京时间已重建 5260 的 API 容器）

- **部署**：Trellis `12-07-api-slim-perf`。没有执行迁移。
  - 只重建了 api：`docker compose -f .local/docker/compose.local.yml --env-file .env up -d --build --no-deps api`。新镜像 `jogeoai-api:local` 为 `440f0769eb3e`。
  - Worker 容器没有重建，仍是 4 小时前的镜像。Worker 不使用会话校验，提问词列表的改动也不影响它的运行逻辑。
- **回滚**：改动前的镜像已另打标签 `jogeoai-api:pre-slim-20261207`（`a7322814eb5b`）。
  - 回滚时把它重新标为 `jogeoai-api:local`，再用同一文件执行 `up -d --no-build --no-deps api`。
  - 注意不要用 `docker run --env-file .env` 直接启动镜像：它不去掉 `.env` 值两侧的引号，连接串会解析失败。
- **重建后核对**：
  - `/health/live`、`/health/ready` 返回 200。
  - 运行时 `System.GC.Server=false`。
  - 用备份源码发布的改动前构建在临时端口运行，与 5260 比对两份 OpenAPI 文档，逐项相同。
  - 无会话和无效令牌访问 `auth/me` 都返回 401。
  - 经开发租户桥访问 `sites` / `prompts` / `targets` / `analytics/overview`、`/blog`、`/internal/collector/health` 都返回 200。
  - 提问词列表 16 并发 3,000 次：0 失败，平均 10.4 ms。之后容器内存 305 MiB；重建前空闲时为 434–484 MiB。
  - 启动日志没有错误。
  - 没有用真实会话在 5260 上复测，会话路径的证据来自下面的临时端口对比。
- **重建前的验证方式**：用临时端口 5290 / 5291 运行改动前和改动后两个 Release 构建，连接本机 `jogeoai` 库对比。
  - 为 owner 用户临时插入过 `auth_sessions` 行（`user_agent = claude-perf-bench-20261207`），每次测完都已删除，核对剩余 0 行。
  - 除这些临时行和 `last_seen_at` 写入外，没有写业务数据。
- **结果**：见 [实测报告](../tests/perf/api-slim-perf-20261207.md)。

## 2026-12-07 合并安卓网页采集、执行 066/067、5260 改为 Docker 运行

- **代码**：GitHub `main` 的 `cef98b5`（安卓网页采集 API）与本地 `0fe64f2` 合并为 `2398a02` 并推送；本目录按文件三方合并同一批改动，保留任务透视接口的本地改动，合并前文件备份在 `.backups/pre-merge-cef98b5-20261207-153455.tar.gz`。`dotnet build` 0 错误；定向测试 243 项中 221 通过、0 失败，22 项 SQL 用例因没有配置测试库跳过（含 `AndroidWebNodeSqlTests`）。
- **迁移**：16:01 先用 root 全库备份到 `.backups/jogeoai-db-pre-066-067-20261207-160126.sql.gz`（65 MB），再用应用账号、utf8mb4 对 `jogeoai` 执行 [066](../db/migrations/066_android_web_routing.sql)、[067](../db/migrations/067_android_web_nodes.sql)。新增 `collector_android_web_routes`、`_bindings`、`_attempts`、`_circuits` 四张表，熔断表 7 行；`collector_tasks` 新增 `required_web_executor` 等 5 列；表数 133 → 137。安卓网页路由默认 `off`，没有登记任何绑定。回滚脚本在 `db/migrations/rollback/`。
- **5260 改为 Docker**：用 `.local/docker/compose.local.yml`（项目名 `jogeoai-local-app`）以 `deploy/Dockerfile.api`、`Dockerfile.worker` 构建 `jogeoai-api:local`、`jogeoai-worker:local`，加入 `jogeoai_default` 网络、以服务名 `mysql` 连现有库，沿用 `.env`（Development），`TZ=UTC`，API 映射 `127.0.0.1:5260`。停掉了原 `dotnet run` 的 API（pid 24941/24972）与 Worker（pid 7678/7691，SIGINT）。
  - Docker Desktop 未共享 `/Library`，知识库文件改放命名卷 `jogeoai-local-app_knowledge_data`（挂载 `/app/data`），启动前从 `.data/` 复制一次；此后容器写入的知识库文件不会回到宿主 `.data/`。
  - 启动后 `/health/live`、`/health/ready` 为 200；`/openapi/v1.json` 含 7 个 `internal/collector/android-web/*` 与 8 个 `web-collection/*` 路由及 `monitoring/task-status`；不带令牌请求 `android-web/probe`、`app/leases` 与不带会话请求 `web-collection/availability` 均为 401。API 日志只有 URLS 覆盖端口的提示，Worker 正常启动。
  - 切回 `dotnet run`：`docker compose -f .local/docker/compose.local.yml --env-file .env down` 后照旧启动；代码更新后用同一文件加 `up -d --build` 重建。
- **补执行 061、065（官网文章）**：后台「文章管理」报 503「迁移 061 尚未部署」。16:14 先全库备份到 `.backups/jogeoai-db-pre-061-065-20261207-161433.sql.gz`，再用应用账号执行 [061](../db/migrations/061_blog_articles.sql)、[065](../db/migrations/065_blog_articles_cms.sql)，新增 `blog_articles`、`blog_images`、`blog_categories`、`blog_videos`。`BlogCmsSchema` 只缓存已迁移的结果，API 无需重启；按其两条探测 SQL 在库上核对均为真。没有系统管理员会话，未直接请求管理接口；图片、视频上传未验证。063（Cloro 安卓回填）仍未执行。
- **未验证**：真实网页节点或 App 节点连本机 5260 领取任务；Docker 版下的前端页面；Worker 的定时时隙在容器里的实际执行。

## 2026-12-07 任务透视接口（monitoring/task-status）核对

Trellis 任务 `12-07-collection-task-status-panel`，本次无迁移。

- **先在临时端口核对**：新构建先在临时端口 5281 启动，连本机 `jogeoai`。经 Development `X-Tenant-Id` 只读请求，核对完毕后停止，没有写库，没有插入会话。
- **优联（site `ded1a716…`）12:17 的真实结果**：
  - 实时：`queued=70`（App 待领取 60，capture_mode 为空的待处理检测 10），`running=10`（API），`analyzing=0`，`active=true`，期间有 3 个活跃轮次。
  - 近 30 天：`completed=1378`，`failed=265`，`notCollected=351`。
  - 同一时刻的直接 SQL 抽查逐项相同。
  - 口碑判定未在运行，口碑待处理为 0，所以「解析中」大于 0 的情形没有在真实库上出现过，只有隔离库 SQL 测试覆盖。
- **EXPLAIN**：三条查询在 `jogeoai` 上只读 EXPLAIN，都走索引，没有对 `visibility_checks` 全表扫描。区间「已完成」加了 `STRAIGHT_JOIN`，由 arrivals 驱动。
- **测试**：
  - 隔离库 `jogeoai_task_status_test_20261207` 执行 001–065 后，`MonitoringTaskStatusSqlTests` 5/5 通过。该库及授权已在用户同意后当日删除。
  - 后端定向测试：`CollectionTaskStatusRulesTests`、`SessionAuthorizationEndpointTests`、`MonitoringAnswerApiTests`，共 109 通过。
  - 前端：3 个定向测试文件 67 通过，`npm run build` 通过。夹具预览 3003/5272 已核对状态条、切换页签、新回答提示和刷新。
- **12:40 已在 5260 切换到新构建**：经用户同意，停掉本会话外启动的旧 API（`dotnet run` pid 84960/84986，SIGINT），在 Claude 终端标签 c2 用 `./scripts/run-local.sh api` 重新启动。`/health/live`、`/health/ready` 都返回 200。优联 task-status 返回 200，数字与 5281 上一致；`search=x` 返回 400 `INVALID_FILTER`。Worker（12:01 启动，pid 7691）没有动。
- **未验证**：真实浏览器页面连接真实 API、「解析中」大于 0 的真实数据。

## 2026-12-03 本机服务与迁移核对

本次只读核对本机 5260、Worker 和 Compose 开发库 `jogeoai`（MySQL 8.4.11）。`curl` 请求 `/health/live`、`/health/ready` 均返回 200；`docker compose ps --status running --services` 列出 `mysql`，进程表中可见本仓库的 Worker。

| 迁移 | 本机查到的结构 |
|---|---|
| 054 · App 设备状态 | `collector_app_nodes` 有 `process_run_id`、`process_started_at`、`device_detail_supported`，`collector_app_devices` 有 `detail_state`、`detail_changed_at`。 |
| 061 · 公开博客 | 未查到 `blog_articles`、`blog_images` 两张表。 |
| 062 · Cloro 设备 | 三张表的 `device` 列与四个 CHECK 均在，团队默认单元格主键为 `(tenant_id, provider, engine, answer_mode, device)`，渠道表中有 `cloro_android` 行。 |
| 063 · 安卓历史回填 | 未查到一次性标记表 `cloro_android_rollout`。 |
| 064 · 历史补算批次 | `analytics_history_batches`、`analytics_history_batch_items` 两表均在。 |

12 月 2 日的记录包含执行 062、重启 API 和 Worker，以及从运行中的 API 读到两个 Google 引擎安卓目标的结果。付费 Cloro 冒烟、AI Mode 移动浏览器身份、真实首个到期时隙与账单仍待验证。见[部署凭证](../.trellis/tasks/archive/2026-12/12-02-cloro-web-android-channel/verification.md)和[设备发布顺序](cloro-device.md)。

复核数据库时，在仓库根目录使用下列只读查询入口。表结构与约束分别对照 [054](../db/migrations/054_app_device_status.sql) 和 [062](../db/migrations/062_cloro_device.sql)。

```bash
docker compose exec -T mysql sh -c 'MYSQL_PWD="$MYSQL_PASSWORD" exec mysql --batch --skip-column-names -u "$MYSQL_USER" "$MYSQL_DATABASE"' <<'SQL'
SELECT DATABASE(), VERSION();
SELECT table_name FROM information_schema.tables
 WHERE table_schema = DATABASE() AND table_name IN
 ('blog_articles','blog_images','cloro_android_rollout','analytics_history_batches','analytics_history_batch_items')
 ORDER BY table_name;
SQL
```

## 2026-11-27 安全修复的本机验证

记录时间：2026-11-27 约 22:10（Asia/Taipei）。范围是当天六个安全子任务（受信转发头、采集接口鉴权前开销、知识库摄取重领上限与解析预算、品牌研究额度与公平领取、手动采集与采集计划计费、App 绑定审批与节点设备上限）的隔离库测试、迁移 052 和本机运行态核对；不是全项目功能验收或发布。

### 迁移 052 与本机 `jogeoai`

- 执行前备份：`.backups/jogeoai-db-pre-052-20261127-220615.sql.gz`（58.6 MB，权限 600）。
- 2026-11-27 用应用账号（不是 root）在本机开发库 `jogeoai` 执行 052。结果：`collector_app_bindings.approved_at`、`collector_app_nodes.max_devices` 两列和 CHECK 都存在；1 个节点 `max_devices = 4`；原有 12 条绑定仍是 `active`，全部已批准（`approved_at = created_at`），待批准 0 条；没有残留的存储过程。
- 052 另在下面六个隔离测试库用 root 执行（随 001–052）。迁移用例 `Migration052ApprovesExistingBindingsSizesEachNodesCapIsReplayableAndRollsBack`（回填、重放、回滚）用应用账号通过。
- 没有在其他库执行过（目前没有生产库）。

### 进程与健康

- 旧的 API（5260）和 Worker 进程已停止，两者于 2026-11-27 22:07 用新构建重启：`./scripts/run-local.sh api`、`./scripts/run-local.sh worker`，Development 环境，各在一个终端页签里运行。
- `/health/live`、`/health/ready` 均为 200。
- API 启动日志：受信转发头未启用（本机没有配置）；有一行 Information 级别的 `Collector rate limit inactive`，符合 Development 下的设计。
- Worker 重启后运行一分多钟，日志没有错误；摄取、产品识别和品牌研究循环按新的领取语句轮询。这不证明这些循环处理过真实任务。

### 在 5260 上做过的 HTTP 核对

- 匿名 `GET /api/v1/auth/me`：401。
- `/internal/collector/app/leases` 不带令牌：合法 JSON、损坏的 JSON、1.1 MB 请求体都返回 401（改动前损坏的 JSON 会先得到 400）；错误令牌加损坏的 JSON：401。
- `/internal/collector/leases` 不带令牌：401。`GET /internal/collector/health`：200。`/mcp` 不带令牌：401。
- 带本机配置的网页采集令牌：损坏的 JSON 返回 400（鉴权通过，绑定失败）；向 16 KiB 上限的接口发送 1.1 MB 请求体返回 413。
- 经 Development 的 `X-Tenant-Id` 兼容桥读取的租户只读接口（`prompt-monitoring`、`collection-schedules`、`visibility-runs`、`targets`、`app-collection/status`、知识库资料列表）：200。
- 管理端 `collector-app` 接口没有会话：401。

### 测试

| 范围 | 结果 |
|---|---|
| 六个子任务涉及的 33 个不连库测试类，合并运行 3 次 | 每次 845 通过、0 失败。合并运行发现调用方取消时被放弃的 PDF 解析没有被取消，`KnowledgeAdapters.cs` 已改为显式取消，结果是修复之后的 |
| 知识库重领上限：`KnowledgeStoreSqlTests`、`KnowledgeProductStoreSqlTests` | 6 通过、0 失败（含 4 个新的重领上限用例） |
| 计费：`ManualRunChargingSqlTests`、`CollectionScheduleSqlTests`、`InstantCollectionSqlTests`、`AnswerModeSqlTests` | 合计 22 通过（首次运行 19 通过、1 跳过；跳过的用例随后接上提问范围测试库运行，所在测试类 3/3 通过）。由 MySQL 按 `utf8mb4_0900_ai_ci` 做的保留名称比较已运行并通过 |
| `PromptImportSqlTests` | 9 通过 |
| `GeminiAnswerPersistenceSqlTests` | 没有运行：只接受 33318 端口的专用实例，本机没有 |
| 品牌研究：`BrandResearchQuotaSqlTests`、`BrandResearchStoreTests` | 8 通过、1 跳过。7 个新的额度用例全部通过（同一品牌并发在 READ COMMITTED 下只插入一条任务、滚动 24 小时上限、领取顺序、新团队不插队）。跳过的是既有用例 `BrandResearchStoreTests.PersistsContext…`，需要带有既有租户数据的专用库 `jogeoai_registration_20260929`，它调整后的断言仍未运行 |
| 品牌研究领取语句的 `EXPLAIN`（本机开发库，79 个任务、2 个团队） | 外层表使用 `ix_brand_research_jobs_claim`（range，约 2 行，filesort）；依赖子查询按 `tenant_id` 前缀做 `ref` 查找（每个团队约 20 行）。按当前数据量不需要补索引 |
| App 渠道：全部 `App*` 测试类加 `CollectorSessionPoolSqlTests`（457 项） | 首次运行 456 通过、1 失败；失败的是 `AppChannelMigrationTests.NewTablesCarryTheAgreedDefaultsAndConstraints` 里一处原有的、依赖执行顺序的断言（期望绑定间隔是 049 的默认值 300 秒，迁移 050 把它改成 100 秒，表上是哪个值取决于回滚重放用例是否先运行）。断言改为两个值都接受，并在测试库重新执行 050 之后，完整运行 457 通过、0 失败、0 跳过 |

### 数据库清单

- 当天本机 Compose MySQL 8.4 的非系统库：`jogeoai`，三个此前已有的测试库，六个新建的隔离测试库。
- 六个新建的隔离测试库（都已执行 001–052；**已在同日经用户确认后逐个删除**，名字带 `sec1127` 的五条库级授权同时收回，`jogeoai_stage1_20260926` 的授权保留；删除后本机非系统库为 `jogeoai` 与三个更早的测试库）：`jogeoai_stage1_20260926`、`jogeoai_knowledge_sec1127_test`、`jogeoai_answer_mode_sec1127`、`jogeoai_prompt_scope_sec1127`、`jogeoai_app_sec1127_test`、`jogeoai_pool_sec1127_test`。
- 三个此前已有、仍然存在的测试库（2026-11-12 一节已列出）：`jogeoai_prompt_scope_20261111`、`jogeoai_repcheck_20261030a`、`jogeoai_subscription_20261019`。
- 2026-11-12 一节列出的 `jogeoai_registration_20260929` 当天**不在**库清单里。

### 没有验证的

- `max-devices` 接口的成功写入、非管理员会话访问管理接口的 403。（管理端的读取与反例已在同日稍后用临时系统管理员会话验证，会话行用后已删除：节点列表 `maxDevices = 4`；12 条绑定全部 `active`、`approvalPending = false`、`approvedAt` 有值；告警含 `pendingApprovalBindings`（0 条）；`max-devices` 的越界返回 400、低于已登记设备数返回 409、无会话返回 401。）
- 用真实节点令牌走 App 采集接口的 413。
- 429 限流（本机按设计不生效）。
- 手动采集和自建计划时隙的积分预占与结算。
- 品牌研究的 409 / 429。
- 真实采集端遇到待批准绑定、`device_limit_exceeded`、413、429 时的表现。
- 真实网关和受信转发头。
- 真实 PDF 下的解析上限（本机没有 PDF 资料）。
- 生产环境。
- 仍未完成的工作：品牌研究的两处前端改动（等取消返回后再提交；收到 409 时接管 `details.jobId`）；前端类型没有重新生成；来源校验（CSRF）和生产启动断言；内容图片额度；审计中优先级较低的事项。

## 2026-11-12 文档同步与只读核对

核对时间：2026-11-12 11:38–11:44（Asia/Taipei）。按用户「直接同步」，未创建 Trellis 任务。范围为当前后端的入口文档、规则、近期引导 / 提问 / 监控变更及本机服务；不是全项目功能验收或发布。

### 当前可确认的事实

- API 5260 的 `/health/live`、`/health/ready`、`/openapi/v1.json` 均为 200。API PID 6493，启动于 2026-11-11 17:39；Worker PID 11963，启动于 2026-11-12 09:45。Worker 进程存在不证明所有后台功能都启用或消费成功；本轮未改环境变量、启停服务或查看敏感进程环境。
- OpenAPI 包含同步问题推荐、竞品推荐、团队默认配置、恢复跟随和推荐渠道接口，相关 summary 为中文；也包含 `InstantCollectionStatus` / `InstantCollectionView` 和 `PromptView.instantCollection`。立即采集源码已在 Controller、服务和主时隙展开中接入，但任务目录尚无验收记录，详见 [提问管理说明](question-management.md#立即采集增量2026-11-12-核对)。接口存在不证明真实采集、积分或并发去重通过。
- Compose 的 `jogeoai-mysql-1`（MySQL 8.4）为 running / healthy；本机 `jogeoai` 中 043 的品牌知识条目表、044 的 MCP 令牌表、047 的三个目标列和 048 的两张默认配置表 / 跟随列存在。只查结构，不等同于完整迁移及回滚验收。
- 当前有 5 个启用的 09:01 计划、1 个停用的 00:05 计划；`20261112T0901` 有 5 个 `completed` 时隙。**这只是时隙状态，不是 Run / Check 成功或积分结算证明**；没有核对这些轮次的回答、账本及其是否覆盖团队默认配置下发场景，相关待验收项不关闭。
- 当前项目无 Git 根，不能提供提交、dirty diff、分支或合并凭证。`.env` 权限为 600，ignore 覆盖 `.env`、`.local`、`.data` 和构建输出；未读取或复制凭据值。规则入口为项目 `AGENTS.md` 与用户级定向测试规则，未发现上级覆盖文件。

### 同步与保留边界

- README 区分同步引导和异步提问研究；品牌监控说明修正「团队默认配置仍用弹窗」的旧描述，并链接立即采集增量。提问说明将 018 原始 PRD 明确标为历史接口，避免据此接入。
- AGENTS 保留迁移顺序、运行态验证和安全边界，将配置版本、某次部署 / 验收结果留在模块说明，避免多份快照漂移。
- 当前非系统库为 `jogeoai`、`jogeoai_prompt_scope_20261111`、`jogeoai_registration_20260929`、`jogeoai_repcheck_20261030a`、`jogeoai_subscription_20261019`。业务库不列清理候选；注册库与套餐库被现有定向测试明确引用，保留。prompt_scope / repcheck 两库的会话归属和后续用途尚待核对，不能仅凭名字或日期判断可删。
- 原始设计页、任务目录和任务快照 / 备份保持原样，没有依据把未完成任务批量归档。未新增明确可删除对象；复核现场仍保留，任何清场需先列明对象并在汇报后取得用户确认。

### 本轮验证记录

| 实际检查 | 结果 / 范围 |
|---|---|
| `bash /Users/mac/.codex/skills/neat-freak/scripts/audit-inventory.sh /Library/Project/Jogeoai.Api` | 退出 0；机械枚举 689 个 Markdown/MDX（含只读参考与任务历史），没有项目 Git 根；按索引与近期命中文档选读，未逐篇审计历史 |
| `rg --files --hidden`、`rg -n`、`sed` / `cat` | 排除 references、构建 / 依赖、本地数据与缓存后枚举 2169 个文件；核对启动入口、公开 DTO / Controller、立即采集服务与主时隙逻辑、近期验收记录；没有修改代码 |
| `lsof -nP -iTCP:5260 -sTCP:LISTEN`、`ps -axo pid,ppid,lstart,comm`、`docker compose ps --format json`、`stat -f '%Sp %N' .env` | API / Worker 进程、监听、容器健康及权限如上；未输出密钥 |
| `curl --max-time 8` GET 健康与 OpenAPI，JSON 解析筛选路由 / schemas | 三个 GET 200；只核对接口声明，不调用写接口或付费模型 |
| `docker compose exec -T mysql`，使用容器已有凭据运行 `SHOW DATABASES` 和只读 `SELECT` | 表 / 列、计划与当日时隙聚合如上；没有迁移、写入、授权变更或清理 |
| `node` 内联只读检查 README / AGENTS / docx 的本地 Markdown 链接、标题锚点和代码围栏；解析 `.codex/hooks.json` | 33 份文档、277 个本地链接 / 锚点通过，围栏配对；行内代码中的 `[文本](URL)` 是示例而非死链。两个 hook 脚本存在，三个项目平台目录未发现断软链 |

本轮纯文档与规则变更，未运行 `dotnet build` / `dotnet test`、真实采集、生文或邮件投递；不将历史测试记录当作本轮通过。

### 事实面状态

| 事实面 | 状态 | 边界 |
|---|---|---|
| 代码 | verified-current | 只覆盖本轮描述的入口 / 合同 / 控制流，未执行功能测试 |
| 运行态 | pending | 健康、接口声明、schema 与时隙聚合已核对；立即采集端到端、账务、部署源码版本关联仍缺证据 |
| 文档 | changed-and-verified | 已对齐本轮范围内的现役 / 历史描述；非全量历史审计 |
| 规则 | changed-and-verified | 定向测试、迁移与安全边界保留，重复运行快照收敛为指针 |
| 记忆 | out-of-scope | 宿主生成记忆按 generated-read-only 处理，未写长期记忆或 Trellis journal |
| 工作区 | pending | 无 Git；测试库和任务备份保留，未判断全部残留可清理 |

未消除的 warning：没有部署 marker 将 API / Worker 关联到精确源码版本；立即采集方案所述主时隙并发窗口仍在待验收范围。相邻前端、其他环境发布、全量历史任务和平台生成规则治理为 out-of-scope。

## 2026-10-11 历史核对

核对时间：2026-10-11 20:54–21:06（Asia/Shanghai；数据库与业务查询截至 21:00，服务与文档门禁复核至 21:06）。范围为当前后端项目、本机 `jogeoai-mysql-1` / `jogeoai` 与 API 5260；没有重验相邻前端、外部 Provider、邮件投递或其他部署环境。以下仅记录当时证据。

### 本机服务与每日监控

- `/health/live`、`/health/ready`、`/openapi/v1.json` 均为 HTTP 200。Cloro settings/pool/keys 与 credits 的匿名 GET 均为 401；没有登录或发起管理写操作。
- API 进程在 2026-10-11 20:48:47 启动并监听 5260；核对时没有 Jogeoai Worker 或其 `dotnet run` 启动进程。API 健康不代表每日计划、采集、分析、知识摄取或生文正在消费。
- 没有可将运行进程关联到源码修订的部署 marker，项目根也没有 Git；不能声称当前磁盘全部改动都已部署，或本轮已提交、合并。
- 唯一每日计划启用，时区 `Asia/Shanghai`，下一时隙为北京时间 **2026-10-12 09:00**，选择 ChatGPT/Gemini/Copilot 三目标。该配置不保证轮次执行；需要监控或完整 Worker 运行。

北京时间 2026-10-11 09:00 的时隙 `20261011T0900` 为 `completed`，Run `7bcf96f3-a827-4ad2-af0f-bc0dd556ebeb` 为 `succeeded`，15/15 成功、0 失败：

| 引擎 | 成功回答 | 保存引用行数 | 已发布分析 | 来源质量 |
|---|---:|---:|---:|---|
| ChatGPT | 5 | 153 | 5 | 5 条 available/complete |
| Gemini | 5 | 65 | 5 | 2 条 available/complete、3 条 available/partial |
| Copilot | 5 | 61 | 5 | 5 条 available/complete |

引用行数不是独立网站数。发布版本有 15 条核心分析及 15 条详细完成证明。监控积分预留记录为 `captured`：预计和实际结算均为 150，剩余预留及释放均为 0；账户可用 250、预留 0、累计结算 250。

数据库、Run/Check GET 与当日监控列表均包含这 15 条记录，列表显示分析 `completed`。三个引擎各抽查一条列表同 `meta.snapshotToken` 的详情，正文、结果质量及引用 URL/标题/顺序与 Check API 一致。详情投影不包含 Check 引用 DTO 的 `id`，不把这项形状差异当作引用丢失。本轮只回查已有结果，没有创建 Run 或调用 Cloro。

**仍存在的查询缺口**：Run 汇总返回 `analysisStatus=not_started`、`analyzedChecks=0`，与已经完成的分析不一致；当前 [VisibilityRunSummary](../src/Jogeoai.Domain/DomesticCollectorModels.cs) 仍使用常量。判断实际进度应读取监控列表/详情及已发布分析，修正汇总字段待后续开发。

### 数据、规则与保留对象

- 本机业务库有 86 张表；012/013/014、019/020 的产物仍在，021 的 `result_metadata` / `monitoring_enabled_at` 及 022 的两张表、任务关联与等待列存在。本轮未执行 migration，结构存在不证明全部迁移边界或 SQL 案例通过。
- Cloro 池保留 4 个未归档启用账号，另有已归档的无效测试账号。已知缓存余额合计 1519，最近刷新约为北京时间 15:19；这不是 21:00 的上游实时余额，没有调用外部余额接口。022、401 切换和 Worker 绑定的真实验收见 [Cloro 说明](cloro-key-pool.md)，403/429、R-04、2 小时上限及隔离 SQL 仍待验收。
- 根 `AGENTS.md` 是当前项目规则；直接上级未发现覆盖规则，用户级 `AGENTS.md` 规定定向测试和文档免代码测试。本项目没有声明 CLAUDE/AGENTS 软链同源，不为形式创建第二份规则。Codex 两个 hook 引用的脚本均存在，工作流状态注入在本会话可见。
- `.env` 权限为 600，`.gitignore` 包含 `.env`、本地数据和构建输出；未复制配置值。未初始化 Git，不能验证 tracked secrets 或 dirty lane。
- 后端目录、错误处理、日志三个基础规范仍为模板，索引已经标明 `To fill`；不将其描述为已建立的规则。当前功能合同规范与这些模板分别判断。
- `jogeoai_registration_20260929` 隔离库仍存在（77 张表），[注册说明](registration-onboarding.md) 与对应测试明确要求保留复用；不列为默认删除候选。业务库、命名卷、设计页面、只读参考源码及 `.trellis/tasks` 的未完成任务均保留。
- `.trellis/tasks` 顶层有 14 个任务，状态仍为 planning/in_progress，但没有当前任务指针；未因局部代码或某个真实轮次通过而批量改成 completed。本轮按用户选择未创建任务或更新 Trellis journal，平台记忆也未写入。

#### 知识摄取修复的证据边界

早期验收报告中的空队列 `MySqlConnection is already in use` 是当时观察。[当前 KnowledgeStore](../src/Jogeoai.Infrastructure/KnowledgeStore.cs) 已把 reader 放入独立释放作用域，在回滚前关闭；[新增 SQL 用例](../tests/Jogeoai.Tests/KnowledgeStoreSqlTests.cs) 也覆盖连续两次空队列领取。两文件修改时间为 2026-10-11 15:38/15:40。

未找到本项目内该修复的实际 SQL 执行凭证，当前隔离 stage1 库也不存在；本轮没有运行代码测试或启动 Worker。因此可确认代码和用例已存在，不能宣称回归与运行验收通过。旧任务报告保留当时证据，不改写成新的验收结果。

#### 待确认的删除候选

| 对象 | 理由 |
|---|---|
| `pelican-bicycle.html` | 独立演示，项目内仅清理清单提及，无业务依赖；2026-10-19 经用户确认删除 |
| `pelican_bicycle.html` | 同主题另一演示，无业务依赖；2026-10-19 经用户确认删除 |
| `.trellis/tasks/09-29-content-management/COMPLETION_SUMMARY.md` | 已收敛为历史指针，现役内容在内容说明及 implement.md；2026-10-19 经用户确认删除 |
| `.trellis/tasks/09-29-content-management/DEPLOYMENT_SUMMARY.md` | 部署说明已合并，仅保留历史指针；2026-10-19 经用户确认删除 |
| `/tmp/jogeoai-neat-file-inventory.txt` | 本轮机械盘点的临时清单，可重建，无独立业务内容 |

前四项在既往内容收尾中已经列为候选，本轮再次检查；临时清单也保留供复核。2026-10-11 当时复核现场保留、未删除任何对象；前四项已于 2026-10-19 经用户确认删除（见下文「2026-10-19 清场结果」），本表链接随之改为纯文本。

### 本轮验证记录

实际执行的是以下检查，不将历史测试结果写成本轮通过：

| 命令 / 检查 | 结果 |
|---|---|
| `bash /Users/mac/.codex/skills/neat-freak/scripts/audit-inventory.sh /Library/Project/Jogeoai.Api` | 退出 0；机械枚举根目录、规则及 323 个 Markdown/MDX 文件（新增本文前），没有项目 Git 根 |
| `rg --files --hidden`，显式排除 references、bin/obj、依赖和缓存 | 枚举项目源码/配置/文档；按命中的文档检查过期状态和残留引用 |
| `curl --max-time 8 -sS` 检查 live/ready；Python `urllib.request` GET OpenAPI、匿名入口、既有 Run/Check、监控列表和同快照详情 | 健康与查询均通过上述边界；23 个内容管理 HTTP 操作仍各有中文 summary |
| `ps -axo pid,ppid,args` / `ps -axo pid,lstart,comm`（只输出本项目进程及模式）、`lsof -nP -iTCP:5260 -sTCP:LISTEN`、`docker ps --format ...` | API 有监听；本项目无 Worker；MySQL 容器 healthy，仅本项目容器纳入结论 |
| `docker compose exec -T mysql sh -c 'MYSQL_PWD="$MYSQL_ROOT_PASSWORD" exec mysql -uroot --batch --raw -e "<只读 SQL>"'` | SHOW DATABASES、information_schema、计划/Run/Check/分析/积分 SELECT 均成功；不读取 key、凭据或原始响应值 |
| `python3 -` 文档本地链接、代码围栏、源码/路由事实及 hook 路径检查 | 33 份现役文档、139 个本地链接通过；10 份修改/新增文档中有 92 个本地链接，代码围栏与过期状态检查无错误；两个 hook 目标存在，项目平台目录无断软链 |
| `python3 -` 解析 `.codex/hooks.json` 与 `.vscode/launch.json` | 两份 JSON 均解析成功；删除候选四个项目文件均保留，`.local` 为空 |

DBX 连接发现因系统钥匙串不可读返回 `KEYRING_ACCESS_FAILED`；改用现有 MySQL 容器的只读查询完成数据核对，没有修改钥匙串、DBX 或全局配置。本轮仅文档/规则修改，**未运行 dotnet build/test、数据库回归、真实生文或邮件发送**。

### 收尾状态与遗留

| 事实面 | 状态 | 边界 |
|---|---|---|
| 代码 | verified-current | 与本次文档声明相关的路由、Worker 注册、模型常量、迁移、汇总及 reader 修复已核对；未宣称全部目标功能已验收 |
| 运行态 | pending | 本机健康、schema、既有每日轮次和查询已核验；Worker 未运行，源码部署 marker 与摄取修复运行验收缺失 |
| 文档 | changed-and-verified | 过期轮次待办、历史服务状态和现役指针已对齐；33 份现役文档的本地链接/结构门禁通过 |
| 规则 | changed-and-verified | 主规则改为权威指针，质量规范的构建范围与项目定向原则对齐；三个明确模板仍待补齐 |
| 记忆 | out-of-scope | 没有写授权长期记忆；Trellis 历史及宿主生成机制保持只读 |
| 工作区 | pending | 全量盘点完成，四个项目文件和本轮临时清单待确认删除；Git 分支/提交不适用，当前聊天没有附着 PR/worktree |

未消除的 warning：Worker 当前未运行；Run 汇总分析字段仍为常量；基础规范仍有模板。隔离 SQL、内容真实生文/账务/性能、验证码实际投递仍按各模块说明保持 pending。相邻前端、其他项目、其他环境发布、平台内部架构和全量历史任务治理为 out-of-scope。

## 2026-10-19 补充核对（文章管理页收尾）

只读核对时间：2026-10-19 00:45–01:05（Asia/Shanghai）。范围与 2026-10-11 相同，另加相邻前端预览进程；没有重启服务、执行迁移或改动业务数据。

- API 5260（PID 43780，2026-10-17 18:22 启动）`/health/live`、`/health/ready` 均为 200，但其 Swagger 不含 `ArticleListPage` 与 `article-monitoring/domain-rankings`：该进程仍是 2026-10-18 内容增量之前的构建，新前端 `/content` 对它会按 `fallbackStage` 估算阶段并提示「API 未更新」。
- Worker 以 `--MonitoringOnly=true` 运行（PID 74014，2026-10-16 09:15 启动），该模式不注册文章生成 Worker；真实生文链路（任务 `10-18-fe-content-articles` AC20）需要 `./scripts/run-local.sh worker` 的完整模式。
- 5280 上有一个 2026-10-17 01:11 以 `--no-build --no-launch-profile` 启动的临时 OpenAPI 实例（PID 45095/45072，含 `MonitoringRecordPage`、不含 `ArticleListPage`），属 `10-17-fe-model-answer` 遗留；2026-10-18 内容任务因此改用 5281 并已停止。
- 相邻前端 `Jogeoai.web` 的夹具预览进程：3003/5272（2026-10-15 23:51）、3004/5273（2026-10-17 09:35）、3002/5271 smoke 模式（2026-10-15 20:52）均早于 `tests/content-fixture.mjs`，不能用于文章页走查；本次使用并已停止 3005/5274。3001 为新前端开发服务器，3000 为旧 `Jogeoai.vue`。
- MySQL 容器可见非系统库：`jogeoai`（业务库）、`jogeoai_registration_20260929`（注册说明要求保留）、`jogeoai_content_test_20261018`（文章 SQL 测试隔离库，86 张表，待确认后清理）；`10-17` 的 `jogeoai_dashboard_test_20261017` 已不存在。
- 规则：根 `AGENTS.md` 新增新前端 / 旧前端只读边界一条；相邻 `Jogeoai.web/AGENTS.md` 指向本仓库 `.trellis/tasks/archive/2026-12/10-15-frontend-rebuild*`，两边一致。`.agents/skills` 与 `.claude/skills` 为 Trellis 平台生成物，差异不在本轮处理范围。
- 文档门禁：对本次改动的 18 份文档（含相邻前端 README / AGENTS）做本地链接、代码围栏与 JSON/JSONL 解析检查；修复了 `10-18-fe-content-articles/prd.md` 指向 `content-management.md` 的相对路径死链。

### 2026-10-19 新增的删除候选（未删除）

| 对象 | 理由 |
|---|---|
| `jogeoai_content_test_20261018`（MySQL 库） | 文章 SQL 测试隔离库，6 项用例已通过；再次运行可按 `verification.md` 重建。2026-10-19 已删除 |
| 5280 临时 API 进程（PID 45095，父 45072） | 2026-10-17 的 OpenAPI 生成实例，构建已过期，仅占用端口。2026-10-19 已停止，端口释放 |
| `Jogeoai.web` 旧夹具预览进程 3003/5272、3004/5273、3002/5271 | 早于当前夹具代码，走查不可用；归属其他会话，需确认后结束。2026-10-19 清场时这些进程已不存在（非本轮结束），端口全部空闲 |
| `/Library/Project/Jogeoai.Infrastructure/ArticleMaterialSelectionService.cs` | 项目外的同级目录里只有这一份 2026-09-29 10:36 的旧版本（缺 `management` 注入与 JSON 选项），仓库内 `src/Jogeoai.Infrastructure/` 的同名文件更新；疑为误写路径的残留，位于本项目写入范围之外。2026-10-19 经用户确认删除，随后为空的目录一并移除 |
| `/tmp` 下本轮脚本与日志（`nf_*.py`、`update_*.py`、`fix_counts.py`、`cf*.jar`、`content-fixture-*.log`、`web-readme-before.md`） | 文档批量编辑与夹具走查的一次性产物，可重建。2026-10-19 已删除（链接检查脚本在复跑门禁后删除） |

既往四项候选（两份鹈鹕演示、09-29 的 COMPLETION/DEPLOYMENT_SUMMARY）已于 2026-10-19 经用户确认删除。`dist/` 为新前端构建输出，已被其 `.gitignore` 排除，不列为候选。用户在看完 2026-10-19 汇报后确认清场，执行结果见下一节。

### 2026-10-19 清场结果

用户在看完 2026-10-19 汇报后确认清场，执行时间 2026-10-19 09:58–10:05。每个对象删除前再次只读核对了名称、内容或进程命令行。

| 对象 | 结果 |
|---|---|
| MySQL 库 `jogeoai_content_test_20261018` | `DROP DATABASE` 后库列表只剩 `jogeoai`（86 张表，未动）与 `jogeoai_registration_20260929`（注册说明要求保留） |
| 5280 临时 API 进程（45072 / 45095） | SIGTERM 后进程消失，5280 空闲 |
| `pelican-bicycle.html`、`pelican_bicycle.html` | 已删除，根目录不再有演示 HTML |
| 09-29 任务 `COMPLETION_SUMMARY.md`、`DEPLOYMENT_SUMMARY.md` | 已删除；任务目录剩 prd / design / implement / prompt-contract / jsonl / research / task.json，候选表链接改为纯文本 |
| `/Library/Project/Jogeoai.Infrastructure/ArticleMaterialSelectionService.cs` | 已删除，空目录一并移除；仓库内 `src/Jogeoai.Infrastructure/` 不受影响 |
| `/tmp` 一次性脚本、cookie jar 与夹具日志 | 已删除；2026-10-11 的 `/tmp/jogeoai-neat-file-inventory.txt` 在清场前已不存在 |
| 旧夹具预览进程 3003/5272、3004/5273、3002/5271 | 清场时已不存在（非本轮结束）；3001–3005、5271–5274、5281 全部空闲 |

清场后重新审计（只读）：

- API 5260 为新进程（PID 93360，2026-10-19 09:54:08 由用户以 `--launch-profile http` 启动，非本会话操作），`/health/live` 与 `/health/ready` 均 200；Swagger 含 `ArticleListPage`、`ArticleStage`、`ArticleDomainRankingPage`，`/articles` 列表参数含 `stage` / `language` / `ownedOnly`，`article-monitoring/domain-rankings` 路由存在且 summary 为中文，内容操作共 24 个。
- Worker 仍为 2026-10-16 启动的 `--MonitoringOnly=true` 进程，不注册文章生成 Worker；文章任务 `10-18-fe-content-articles` 的 AC20 真实生成仍未执行。
- 3000 现在由 `Jogeoai.web` 的 Vite 开发服务器占用（`vite.config.ts` 固定 3000、strictPort，页面标题 Jogeo AI）；旧前端 `Jogeoai.vue` 没有运行进程。记忆中「旧前端占 3000、新前端用 3001」的说法已同步修正。
- 没有误删仍含唯一改动的对象：被删文件均为演示、历史指针或旧副本，隔离库可按文章任务 `verification.md` 重建。
