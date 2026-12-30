# Jogeoai

Jogeoai 是 AI 可见性服务的 .NET 后端，提供监控采集、品牌分析与内容管理。[底层框架设计](docx/cloro-foundation-design.md) 和 [Elmo 参考](docx/elmo-reference.md) 说明设计目标与参考架构。

| 开发与部署 | 功能与运维 |
| --- | --- |
| [本机启动与调试](#local-dev) · [本机状态核对](docx/local-state-verification.md) · [服务器部署](docx/deployment.md) | [监控配置](docx/brand-monitoring-config.md) · [国内平台主备渠道](docx/platform-collection-routes.md) · [App 采集](docx/app-channel.md) · [统计与历史补算](docx/all-channel-analytics.md) · [只读 MCP](docx/mcp-access.md) |

采集上层的需求见 [Elmo 级管理与分析接口 PRD](.trellis/tasks/archive/2026-12/09-26-elmo-collection-upper-api/prd.md)。品牌管理、多样本采集、提及证据、Overview/Visibility/Share of Voice、Fan-Out 与引用细分已实现；Opportunities 属第二期。

安卓网页采集（雷电模拟器自带浏览器）已于 2026-12-11 从代码中移除，见下文「安卓网页采集下线」；原安卓虚拟机网页采集 PRD 已于 2026-12-19 删除（见 git 历史）。网页采集正在重做，见 [新版网页采集 PRD](collector/docs/12-19-web-camoufox-cn/prd.md)，旧网页采集文档同日删除；网页节点接入（T4，090）见[本机状态核对](docx/local-state-verification.md) 2026-12-20 一节，接入每日监控、补采和积分（T5，091）见下文「国内模型监控配置增加网页端采集」，其配置与调度口径由紧接的「国内平台主备渠道」取代。

2026-12-03 本机 5260 的存活与就绪探针均返回 200，观察到 MySQL 和 Worker 进程。共享库 `jogeoai` 已有 054、062、064 对应结构，尚无 061 的文章表和 063 的回填表。各模块保留带日期的发布与验收记录；本机结构、服务状态和验证边界见[本机状态核对](docx/local-state-verification.md)。

## 网页号池：账号不限量、同题优先换账号、失败换号（2026-12-29，2026-12-30 修订，源码与隔离库测试完成）

Trellis `12-29-web-account-pool-rotation`，没有迁移。规则与转备用的关系见[国内平台主备渠道](docx/platform-collection-routes.md)「网页账号怎么轮换」。

- **账号数量**：网页账号不占终端的模拟器配额，每台终端最多 1000 个；App 模拟器的配额不变。
- **避让与换号**：同一条提问优先派给 3 个自然日内没有问过它的账号；一个账号采不到就换另一个，每题最多问 3 次，之后转 App 备用，没有备用则记未采集，不扣积分。
- **2026-12-30 修订**：「3 天内不派同一账号」从硬性限制改为优先顺序。原因：文心没有备用渠道，账号采集失败后没有别的账号可换，任务一直排队到截止。现在没有别的在线账号可换，或任务已生成 30 分钟时，问过的账号隔 5 分钟就能再领；也不再因为「账号都问过」提前转 App。已在排队的任务在新版 API 上线后自动恢复领取。
- **后台**：终端视图新增 `webAccounts`（各平台账号数与可用数），采集告警新增 `webAccountShortages`（可用账号少于 3 个的平台）。前端设备管理页据此显示各平台账号数与不足提醒，网页终端不再有配额（`Jogeoai.web` 分支 `feat/web-account-pool`，`9d260d4`，未合入 `main`）。
- **发布**：**同时**发布 API 与 Worker，再重新生成类型并发布前端；采集端不用升级。2026-12-30 修订没有接口变化，同样须**同时**发布 API 与 Worker。上线前 3 天的领取记录也算「问过」。启用受信转发头的环境，账号多时要调高 `Collector:RateLimit:PermitPerMinute`，建议不低于「账号数 × 3 + 100」。
- **回滚**：先退前端，再同时退回 API 与 Worker；已登记的超额账号可继续使用，只是不能新增。

## 国内平台主备渠道：客户只选平台（迁移 093 / 094；2026-12-24，后端源码与隔离库测试完成，发布与回滚演练通过；没有在任何运行库执行，未发布）

Trellis `12-23-domestic-channel-unify`（子任务 `-api` / `-frontend`）。客户只选平台，不再看到 App、网页端、官方接口。每个国内平台由系统指定主渠道，采不到时自动用备用渠道补一次；同一提问在同一平台每个周期最多计一条回答、扣一次 10 积分。规则、接口、发布与回滚的完整说明见[国内平台主备渠道](docx/platform-collection-routes.md)。

| 平台 | 主渠道 | 备用渠道 |
|---|---|---|
| DeepSeek、豆包、智谱清言、腾讯元宝（试运行） | App | 网页端 |
| 千问、Kimi | 网页端 | App |
| 文心一言 | 网页端 | 无 |

- **转备用**：主渠道明确失败、引用不合格，或任务生成 6 小时后仍未采到时转，每个任务最多转一次，沿用原预留的积分。
- **引用要求**：国内回答没有引用来源，或可用来源不足 80%，都算失败，不进报表、不扣积分。首页免费体检同样适用，国外平台与公开行业榜单不适用。
- **配置**：监控配置、团队默认、提问范围和预估都按平台读写；旧格式提交返回 409 `CONFIG_FORMAT_CHANGED`。国内平台不再提供深度思考，官方接口只供公开行业榜单使用。
- **报表与 MCP**：同一平台的回答合并，不返回渠道，旧快照返回 409 `SNAPSHOT_EXPIRED`。MCP 字段有删改，须提前告知外部使用者，见 [MCP 访问说明](docx/mcp-access.md)。
- **后台**：可修改主备渠道与切换小时数，查看近 7 天指标和引用判定明细；App 与网页端分别暂停；告警、产能、每日汇报和任务监控按平台与渠道展示。
- **发布**：前置 075、079、088、090、091 等迁移。备份 → 093 → 清单逐项确认 → 停旧 API、清空待处理时隙后停 Worker → 094 → **同时**启动新 API / Worker → 发布前端 → 打开「网页采集」。API 与 Worker 的 `AppChannel:OpenToAllTenants` 须为 `true`。
- **回滚**：先关闭免费体检入口并等报告邮件发完（没有执行 096 时跳过）→ 停新 API / Worker → 094 回滚 → **同时**启动回滚镜像 → 回退前端。不能直接用旧镜像，否则会重复采集和扣费；回滚镜像须含跨渠道覆盖补丁，目前只有源码，镜像未构建。
- **验证边界**：隔离库测试、演练与联调走查结果见上述说明 §11。未验证真实轮次、真实转备用、真实设备与网页账号、生产量级执行计划。前端已于 2026-12-24 合入 `Jogeoai.web` 的 `main`（`2f9f34d`），须配合新后端使用，未发布。
- **设备行**：「Cloro 手机 App（安卓）」关闭时修改两个 Google 平台的频率，已启用但隐藏的安卓行一并改写，启停不变。

下文各节是对应日期的旧版记录。发布本节后，其中关于国内渠道的配置、调度、积分、补采和报表口径不再适用，以本节链接的说明为准。

## 文章按类型生成：榜单型 / 对比型 / 科普选购型（迁移 092；v11 已定稿；本机 `jogeoai` 已执行 092，2026-12-23 10:13 同时重建 API / Worker 并真实生成三篇，每篇 159–172 秒；前端类型选择 2026-12-23 完成源码与走查；未发布）

2026-12-24 起（v12，本机 5260 已重建并真实生成一篇确认，其他环境未发布）：正文不再出现引用编号、参考来源段落、资料入口列和网页链接，来源网址仍单独保存。没有迁移。见 [内容管理说明](docx/content-management.md)「按文章类型生成」。

Trellis `12-22-article-typed-generation-p1-api`（父任务 `12-22-article-typed-generation`）。文章创作按问题文字判定文章类型，用户可以手动改；每种类型只按对应 skill 的原文写作，提问只提供关键词。只参考读得到的文章，不核查内容和框架，一篇最多 480 秒。价格仍为 100 积分，旧向导与旧四种策略的提示词不变。

- **接口**：`prepare` 增加 `selectedPrompt.articleType`；提交增加可选 `articleType`，新错误码 `ARTICLE_TYPE_REQUIRES_COMPETITORS`（400）、`INVALID_ARTICLE_TYPE`（400）、`ARTICLE_TYPE_UNAVAILABLE`（409）；版本视图增加 `sources`。
- **发布**：先执行 [092](db/migrations/092_article_version_sources.sql)（应用账号、utf8mb4），再**同时**发布 API / Worker，最后重新生成前端类型并发布前端。未迁移时生成照常，只是不保存来源。
- **前端**：创作准备页显示系统判定的类型并可改，榜单型和对比型固定加入竞品；写完后左栏显示「发布前核对」。
- **验证与边界**：见 [内容管理说明](docx/content-management.md)「按文章类型生成」。

## 国内模型监控配置增加网页端采集（网页采集重做 T5；迁移 091；2026-12-21，源码、定向单测与隔离库 SQL 测试，前端源码、定向 vitest 与构建；本机 `jogeoai` 已于 14:01 备份后执行 091 并同时重建 API / Worker，即时时隙经真实网页节点采集、结算一次；真实 12:01 轮次与补采未验证；未发布）

> 已由「国内平台主备渠道」取代（未发布）：网页端不再是单独的配置行和计划，也不再单独预留或让位；091、网页节点和「网页采集」开关继续使用。094 执行前仍按本节运行。

Trellis `12-21-web-channel-monitoring`（子任务 `-api` / `-frontend`），对应采集端 PRD 第 6 节 T5；前置 T4（`12-20-web-node-api`，090）。

- **目录与保存**：品牌「大模型监控配置」国内 6 张卡片在「手机 App」行下增加「网页端」行，新增文心（`ernie`）卡片只有网页端。网页端目标 provider `web_collector`（`captureMode=consumer_web`、`CN`、`zh-CN` 固定），由网页节点（`executor=web_node`）领取；只有快速回答（`supportedAnswerModes=[fast]`，写入 deep 400 `ANSWER_MODE_UNSUPPORTED`），基础 10 积分/次，没有深度加价。全部租户开放，不设名单；平台可用性只看 `consumer_web` 入口。网页端行不占 20 个名额；新启用不可用平台 400 `TARGET_NOT_ALLOWED`；只勾网页端（含只有文心）也能保存并开启监控。旧 `domestic_collector`（管理员测试运行）仍不参与监控。
- **全局开关**：060 的渠道开关新增「网页采集」（`web`，091 写入为关；缺行按关）。关闭时目录不返回网页端行、网页时隙按渠道关闭跳过，保存时隐藏的网页端行原样保留。未执行 091 时 `PUT /api/v1/admin/collection-channels/web` 返回 503 `WEB_CHANNEL_SCHEMA_NOT_MIGRATED`。
- **默认配置**：新品牌系统基线 = 可用 App + 可用网页端 + Cloro（仍不选国内 API）；团队默认同样包含网页端。091 只在首次写入 `web` 开关行时给已保存的团队默认补网页端单元格（频率取该租户多数频率，`config_version + 1`），不改任何品牌的 `site_targets`。
- **调度**：每个品牌一个网页计划 `jogeoai:auto-prompt-monitoring:web:v1`，与主计划同一时刻；启停跟随主计划，没有主计划时跟随 App 计划（直接改网页计划启停 409 `WEB_SCHEDULE_FOLLOWS_MAIN`）。品牌取消全部网页端后计划保留（同 App），时隙按没有到期目标跳过。App 周期代码按渠道参数化（`CycleChannel`），网页任务为 `consumer_web` + `required_web_executor=web_node`。网页任务截止 = 下一轮时刻前 30 分钟；覆盖按「本周期已有网页任务」判断；可能已发出（已发 / 状态不明 / 租约过期）的任务从不原地重派；网页时隙排在其他待执行时隙之后，轮前 30 分钟内不插网页即时时隙。
- **积分**：网页时隙（常规、即时、补采）展开时整批预留「检测数 × 10」；余额单独判断，并先让出同轮主计划与 App 尚未预留的估算，不足时网页部分整批 `CREDIT_INSUFFICIENT`；采到结算，未采到（截止、终态失败）释放。流水说明「网页采集预留 / 网页采集已提交」（`external_reference` 沿用 `monitoring:reserve:` 前缀）。管理员 web_node 测试运行仍不计费。
- **补采**：按模型「补采今日」与后台「全局补采」覆盖网页端：已采到不动、租约有效跳过、未发出的原地重置；可能已发出但未采到的组合先按未采集收尾，再新建任务重问一次。新组合需全额积分，不够则该品牌网页部分整体跳过。DTO：`ModelBackfillTodayItem.Web`，`GlobalBackfillTodayView.WebQueued` / `WebRequeued`。
- **预估与展示**：预估新增 `channels.web`（`WebChannelEstimate`，含按网页绑定产能算的预计未采到数），顶层周合计 = API + App + 网页。报表、回答详情、截图与运行读取识别 `web_collector`（`channel=web`）。后台任务监控：provider `web_collector`「网页端采集」、渠道 `web`「网页」、计划类型新增 `web`「网页端计划」（见[后台任务监控说明](docx/admin-monitoring-overview.md)）。
- **一并修复**：090 之后网页绑定被算进 App 的产能、候选、派单、告警与验证熔断，现在 App 只算 `channel=app` 的绑定；后台设备列表标出 App / 网页。
- **发布**：091（应用账号、utf8mb4，前置 060 / 062 / 088 / 090）→ **同时**发布 API / Worker（开关为关，行为不变）→ 重新生成前端类型并发布前端 → 网页账号与产能就绪后在后台打开「网页采集」。发布说明须告知：开关打开后新品牌默认带网页端、基础 10 积分/次，团队默认已补网页端；**开关关闭期间开启监控的品牌，网页单元格被略过，打开后不会自动补上**，需要在配置页勾选。
- **回滚**：关闭「网页采集」→ 回退前端 → 执行 `rollback/091_web_channel_monitoring_pre_rollback.sql`（停用网页计划、待执行网页时隙记为跳过）→ 同时回退 API / Worker → **回退代码后再执行一次 pre_rollback**（新代码懒对账可能已重新启用网页计划）→ 需要时执行 `rollback/091_web_channel_monitoring_rollback.sql`（有在途网页监控任务时拒绝；`web_collector` 站点目标保留，旧代码不读）。
- **验证（2026-12-21）**：构建；隔离库定向测试（集成复核合并跑 926 项，10 项为已知旧失败）；前端定向 vitest 15 个文件 441 项与构建。本机 `jogeoai` 14:01 备份后执行 091，同时重建 5260 API / Worker；健康检查 200、未登录 401、OpenAPI 327 个路径；3029 真实页面打开「网页采集」，两个品牌勾选网页端后即时时隙展开 15 条网页任务、预留 30 + 120 积分，网页节点 15 次领取 15 次提交全部 accepted、无重复发题、引用入库，两笔预留结算共 150 积分，两次运行 succeeded；回答记录显示「网页」标签与「DeepSeek · 网页 · 快速」。细节、镜像与回滚见[本机状态核对](docx/local-state-verification.md) 2026-12-21 一节。
- **未验证**：真实 12:01 常规轮次；补采与截止扫尾在真实后端；文心 / 豆包 / Kimi / 智谱网页端（无绑定）；前端夹具全量走查；生产量级执行计划（领取、截止、待执行时隙排序的文件排序）；同平台多账号并发派单。未在任何其他环境发布。

## 信源管理：内容管理只放平台生成文章（迁移 089；2026-12-18，源码、定向单测与隔离库 SQL 测试，前端源码、定向 vitest 与夹具走查；本机 `jogeoai` 已于 18:34 备份后执行 089 并同时重建 API / Worker，真实只读接口与页面已核对，写操作未在本机执行；未发布）

Trellis `12-18-source-management`（子任务 `-api` / `-frontend`）。前端新增「信源管理」（`/sources`，信源清单 + 自有域名），`/content` 只列平台生成的文章。

- 新接口（品牌级）：`GET /sources`（一行一条有效发布链接，全部历史的引用统计）、`source-imports/preview|confirm|template|parse-excel`（文本 / Excel 导入，每次 ≤ 200 行，可带标题与发布日期）、`owned-domains`（主域名 + 附加域名的列表、统计、增删与备注）。口径、错误码与权限见 [内容管理说明](docx/content-management.md)「信源管理」。
- 增删自有域名就是修改品牌附加域名：配置版本 +1、触发全站分析重算，并在同一事务内重算本站点发布链接的 `ownership_match`；新域名下被引用的链接会被自动发现并开启追踪（不消耗积分）。
- **发布**：执行 089（应用账号、utf8mb4）→ **同时**发布 API / Worker → 重新生成前端类型并发布前端。发布前在目标库核对 `GET /sources` 的执行计划与 10000 条上限。回滚：前端 → API / Worker → 089 回滚脚本。
- **验证边界**：见上述说明「验证边界」与[本机状态核对](docx/local-state-verification.md) 2026-12-18 一节（回滚镜像 `pre-089-20261218`，同批带上 12-17 全局补采的未发布 API 代码）。隔离库 `jogeoai_content_test_src1218` 与脚本目录 `.local/source-mgmt-1218/` 已于 2026-12-18 经用户确认删除（含应用账号对该库的授权）。
## App 首领优先与失败退避（2026-12-17，服务端源码已验证，未发布）

同一平台先派符合条件的首领任务（含新补采），再按尝试次数从少到多重试。第 4、5、6 次及以后的失败分别等待 15、30、60 分钟再跨设备派发，不提前结算。无需迁移，只发布 API 即可修改派单；更新采集端不会改变服务端队列。见 [App 采集说明](docx/app-channel.md#首领优先与跨设备退避)。

## App 补采按新任务统计（2026-12-16，源码，未发布）

补采新任务首次领取计为新增，原任务的再次领取计为重试。品牌 App 周期状态不再叠加同一提问与平台已被补采替代的历史失败。无迁移，先发布 API，再升级采集端；Worker 不变。见 [App 补采说明](docx/app-channel.md#补采按新任务统计)。

## App 回答长截图存证（迁移 086；2026-12-16，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 未执行 086，5260 未重建，未在真实终端验证；前端源码完成并经夹具走查、未连真实后端；未发布）

Trellis `12-16-app-screenshot-api`（父任务 `12-16-app-answer-long-screenshot` 的 API 部分）。App 采集端采完一条回答后上传整条回答的长截图，API 校验后永久保存，租户在回答详情里查看。

- 086 新建 `app_answer_screenshots`（一条回答最多一张）；文件写入现有对象存储 `Knowledge:Storage`，对象键 `app-screenshots/{tenantId:N}/{checkId:N}`。状态不落库：结果声明的 `screenshotSha256` 为空是 `none`，有哈希无存证行是 `pending`，有行是 `stored`；历史回答不回填。
- 采集端上传 `PUT /internal/collector/app/results/{taskId}/screenshot?leaseVersion={n}`（节点令牌，原始图片字节 + `X-Content-Sha256`，≤ 20 MiB，PNG / JPEG / WebP 以文件头为准，宽 ≤ 4096、高 ≤ 30000）：只接受本节点在该租约版本上被接受、且声明了相同哈希的结果；重复上传幂等，已存后换文件 409；上传窗口 `AppChannel:Screenshot:UploadWindowHours`（默认 168）。不修改任务、检测、结果或积分。
- 回答详情新增 `screenshot`（状态、格式、字节数、宽高、时间、读取地址）；原图 `GET /api/v1/sites/{siteId}/monitoring/records/{checkId}/screenshot`（登录、租户隔离、ETag / 304、nosniff，管理员只读视角可读）。未迁移时两个新接口 503 `APP_SCREENSHOT_SCHEMA_NOT_MIGRATED`，详情的 `screenshot` 为 `null`，其他接口不受影响。
- **发布**：执行 086（应用账号、utf8mb4）→ 发布 API（Worker 不需要）→ 核对网关对上传路径的请求体上限 ≥ 21 MiB → 升级采集端 → 重新生成前端类型并发布前端。错误码、回滚与验证范围见 [App 渠道说明](docx/app-channel.md)「长截图存证」。
- **验证边界**：构建、不连库的定向测试与隔离库 `jogeoai_app_channel_test_shot` 上的迁移（执行、重放、回滚、再执行）与 SQL 测试。未在本机 `jogeoai` 执行 086，5260 未重建，没有真实采集端上传，网关与 S3 未核对，未发布。
- **采集端**（`12-16-app-screenshot-collector`）：已实现按审核区域拼接、遮挡、结果确认后独立上传与重启补传，默认关闭。`APP_COLLECTOR_LONG_SCREENSHOT=on` 加平台私有配置才生成；本地试采不上传。2026-12-16 已在本机正式终端启用 6 个平台的 8 套设备布局，已上报绑定并领取真实任务；文心绑定被管理员停用。历史会话只核对了本地拼图，真实上传待确认。见[采集端配置与验收](collector/docs/runbooks/app-answer-screenshot.md)。
- **前端**（Trellis `12-16-app-screenshot-frontend`，`Jogeoai.web`）：回答详情按 `screenshot.status` 显示，`stored` 点击「查看长截图」后才经请求库以 Blob 读取原图（带租户 / 只读视角请求头），限高滚动、可切换原始尺寸与适应宽度、新标签页打开；`pending` 一行说明，`none` 不显示。2026-12-16 源码、定向 vitest（7 个文件 170 项）与构建通过；夹具走查（3003 / 5272）核对了 stored 普通图与 360 × 29800 窄长图（适应宽度只缩小不放大、限高滚动、页面不撑宽，375 宽手机同样）、pending、none、非 App 记录不显示、读图 404 的错误与重试，以及只在点击后才请求原图；「新标签页打开」只核对了 Blob 地址可读，没有在真实新标签页里打开。未连真实后端，未发布。见前端 README 同名一条。

## 新用户引导完成即开始采集、默认目标改为 App 国内 + Cloro、App 渠道可对全部租户开放（无迁移；2026-12-15，源码、定向单测与隔离库 SQL 测试；本机 5260 的 API / Worker 已于 19:15（北京时间）同时重建并打开开关，真实走查一次；前端未发布）

> 已由「国内平台主备渠道」取代（未发布）：默认目标改为全部可用平台，每个平台一份，由系统选渠道。引导完成即入队和 `AppChannel:OpenToAllTenants` 不变。
>
> 2026-12-25 起（迁移 096，未发布）：完成引导前可预估首轮采集的平台、条数和积分，并选择采集频率，见[注册引导说明](docx/registration-onboarding.md)「首轮采集确认」。

Trellis `12-15-new-user-monitoring-autostart`。起因：新注册用户完成引导后，品牌没有任何采集目标、监控计划和运行，回答记录页却显示「今日任务采集已完成」。

- **引导完成即入队**：`POST /onboarding/brands/{siteId}/complete` 首次完成并写入了启用提问时，提交后按新建提问同样的路径尽力启动监控（`CollectNewPromptsAsync` + `SyncAppPlanAsync`）：没有计划时建立计划与首轮，App 目标插入即时时隙，Worker 约 10 秒内展开任务。失败只记警告，响应仍为 200，公开 JSON 不变；重复提交不再触发。
- **默认采集目标（系统基线）**：新品牌首次开启监控、且没有团队已保存配置或主品牌配置可继承时，写入租户目录中**全部可用的国内 App 平台 + 全部可用的 Cloro 目标**（1次/天、默认 / 快速模式），不再是单个 ChatGPT。
  - **国内 API 渠道默认不可用**：默认目标永远不选国内 API（豆包 / DeepSeek / PackyAPI 系列）与国内网页行，国内模型默认走 App 采集渠道。新环境的「国内 API 提问」渠道开关也默认关闭：060 种子改为 `api` 关闭，表存在但缺 `api` 行按关闭；已执行过 060 的环境开关不变（不新增迁移）。新环境的公开行业品牌榜在管理员打开该渠道前不采集；新建的隔离测试库同样默认关闭。
  - 目录已按套餐剔除国外模型，所以体验版只得到 App 国内平台，付费套餐另有 Cloro 已开启的全部模型。
  - 团队默认配置 `GET /team/monitoring-config` 在 `defaultSource = baseline` 时返回同一组单元格；结果为空时首次开启监控与「恢复跟随」返回 503 `MONITORING_PROVIDER_UNAVAILABLE`。已保存的团队默认、主品牌继承和已有目标的品牌不变。
- **App 渠道对全部租户开放**：新配置 `AppChannel:OpenToAllTenants`（API 与 Worker 必须同值，默认 `false`，非布尔值启动失败；compose 变量 `APP_CHANNEL_OPEN_TO_ALL_TENANTS`）。开启后每个租户都视为已开放 App 渠道，领取、候选、容量、截止与后台目录查询不再按名单过滤；关闭时回到 `Collector:AppTenantIds` 名单模式，行为与之前一致。按用户 2026-12-15 决定，这跳过了 DC-01 提问检查规则未确认前名单保持为空的约束。
  - 名单模式下领取路径改为与其他位置一致地拆分 `COLLECTOR_APP_TENANT_IDS` 中逗号 / 分号 / 空白分隔的多个租户（此前这种写法的租户能看到 App 但领取不到任务）。
- **前端（`Jogeoai.web`）**：回答记录页状态条在没有活跃任务时按 `collection-coverage` 依次判定「积分不足 / 监控未开启 / 暂无可采集的模型 / 今日有 N 项未采到 / 等待下一轮采集 / 今日任务采集已完成」；覆盖度未返回时不给结论，不再默认显示完成。
- **发布**：无迁移。先以 `AppChannel:OpenToAllTenants=false` **同时**发布 API / Worker，核对健康检查；再两边同时改为 `true` 并重启；最后发布前端。打开前须用生产数据量核对执行计划：隔离库 `EXPLAIN` 显示开关打开后容量统计对 `site_targets` 全表扫描、截止与候选预检只用到 `collector_tasks` 的渠道前缀，可能需要另补索引迁移。
- **回滚**：两边同时改回 `false` 并重启即回到名单模式；非名单租户之后的 App 时隙按 `APP_CHANNEL_NOT_OPEN` 跳过，已写入的 App 目标保留。默认目标与引导入队随代码回退，已写入的目标不回收。
- **验证边界**：后端构建通过，定向单测与隔离库 SQL 测试见任务记录。2026-12-15 本机 5260 先以开关关闭、再以开关打开同时重建 API / Worker（开关写在 `.local/docker/compose.local.yml`，回滚镜像 `jogeoai-api:pre-autostart-20261215` / `jogeoai-worker:pre-autostart-20261215`），健康检查 200、日志无错误；打开前核对过名单外租户都没有 App 目标。用出问题的体验版账号真实走查：打开「提问」页后建出 App 计划与即时时隙，Worker 约 10 秒后展开 15 个 App 任务（3 提问 × 5 平台），状态条显示「排队中 15」。已知：即时时隙展开前的约 10 秒内状态条会显示「今日有 N 项未采到」。未验证：引导完成自动入队与系统基线写入（该账号引导早已完成、目标来自一次手动保存）、真实 App 终端领取、付费租户 Cloro 首轮、生产量级执行计划；未发布。

## 谷歌账号登录（迁移 085；2026-12-15，源码、定向单测、隔离库 SQL 测试与独立审查；本机 `jogeoai` 已于 14:22 备份后执行 085，5260 只重建了 API，用真实谷歌账号验收通过；前端未发布）

- 匿名 `GET /auth/providers`、`GET /auth/google/start`、`GET /auth/google/callback`：授权码 + PKCE，授权流程 10 分钟、只能用一次并与浏览器 Cookie 绑定，完整校验 id_token，回调统一 302 回前端。已登录用户 `POST` / `DELETE /auth/google/link` 绑定、解绑；`/auth/me` 新增 `hasPassword` 与 `google`。
- 谷歌邮箱已验证且与已有普通账号相同时自动绑定并登录；系统管理员、disabled / pending 拒绝；新邮箱走与邮箱注册相同的建账号逻辑（团队、积分、体验版、邀请奖励），密码为不可用的占位值，可通过「忘记密码」设置。
- 系统管理员在后台「登录方式」页面（`GET` / `PUT /admin/auth-providers/google`）配置开关、客户端 ID、密钥（只写不读）和回调地址，30 秒内全部实例生效，审计目标类型沿用 `feature_flag`；没有保存的项回落到 `Auth:Google:*`。回调地址的域名必须与用户访问的站点一致。
- 085 新增 `auth_external_identities`、`auth_oauth_flows`、`auth_provider_settings`，只依赖 008、084，不改审计表。发布：执行 085（应用账号、utf8mb4）→ 发布 API（Worker 不受影响）→ 发布前端 → 后台填写配置。
- 已验证：构建；定向测试与隔离库 `jogeoai_admin_users_test` 上 085 的执行、重放、回滚、再执行（含审计约束为 076 形态的库）；前端定向测试、构建与夹具走查；本机真实走通同邮箱自动关联、新账号注册、解绑与重新绑定。未验证：谷歌注册账号设置密码后用密码登录、带邀请码的谷歌注册、各拒绝分支（只有测试），前端未发布。规则与回滚见 [谷歌登录说明](docx/google-login.md)。

## 自助找回密码与修改密码（迁移 084；2026-12-15，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 已于 10:11 备份后执行 084，5260 只重建了 API，在用户指定账号上真实验收通过；前端未发布）

- 新增匿名的 `POST /auth/password-reset/request`：不管邮箱是否注册都返回相同的 202，查用户和发信放在 API 进程内的后台队列里完成。同一账号 60 秒一封（与管理员重置共用间隔）、24 小时最多 5 封，同一 IP 每 10 分钟 10 次。
- 新增 `POST /auth/password/change`：校验当前密码后修改，当前会话保留、其他会话吊销、未使用的重置链接作废，并发送通知邮件；连续输错 5 次开始锁定（`auth_login_throttle` 的 `pwd_change`）。冻结团队成员可用，只读视角下拒绝。
- 084 给 `auth_password_resets` 加 `origin`（`admin` / `self`），并放宽 `auth_login_throttle` 的 scope。发布顺序：执行 084（应用账号、utf8mb4）→ 发布 API（Worker 不受影响）→ 发布前端。未迁移时两个新接口返回 503，管理员重置和登录不变。
- 已验证：构建；定向测试与隔离库 `jogeoai_admin_users_test` 上 084 的执行、重放、回滚、再执行；前端定向测试、构建与夹具走查；本机真实走通一次自助重置、新密码登录与修改密码。未验证：重置后旧密码登录失败、真实环境下的修改密码锁定、其他环境部署。前端 `/forgot-password`、`/account/security` 未发布。规则与回滚见 [自助找回密码说明](docx/password-self-service.md)。

## 邀请注册奖励（迁移 082；2026-12-14，源码、定向单测与隔离库 SQL 测试；未在 `jogeoai` 或任何业务库执行 082，5260 未重建；前端未发布）

规则（2026-12-14 用户修订为「前期以获客为主、不限量」，Trellis `12-14-invite-referral-credits`）：

- 被邀请人通过邀请链接**注册成功时**判定，与注册同一事务。每个新用户都给邀请方**团队**发放 `free_trial.referral_credits`（082 设为 500，全局生效；0 = 关闭，本次未加入后台套餐编辑）。**不限次数、不限邀请方套餐**。
- 防刷只有两条：**新邮箱**（注册本身拒绝已注册邮箱）与**新 IP**：被邀请人注册 IP 从未出现在任何账号的 `auth_sessions.created_ip` 中，且没有被另一条已发放邀请占用（`tenant_referrals.reward_ip` 唯一，同一新 IP 并发注册只发一次）。取不到 IP 时不发（`ip_unknown`）。共用出口的网络（公司 NAT、运营商 CGNAT）上第二个注册者不会发放；客户端 IP 取自转发头中间件，网关没有正确配置受信任代理时所有人都会是同一个 IP。
- 账本 `grant`，引用 `referral:{inviteeUserId:N}`，`actor_user_id` 为空；锁邀请方积分账户行后记账，并发时余额快照正确。被邀请人不额外奖励，照常拿注册赠送的 500。无效、不存在的邀请码或邀请方团队非 active：注册照常，不记录。

接口：

| 接口 | 权限 | 行为 |
| --- | --- | --- |
| `POST /auth/register` | 匿名 | 请求体新增可选 `inviteCode`，响应不变 |
| `GET /referrals/me` | owner / admin | 邀请码（首次读取时生成）、`eligible` / `ineligibleReason`（只有 `reward_disabled`）、每位奖励积分、已获次数、累计奖励积分、已邀请人数 |
| `GET /referrals/invitations?cursor&limit` | owner / admin | 邀请记录倒序分页（`items` / `nextCursor`，limit 1–100 默认 20），被邀请人邮箱脱敏（`a***@example.com`），含状态、原因（`ip_not_new` / `ip_unknown` / `reward_disabled`）、积分 |

- member / viewer 403 `CONTENT_FORBIDDEN`；082 未执行时两个 GET 返回 503 `REFERRAL_SCHEMA_NOT_MIGRATED`，注册忽略邀请码照常成功（事务保存点回退）。只读视角（077）不放行这两个接口（`/referrals/me` 会写库生成邀请码）。
- 结构：新增表 `tenant_referral_codes`（一团队一码）、`tenant_referrals`（被邀请人唯一；已发放行保存 `reward_ip`）；`subscription_plans.referral_credits`；`auth_sessions` 新增索引 `ix_auth_sessions_created_ip`（大表执行前评估加索引时长）。
- 发布顺序：执行 [082](db/migrations/082_referral_invites.sql)（应用账号、utf8mb4，可重放，重放不覆盖 `referral_credits`）→ 发布 API（Worker 不读这些表）→ 从新 API 重新生成前端类型并发布前端。回滚见 [082 回滚](db/migrations/rollback/082_referral_invites_rollback.sql)：先回退前端与 API，再删两张表、列与索引；已发放的奖励账本行与余额保留，不回收。
- 已验证：`dotnet build Jogeoai.slnx`；不连库的 `ReferralRulesTests` 与 `AdminViewEndpointTests`、`AuthFoundationTests`、`SubscriptionApiTests`；新建的一次性 MySQL 8.4 容器 `jogeoai-referral-test-1214`（库 `jogeoai_referral_test`，001–082 顺序执行）上 `ReferralSqlTests` 7 项，以及 082 重放（`referral_credits` 不被覆盖）、回滚两次、未迁移时注册照常且接口 503（`ReferralUnmigratedSqlTests`）、再执行后复跑通过。未验证：真实邮件注册、本机 `jogeoai` 与任何运行库、真实网关下的客户端 IP。记录见 Trellis 任务 `verification.md`。

## 体验版只能采集国内大模型（无迁移；2026-12-14，源码与定向单测；本机 API / Worker 已于 22:56 同时重建，前端未发布）

体验版租户（生效套餐为 `free_trial`，已到期未降级的付费套餐同样按体验版）把 6 个国外大模型（ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview）按租户叠加到 057 / 060 的排除判定（`PlanModelRules`、`CollectionExclusion.ForPlan`），复用全系统停用的全部口径：

- 目标目录、品牌目标、团队默认、提问平台范围里不显示这些模型；新启用、加入平台范围、采集预览或手动运行只选它们时返回 400 `PLAN_MODEL_NOT_INCLUDED`（同时有全系统停用的模型时仍报 `MODEL_DISABLED`）。
- 每日时隙、凌晨时隙、立即采集、预估与采集完成度都剔除这些模型，不提交、不预留积分；剔除说明码仍为 `MODEL_TARGETS_SKIPPED` / `MONITORING_SELECTION_EMPTY`，文案写「不在当前套餐内（体验版只含国内大模型）」。
- 已保存的配置不改：升级为付费套餐后下一次读取即恢复采集与扣费；到期降级后下一个时隙起停止。
- 没有订阅行的租户（系统租户）不受限制；报表与历史回答不受影响；App 渠道和国内网页采集只有国内模型，不涉及。
- 发布：没有迁移，**同时**发布 API / Worker（只发 API 时 Worker 仍会采集体验版的国外模型），再发布前端。本机 2026-12-14 只读核对：体验版租户 `16a7e7fd-…` 启用了 1 个 ChatGPT 目标，发布后停止采集。
- 已验证：解决方案构建；`PlanModelRulesTests` 等 68 项定向测试，以及监控、目标、提问、时隙、覆盖相关单测 1016 项通过（8 项失败与本改动无关：7 项 SQL 测试缺隔离库连接串，`AppEstimateTests` 的 `device` 字段断言早于本改动）。未验证：隔离库 SQL 场景、真实时隙与真实页面。

## 套餐目录改为体验版 / 基础版 / 专业版，新增展示价格（迁移 081；2026-12-14，源码与定向单测；本机 `jogeoai` 已于 15:55 备份后执行 081 并同时重建 API / Worker；其他库未执行，前端未发布）

| 套餐 | 品牌 | 提问 | 积分 | 价格 |
| --- | --- | --- | --- | --- |
| `free_trial`（改名「体验版」） | 1 | 10 | 注册一次性赠送 500（不变） | 免费 |
| `basic` 基础版 | 1 | 20 | 每月 6,400（083） | ¥88/月（083） |
| `pro` 专业版 | 3 | 60 | 每月 16,800（083） | ¥189/月（083） |

- `starter` 入门版、`standard` 标准版停用：不能再指派或生成卡密，已订阅的租户按原套餐用到到期；编码保留。成员数、竞品数、每月积分、功能标记都没改。
- `subscription_plans` 新增可空列 `monthly_price`、`quarterly_discount`、`yearly_discount`，`GET /plans` 与 `PUT /admin/plans/{code}` 增加 `pricing`（整体替换，校验价格 0–1,000,000、折扣大于 0 且不超过 1）。价格只用于展示，开通仍走卡密兑换或管理员指派；2026-12-14 起前端只展示月付，季付 / 年付折扣字段保留但不展示。
- 上限只拦新增与重新启用：已超出新上限的品牌 / 提问保持原状继续运行。
- [083](db/migrations/083_plan_price_credits.sql)（2026-12-14 用户确认，纯数据，依赖 081、与 082 无关）把基础版改为 ¥88、每月 6,400 积分，专业版改为 ¥189、每月 16,800 积分。已开通的周期保留原额度，下一个周期才按新额度发放；API / Worker 不需要重新发布。回滚见 [083 回滚](db/migrations/rollback/083_plan_price_credits_rollback.sql)。源码与迁移合同测试完成；本机 `jogeoai` 已于 2026-12-14 21:04 备份后执行 083（见[本机状态核对](docx/local-state-verification.md)），ulinktek 从 2026-12-20 的下一周期起按 16,800 发放。
- 基础版、专业版的金额与每月积分额度可在后台「套餐配置」（前端 `/admin/plans`，2026-12-23 源码完成，未发布）直接修改，不必再写迁移；后端沿用已有的 `PUT /admin/plans/{code}`，没有改动。注意重放 081 / 083 会覆盖后台改过的值。见[套餐说明](docx/subscription-plans.md)。
- 邀请注册奖励由迁移 082 另行实现（规则已修订为不限量），见上文「邀请注册奖励」。
- 发布顺序：先记录目标库现值并执行 [081](db/migrations/081_plan_catalog_pricing.sql)（应用账号、utf8mb4，可重放；会覆盖管理员对上述字段的修改），再**同时**发布 API / Worker（新代码读取价格列，未迁移时套餐接口与周期结转报错），最后发布前端。回滚见 [081 回滚](db/migrations/rollback/081_plan_catalog_pricing_rollback.sql)（先回退代码；恢复的是 024 / 031 默认值）。
- 已验证：测试项目构建；`SubscriptionMigrationTests`、`SubscriptionApiTests` 28 项。本机部署见[本机状态核对](docx/local-state-verification.md)「2026-12-14 15:55」：执行后 ulinktek（专业版 4 个品牌）和一个体验版租户（20 条提问）超出新上限，保持原状。未验证：登录后 `/plans` 的真实响应，隔离库 SQL（`SubscriptionStoreSqlTests` 仍按 001–032 的旧目录断言专业版 20 品牌 / 体验版 20 提问，执行 081 后需改断言）、真实运行库。详见 [套餐说明](docx/subscription-plans.md)。

## 每日监控改为单轮，频率只留 1天1次 / 3天1次 / 1周1次（修改 087、新增迁移 088；2026-12-16，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 已于 2026-12-16 15:56 备份后按切换顺序执行（旧版 087 回滚 → 同时重建 5260 API / Worker → 新版 087 → 088），其他环境未执行，未发布）

> 已由「国内平台主备渠道」取代（未发布）：App 计划退役，这一轮由主计划与国内平台计划组成，国内任务在下一轮前 30 分钟截止。单轮、三档频率和 087 / 088 不变。

Trellis `12-16-monitoring-three-rounds-api`（父任务 `12-16-monitoring-three-rounds`，口径 S1–S7，用户 2026-12-16 定稿）。每天只有一轮监控（每日监控时刻，默认 12:01，后台仍可修改），官方接口（含 Cloro 国外大模型）与手机 App 都在这一轮采集，继续合并判断积分（080 口径不变）。

- **频率**：两个渠道都只剩 `daily`（默认）/ `every_three_days` / `weekly`，每周次数 7 / 7⁄3 / 1。`twice_daily`、`every_other_day` 写入返回 400（JSON 绑定阶段，与其他未知值相同）；库里的旧值读取时按 `twice_daily → daily`、`every_other_day → every_three_days` 解释（宁可少采），不会落到 daily / weekly 兜底。`MonitoringFrequency` 删除两个成员，OpenAPI 枚举只剩三值；`MonitoringSlotKind` 只剩 `main` / `app`，预估的 `nextSlotKind` 恒为 `main`。
- **凌晨计划与 App 晚间计划退役**：不再新建、启用或运行；对账（保存目标后、主时隙前、`prompt-monitoring` GET / POST、App 对账）把已启用的行停用（`enabled = FALSE`、`next_slot_at = NULL`），Worker 领取到仍启用且到期的退役计划时停用并跳过、不建时隙（不会落进自建计划路径）；经计划接口修改返回 400 `INVALID_SCHEDULE`。名称继续保留，租户不能占用；同日去重、采集完成度、补采「定时采集进行中」判定仍读它们（发布当天已跑过的时隙照常计入）；后台任务监控的 `night` / `app_evening` variant 保留给历史时隙。退役前已物化的时隙：计划行仍启用时按原路径收尾，已停用时按 `SCHEDULE_DISABLED` 跳过；已建的运行与任务照常结束，截止为旧 21:11 的 App 任务不改写。
- **App 周期**：每天一个 App 时隙；截止 = 该频率下一个到期的时刻（次日 / 3 天后 / 7 天后），即时时隙与补采规则不变。
- **修改 087（未发布，直接改）**：`monitoring_round_settings` 只留 `main_local_time`（加 `updated_at` / `updated_by`）；校验只剩整分钟；保存时对齐主计划与 App 计划，在途 App 截止只做「旧时刻 → 新时刻」；后台与租户接口只返回 / 接收 `mainLocalTime`（删除 `nightLocalTime`、`appEveningLocalTime`、`constraints`），审计只记 `mainLocalTime`。087 回滚脚本兼容旧版三列表（凌晨 / 晚间时刻不是默认值时也拒绝）。
- **迁移 088**（[088](db/migrations/088_monitoring_single_round_frequency.sql)，root、utf8mb4，可重放）：前置 055（缺少时 SIGNAL）→ `site_targets` 与 `tenant_monitoring_default_cells` 的旧频率改写（锚点、跟随标记不动）→ 两个退役计划的启用行停用 → 两个频率 CHECK 收为三值。头部注释列出执行前的只读 SELECT。回滚 [rollback/088](db/migrations/rollback/088_monitoring_single_round_frequency_rollback.sql) 只把 CHECK 放宽回五值，不恢复数据。
- **发布**（先代码后数据）：（新版）087 → **同时**发布 API / Worker → root 执行 088 → 重新生成前端类型并发布前端。已执行旧版 087 的库（本机 `jogeoai`）：备份 → 旧版 087 回滚（三个时刻须为默认值）→ 同时发布 API / Worker → 新版 087 → 088；旧版代码运行时不能执行新版 087（未知列错误）。旧 API 仍在运行时不能执行 088（旧 API 保存 `twice_daily` 会因 CHECK 失败返回 500）。**回滚**：088 回滚（只放宽 CHECK，对新代码无影响）→ 前端 → 同时回滚 API / Worker →（需要时）087 回滚；同一原因，不能先回滚 API 再回滚 088。有「1天2次」的客户切换后每天少采一次，「2天1次」的改为 3 天 1 次，需在发布说明中告知。
- **验证边界**：构建；不连库的定向测试；5 个隔离库（`jogeoai_app_channel_test_single`、`jogeoai_answer_mode_test_single`、`jogeoai_team_monitoring_test_single`、`jogeoai_admin_tenants_test`、`jogeoai_admin_monitoring_test`）上 087 / 088 执行、重放、回滚、再执行与定向 SQL 测试（含旧 `twice_daily` 存量 + 启用的凌晨 / 晚间计划被停用、次日只在主轮采集一次）。本机部署见 [本机状态核对](docx/local-state-verification.md) 2026-12-16 15:56 一节；前端源码完成（定向 vitest、构建、夹具走查）。未验证：单轮代码下真实 12:01 轮次、管理员会话下真实保存时刻、其他环境。命令与结果见任务 `verification.md`，口径见 [品牌监控配置](docx/brand-monitoring-config.md) §3 / §5–§7、[App 渠道说明](docx/app-channel.md)「三档频率」与 [监控轮次时刻说明](docx/monitoring-round-times.md)。

## 监控轮次时刻可配置（迁移 087；2026-12-16，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 已于 11:43 执行 087 并同时重建 API / Worker，真实接口、页面与主轮往返修改已核对；未发布）

> 同日已改为单轮（见上一节）：下文的凌晨轮、App 晚间轮、三个时刻与相邻间隔规则是旧版 087 的口径，单轮版本只剩一个「每日监控时刻」。

Trellis `12-16-monitoring-round-time-api`（父任务 `12-16-monitoring-round-time-config`）。三个系统监控时刻改为后台系统设置，存 087 新建的单行表 `monitoring_round_settings`，API 与 Worker 读同一份：主轮（默认 12:01，每日监控主计划与 App 计划共用）、凌晨轮（默认 00:05，API 凌晨计划）、App 晚间轮（默认 21:11，App 晚间计划）。规则：整分钟，凌晨 < 主轮 < 晚间，相邻至少 60 分钟，晚间不晚于 23:00。免费体检、公开品牌榜与用户自建计划不受影响。

- 后台 `GET / PUT /api/v1/admin/system-settings/monitoring-round-times`（系统管理员，乐观并发 409，写 072 审计 `monitoring_round_times.update`）；租户只读 `GET /api/v1/monitoring/round-times`。租户经 `PATCH /collection-schedules/{id}` 改主 / 凌晨计划的时刻返回 400 `SYSTEM_SCHEDULE_TIME_LOCKED`。
- 保存时在同一事务里对齐四类系统计划（保留 `next_slot_at` 的本地日期、换成新时刻，同一本地日期不多跑一轮），并把 App 计划 / App 晚间计划所建、截止正好落在旧时刻的任务截止移到新时刻（改早不丢轮）。App 即时时隙改为只认 15 位键。
- 未执行 087 时按默认时刻运行，只有后台接口返回 503 `MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED`。
- **发布**：在目标库执行只读核对 SQL（最迟在首次修改时刻前）→ 执行 087（应用账号、utf8mb4）→ **同时**发布 API / Worker → 发布前端。**回滚**：先在后台改回 12:01 / 00:05 / 21:11，再回退代码，最后执行 087 回滚脚本（时刻不是默认值时脚本拒绝执行）。
- **前端**（`Jogeoai.web`，Trellis `12-16-monitoring-round-time-frontend`）：后台 `/admin/system-settings`「系统设置」页的「监控轮次时刻」卡片（本地校验、确认框说明影响、带 `expectedUpdatedAt` 保存；成功提示对齐计划数与任务数，409 重新读取，400 显示后端说明，503 提示未迁移 087），审计动作显示「监控轮次时刻」；监控配置的执行时间说明、预估下一轮时刻与任务监控逾期计划的计划名改读 `GET /api/v1/monitoring/round-times`（失败退回默认值）。类型于 2026-12-16 对新构建的临时 API（5280）重新生成。只有定向测试、构建与内存夹具走查，未连真实后端，未发布。
- **验证边界**：构建、定向单测与隔离库上 087 执行 / 重放 / 回滚 / 再执行和定向 SQL 测试。本机 `jogeoai` 已执行 087、5260 的 API / Worker 已同时重建（回滚镜像 `pre-087-20261216`），12:01 轮次在新代码上执行，主轮 12:01→12:31→12:01 往返对齐 7 个计划、87 个 App 任务截止并留两条审计；改为非默认时刻后的真实轮次未验证，未发布。接口、保存规则、并发与已知问题见 [监控轮次时刻说明](docx/monitoring-round-times.md)。

## 每日监控轮次改 12:01，两个渠道合并判断积分（迁移 080；2026-12-14，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 已于 10:29 执行 080 并同时重建 API / Worker，真实 12:01 轮次未验证；前端未发布）

每日监控主计划（Cloro 等 API 渠道）由 09:01 改为 12:01，App 计划由 09:11 改为 12:01，两个渠道同时开始。12:01 这一轮执行时把两个渠道需要的积分加总，与可用余额比较：不够时两个时隙都记 `skipped` / `CREDIT_INSUFFICIENT`，都不预留；够时各自预留整轮。App 常规时隙（12:01、21:11）改为在时隙执行时一次性预留整轮积分（每条检测一个 held 计费项，没采到的到截止释放），领取时不再预留；即时时隙、补采时隙和免费体检仍在领取时逐条预留。凌晨 00:05、App 晚间 21:11 时刻不变（2次/天 的 App 两个周期因此不再等长）。历史 `T0911` App 时隙键仍按常规时隙识别。087 起这三个时刻是默认值，可在后台系统设置修改，见上一节「监控轮次时刻可配置」。

- 发布顺序：先执行 [080](db/migrations/080_monitoring_round_1201.sql)（应用账号、utf8mb4，可重放；只改两个系统计划的时刻并顺延 `next_slot_at`，任何时刻执行当天都不会多跑一轮），再**同时**发布 API / Worker，最后发布前端（文案）。回滚见 [080 回滚](db/migrations/rollback/080_monitoring_round_1201_rollback.sql)（先回退代码）。
- 切换当天已跑过 09:01 的品牌，采集完成度当天按 12:01 查不到主时隙，次日恢复。
- 两次预留不在同一个事务里：两个时隙之间若有别的扣费把余额扣到不够，后执行的渠道仍可能单独因积分不足跳过。
- 设计与决定见 `.trellis/tasks/12-14-monitoring-round-1201/`。已验证：构建；隔离库上 080 执行、重放、回滚、再执行；定向测试（含新增 `AppPlanSqlTests.Round`）。本机部署见[本机状态核对](docx/local-state-verification.md)「2026-12-14 10:29」。未验证：第一个真实 12:01 轮次（2026-12-15）、真实积分扣减与结算、其他环境。

## App 采集终端等待模式、轻心跳与失败重试预算（迁移 079；2026-12-12，源码、定向单测与隔离库 SQL 测试；全部默认关闭；本机 `jogeoai` 未执行 079，5260 API / Worker 未重建，未在真实终端验证）

新增 `POST internal/collector/app/tasks/wait`（候选等待，长轮询不占库连接、空队列零写入）与 `POST internal/collector/app/terminal/heartbeat`（终端轻心跳，返回 `runtime` 与 `resync`），由 `AppChannel:CandidateWait:Enabled` 控制（关闭时 404）；`AppChannel:RetryPolicy:Enabled` 控制 not_sent 重领间隔、绑定连续契约异常暂停 / 停止、任务契约预算（2026-12-15 起同一设备对同一任务一律 5 分钟后可重领、不限次数，`NotSentPerDevice` 已删除，见 App 渠道说明同日一节）；失败上报可带 `failureDetail` 与新码 `citation_incomplete` / `recording_failed`。发布顺序：先执行 079，再同时发布 API / Worker，最后升级采集端。配置、契约与已验证范围见 [App 渠道说明](docx/app-channel.md)「等待模式、终端轻心跳与重试预算」；后台尝试查询新增可空字段 `failureDetail`，前端类型未重新生成。

## 未分类引用来源每日识别与后台审核（迁移 078；2026-12-12，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 未执行 078，5260 API / Worker 未重建，未调用真实模型）

「引用来源」里字典（034 / 056 的 `citation_domain_types`）没有覆盖的域名一律显示「未分类」。新增 `CitationDomainClassificationWorker`：每天 `CitationDomains:Classifier:LocalTime`（默认 03:00，Asia/Shanghai；当天错过则启动后补跑）统计近 30 天全平台成功回答的引用域名（不含免费体检，因为访客可以要求删除），按引用域名汇总同一套全局规则（不看单个品牌的冻结主域）找出未分类且被 ≥2 个回答引用的域名，写入候选表 `citation_domain_candidates`；再按引用数从多到少（每天最多 200 个）读取首页（复用 `ArticleSourceReader` 的出站校验，先 https 后 http）与被引用文章标题，调用「功能模型 → 通用模型」的配置与模型给出类别、规则域名、置信度与理由。**Worker 只写候选表，不写字典**；系统管理员在后台 `api/v1/admin/citation-domain-candidates`（前端「来源域名审核」）通过后才写入字典（`source = 'daily_review'`），对所有团队生效（用户 2026-12-12 决定：先审核再生效）。

- 候选状态：待识别、待审核、无法识别（首页与被引用标题都拿不到、或模型输出无效，满 3 次）、已通过、已驳回（90 天内不再入队）、已被覆盖（审核通过的上级规则或字典另行补充让它有了类别）。命中 056 暂缓的「无类别字典行」的域名也会入队，通过时只补 `website_category`，不改规则域名、子域覆盖与站点粗类。
- 审核：规则域名必须是该域名本身或其上级域名（上级必须覆盖子域），不能是公共后缀；字典已有同名规则时 409，不覆盖已审核的规则。批量通过只能用模型建议，整批一个事务。每个写操作带 `expectedVersion` 并写审计（目标类型 `citation_domain`，078 加入白名单）。站点粗类审为媒体平台的会进入内容详情「推荐渠道」（既有口径）。
- 生效：新签发的引用分析快照立即使用新规则（字典摘要变化），旧快照翻页按既有规则返回 409 `SNAPSHOT_REFRESH_REQUIRED`；推荐渠道走 10 分钟字典缓存。
- 顺带修正：`ArticleSourceReader` 按响应头或 `<meta charset>` 解码，GB2312 / GBK 网页不再乱码（文章资料读取同样受益）。
- 回滚：`CitationDomains__Classifier__Enabled=false` 后重启 Worker 即停止识别；已写入字典的规则保留。表结构回滚见 `db/migrations/rollback/078_citation_domain_candidates_rollback.sql`（有 `daily_review` 规则或 `citation_domain` 审计时保留对应 CHECK）。
- 发布顺序：先执行 078（应用账号、utf8mb4），再**同时**发布 API 与 Worker，最后发布前端。未迁移时后台接口 503 `CITATION_DOMAIN_CANDIDATE_SCHEMA_NOT_MIGRATED`，Worker 记一条警告并跳过。
- 已验证：`dotnet build Jogeoai.slnx`；不连库的 `CitationDomainCandidateRulesTests`、`CitationDomainClassificationWorkerTests`、`AdminCitationDomainCandidatesApiTests`；隔离库 `jogeoai_citation_candidates_test`（临时容器，已执行 001–078，078 重放一次）上的 `CitationDomainCandidateSqlTests` 8 项，以及受影响的 `ArticleSource*`、`AdminAuditApiTests`、`CitationDomainProjectionTests`、`CitationDomainApiTests`、`RecommendedChannelTests`；在本机库上只读核对了全平台引用计数查询（约 9.2 万条引用事件，约 250 ms）与标题查询走 `(release_id, domain)` 索引。**未验证**：真实模型调用与真实首页抓取、Worker 实际定时运行、真实后台页面。Trellis 任务 `12-12-citation-domain-daily-classify`。

## 公开行业品牌榜（迁移 076；2026-12-12，源码、定向单测与隔离库 SQL 测试；本机 `jogeoai` 已执行 076 并同时重建 API / Worker，真实采集、计算、发布与下线一期已验收；其他环境未部署）

免登录的 `/rankings`（后端输出 HTML）：内部榜单租户每周经国内 API 渠道的 6 个平台采集一组中立问题，按榜单自己的品牌名单、别名与排除词计算提及次数、提及率、平均提及排名，每期由系统管理员在后台 `api/v1/admin/public-rankings`（前端「榜单管理」）确认后发布，可以下线。公开页面只读已发布快照，按 IP 限流，进 sitemap。不读任何客户租户的数据。首份问题集与品牌名单已于 2026-12-12 审定并录入本机，页面文案待法务审阅。发布顺序：先执行 076，再同时发布 API / Worker（`PublicRanking__Worker__Enabled=true`），网关转发 `/rankings`，配置申诉邮箱，最后发布前端。配置、回滚与未验证项见[公开行业品牌榜说明](docx/public-geo-brand-ranking.md)，需求见 [PRD](docx/public-geo-brand-ranking-prd.md)。

## 系统管理员跨租户只读视角（迁移 077；2026-12-12，后端源码、定向单测与隔离库 SQL 测试，前端源码、定向测试与内存夹具走查；本机 `jogeoai` 已执行 077、5260 已重建，在一个真实租户上走查了进入、逐页查看、退出与审计；真实后端上的写请求拒绝、多标签页与网关透传未核对；未发布）

系统管理员不加入客户团队，就能按 viewer 口径读取任意租户的监控、分析和配置：

- `POST /api/v1/admin/view-sessions`（`{ tenantId, siteId?, reason }`，原因必填）创建或续期一条固定 60 分钟的视图会话；`POST /api/v1/admin/view-sessions/{viewSessionId}/end` 结束自己的会话。仅系统管理员可用，带不带只读头结果相同。
- 之后给租户侧的放行接口带 `X-Admin-View-Tenant-Id: <租户 ID>`（不能同时带 `X-Tenant-Id`）。放行清单 57 个 GET（品牌与配置、监控、分析（含 2026-12-12 补登记的 `analytics/prompt-matrix`）、`auth/me`），逐个用 `[AdminViewReadable]` 登记，由测试对账；写请求一律 403 `ADMIN_VIEW_READ_ONLY`，未登记的接口 403 `ADMIN_VIEW_NOT_AVAILABLE`。文章、知识库、内容图片、积分不在一期范围内。
- 三层只读护栏：授权阶段拒绝写方法和未登记接口；成员关系与角色统一经 `TenantContextResolver` 取得，只读视角角色恒为 viewer；`prompt-monitoring` 在只读视角下不对账。进入、续期、主动结束写后台审计（`impersonation.view_start` / `impersonation.view_end`，续期带 `renewedFrom`）。

发布：用应用账号以 utf8mb4 执行 077，再发布 API；Worker 不受影响。发布前核对网关透传 `X-Admin-View-Tenant-Id`，再重新生成前端类型并发布前端。未迁移时两个接口和到达读库一步的带头请求返回 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED`，不带这个请求头的请求不受影响。

现状：构建通过；隔离库 `jogeoai_admin_view_test` 上 077 执行、重放、回滚、再执行通过；合并定向测试组 742 项通过、1 项与本任务无关的已知失败（`TenantFreezeEndpointTests.ExemptWriteEndpointsMatchTheReviewedList`，别的会话新增的豁免未登记）、2 项缺公开榜单 SQL 连接而跳过；独立安全检查没有发现越权或业务写入。放行清单的写入核对：补充的 5 个接口逐个读到 SQL，其余 51 个按方法名脚本检索，不是编译器级调用图。本机运行态（2026-12-12）：公开品牌榜会话经用户逐项同意，在开发库 `jogeoai` 用应用账号、utf8mb4 执行了 076 和 077（075、078 未执行），15:37:40 同时重建 API / Worker，健康检查 200，OpenAPI 303 个路径。之后经用户同意从后台租户详情进入 ulinktek 走查（3001 → 5260，管理员会话）：11 个页面共 65 个请求全部 200，全部只带 `X-Admin-View-Tenant-Id`、没有 `X-Tenant-Id`；`prompt-monitoring` 只有 GET；带只读头请求 `/credits` 与 `/admin/monitoring/overview` 得 403 `ADMIN_VIEW_NOT_AVAILABLE`，带不存在的租户 ID 得 404 `TENANT_NOT_FOUND`（同时证明本机 vite 代理透传请求头）；退出后审计有 `impersonation.view_start`（含原因）与 `impersonation.view_end`；走查前后该租户的轮次、检测、时隙、计划、积分账本与预占的计数和最大时间完全相同。没有验证：真实后端上带只读头的写请求（自动审批拒绝对真实租户发 POST，只有隔离库与进程内测试证据），没有逐个请求 57 个放行接口，未登录调用两个新接口的 401、续期与到期没有在真实运行态核对，服务器网关透传未核对，性能未核对，未发布。接口、判定表、放行清单、已知限制与回滚见 [跨租户只读视角说明](docx/admin-cross-tenant-view.md)。

前端（`Jogeoai.web`，Trellis `12-12-admin-view-frontend`，2026-12-12 源码完成）：后台租户详情抽屉和品牌目录行有「只读查看」，填写原因后创建会话，在新标签页以 viewer 口径打开租户侧页面；只读状态只存在该标签页的 sessionStorage，业务请求只带 `X-Admin-View-Tenant-Id`；顶栏下方有不可关闭的只读横幅（剩余时间、退出）；文章、知识库、引导和后台页面隐藏并拦截；到期弹「续期 / 退出」；审计日志页 `impersonation` 显示「只读视角」。提问页的可写判断同时收紧，真实 viewer 成员也不能再点 7 类写入口，监控状态只用 GET 读取。已验证：15 个定向测试文件 353 条、`npm run build`、内存夹具走查 20 项（含夹具上 vite 代理透传请求头）。接口类型已于 2026-12-12 按本机 5260 的 OpenAPI 重新生成并改为引用生成类型。2026-12-12 在 3001 连真实后端走查了从租户详情进入、横幅、11 个页面、清单外读取被拒、退出与审计（见上一段）。没有验证：普通浏览器里的多标签页行为、到期后退出与复制标签页未走查，从品牌目录进入时是否选中目标品牌未在真实后端核对。前端说明见 `Jogeoai.web` README「当前功能入口」，前端部分的现状见 [跨租户只读视角说明](docx/admin-cross-tenant-view.md)「前端」。

## 后台任务监控：全平台任务大盘与计划时隙（无迁移；2026-12-12，源码、定向单测与隔离库 SQL 测试；本机 5260 已重建，管理员会话下真实接口与任务大盘页面核对过一次；执行计划与生产量级性能未核对；未发布）

> 已由「国内平台主备渠道」取代（未发布）：概览先按平台、再按渠道分组，轮次可按平台、渠道、备用补采筛选，计划类型增加国内平台计划，「正常跳过」增加 `PLAN_RETIRED`。

系统管理员不进入租户就能看全平台的采集情况。新增 4 个只读接口，仅系统管理员可用，不写审计：

- `GET /api/v1/admin/monitoring/overview`：实时的排队中、执行中、分析中，进行中的轮次与租户；`today` / `24h` / `7d` 窗口的已完成、失败、未采集、成功率和失败原因 Top 10。两部分都按 Provider × 模型分组，带 api / app / web 渠道标签。`part=live` 只返回实时部分。
- `GET /api/v1/admin/monitoring/runs`：轮次列表，按状态、租户、品牌、Provider、失败率、卡住时长、时间范围筛选。
- `GET /api/v1/admin/monitoring/schedule-slots`：某一天（北京时间）的计划时隙，9 种执行结果，带当天全量汇总（计划类型 × 执行结果、跳过原因分布、异常租户、逾期计划数）。
- `GET /api/v1/admin/monitoring/overdue-schedules`：逾期 15 分钟以上仍未生成时隙的计划。

口径与品牌目录的「今日检测数」、租户侧「任务透视」相同，但不套用模型显示开关和渠道开关；系统租户默认不计入。跳过原因不在「正常跳过」名单（4 个码，唯一出处 `AdminMonitoringRules.NormalSkipCodes`）里的时隙算异常。

发布：**没有数据库迁移**；先 API，再前端，Worker 不需要发布。执行计划核对按用户决定延后到发布前，超过阈值再单独出索引迁移。

现状：构建通过；隔离库 `jogeoai_admin_monitoring_test` 上定向测试 196 项全部通过、无跳过；前端 `Jogeoai.web` 的「任务监控」页（`/admin/monitoring`）vitest 27 项与 `npm run build` 通过，内存夹具走查通过；接口响应类型已于 2026-12-12 按本机 5260 的 OpenAPI 重新生成并改为生成类型的别名。本机运行态（2026-12-12，5260 于 15:37:40 用当前完整源码重建，3001 预览连 5260，管理员会话）：概览 `today` 约 10 ms、`7d` 约 6 ms、轮次 9 ms、时隙 9 ms，都是 200；不含系统租户时概览的已完成 37 / 失败 12 / 未采集 72 / 排队 82 / 执行中 0 与品牌目录（剔除 3 个系统租户）逐项相等；打开系统租户开关后出现公开榜单系统租户的 API 轮次；「任务大盘」页签的状态条、此刻、时间窗口与分组、失败原因正常渲染；逾期计划 0 条。没有验证：未登录 401 与非管理员 403 的真实请求，轮次、时隙两个页签的渲染与筛选，执行计划与生产量级耗时（本机数据量小，耗时不能外推）。接口、口径、执行结果判定表、名单理由、缓存与已知限制见 [后台任务监控说明](docx/admin-monitoring-overview.md)。

## 后台租户与全局品牌目录管理（无迁移；2026-12-11，源码、定向单测与隔离库 SQL 测试；本机 5260 的 API / Worker 已同时重建，核对了健康检查、OpenAPI、未登录 401、管理员会话下的三个只读接口，并在一个真实团队上做过一次冻结再恢复；成员调整未在真实接口上执行；前端页面已实现，成员操作未连真实后端）

系统管理员可以在后台查找租户和品牌，并冻结 / 恢复租户、调整租户成员。新增 6 个接口，全部仅系统管理员可用：

- `GET /api/v1/admin/tenants`：租户分页列表。可按名称、租户 ID、成员邮箱、状态、生效套餐、到期情况、是否开放 App 渠道筛选；每行带所有者、套餐与到期状态、积分、品牌 / 提问 / 成员的用量与上限、近 7 天检测数。
- `GET /api/v1/admin/tenants/{tenantId}`：租户详情，包括成员、订阅与配额、积分、旗下品牌、已开启的特性；冻结中的租户带冻结时间、原因和操作人。
- `PUT /api/v1/admin/tenants/{tenantId}/status`：冻结 / 恢复租户。
- `PATCH /api/v1/admin/tenants/{tenantId}/members/{userId}`：改成员角色，或停用 / 恢复成员。
- `POST /api/v1/admin/tenants/{tenantId}/members`：把已有注册用户加入租户。
- `GET /api/v1/admin/sites`：全局品牌目录。每行带所属租户、每日监控状态、今日检测数（北京时间自然日，5 个数字）、最近采集时间和近 24 小时失败标记。

冻结是只读冻结：
- 成员照常登录和查看，会话里的成员关系带 `tenantStatus=frozen`。
- 租户侧写接口统一返回 403 `TENANT_FROZEN`，MCP 令牌被拒。拦截挂在默认会话策略上，新增的租户侧写接口默认被覆盖；豁免清单由 `TenantFreezeEndpointTests` 逐条对账。
- 冻结期间到期的自动监控时隙记为 `skipped`（说明码 `TENANT_FROZEN`），计划保持启用；在途任务照常跑完并结算。
- 恢复后从下一个到期时隙继续，不自动补采。

成员操作保护最后一个所有者和用户最后一条可用的成员关系；停用成员时同事务吊销其在该租户创建的 MCP 令牌，恢复后不还原。三个写接口写入后台审计（目标类型 `tenant`，6 个 `tenant.*` 动作码）。

发布：**没有数据库迁移**。API 与 Worker 必须**同时**发布，两者都发布完成之前不要冻结任何租户：旧 Worker 会把冻结租户的到期计划永久停用，旧 API 会让其成员无法登录。回退代码之前先把所有冻结的租户恢复。审计表（072）缺失时写操作照常并记警告，详情没有冻结信息。

现状：前端页面（`Jogeoai.web` 的 `/admin/tenants`、`/admin/sites` 和租户侧「团队已冻结」横幅）已实现；真实后端上核对过两个列表页和租户详情抽屉的只读显示、通过页面完成的一次冻结与恢复、租户侧的冻结横幅，成员操作只有前端测试与夹具预览。本机 2026-12-11 15:53 已用新代码同时重建 5260 的 API / Worker，核对了健康检查、OpenAPI 与未登录 401；17:52 用系统管理员会话核对了租户列表、租户详情、品牌目录三个只读接口（6 个租户、9 个品牌，耗时都在 60 毫秒以内，数据量大时没有测）；18:11–18:15 经用户同意在一个真实团队上做了一次冻结再恢复：冻结期间租户侧写请求返回 403 `TENANT_FROZEN`、读取照常，恢复后状态还原，采集计划没有变化，留下 `tenant.freeze` / `tenant.unfreeze` 两条审计。成员调整只有隔离库测试；冻结期间的时隙跳过仍只有隔离库测试（窗口内没有到期的时隙）；非管理员的 403 没有在真实接口上核对。已确认的口径：频率低于每天的 App 目标，到期时隙在冻结期被跳过的，恢复后最多采集一次当前周期（2026-12-11 确认，AC13 已按此改写）。接口、规则、豁免清单与已知限制见 [后台租户与品牌目录说明](docx/admin-tenant-directory.md)。

## 后台用户管理（迁移 073；2026-12-10，源码、定向单测与隔离库 SQL 测试；2026-12-11 本机已执行 073 并重建 API，核对了只读接口，并在用户指定账号上真实跑通一次重置邮件到改密；其余写操作未在本机验证）

系统管理员可以在 `/api/v1/admin/users` 下查询用户列表与详情、禁用 / 启用账号（禁用时同事务吊销全部会话、该用户创建的 MCP 令牌和未使用的重置链接）、踢下线、解除登录锁定、触发邮件一次性重置链接、授予 / 撤销系统管理员。任何时刻至少保留一个启用状态的系统管理员，并发下同样成立。用户通过免登录的 `POST /api/v1/auth/password-reset/confirm` 设置新密码。全部写操作写入后台审计（目标类型 `user`）。

发布：用应用账号以 utf8mb4 执行 073，配置 `PASSWORD_RESET_SITE_URL`（`Auth__PasswordReset__SiteUrl`，没有默认值），再发布 API；Worker 不受影响。未迁移时只有两个重置接口返回 503。前端 `Jogeoai.web` 的 `/admin/users` 和 `/reset-password` 已于 2026-12-11 实现，经夹具核对；真实环境只核对了只读接口和一次重置邮件端到端（未用新密码重新登录）。接口、规则与回滚见 [后台用户管理说明](docx/admin-user-management.md)。2026-12-15 起用户也可以自助申请重置邮件和修改密码，见上文「自助找回密码与修改密码」。

## 后台审计日志（迁移 072；2026-12-10，隔离库 SQL 测试；本机已执行 072 并重建 API，卡密批次与作废两条真实留痕已核对）

系统管理员的 7 个后台写操作在同一业务事务内追加到 `admin_audit_events`：卡密批次、作废卡密、指派订阅、修改套餐、发积分、模型显示开关、采集渠道开关。查询接口为 `GET /api/v1/admin/audit-logs`，可按操作人、动作码、租户、目标、时间区间筛选，按写入顺序倒序游标分页。before/after 只记白名单字段，不记卡密明文、末 4 位或任何凭据；幂等重放和无变化的提交不记录。除指派订阅和发积分外，其余 5 个接口新增可选 `reason`（最多 500 字符）。

发布：用应用账号以 utf8mb4 执行 072，再发布 API；Worker 随下次发布带上依赖注册。未迁移时写操作照常成功并记警告，查询返回 503 `ADMIN_AUDIT_SCHEMA_NOT_MIGRATED`。动作码表、字段与回滚见 [后台审计日志说明](docx/admin-audit-log.md)。

## 后台系统告警（迁移 095；2026-12-24，源码、隔离库与临时进程验证；未在本机业务库执行，未发布）

接口 5xx、报表接口拒绝前端请求（400）和回答分析重试耗尽，合并同类后显示在后台 `/admin/alerts`，不再提示普通用户；侧栏与「后台管理」入口显示未处理条数。系统管理员可以标记已处理或重新打开，写后台审计；处理后再次发生自动变回未处理。

发布：先执行 095（应用账号、utf8mb4，依赖 072），再发布 API / Worker，最后发布前端。当前源码同时含未发布的国内平台主备渠道，须按它的顺序发布。未迁移时管理接口返回 503 `SYSTEM_ALERT_SCHEMA_NOT_MIGRATED`，其他功能不变。判定规则、字段与回滚见 [后台系统告警说明](docx/admin-system-alerts.md)。

## API 提速、内存与代码压缩（2026-12-07，源码与本机实测；本机 5260 的 API 容器已于 20:23 重建为新代码，Worker 未重建）

Trellis `12-07-api-slim-perf`。公开契约不变：改动前后的 `/swagger/v1/swagger.json` 与 `/openapi/v1.json` 逐项相同，没有数据库迁移。

- **会话校验**：一次往返读取会话与成员关系（原来查库 3 次）。`last_seen_at` 距上次写入不足 60 秒且不续期时不再写库，因此精度为 1 分钟。撤销、过期、停用和滑动续期规则不变。
- **列表查询**：提问词列表按整页批量读取标签与自定义目标范围；品牌列表复用同一连接。
- **内存**：API 改用 Workstation GC。设置 `DOTNET_gcServer=1` 可切回，见 [部署说明 2.7](docx/deployment.md)。
- **代码量**：`src/Jogeoai.Api` 从 12,035 行减到 9,905 行（−17.7%），XML 注释未删。
  - 命名空间集中在 `GlobalUsings.cs`。
  - 控制器共用 `Controllers/JogeoaiController.cs` 的 `Error` / `Execute` / `Query` / `Found`。
  - 业务异常统一由 `StoreErrorResponse.Body` 生成。因此套餐上限、研究任务进行中、体检输入错误这三类错误，在原来省略 `details` 的接口上现在也带 `details`，这是唯一的响应差异。
  - 采集节点接口（`/internal/collector/*`）的错误体保持原样，不带 `details`。
- **实测**（并发 8，带会话）：
  - `sites` 15.1 → 5.5 ms，`auth/me` 11.5 → 2.2 ms，`prompts` 27.8 → 8.0 ms。
  - 压测后内存 约 758 MB → 约 205 MB。
  - 方法、并发 32 结果、全量 GET 比对与未覆盖项见 [实测报告](tests/perf/api-slim-perf-20261207.md)。

## 采集端提速、降内存与代码压缩（2026-12-07，工作区源码与沙箱实测；未提交、未部署，真机与真实站点未验证）

需求与用户决定见[采集端瘦身提速 PRD](docx/collector-slim-perf-prd.md)，数字与方法见[实测报告](tests/perf/collector-slim-perf-20261207.md)。范围是 `collector/apps/collector`，与 API 的协议、账本格式、环境变量都没有变。已有的 1,151 项单元测试全部通过且未被修改，新增 23 项。

- **内存**：`session-profile.ts` 改为打开浏览器时才加载 Playwright。App 渠道命令（`app-collect.ts`）启动后 199.9 → 121.6 MB，账号池监督进程 189.8 → 104.4 MB，启动耗时减半。
- **安卓网页节点**：这一轮对安卓网页节点的启动方式与节奏调整已随 2026-12-11 安卓网页采集下线一并移除。
- **桌面网页**：互不依赖的页面读取同时发出，合成页面上一次带 30 个引用的采集快 22%–41%。
- **没有动的部分**：模型生成时间、回答稳定窗口、平台间隔和 API 一侧每台虚机 100 秒的冷却都没有改，单条任务从发题到拿到回答的耗时预计没有明显变化。
- **代码量**：目标未达成，已决定不再继续。源码 16,841 → 16,906 行（+0.39%）。采集端重复度只有 1.5%–2.5%，也没有死代码。

## 安卓网页采集下线（2026-12-11 源码与沙箱、夹具验证；2026-12-12 本机已重建 API / Worker；其他环境未部署）

需求、修正与发布顺序见[下线 PRD](docx/remove-android-web-collection-prd.md) 与[审计意见](docx/remove-android-web-collection-prd-audit.md)。后端与采集端的改动已在公开仓库（提交 `edf2c5f`），同日合并进本机工作区；管理前端 `Jogeoai.web` 已在源码中同步，见下方「前端」。本机已于 2026-12-12 00:27 核对无在途安卓任务后同时重建 API / Worker，见下方「本机重建」；其他环境还没有执行下面的发布顺序。

- **已删除**：API 的 `/internal/collector/android-web/*`、`/api/v1/admin/web-collection/*`、`/api/v1/sites/{siteId}/web-collection/*` 全部安卓网页接口；Worker 的自动验证题（`AndroidWebVerificationWorker`）与 `AppDeadlineWorker` 里的安卓截止扫描；App 告警与每日汇报里的 `androidWebAlerts`；配置节 `AndroidWeb`（留在配置里也不再读取）；采集端 `collector:android-web:*` 命令、`android-web/` 目录与跨系统前台锁脚本；`scripts/submit-android-web-run.ps1`。
- **建单**：`POST /api/v1/visibility-runs` 仍接受 `requiredWebExecutor` 字段，但任何值都返回 400 `INVALID_WEB_EXECUTOR`，不会被当成桌面网页单。
- **保留**：066 / 067 / 070 / 071 的表与历史数据不回滚；历史安卓运行的回答、引用、来源读取状态和执行进度照常可读（不再计算排队等待原因）；`GET /api/v1/sites/{siteId}/visibility-runs?requiredWebExecutor=android_browser` 仍可筛出历史安卓运行；验证租户 `e01a0710-0000-4000-8000-000000000071` 继续被分析入队、全渠道统计和文章监控排除；桌面入口继续用 `AndroidRunTask` 排除历史安卓任务。
- **074 绑定简化**：2026-12-11 本地完成、尚未公开的批量处理（`POST /api/v1/admin/web-collection/bindings/batch`）、平台暂停（`PUT /api/v1/admin/web-collection/platforms/{platform}/paused`）、绑定归类与心跳 `undeclaredSites` 随安卓网页采集一并删除。迁移 074 的脚本与已执行库里的结构（熔断表 `pause_source`、审计目标类型 `collector`）保留，不回滚；需求留档见绑定简化 PRD（文档已于 2026-12-19 删除，见 git 历史）。
- **App 领题**：同一模拟器的设备行锁（`collector_app_devices … FOR UPDATE`）保留，前提从「067 已安装」改为「053 已安装」（原来加锁的库现在仍加锁），只去掉了对浏览器占用的检查。
- **采集参数**：`PUT /api/v1/admin/collector-runtime-settings` 的 `webProbeIntervalSeconds` 改为可省略，省略时保留库内原值；读取接口、068 表和下发给采集端的 `runtime` 形状不变，网页探测间隔不再参与任何判定。
- **发布顺序**：先停所有宿主机的 `collector:android-web:serve` 进程和计划任务；旧版 Worker 设置 `AndroidWeb:Verification:Enabled=false` 并重启，不再手动发起安卓建单，等旧版 Worker 把在途安卓任务收尾（最多约 45 分钟）；用下线 PRD 第 4 节的只读查询确认没有在途任务后，**同时**发布 API 与 Worker，最后发布前端。新版代码没有任何路径能收尾残留的安卓任务，这一步不能跳过。
- **验证范围**：`dotnet build Jogeoai.slnx` 0 错误；定向测试 219 项通过、48 项需隔离 MySQL 而跳过（含 App 领题与采集参数的 SQL 用例）。采集端 `tsc`、`eslint`、构建通过，单元测试 1232 项中 1231 项通过；未通过的 `tests/perf/app-read-budget.test.ts` 由工作区里此前未提交的 `app-channel/` 改动引起，与本次无关。真实 API、Worker、宿主机未验证。
- **本机合并后的验证**（2026-12-11，合并了本机未公开的 072 / 073 / 租户目录改动之后）：`dotnet build Jogeoai.slnx` 0 错误。定向测试两组：第一组（建单权限、采集参数、App 领题 / 告警 / 汇报 / 截止、租户冻结、审计等）265 项通过、73 项需隔离 MySQL 而跳过；第二组（后台接口、接口文档、鉴权等）334 项通过、81 项跳过、1 项失败——`TeamApiDocumentationTests.TeamAndUsageRoutesAreDocumentedInChineseWithNewSchemas` 仍按 4 个用量分类断言，而代码已有 `article_refine`，合并前的公开版本就是如此，与下线无关，未处理。采集端 `tsc` 通过，受影响文件 `eslint` 通过，App 渠道 / 网页适配器 / 心跳 / 性能测试 28 个文件 682 项通过。用新构建在 5280 端口临时启动 API：`/health/live` 200，OpenAPI 272 个路径，没有安卓网页路径和 `AndroidWeb` 结构，核对后已停止。SQL 用例、真实 Worker、宿主机未验证。
- **本机重建**（2026-12-12，经用户确认）：重建前只读核对，本机 `jogeoai` 库里没有任何 `android_browser` 任务（含历史），安卓网页的绑定、账号、尝试、路由四张表都是 0 行，本机没有安卓网页节点进程，旧 Worker 自启动以来没有安卓相关日志，所以没有需要等待排空的任务；也没有 `leased` / `collecting` 任务和冻结的租户。00:27 用 `docker compose … up -d --build api worker` 同时重建并重启两个容器，改动前的镜像另打标签 `pre-androidweb-removal-20261212`。核对：`/health/live`、`/health/ready` 均 200；`/openapi/v1.json` 272 个路径，没有安卓网页路径和 `AndroidWeb` 结构；原 `/internal/collector/android-web/*`、`/api/v1/admin/web-collection/*`、`/api/v1/sites/{siteId}/web-collection/*` 抽查 5 个均为 404；未登录请求采集参数、终端列表、租户列表、品牌列表均为 401；两个容器启动后的日志没有 `fail` / `crit` / 异常，也没有安卓相关行，Worker 每 30 秒的心跳日志正常。没有核对：管理员会话下的设备管理页与采集参数保存、真实 App 终端的心跳与领题、历史回答与统计页面。详见[本机状态核对](docx/local-state-verification.md)。
- **前端**（`Jogeoai.web`，2026-12-11 源码已同步，未发布）：删除设备管理页「网页采集」页签及其组件；「采集参数」只保留心跳间隔，保存时不再提交 `webProbeIntervalSeconds`；删除提问管理页「发起网页采集」与 `web-collection/availability` 预检；`/prompts/web-runs` 列表和运行详情页连同入口、路由一并删除（用户 2026-12-11 的决定，与下线 PRD 3.5 的「保留只读展示」不同），回答详情里历史安卓样本的「网页 · 安卓浏览器」标记和「来源读取」状态保留；审计日志页去掉 `web_binding.*`、`web_platform.*` 的动作名；类型按新构建的 OpenAPI 重新生成。验证：`vue-tsc -b`、`npm run build` 通过，全量 `vitest` 69 个文件 1265 项通过；在夹具预览（3024 / 5294，`jogeoai-web-fixture-devices`）走查了设备页两个页签、只含心跳的采集参数保存（请求体只有 `heartbeatIntervalSeconds` 与 `expectedUpdatedAt`）、提问页无网页采集入口、`/prompts/web-runs` 为 404、回答详情的安卓样本标记。没有连新版真实 API 验证。

## App、API 与网页全渠道统计（2026-12-03）

> 已由「国内平台主备渠道」取代（未发布）：客户报表与 MCP 固定合并全部渠道，忽略 `collectionScope`，不再返回渠道。064 历史补算命令不变。

新版 Web 显式传 `collectionScope=all|app|api|web`，默认合并原生 App、模型接口与网页采集；Cloro 的桌面和安卓移动网页都算 `web`。在授权品牌范围内，已采回答在模型停用、渠道关闭或 App 名单改变后仍计入所选渠道的历史报表。旧客户端省略参数时沿用各接口原有范围。可核实的无链接材料计入来源覆盖，有 URL 的引用才进入链接排行。搜索词同时展示观察结果和读取状态。只读 MCP 的 `get_collection_analytics` 按令牌授权读取同一快照，旧工具保留各自原有口径。

只读 `audit` 可在未执行 064 的目标库盘点既有事实；`repair`、`status`、`unrecoverable` 和 `publish` 依赖 064 的批次表。发布顺序为 064 → 同时发布 API 与 Worker → 升级采集节点 → 发布试点 Web。先发 Web 时，旧 API 在部分入口返回 400，团队概览与内容引用则会忽略渠道参数。2026-12-03 本机执行 064 并重启 API / Worker，随后用 `status` 查询不存在的批次，返回 `HISTORY_BATCH_NOT_FOUND`；当次未执行补算，生产未执行 064。盘点、补算、核销命令与兼容范围见[全渠道统计与历史补算](docx/all-channel-analytics.md)。

## Cloro 网页端与手机 App（安卓）（062 / 063）

Google AI Overview 和 AI Mode 支持在同一模型下分别配置桌面和移动网页，每条检测 10 积分。指标默认合并两种设备，后端接口仍可按设备筛选。系统管理员可单独关闭 Cloro 安卓。前端去除网页采集与精简筛选（2026-12-12，只在 `Jogeoai.web` 源码中实现，尚未发布）：报表只按全渠道口径、不发 `device`，监控配置与提问范围忽略安卓行，后台不再展示安卓开关；发布前必须先在旧版前端关闭「Cloro 手机 App（安卓）」，见[源需求](docx/frontend-remove-web-collection-filter-slim-prd.md)。2026-12-02 已完成隔离库迁移、计费与分析测试，以及前端构建和浏览器夹具验收。

部署顺序为备份并执行 062 → 同时发布 API 与 Worker → 发布新前端 → 经授权为两个引擎执行真实安卓冒烟 → 提前通知受影响团队检测数、积分和趋势口径变化 → 执行 063 自动启用 → 核对首个到期时隙。上线前应核对余额、每轮 20 目标 / 1000 检测上限和 Cloro 并发。2026-12-02 本机共享库已备份并执行 062，22:18 同时重启 API 与 Worker，目录读到两个安卓目标。12-03 核对 063 回填表仍不存在。两引擎的真实付费冒烟、上线通知、首个到期时隙与真实账单仍待核实。[设备说明与回滚](docx/cloro-device.md)

## 官网文章（迁移 061、065）

系统管理员通过 `/api/v1/admin/blog-articles` 和 `/api/v1/admin/blog-categories` 管理文章、分类及媒体。Markdown 正文支持带说明的插图、GIF、提示框、删除线、本站 MP4/WebM 与受控视频嵌入。后端直接输出文章和分类 HTML、RSS、Markdown、llms.txt 与 sitemap。首页继续使用 `GET /api/v1/public/blog-articles` 读取最近发布的文章。

先用应用账号和 utf8mb4 执行 061 和 065，再发布 API。仅有 061 时公开文章可读，后台返回 503 并提示缺少 065。nginx 需将 `/llms.txt` 和现有文章路径转发给 API，并为视频上传允许 101m 请求体。接口、语法、回滚与验证范围见[官网文章说明](docx/blog-articles.md)。

## 首页官网 AI 可读性诊断（无迁移）

访客只填官网地址，系统读取公开网页，1 到 2 分钟给出诊断：总体结论、优先提升的事项和参考写法，以及品牌识别、内容可引用性、权威与证据、客户问题覆盖、差异与时效、技术基础六个维度的结论和依据，不打分。内容由现有模型网关分析并逐句核对，有每日名额；不依赖采集设备和 AI 平台账号，结果不入库。它将取代下面的品牌体检成为首页入口。

`SiteCheck__Enabled` 默认关闭，只需发布 API，再发布前端。2026-12-28 前后端源码与测试完成，本机 5260 已打开，其他环境未发布。见[官网 AI 可读性诊断](docx/site-readability-check.md)。

### 官网诊断报告（迁移 097）

未登录只看总体结论、六维总览图和前 2 条做法，登录后看全部。报告放在「优化 → 报告管理」，有网页版和 PDF，每份只收一次 50 积分，首页带来的第一份网页版免费。先执行 097，再发布 API 和前端。本机 2026-12-28 已执行 097 并更新 5260，其他环境没有发布。规则、接口、回滚见[官网诊断报告](docx/site-reports.md)。

## 首页免费 AI 可见度体检（迁移 059、096）

访客不用登录，填写品牌、核心品类、一个竞品和收件邮箱，系统向豆包、DeepSeek、腾讯元宝各问 3 题，完成后把摘要版报告以 PDF 发到邮箱；登录后可看全文与引用链接。配置、部署、回滚和验证边界见[免费体检说明](docx/free-visibility-check.md)。

**第一批改版**（Trellis `12-25-homepage-lead-check-p1-api`、`-p1-frontend`，2026-12-26）：后端与前端源码完成，隔离库测试和前端夹具走查通过；096 没有在任何运行库执行，5260 未重建，未发布。与 2026-12-01 的旧版相比：

- 平台从最多 6 个改为固定 3 个，每份 9 条；不可用的不参与，也不用别的平台顶替。
- 邮箱必填，每个邮箱每天 1 份。后台服务推进没有人打开的体检，出报告后发邮件；一条回答都没有时如实说明，不附 PDF。
- 提交时可做人机验证（阿里云验证码 2.0，默认关闭）。没有用真实密钥联调过。
- 体检不再插队，与客户品牌按同一规则排队。
- 报告增加由模型整理的「解读」：AI 怎么说你、买家看重什么、接下来先做什么。原话由程序逐字核对，条数由程序计算；没有写成时报告照发。
- 记录报告第一次被打开的时间；`scripts/free-check-funnel.sql` 输出转化统计，`scripts/free-check-contacts.sql` 列出愿意被联系的邮箱。
- 访客要求删除时，执行 `scripts/free-check-delete.sh`，按报告链接删除一份体检。
- 引导新增首轮采集预估和频率选择，见[注册引导说明](docx/registration-onboarding.md)「首轮采集确认」。

本机 `jogeoai` 已于 2026-12-01 执行 059 并启用旧版入口，至今没有升级。

## 文章写作模型列表与自动回退（2026-12-01，源码、定向单测与隔离库 SQL 测试；本机库已执行 058，5260 API 与 Worker 已于 16:51（北京时间）重启为新构建）

Trellis `12-01-article-model-fallback`。文章写作用的模型改由系统管理员在后台「模型配置 → 文章写作模型」维护，最多 10 个，按优先级（数字小者先）调用，失败自动改用下一个。

- **使用范围**：阶段 6 写作（含旧向导）、阶段 3 结构提取、编辑器智能微调。阶段 4 联网搜索不在列表内，仍用 `research_provider_settings` 的 `deepseek-article` 行（后台卡片改名「文章联网搜索」，模型固定 `deepseek-flash`）。
- **回退规则**：接口错误、网络、该模型超时、修复重试后仍未通过校验都换下一个模型；输入 / 快照 / 知识依据 / 租约类错误不回退。全部模型失败时，只要有一个是临时性错误（网络、超时、408/429/5xx）任务按原规则重跑，否则直接失败并释放积分（不再因长度不合格整体重跑 3 次）。智能微调所有模型共享 120 秒预算。
- **请求**：只支持 OpenAI 兼容 `/chat/completions`；`model` 取配置，`thinking: disabled` 仅在模型开启「关闭思考」时发送。生成版本与微调记录的 provider 记为 `article-model`，model 为实际成功的模型。
- **接口**：`GET|POST /api/v1/admin/article-models`、`PUT|DELETE /api/v1/admin/article-models/{id}`，仅系统管理员。新错误码 `INVALID_ARTICLE_MODEL`、`ARTICLE_MODEL_NOT_FOUND`、`ARTICLE_MODEL_NAME_EXISTS`、`ARTICLE_MODEL_LIMIT_REACHED`、`ARTICLE_MODEL_SCHEMA_NOT_MIGRATED`。
- **迁移 058**（`db/migrations/058_article_model_settings.sql`，回滚在 `rollback/`，应用账号 + utf8mb4）：新表 `article_model_settings`；表为空时把 `deepseek-article` 行复制为「DeepSeek（默认）」（`deepseek-flash`、关闭思考、沿用 Key 与超时）。未执行时运行侧退回 `deepseek-article` 单一配置（行为同旧版），只有管理接口 503。
- **部署顺序**：先执行 058 → **同时**发布 API 与 Worker → 发布前端。
- **本机状态（2026-12-01）**：
  - 隔离库 `jogeoai_article_model_test_20261201` 已执行 001–058，`ArticleModelStoreSqlTests` 5/5 通过（含 12 并发新增不超 10 条）；该库与其授权已于当日经用户同意删除。
  - 共享库 `jogeoai` 已以应用账号执行 058，种子行为「DeepSeek（默认）」/ `deepseek-flash` / 优先级 10 / 关闭思考 / 600 秒 / Key `****00d1`。
  - 5260 API 已重启为新构建（Claude 终端 c1），`/health/ready` 200，管理接口未登录返回 401。完整 Worker 已于 16:51 在 Claude 终端 c2 重启为新构建（重启前确认无进行中的文章 / Provider / 微调任务）。
- **未验证**：真实回退链路（需付费调用）、管理员会话下的接口写入（只有进程内与 SQL 测试）、前端真实 API 页面（只做了夹具预览）。

## 采集完整性

批量新增提问时，全选当前可选平台会保存为「全部平台」，以后新启用的平台从下一次符合频率的时隙起参与采集。部分选择保存为自定义范围。同一 Provider、引擎和设备的目标键一对一更换时，品牌目标保存事务会同步迁移自定义范围。无法唯一配对的旧键保留，日志记录对应平台。

每日时隙和新增提问、平台的立即采集按可用目标建 Run，只为实际检测预留积分。未配置的国内 Provider 会列入剔除说明；其他 Provider 仍可采集。首次建计划保存完整的监控选择，首轮只提交目录中可用的目标。首轮剔除的目标当天不会自动补采。

Worker 每轮最多从最早的 100 个待处理时隙中尝试 20 个。单个时隙反复失败会退避，最长 10 分钟；生成新时隙失败时仍处理已有时隙。按时隙、品牌、计划名和原因码查询日志。异常跳过记 Warning，未到期、当天已采集等正常跳过记 Information。部分完成的时隙在备注中记录剔除的目标数、提问数和检测数。

此次无需新增迁移。停旧 Worker 后同批发布 API 与 Worker，观察一个 09:01 主时隙，再审计存量提问。Worker 审计输出 JSONL，含提问摘要，须在受控位置保存，核对目标库、清单及每轮新增检测数。确认后用同一份文件执行转换。命令、判断依据与操作顺序见[提问管理说明](docx/question-management.md#存量自定义范围审计与修复)。

### 复核与一键补采（2026-12-07，源码、定向单测与隔离库 SQL 测试；本机 API / Worker 未重启，真实时隙与真实设备未验证）

> 已由「国内平台主备渠道」取代（未发布）：完成度与补采按平台返回一组结果，国内一个周期只补一份。见[品牌监控配置](docx/brand-monitoring-config.md) §10。

- `GET /api/v1/sites/{siteId}/collection-coverage`：当前周期应采、已采、进行中、失败、未生成、未到采集时间的组合数，以及缺失的「提问 × 目标」和原因码。API 渠道按主计划时区的今天计算，App 渠道按各平台当前频率的周期计算。应采按当前配置重算。所有成员可读，查看者看不到补采预计积分。
- `POST /api/v1/sites/{siteId}/collection-runs`：必须带 `Idempotency-Key`（8–191 字符）。补采两个渠道的失败和未生成组合，未到采集时间的组合不补。查看者返回 403，业务结果一律 200，各渠道单独给出原因码。
  - API 渠道：建一轮按每日监控计费的 Run，发起人与立即采集相同，之后的立即采集与补采按同日去重认它；只在当天主时隙已生成且没有未处理的主 / 凌晨时隙时提交（凌晨时隙本身不做逐组合去重）。主计划或凌晨计划有未处理时隙时，返回 `SCHEDULED_SLOT_PENDING`。补采不会自动开启监控。
  - App 渠道：插入一个带 `backfill` 标记的即时时隙。只重新排队本周期已记为未采集（积分已释放）或还没有任务的组合，不碰仍在排队的组合，跳过已暂停的平台（2026-12-17 起改为重新下发仍开着的任务、暂停平台照常排队，见下一小节）。补采任务的截止为本周期结束（下一个到期时隙），不会挡住当天随后的常规时隙。离周期结束很近时可能来不及采，到截止记为未采集、不扣费。
  - 同一个键对每个渠道最多建一轮 Run 或一个补采时隙，重复调用返回它们。服务端只保存键的摘要。
- 无迁移。**API 与 Worker 必须同版本发布，先停旧 Worker。** 旧 Worker 会把补采时隙当普通即时时隙处理，未采集的组合仍算已覆盖，最坏结果是跳过、不扣费。细节见[品牌监控配置](docx/brand-monitoring-config.md#10-复核与一键补采)与 [App 渠道说明](docx/app-channel.md)。

#### 2026-12-17：补采不受采集端状态影响 + 后台一键全局补采（源码与隔离库测试完成，未发布）

Trellis `12-17-backfill-today-regardless-collector`。用户 2026-12-17 决定：当前周期没有采到结果的组合，不管采集端是什么原因都能重新下发；不做租户侧补采按钮，改由系统管理员在后台一键全局补采。

- **判定口径不变（按周期）**：API 渠道 = 主计划时区的今天；App 渠道 = 平台当前频率的周期。3天1次 / 1周1次的平台本周期已采到就不补，本周期还没开始的平台不补。
- **App 渠道新口径**（品牌侧 `collection-runs`、按模型「补采今日」、全局补采共用 `AppMonitoringPlan.InsertBackfillSlotAsync`）：
  - 本周期还开着的任务（排队未领取、失败等待重试、被重试预算暂停、租约已过期；检测仍为 pending / running）**原地重新下发**：只改 `next_attempt_at = now`、`last_block_reason = NULL`、`failure_count = 0` 和 `updated_at`；状态、租约列、截止、`attempt_count`、检测与积分都不动。不新建任务、不新增也不释放预留，计入 `requeuedCount`。
  - 检测已作废（验证码 / 模拟器 / 限流提前关闭）或没有任务的组合，照旧排入补采时隙，计入 `pairCount`。
  - 设备持有有效租约（正在采）的组合不打断、不重发，计入 `leasedCount`「正在采集中」；正在被领取或截止处理而锁住的任务也跳过并计入这里，下次补采再看。
  - 运营暂停或验证熔断暂停的平台**不再跳过**（删除 `APP_PLATFORM_PAUSED` 分支），照常排队 / 重新下发，结果在 `pausedPlatforms` 里提示「暂停中，恢复后才会采集」；周期结束仍未恢复的按未采集作废、不扣费。没有可用入口的平台（`APP_PLATFORM_UNAVAILABLE`）仍剔除。
  - 积分：有新组合要排入且余额不足时，该品牌 App 部分整体不补（开着的任务也不重新下发）；只重新下发、不新排时不检查余额。品牌侧要求余额够一次检测，后台两种补采要求够这批新组合的预计积分。
  - 只重新下发、没有新组合时不插入补采时隙：状态仍是 `queued`，`slotId` 为空、`pairCount` 为 0。
- **API 渠道**判定不变；今天已有排队或进行中检测的组合计入 `leasedCount`。
- **新接口 `POST /api/v1/admin/monitoring/backfill-today`**：仅系统管理员（未登录 401、非管理员 403），冻结豁免按系统管理员；请求头 `Idempotency-Key` 必填（8–191），请求体可省略（`{ "reason"?: string }`）。对全部活动品牌（活动或冻结团队下有任一启用的 API 或 App 目标，排除内部系统租户）逐个、顺序、同步处理：先 API（全部模型），再 App（全部平台）；团队冻结、余额不足、监控暂停 / 未开启、渠道未开放、定时采集进行中等按原因码跳过，不影响其他品牌。返回 `GlobalBackfillTodayView`（`brandCount`、`apiStarted`、`appQueued`、`appRequeued`、`leased`、`creditInsufficient`、`skipped`、`replayed`、`items[]`）。运行键 `admin-global-backfill:{siteId:N}:{摘要}`，摘要 = `ModelBackfillTodayRules.CallDigest`。不限次数：每次按当时状态重新检查；同一个键重试不会重复建运行或时隙。实际发起、排队或重新下发时写一条审计 `collection.global_backfill_today`（`feature_flag` / `all`，摘要只含计数）。
  - 注意：第二次点击（新键）通常还会看到「重新下发」（刚重置的任务还没被领取），并再写一条审计；同键重试只重放运行 / 时隙，但只重新下发的品牌会被再次重置（重置本身幂等）。
- **按模型「补采今日」**改为不限次数，见下文「补采今日」2026-12-17 一条。
- **品牌侧 `POST /sites/{siteId}/collection-runs`** 契约不变，App 结果新增 `requeuedCount`、`leasedCount`、`pausedPlatforms`，API 结果新增 `leasedCount`；前端仍没有租户侧入口。
- **发布**：无迁移，Worker 不改。只发布 API，再重新生成前端类型并发布前端（后台任务监控页「全局补采」按钮在 `Jogeoai.web` 源码中实现）。回滚：回退 API（及前端）；已重置的任务只是提前可领取，不需要数据回滚。
- **已验证（2026-12-17）**：`dotnet build Jogeoai.slnx`；隔离库 `jogeoai_app_channel_test_bf1217` / `jogeoai_answer_mode_test_bf1217`（001–088）上定向测试 71/71（`CollectionBackfillAppSqlTests`、`ModelBackfillTodaySqlTests`、`GlobalBackfillTodaySqlTests`、`AdminMonitoringApiTests`、`CollectionCoverageRulesTests`、`CollectionBackfillDeadlineTests`、`CollectionCoverageAppSqlTests`、`CollectionCoverageSqlTests`、`ModelVisibilityApiTests`），`AppLeaseSqlTests` + `AppCycleRunSqlTests` 63/63；独立复核。已知旧失败 `TenantFreezeEndpointTests.ExemptWriteEndpointsMatchTheReviewedList`（`ModelVisibilityController.BackfillToday`、`AdminMonitoringRoundTimesController.Update`）不是本任务引入。
- **未验证**：本机 5260 未重建；重置后真实设备领取；真实页面走查；生产量级下同步全局请求的耗时；未发布。

### 任务透视：采集任务运行状态（2026-12-07，源码、定向单测与隔离库 SQL 测试；真实运行态见本机状态核对）

`GET /api/v1/sites/{siteId}/monitoring/task-status` 是回答记录页「任务透视」状态条使用的只读计数接口（Trellis `12-07-collection-task-status-panel`）。所有成员可读。

- **实时计数（不受 `from` / `to` 影响）**：
  - `live.queued`：排队中。
  - `live.running`：执行中。API 检测看检测状态是否为 running；App 和网页检测看采集任务是否已被领取（leased / collecting）。
  - `live.analyzing`：采集成功后还在解析的检测，按检测去重，另外分别给出 `analyzingMentions`（规则解析）和 `analyzingReputation`（口碑判定）。只统计已发布的分析版本，064 历史补算不计入。
  - 只统计状态为 queued / running 的轮次。已结束轮次中残留的未结束检测不计入。
- **区间计数**：
  - `window.completed`：与回答记录列表同源（arrivals + succeeded）。
  - `window.failed`：采集失败。
  - `window.notCollected`：App 未采集。为覆盖 App 每周截止，按轮次创建时间向前回看 9 天，再按 `COALESCE(captured_at, created_at)` 精确落入窗口。
- **参数**：只接受 `from`、`to`、`timeZone`、`provider`、`captureMode`、`evidenceClass`、`engine`、`device`、`collectionScope`，其他参数返回 400 `INVALID_FILTER`。
  - 未传 `collectionScope` 时默认不含 App，并应用 057/060 排除。
  - 显式传 `collectionScope` 时与回答记录列表一致，不做排除。前端总是带 `collectionScope`。
- **部署**：无迁移，Worker 无变化，只需发布 API。三条查询都只读，在一个只读事务中执行，2026-12-07 在本机 `jogeoai` 上 EXPLAIN 确认均走索引。

## 采集渠道全局开关（060 / 062）

> 已由「国内平台主备渠道」取代（未发布）：App 与网页采集开关决定国内平台能否使用该渠道，关闭后新任务改用另一个渠道；「国内 API 提问」只影响公开行业榜单；历史回答不再按开关剔除。

Trellis `12-02-channel-collection-toggle`。后台「模型配置」页顶部新增「采集渠道」卡片，060 提供「国内 API 提问」和「App 采集」，062 增加「Cloro 手机 App（安卓）」，作用于所有团队。

- **国内 API 提问**：覆盖 6 个国内模型接口。豆包与 DeepSeek 直连，千问、智谱清言、Kimi、元宝经 PackyAPI 接入。经 Cloro 接入的 6 个国际模型不受影响。国内网页采集没有开关。
- **关闭后**：
  - 与 057 一样隐藏并剔除：目录和监控配置剔除该渠道；旧口径指标沿用开关过滤，新版全渠道报表保留历史；
  - 时隙、立即采集、手动运行、App 计划、免费体检、预估都会在可用性判定前剔除这个渠道，说明码为 `CHANNEL_TARGETS_SKIPPED`；
  - 品牌配置不改；回答记录保留历史；重新开启即恢复。
- **叠加**：与 057 模型开关、`Collector:AppTenantIds` 叠加生效。
- **接口**：`GET /api/v1/admin/collection-channels`、`PUT /api/v1/admin/collection-channels/{channel}`，仅系统管理员可用。
- **错误码**：`CHANNEL_DISABLED`、`CHANNEL_NOT_FOUND`、`COLLECTION_CHANNEL_CONFLICT`、`COLLECTION_CHANNEL_SCHEMA_NOT_MIGRATED`。旧口径分析将 `meta.filters.excludedChannels` 冻结在快照里。
- **迁移 060**：用应用账号、utf8mb4 执行，新建全局表 `collection_channel_switches`，种子两行都为开启。未执行时视同两个渠道都开启。
- **部署顺序**：060 先于 API、Worker 与前端发布。Cloro 安卓开关须另行执行 062，其回填时点见[设备说明](docx/cloro-device.md)。
- **已验证（2026-12-02）**：
  - `dotnet build Jogeoai.slnx` 通过；
  - 渠道、模型显示、时隙相关的定向单测通过（SQL 测试跳过）；
  - 前端 `model-config` 两个测试文件 109/109，`npm run build` 通过；
  - 夹具预览走查：关闭国内 API 时，确认框显示受影响品牌数和「Cloro 不受影响」，关闭后状态与最后修改人正确。
- **本机部署（2026-12-02 11:47，060）**：
  - 共享库 `jogeoai` 已以应用账号（utf8mb4）执行 060，两行均为开启；执行前确认各表没有持有中的租约。
  - 旧 5260 API / Worker（10:24 起的后台 `dotnet run`）已 SIGTERM 停止，用 `./scripts/run-local.sh api|worker` 在 Claude 终端标签重启；`/health/live`、`/health/ready` 200，未登录访问管理接口 401。
  - 优联目录仍为 24 个可用目标（API 12 / 网页 6 / App 6）。真实后台页面显示「采集渠道」卡片，两个开关为开启；管理员 GET 返回国内 API 影响 6 个品牌、App 影响 1 个品牌。未在真实数据上切换开关。
- **未验证**：
  - `CollectionChannelSqlTests`（需隔离库）；
  - 真实时隙中的剔除与扣费；
  - 管理员会话下真实关闭 / 开启开关。

见 [采集渠道开关说明](docx/collection-channel-switches.md)。

## 采集模型全系统显示开关（2026-12-01，源码、定向单测与隔离库 SQL 测试；本机库已执行 057，5260 API / Worker 已于 14:40（北京时间）重启为新构建）

> 已由「国内平台主备渠道」取代（未发布）：禁用只影响以后的采集与配置，历史回答照常计入报表；「补采今日」按平台处理国内部分。

Trellis `12-01-model-visibility-toggle`。后台「模型配置」页把采集模型分为「国内模型」（7 个，含文心一言）和「国际模型」（Cloro 共享接入 + 6 个模型）。每个模型有「全系统显示」开关，按引擎代码同时作用于 API、网页、App 渠道。

- **禁用后**：
  - 目录、监控配置、提问范围和套餐模型图标隐藏该模型；沿用 057 旧口径的报表按开关过滤。显式使用 `collectionScope` 的新版报表保留该模型已有的历史回答及其贡献。
  - 回答记录列表与详情保留其历史回答。
  - 品牌已勾选的配置不改，保存时服务端保留隐藏行，重新启用即自动恢复采集。
  - 时隙、立即采集、手动运行、App 计划、预估都在可用性判定前剔除禁用模型（说明码 `MODEL_TARGETS_SKIPPED`），不会整轮 `TARGET_UNAVAILABLE` 跳过。
- **接口**：`GET /api/v1/admin/model-visibility` 与 `PUT /api/v1/admin/model-visibility/{engine}`，仅系统管理员可调用。新错误码 `MODEL_DISABLED`、`MODEL_NOT_FOUND`、`MODEL_VISIBILITY_CONFLICT`、`MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED`。旧口径分析将 `meta.filters.excludedEngines` 冻结在快照里。
- **迁移 057**（`db/migrations/057_model_visibility.sql`，回滚在 `rollback/`）：全局表 `model_visibility`，种子 13 行全部启用。未执行时所有读路径视同全部启用，只有管理接口返回 503。
- **部署顺序**：先执行 057 → **同时**发布 API 与 Worker → 发布前端。
- **本机状态（2026-12-01）**：
  - 隔离库 `jogeoai_model_visibility_20261201` 已执行 001–057，`ModelVisibilitySqlTests` 2/2 通过（隐藏行保留、提问范围并回）。
  - 共享库 `jogeoai` 已以应用账号（utf8mb4）执行 057，13 行全部启用。
  - 用临时 5280 API（当前构建）在优联真实数据上核对过：禁用文心后目录与品牌目标不再含文心，概览快照带 `excludedEngines=["ernie"]`，模型卡片不含文心，回答记录仍可按文心查到 40 条历史；未登录调用管理接口返回 401。核对后已恢复启用并停止 5280。
  - 2026-12-01 14:40 已停止旧 5260 API 与 Worker，并在 Claude 终端标签用 `./scripts/run-local.sh api|worker` 以新构建重启；`/health/live`、`/health/ready` 正常，未登录访问管理接口返回 401。13 个模型仍全部启用。
- **未验证**：
  - 真实时隙中的剔除与扣费；
  - 管理员会话下的开关写入（只有进程内测试覆盖）；
  - 前端真实 API 页面（只做了夹具预览）。
- **补采今日**（2026-12-15，Trellis `12-15-model-reenable-admin-backfill`）：
  - 开关重新开启后不会自动补当天错过主轮（默认 12:01，可在后台系统设置修改）的采集。
  - 新增 `POST /api/v1/admin/model-visibility/{engine}/backfill-today`：对用到该模型的品牌只补这个模型今天缺的组合，API 与 App 分开判断积分，不够的渠道不补；重复点击只重放。
  - 没有迁移；先发布 API，再发布前端，Worker 不需要发布。
  - 已验证：构建；隔离库 `jogeoai_answer_mode_test_1215` / `jogeoai_app_channel_test_1215`（001–084）上定向测试 84 项全部通过。
  - 2026-12-15 13:41–13:46 用临时 5280 API（当前构建，连本机 `jogeoai`）+ 3028 前端在管理员会话下真实核对（5260 未重建，因为源码里同时有未完成的谷歌登录改动）：
    - 未登录 401；
    - Gemini 今天已采成功，返回优联 API「无需补采」，不建运行、不写审计；
    - 经用户同意对 Copilot 真实补采：优联 12 个组合建了一个 `admin-model-backfill:…:copilot:20261215` 运行，审计一条只含计数；这些检测因 Cloro `CLORO_MODEL_UNAVAILABLE` 再次失败，可用 / 预留积分不变；
    - 第二次点击显示「今天已发起，重复提交」，没有新运行或审计；审计页显示「模型补采今日」；临时实例日志无错误。
  - 未验证：App 渠道的真实补采时隙（今天 App 组合都在排队中，没有可补的）、积分不足的真实拒绝、非管理员 403、5260 正式重建，未发布。
  - **2026-12-17 起**（Trellis `12-17-backfill-today-regardless-collector`，未发布）：不再限制每天一次。请求头 `Idempotency-Key` 可选（8–191），运行键改为 `admin-model-backfill:{siteId:N}:{engine}:{调用键摘要}`；不带键时服务端每次生成新键，同一个键重试返回已发起的补采。App 部分采用新口径（本周期开着的任务原地重新下发、设备正在采的跳过、暂停平台照常下发，删除 `APP_PLATFORM_PAUSED` 分支）；渠道结果新增 `requeuedCount`、`leasedCount`、`pausedPlatforms`，汇总新增 `appRequeued`、`leased`，审计摘要新增 `appRequeued`，「重新下发」大于 0 也写审计。上文 12-15 记录的「第二次点击显示今天已发起」已不再适用。无迁移，只发布 API 再发布前端。见上文「复核与一键补采」2026-12-17 一节。

见 [模型显示开关说明](docx/model-visibility.md)。

## 部署与仓库结构

- **服务器部署**。服务器 Compose 包含 MySQL、API 和 Worker。默认 MySQL 镜像在空卷首启时依文件名运行 `db/migrations/*.sql`，当前包括 063。正式新库须推迟 063 至冒烟与通知之后；已有卷按实际结构升级。操作步骤见[部署说明](docx/deployment.md)。
- **采集端**。本机开发使用相邻的 `../Ai-visiblility-collector/`，公开导出仓库把该工作区放入 `collector/`。安卓节点在采集电脑原生运行，接入步骤见[部署说明](docx/deployment.md)第 3 节。
- **公开仓库**：GitHub 上的仓库由 `scripts/export-public-repo.sh` 从本机两个目录导出，不包含 `.env`、数据库备份、本机数据、`.trellis` 开发记录（含安全审计）、第三方参考代码。下文中指向 `.trellis/` 的链接在公开仓库里不可用。
- **上线前**：当前代码不宜直接开放公网，必须先完成 [部署说明](docx/deployment.md) 第 4 节列出的事项。

## 监控配置：团队默认取主品牌 + 统一五档频率（2026-11-30，源码、定向单测与隔离库 SQL 测试；本机库已执行 055，API / Worker 已重启为新构建）

Trellis `11-30-monitoring-unified-frequency`。「大模型监控配置」页（`/team/monitoring`）的两处变化：

- **2026-12-01 前端更新（无后端改动）**：页面只按品牌配置，去掉团队默认配置选项、跟随 / 单独配置标签与恢复跟随入口；预计消耗按所选频率的周期显示（/天、/2天、/3天、/周），问号只列官方接口与手机 App 的积分。团队默认接口与跟随语义仍在后端（新品牌首次开启监控仍写入有效团队默认配置）。本机真实 API 页面已核对选择器、默认品牌与预估显示，未做保存。见 [团队默认监控配置说明](docx/team-monitoring-config.md)。

- **团队默认取主品牌**：团队从未保存过默认配置时，`GET /api/v1/team/monitoring-config`、恢复跟随（`follow-default`）和新品牌首次开启监控的物化，都使用主品牌（团队内最早创建的启用品牌）当前启用的监控单元格；主品牌没有启用单元格时才回退 ChatGPT 基线。响应新增 `defaultSource`（`saved` / `main_brand` / `baseline`）、`mainBrandSiteId`、`mainBrandDisplayName`，`configVersion` 仍为 0。无迁移。见 [团队默认监控配置说明](docx/team-monitoring-config.md)。
- **统一五档频率**：新增频率「3天1次」（`every_three_days`，每周 7/3 轮，09:01 主时隙自锚点日起每 3 天到期；改为 2天1次 / 3天1次 / 1周1次时锚点移到当天）。手机 App 接受全部五档：App 主计划 09:11，新增只含 1天2次的 App 晚间计划 `jogeoai:auto-prompt-monitoring:app-evening:v1`（21:11）；每个平台的截止为该频率下一个到期 App 时隙，容量、预估和采集状态按频率计算；1周1次的 App 时隙键、截止和幂等键不变。前端改为一个作用于全部已选项（含 App）的五档频率控件，删除按模型单独设置和「品牌配置一览」。见 [品牌监控模型配置说明](docx/brand-monitoring-config.md) 与 [App 渠道说明](docx/app-channel.md)。
- **迁移 055**（`db/migrations/055_monitoring_every_three_days.sql`，回滚在 `rollback/`）：放宽 `ck_site_targets_frequency` 与 `ck_tmdc_frequency`。未执行时，写入 `every_three_days` 或给 App 写入非每周频率的保存返回 503 `FREQUENCY_SCHEMA_NOT_MIGRATED`，其余保存不受影响。**部署顺序**：先执行 055 → 同时发布 API 与 Worker（旧 Worker 永远不会让非每周的 App 目标到期）→ 发布前端。回滚脚本在存在 `every_three_days` 行时拒绝；回退代码前先把非每周的 App 目标改回每周。
- **本机状态（2026-11-30 19:50）**：本机共享库 `jogeoai` 已以 root（utf8mb4 客户端）执行 055，两处 CHECK 已含 `every_three_days`（执行前未备份；055 只放宽约束）。原 5260 API（`.local/citation-v2-api`）与 Worker 已 SIGTERM 停止，并用当前源码经 `./scripts/run-local.sh api|worker` 在 Claude 终端标签重启；`/health/live`、`/health/ready` 正常。已验证：定向单测、隔离库 SQL 测试、前端夹具预览走查；真实 API 上目录 App 行 `fixedFrequency=null`、优联 `POST /targets/estimate`（DeepSeek 3天1次，10 个提问）返回每周 23.33 次 / 233.3 积分。未验证：真实时隙里 3天1次与 App 非每周频率的周期 Run、21:11 晚间时隙、团队默认主品牌回退（需真实会话）。

## Cloro 积分池耗尽时只跳过 Cloro 目标（2026-11-30，源码与定向单测；本机 API / Worker 已于 15:25（北京时间）重启为新构建，真实时隙未核对）

此前 Cloro 积分池耗尽时，每日监控时隙整轮跳过（`CLORO_KEY_POOL_EXHAUSTED`），同一轮里的豆包、DeepSeek、PackyAPI 等国内 API 模型也一起停掉。本机优联科技 2026-11-24 至 11-30 的 7 个 09:01 时隙都因此没有数据。现在时隙与立即采集在预留积分前只剔除 Cloro 目标，其余模型照常采集；时隙记为 `completed`，并带说明码 `CLORO_TARGETS_SKIPPED`。只有剔除后没有检测可跑时才按 `CLORO_KEY_POOL_EXHAUSTED` 跳过。国内 API Provider 未配置时只剔除对应目标；有剩余检测就继续预留并采集。无 migration，需同时重启 API 与 Worker（时隙由 Worker 执行，立即采集在 API 内）。规则详见 [Cloro key 池说明](docx/cloro-key-pool.md)。

## 代理与来源校验（2026-11-27，源码与进程内测试；真实网关未验证）

本节目前只有受信转发头。来源校验（CSRF）和生产启动断言还没有实现。

API 经反向代理访问时，TCP 对端是代理地址。只有配置了受信代理，API 才会采用 `X-Forwarded-For` 与 `X-Forwarded-Proto`。配置节 `ForwardedHeaders`（实现在 `src/Jogeoai.Api/Security/ForwardedHeadersSetup.cs`）：

| 键 | 说明 |
| --- | --- |
| `ForwardedHeaders:KnownProxies` | 受信代理的 IP 列表。环境变量写法：`ForwardedHeaders__KnownProxies__0`、`__1` … |
| `ForwardedHeaders:KnownNetworks` | 受信代理所在的网段列表，CIDR 写法，例如 `172.30.250.0/24` |
| `ForwardedHeaders:ForwardLimit` | 最多采用 `X-Forwarded-For` 中的几项（从右往左数），1–5，缺省为 1 |

- **两个列表都为空（默认，本机开发即如此）**：不注册转发头中间件，请求里的 `X-Forwarded-*` 一律不采用，客户端 IP 就是 TCP 对端地址。空白项按没填处理。
- **任一列表有值**：只信任配置中写明的地址，框架默认信任的 loopback 会被清掉。从 `X-Forwarded-For` 最右边一项开始往左取；当前这一跳受信才取下一项，遇到不受信的地址或取满 `ForwardLimit` 项就停。不处理 `X-Forwarded-Host`。没有对端地址的连接（例如让 Kestrel 监听 Unix 套接字）不算受信代理，它带来的转发头不采用。
- **启动失败**：某一项不是合法的 IP / CIDR、列表键被写成了单个值、`ForwardLimit` 不是 1–5 的整数。错误信息只包含配置键名，不包含配置值。
- 中间件位于管道第一位。`Program.cs` 的两处注册限流、品牌识别的匿名分区、兑换失败频控、`auth_sessions.created_ip` 和 `LoginRejected` 日志都读 `Connection.RemoteIpAddress`，没有改代码，读到的是处理后的地址。
- 启动日志会输出一行 `ForwardedHeaders enabled: knownProxies=… knownNetworks=… forwardLimit=…` 或 `ForwardedHeaders disabled: …`，只有数量，没有地址。
- 部署时由 `deploy/compose.yml` 把 `JOGEOAI_SUBNET`、`FRONTEND_PROXY_IP`、`FORWARDED_LIMIT` 传给 api 容器；对网关的要求见 [部署说明](docx/deployment.md) 2.4 节。Worker 没有 HTTP 入口，不需要这些配置。

注意：

- 受信网段里的任何地址发来的 `X-Forwarded-For` 都会被采用，所以紧邻 API 的网关必须在每个请求上自己写这个头，不能把客户端带来的值原样透传。
- 不要设置框架自带的 `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`：它会另外注册一个信任所有来源的转发头中间件。应用目前不会在启动时拦截这个开关。
- `KnownNetworks` 不接受前缀长度为 0 的网段（`0.0.0.0/0`、`::/0`）：那等于信任所有来源，应用会拒绝启动。
- 验证范围：`ForwardedHeadersSetupTests`（进程内 Kestrel，含两跳、伪造、限流分区、compose 网段对端、无对端地址；compose 网段对端和无对端地址是用测试专用中间件模拟的）。`appsettings*.json` 里没有这个配置节，所以默认不启用；本机 5260 已于 2026-11-27 22:07 用新构建重启（Development，本机没有配置受信代理），启动日志显示受信转发头未启用，健康检查为 200。配置了受信代理的情形没有在运行态验证过；真实的宿主机网关、前端服务器和 Docker 端口映射后的对端地址都还没有实测。

## 采集接口的鉴权前开销限制（2026-11-27，源码与进程内测试；本机 5260 已重启并核对鉴权顺序与 413，限流与真实网关未验证）

Trellis `11-27-sec-collector-preauth-cost`。`/internal/collector/*` 上，匿名请求能消耗的内存、CPU 和数据库查询现在有上限。合法且令牌正确的请求行为不变；没有数据库迁移。

- **请求体上限**：12 个 POST 接口都有 `[RequestSizeLimit]`，常量在 `src/Jogeoai.Api/Security/CollectorRequestLimits.cs`。超限返回 413（没有响应体），不反序列化。

  | 接口 | 上限 |
  | --- | --- |
  | App：`leases`、`sent`、`heartbeats`、`failures`；网页：`leases`、`heartbeats`、`eligibility`、`failures`、`session-events` | 16 KiB |
  | App：`bindings/report` | 1 MiB |
  | App：`results` | 4 MiB |
  | 网页：`results` | 6 MiB |

- **先鉴权后读请求体**：App 节点令牌（`AppNodeAuthenticationFilter`）和网页共享令牌（`CollectorServiceTokenFilter`）在模型绑定之前校验。令牌缺失、错误、节点被停用或未执行 049 时，直接返回与原来相同的 401 / 403 / 503 响应体，应用不读取也不解析请求体。因此“令牌错误”的请求不论请求体如何都是 401：此前损坏的 JSON 会先得到 400，网页通道区域不是 `cn` 会先得到 403、`tenantId` 不合法会先得到 400。请求体里的 `nodeId`、区域和租户名单仍在动作内检查，顺序不变。`GET /internal/collector/health` 仍然匿名。
- **不查用户会话**：`/internal` 与 `/mcp`（及其子路径，不区分大小写）的请求不再查询 `auth_sessions`。需要用户会话的 Controller 不能放在这两个前缀下。
- **按客户端 IP 限流（只在客户端地址已知时生效）**：策略 `collector-internal` 覆盖网页与 App 采集控制器的带令牌接口及匿名 `health`，固定窗口 1 分钟，不排队，超出返回 429 `RATE_LIMITED` 和 `Retry-After`。限流发生在鉴权和读请求体之前，被拒请求不查库。

  | 键 | 说明 |
  | --- | --- |
  | `Collector:RateLimit:PermitPerMinute` | 每个客户端 IP 每分钟允许的请求数，缺省 600（环境变量 `Collector__RateLimit__PermitPerMinute`）。不是不小于 1 的整数时 API 拒绝启动，错误信息只包含配置键名 |

  - **没有配置受信转发头时，带令牌接口跳过按 IP 的应用内限流。匿名激活仍共用未知来源的激活限额。** 请求体上限和先鉴权后读请求体照常生效。本机开发默认就是这种状态。启动时会记录一行 `Collector rate limit inactive: …`（Development 为 Information，其他环境为 Warning），不含配置值。
  - 配置了受信转发头后，客户端 IP 取处理后的 `Connection.RemoteIpAddress`。下面两种情况同样不限流：连接没有对端地址；处理后的地址仍然是受信代理自己（在 `KnownProxies` 里或落在 `KnownNetworks` 内，IPv4 与它的 IPv4 映射 IPv6 写法视为同一个地址），也就是网关没有写 `X-Forwarded-For`。
  - 原因（2026-11-27 评审后修订）：限流先于鉴权，不带令牌的请求也计数。如果按代理地址限流，所有采集电脑共用一个桶，任何能访问 App 采集路径的人每秒发约 10 个请求就能让全部采集电脑收到 429 并各自退避 10 分钟。所以客户端地址未知时宁可不限流。
  - 客户端不能靠伪造转发头退出限流：网关覆盖或追加 `X-Forwarded-For` 时，API 采用的是网关写的对端地址（有测试）。只有网关原样透传客户端的头时客户端才能选择地址，那种配置下限流本来就能被绕过，[部署说明](docx/deployment.md) 2.4 节禁止这样配置。
  - 从受信代理主机自己发出的请求（前端服务器、能直连 API 端口的本机进程、compose 网络里的其他容器）不受限流。
- 所有限流策略（注册、验证码、品牌识别、候选问题、MCP、采集）共用的 429 响应现在都带 `Retry-After`，状态码和响应体没有变。
- 2026-11-27 的旧采集端遇到 4xx 退避约 10 分钟。新版 App 终端遇到 401 停止请求并提示重新激活，429 遵守 `Retry-After`。053 的免 Bearer 激活接口使用独立限流，未知来源共用一个桶。
- 验证范围：`CollectorRequestLimitTests`、`CollectorPreBindingAuthTests`、`SessionMiddlewareBypassTests`、`CollectorRateLimitTests`（进程内 Kestrel 监听 127.0.0.1:0，Store 都是桩，不连数据库；限流测试里的网关对端地址是用测试专用中间件模拟的）。本机 5260 已于 2026-11-27 22:07 用新构建重启（Development），启动日志有一行 Information 级别的 `Collector rate limit inactive`。在 5260 上用 HTTP 核对过：`/internal/collector/app/leases` 不带令牌时，合法 JSON、损坏的 JSON 和 1.1 MB 的请求体都返回 401（改动前损坏的 JSON 会先得到 400）；错误令牌加损坏的 JSON 返回 401；`/internal/collector/leases` 不带令牌返回 401；`GET /internal/collector/health` 返回 200；`/mcp` 不带令牌返回 401；带本机配置的网页采集令牌时，损坏的 JSON 返回 400（鉴权通过，绑定失败），向 16 KiB 上限的接口发送 1.1 MB 请求体返回 413。没有在运行态验证的：用真实节点令牌走 App 接口的 413；429 限流（本机按设计不生效）；真实采集端收到 413 / 429 后的表现；真实网关。网关层限流仍建议配置，没有验证过。

## 知识库摄取重领上限与文件解析预算（2026-11-27，SQL 测试已在本机隔离库通过，本机 Worker 已重启；真实 PDF 未核对）

Trellis `11-07-sec-pdf-budget`。知识库摄取是所有租户共用的单循环 Worker。此前一个处理时间超过租约的文件会被无限重领，挡住所有租户的摄取，只能人工改库；PDF 解析也没有页数、像素、时间上限。本次没有数据库迁移，没有接口变化，新错误码出现在已有的错误字段里。详细说明见 [品牌知识库说明](docx/brand-knowledge.md#摄取重领上限与文件解析预算2026-11-27本机已部署)。

- **重领上限**：摄取任务（`knowledge_ingest_jobs`）和产品识别任务（`knowledge_product_parse_jobs`）在领取时检查次数。租约已过期且已经执行过 3 次的任务不再执行，在领取事务内记为失败：摄取写 `KNOWLEDGE_INGEST_INTERRUPTED`「资料处理多次中断，请重新上传。」，任务、版本、资料三处状态与普通失败一致（已经发布为 `ready` 的版本不会被改成失败）；产品识别写 `PRODUCT_PARSE_INTERRUPTED`「识别多次中断，请重新发起。」，产品变为识别失败，可以重新发起。
- **摄取租约**：由 2 分钟改为 `Knowledge:Ingest:LeaseSeconds`，默认 300 秒，允许 30–3600；不合法时 Worker 启动失败。摄取没有心跳，Worker 崩溃后的任务要等租约到期（默认 5 分钟，此前 2 分钟）才会被重领。
- **解析预算**（配置节 `Knowledge:Extraction`，API 与 Worker 共用注册，都有默认值；超出允许范围时启动失败）：

  | 键 | 默认 | 允许范围 | 超限时 |
  |---|---|---|---|
  | `MaxPdfPages` | 1000 | 1–100000 | `KNOWLEDGE_PDF_TOO_MANY_PAGES`，不解析任何页 |
  | `MaxCharacters` | 10000000 | 1–100000000 | `KNOWLEDGE_CONTENT_TOO_LARGE`；PDF 逐页累计，超过即停止 |
  | `MaxImagePixels` | 40000000 | 1–1000000000 | 只约束需要解码的内嵌图片：按声明宽 × 高在解码前判断，超过的不解码、跳过，结果标记为截断。原始字节就是 JPEG、不解码直接送出的图片不受此项约束，仍只受单张 10 MB 的字节上限约束 |
  | `ParseTimeoutSeconds` | 90 | 1–3600 | `KNOWLEDGE_PARSE_TIMEOUT`「文件解析超时，请拆分后重新上传。」 |

  新错误码都不重试。产品识别读取来源文件时，这些错误沿用原有映射，显示为 `PRODUCT_PARSE_SOURCE_UNREADABLE` 加上面的中文提示。
- **行为变化**：
  - 被中断 3 次的任务（例如 Worker 连续重启时正在处理的文件）现在会失败，需要用户重试或重新上传；此前会一直重领。本机 `knowledge_ingest_jobs` 现有 6 行全部 `done`，`attempt_count` 最大为 4，即至少有一个任务被领取过 4 次。如果多出来的领取来自租约过期，新规则下它会在第 4 次领取时失败；如果来自失败后的人工重试（重试不清零次数，按待处理任务重新排队，不受上限限制），则不受影响。只读查询无法区分这两种来源。
  - 人工重试后的任务只有一次执行机会：次数没有清零，这一次再被中断就会在下次领取时失败。
  - 声明像素超过上限、取页图时需要解码的 PDF 内嵌图片被跳过（此前会解码）；页图全部被跳过、又没有文本层的扫描件会得到 `KNOWLEDGE_EMPTY_CONTENT`。原样送出的 JPEG 页图行为不变（例如 600 dpi 的 A3 扫描约 7000 万像素，只要不超过 10 MB 就照常送出）。
- **仍然存在的风险**：
  - 超时是进程内的，不能强制中止。PDF 库卡在单个页面内部时，Worker 只是放弃等待并把任务记为失败，那个线程继续占用一个 CPU 核心和该文件的内存，直到 Worker 进程重启；多个这样的文件会叠加。本次没有改为独立进程解析。
  - 没有内存预算。100 MiB 的输入上限不变，页内解压占用的内存没有上限；`deploy/compose.yml` 没有容器内存上限。Worker 被系统杀掉后会自动重启，重领上限保证同一个文件最多被执行 3 次。
  - 解析在超时内完成、但分块和向量化超过剩余租约的大文件，现在会在 3 次执行后失败。此前是无限循环，同样不会成功。
  - `ParseTimeoutSeconds` 不小于摄取租约时，慢文件来不及在租约内记为超时，只能靠重领上限在 3 次后失败；Worker 启动时会记一条警告。
- **验证范围**：`KnowledgeAdapterTests` 与 `BasicDocumentTextExtractorImageTests`（样本 PDF 由测试代码生成；超页数、逐页超字符并提前停止、需要解码的超像素图片跳过、超像素的原始 JPEG 照常送出且仍受字节上限约束、超时、调用方取消、启动校验、默认上限下的 PDF / DOCX）41 项通过，连续 3 次结果相同。六个安全子任务涉及的 33 个不连库测试类合并运行 3 次，每次 845 项通过、0 失败；这次合并运行发现调用方取消时被放弃的 PDF 解析没有被取消，`KnowledgeAdapters.cs` 已改为显式取消，上述结果是修复之后的。重领上限的 4 个 SQL 用例已在本机隔离测试库（已执行 001–052）运行：`KnowledgeStoreSqlTests` 与 `KnowledgeProductStoreSqlTests` 共 6 项通过、0 失败，其中包含这 4 个新用例。本机没有 PDF 资料（6 个版本是 5 个 `.md` 和 1 个 `.png`，没有 `page_count`），默认上限没有用真实样本核对过。没有构造真实的恶意 PDF，没有实测内存。本机 API 与 Worker 已于 2026-11-27 22:07 用新构建重启；Worker 重启后运行一分多钟日志没有错误，摄取和产品识别循环按新的领取语句轮询。重领上限和解析上限没有在运行态触发过。

## 品牌研究额度与公平领取（2026-11-27）

Trellis `11-07-sec-task-storage-quota` 的 R10（R11 内容图片额度本轮未实施，该任务保持未完成）。此前任何可写成员都能无限次发起品牌研究：每个任务由所有租户共用的单个 Worker 处理，使用平台的 Provider 凭据做联网模型调用，队列又是全局先进先出，一个租户既能抬高费用，也能挡住其他租户的任务。本次没有数据库迁移。前端已支持接管现有任务，409 接管与取消在本机真实接口验证过；429 每日额度已通过隔离库测试，运行态尚未触发。

- **入队额度**（`POST /api/v1/sites/{siteId}/brand-research`，在站点行锁内、与插入同一事务，顺序如下）：
  1. 相同 `refreshKey` 且内容相同的重放：返回原任务（202），不计入次数，也不会被下面两项拦截；内容不同仍是 409 `RESEARCH_IDEMPOTENCY_CONFLICT`。
  2. 该品牌已有 `pending` / `running` 任务：409 `RESEARCH_ALREADY_ACTIVE`「该品牌已有研究任务在进行中。」，响应体 `error.details.jobId` 是现有任务的 ID。带 `reuseJobId` 的请求同样会新建任务，受同一限制（这项检查先于 `reuseJobId` 是否存在的 404）。任务完成、失败或被取消后名额释放。
  3. 当前团队最近 24 小时内已新建 20 个任务：429 `RESEARCH_DAILY_LIMIT`「今天的品牌研究次数已用完，请明天再试。」，没有 `details`，也没有 `Retry-After`。
- **两点细化**：
  - “每日”按**滚动 24 小时**计算（`created_at` 晚于当前时间减 24 小时），不是自然日，没有零点重置。已取消和失败的任务同样计入，因为它们可能已经消耗了 Provider 调用。
  - 同一团队**不同品牌**的并发请求各持各的站点行锁，极端情况下团队计数会略微超过上限（最多超出“并发品牌数 − 1”次）。没有为此加团队级锁：别处的加锁顺序是先团队后站点，这里反过来加会引入死锁风险。
  - 同一品牌的并发请求只会成功一条：请求在站点行锁上排队，入队事务使用 READ COMMITTED（`ResearchStore.EnqueueIsolation`），取得锁之后读到的是前一个请求已提交的任务。两项额度读取都不加锁，不会与 Worker 的领取或租约更新互相等待。对应的并发 SQL 用例已在本机隔离库通过：READ COMMITTED 下同一品牌的并发请求只插入一条任务。
- **配置**（节 `Research:Quota`，只有 API 读取；配置节缺失时用默认值，任一数值小于 1 时 API 启动失败）：

  | 键 | 默认 | 含义 |
  |---|---|---|
  | `MaxActivePerSite` | 1 | 每个品牌同时允许的 `pending` / `running` 任务数 |
  | `DailyPerTenant` | 20 | 每个团队滚动 24 小时内可新建的任务数 |

- **Worker 领取顺序**：由全局先进先出改为“最近最少被服务的团队优先”。每个可领取任务的排序值是它所属团队最近一次被服务的时间（该团队任务 `started_at` 的最大值），升序；从未被服务过的团队没有这个时间，用任务自己的创建时间代替。排序值相同时按任务创建时间，同一团队内仍按创建顺序。
  - 新团队不插队：新团队的任务排在“上次服务早于这个任务创建时间”的团队之后，等这些团队各被服务一次就轮到它。最初的写法是“从未被服务过的团队排最前”，评审时发现每注册一个新团队就能插队一次、持续注册可以让已有团队一直排不到，已在同日改为现在的规则。
  - 领取语句只锁定候选任务行（`FOR UPDATE OF j SKIP LOCKED`），读取团队最近服务时间的子查询不加锁。
  - `started_at` 只在任务第一次被领取时写入，失败后重试或租约过期后的再次领取不会刷新团队的“最近服务时间”。
- **前端配套改动（2026-11-27 已在 `Jogeoai.web` 完成；接管 409 已在 3001 预览对本机 5260 实测，429 未在运行态触发）**：`src/views/Prompts/create/useRecommendation.ts`，前端类型已从本机 5260 重新生成。
  - 发起新任务前先等上一个任务的取消请求返回（成功或失败都继续），避免“换一批”“重试”与取消赛跑而得到 409 `RESEARCH_ALREADY_ACTIVE`。
  - 收到 409 `RESEARCH_ALREADY_ACTIVE` 且带 `error.details.jobId` 时接管该任务：继续轮询并展示进度（提示「继续该品牌未完成的推荐任务」），弹窗的「取消」会取消这个任务；完成后的候选会去掉已展示和已排除的问题。不带 `details.jobId` 的 409 仍按失败展示。这也解决了页面刷新、请求中止或轮询超时后遗留任务让品牌一直 409 的问题：下一次推荐会接管它。服务端没有“查询某品牌当前进行中任务”的接口，409 里的 `details.jobId` 仍是唯一途径。
  - 429 `RESEARCH_DAILY_LIMIT` 直接展示服务端文案，不再附加「可重试」。每次“换一批”仍会新建任务并计入 20 次。
  - OpenAPI 的变化：该接口新增 409 和 429 响应说明（错误外壳 `MonitoringAnswerErrorResponse`，`details` 没有进入 schema，按 `ApiError.details` 读取）。
- **仍然存在的风险**：
  - 领取语句对每个候选任务执行一次“该团队最近服务时间”的子查询，现有索引只能按 `tenant_id` 前缀定位，需要回表读取 `started_at`。候选任务数受每品牌 1 个的限制，队列为空时不执行子查询；单个团队历史任务很多时开销会变大。2026-11-27 在本机开发库（79 个任务、2 个团队）对修订后的领取语句执行了 `EXPLAIN`：外层表使用 `ix_brand_research_jobs_claim`（range，约 2 行，filesort），依赖子查询按 `tenant_id` 前缀做 `ref` 查找（每个团队约 20 行）。按当前数据量不需要补 `(tenant_id, started_at)` 索引（补索引需要迁移）。
  - 公平性按团队计算，没有等待上限的情况已经排除：一个任务前面只可能排着“排序值比它早”的团队，这些团队每被服务一次排序值就变成当时的时间，新入队的新团队排序值是入队时间，都不会再排到它前面。剩下的是下面几个有上限的偏差：
    - 重试不占用轮次。`started_at` 只在首次领取时写入，一个任务最多 3 次尝试，后两次领取时团队的排序值没有后移。任务反复出现可重试失败的团队，每一轮最多能占用 3 次处理。
    - 新团队会被“回来的老团队”各超过一次。上次服务早于新团队任务创建时间的团队，即使在新团队之后才入队，也排在它前面；每个这样的团队只能超过一次。新团队多等的次数不超过这段时间内入队的这类团队数。
    - 注册多个团队可以多占份额。N 个团队在轮转里占 N 份，每个团队仍受每 24 小时 20 次的限制；这不会让别人排不到，但会拉长每一轮。本任务没有按用户或按 IP 的研究额度。
  - 两个研究 Worker 同时领取时，公平顺序只是近似的。
- **验证范围**：`dotnet build Jogeoai.slnx` 0 错误；`BrandResearchQuotaTests`（额度默认值与启动校验、API / Worker 两种注册方式下 `ResearchStore` 可解析、两个新错误在 Controller 的映射与 `details.jobId`、只读成员先得到 403 且 Store 零调用、Swagger 中的 409 / 429 说明）及受影响的既有无库测试类通过，命令和数量见 `.trellis/tasks/11-07-sec-task-storage-quota/verification.md`。入队检查与领取顺序的 7 个 SQL 用例（`BrandResearchQuotaSqlTests`，需要 `JOGEOAI_KNOWLEDGE_TEST_CONNECTION` 指向已迁移的独立测试库）已在本机隔离测试库运行并全部通过（同一品牌并发在 READ COMMITTED 下只插入一条任务、滚动 24 小时上限、领取顺序、新团队不插队）。`BrandResearchQuotaSqlTests` 与 `BrandResearchStoreTests` 合计 8 项通过、1 项跳过；跳过的是既有用例 `BrandResearchStoreTests.PersistsContext…`，它需要带有既有租户数据的专用库 `jogeoai_registration_20260929`，这个用例调整后的断言仍未运行。本机 5260 API 和 Worker 已于 2026-11-27 22:07 用新构建重启，健康检查为 200；Worker 重启后运行一分多钟日志没有错误，研究循环按新的领取语句轮询。409 `RESEARCH_ALREADY_ACTIVE` 已于 2026-11-27 22:57 在运行态触发：优联品牌发起推荐后刷新页面，再次推荐得到 409（`details.jobId` 为遗留任务），弹窗接管轮询并通过「取消」取消该任务（204，状态 `cancelled`），两次 409 都没有新增任务行。429 `RESEARCH_DAILY_LIMIT` 没有在运行态触发过。

## App 采集终端授权与设备管理（2026-11-28）

系统管理员在「设备管理」按终端名称、模拟器配额和有效期签发授权码。采集电脑运行页面生成的 `pnpm --silent collector:app:activate` 命令，把凭证保存到本机私有文件，再启动 `pnpm collector:app:serve`。后台支持查看终端和模拟器、改名、调整配额、停用、吊销凭证及重新授权。原有脚本仍可使用节点令牌。[053](db/migrations/053_app_node_enrollment.sql) 提供终端激活。当前版本的设备上报另需 054，支持 App 五档频率另需 055；按[部署说明](docx/deployment.md)先迁移，再发布 API / Worker、采集端及页面。

配额内的新绑定默认按健康状态自动批准。配额默认 4 台，范围 1–64，约束设备数。持有有效凭证的终端可以使用剩余名额或在已登记设备上增加平台。要求运营逐条核验时，在 API 设置 `AppChannel:AutoApproveBindings=false`。已有待批准或运营停用的绑定保留原状。

新版采集端每 15 秒探测设备，状态变化立即上报，每 60 秒全量上报。`AppChannel:TerminalStaleSeconds` 默认 180 秒。本机为兼容每 5 分钟上报一次的旧节点，过渡期设为 660 秒，确认所有终端都已按 60 秒上报后可恢复 180 秒。设备间隔使用服务器登记的发送时间，终端时钟偏差供排查。

本机 `jogeoai` 已于 2026-11-28 执行 053 并重启 API / Worker。迁移时核对原有 1 个节点回填为已激活、2 台模拟器回填，12 条绑定保留。迁移回填与新终端激活分别记录，命令、结果及现场验收边界见 [053 验证记录](.trellis/tasks/archive/2026-12/11-28-collector-device-auth-api/verification.md)。部署步骤见 [部署说明](docx/deployment.md)，状态和审批规则见 [App 渠道说明](docx/app-channel.md)，详细设备状态的隔离验收见 [054 验证记录](.trellis/tasks/archive/2026-12/11-30-app-device-status-api/verification.md)。

## App 渠道采集（2026-11-17，本机已执行 049 并重启 API / Worker；默认不对任何租户开放）

> 已由「国内平台主备渠道」取代（未发布）：App 不再是单独的监控目标，也没有单独的计划和状态接口 `GET /sites/{siteId}/app-collection/status`；终端、绑定、领取与限速不变。

**App 搜索词**：豆包和 Kimi 已有带词的采集记录。腾讯元宝新增可选的处理过程取词规则，已在模拟器的已有回答上验证，尚未切换常驻节点。平台核对结果和启用步骤见 [App 搜索词与参考资料](docx/search-query-collection.md)。

Trellis `11-16-app-channel-monitoring-api`，是跨仓库总 PRD 的子任务 A。采集器接入（子任务 B，Collector 仓库）和前端（子任务 C）在 049 发布当日尚未接入。

**做了什么**

- 增加一种监控目标：安卓模拟器上的消费级 App。Provider 是 `app_collector`，采集模式是 `app`，固定 CN / zh-CN，只支持快速回答，049 发布时仅支持每周一次，055 起支持全部五档频率。
- 可用的平台有 6 个：豆包、DeepSeek、元宝、千问、Kimi、智谱清言。文心一言的入口种子就是停用的。
- 原生 App 使用独立计划，不占主计划的 20 个目标，也不参加普通夜间计划、立即采集与手动采集。新版 Web 的全渠道报表包含 App 历史回答；旧客户端省略 `collectionScope` 时保留各接口原口径，其中部分文章引用功能原已包含 App。
- App 主计划 `jogeoai:auto-prompt-monitoring:app:v1` 每天在主轮时刻（默认 12:01，可在后台系统设置修改，见[监控轮次时刻说明](docx/monitoring-round-times.md)；080 起，原 09:11）检查到期目标，与每日监控主计划同时开始；每日两次另有 App 晚间轮时隙（默认 21:11）。截止取各目标的下一个到期时隙，每周频率为 7 天。到截止仍未采到的记为未采集（`cancelled`）。

**接口**

- 安卓采集节点用节点令牌（库里只存 SHA-256）调用 `/internal/collector/app/{bindings/report, leases, sent, heartbeats, failures, results}`。全部节点的绑定组成全局账号池。051 起按设备派单，一台设备同时只持有一个租约，发题间隔为 100 秒。
- 计费是按次预留：领取时为这一条检测预留 10 积分，采到有效回答时结算。
- 新增 `GET /api/v1/sites/{siteId}/app-collection/status`。
- 在现有接口上增加了这些字段和参数：
  - 预估的 `channels`；
  - 回答记录的 `captureMode` / `channel` / `errorCode`，详情的 `app` / `sourcesWithoutUrl`；
  - 引用域名汇总的 `channel` 参数；
  - `/credits/usage` 条目的 `channel`。
- 新增系统管理员接口 `/api/v1/admin/collector-app/*`。Worker 增加截止处理和每日告警汇报，汇报首期只存档，不发送。

**迁移与部署**

- 依赖迁移 [049](db/migrations/049_app_channel.sql)，回滚脚本见 [rollback/049](db/migrations/rollback/049_app_channel_rollback.sql)。
- 049 只做加法，可以重复执行，可以用应用账号执行，不需要 root，也不建触发器。
- 049 的原始发布顺序为先迁移，再同时发布 API 和 Worker，二者使用相同的 `Collector:AppTenantIds`。当前版本的升级步骤见[部署说明](docx/deployment.md)。

**现状**

- 2026-11-19：本机 `jogeoai` 已执行 [051](db/migrations/051_app_device_dispatch.sql)（device-v1：按设备派单、设备级 100 秒冷却、失败转给其他设备；执行前全库备份 `.backups/jogeoai-db-pre-051-20261119-114756.sql.gz`），API 与监控模式 Worker 已用新构建重启，健康检查为 200。详见 [App 渠道说明](docx/app-channel.md) 第 0 节。
- 本机 `jogeoai` 已于 2026-11-17 执行 049（执行前备份 `~/jogeoai-backups/jogeoai-pre049-20261117-221551.sql.gz`；118 → 124 张表，现有各表行数与关键内容哈希不变），API 与完整模式 Worker 已用新构建重启并通过健康检查。`Collector:AppTenantIds` 为空，没有任何 App 任务。其他运行库未执行。
- 049 阶段的真实 HTTP 仅核对健康和只读请求，未在该阶段做真实设备采集。
- `Collector:AppTenantIds` 默认为空，所以 App 不对任何租户开放。提问检查规则（DC-01）还没有经用户确认。

配置项、运营操作、三级回滚和完整的未验证项见 [App 渠道说明](docx/app-channel.md)，命令与证据见 [verification.md](.trellis/tasks/archive/2026-12/11-16-app-channel-monitoring-api/verification.md)，规范见 [.trellis/spec/backend/app-channel.md](.trellis/spec/backend/app-channel.md)。

## App 节点绑定审批与限速（2026-11-27 的 052 部署记录）

以下为 052 当日行为和验证结果。053 的默认审批规则和本机部署情况见上文「App 采集终端授权与设备管理」。

Trellis `11-27-sec-app-node-binding-approval`（公网上线前安全修复的子任务 F，审计 P2 / P2b）。App 采集路径在网关上不限来源 IP，节点令牌一旦泄露可以从任何地方使用。这次改动把一个令牌能造成的影响限制在“运营批准过的那几台设备”之内。

**做了什么**

- **新绑定要先批准**：采集节点新上报的绑定一律登记为 `stopped` / `disabled_by_operator`，并标记为未批准。上报什么健康状态都不能让它生效。系统管理员调用现有的恢复接口 `POST /api/v1/admin/collector-app/bindings/{bindingId}/resume` 就是批准，批准后才能领取任务。已批准的绑定再被停用、恢复，批准时间不变。
- **每个节点有模拟器上限**（网页账号自 2026-12-29 起不受限，见上文「网页号池」）：一个节点可登记的不同设备（AVD）数默认最多 4 台。超出的绑定在上报响应的 `rejected` 里返回，错误码 `device_limit_exceeded`，不入库。上限用新接口 `PUT /api/v1/admin/collector-app/nodes/{nodeId}/max-devices`（请求体 `{"maxDevices": n}`，1–64）调整，不能调到低于该节点已登记的设备数（409 `APP_NODE_MAX_DEVICES_BELOW_REGISTERED`）。
- **未批准的绑定不影响别人**：它不能领取任务；它的失败上报不写审计事件，不改绑定、任务和平台；平台的验证熔断和“全部绑定都被 App 拒绝”的判断只统计已批准的绑定。
- **心跳有总时长上限**：一次租约从领取起最多续到 1800 秒（`AppChannel:MaxLeaseTotalSeconds`，900–86400，只有 API 读取），也不会超过任务的截止时点。超过后心跳返回 409 `STALE_LEASE`，租约按现有的截止时间自然到期。
- **运营可见**：绑定列表增加 `approvalPending`、`approvedAt`，节点列表增加 `maxDevices`；告警视图和每日汇报增加“待批准的绑定”一类（`pendingApprovalBindings`），这些绑定不再出现在“停止的绑定”里。

**采集端不需要升级**：没有新增停止原因的取值，待批准用现有的 `disabled_by_operator` 表示；绑定上报、领取、心跳、失败上报的响应结构都没有变。按设计，采集端看到的是一条“被运营停用”的绑定，会跳过它并照常定时上报；这一点依据采集端源码的阅读结论，没有用真实节点验证。

**迁移与部署**

- 依赖迁移 [052](db/migrations/052_app_binding_approval.sql)，回滚脚本见 [rollback/052](db/migrations/rollback/052_app_binding_approval_rollback.sql)。
- 052 只加两列和一个 CHECK：`collector_app_bindings.approved_at`、`collector_app_nodes.max_devices`（1–64，默认 4）。已有绑定全部回填为已批准，状态不变；已有节点的上限取 4 与已登记设备数中较大的一个。某个节点已登记超过 64 台设备时，052 拒绝执行，不做任何修改。
- 部署顺序：**先在目标库执行 052，再同时发布 API 与 Worker。** 未执行时，新版本的绑定上报、领取、发题回执、失败上报和运营的节点 / 绑定接口（列表、停用、恢复、设备上限）在写入之前返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`，不产生任何修改；节点登记和令牌轮换仍然可用；告警和每日汇报照常生成，只是没有“待批准”一类。
- 发布之后，每新增一台模拟器或一个平台绑定，都要在后台批准一次；超过 4 台设备的电脑要先调高节点的设备上限。
- 在执行 052 和发布新版本之间，由旧版本登记的绑定没有批准记录：新版本上线后它们不能领取任务（领取请求不写入任何内容，判断“平台还有没有可用绑定”时也不算它们），下一次上报时变为待批准，需要批准一次。
- 回滚：先回退 API / Worker，再按需执行 `rollback/052`。回退代码后新绑定恢复为立即生效。回滚后再次执行 052 时，当时库里的全部绑定（包括回滚前待批准的）都会被回填为已批准，重新执行前先处理这些绑定。

**现状**

- 源码和测试已完成，`dotnet build Jogeoai.slnx` 0 错误。不连数据库的定向测试通过；命令与数量见 [verification.md](.trellis/tasks/archive/2026-12/11-27-sec-app-node-binding-approval/verification.md)。
- **052 已在本机执行**：六个隔离测试库（root，随 001–052 一起执行）和本机开发库 `jogeoai`（2026-11-27，用应用账号，不是 root；执行前备份 `.backups/jogeoai-db-pre-052-20261127-220615.sql.gz`）。其他库没有执行（目前还没有生产库）。
- 本机 `jogeoai` 执行 052 前的只读核对：1 个节点（active）、2 台不同设备、12 条绑定，全部 active。执行后：两列和 CHECK 都存在；这个节点 `max_devices = 4`；12 条绑定仍是 `active`，全部已批准（`approved_at = created_at`），待批准 0 条；没有残留的存储过程。
- **SQL 用例已在隔离库运行**（绑定审批、设备上限及其并发、未批准绑定的隔离、心跳上限、告警分类、052 的回填 / 重放 / 回滚）：全部 `App*` 测试类加 `CollectorSessionPoolSqlTests` 共 457 项，首次运行 456 通过、1 失败。失败的是 `AppChannelMigrationTests.NewTablesCarryTheAgreedDefaultsAndConstraints` 里一处原有的、依赖执行顺序的断言：它期望绑定间隔是 049 的默认值 300 秒，而迁移 050 把它改成 100 秒，表上是哪个值取决于回滚重放用例是否先运行。断言改为两个值都接受，并在测试库重新执行 050 之后，完整运行 457 通过、0 失败、0 跳过。052 的迁移用例（回填、重放、回滚）用应用账号通过。
- 本机 5260 API 和 Worker 已于 2026-11-27 22:07 用新构建重启，健康检查为 200。在 5260 上用 HTTP 核对过：`/internal/collector/app/leases` 不带令牌返回 401；`GET /api/v1/sites/{siteId}/app-collection/status` 经 Development 的 `X-Tenant-Id` 兼容桥返回 200；管理端 `collector-app` 接口没有会话返回 401。
- 本机已用临时系统管理员会话验证（2026-11-27）：节点列表 `maxDevices = 4`；12 条绑定全部 `active`、`approvalPending = false`、`approvedAt` 有值；告警含 `pendingApprovalBindings`（0 条）；`max-devices` 的越界返回 400、低于已登记设备数返回 409、无会话返回 401。
- 没有在运行态验证的：`max-devices` 的成功写入、非管理员会话的 403；真实采集节点遇到待批准绑定和 `device_limit_exceeded` 时的表现，也就是“采集端不需要升级”。
- 前端类型没有重新生成（新接口和新字段见 [App 渠道说明](docx/app-channel.md) 4.1、4.2、4.6 节）。

**仍然存在的风险**

- 持有令牌的人仍然可以用**已批准的设备**领取任务、提交伪造的回答，或者在领取后上报 `challenge_required` 等失败让任务终止。这是采集端固有的信任边界；影响范围现在受设备数和每台设备 100 秒的发送间隔限制，不能再靠虚报设备放大。
- 待批准的绑定仍然占用“平台 + 账号代号”的唯一键，可以抢先占用账号代号。数量受“设备上限 × 平台数”限制，运营能在告警里看到。
- 设备冷却仍然从节点自报的发送时间算起。
- 已批准但被运营停用的绑定，它的失败上报仍然计入验证熔断（原有行为，这次没有改）。

详见 [App 渠道说明](docx/app-channel.md) 第 0 节与 4.2 节、[部署说明](docx/deployment.md) 3.1 节，规范见 [.trellis/spec/backend/app-channel.md](.trellis/spec/backend/app-channel.md)。

## 新增提问 / 新增模型后的立即采集（2026-11-12，源码与本机接口已核对，端到端待验收）

`11-11-prompt-list-models-instant-collect` 的后端代码已存在，5260 OpenAPI 已包含 `PromptView.instantCollection`、`PromptImportResult.createdPromptIds` / `instantCollection` 和立即采集状态类型。新增提问与给已有提问增加模型会尝试触发采集；保存成功不等于采集成功。合同与证据边界见 [提问管理说明](docx/question-management.md#立即采集增量2026-11-12-核对)。本轮没有创建提问、调用 Provider、扣积分或重跑代码测试，任务尚缺验收记录，不标为功能验收完成。

## 团队默认监控配置：跟随与单独配置（2026-11-11，本机已部署并真实验收）

Trellis `11-11-team-monitoring-config`（子任务 `-api` / `-web`）。后端支持一份团队默认监控配置（模型 × 回答模式 × 频率），品牌默认跟随，可单独配置并恢复跟随；保存团队默认配置时同一事务内同步到所有跟随品牌。新增 `GET|PUT /api/v1/team/monitoring-config`、`POST /api/v1/team/monitoring-config/estimate`、`POST /api/v1/sites/{siteId}/targets/follow-default`，`SiteTargetsView` 增加 `followsTeamDefault`，公开的品牌目标 PUT 保存后品牌变为单独配置。12 月 1 日起前端 `/team/monitoring` 只提供品牌配置，后台仍保留团队默认读写与恢复跟随接口。依赖迁移 048：本机 `jogeoai` 于 2026-11-11 备份后用 root 执行（`site_targets` 校验和不变；主团队 4 个品牌两两不同，默认取基线、全部单独配置；其余 3 个单品牌团队跟随），5260 API 已重启并用临时 owner 会话在单品牌验收团队走通读写，Worker 未运行、未改动。用法、归类规则、部署与回滚见 [团队默认监控配置说明](docx/team-monitoring-config.md)，证据见 [verification.md](.trellis/tasks/archive/2026-12/11-11-team-monitoring-config-api/verification.md)。

## 品牌监控模型配置：回答模式 × 采集频率（2026-11-09，本机已部署；2026-11-11 真实时隙已核对，优联已恢复原配置）

Trellis `11-09-brand-model-modes`。047 上线时，品牌管理里原来的「单独配置监控目标」弹窗改为「{品牌名}大模型监控」矩阵：每个模型一行，列为「快速回答」和「深度思考」，每个单元格单独勾选并选择采集频率（2次/天、1次/天、每2天1次、1次/周）。055 起已增至五档（含 3 天 1 次），现行页面对所有勾选项使用通用频率。每日监控的计划、时隙展开、积分预留与结算，以及 Worker 下发的思考参数，都改为按「模型 × 回答模式 × 频率」计算。用法、能力表、积分口径和回滚步骤见 [品牌监控模型配置说明](docx/brand-monitoring-config.md)，前端改动见 Jogeoai.web README，命令与证据见 [verification.md](.trellis/tasks/archive/2026-12/11-09-brand-model-modes/verification.md)。

- **迁移**：[047](db/migrations/047_answer_mode_frequency.sql) 只做加法，可重复执行：
  - `site_targets` 新增 `answer_mode`（NULL 表示 Provider 默认模式）、`frequency`（默认 `daily`）、`frequency_anchor`（DATE）。
  - `visibility_checks` 新增 `answer_mode`（NULL 表示历史检测，模式未知）。
  - 新增 3 个 CHECK（`ck_site_targets_answer_mode`、`ck_site_targets_frequency`、`ck_visibility_checks_answer_mode`）。**不改任何索引**：005 起的唯一键 `(run_id, prompt_id, run_target_id, sample_index)` 已经能区分同一模型的两种模式，因为非默认模式的目标键带 `|mode` 段，是另一个 run target。
  - 主计划 `jogeoai:auto-prompt-monitoring:v1` 从 09:00 改为 09:01，`next_slot_at` 同步顺延 1 分钟，避免在 09:00–09:01 之间迁移时当天多出一个 `T0901` 时隙。只更新 `local_time='09:00:00'` 的行，重放时不会再次顺延；停用的计划（`next_slot_at` 为 NULL）只改时刻。
  - 回滚见 [rollback/047](db/migrations/rollback/047_answer_mode_frequency_rollback.sql)。以下任一情况存在时拒绝执行（SIGNAL），且不做任何修改：启用的凌晨计划、`answer_mode` 非空的目标、`frequency <> 'daily'` 的目标。检查通过后，主计划改回 09:00（`next_slot_at` 减 1 分钟），删除 CHECK 和新列。`visibility_checks.answer_mode` 的记录会随回滚丢失。完整步骤见说明文档「回滚」。
- **兼容**：迁移后，存量目标都是默认模式 + 1次/天。默认模式的目标键与旧键逐字节相同，因此提问平台范围（042）、计划快照、`SelectionHash`、首轮键和运行请求哈希都不变。约束：各 Provider 的 `DefaultAnswerMode` 发布后不能修改，否则键的含义会变。未执行 047 的库：读取时按默认模式 + daily 处理，写入默认模式 + daily 照常；写入非默认模式或非 daily 返回 503 `ANSWER_MODE_SCHEMA_NOT_MIGRATED`（这条退化路径只做过代码审查，没有在未迁移的库上实测）。
- **部署顺序**：先在目标库执行 047（root，mysql 客户端加 `--default-character-set=utf8mb4`），再**同时**发布 API 与 Worker，最后发布前端。旧 Worker 不认识 `answer_mode`，会按 Provider 全局配置的思考参数采集，记录的模式就会错。不支持新旧 Worker 滚动并存。
- **接口**：
  - 目标目录 `CollectionTargetView` 新增 `supportedAnswerModes`、`defaultAnswerMode`。
  - 站点目标 `SiteTargetsView.items[]` 新增 `answerMode`、`frequency` 和只读的 `frequencyAnchor`；`SiteTargetWrite` 新增可选的 `answerMode`（省略表示默认模式）和 `frequency`（省略表示 `daily`）。
  - PUT 请求体新增 `scope`：`all`（默认，与旧行为一致）或 `monitoring`（只替换 `monitoringEligible=true` 的目标，国内网页采集目标保持原样，新弹窗使用这个值）。`expectedVersion` 冲突仍返回 409。
  - 新增错误码：400 `ANSWER_MODE_UNSUPPORTED`（模型不支持该模式）、`FREQUENCY_INVALID`、`DUPLICATE_TARGET`、`MONITORING_TOO_LARGE`（启用的监控单元格超过 20 个）、`TARGET_NOT_ALLOWED`（`scope=monitoring` 时提交了不可监控的目标）、`INVALID_TARGETS`（`scope` 取值未定义）；503 `ANSWER_MODE_SCHEMA_NOT_MIGRATED`。未知的字符串枚举值（如 `"frequency":"hourly"`）在 JSON 绑定阶段就返回通用 400，不带 `FREQUENCY_INVALID`。
  - 新增 `POST /api/v1/sites/{siteId}/targets/estimate`：按草稿目标（不落库）返回 `weeklyChecks` / `weeklyCredits`、下一轮（00:05 或 09:01 中较近的一轮，已按频率过滤）的 `nextSlotChecks` / `nextSlotCredits` / `nextSlotAt` / `nextSlotKind`、逐单元格的 `cells[]`、`balance` / `shortfall`（余额不足不阻断）和 `blockers`。viewer 返回 403。
  - Check 视图、监控列表行、回答详情和 run 汇总中的 target 条目新增 `answerMode`（`fast` / `deep`；历史检测为 null）。本任务没有加 `answerMode` 筛选参数，MCP（044）的输出也没有改。
- **调度**：
  - 09:01 主计划（品牌时区）：每个时隙只包含当天到期的单元格。1次/天每天都到期；每2天1次从锚点日起隔一天到期；1次/周在与锚点相同的星期几到期；2次/天也包含在 09:01 这一轮。
  - 00:05 凌晨计划 `jogeoai:auto-prompt-monitoring:night:v1`：只包含 2次/天的单元格。品牌有 2次/天的单元格时创建或启用，没有时停用。站点目标 PUT 提交后立即对账（失败只记日志，时隙前的懒对账兜底）；没有主计划时不创建；不补首轮。凌晨的 run 不会让当天 09:01 被判为「已跑过」。
  - 某个时隙没有到期的单元格时，时隙记为 `skipped`，`skip_code=MONITORING_NOT_DUE`，不建 run、不预留积分。
  - 锚点日期在目标首次启用，或频率改为每2天1次 / 1次/周时写为保存当天。日期按**主计划的时区**计算（品牌改时区后主计划时区不会跟着变，所以不用品牌时区）；没有主计划时用品牌时区。保存当天的 09:01 如果已经过去，不会补采。
  - 修改从下一个未冻结的时隙开始生效；已冻结或运行中的轮次不变。
- **Worker**：每条新检测的 `answer_mode` 写入解析后的非空模式。DeepSeek、豆包、PackyAPI 三个 Worker 把它传给 adapter，adapter 只覆盖 `thinking` / `reasoningEffort`；`requestMode`、搜索来源、`maxToolCalls`、超时仍取 Provider 全局配置。管理员诊断接口（Provider test）不传模式，仍按全局配置。默认模式下的请求体与迁移前逐字节一致（单测锁定）。Cloro 不变。
- **能力表**（阶段 0 真实探测 8 次 + Cloro 文档查阅，见 [answer-mode-probe.md](.trellis/tasks/archive/2026-12/11-09-brand-model-modes/research/answer-mode-probe.md) 与 [cloro-modes.md](.trellis/tasks/archive/2026-12/11-09-brand-model-modes/research/cloro-modes.md)）：

  | 模型 | 快速回答 | 深度思考 | 默认模式（= 迁移前的实际行为） |
  |---|---|---|---|
  | ChatGPT / Perplexity / Copilot / Gemini / Google AI Mode / Google AI Overview（Cloro） | ✓ | — | 快速（Cloro 请求体没有模式参数） |
  | DeepSeek | ✓ | ✓ | 快速 |
  | 千问 | ✓ | ✓ | 快速（深度模式实测仍会联网搜索） |
  | Kimi | ✓ | ✓ | 快速 |
  | 豆包 | ✓ | ✓ | **深度**（现网 messages 模式未关思考；快速 = `thinking=disabled`，只在 messages 模式下可用） |
  | 元宝 | — | ✓ | **深度**（hy4 关闭思考后仍会推理） |
  | 智谱清言 | ✓ | — | 快速（low / high 两档单样本区分不出差异，用户 2026-11-09 决定只开放快速） |

  062 之前最多可勾选 16 个 API 计划单元格，062 为两个 Google 引擎各增加一个安卓单元格，共 18 个，不超过每轮 20 个目标的上限。
- **验证**：`dotnet build Jogeoai.slnx` 0 错误。阶段 1–4 的完整定向过滤器在隔离库 `jogeoai_answer_mode_20261109`（现已删除）上通过 765、失败 0、跳过 0（`AnswerModeSqlTests` 5 个用例实际执行）。047 在同一隔离库验证了执行、重放、三种拒绝回滚、成功回滚和重新应用。Swagger 在临时 5281 实例核对了中文说明。
- **本机部署（2026-11-09）**：备份 `~/jogeoai-backups/jogeoai-before-047-20261109-162452.sql.gz` 后，用 root 对 `jogeoai` 执行 047。对比基线，只有 4 个主计划从 09:00 / next 01:00 UTC 改为 09:01 / 01:01 UTC，version +1；计划快照、目标键、提问平台范围的哈希和各表行数都不变；33 条目标都是 NULL 模式 + daily。5260 API 和完整 Worker 用 `./scripts/run-local.sh api|worker` 在 Claude 终端页签 c1 / c2 重启为新构建（16:25），`/health/live`、`/health/ready` 200。
- **已验证**：
  - AC-9（存量不变）：新 API 上 `prompt-monitoring/estimate` 和计费视图与旧构建完全一致，四个品牌每轮 18 / 1 / 4 / 80 次检测；新的 `targets/estimate` 每周 126 / 7 / 28 / 560 次，正好是每轮的 7 倍，下一轮都是 2026-11-10T01:01Z（main）。重启后 SQL 基线与 047 执行后相同，自动对账没有改动快照。
  - AC-10（按模式下发参数）：优联手动采集 run `1b0b2d6f-…`，DeepSeek fast + deep 各 1 条检测，都成功。fast 使用与站点旧键相同的 run target 键，0 个推理块，1961 字，19 条引用；deep 使用带模式段的新键，4 个推理块，3868 字，50 条引用。`GET /visibility-runs/{id}/checks` 返回的 `answerMode` 分别为 fast / deep。当时的手动采集不扣积分。当前手动创建真实采集会预留监控积分，按检测结果结算。
  - AC-3 / AC-6（真实时隙）：11-09 把优联临时改为观察配置 version 23（DeepSeek 深度 2次/天、Google AI Overview 1次/周，锚点都是 2026-11-09 周一）。00:05 凌晨轮：11-10 和 11-11 两轮都只有 DeepSeek 深度 10 次，预留并结算 100 积分。09:01 主轮：11-10 因 Worker 未运行没有生成时隙，Worker 在 11-11 本地 11:03 恢复后，把它合并进 `20261111T0901` 补跑（`missed_slots=1`）。该轮 80 次检测，没有 AI Overview（周三未到期），DeepSeek 深度和快速各 10 次，没有被 `INITIAL_RUN_ALREADY_EXECUTED` 跳过。21 次失败都来自上游：Copilot `CLORO_MODEL_UNAVAILABLE`、Packy 千问 `PACKY_REQUEST_FAILED`，以及 1 次 ChatGPT `CLORO_TASK_FAILED`。结算 600 积分、释放 200 积分；Cloro 任务提交后即结算，所以那次 ChatGPT 失败也扣了积分。
  - 恢复（2026-11-11 19:01）：按 `.trellis/tasks/archive/2026-12/11-09-brand-model-modes/research/youlian-targets-v22-before-observation.json` 调用 `PUT /sites/{id}/targets`（scope=monitoring），恢复后为 configVersion 24。凌晨计划随即停用（enabled=0，`next_slot_at` 为 NULL）。主计划对账后为 10 个提问 × 8 个目标、每轮 80 次 / 800 积分，与迁移前一致。DeepSeek 深度目标行保留，但已停用。按 048 规则，优联仍是「单独配置」。
- **未验证 / 进行中**：
  - 「同一本地日已有 00:05 run，09:01 仍不被跳过」：11-11 的补跑中，主计划 run 比凌晨 run 先创建，所以这个顺序没有在真实运行中出现过。目前只有隔离库 SQL 测试 `AnswerModeSqlTests.SlotsFilterCellsByFrequencyAndNightRunsDoNotSkipTheMainSlot` 覆盖。
  - AC-5：没有在 3001 真实 API 预览中打开弹窗，核对预估与保存后的计划是否一致；弹窗只在测试数据中走查过。
  - 需要其他环境变量的隔离 SQL 套件没有跑：`CollectionScheduleSqlTests` 的既有用例（`JOGEOAI_STAGE1_TEST_CONNECTION` / `JOGEOAI_PROMPT_SCOPE_TEST_CONNECTION`）、`DashboardAnalyticsSqlTests`（`JOGEOAI_DASHBOARD_TEST_CONNECTION`）。看板把同一模型的两种模式按 Provider + 引擎 + 地区合并，这条 SQL 路径没有执行过。
  - 品牌改时区后的真实时隙；未执行 047 的库上的退化路径；其他运行库都没有执行 047。
- **已知限制**：
  - `prompt-monitoring/estimate` 的「每轮」仍按全部单元格计算（1000 次检测上限要按所有单元格同时到期来判断），其中的 `shortfall` 是上限值。弹窗使用的是按频率计算的 `targets/estimate`。
  - 计费视图（GET / POST `prompt-monitoring` 的 billing）按下一个 09:01 时隙过滤，不包含 00:05 那一轮。
  - `prompt-monitoring` 视图的「最近一轮」只看首轮和主计划的 run，不显示凌晨 run。
  - 文章工作台（`ArticleStudioService`）的目标快照里，同时开两种模式的模型会出现两次。这只影响上下文文字，不影响哈希和计费。
  - `CollectionPreviewView.targets[].frequency` 总是 daily；手动采集不看频率。
  - 11 月 9 日的测试记录：`MonitoringAnswerApiTests.SwaggerDetailDeclaresOnlyTheRequiredSnapshotAndOptionalMonitoringFilters` 因口碑下钻新增的 `termPolarity` 参数而失败（早于本任务，与本任务无关）。
- **测试数据（2026-11-09 已清理）**：经用户确认，隔离库 `jogeoai_answer_mode_20261109` 已删除，并撤销了应用账号对它的授权；其他库和数据卷没有改动。重跑 SQL 测试需要按测试说明新建隔离库。本机 `jogeoai` 中仍保留 AC-10 手动采集 run `1b0b2d6f-…` 的两条检测，以及观察期间的真实 run 和积分记录（11-10 / 11-11 凌晨轮，11-11 主轮）；优联已于 11-11 恢复原配置。

## MCP 只读访问（2026-11-04，本机已部署）

> 已由「国内平台主备渠道」取代（未发布）：采集数据的工具改为平台口径，去掉 `provider`、`source`、`device`、`collectionScope`。

Trellis `11-04-collection-mcp-endpoint`（父任务 `11-04-split-deploy-collection-mcp`）。新增 `/mcp`（Streamable HTTP 无状态，`ModelContextProtocol.AspNetCore` 2.3.1），供外部 bot 用团队签发的只读令牌查询品牌、监测提问、监测记录（回答 + 引用 + 搜索词）、可见性、声量和引用域名。11 月 4 日版本包含 8 个工具，12 月 3 日新增跨渠道汇总 `get_collection_analytics` 后，当前源码共注册 9 个只读工具。令牌由 owner / admin 通过 `/api/v1/mcp-tokens` 签发、列出、吊销，库内只存 SHA-256 哈希；`/mcp` 不接受 Cookie 或会话 Bearer，每个令牌每分钟 60 次。接入方式、工具、错误码和已知限制见 [MCP 访问说明](docx/mcp-access.md)。

- **迁移**：[044](db/migrations/044_mcp_access_tokens.sql) 只新增 `mcp_access_tokens` 表，可重复执行。先执行 044 再发布 API，Worker 不受影响；未执行时 `/mcp` 和令牌接口返回 503 `MCP_SCHEMA_NOT_MIGRATED`。回滚见 [rollback/044](db/migrations/rollback/044_mcp_access_tokens_rollback.sql)，存在启用令牌时拒绝执行。
- **本机部署（2026-11-04）**：备份 `~/jogeoai-backups/jogeoai-pre044-20261104-134526.sql.gz` 后用 root 对 `jogeoai` 执行 044（重放两次无副作用）；5260 API 用 `./scripts/run-local.sh api` 在终端页签 c1 重启为新构建，`/health/live`、`/health/ready` 200。Worker 未重启（不受影响）。真实验收：签发 / 列表 / 吊销、8 个工具、同快照下记录详情与 `/api/v1` 一致、站点和团队越权、会话 / Cookie / 吊销 / 过期令牌 401、第 61 次请求 429；测试令牌与临时会话已删除。
- **验证**：`dotnet build Jogeoai.slnx` 通过；`dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~Jogeoai.Tests.Mcp"` 67 通过、3 跳过（`McpTokenStoreSqlTests` 需隔离 `_test` 库，未跑）。同时运行的 `MonitoringAnswerApiTests.SwaggerDetailDeclaresOnlyTheRequiredSnapshotAndOptionalMonitoringFilters` 失败，原因是 11-02 新增的 `termPolarity` 参数，此为 11 月 4 日的结果；当前测试断言已包含该参数。
- **前端**：Jogeoai.web 已从 5260 重新生成 `src/types/generated/api.ts`（只新增 `/api/v1/mcp-tokens`），未做页面。

## 品牌知识库维度列表（2026-11-03，本机已部署）

Trellis `11-03-brand-knowledge-dimensions`。「品牌信息」页由「文件资料 / 产品信息」两页签改为按 6 个维度（品牌介绍、核心卖点、目标人群、差异化优势、产品/服务、常见问题）的品牌知识库：每条 = 维度 + 标题 + 内容（≤2000 字），每品牌最多 50 条；支持「从网址识别」把一个网页拆成多条候选、勾选后批量保存。条目进入知识库检索，写稿与 AI 推荐监测问题都会读取。用法、接口与错误码见 [品牌知识库说明](docx/brand-knowledge.md)，前端改动见 Jogeoai.web README。

- **迁移**：[043](db/migrations/043_brand_knowledge_items.sql) 新增 `brand_knowledge_items`、`brand_knowledge_extract_jobs`；唯一的非加法改动是 `knowledge_documents.source_kind` 允许 `item`。数据段把 `approved` 产品迁为「产品/服务」条目，沿用产品 UUID 并接管原产品文档，已冻结的写稿快照不受影响。043 可重复执行，末尾输出迁移报告。
- **部署顺序**：先执行 043（`--default-character-set=utf8mb4`），再发布 API 与 Worker（新增 `KnowledgeItemSyncWorker`、`KnowledgeExtractWorker`），最后发布前端。新构建的品牌研究入队、产品识别频控和旧产品写接口都会读新表，**未执行 043 不能重启新构建**。回滚：先回滚前端，再回滚 API / Worker，最后视需要执行 [rollback/043](db/migrations/rollback/043_brand_knowledge_items_rollback.sql)；存在 `source_kind=item` 的文档时回滚脚本拒绝执行。
- **接口**：`/api/v1/sites/{siteId}/knowledge/items`（GET / POST / PATCH / DELETE）与 `/knowledge/extract-jobs`（发起、`current`、轮询、`cancel`、`save`、`discard`）。网址识别不扣积分，每租户每日 50 次，与产品识别共用；保存候选单事务完成。`article-generation/options.products` 改为列出「产品/服务」条目；`brand-research` 把条目作为 `knowledge:` 证据，无官网、无描述但有条目的品牌也可发起。产品信息接口、知识库文件上传接口和 `knowledge/links` 在 OpenAPI 中标记 deprecated（新增 `ObsoleteOpenApiOperationTransformer`），已迁移产品的写操作返回 409 `PRODUCT_MIGRATED`；旧文档接口不能修改条目文档（409 `KNOWLEDGE_DOCUMENT_MANAGED_BY_ITEM`）。
- **验证**：`dotnet build Jogeoai.slnx` 0 错误；定向测试 225 通过、0 失败、2 跳过（需真实网关 / 另一任务专用库），连续 3 次稳定；前端定向测试 93/93、`vue-tsc -b`、生产构建通过。043 在隔离库 `jogeoai_knowledge_test_20261103` 实测执行、重放与回滚（该库已于 2026-11-03 删除）。命令与结果见 [verification.md](.trellis/tasks/archive/2026-11/11-03-brand-knowledge-dimensions/verification.md)。
- **本机部署（2026-11-03）**：备份 `~/jogeoai-backups/jogeoai-pre043-20261103-183012.sql.gz` 后，用 root 对 `jogeoai` 执行 043，优联 3188DH 迁为条目；5260 API 和完整 Worker 用 `./scripts/run-local.sh api|worker` 在终端页签 c1 / c2 重启为新构建，`/health/live`、`/health/ready` 200，Worker 启动后立即把 3188DH 同步为文档第 2 版。经用户同意停用了 3188DH 的网页链接资料。真实链路：检索只命中条目文档；新增 / 编辑 / 删除 4 / 4 / 2 秒反映到检索；无官网研究在有品牌介绍条目时生成 10 个问题并引用条目；写稿产品选项与素材预览正确。
- **网址读取（2026-11-03 晚）**：直接读取失败或正文不足 200 字时，对公开域名改用 Luna `web_search` 联网读取（同站引用校验、失败重试 1 次）；开发环境新增 `ArticleSource:AllowFakeIpRange`（仅 Development 生效，两份 `appsettings.Development.json` 已打开）放行 Clash fake-ip 198.18.0.0/15，本机写稿工作室与品牌研究的网页抓取一并恢复。真实验收：4188KH 产品页直接读取成功，2 条候选。模型联网读取对该站点间歇性超时，兜底不保证成功。
- **未验证**：真实文章生成（扣积分）；其他运行库未执行 043。
- **测试数据（2026-11-03 已清理）**：验收用条目、文档及其版本 / 分片 / 向量 / 存储文件、识别任务、研究任务、素材预览和临时会话已删除；本机优联当前只有 3188DH 一条知识。

## 新增监测问题弹窗与按提问平台范围（2026-11-03，本机已部署）

Trellis `11-03-prompt-create-wizard`。「用户提问」页的「创建提问」改为「新增监测问题」弹窗（AI 推荐 / 核心词拓展 / 批量导入 → 选择 AI 平台 → 看预估积分后一次创建），每条提问可以单独保存 AI 平台范围；每日监控的检测数、预留和逐条积分项都按「每条提问 × 它的有效平台」计算。前端改动见 Jogeoai.web README，契约见 [.trellis/spec/backend/prompt-target-scope.md](.trellis/spec/backend/prompt-target-scope.md)。

- **迁移**：[042](db/migrations/042_prompt_target_scopes.sql) 只做加法：`prompts.target_scope`（`all|custom`，默认 `all`）、`prompts.creation_source`（`manual|ai_recommend|keyword_expand|batch_import`，历史行为空）、新表 `prompt_target_scopes`（按 `CollectionIdentity.TargetKey` 保存 custom 提问选中的平台，删除提问时级联删除）。custom 的有效平台 = 所选平台 ∩ 品牌当前启用且可监控的目标；交集为空时该提问本轮不采集，不回退为全部平台。042 可重复执行。未执行 042 时，不带平台范围的读写照常（读取回落为 `all`），带平台范围或来源的写入返回 503 `PROMPT_TARGET_SCHEMA_NOT_MIGRATED`。
- **部署顺序**：先在目标库执行 042（mysql 客户端加 `--default-character-set=utf8mb4`），再**同时**发布 API 和 Worker，最后发布前端。旧 Worker 会忽略计划快照里的 `promptTargets`，按全部提问 × 全部目标采集并扣费。回滚顺序：先回滚前端，再回滚 API / Worker，最后视需要执行 [rollback/042](db/migrations/rollback/042_prompt_target_scopes_rollback.sql)。只要还有 `target_scope='custom'` 的提问，回滚脚本就拒绝执行；需要先经确认把它们恢复为 `all`。回滚会丢失平台范围和来源记录。
- **兼容**：没有 custom 提问时，计划快照 JSON、`SelectionHash`、首轮键、运行请求哈希、`total_checks`、预留和账单视图与改动前逐字节一致（旧值写死在 `CollectionIdentityTests`）；`/prompts/import` 旧请求的幂等哈希也不变。
- **接口**：
  - `POST /api/v1/sites/{siteId}/prompts/batch`：请求体 `{rows, targetKeys?}`，幂等键放在 `Idempotency-Key` 请求头。每行可带 `groupId` 或 `groupName`（二者互斥；按规范化名称归入已有分组，或在同一事务里新建，同一批中同名只建一次）、`brandedStatus`、`source`。以下任一校验失败整批回滚，不留下空分组：套餐上限（409 `PLAN_LIMIT_EXCEEDED`）；每品牌 200 个问题、每轮 1000 次检测、20 个目标（400 `MONITORING_TOO_LARGE`）；平台校验（400 `PROMPT_TARGET_INVALID`）。同一个键配不同请求体返回 409 `IMPORT_IDEMPOTENCY_CONFLICT`。
  - `/prompts/import`、`/prompts/import-preview`：仍是行数组 + 请求头，行新增上述四个可选字段；预览行新增 `groupResolution`（`existing|create|none`）和 `groupId`。
  - `POST /api/v1/sites/{siteId}/prompt-monitoring/estimate`：请求 `{newPromptCount（0–200）, targetKeys?}`，返回当前、新增和合计的每轮检测数与积分，以及余额、`shortfall` 和 `blockers`（`MONITORING_TOO_LARGE`、`PLAN_LIMIT_EXCEEDED`、`MONITORING_TARGETS_REQUIRED`；余额不足只体现在 `shortfall`，不阻断）。计算与每日计划使用同一检测矩阵和计划采样数；viewer 返回 403。
  - `POST /api/v1/sites/{siteId}/prompt-suggestions/keyword`：输入核心词（修剪后 1–20 字），返回 5 条行业词 + 5 条品牌词候选，排除已有提问；不足时补生成 1 轮，仍不足返回 `partial=true`。每用户每分钟 6 次（429 `RATE_LIMITED`），不落库、不扣积分。复用研究 Provider 配置，单次模型调用最长 45 秒；未配置返回 503 `PROMPT_SUGGESTION_NOT_CONFIGURED`，失败返回 502 `PROMPT_SUGGESTION_FAILED`，参数错误返回 400 `KEYWORD_INVALID`。AI 推荐直接复用 `brand-research`，不扣积分，也不写引导草稿。
  - `POST /api/v1/sites/{siteId}/prompt-suggestions/quick`、`POST /api/v1/sites/{siteId}/competitor-suggestions`（2026-11-11，引导第 3/4 步）：只用品牌名称/别名/介绍/主域名，一次模型调用同步返回约 8 行业词 + 2 品牌词问题、最多 10 个竞品（剔除品牌自身与已有竞品）；同一限流，不落库、不扣积分；Provider 首个最多 20 秒、总预算 28 秒，超时 504 `*_TIMEOUT`。本机三个品牌实测 7–12 秒。引导不再创建 `brand-research` 任务。详见 [注册引导说明](docx/registration-onboarding.md)。
  - 提问创建与 PATCH 新增 `targetKeys`。PATCH 中省略表示不变，`[]` 或 `resetTargetScope=true` 表示恢复全部平台；范围变化只递增 `configVersion`，不新建提问版本。`PromptView` 新增 `targetScope`、`targetKeys`（只在 custom 时返回）和 `creationSource`；`CollectionTargetView` 新增 `targetKey` 和 `monitoringEligible`（国内网页采集目标为 false）；计划 API 的 `CollectionScheduleSelection` 新增 `promptTargets`；`PromptMonitoringBillingView` 新增 `checkCount`。
- **验证**：`dotnet build Jogeoai.slnx` 0 错误。定向测试命令、结果和三道评审门的记录见 [verification.md](.trellis/tasks/archive/2026-12/11-03-prompt-create-wizard/verification.md)。隔离库 `jogeoai_prompt_scope_20261103` 执行了 001–042，042 重复执行、回滚后重新应用均成功；custom 范围的运行展开与预留、批量创建等 SQL 用例在该库实际执行（该库已于 2026-11-03 删除，重跑需按测试说明新建）。
- **本机部署（2026-11-03）**：备份 `~/jogeoai-backups/jogeoai-pre042-20261103-092155.sql.gz` 后，用 root 对 `jogeoai` 执行 042，41 条未归档提问均为 `all`。5260 API 和 Worker 用 `./scripts/run-local.sh api|worker` 在终端页签 c1 / c2 重启为新构建，`/health/live`、`/health/ready` 200，OpenAPI 含 `/prompts/batch`。重启后对账多次，优联每日计划 v17（10 提问 × 9 目标 × 1 采样 = 90 次）没有变化。用真实弹窗（3002 预览，代理到 5260）验证：
  - 新增 0 条时预估 90 次 / 900 积分，与计划一致。
  - 核心词拓展调用真实模型，返回 5 + 5 条中文候选，耗时约 54 秒。
  - 用「两行一组」导入 2 条，只选 ChatGPT 和豆包，预估新增 4 次 / 40 积分；创建后库中两条均为 `custom`、`batch_import`，各有 2 行范围，分组在同一事务新建。计划对账为 v18（12 提问、2 条 `promptTargets`），账单视图 `checkCount=94`，estimate 为 94 次 / 940 积分。
  - 编辑其中一条改回全部平台后，`configVersion` 1→2，提问版本仍为 1，计划为 v19。
- **未验证**：带自定义范围的第一个真实每日时隙（2026-11-04 09:00 本地）的 `total_checks` 和预留积分；目前运行展开与预留只有隔离库 SQL 测试证据。AI 推荐、余额不足、限流和部分结果只做了夹具走查。未迁移的库上，不带新字段的写入只核对了代码路径（只读接口已在临时实例核对）。其他运行库未执行 042。
- **测试数据（2026-11-03 已清理）**：本机分组「E2E测试分组」及其 2 条提问、版本、平台范围行和导入幂等记录已删除，无孤儿行；优联每日计划快照恢复为当日基线（10 提问 × 9 目标，无 promptTargets）。本机当前没有 custom 提问。隔离库 `jogeoai_prompt_scope_20261103` 已删除并撤销应用账号授权。

## 专业版 20/20 与无官网品牌创建（2026-10-25，本机已部署）

新增 [031](db/migrations/031_pro_plan_brand_member_limits.sql) 将专业版目录调整为 **20 个品牌 / 20 位成员**，只修改这两项权益，不改积分、周期或其他套餐；套餐页显示目录额度，当前套餐另列已用数量。成员邀请仍未实现，本次只是额度、计数守卫及展示。

新增 [032](db/migrations/032_domainless_brands.sql) 支持官网为 SQL NULL 和创建请求幂等。新建品牌要求名称和介绍，官网可不填；`POST /api/v1/brands/recognize` 按品牌名称和官网经固定 Luna 联网搜索（`web_search`），结合介绍文字与可读网页返回可编辑建议和参考来源，网页读不到不再中止（2026-10-25，Trellis `10-25-brand-recognition-web-search`），不自动保存、不占品牌或积分。已有团队通过 `/team/brands/new` 独立创建；首次引导复用表单，无官网研究使用介绍文字，仍可手动选择提问后完成。

后端定向回归、前端 114 项定向测试、解决方案/前端构建及独立检查已通过；宽窄屏内存夹具确认了两个无官网品牌、新用量、识别取消和首次引导完成。用户随后授权本机部署，**031→032 已在备份后执行到 `jogeoai-mysql-1` / `jogeoai`，5260 API 与完整模式 Worker 已重启**；停写前后数据对比仅专业版品牌额度 5→20，成员仍为 20，其他套餐、余额、订阅周期和既有品牌未因迁移变化。API 健康与真实 OpenAPI 已核验，Worker 单独确认启动及原轮询任务恢复，不能仅由 API 健康推导 Worker 状态。**真实 Luna、隔离 SQL 并发/幂等与真实用户创建仍未验**；构建仍有既有 PKCS 依赖告警。发布顺序和契约见 [品牌创建说明](docx/brand-creation.md)，命令与本机证据见 [部署记录](.trellis/tasks/10-25-pro-plan-brand-onboarding/local-deployment.md) 和 [集成验证记录](.trellis/tasks/10-25-pro-plan-brand-onboarding/verification.md)，不代表其他环境已部署。

新前端已重新构建并在原 `http://127.0.0.1:3000` 重启，仍为 Vite 本地开发服务、同源 `/api` 代理到 5260，不是生产静态托管部署。首页/新路由/模块及匿名401代理检查通过，浏览器刷新可见登录页；当前没有可用登录会话，未伪造会话进行业务验收。见 [前端部署记录](.trellis/tasks/10-25-pro-plan-brand-onboarding/frontend-deployment.md)。

## 品牌口碑后端（2026-10-30 本机部署，11 月 2 日启用自动判定）

Trellis `10-30-reputation-backend`（父任务 `10-29-reputation-prd`）。新增情感事实、Worker 与聚合接口；前端页面属兄弟任务 `10-30-reputation-frontend`：`Jogeoai.web` 的 `/reputation`（品牌口碑）与回答记录页的口碑下钻已源码就绪，10 月 30 日在内存夹具（launch 配置 `jogeoai-web-fixture-reputation`，3014/5284）走查。11 月 2 日的真实后端指标与明细核对见下文，前端验收范围，见该仓库 README「品牌口碑」一节。

- **采集后自动判定（2026-11-02，Trellis `11-02-reputation-results-consolidation`，本机已启用）**：Worker 的 `appsettings.json` 改为 `Reputation:Worker:Enabled=true`、`AutoEnqueueSinceUtc="2000-01-01T00:00:00Z"`。每轮按提及分析完成时间升序最多登记 200 条，已发布 / 构建中版本里的历史回答自动补录，之后新采集的回答在提及分析完成后自动进入判定，不再需要 `POST reputation-jobs`。代码默认值（`ReputationSentimentWorkerOptions.Enabled=false`、`Program.cs` 的 `?? false`）不变，缺配置节时仍然关闭。**回滚**：设 `Reputation__Worker__Enabled=false` 后重启 Worker，已写入的判定保留。**成本**：其他运行库启用后同样会一次性补录全部历史有效回答，提及本品牌且没有可复用判定的回答会调用 gpt-6-luna，失败重试会增加调用数。本机 14:17 UTC 重启完整 Worker（Claude 终端页签 `worker`，日志 `/tmp/jogeoai-worker-20261102.log`），重启前没有被领取的采集任务。前 7 分钟新登记约 810 条、完成 96 条（未提及 60、模型判定 30），33 次调用共 96,361 输入 / 5,979 输出 token，无重试、无失败。全部补录于 14:58 UTC 前完成：882 个工作项全部 completed，0 failed；本轮未提及 524 条（不调模型），模型判定 286 次，共 830,423 输入 / 60,862 输出 token，无重试、无失败。已发布版本判定分布：未关联 566、正面 219、中性 70、未知 25、负面 2。真实接口核对（优联，2026-10-03 至 11-02）：已提及 297 条、已判定 273 条、判定中 0、失败 0，覆盖率 91.9%，健康度 89.2（优秀）；`monitoring/records?sentiment=pending` 为 0 条。同批前端改动见 Jogeoai.web README。
- **首次部署（2026-10-30）**：迁移 [038](db/migrations/038_reputation_sentiment.sql) 只新增 `reputation_check_work`、`reputation_check_sentiments`、`reputation_term_facts`、`reputation_analysis_jobs` 四张表，不修改旧表。2026-10-30 已用 root 在本机 `jogeoai` 执行 038（四表 InnoDB / utf8mb4，执行前无存活租约；未做备份，因只新建表），随后 5260 API 与 Worker 以当日构建重启，自动判定当时关闭（`Reputation:Worker:Enabled=false`），本次基线只覆盖该库。真实接口核对：优联站点近 8 天 367 条有效回答、144 条提及本品牌、0 条已判定，健康度为空、环比为样本不足，国内网页平台出现在 `platformsWithoutData`；`monitoring/records?sentiment=pending` 合计 144，与聚合一致。
- **分类器验证范围**：`LunaReputationSentimentClassifier` 使用 `gpt-6-luna` 与 `reputation-sentiment-v1`。10 月 30 日试运行和 11 月 2 日补录已记录真实网关的判定结果、调用次数及 token。独立标注样本的分类准确度仍待评测。
- **Worker 登记规则**（随项目发布的配置于 2026-11-02 启用自动登记，缺省值仍为关闭）：启用后，Worker 只登记提及分析完成时间不早于 `Reputation:Worker:AutoEnqueueSinceUtc` 的有效回答；该项为空时不自动登记。自 2026-12-08 起，每轮只按分析完成事件的序号登记新完成的回答（回看 2 分钟，`EnqueueOverlapSeconds`），全量登记改为启动时一次、之后每 9 分钟一次（`FullEnqueueIntervalSeconds`）兜底。新回答的登记延迟仍约 5 秒，没有新事件的资格变化最晚约 10 分钟登记。设 `Reputation__Worker__IncrementalEnqueue=false` 即恢复每轮全量。更早的历史回答通过 `POST /api/v1/sites/{siteId}/reputation-jobs`（`Idempotency-Key`）补录。未提及本品牌的回答直接写 `not_mentioned`，不调用模型。Provider 未配置时，已提及的回答保持待判定。最多尝试 3 次。缺表、未配置或 Provider 故障时，采集、提及分析和旧分析接口行为不变。
- **接口**：`GET /api/v1/sites/{siteId}/analytics/reputation?view=range|day` 返回 `ReputationSummaryView`。所有维度共用一个健康度函数：正面占比 × 100 + 中性占比 × 50，覆盖率不乘入分数。样本为 0 时健康度为空；少于 3 个样本标 `lowSample`，覆盖率低于 80% 标 `partialCoverage`，等级阈值为 80/65/50/35。平台按 provider + engine + captureMode 区分，热力图列与 `platforms` 一致，无数据平台放在 `platformsWithoutData`。`monitoring/records` 新增 `sentiment` 和 `term` 筛选，列表行与详情新增 `reputationSentiment`，与聚合使用同一状态归并。未执行 038 时：口碑接口及带口碑筛选的列表返回 503 `REPUTATION_SCHEMA_NOT_MIGRATED`；不带口碑筛选的列表照常返回，`reputationSentiment` 为空。
- **验证（2026-10-30）**：`dotnet build Jogeoai.slnx` 0 错误；`FullyQualifiedName~Reputation` 及受影响的监控记录、文档测试类全部通过。在临时库 `jogeoai_reputation_tmp_20261030a`/`b`（001–038，其中 a 连续执行 038 两次）和 `c`（001–037）上跑过隔离 SQL 测试，临时库已删除。契约见 [.trellis/spec/backend/reputation.md](.trellis/spec/backend/reputation.md)。
- **试运行（2026-10-30）**：Worker 新增 `--ReputationOnly=true` 模式，只注册口碑判定 Worker，可与正在采集的完整 Worker 并行，避免重启打断采集；为不覆盖运行中进程加载的 `bin`，用 `dotnet build src/Jogeoai.Worker --artifacts-path /tmp/jogeoai-reputation-artifacts` 构建后以 `dotnet <artifacts>/bin/Jogeoai.Worker/debug/Jogeoai.Worker.dll --ReputationOnly=true --contentRoot <同目录>` 启动。分类器每次调用记录模型、prompt/completion token 与耗时（不记正文）。优联站点当日 72 条回答经 `POST reputation-jobs` 补录：42 条未提及（不调模型），30 次模型调用共 127,461 输入 / 11,112 输出 token，无重试；结果正面 16、中性 4、负面 0、unknown 10（其中 9 条 `EVIDENCE_NOT_FOUND`，均含 Markdown 加粗、多数含表格，疑为依据片段与原文格式不一致），自动登记仍关闭。
- **依据容错匹配与 039（2026-10-30）**：依据片段先精确匹配，找不到时两侧忽略 `*`、`` ` ``、`|` 与空白再匹配（去格式后至少 6 字），偏移映射回原文；印象词计数同样回退。unknown 结果保留模型原始依据片段（≤ 400 字），写入迁移 [039](db/migrations/039_reputation_model_quote.sql) 新增的 `reputation_check_sentiments.model_quote`（039 已用 root 在本机 `jogeoai` 执行；未执行的库照常判定、只是不写该列）。`EVIDENCE_NOT_FOUND` 的 unknown 不再跨版本复用。只把当日 10 条 unknown 的工作项重置为 pending 并重判：10 次调用、35,753 输入 / 3,901 输出 token、无重试；8 条转为已判定（正面 +5、中性 +3），剩 2 条：1 条依据含 Markdown 链接 `[文本](URL)`（模型只引用链接文字），1 条正文未出现品牌、仅引用了品牌域名链接（`MENTION_DISAGREE`，模型判断合理）。当日结果：正面 21、中性 7、负面 0，健康度 87.5，覆盖率 82.4%。
- **情感因子分组（2026-11-02，Trellis `11-02-reputation-sentiment-factors`，当日源码与测试记录）**：`ReputationSummaryView.terms`（全局 Top 50）改为 `termGroups: { positive, neutral, negative }`，属于公开契约的破坏性变更，需要与 Jogeoai.web 同批发布。每个印象词只归入其主要极性一组；组内按该极性回答数、总贡献回答数、出现次数降序，再按 `termKey` 升序排列，各取 `ReputationRules.TopTermsPerPolarity = 10`。先分组再截断，回答数少的负面词不会再被正面词挤掉。词的提取、过滤与 `term` 下钻口径不变，无迁移。验证：`dotnet build Jogeoai.slnx` 0 错误；`dotnet test tests/Jogeoai.Tests --no-build --filter "FullyQualifiedName~ReputationProjectorTests|FullyQualifiedName~ReputationSqlTests"` 通过 13 项，`ReputationSqlTests` 3 项因未设置 `JOGEOAI_REPUTATION_TEST_CONNECTION` 跳过。随后经用户确认，用 root 在本机容器建临时库 `jogeoai_reputation_tmp_20261102`，依次执行 001–041（共 111 张表），把该库设为 `JOGEOAI_REPUTATION_TEST_CONNECTION` 后重跑同一过滤条件：16/16 通过，0 跳过；按词筛选的列表计数与分组后的因子回答数一致。临时库已删除。前端类型由临时 5280 实例导出 OpenAPI 后重新生成，该次验证未重启 5260。
- **情感因子按词极性下钻（2026-11-02，Trellis `11-02-reputation-term-polarity-drill`，当日源码与测试记录）**：`GET …/monitoring/records` 新增 `termPolarity=positive|neutral|negative`，只保留 `term` 以该极性出现的回答。它与回答整体判定 `sentiment` 相互独立，两者按且组合；在分页前筛选，参与 `totalCount` 与游标作用域（`:termPolarity:{极性}`）。
  - 只能与 `term` 一起使用：单独传或取值不支持返回 400 `INVALID_FILTER`。详情接口接受同一参数，只做相同校验，不改变详情内容。
  - 不带三项口碑筛选的请求仍走原 10 参数入口；单独传 `termPolarity` 也会进入口碑入口，因此会返回 400，不会被静默忽略。
  - 成员判定仍只用 `ReputationProjector.MatchesRecordFilter`（新增可选参数 `termPolarity`），因此情感因子的 `positiveAnswers` / `neutralAnswers` / `negativeAnswers` 等于同一快照下 `records?term=X&termPolarity=P` 的条数。接口重载 `IAnalyticsQueryStore.MonitoringRecordsAsync(..., sentiment, term, termPolarity, ct)` 新增一个位置参数。无迁移；前后端需同批发布，新前端打到旧后端会收到未知参数 400。
  - 验证：`dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~ReputationProjectorTests|FullyQualifiedName~ReputationApiTests"` 22/22 通过，新增分极性计数一致性、`termPolarity` 校验、游标作用域和详情校验用例。`ReputationSqlTests` 已补同口径断言并通过编译，但需要 MySQL 隔离库，本次未运行。前端类型由临时 5280 实例重新生成，实例已停止；该次验证未重启 5260。
- **部署顺序**：先在目标库执行 038（mysql 客户端加 `--default-character-set=utf8mb4`），再发布 API 与 Worker。完整 Worker 按 `Reputation:Worker:Enabled` 和 `AutoEnqueueSinceUtc` 决定是否自动补录以及补录起点。回滚：关闭 Worker、回退 API 即可，四张新表可保留。

## 文章创作后端管线（2026-10-30 本机部署并完成一次真实生成）

Trellis `10-30-article-studio-backend-pipeline`（父任务 `10-30-article-studio-two-step`，前端与编辑器后端属其他子任务）。新增 `GET /api/v1/sites/{siteId}/article-studio/prepare`、`POST .../article-studio/generations`（`Idempotency-Key`，预占 100）与 `GET .../article-studio/generations/{taskId}`，以及 Worker 中 `pipeline=studio_v1` 任务的六阶段管线（引用源 → 抓取 → 结构提取 → 联网搜索 → 应用要求 → 生成）。前端 `/content/studio` 已接入准备、提交和轮询。旧客户端仍可使用原向导接口。迁移 058 后，工作台结构提取、成文及旧向导写作均按配置的模型列表回退。生成单价抽为常量 `ArticleGenerationPricing.UnitPrice = 100`（价格不变）。

- **迁移**：[040](db/migrations/040_article_studio.sql)（任务加 `pipeline` / `include_competitors` / `optimization_goal`，`extra_requirements` 改 TEXT，新表 `article_generation_task_stages`、`article_generation_task_sources`；回滚见 [rollback/040](db/migrations/rollback/040_article_studio_rollback.sql)）。2026-10-30 已在本机 `jogeoai` 执行（备份 `~/jogeoai-backups/jogeoai-pre040-20261030-175332.sql.gz`；107 → 109 张表，业务行数不变，既有 5 个任务为 `legacy`），5260 API 与完整 Worker 已重启为新构建；未执行 040 的库上 studio 提交与轮询返回 503 `ARTICLE_STUDIO_SCHEMA_NOT_MIGRATED`，旧向导与 Worker 认领不受影响。部署顺序：先执行 040，再发布 API / Worker。
- **联网搜索**：阶段 4 复用 `deepseek-article` 凭据调用 DeepSeek Anthropic 兼容 Messages + `web_search_20250305`，只有该行 `web_search_enabled=1` 时才调用（默认 0，阶段显示「联网搜索未启用」并跳过，文章照常生成）。本机 2026-10-30 已用真实请求验证联网搜索，见下文 AC-A7、AC-A8。
- **验证**：`dotnet build Jogeoai.slnx` 0 错误；定向测试 89 项。2026-10-30 在隔离临时库（已删除）执行 001–040：040 重复执行、回滚两次、重新应用的完整 schema 比对一致；13 个 SQL 测试逐类串行两轮全部通过，并行整组一轮 89/89（另两轮出现夹具 `subject_terms` 建品牌间隙锁死锁，与 040 无关）。联网搜索：本机 `deepseek-article` 已开启 `web_search_enabled`，经用户批准做真实探测（`ArticleWebResearchLiveTests`，默认跳过），返回 6 次搜索、2778 字摘要、30 条带标题来源，请求与解析格式确认（AC-A7 通过；首次探测因报告目录缺失丢失结果，共调用 2 次）。真实链路（AC-A8 通过）：优联品牌提问「需要能通过多个弯或P弯…」开启竞品，6 阶段依次推进——高频引用源 12 条（11 引擎）、抓取 12 条全部失败（本机 Clash fake-ip 触发私网守卫，属环境问题）、结构提取因无正文跳过、联网搜索 7 次 30 条来源、成文首次因篇幅校验 `ARTICLE_GENERATION_LENGTH_INVALID` 失败后自动重试成功；生成 2254 字 `generated` 版本，预占 100 → capture 一次，可用积分减少 100。Swagger（5260 `/openapi/v1.json`）含三个 article-studio 端点及中文说明（AC-A6 通过；枚举按现有约定显示为 integer）。验收中发现并修复既有缺陷：素材预览对内存上下文求摘要，而 MySQL JSON 列会改写部分 double（`7.6000000000000005` → `7.6`），提交与 Worker 用回读快照重算摘要永远不一致，导致 409 `KNOWLEDGE_CONTEXT_STALE`（旧向导同样受影响）；现改为对落库后回读的上下文求摘要（`ArticleMaterialSelectionService.PreviewAsync`，回归测试 `ArticleMaterialPreviewHashTests`）。细节见 [内容管理说明](docx/content-management.md)「文章创作（智能学习）后端管线」。

## 文章编辑器后端（2026-10-30 本机部署并通过接口验收）

Trellis `10-30-article-editor-backend`（父任务 `10-30-article-studio-two-step` 子任务 B）。新增 `PUT /api/v1/sites/{siteId}/articles/{articleId}/draft`（自动保存：未被发布的人工编辑版本原地覆盖，`editRevision` 乐观锁，冲突 409 `ARTICLE_VERSION_CONFLICT`，不改标签）、`POST .../articles/{articleId}/refine`（智能微调，`Idempotency-Key`，预占 40 → 释放连接后按 058 写作模型列表同步尝试，全部候选共享 120 秒→ 成功写 `refined` 版本并结算，失败释放；`credits/usage` 新类型 `article_refine`）、`POST /api/v1/sites/{siteId}/content/images` 与 `GET /api/v1/content/images/{imageId}`（PNG / JPEG / WebP / GIF ≤5 MB、魔数校验、同租户读取、nosniff；对象键 `content-images/{tenantId}/{imageId}`，复用知识库对象存储），以及 `GET .../articles/{articleId}/export?format=docx`（默认 markdown 不变）。draft 与 PATCH 共用编辑侧安全检查（拒绝 script / iframe / object / embed / form、`on*=`，以及链接 / 图片地址与 HTML 属性中的 `javascript:` / `data:`；新增图片只允许平台图片或 https；不禁止代码块；正文与当前版本相同时不检查，已有图片地址可保留）；PATCH 新增可选 `expectedRevision`，防止旧页面覆盖自动保存的草稿。新增依赖 `Markdig` 1.5.1（BSD-2-Clause）与 `DocumentFormat.OpenXml` 3.5.1（MIT）。

- **迁移**：[041](db/migrations/041_article_editor.sql)（`version_kind` 加 `refined`、`edit_revision`、新表 `article_refine_operations` / `content_images`、`credit_ledger.refine_operation_id`；回滚 [rollback/041](db/migrations/rollback/041_article_editor_rollback.sql)）。2026-10-30 已在隔离库验证并部署到本机 `jogeoai`。其他目标库未迁移时草稿 / 微调 / 图片返回 503 `ARTICLE_EDITOR_SCHEMA_NOT_MIGRATED`，详情与用量按旧列读取。部署顺序：先执行 041，再发布 API。
- **验证**：`dotnet build Jogeoai.slnx` 0 错误；定向测试 176 项（通过 159、跳过 17 个需隔离库的 SQL 用例，失败 0）；检查修正后同一过滤加 `Knowledge` 共 232 项（通过 212、跳过 20、失败 0）。2026-10-30 隔离库 `jogeoai_editor_test_20261030`（root 创建，执行 001–041，用后已删除）：041 第二次执行、回滚两次、重新应用的完整 schema（列 / 约束 / 索引 / CHECK / 外键）比对一致，回滚不影响 040 对象，应用与回滚之差恰为 041 计划对象（AC-B1 通过）；SQL 类逐类串行两轮全部通过：`ArticleDraftSqlTests` 3、`ArticleRefineSqlTests` 2、`ArticleStudioSubmitSqlTests` 2、`ArticleGenerationSubmissionSqlTests` 4、`ContentStoreSqlTests` 6、`CreditStoreSqlTests` 1、`KnowledgeProductStoreSqlTests` 1（AC-B2 / AC-B3 SQL 部分通过）；`KnowledgeStoreSqlTests` 固定要求库名 `jogeoai_stage1_20260926`，未运行。未专门验证同租户两个微调并发预占的死锁情形。本机真实验收（AC-B7 通过）：备份 `~/jogeoai-backups/jogeoai-pre041-20261030-194440.sql.gz` 后执行 041 并重启 API / Worker；草稿原地覆盖与 409 冲突、PNG 上传与读取、docx 导出（标题 / 列表 / 表格 / 内嵌图片）、框选段落真实微调 1 次（约 2 秒，capture 40，同键重放不重复扣费，`credits/usage` 含 `article_refine`）均符合预期。待验收：docx 在 Word 中打开、共用富文本编辑器接入新前端；测试图片 1 张未清理。细节见 [内容管理说明](docx/content-management.md)「文章编辑器后端」。

## 当前实现

当前源码已具备国内 AI Web Collector 控制面和结果入库、品牌管理、分析、知识库及内容管理能力。以下按模块列出实现；部署和实测结论以各段绝对日期及对应说明为准：

- 2026-12-01 回答记录列表（`GET …/monitoring/records`，含 MCP `list_monitoring_records`）不再返回采集失败（`failed`）和未采集/已取消（`cancelled`）的检测，即使传了 `status` 筛选也不返回；`totalCount`、分页和提及筛选都在排除后计算。按 id 读取详情不变，App 规范 7.2 的未采集原因码仍可读。游标作用域和其他统计口径不变。无迁移，只需发布 API（Worker 不涉及）；`Jogeoai.web` 的采集状态筛选同步去掉这两项。当时已完成源码与定向单测，未在该次验证中重启 API。见 [回答记录契约](.trellis/spec/backend/monitoring-records.md)「列表成员」。
- 引用来源和首页引用域名 Top5 共用 `website-category-v2`。网站类别新增「电商/B2B 平台」，域名行的 `categoryBasis.ruleId` 可查到命中的规则。先执行 034 和 056，再发布 API 与前端。2026-11-30 本机 `jogeoai` 已执行 056，5260 API 已重启。优联品牌同窗 13,213 次有效引用中，未分类从 12,063 次降至 1,947 次。376 条建议获批，57 条暂缓。见[分类契约](.trellis/spec/backend/citation-domain-summary.md)与[验收记录](.trellis/tasks/archive/2026-11/11-30-citation-website-category-v2/verification.md)。
- API 提供进程健康检查、MySQL readiness、Cloro 连接配置和 Cloro 测试调用；Development 环境提供 OpenAPI JSON、Swagger UI 和本地跨域调试。
- Worker 启动时检查数据库连接；国内 Collector 租约每 30 秒恢复，Cloro 任务由独立 Submit/Poll 循环领取和恢复。Cloro 轮询会先读取 Provider 状态再应用本地超时，避免服务短暂停止后把已经完成的外部任务误标为失败；旧版 Worker 已留下的超时失败记录可按 Run 显式重核；浏览器执行仍由独立 Node.js Collector 负责。
- MySQL 8.4 使用独立命名卷，默认库 `jogeoai`、应用账号 `jogeoai_app`，字符集 `utf8mb4`、排序规则 `utf8mb4_0900_ai_ci`、时区 UTC；`db/migrations/002_visibility_foundation.sql` 已落地首期业务基础表。
- 连接验证使用 MySqlConnector 执行 `SELECT 1`；国内采集仓储使用参数化 MySQL 事务，支持租约、心跳、结果幂等和引用入库。
- 已加入 Cloro 适配器和 `cloro_provider_settings` 连接表；API 可以保存 Cloro API URL/Key，并通过异步 Submit/Poll 流程测试获取一条标准化回答。业务 Run 使用统一的 `POST /api/v1/visibility-runs` 与 `targets` 字段，Worker 会持久化外部任务 ID 后恢复轮询，结果进入统一 Check、Citation、Usage 和 Outbox 数据链路。
- Cloro 的 ChatGPT、Gemini、Perplexity、Copilot、Google AI Mode 和 Google AI Overview 优先将提供方的 `text` 原文保存为 `answer.text`，字段缺失或只有空白时取 `markdown`。Google AI Overview 从 `response.aioverview` 取这两个字段，其余引擎从 `response` 取。旧记录保留当时用于分析的 `answer.text` 和对应的提及偏移。仅当留存的原始响应有不同的非空白原文时，详情才附上 `answer.originalText` 供展示。引用保留采集时的顺序和重复条目，历史统计沿用当时的分析结果。
- `003_domestic_collector.sql` 增加国内平台入口、采集任务、租约审计、提交审计和 `visibility_checks` 采集元数据；启动服务不会自动执行业务 migration。
- `004_cloro_visibility.sql` 在 002/003 通用表上补充 Cloro 的租约版本、外部任务时间点、答案/搜索词/采集元数据、受控原始响应哈希及任务关联约束；启动服务不会自动执行该 migration。
- `005_elmo_management_orchestration.sql` 新增品牌/竞品主体配置、Prompt 版本/标签、站点 Target、固定预览和本地时区计划，并将旧 Check 回填到 Target 和 Prompt v1。Cloro Run 支持同引擎跨地区及 1–10 个样本；旧 Cloro 和国内请求仍默认单样本。管理 API 提供导入预览、幂等提交、配置版本保护；计划 Worker 以时隙唯一键防重。
- `006_elmo_analysis_core.sql` 新增不可变主体分析版本、Check 到达和分析完成水位、可重试工作项、Check 级主体 presence、原文 UTF-16 提及证据与 15 分钟查询快照。采集完成事务登记分析工作项，独立 Worker 只读取已入库回答；新版本完整就绪后原子发布，不再次调用 Cloro。旧快照缺匹配词时标记 unknown，不用当前别名伪造历史。
- `007_elmo_detailed_analytics.sql` 新增搜索词可用状态、版本化 Check-query/词项事实、外部引用事件与分类、Google 内部链接事实；旧空搜索词保持 unknown。旧站点会排入完整细分版本重算，全部事实写完后才切换已发布版本。重复 URL 的原引用位置保留，统计时按 Check × URL 计一次。
- `011_dashboard_analytics.sql` 为引用细分事实增加 URL 规范化状态，并将仍含 `utm_*` 的历史事件标记为待重算；品牌概览和模型监控接口会回显该质量状态。该 migration 需在 007 之后手动执行。
- `012_rag_knowledge.sql` 新增公司级/品牌级知识资料、文件夹、版本、摄取任务、片段和上下文审计表；启动服务不会自动执行。首期知识库接口支持 PDF、DOCX、Markdown 和 TXT 上传、异步处理、停用/有效期过滤和可追溯检索。开发环境默认将原文件保存在 `Knowledge__StorageRoot` 指定的本地私有目录。本机正式库 `jogeoai` 已于 2026-09-29 执行该 migration。
- `013_knowledge_context_snapshot.sql` 为写作上下文保存完整响应快照；本机开发库 `jogeoai` 已在 012 后执行，其他已执行 012 的目标库仍需手动执行 013，启动服务不会自动升级。
- `023_knowledge_products.sql`（2026-11-03 起素材库页面已由 043 品牌知识库替代，产品接口 deprecated，见上文「品牌知识库维度列表」；以下为 2026-10-19 原模块的行为与部署记录）新增品牌级产品信息、产品标签与识别任务租约表，并为资料加 `source_kind` / `source_url`、版本加 `content_kind`。素材库新增 JPG / PNG 上传、添加链接、Luna 多模态识别（文本或 `image_url` 图片块，固定 `gpt-6-luna`，不扣积分、每租户每日 50 次）与人工逐字段核验入库；入库产品写入品牌知识库并成为文章生成 `options.products` 的「指定产品」。新构建依赖 023；本机 `jogeoai` 已于 2026-10-19 备份后执行 023 并重放验证，5260 API 与完整 Worker 已重启为新构建（Swagger 实查 10 条产品/链接路由）。真实链路已验证 PNG 上传经 Worker 发布为 `content_kind=image` 的 0 片段版本；2026-10-19 已用真实登录会话完成 `completion` 与 `url` 两种识别（gpt-6-luna，分别 6.4 s / 43 s，产品进入待核验并填入 14 条规格）；此前的网关 403 与链接「重定向次数过多」分别由本机 Clash 全局/fake-ip 代理和抓取器误用去 `www.` 规范化地址造成，后者已修复（`ArticleSourceReader.NormalizeFetchUrl`）。本机 `.env` 必须显式设置绝对路径的 `Knowledge__StorageRoot` 与 `Knowledge__VectorRoot`，否则 API 与 Worker 各自落在项目目录下的 `.data`，Worker 会报 `KNOWLEDGE_OBJECT_MISSING`。接口与证据见 [素材库产品信息说明](docx/knowledge-product-library.md)。
- `024_subscription_plans.sql`（2026-10-19 本机 `jogeoai` 已备份后执行并重放验证，5260 API 与完整 Worker 已重启为新构建；其他库未执行）新增套餐目录（5 行种子：免费体验版 / 入门版 / 基础版 / 标准版 / 专业版）、租户订阅（一租户一行）、订阅事件、卡密批次与卡密表，为 `credit_ledger` 增加 `expire` 类型，并把既有租户回填为免费体验版（不写账本、不改余额）。注册改为按 `free_trial.signup_credits` 赠送并写订阅行；品牌 / 提问 / 竞品的创建、启用、导入、引导完成入口在同一事务内按当前套餐校验上限（409 `PLAN_LIMIT_EXCEEDED` 含 `details`）；新增 `GET /api/v1/plans`、`GET /api/v1/subscription`、`POST /api/v1/subscription/redeem` 与系统管理员的卡密 / 指派 / 套餐维护接口；Worker 每 60 秒滚动额度周期（清零 `expire` + 发放 `grant` 同事务、幂等）并把到期付费订阅降为免费体验版。新构建依赖 024，须先执行迁移再发布 API / Worker；回填后超出免费上限的租户需管理员指派套餐。定向测试 56 项通过、10 项隔离库 SQL 场景跳过；本机真实验收已覆盖上限 409、指派、卡密六种分支、周期滚动与到期降级。执行迁移须加 `--default-character-set=utf8mb4`（容器内 mysql 客户端默认 latin1，本次中文种子乱码已修复）。说明与证据见 [套餐说明](docx/subscription-plans.md)。
- `025_answer_provider_settings.sql`（2026-10-20 本机 `jogeoai` 已执行两次验证幂等；其他库未执行）新增 `answer_provider_settings`：按 Provider 一行保存 API 回答 Provider 的地址、模型、明文凭据（只回显后 4 位提示）、启用、超时与 JSON 选项，并 seed 未启用的 `doubao_api`（火山方舟 Responses API + 豆包搜索）。新构建不依赖它即可运行 Cloro；未执行时 `/api/v1/providers/doubao/*` 返回 503 `ANSWER_PROVIDER_SCHEMA_NOT_MIGRATED`，目录中的豆包 Target 为 `unavailable`。执行须加 `--default-character-set=utf8mb4`。说明见 [豆包接入说明](docx/doubao-answer-recording.md)。
- `026_site_remark_description.sql`（2026-10-20 本机 `jogeoai` 已备份后执行并重放验证，5260 API 已重启为新构建；Worker 未重启，其他库未执行）为 `sites` 增加 `remark`（≤200）与 `description`（≤2000）两列，供新前端品牌管理页使用；`BrandWrite / BrandPatch / BrandView` 末尾新增同名可选字段。新构建读取品牌时会 SELECT 这两列，**须先执行 026 再发布 API / Worker**；只改备注 / 描述 / 报告标题的 PATCH 走不递增 `subjectConfigVersion` 的路径。同批新增 `GET /api/v1/team/summary`（团队级跨品牌汇总：四项指标及上一周期差值、启用提问 / 分组 / 竞品计数、文章数 / 追踪中 / 被引用、启用监控目标；行业排名字段恒为 null）与 `GET /api/v1/credits/usage`（积分用量按团队时区自然日 × 操作类型聚合，capture 金额从 `credit_reservations` / `monitoring_credit_items` 关联取得；viewer 403，member 只看本人），并修复 `credit_ledger` 的 `expire` 行被映射为 `reversal` 的问题（`CreditLedgerEntryType.Expire`）。后端构建 0 错误、定向测试 87 通过 / 5 项隔离库 SQL 跳过；本机真实验证（团队汇总与品牌概览同区间一致、用量与账本关联对账一致、品牌备注编辑不递增版本）已通过。真实验证同时修复了内容管理既有 SQL 的两个潜伏缺陷（`ArticleMonitoringQuery` 的保留字别名 `release` 与 `DISTINCT` 查询 ORDER BY 列不在 SELECT 列表），此前 `article-monitoring/summary` / `domain-rankings` 在本机真实数据上返回 500。说明见 [套餐说明](docx/subscription-plans.md) 与 Trellis 任务 `10-20-fe-team-management`。
- 内容管理已有文章/版本、链接导入、RAG 素材快照、异步生文、引用监控及租户积分账本实现，注册按免费体验版 `free_trial.signup_credits` 赠送积分（024 种子为 500）。当前写作按 058 模型列表的优先级调用，联网搜索继续使用 `deepseek-article`。2026-10-28 的版本曾固定使用 DeepSeek-V4.1-Flash（DeepSeek 官方 Chat Completions，API 模型名 `deepseek-flash`，关闭思考），配置为 `research_provider_settings` 独立行 `deepseek-article`（[033](db/migrations/033_article_deepseek_provider.sql) 种子；本机未单独执行 033，由 `./scripts/set-article-deepseek-key.sh` 建行并写入 Key），不再读取 Luna 网关配置。10 月 28 日本机 5260 API 与完整 Worker 重启为当时的构建，真实生成 1 篇（选型 / 中篇）首次尝试成功，用时约 21 秒，扣 100 积分。本机 014 的 15 张表及 23 个内容 HTTP 操作已于 2026-10-06 只读核对；真实多模型回退、账务并发、性能和部分 PRD 功能仍待验收。接口、计费和本机证据统一见 [内容管理说明](docx/content-management.md)。2026-11-04 文章列表新增引用表格参数与字段（`citationDays` / `cited` / `citationEngine` / `ownership`、`primaryLink`、`citationSummary.engines/firstObservedAt`、`citedCounts`、按最早/最近被引排序），按引用次数排序改为与行内次数同口径（含追踪范围），并修复被引筛选重复行与同秒文章翻页遗漏；无 migration，已用新构建只读起 5281 在真实数据验证，该次核对未重启 5260。2026-10-22 起素材预览对勾选的资料或指定产品直接取用其片段，中文问题在无 Embedding 时按二字词匹配，`und` 语言资料不再被文章语言过滤排除；无 migration、无公开契约变化，5260 API 已重启为新构建并用真实数据验证（Worker 未改动）。
- 2026-10-25 文章选型模板源码新增 `strategy=product_selection` 与 `article-writing-v2`：以主问题、关键词、冻结品牌介绍/产品证据及参考文章组织选型指南；只有选型策略的中文中篇目标改为 2000–3000 个非空白字符，其他类型/档位范围不变。补充素材存于既有 JSON 快照扩展，显式 no-RAG 不读取品牌或产品事实；参考页只作结构参考，缺少型号/评分/报价不编造。同轮隔离库确认并修复提交 SQL 漏绑定 `@title`、领取上下文与成功结算的二进制 UUID 未转换问题；完整人工提交到保存/结算回归通过。该次模板改动无新 migration。10 月 28 日已用 DeepSeek 完成真实选型文章生成与结算。12 月 2 日起只对低于目标下限一半的过短正文触发篇幅校验，偏长正文可保存。当前契约及验证入口见 [内容管理说明](docx/content-management.md#产品选型模板2026-10-25源码)。
- 2026-10-25 文章格式排查后续：原失败文章实际为 `answer_guide`，留存旧版真实响应两次把 `answeredQuestion` 返回为字符串；历史原响应未保存，不能断言历史每次都错在该字段。修复明确十字段JSON类型及允许列表内的纠错反馈，87项定向测试及独立检查通过。20:00重启完整Worker，映射程序集与新构建一致；API/数据库未重启，无migration。20:35经最终确认仅提交一篇同配置真实验收，约49秒成功：正文2199个非空白字符、v1入库、task/batch succeeded、100积分capture一次；原失败文章及100积分released状态保留。新文章仍待发布，未开启新链接追踪。此结果不代表product_selection策略或所有模型响应均已验收。证据见 [排查与部署验证](.trellis/tasks/archive/2026-10/10-25-article-format-generation-diagnosis/verification.md)。
- 2026-10-22 修复使用知识库的文章生成提交必报 `KNOWLEDGE_CONTEXT_STALE`：素材预览按 Web JSON 口径计算上下文快照 hash，提交按默认口径重算，Worker 又对 MySQL JSON 列规范化后的原文取 hash，三处永远不一致。现统一由 `KnowledgeContextSnapshot` 对反序列化后的对象按 Web 口径序列化取 hash（今日之前的素材预览 hash 口径不变，仍可提交）。检索证据的 `location` 改为返回 `location_json.value` 原串（此前为整段 `{"value": ...}`），前端素材命中改显示「第 1–31 行」类区间。无 migration、无类型变化；5260 API 与 Worker 已用新构建重启，真实接口确认素材预览与 `location` 输出，10 月 28 日使用指定产品资料的真实选型文章已成功生成并结算。
- 2026-10-18 为新前端文章管理页补充（无新迁移）：文章列表响应改为 `ArticleListPage`（`items`、`nextCursor`、`totalCount`、`activeLinkCount`、六个键的 `stageCounts`），列表行新增后端派生阶段 `stage`（generating / generation_failed / pending_publish / publishing / tracking / archived）、关联提问快照 `prompt`、最新生成任务摘要 `generation` 与 `ownedPublication`，新增 `stage` / `language` / `ownedOnly` 筛选；详情新增生成依据 `generation`；新增 `GET /api/v1/sites/{siteId}/article-monitoring/domain-rankings`（复用品牌引用域名快照并附带每个域名已登记的文章/链接数）；登记发布链接时服务端按品牌主域名/附加域名计算官网归属。契约见 [.trellis/spec/backend/content-articles.md](.trellis/spec/backend/content-articles.md)；本机 5260 已于 2026-10-19 09:54 重启为包含这些字段的构建（Swagger 实查 24 个内容操作、`stage` / `language` / `ownedOnly` 参数与 `domain-rankings` 路由），其他环境以各自部署为准。
- 2026-10-28 为内容详情「推荐渠道」新增 `GET /api/v1/sites/{siteId}/article-monitoring/recommended-channels` 与迁移 `034_citation_domain_types.sql`（全局来源域名类型字典：品牌官网 / 媒体平台 / 电商B2B / 其他，1265 条规则，种子来自本机 1494 个引用域名的 AI 分类 + 用户审核，审核表 `docx/citation-domain-types-review.xlsx`）。接口复用 `domain-rankings` 的引用域名快照口径，只返回字典判定为媒体平台的非自有域名，按平台合并后按近 30 天引用降序取 Top N（默认 5）；字典未收录的新域名视为未分类、不推荐。10 月 28 日沿用 `website-category-v1`。当前引用域名分析使用 056 的 `website-category-v2`，推荐渠道仍按 034 的媒体平台粗类筛选。**须先执行 034 再发布 API**（缺少 034 时推荐无法读取平台字典）。034 已在隔离库连续执行两次验证幂等与 CHECK（隔离库已删除），2026-10-28 备份后执行到本机 `jogeoai`（1265 行），临时实例 5281 + 3012 预览核对真实推荐渠道只含媒体平台；当次核对未重启 5260，也未执行其他环境的迁移。契约见 [.trellis/spec/backend/content-articles.md](.trellis/spec/backend/content-articles.md)，Trellis 任务 `10-28-content-recommended-channels`。
- 2026-10-28 新增采集器账号池控制面，迁移为 `035_collector_session_profiles.sql`，**必须用 root 执行**（创建只追加触发器需要该权限）。
  - 新接口：`/internal/collector/leases` 支持可选的 `sessionProfileId`；新增 `eligibility`、`failures`、`session-events` 三个接口；新增系统管理员运维接口 `api/v1/admin/collector-pool/*`。
  - 派发规则：每账号配额与最小间隔、在线账号中最久未用者优先、平台最小间隔、北京时间每日总上限、验证码熔断、失败后退避重新入队。样本的账号取自租约记录，不读请求体。
  - 兼容：未登记账号的租户，领取行为不变；一旦登记（包括停用的账号），该平台不带账号 ID 的领取就返回空。
  - 附带修复：提交结果时的运行汇总只统计当前运行的任务，避免不同运行之间互相死锁，计算结果不变。
  - 已验证：在隔离库执行 001–035 并重放 035；22 个定向测试通过；临时实例 5281 的实际响应通过参考 Collector 的 zod 校验。
  - 本机部署：2026-10-30 备份后用 root 对 `jogeoai` 执行 035，两个只追加触发器已建、doubao/cn 平台启用；首次执行被一条人工归档审计的空失败码拦下，已在尝试记录失败码白名单中加入 `operator_archived` 并回填该行。5260 已是该构建，健康检查 200。
  - 冒烟准备：2026-10-30 已为专用租户 `16a7e7fd…`（站点“柯丽尔”）开启豆包入口、加入 Collector 白名单，并登记 `doubao-a`、`doubao-b` 两个账号。
  - 2026-10-30 有人值守两账号豆包冒烟完成：Run `185c49d4…` 4/4 成功，样本账号归属与租约一致，验证了平台/账号间隔、每小时配额、验证码等待超时与 `login_required` 退避重派；暴露 Collector 停止后 `.collector.lock` 残留问题（Collector 仓库已修复，未提交）。证据见账号池说明（文档已于 2026-12-19 删除，见 git 历史）。
  - 运维说明与冒烟准备清单见账号池说明（文档已于 2026-12-19 删除，见 git 历史），Trellis 任务 `10-28-collector-account-pool`。
- `027_content_link_monitoring.sql`（2026-10-20 本机 `jogeoai` 已备份（`~/jogeoai-backups/jogeoai-before-027-*.sql.gz`）后执行，95 → 98 张表、业务行数不变；5260 API 与完整 Worker 已重启为新构建；隔离库 `jogeoai_content_test_20261020` 上 001–027 顺序执行并重放验证通过后已按用户确认删除；其他库未执行）：`content_articles.source_kind` 增加 `citation_discovered`，`content_publication_links` 增加 `discovered_check_id / discovered_at`，新增 `content_citation_discovery_state`、`article_monitoring_rounds`、`article_monitoring_round_items`，`credit_ledger` 增加 `article_monitoring_round_id`。新构建的完整 Worker 注册 `ArticleLinkMonitoringWorker`（`ArticleLinkMonitoring:Enabled=false` 可关闭）：按分析到达水位把大模型回答中引用品牌域名的链接自动建为「AI 引用发现」文章并开启追踪（首次回溯近 30 天）。**2026-12-24 源码起链接追踪不消耗积分**：原每日 10 积分/条的开轮、预占、结算与 `article-monitoring/billing` 接口已删除，Worker 会把遗留的 `held` 轮次退回可用积分（无需迁移；本机已于 2026-12-24 部署，其他环境未部署，发布时先停旧 Worker）。027 当时新增：列表行 `discovery`、详情链接发现字段、`credits/usage` 的 `article_monitoring` 类型。**新构建依赖 027（列表 SQL 读取新列），须先执行迁移再发布 API / Worker**；执行须加 `--default-character-set=utf8mb4`。后端构建 0 错误，定向测试 79 通过（含 8 项隔离库 SQL）。真实链路：首次重启暴露发现查询用错了归属值（存储值为 `brand`，不是 API 枚举的 `owned`），修正后重启 Worker 即对本机品牌自动建文 20 篇（标题读取因开发机代理 fake-ip 触发私网守卫失败，属环境问题）并开当天轮次预占 200 积分；次日结算待观察。前端已按新合同重新生成类型并完成页面改动（Trellis 子任务 `10-20-fe-content-link-monitoring`）。说明见 [内容管理说明](docx/content-management.md) 的「链接自动发现」。
- `030_deepseek_answer_provider.sql`（2026-10-23 本机 `jogeoai` 已执行两次验证幂等；其他库未执行）依赖 025，只向 `answer_provider_settings` 插入 `deepseek_api` 种子：DeepSeek Anthropic 兼容接口、`deepseek-flash`、关闭思考、`maxToolCalls=5`，未启用、无凭据。未执行时目录中的 DeepSeek API Target 为 `unavailable`，手动 Run 返回 503 `DEEPSEEK_NOT_CONFIGURED`。执行须加 `--default-character-set=utf8mb4`。说明见 [DeepSeek API 接入说明](docx/deepseek-api-answer-recording.md)。
- `036_packy_answer_providers.sql`（2026-10-29 本机 `jogeoai` 已执行；其他库未执行）依赖 025，只向 `answer_provider_settings` 插入 `packy_qwen`、`packy_glm`、`packy_kimi` 三行种子（PackyAPI 千问 / 智谱清言 / Kimi，未启用、无凭据、超时 240 秒）。未执行时这三个 Target 为 `unavailable`，手动 Run 返回 503 `PACKY_NOT_CONFIGURED`。执行须加 `--default-character-set=utf8mb4`。说明见 [PackyAPI 回答采集说明](docx/packyapi-answer-recording.md)。
- `037_packy_glm_fast_mode.sql`（2026-10-29 本机 `jogeoai` 已执行；其他库未执行）依赖 036，把仍是 `glm-5.2` 的 `packy_glm` 行改为 `glm-5.3-flash` + `options.reasoningEffort=low`（贴近网页端“快速”），不动凭据与开关。需要配合同期 API / Worker 代码；旧进程会忽略 `reasoningEffort`。执行须加 `--default-character-set=utf8mb4`。
- `038_reputation_sentiment.sql`（2026-10-30 已在本机 `jogeoai` 执行；当次未执行其他运行库）依赖 006，新增口碑工作项、判定、印象词与补录任务四张表。
- `039_reputation_model_quote.sql`（2026-10-30 已在本机 `jogeoai` 执行）依赖 038，给 `reputation_check_sentiments` 增加可空列 `model_quote`，可重放；见上文「品牌口碑后端」。
- `040_article_studio.sql`（2026-10-30 先在已删除的隔离临时库验证，再经备份后在本机 `jogeoai` 执行）依赖 014，为文章生成任务增加管线、竞品开关、优化目标与六阶段/来源两张表；见上文「文章创作后端管线」。
- `041_article_editor.sql`（2026-10-30 在隔离库验证重放与回滚后，已在本机 `jogeoai` 执行）依赖 014，增加 `refined` 版本类型、草稿修订号、智能微调预占表、编辑器图片表与账本外键列；见上文「文章编辑器后端」。
- `042_prompt_target_scopes.sql`（2026-11-03 先在隔离库验证，再经备份后用 root 在本机 `jogeoai` 执行；其他库未执行）依赖 002 / 005，为提问增加平台范围与创建来源两列和 `prompt_target_scopes` 表。须先执行迁移，再同时发布 API 与 Worker；见上文「新增监测问题弹窗与按提问平台范围」。
- `045_auth_login_throttle.sql`（2026-11-08 先在已删除的隔离库 `jogeoai_login_throttle_test_20261108` 验证，再经备份 `~/jogeoai-backups/jogeoai-pre045-20261108-095933.sql.gz` 后用 root 在本机 `jogeoai` 执行并重放；其他库未执行）依赖 008，只新增 `auth_login_throttle`（按规范化邮箱 SHA-256 记录连续登录失败与锁定截止时间，不存邮箱明文与 IP）。**须先迁移再发布 API**：未执行时登录返回 503 `AUTH_THROTTLE_SCHEMA_NOT_MIGRATED`。可选清理（不自动执行）：`DELETE FROM auth_login_throttle WHERE updated_at < UTC_TIMESTAMP() - INTERVAL 7 DAY;`。回滚见 `db/migrations/rollback/045_auth_login_throttle_rollback.sql`（先回退 API）。
- `046_packy_yuanbao_provider.sql`（2026-11-08 经备份 `~/jogeoai-backups/jogeoai-pre046-20261108-215037.sql.gz` 后在本机 `jogeoai` 执行；其他库未执行）依赖 025，只向 `answer_provider_settings` 插入 `packy_yuanbao` 种子（PackyAPI `hunyuan-officially` 分组的混元 `hy4`，`maxToolCalls=3`、超时 540 秒，未启用、无凭据）。未执行时元宝 API Target 为 `unavailable`，手动 Run 返回 503 `PACKY_NOT_CONFIGURED`。执行须加 `--default-character-set=utf8mb4`。说明见 [PackyAPI 回答采集说明](docx/packyapi-answer-recording.md) §6。
- `047_answer_mode_frequency.sql`（2026-11-09 先在隔离库 `jogeoai_answer_mode_20261109` 验证，再经备份 `~/jogeoai-backups/jogeoai-before-047-20261109-162452.sql.gz` 后用 root 在本机 `jogeoai` 执行；其他库未执行）依赖 002 / 005，为 `site_targets` 增加回答模式、采集频率与频率锚点三列，为 `visibility_checks` 增加 `answer_mode`，不改索引；同时把每日监控主计划从 09:00 改为 09:01（`next_slot_at` 同步顺延 1 分钟）。须先执行迁移，再同时发布 API 与 Worker；见上文「品牌监控模型配置：回答模式 × 采集频率」。
- `048_team_monitoring_defaults.sql`（2026-11-11 先在隔离库 `jogeoai_team_monitoring_20261111` 验证重放与回滚往返，再经备份 `/tmp/claude-501/jogeoai-backup-20261111/jogeoai-before-048.sql` 后用 root 在本机 `jogeoai` 执行；其他库未执行）依赖 005 / 047，新增 `tenant_monitoring_defaults`、`tenant_monitoring_default_cells` 和 `site_brand_settings.monitoring_follows_default`，并按存量配置一次性归类跟随 / 单独配置；不写 `site_targets`。须先迁移再发布 API（未执行时团队接口 503 `TEAM_MONITORING_SCHEMA_NOT_MIGRATED`）。回滚见 `db/migrations/rollback/048_team_monitoring_defaults_rollback.sql`；见上文「团队默认监控配置」。
- `049_app_channel.sql`（2026-11-17 已在本机 `jogeoai` 执行，隔离库另验证了应用账号执行和重放，其他运行库未在该次部署）：
  - 依赖 003 / 004 / 035 / 048。
  - 改动 4 张现有表：
    - `visibility_checks`：`capture_mode` 的 CHECK 增加 `app`，新增 `app_binding_id`；
    - `collector_platform_entries`：`channel` 的 CHECK 放开，新增 `unavailable_reason`，并插入 7 条 `consumer_app` 入口；
    - `collector_tasks`：`channel` 的 CHECK 放开，新增 5 列和 App 领取索引；
    - `collector_attempts`：新增 `app_binding_id`，失败码的 CHECK 增加 App 的取值。
  - 新增 6 张表；`collector_platforms` 不动。
  - 可以用应用账号执行，不需要 root，不建触发器。执行须加 `--default-character-set=utf8mb4`。替换 `visibility_checks` 的 CHECK 会重建整张表，在有数据的库上执行前先评估耗时。
  - 须先迁移，再同时发布 API 与 Worker。未执行时 App 相关入口返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`，现有功能不受影响。
  - 回滚见 `db/migrations/rollback/049_app_channel_rollback.sql`。存在 App 回答、App 站点目标、启用的 App 计划或 App 任务时，脚本拒绝执行。
  - 见上文「App 渠道采集」和 [App 渠道说明](docx/app-channel.md)。
- `052_app_binding_approval.sql`（2026-11-27 本机 `jogeoai` 已用应用账号执行，执行前备份 `.backups/jogeoai-db-pre-052-20261127-220615.sql.gz`，API / Worker 已重启为新构建；另在六个本机隔离测试库执行；其他库未执行）依赖 049，给 `collector_app_bindings` 增加可空列 `approved_at`（已有绑定回填为登记时间，即全部视为已批准），给 `collector_app_nodes` 增加 `max_devices`（默认 4，CHECK 1–64；已有节点回填为 4 与已登记设备数中较大的一个）。不新增停止原因的取值。可重放：两条回填只在最后一步的 CHECK 还不存在时执行，重放不会把待批准的绑定批准掉。某个节点已登记超过 64 台设备时拒绝执行。可以用应用账号执行，不需要 root（2026-11-27 在本机 `jogeoai` 实测），执行须加 `--default-character-set=utf8mb4`。须先迁移，再同时发布 API 与 Worker；未执行时用到这两列的 App 入口返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`。回滚见 `db/migrations/rollback/052_app_binding_approval_rollback.sql`（先回退 API / Worker）。见上文「App 节点绑定审批与限速」。
- `053_app_node_enrollment.sql`（2026-11-28 已在本机 `jogeoai` 执行）依赖 051 和 052，增加终端激活资料、授权码摘要、模拟器状态和尝试的原始发送时刻。支持使用应用账号重放。先迁移，再发布 API / Worker，最后更新后台和采集端。回滚涉及授权和状态数据，步骤见 [App 渠道说明](docx/app-channel.md)。
- `055_monitoring_every_three_days.sql`（2026-11-30 源码；本机 `jogeoai` 已于 2026-11-30 执行，其他运行库未执行）依赖 047 / 048，只放宽 `site_targets.ck_site_targets_frequency` 与 `tenant_monitoring_default_cells.ck_tmdc_frequency`，增加 `every_three_days`，不改数据；可重放，须用 root、加 `--default-character-set=utf8mb4`。未执行时写入 `every_three_days` 或 App 非每周频率返回 503 `FREQUENCY_SCHEMA_NOT_MIGRATED`。须先迁移，再同时发布 API 与 Worker，最后发布前端。回滚见 `db/migrations/rollback/055_monitoring_every_three_days_rollback.sql`（存在 `every_three_days` 行时拒绝）；见上文「监控配置：团队默认取主品牌 + 统一五档频率」。
- `068_collector_runtime_settings.sql`（采集参数：心跳间隔与网页探测间隔，Trellis `12-09-zero-touch-heartbeat-interval`；2026-12-09 本机 `jogeoai` 已用应用账号执行并重建 API 与 Worker 容器，其他运行库是否执行不能由本机推导）依赖 049，只做加法、可重放：新增全局单行表 `collector_runtime_settings`（心跳间隔默认 60 秒、范围 15–300；网页探测间隔默认 120 秒、范围 60–300），给 `collector_app_nodes` 增加可空列 `reported_heartbeat_seconds`、`reported_web_probe_seconds`（终端自报正在使用的间隔）。应用账号即可执行，须加 `--default-character-set=utf8mb4`。
  - 系统管理员在后台「设备管理」页的「采集参数」里修改，接口为 `GET / PUT /api/v1/admin/collector-runtime-settings`（`expectedUpdatedAt` 不一致 409 `COLLECTOR_RUNTIME_SETTINGS_CONFLICT`，越界或非整数 400 `INVALID_RUNTIME_SETTINGS`）。保存后不需要重启，API 与 Worker 最长 30 秒内生效；每次实际变更写一条 `runtime_settings_changed` 审计事件。
  - 激活、App 绑定上报、网页绑定列表的响应末尾多了 `runtime { heartbeatIntervalSeconds, webProbeIntervalSeconds }`；新增网页终端的在线心跳 `POST /internal/collector/android-web/heartbeat`。终端失联阈值变为 max(`AppChannel:TerminalStaleSeconds`, 3 × 心跳间隔)，安卓网页侧的设备与探测新鲜度随两个间隔推算，默认值下与此前相同（只有 `TerminalStaleSeconds` 配置低于 180 的环境会按 180 生效）。
  - 2026-12-11 安卓网页采集下线后：网页绑定列表与网页在线心跳已删除；网页探测间隔只为兼容保留，`PUT` 时可省略（保留原值），不再参与任何判定。见上文「安卓网页采集下线」。
  - 发布顺序：先迁移，再**同时**发布 API 与 Worker，然后发布前端，最后升级采集端。未执行时所有读取按默认值 60 / 120 运行，采集接口照常工作，只有上述两个管理接口返回 503 `COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED`。回滚见 `db/migrations/rollback/068_collector_runtime_settings_rollback.sql`。
  - 已验证：隔离库定向测试、前端单测与夹具预览；本机用系统管理员会话在真实接口上核对了读取、保存、409、400 和审计事件。未验证：真实终端（采集端尚未升级，没有终端自报间隔，也没有终端调用过网页心跳）。
  - 契约、阈值公式和设备数口径见 [App 渠道说明第 2 节「采集参数」](docx/app-channel.md#2-配置项)，网页心跳见安卓网页采集 PRD 第 5.2 节（文档已于 2026-12-19 删除，见 git 历史），本机记录见[本机状态核对](docx/local-state-verification.md)。
- `070_android_web_shared_bindings.sql`、`071_android_web_verification_tenant.sql`（网页采集免登记接入与跨品牌共享，Trellis `12-09-zero-touch-web-onboarding`；2026-12-10 本机 `jogeoai` 已用应用账号执行并重建 API 与 Worker 容器，其他运行库是否执行不能由本机推导）。
  - 070 依赖 066 / 067，只加表、加列、放宽约束，可重放：新建全局账号表 `collector_android_web_accounts`（存量账号按原 id 迁入）；绑定加 `shared`、`source`、`approved_at`、声明 / 撤回时间、`last_session_loss_at` 和自动验证进度列，唯一键改为（终端, 设备, 平台），租户和品牌改为可空；路由 CHECK 增加 `on`；`collector_tasks` 增加 `web_target_binding_id`；熔断表加限流冷却两列；终端加 `web_protocol`、`web_report_summary`。不建契约复核表（契约不按时间过期）。执行前跑文件头的预检查询。
  - 071 建系统验证租户、品牌、品牌设置与验证提问（含中文，必须 utf8mb4），不建积分账户。
  - 缺 070 时采集接口照常走上线前逻辑，心跳响应 `webProtocol: 1`，新的全局接口返回 503 `ANDROID_WEB_SHARED_SCHEMA_NOT_MIGRATED`。
  - 回滚：先执行 `rollback/070_android_web_shared_bindings_rollback_data.sql`（路由 `on` → `pilot`）再部署旧版 API 与 Worker；结构回滚 `rollback/070_android_web_shared_bindings_rollback.sql`、`rollback/071_android_web_verification_tenant_rollback.sql` 先检查没有终端上报的绑定、定向任务和验证运行再动手。
  - 2026-12-11 安卓网页采集下线后：使用这两份迁移的代码已删除，表与历史数据保留，不执行上述回滚；071 的验证租户继续被统计排除。见上文「安卓网页采集下线」。
- `077_admin_view_sessions.sql`（系统管理员跨租户只读视角，Trellis `12-12-admin-view-backend`；2026-12-12 在隔离库 `jogeoai_admin_view_test` 上执行、重放、回滚、再执行；同日由公开品牌榜会话经用户同意用应用账号、utf8mb4 在本机 `jogeoai` 执行；其他运行库均未执行）只新建 `admin_view_sessions`，不改已有表，无前置迁移；应用账号即可执行，须加 `--default-character-set=utf8mb4`。先迁移，再发布 API（Worker 不受影响）。未执行时两个视图会话接口和带 `X-Admin-View-Tenant-Id` 的请求（在不读库的 401 / 403 / 400 之后）返回 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED`。回滚见 `db/migrations/rollback/077_admin_view_sessions_rollback.sql`（删表，审计记录保留）。见上文「系统管理员跨租户只读视角」。
- `008_auth_brand_onboarding.sql` 新增邮箱密码用户、可撤销会话、租户成员、品牌引导进度、全局研究 Provider 配置和异步品牌研究任务，并为站点增加报告标题与子域名开关。`009_system_admin_provider_access.sql` 再增加默认关闭的系统管理员标记，`010_research_provider_plaintext_credential.sql` 将 Provider 凭据切换为明文列并写入默认 OpenAI 配置；三份 migration 均需手动执行，只有数据库显式授权的系统管理员可以修改全局 Provider。

## 可见度分析矩阵（2026-12-12）

`GET /api/v1/sites/{siteId}/analytics/prompt-matrix`（筛选参数同 `brand-dashboard`，返回 `PromptMatrixView`）供前端「可见度分析」页：列为当前启用的监控目标与范围内有回答的平台（`provider|engine|captureMode`，App → 网页 → API；「国内平台主备渠道」发布后每个平台一列，按目录顺序），行为范围内有回答或正在采集的监测问题（按提问分组顺序，「未分组」在最后）。每格的 `exposure` / `ranking` 是范围内单条回答曝光分与名次（与回答记录列表行同一函数 `CheckBrandMetrics`）的平均值，`days[]` 为每个当地日期当天最近一条回答的 `checkId`，用于跳到回答记录；`state` 区分 mentioned、not_mentioned、pending（分析中）、running（排队或执行中、范围内尚无回答）、no_data、not_configured。采集失败与未采集不计入；`summary` 的提及率、首位率、曝光分与品牌概览同口径，平均排名按单条名次平均。纯新增接口，无 migration，Worker 不涉及。实现见 `PromptMatrixProjector`（Domain）与 `AnalyticsQueryStore.PromptMatrix.cs`。已验证：`PromptMatrixProjectorTests` 3/3（因同时有其他未完成改动，仅在只引用 Domain 的隔离测试工程中运行）；临时实例的 OpenAPI 已用于重新生成前端类型。2026-12-12 用当前工作树的临时实例（5269，连本机库，核对后已停止）在真实品牌近 30 天数据上核对：12 个问题 × 21 个平台，响应约 0.6 秒；summary 的提及率、首位率、曝光分与 brand-dashboard 完全一致（1239 条合格回答）；抽查格子的逐日名次 / 曝光分与回答详情一致；「采集中」标记与 task-status 的排队数吻合；前端点格子跳到回答记录当天回答正常。本机 5260 API 已于 2026-12-12 11:32 重建上线，见[本机状态核对](docx/local-state-verification.md)。已知现象：网页采集下线后仍启用的 domestic_collector 目标会成为整列「暂无回答」。

## 品牌概览首位 / 前三提及率（2026-11-02）

`GET /api/v1/sites/{siteId}/analytics/brand-dashboard` 的 `metrics` 末尾新增 `firstPositionRate`、`topThreeRate`（`MetricRatio`）：分母为合格回答数，分子为本品牌名次 = 1 / ≤ 3 的回答数。名次与曝光分 v2 的名次分同一口径（只计已配置主体，回答只提及本品牌时为第 1 名，与平均排名跳过这类回答不同）；已提及但缺少出现位置的回答只计入分母。纯增量字段，无 migration、无新查询参数。前端概览顶部改为七格「品牌数据概览」，其中品牌 AI 健康度（0.8 × 曝光分 + 0.2 × 口碑健康度）在前端合成，不是后端字段。已验证：`dotnet build Jogeoai.slnx` 0 错误，`DashboardAnalyticsTests` 32 项通过；5260 API 已于 2026-11-02 在 Claude 终端页签 c1 重启为新构建，优联近两周真实数据（对话 600、提及率 38.5%、首位 22.7%、前三 35.5%）与 3001 预览一致。Worker 未重启（本改动不涉及）。Trellis 任务 `11-02-overview-kpi-expansion`。

## 品牌概览主体逐日序列（2026-10-16）

`GET /api/v1/sites/{siteId}/analytics/brand-dashboard` 新增 `subjectTrends`：本品牌与所选竞品逐日的提及率、平均排名和样本数，只含当日有效检测数大于 0 的日期，与 `trend[]` 同一快照和时区日界；原字段不变，无 migration。前端洞察分析页与概览「品牌趋势」的竞品曲线使用该字段。已验证 `DashboardAnalyticsTests` 与 `DashboardAnalyticsSqlTests` 8/8、`dotnet build Jogeoai.slnx` 0 警告 0 错误，以及 5280 临时实例 Swagger 中文描述。`DashboardAnalyticsSqlTests` 只连 `JOGEOAI_DASHBOARD_TEST_CONNECTION` 指向的已迁移隔离库，未设置时跳过，且拒绝 `jogeoai` 业务库。2026-10-16 已按用户要求停止改动前启动的 5260 API，尚未重新启动；Worker 仍是改动前的进程（本改动不涉及 Worker）。

## 回答记录单条指标与总数（2026-10-17）

`GET /api/v1/sites/{siteId}/analytics/monitoring/records` 的响应类型由 `AnalyticsPage<MonitoringRecordView>` 改为 `MonitoringRecordPage`，新增 `totalCount`（同一快照、同一筛选含搜索和提及状态下分页前的记录数，翻页不变）；每行及 `GET …/monitoring/records/{checkId}` 详情新增 `brandMetrics`（`CheckBrandMetrics`：`ranking`、`exposure`），列表与详情由同一纯函数 `DashboardAnalyticsProjector.CheckBrandMetrics` 计算。单条排名 `check-subject-first-offset-v1` 按各主体在回答中的首次出现位置取名次，可用时分子分母均为 1；单条曝光分数沿用 `exposure-v1` 权重（提及 0/1 × 50% + 该回答内声量份额 × 30% + 自有外部引用 0/1 × 20%）。与仪表盘口径有两处差异：回答只提及本品牌时记第 1 名（仪表盘平均排名跳过这类回答）；回答未提及任何已配置主体时声量按 0 计，分数为 0 或 20（仪表盘返回 `ZERO_REQUIRED_DENOMINATOR`）。品牌未提及、缺少位置、未配置竞品、采集或分析未就绪时返回 `null` 并携带原因代码，不以 0 代替。无新路由、查询参数或 migration；自有引用判定抽为 `OwnCitationDomains`/`IsOwnCitationUrl`，`LoadFactsAsync` 行为不变。2026-10-17 已验证 `dotnet build Jogeoai.slnx` 0 错误，定向测试 122/122 通过（`DashboardAnalyticsTests`、`OwnCitationTests`、`MonitoringAnswerDetailTests`、`MonitoringAnswerApiTests`、`MonitoringRecordSearchTests`、`CitationDomainApiDocumentationTests`），5280 临时实例 Swagger 中文描述正确并据此重新生成前端类型；`DashboardAnalyticsSqlTests` 新增的总数与列表/详情一致断言已在临时隔离库 `jogeoai_dashboard_test_20261017`（22 份迁移）上通过 3/3；本机 5260 API 已于同日经用户授权用新构建重启（Worker 未动），真实账号页面核对待执行。（2026-10-22 起为 exposure-v2，见下文“提及识别 mention-v2 与曝光分 exposure-v2”）

## 引用域名详情（2026-10-23，后端）

供首页「引用域名排行榜」的域名详情抽屉使用。这些都是只读接口，复用 summary 快照，只有追加字段，没有 migration。前端抽屉已经在 Jogeoai.web 实现（见该仓库 README「引用域名详情抽屉」一节），并在 3001 真实 API 预览中核对过。

- 新增 `GET …/citation-domain-summary/domain-detail?snapshotToken=&domain=[&engine=]`，返回该域名的全部引用次数和我的引用次数、按平台的分布（不受 `engine` 影响），以及按快照时区逐日、补零的趋势（受 `engine` 影响）。全部引用次数和 `/domains` 行的口径相同。
- `/urls` 新增可选参数 `engine`、`q`（标题或 URL 包含匹配，1–100 字）、`mine`。这三个参数必须和 `domain` 一起使用，否则返回 400。行上新增 `isMine`、`myCitationEvents`、`promptCount`，以及 `domainRank`（域内 1..N，在 engine 过滤之后、q/mine 过滤之前排定；不传 `domain` 时为 null）。全局 `rank` 不变。不传新参数时，原有输出不变。
- 「我的」指引用 URL 命中本品牌在内容管理中的发布链接（包括 Worker 自动发现的链接），并满足与文章监控相同的发布时间、停用和监控范围门槛。没有登记的自有页面不算。这和首页 KPI 中按品牌域名判定的「自有引用」口径不同。
- `GET /api/v1/sites/{siteId}/monitoring/records` 新增 `citedDomain`，只返回引用了该域名的回答，参与总数和游标计算。详情接口接受这个参数，但只做校验。

2026-10-23 验证结果：
- `dotnet build Jogeoai.slnx` 0 错误。
- 定向非 SQL 测试 150/150 通过。
- 隔离库上的 `CitationDomainSqlTests` 通过 9/10，其中新增的 2 个都通过。剩下的 1 个失败是已知的旧测试：它期望的 provider 列表里没有 `doubao_api`，与本任务无关。
- `ArticleLinkMonitoringSqlTests` 2/2，`DashboardAnalyticsSqlTests` 3/3。
- 本机真实库只读冒烟（临时 5281 实例，没有重启 5260）：
  - szulink.com.cn 的 detail 总数 140 与榜单行一致，我的引用 46 与独立 SQL 逐平台核对一致。
  - 按 `citedDomain` 筛选的回答记录总数等于该域名的 `answerCount`（28/28、71/71）。
  - 各接口耗时都在 0.2s 以内。
- 5260 已于 2026-10-23 重启到新代码（终端标签「Jogeoai API 5260」），Worker 没有重启：Worker 侧只把门槛 SQL 提取为共享常量，行为不变。同日修复了一处 OpenAPI 问题：新 action 和旧的 `analytics/citations/domains/{domain}` action 同名，导致旧接口的参数说明被覆盖。新 action 已改名为 `CitationDomainSummaryDetail`，文档测试加了回归断言。证据见 `.trellis/tasks/archive/2026-11/10-23-domain-detail-backend/research/live-smoke.md`。

## 内容管理域名详情：自有标记与问题引用明细（2026-11-09）

Trellis 任务 `11-09-content-domain-detail-ownership`，无 migration：
- `POST /api/v1/sites/{siteId}/content/owned-urls`（`{ url, title? }`）把 URL 标记为自有：已有有效发布链接 → `unchanged`；只有停用链接 → 恢复该链接（文章已归档则恢复文章）→ `reactivated`；都没有 → 新建一篇 `published_import` 文章与有效链接（不抓网页、不扣积分，标题取请求或 URL）→ `created`。
- `DELETE /api/v1/sites/{siteId}/content/owned-urls/{urlHash}` 停用该 URL 摘要在本品牌下的全部有效链接，`published_import` 文章若已无有效链接则归档 → `disabled`；无有效链接 → `unchanged`。两个写接口 viewer 403，返回 `OwnedUrlMarkResult`。
- `GET …/analytics/citation-domain-summary/url-prompts?snapshotToken=&urlHash=[&engine=]` 返回单个引用 URL 在快照内按提问分组的引用次数（分组之和 = `/urls` 行 `citationEvents`，未分组最后），URL 不在快照 404。
- `/urls` 的 `isMine` 本来就按当前有效链接实时判定，标记后立即生效；`myCitationEvents` 仍受登记时间门槛限制，不回算历史。
- 验证：`dotnet build Jogeoai.slnx` 0 错误；定向测试 184 通过、9 跳过（隔离库 SQL，未设置 `JOGEOAI_CONTENT_TEST_CONNECTION`）。5260 已于 2026-11-09 17:52 用新构建在终端标签 c1 重启（Worker 未动）；真实数据核对 url-prompts（30 = 10 + 20、400/404）与标记后 `isMine=true`；真实库「移除」（链接停用、导入文章归档）与再标记（原链接恢复、文章恢复）已走查并还原。

## 首页分组环比与引用排行（2026-10-20）

`brand-dashboard` 的 `groups[]`（及 `/breakdowns`）改为按**提问分组**统计（提问当前的 `prompts.group_id`，未归组的提问计入「未分组」，`groupId = null`），不再按采集时的 Prompt 标签统计。顺序为分组创建时间、id，「未分组」排在最后。每组三项环比都是真实值（当前窗口 − 紧邻的前一等长窗口，同一分组按 `groupId` 匹配）：`previousPercentagePointDifference`（提及率百分点，原先恒为 null）、新增 `previousAverageRankingDifference`、`previousExposureDifference`。任一侧不可用或前期没有该分组时返回 null，不返回 0。`quality` 新增 `groupCount`；没有分组时原因代码为 `NO_PROMPT_GROUP_DATA`；`tagCount` 含义不变。已知限制：按提问当前所属分组统计，提问换组后历史数据会跟着移过去。

`citation-domain-summary` 的变更：
- 域名行新增 `rank`（全局名次，筛选后不重新编号）和 `previousRank`（前一等长窗口的名次，前期没有该域名时为 null；仅 `/domains` 和 `/evidence` 惰性计算，按快照缓存）。
- `meta` 新增 `previousFrom`/`previousTo`；`metrics` 新增 `distinctUrls`。
- 新增只读 `GET …/citation-domain-summary/urls?snapshotToken=&domain=&cursor=&limit=`（默认 50），返回引用文章（URL）榜：与域名汇总共用快照和母集，标题取自 `citation_events.title`，只给当前页查询；错误码与 `/domains` 一致。

以上都是追加字段，没有 migration。

2026-10-20 验证结果：
- `dotnet build Jogeoai.slnx` 0 错误。
- 定向测试 70 通过、3 跳过（`DashboardAnalyticsTests`、`CitationDomain*`，SQL 测试除外）。
- 临时隔离容器上，`CitationDomainSqlTests` 8/8、`DashboardAnalyticsSqlTests` 3/3 通过。临时容器和卷已删除；两组测试共用一个库并行跑会互相抢占分析队列，需要分开跑。
- 本机 5260 已于同日经用户授权用新构建重启（Worker 未动）。用测试账号对真实品牌做了只读核对：两期分组差值一致；首页 `domains`/`urls` 同一 snapshotToken，`distinctUrls` 等于 `filteredUrlCount`（881）；291 个域名的 `previousRank` 与单独请求前一窗口得到的名次逐一一致。
- 真实库数据量小，各接口中位耗时 20–40ms；108k 规模压测未执行。

前端对应 `Jogeoai.web` 的 `/overview` 分组总览、双榜单和 `/overview/citations`。

## 引用域名汇总（2026-09-30 本机部署状态）

新增只读 `GET /api/v1/sites/{siteId}/analytics/citation-domain-summary`、`/domains`、`/evidence`，普通回答详情可通过 `citationProjection=domain-summary-v1` 请求冻结归属补充。新投影统一国内/Cloro 合格回答母集、十一类网站类型、事件占比、回答覆盖率及当前品牌自有身份；原引用接口和首页 KPI 口径不变。

部署前需在目标环境经审阅显式执行 `016_citation_domain_projection.sql`，再执行 `017_detailed_analysis_completion.sql`，然后部署新 API/Worker。016 冻结每个 token 的投影规则；017 保存零引用也成立的详细分析完成证明。未来 detail-v1/v2 的事实与证明同事务写入；历史 v2 只有核心完成而没有详细证明时计为待分析。历史正常 v1 保留原子详细写入兼容。无自动历史回填、重算或数据库修复。

初次迁移与 SQL 回归在独立的 `jogeoai-citation-test-20260930` 容器 / `jogeoai_citation_test_20260930` 数据库完成，该测试容器已按用户确认清理。用户随后明确允许本机部署，2026-09-30 的 016→017 已在 `jogeoai-mysql-1` / `jogeoai` 执行成功，表结构及六条外键已复核。现有 5260 API 运行本次新构建且健康，无需重启；Worker 的磁盘构建已包含新写入逻辑，但 2026-09-30 该次核验时没有运行中的 Jogeoai Worker，未在该次部署中启动。

真实品牌页面已不再报告缺少引用投影表，但当前无合格统计回答；加法迁移不会补齐历史证明或更新已发布分析。未重算、回填或修复业务数据，原回答/引用/分析记录数量未因迁移变化。该结论仅对应上述本机环境，不表示其他环境已部署。该次部署未包含启动分析 Worker 或发起历史分析；回滚不删除原始引用、发布分析或新增证明表。精确命令及运行版本见 [本机部署报告](../Jogeoai.vue/.trellis/tasks/09-30-citation-domain-summary/research/local-deployment.md)。

契约与定向验证入口见 [.trellis/spec/backend/citation-domain-summary.md](.trellis/spec/backend/citation-domain-summary.md)。SQL 测试拒绝缺失或非隔离连接；文档生成测试使用无数据库宿主。实际结果及有限规模性能观测见相邻前端的 [任务验证记录](../Jogeoai.vue/.trellis/tasks/09-30-citation-domain-summary/verification.md)，不宣称生产容量已验证。

## 团队管理模块后端增量（2026-10-20）

为新前端「团队管理」二级模块（团队视图 / 计量中心 / 团队设置 / 品牌管理）补充：`GET /api/v1/team/summary`（`TeamSummaryView`：`range` 当前期与上一期、每品牌 `TeamBrandRow` 的 `mentionRate / exposure / averageRanking / monitoredPrompts` 四个 `PeriodMetric{current, previous, difference, unavailableReason}`、计数与 `enabledTargets`，`enabledEngines` 去重、`totals`；默认近 7 个本地日，`from/to/timeZone/provider/engine/siteId` 可选，单品牌分析失败只置该行不可用）、`GET /api/v1/credits/usage`（`CreditUsageView`：`days[]`（仅有消耗的日期，升序）、`totals[]`（按积分降序）、`totalCredits`、`activeDays`、`latest`；`from/to` 为 `yyyy-MM-dd`，跨度 ≤ 366 天，类型 `article_generation`（100/篇）/ `prompt_monitoring`（10/条）/ `other`，027 起新增 `article_monitoring`（10/链接/日））、品牌 `remark` / `description`（迁移 026）与 `CreditLedgerEntryType.expire`。实现：`TeamSummaryQuery` 逐品牌复用 `AnalyticsQueryStore` 的分析管线（每品牌一次准备并落快照，并行度 3）；纯规则在 Domain 的 `TeamSummaryProjector` / `CreditUsageAggregator`，无库测试覆盖。前端页面、夹具走查与真实验证记录见 Trellis 任务 `10-20-fe-team-management/verification.md`；2026-10-20 本机已执行 026、重启 5260 并完成真实验证（AC04 / AC08 / AC13 与四页浏览器核对）。

## 站点图标（2026-10-21 本机部署并实测）

引用来源列表的站点图标改由后端抓取并缓存，前端统一请求本站接口（Trellis 任务 `10-21-citation-site-icons`）。2026-10-21 经用户确认，028 已在本机 `jogeoai-mysql-1` / `jogeoai` 执行，5260 API 已重启为包含该接口的构建（开发环境开启 `AllowFakeIpRange`）。用临时会话（验证后已删除）请求截图中的 10 个引用域名：8 个返回 200，来源都是首页 HTML 声明（wohlerusa.com 返回真实 32×32 PNG，而不是伪装成 favicon 的 HTML）；inspectioncamera.cn 返回 404 并缓存 7 天；iesdouyin.com（抖音分享域名）站点本身没有图标，之后新增别名 `iesdouyin.com → douyin.com`，实测返回抖音 4286B 的 x-icon（来源 favicon，缓存在 `douyin.com` 行）。（当时 404 带 1 天浏览器缓存；改为 `no-cache` 后不再有这个问题，旧的浏览器缓存最晚 1 天后自然失效。）再次请求约 5ms 命中缓存，没有出站请求，`fetched_at` 不变。3002 真实 API 预览中，引用域名表和回答详情参考资料都显示真实图标，没有图标的显示彩色首字母。定向测试：SiteIcon 118 通过、1 跳过（隔离 SQL 未执行），ContentManagement 49 通过。其他环境尚未执行 028。

- 接口 `GET /api/v1/site-icons/{domain}`，需要登录（Cookie 或 Bearer），不区分租户。
  - 200：返回图标字节，`Content-Type` 是魔数识别出的真实类型（png / x-icon / gif / jpeg / webp / bmp），带 `Cache-Control: private, max-age=604800`。
  - 400 `INVALID_SITE_DOMAIN`：域名不合法（IP、localhost、`.local` / `.internal`、非 ASCII、超长等），不会发出出站请求。
  - 401 `AUTHENTICATION_REQUIRED`：未登录。
  - 404 `SITE_ICON_NOT_FOUND`：所有来源都拿不到，带 `Cache-Control: private, no-cache`。
  - 所有响应都带 `X-Content-Type-Options: nosniff` 和 `Content-Security-Policy: default-src 'none'`。
- 获取顺序：未过期缓存 → 首页 HTML 的 `<link rel=icon / shortcut icon / apple-touch-icon>`（先 https，连不上再 http，最多读 256KB，取前 3 个候选）→ `/favicon.ico` → `www.{域名}` 的同样步骤 → 第三方服务（Google faviconV2 宽度 ≤ 16px 的占位图会被丢弃；DuckDuckGo 返回 404 视为没有；Yandex `favicon.yandex.net/favicon/v2/{域名}?size=32` 宽度 ≤ 16px 视为占位，未收录时返回 1×1）→ 上级域名。
  - www 兜底只用于可注册域名且域名本身不以 `www.` 开头。可注册域名按启发式判断：两段，或倒数第二段为 `com/net/org/gov/edu/co/ac`、最后一段为两字母国家码的三段，例如 `sz-water.com.cn`。首页已跳转到 www、或站点自身剩余预算不足一次请求时，不再尝试 www；来源仍记为 html / favicon。
  - 子域名最终仍拿不到时，直接查询它的可注册域名（任意深度只额外查一次，中间层级不抓取），不会查 `com.cn` 这类公共后缀。上级域名走正常的缓存、合并和抓取流程，并按上级域名单独缓存；查到后，本域名以上级图标写入 found（30 天），查不到则保留本域名自己的 missing 结果。上级查询在释放全局并发名额后进行，避免子域名占满名额等待上级而死锁。
  - 别名先于以上步骤解析，后续都针对目标域名。不使用 icon.horse，因为未收录时它会生成字母图，无法和真实图标区分；SVG 继续拒绝。
- 出站请求走命名 HttpClient `site-icon`，复用 `ArticleSourceReader.CreatePinnedHandler` 和公网主机校验。重定向手动处理，最多 5 跳，每跳重新校验。拒绝 HTML 和 SVG，超过大小上限时在读取过程中直接中止。
- 迁移 `028_site_icons.sql` 新增全局表 `site_icons`，只做加法，可以重复执行。需要手动执行，并加 `--default-character-set=utf8mb4`。**先执行迁移再发布 API**；表不存在时该接口返回 500，前端会退回显示首字母，其他接口不受影响。只有 API 注册了这个服务，Worker 不需要。
- 迁移 `029_site_icons_yandex.sql` 放宽 `ck_site_icons_source`，允许来源 `yandex`；通过 `information_schema` 判断，可以重复执行。未执行时，来源为 yandex 的结果写库会违反约束，接口返回 500，前端显示首字母，因此要先执行 029 再发布包含 yandex 的 API，或者先把 `ThirdParty:Providers` 配置为不含 `yandex`。2026-10-21 经用户确认，029 已在本机 `jogeoai` 执行（重放一次无报错），之前测试写入的 64 条 missing 缓存已删除，5260 已重启。用本机 446 个真实引用域名（其中 `jtkjnkj` 不是合法域名）重跑：覆盖率由 381/445（85.6%）提升到 402/445（90.3%），来源分布为 html 289、favicon 66、google 41、yandex 9，另有 5 个子域名借用了可注册域名的图标；404 响应头实测为 `private, no-cache`。仍拿不到的主要是站点本身没有图标或首页不可达（例如 jiutaigood.com 的主域名 https/http 都超时，用完站点预算，没来得及尝试 www）。其他环境尚未执行 028/029。
- 配置节 `SiteIcons`（默认值见 `src/Jogeoai.Api/appsettings.json`）：

  | 配置项 | 默认值 |
  |---|---|
  | `ThirdParty:Enabled` | `true` |
  | `ThirdParty:Providers` | `["google","duckduckgo","yandex"]`（只认这三个名称，其他名称忽略） |
  | `FoundTtlDays` | `30` |
  | `MissingTtlDays` | `7` |
  | `TransientMissingTtlHours` | `24`（只因超时或网络错误失败时使用；已有图标在这种情况下继续返回，有效期顺延） |
  | `MaxIconBytes` | `102400` |
  | `RequestTimeoutSeconds` | `5` |
  | `TotalBudgetSeconds` | `25`（单个域名一次抓取链路的预算，上级域名另算。启用第三方时预留 `RequestTimeoutSeconds × min(2, 服务数)` 给第三方，默认站点自身和 www 兜底共用 15s） |
  | `MaxConcurrency` | `8` |
  | `AllowFakeIpRange` | `false`（仅开发环境：`appsettings.Development.json` 设为 `true`，额外放行 Clash TUN fake-ip 网段 198.18.0.0/15，DNS 预检和 `site-icon` 连接回调都生效；其他私网/回环/元数据地址仍拒绝，`ArticleSourceReader` 不受影响；非 Development 环境配置为 true 时启动记录警告并按 false 处理） |
  | `DomainAliases` | `{ "iesdouyin.com": "douyin.com" }`（域名别名：键为引用中的域名，同时匹配其子域名，值为实际取图标的域名；只做一跳，按值域名读写缓存，不合法条目启动时忽略并告警） |

  同一域名的并发请求在进程内合并为一次抓取。
- 契约与验证命令见 [.trellis/spec/backend/site-icons.md](.trellis/spec/backend/site-icons.md)。

<a id="local-dev"></a>

## 本机开发（macOS/Linux）

需要 .NET 10 SDK、Docker 和 Compose。`global.json` 指定 `10.0.301`，允许 `latestFeature` 滚动；本机已验证 SDK `10.0.400`。在项目根目录执行：

```bash
./scripts/setup-local.sh
```

脚本仅在 `.env` 不存在时从 `.env.example` 创建它，随后启动数据库并等待健康检查、还原依赖、写入 API/Worker 各自的 User Secrets，最后构建解决方案。业务表与功能迁移须按下文所需模块单独执行。已有 `.env` 会保留；重新执行会用其中的连接串更新 User Secrets。

在两个终端分别运行：

```bash
./scripts/run-local.sh api
./scripts/run-local.sh worker
```

每日问题监控也可以单独运行 `./scripts/run-local.sh monitoring`：运行 Cloro 采集和余额刷新、每日计划、App 任务截止处理、回答分析，并按配置启用豆包、DeepSeek、PackyAPI、口碑判定和自动重算 Worker，可与 `research` 进程同时运行。只启动 API 或 `research` 不会消费问题采集任务；需要保持监控 Worker 运行，生产环境交给进程管理器守护。

旧版 Worker 曾将外部任务已完成、但本地已超时的记录标为失败时，可用 `dotnet run --project src/Jogeoai.Worker -- --ReconcileCloroRun=<runId>` 对指定 Run 做一次外部状态重核；该命令只修复带外部任务 ID 且错误码为本地超时的 Check，完成后退出。正常 Worker 启动不再批量重开历史失败任务。

前端进入已登录工作空间时，`POST /api/v1/sites/{siteId}/prompt-monitoring` 幂等建立当前已启用问题的首轮采集和品牌时区每日主轮时刻的主计划（047 起由 09:00 改为 09:01，080 起改为 12:01；087 起 12:01 为默认值，可在后台系统设置修改，见[监控轮次时刻说明](docx/monitoring-round-times.md)）；品牌有「2次/天」的监控单元格时，另有品牌时区凌晨轮时刻（默认 00:05）的凌晨计划，只采这些单元格（见上文「品牌监控模型配置：回答模式 × 采集频率」）。已有计划的 POST/GET 会对账未来选择并返回当前/最近运行，不另建首轮或补跑；暂停的计划不会被登录自动启用。首轮键绑定问题版本、品牌分析配置与采集选择；跨实例 MySQL 命名锁防止重复建立计划。首次开启时，跟随团队默认配置且没有启用的可监控目标的品牌写入团队默认配置（048 起，见上文「团队默认监控配置」）；团队从未保存过默认配置时，2026-11-30 起写入主品牌当前启用的监控单元格；主品牌也没有启用单元格时仍按原规则：首次无目标时从目录选择 ChatGPT 的支持地区（当前 US）并保留提问语言，不能直接将品牌的 CN 地区作为 ChatGPT 采集地区。已有目标保持原配置。

2026-10-08 的 Gemini 增量复用这些表，新增 [021 加法迁移](db/migrations/021_gemini_result_quality.sql) 保存回答/来源质量及目标启用时间。Gemini 须由品牌显式启用，进入未来自动轮次，不加入启用前遗漏时隙；自定义计划和已冻结轮次不自动扩展。Check、监控列表和回答详情新增 `resultQuality`，区分明确空来源、未暴露、异常、安全过滤与截断，历史质量保持未知。021 已经用户授权部署至本机 `jogeoai`；优联科技 5 个原问题的 Gemini 单样本真实采集 **5/5 成功，保存 47 条引用**，数据库、Check、监控列表及同快照详情回查一致。实测暴露并修复了列表按长正文分组导致的 MySQL 排序内存错误，追加 87 项定向测试及单节点编译通过。原 169 项代码验证与本次真实验收分别记录；6 项隔离 SQL 套件仍未执行，不能据此声称所有数据库场景通过。手动采集当时的入口不扣项目积分（2026-11-27 起代码改为与自动监控同价预占，见下文「手动采集与采集计划计费」），Cloro 真实用量新增 5；自动监控仍为 10 积分/问题/目标/采样。已知 Run 汇总分析字段仍为旧常量，应以监控列表/详情判断本批实际分析完成状态。合同、结果全文及证据入口见 [Gemini 回答记录说明](docx/gemini-answer-recording.md)。

Copilot 沿用 Gemini 的按品牌显式启用策略，复用 Cloro、未来每日轮次和结果质量能力，新品牌默认仍仅 ChatGPT。2026-10-09 补齐 Copilot 专项样例与监控回归，并修复手动创建 Run 缺少 viewer 写限制的入口；242 项定向测试通过，零失败/零跳过。2026-10-10 在本机 `jogeoai` 完成 Copilot 手动实测（5/5 成功），并修复了每日计划时隙的命名锁事务缺陷。2026-10-11 已只读确认首个含 Copilot 的每日轮次：ChatGPT/Gemini/Copilot 各 5/5 成功，15 条分析完成，结算 150 项目积分；证据见 [本机状态核对](docx/local-state-verification.md)。前端可在「采集任务」页启用/停用模型，隔离 SQL 仍未执行。配置入口、积分估算及质量语义统一见 [Copilot 接入说明](docx/copilot-answer-recording.md)。

Perplexity 复用同一 Cloro 链路，没有新表、迁移或接口。2026-10-11 补齐 Perplexity 专项构造样例（18 项）并在 Worker、监控详情/API 用例加入 `perplexity`，定向 211 项全部通过（既有 Copilot 429 用例已在 key 池改动后另行修正）。Perplexity 没有版本字段，版本标记为不可用；检索词只取 `search_model_queries`，`related_queries` 不作为检索词。10-11、10-12 在本机 `jogeoai` 两次手动实采 5 个问题，Cloro 因 Perplexity 重大故障共 10/10 返回失败（未扣额度），本系统正确记为失败、未改品牌目标和计划；**尚未拿到真实回答**，任务已按现状归档，Cloro 恢复后可重新实采。按用户决定暂未为任何品牌启用，也不在每日监控中。2026-10-16 第三次实采仍 5/5 失败：Cloro 在提交阶段以 400 `MODEL_UNAVAILABLE` 拒绝（无法用未登录会话访问 Perplexity），未建任务、未扣额度；此后这类拒绝记为 `CLORO_MODEL_UNAVAILABLE`。详见 [Perplexity 接入说明](docx/perplexity-answer-recording.md)。

Perplexity 故障期间，Google AI Overview（`google-ai-overview`）作为替代回答面，复用同一 Cloro 链路，没有新表、迁移或接口。请求以 Target locale 作为 `hl` 界面语言。Google 没展示 AI 概览时，Check 记为无回答，`resultQuality.answerAbsence=ai_overview_not_shown`，不计入可见率分母。2026-10-16 定向 359 项测试通过（1 项需隔离库的 SQL 测试跳过）。本机 `szulink.com.cn` 5 个问题实采 5/5 成功，均出现 AI 概览，共 141 条引用，每题 5 Cloro 额度。已为该品牌启用每日监控（目标配置 9 → 10），首个含该引擎的每日轮次尚未发生。详见 [Google AI Overview 接入说明](docx/google-ai-overview-recording.md)。

2026-10-11 Cloro 多账号 key 池已实现，本机 `jogeoai` 已备份后执行 [022 加法迁移](db/migrations/022_cloro_api_key_pool.sql)。新代码依赖 022：其他运行库在执行 022 之前重启 API/Worker，Cloro 采集会停止领取任务，手动 Cloro Run 和 key 管理接口返回 503。一行代表一个 Cloro 账号（积分按组织共享，同一组织只录一个 key）。只有在提交被明确拒绝（401/403/429）时才换账号；超时或 5xx 仍按“提交结果未知”处理，不重提。轮询使用提交时的 key。所有账号都积分不足时，任务延后，最多等 2 小时后失败并释放用户积分预留；仅 429 冷却不计入。Worker 每 10 分钟刷新各账号余额。Cloro 配置、测试和 key 管理接口仅限系统管理员。定向测试 202 项通过、6 项依赖隔离测试库的 SQL 测试未执行。真实验收：故意无效的 key 被 Cloro 以 401 拒绝后，同一次调用内换账号提交成功；Worker 链路的任务绑定提交账号并轮询完成。两个任务各扣 7 Cloro 积分，不扣用户积分。真实的 403 积分不足、429 和 2 小时上限尚未触发。2026-11-29 起，池中没有可选 key（也没有仅在冷却期的 key）时，采集目标目录把 6 个国外模型返回为 `unavailable`，原因码 `CLORO_KEYS_EXHAUSTED` / `CLORO_KEYS_INVALID`（停用、未配置分别为 `CLORO_DISABLED` / `CLORO_NOT_CONFIGURED`），`GET /api/v1/providers/cloro/pool` 新增同一 `unavailableReason`；已勾选的国外模型保留，无 migration，需重启 API 生效。运维与回滚见 [Cloro key 池说明](docx/cloro-key-pool.md)。

2026-10-19 套餐与免费体验版后端已实现并在本机验收（[024 加法迁移](db/migrations/024_subscription_plans.sql) 已于备份后执行到本机 `jogeoai`，5260 API / Worker 已重启为该构建；其他运行库未执行）。每个租户一行订阅，注册默认免费体验版并按目录赠送 500 积分；付费套餐按开通日为锚每月清零可用积分再发放额度；品牌 / 成员 / 提问 / 竞品上限在 Store 事务内强制校验；升级只通过卡密兑换或系统管理员指派，不做平台内支付。API 定向测试、Swagger 中文核对与本机运行态验收（上限 409、指派、卡密、Worker 滚动与降级）见 [套餐说明](docx/subscription-plans.md)；隔离库 SQL 场景仍待授权执行，验收租户等临时对象待确认后清理。前端 `Jogeoai.web` 的升级套餐页、卡密兑换页与兑换码管理页已实现，2026-10-20 完成 fixture 走查和本机 5260 联调（临时会话已删除）；联调暴露并修复了回填租户免费版「已用」口径（消耗基线），本机已重放 024。

2026-10-20 豆包（`doubao_api/doubao`）作为第二个 API 回答 Provider 接入，主通道为火山方舟 Responses API 加 `web_search(sources=["doubao"])`，`captureMode=api`、`evidenceClass=api_response`，固定 CN/zh-CN，与 Cloro 共用 Run、`provider_tasks`、积分（同价 10 积分/问题/目标/采样）、`resultQuality`、分析与监控链路；独立 `DoubaoApiTaskWorker` 同步调用并一次事务入库，不依赖 Cloro key 池。豆包按品牌显式启用，新品牌默认仍仅 ChatGPT；方舟未配置时，手动 Run 返回 503 `DOUBAO_NOT_CONFIGURED`。每日时隙当前按 Provider 裁剪，见上文「采集完整性」。`resultQuality.answerAbsence` 新增 `empty_answer` 与 `safety_filtered`。方舟凭据由系统管理员经 `/api/v1/providers/doubao/settings` 写入数据库（025），不进 `.env`。豆包助手 API（与豆包 App 同源的 `doubao_app` 工具）beta 申请被拒，设置项保留 `requestMode=doubao_app` 占位，开通后只需扩展适配器。定向测试 600 项通过（含 Cloro 回归），构建通过，5260 API 与 Worker 已于 2026-10-20 重启为新构建；真实实采结果见 [豆包接入说明](docx/doubao-answer-recording.md)（待实测）。2026-10-30 本机设置行已写入方舟凭据、模型改为 `doubao-seed-2-0-lite-260428` 并启用；同日开通联网内容插件与豆包搜索 Custom 版后，直连方舟的 `sources=["doubao"]` 调用已成功；同日经 5260 API 与 Worker 端到端验收：管理员测试接口成功，测试租户单品牌 5 问题手动 Run 5/5 成功（引用 8 条、分析完成，手动 Run 不计费）；同日按用户确认给优联科技启用 `doubao_api/doubao` 并纳入每日 09:00 自动监控（10 提问 × 9 目标，每日约 900 积分），首次时隙 2026-10-31 09:00，结果待核对。

2026-11-08 豆包方舟 API（`doubao_api`）新增 `options.requestMode=messages`（Trellis `11-08-doubao-api-full-sources`）：改走方舟 Anthropic 兼容 Messages API（`/api/compatible/v1/messages`，`web_search_20250305`），引用记录豆包搜索召回的全部来源（每次搜索 20 条），不再只有 Responses 模式的 1–5 条正文角标引用；`parser_version=doubao-api-messages-v1` 区分新口径，Responses 模式保留为回滚选项，模式与 `apiUrl` 不一致时保存返回 400。实测 Responses/Chat 的任何参数都拿不到全部来源。本机 5260 API 与完整 Worker 已以新构建重启，设置行已切换；优联当日计划 Run 中切换后的 8 条豆包回答每条 20–58 条带标题来源，分析全部完成。定向测试 261/261 通过，构建通过；历史回答不回填。详情见 [豆包接入说明](docx/doubao-answer-recording.md) 第 3、4、7、9 节。

2026-10-21 国内 Playwright Collector 通道首次对 Jogeoai 真实闭环：本机用相邻 `Ai-visiblility-collector` 的豆包采集器完成 4/4 回答与引用入库（Run `e5e27060-…`，测试租户 `acc024-one.example.test`），监控列表与分析均可见。过程中修复了控制面三处合同缺陷（租约时间 `Z` 格式、`lease_until` 时区误判导致全部 `stale`、disposition 大小写）和国内结果缺少 `capture_mode`/`evidence_class`/`answer_present` 的入库缺口；采集器侧重审豆包 contract 并改为允许部分来源（豆包内联最多 12 条引用）。首次自动发送触发图片验证需用户手动完成；回答带账号个性化痕迹。方舟 API 通道（`doubao_api`）代码已就绪但按用户决定暂不配置凭据。细节见 [豆包接入说明](docx/doubao-answer-recording.md) 第 10 节。

2026-10-21 同一通道对真实品牌优联科技完成 8/8 采集（Run `ddc04f7e-…`）：采集器问题白名单改为运营批准清单（`COLLECTOR_APPROVED_QUESTIONS_FILE`），结果接口新增可选 `citationTitles`（与 `citations` 按位对齐）和 `searchQueries`，181 条引用全部带标题、8 条回答均有搜索关键词；优联启用 `domestic_collector/doubao` 目标后回答记录出现「豆包」页签，概览引用排行计入豆包引用。国内采集仍只能手动发起，不预留积分。同日追加：采集器把豆包回答转为 Markdown（去掉图片、视频与正文来源角标），优联 8 条已入库回答从豆包历史对话只读回填为 Markdown 并经分析任务重算（release v5）；前端豆包标识改为官方图标。细节见 [豆包接入说明](docx/doubao-answer-recording.md) 第 11 节。同日 `analytics/prompts` 的默认来源由仅 Cloro 改为全部三个 Provider，用户提问页按提问合并多来源、多版本的行。已在临时 API 5281 用真实数据核对，本机 5260 API 需重启后才生效。

2026-10-22 按用户要求，对优联科技当前启用的 10 个提问执行一次豆包网页采集（Run `d6877fc1-…`），10/10 成功，236 条引用全部带标题，10 条回答均有搜索关键词且后台分析完成；回答记录接口读回 10 条并与本轮 Check ID 一致。当前品牌每日 09:00 计划仅包含 4 个 Cloro 引擎，豆包网页通道仍需手动创建 Run 并启动外部采集器；支持定时计划的方舟 `doubao_api` 本机仍禁用且无凭据。本轮未修改业务代码、未运行代码测试。详情见 [豆包接入说明](docx/doubao-answer-recording.md) 第 12 节。

2026-10-25 再次按用户要求对优联科技当前 10 个启用提问完成一轮豆包网页采集（Run `9112f588-14f4-4a04-bf33-a0b3f4e3c69b`）：10/10 成功，358 条引用全部带标题，10 条回答均保留 Markdown 和搜索词，逐条详情与 SQL 确认 10 条分析完成；回答记录接口读回同一组 10 条。第 3 题页面检查停止后，从原对话校验完整提问和正文哈希，使用仍有效的原租约恢复提交；浏览器账本确认每题仅一次，没有重复发问。采集器已退出、spool 无待提交文件，API/Worker 继续运行。未修改业务代码，未运行代码测试；国内兼容 Run 概要的分析计数仍返回 `not_started/0`，分析结论以逐条详情与工作项为准。详情和验证命令见 [豆包接入说明](docx/doubao-answer-recording.md) 第 13 节。

2026-10-26 按用户要求直接完成优联科技当前 10 个启用提问的豆包网页采集（Run `b0203785-969b-4eb1-8c96-9b749576630b`）：10/10 成功，332 条引用全部带标题，10 条回答均保留 Markdown 和搜索词，逐条详情与 SQL 确认 10 条分析完成，回答记录接口返回同一组 10 条。两次发送前验证由用户手动完成后继续；一次队列顺序变化使用采集器已持有的有效租约接续。发现本机 Worker 未运行后以既有构建恢复完整 Worker，采集结束时 API/Worker 均在运行，采集进程已退出、spool 无待提交文件。未创建 Trellis 任务、未修改业务代码或运行代码测试；兼容 Run 概要仍显示 `not_started/0`，分析完成以逐条详情和工作项为准。详情见 [豆包接入说明](docx/doubao-answer-recording.md) 第 14 节及 [验证快照](docx/doubao-collection-20261026.json)。

2026-10-30 今日优联豆包网页采集已建 Run `54f34364-4591-4e60-8497-f7743b307d27`，但本机缺迁移 035，租约接口 HTTP 500；10 个任务仍全部 `pending/attempt_count=0`，尚未发问。035 另被一条历史人工归档审计的空失败码阻断；10:10 已按授权回填该审计并执行 035（见账号池条目），同一轮尚未续跑。页面探测 `ready`、Profile/spool 已释放。证据见 [豆包接入说明第 16 节](docx/doubao-answer-recording.md)。

2026-10-28 完成优联科技当日 10 个启用提问的豆包网页采集（Run `af5bf609-0de8-4ff2-a6ce-bfd4325b7208`）：10/10 成功、368 条引用全部带标题，Markdown 与搜索词齐全，10 条逐条详情和分析工作项均为 `completed`；回答记录的 10 条 Check ID 与本轮一致。第 5 题触发人工验证，用户完成后只读确认原草稿无消息或回答，再经正常租约恢复接续；该题租约尝试 2 次，其余 9 题为 1 次。按用户授权将昨天唯一未完成豆包任务置为 `terminal_failed/operator_archived`，保留已成功回答及全部审计，并归档已确认失效的 Profile 锁。采集已退出、spool 无待提交文件，API/Worker 继续运行；“采集任务不创建 Trellis 任务”的偏好已写入 `AGENTS.md`。未修改业务源码或运行代码测试。分析完成口径及操作证据见 [豆包接入说明](docx/doubao-answer-recording.md) 第 15 节与 [验证快照](docx/doubao-collection-20261028.json)。

2026-10-25 随后继续其他国内网页模型：文心 10/10（403 条引用）、元宝 10/10（278 条引用，全部有标题）均入库并完成分析，回答记录与 Run 的 Check ID 集合一致；千问入库 6/10、分析完成 6 条，其中 3 条正常回答共 63 条带标题引用，第 4–6 题为各 24 字符、无引用的简短拒答。第 3、4 题经用户手动验证后在原租约下恢复，第 7 题再次触发验证后，用户决定跳过千问剩余 4 题。采集进程已退出，无待提交密文，Profile/spool 锁已释放；控制面仍保留未完成任务。DeepSeek 按用户选择本次跳过；智谱被昨日 4 条待恢复任务及原来源卡片读取失败阻塞，两者尚未创建本日新 Run。现状、精确 Run/任务标识及恢复条件见 [国内采集记录](docx/domestic-collection-20261025.md)。本次未修改业务代码、未运行代码测试。

2026-10-22 文心一言网页通道已对优联科技同一组 10 个启用提问完成首次真实采集（Run `19a56c57-…`）：10/10 成功，每题尝试 1 次，291 条引用 URL，10 条后台分析完成，回答记录接口按文心筛选读回全部 10 条。沿用既有登录态，现场复核并修正文心“新对话”按钮规则，外置配置接到当前 5260 API，品牌启用 `domestic_collector/ernie`。本轮未修改业务源码、未运行代码测试。文心目前不上传引用标题和搜索关键词，正文自 2026-10-22 起为 Markdown（见下文）；网页通道仍需手动发起，其他国内平台未在本轮执行。详情见文心采集说明（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-22 腾讯元宝网页通道已对优联科技同一组 10 个启用提问完成真实采集（Run `f7d6bcaf-…`）：10/10 成功，每题尝试 1 次，263 条引用 URL（262 条带标题，覆盖 139 个域名），10 条后台分析完成，回答记录接口读回全部 10 条并核对 Check ID 集合一致。用户完成登录后复审页面规则，并修复相邻 Collector 元宝适配器对独立引用侧栏的读取与关闭；第二题停止后从原历史回答恢复提交，没有重发。元宝定向测试 9/9、类型检查与修改文件 lint 通过；后端未修改业务源码，未运行 .NET 测试。搜索关键词未知，正文自 2026-10-22 起为 Markdown（见下文），网页采集仍需手动发起。详情见元宝采集说明（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-22 千问网页通道已对优联科技同一组 10 个启用提问完成真实采集（Run `f021f463-…`）：10/10 成功，145 条引用全部带标题，覆盖 47 个域名，10 条后台分析完成；回答记录接口读回全部 10 条，Check ID 集合与本轮一致。相邻 Collector 已适配独立来源面板和带换行的空输入框提示。用户手动完成平台验证后，第 7、9 题从原对话恢复已有回答；第 7 题旧租约等待时超时，正常重领后提交，未重发问题，故该题控制面尝试计数为 2，其余 9 题为 1；浏览器尝试账本仍为 10 个不同任务和问题。千问定向测试 22/22、类型检查、修改文件 lint 与格式检查通过；后端未修改业务源码，未运行 .NET 测试。正文为纯文本，搜索关键词未知，网页通道仍需手动发起。详情见千问采集说明（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-28 千问当日轮次已完成（Run `da83f919-8c4b-48ab-a9b8-fa278700f3b2`）：台北时间 12:32:01 完成、12:32:42 核对，10/10 成功，220 条引用全部带标题，逐条详情与分析工作项均为 10 条 `completed`，回答记录的 Check ID 与本轮一致。人工验证由用户完成；空白原对话确认后接续，已生成回答从原对话核对恢复。第 4 题因两次等待验证超时，经正常队列重领至租约版本 3，其余 9 题为 1；浏览器尝试账本仍为 10 个不同任务/提问各一次预留。采集进程已退出，Profile/spool 无锁或待提交文件，API 与 Worker 继续运行。未创建 Trellis 任务、未修改业务源码或运行代码测试。分析摘要兼容字段的边界及证据详见千问采集说明（文档已于 2026-12-19 删除，见 git 历史）第 6 节及[最终快照](docx/qwen-collection-20261028.json)。

2026-10-22 文心、元宝回答改为 Markdown（Trellis `10-22-ernie-yuanbao-deepseek-markdown`）：相邻 Collector 的文心、元宝、DeepSeek 适配器接入与豆包相同的 Markdown 转换；元宝剔除列表圆点和来源角标，京东商品卡、相关视频卡移到正文下方（含图片、标题、标签、价格、店铺 / 来源与时长）。上述两轮的 20 条回答已在不重发提问的情况下，从原对话只读取回、按正文逐字核对后，在事务里按旧 SHA-256 替换；之后对本轮 20 条执行范围重新分析，发布 release v6（复用 280、重算 20），排名、提及与曝光指标逐条对比无变化。原始纯文本保留在 `collector_result_submissions`。新前端 `answerMarkdown.ts` 现在把 https 图片渲染为不带 Referer 的懒加载 `img`。Collector 定向测试 49/49、前端定向测试 13/13 及 `npm run build` 通过；后端未修改源码，未运行 .NET 测试。详情见文心、元宝两份说明的“回答格式化”一节。

2026-10-22 DeepSeek 网页通道（「智能搜索」开、「深度思考」关）已对优联科技同一组 10 个启用提问完成首次真实采集（Run `ed7d43ec-…`，Trellis `10-22-deepseek-collector-ulinktek`）：10/10 成功，每题尝试 1 次；回答为 Markdown（816–1702 字符）；149 条引用全部带标题，覆盖 60 个域名；10 条后台分析完成，回答记录接口读回全部 10 条，Check ID 集合一致。相邻 Collector 新增 `web_search_conversation` 采样模式和「搜索结果」侧栏来源读取，并在实页上复审后另存 DeepSeek 页面规则；品牌启用 `domestic_collector/deepseek`（目标版本 13 → 14）。Collector 定向测试 54/54、类型检查与所改文件 lint 通过；后端未修改源码，未运行 .NET 测试。搜索关键词未上报，网页采集仍需手动发起。详情见 DeepSeek 采集说明（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-23 按豆包 → 文心 → 元宝的顺序，对优联科技同一组 10 个启用提问完成新一轮网页采集：三轮各 10/10 成功，共 30 条回答、892 条引用、30 条已完成分析，每个任务尝试 1 次。回答记录接口的 Check ID 与三轮结果分别一致，三个加密 spool 均无待提交文件，会话和锁均已释放。文心“快速”按钮现显示为“对话”，现场确认仍选中 `fast` 模式后更新外置规则；元宝其中一题原回复只有视频卡片，按实际内容保存为 98 字符纯文本、无引用，并已只读核对历史对话，未重发。本轮未修改业务源码、未运行代码测试。Run ID、引用标题与搜索关键词边界、现场恢复及验证证据见国内网页顺序采集记录（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-24 对优联科技同一组 10 个启用提问，带统一前缀采集豆包、文心、元宝、千问、智谱。豆包、文心、元宝各 10/10，千问 8/10，智谱 6/10，共 44 条回答、44 条分析完成。千问剩 2 题，发送前遇到验证，已核实未发送，但控制面各已计 2/3 次。智谱 4 题已发送，原对话已只读捕获；其中排在队首的一题，有一个来源站点经代理不可达，来源读取失败关闭，4 题均未提交。相邻 Collector 修复了段落式输入框（豆包）带前缀时的回读，适配器测试 203/203 通过。千问、智谱 Run 汇总显示 `partial_failed`，但对应 Check 仍为 `pending`。详情和待处理项见国内网页五平台采集记录（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-23 在上述三个平台完成后，继续对优联科技同一组 10 个启用问题执行千问新一轮采集（Run `231ed328-…`）：10/10 成功，150 条引用全部带标题、覆盖 64 个域名，10 条后台分析完成，回答记录接口与本轮 Check ID 集合一致。每个任务的尝试计数和租约版本均为 1，浏览器账本为 10 个不同任务和问题。第 3、6、8、10 题的滑块验证由用户手动完成；第 3、6 题确认本轮临时对话未持久化后沿用原任务继续，第 8、10 题从原对话恢复已有回答。独立 spool 无待提交文件，会话已关闭、锁已释放。本轮未修改业务源码、未运行代码测试，网页采集仍需手动发起。详情见千问采集说明（文档已于 2026-12-19 删除，见 git 历史） 第 5 节。

2026-10-23 本地网页采集器统一问题前缀（Trellis `10-23-web-collector-question-prefix`）：相邻 `Ai-visiblility-collector` 在每次新发问时，发送“用户指定的独立查询、禁止引用历史问题、要求联网搜索说明 + 两个换行 + 当前原问题”，说明保留用户提供的全部原文及重复字词。覆盖共享浏览器入口的豆包、文心、元宝、千问、DeepSeek、Kimi、智谱清言、直接浏览器 ChatGPT/Gemini；任务快照、批准清单、尝试账本哈希和问题展示继续使用原问题。同一原任务重复构造不会累加前缀，纯文本、Markdown 与提交阶段均拦截问题回显。使用新版代码新启动的 Collector 进程生效；历史回答和已有加密 spool 不补前缀、不重采，Cloro 与官方 API 通道不在此次范围。仍保留逐题新建对话、空输入框和采样模式检查；提示词不能证明账号记忆被清除或实际联网，继续按页面状态与来源核验。前缀原文及恢复说明见 [Collector README](../Ai-visiblility-collector/README.md#browser-question-prefix)。Collector 定向测试 14 个文件、253/253 项通过，类型检查、修改文件的 lint 与格式检查通过；精确命令及失败重试记录见本任务验收报告。本轮没有创建真实采集 Run，未执行 .NET 或数据库测试。

2026-10-23 智谱清言网页通道已对优联科技同一组10个启用问题完成本轮采集（Run `84c9650d-…`，Trellis `10-23-qingyan-markdown-collection`）：10/10成功、140条引用URL（98个域名）、10条后台分析完成，回答记录与本轮Check ID集合一致。相邻Collector的智谱适配器接入已有Markdown转换器，每条回答保留标题、段落、列表及表格（2447–3883字符、10–31个段落块）；沿用指定原文前缀，每题新对话。第9题校验停止后从原对话严格核对问题及正文哈希并恢复，未重发；该题过期租约重领后控制面计数为2，其余为1，浏览器账本仍每题1次。独立spool无待提交文件，锁均释放。69/69定向测试、类型检查及修改文件lint/格式检查通过。引用标题和搜索关键词未上报，网页通道仍需手动发起；未回填历史回答、未修改后端/前端业务源码，未执行.NET或数据库测试。详情见智谱采集说明（文档已于 2026-12-19 删除，见 git 历史）。

2026-10-29 PackyAPI（Trellis `10-29-domestic-52pay-api-provider`）接入千问、智谱清言、Kimi 三个 API 回答 Provider（优联 10 题手动实采 30/30 成功；2026-10-29 已为优联启用三个目标；首个每日时隙 2026-10-30 09:00 已核对：packy 29/30 成功、积分 capture/释放对账一致，Kimi 1 项失败按规则释放积分，另有 3 条成功正文只剩英文搜索过渡行待处理，见说明 §5.2；2026-11-02 Worker 停了三天后重启，当天轮次 Kimi 10/10 被上游拒绝，本机设置行随后改用 `kimi-k2.6`，手动补采 10/10 成功，其中 2 条开头带搜索过渡文字，见 §5.3）：`packy_qwen/qwen`（`qwen3.8-flash` 关思考）、`packy_glm/zhipu_qingyan`（037 起 `glm-5.3-flash` + `reasoning.effort=low`，对应网页端“快速”）走 OpenAI Responses 流式接口加 `web_search`，来源为全部检索结果（只有 URL）；`packy_kimi/kimi` 走 Anthropic 兼容接口加 `web_search_20250305`（`max_uses=1`），来源带标题。每个 Provider 一把 PackyAPI 分组 key。代码与定向测试、迁移 036、5260 与完整 Worker 重启已完成；真实采集与品牌目标启用见 [PackyAPI 回答采集说明](docx/packyapi-answer-recording.md) §5。52pay 豆包与腾讯云混元未接入。

2026-11-08 PackyAPI 元宝（Trellis `11-08-packy-yuanbao-hunyuan`）：按用户要求先停用优联科技的 Kimi 目标（目标版本 19 → 20，Kimi 设置与 key 保留），再接入 `packy_yuanbao/tencent_yuanbao`（混元 `hy4`，Responses 流式 + `web_search`，`max_tool_calls=3`，`max_output_tokens=32000`）。该渠道思考关不掉，单题约 2.5–6 分钟，**不返回检索来源**，只记录模型打开过的网页，通常来源为 `not_exposed`，有回答正文和搜索词。迁移 046 已在本机执行，key 已写库并启用，API / Worker 已重启，优联已启用元宝目标（版本 21），当晚按用户要求又把元宝目标停用（版本 22，设置与 key 保留），2026-11-09 09:00 起的每日时隙预计不含 Kimi 与元宝（尚未核对）。首轮手动 Run 8/10 成功；2 题在 16000 输出上限下失败，上限提高到 32000 后补跑 2/2 成功，10 个提问都有元宝回答（引用均为 0），分析全部完成。首个包含元宝的每日时隙与管理员接口尚未核对，见说明 §6.4。

2026-10-23 DeepSeek 官方 API（`deepseek_api/deepseek`，Trellis `10-23-deepseek-api-provider`）作为第三个 API 回答 Provider 接入。通道使用 DeepSeek Anthropic 兼容接口加服务端 `web_search`，默认 `deepseek-flash`、关闭思考；回答为 Markdown，引用记录检索来源（接口不返回行内引用）。它与 Cloro、豆包共用 Run、`provider_tasks`、积分（每日监控 10 积分/问题/目标/样本）、`resultQuality`、分析和监控链路。原先写死豆包的目标、Run、计划和 503 判断已改为由 `AnswerProviderDefinition` 的 `DisplayName`/`PinnedSurface`/`NotConfiguredCode` 驱动，豆包的文案与行为保持不变；同步 Worker 抽出公共基类 `SynchronousAnswerTaskWorker`。本机已执行 030；Key 与 OpenAI Key 一样明文写入 `answer_provider_settings`；5260 API 与 Worker 已重启。优联科技已启用 DeepSeek API 目标，自动监控计划自 2026-10-24 09:00 起包含 DeepSeek。手动 Run `fc2227f8-…` 10/10 成功（约 85 秒，264 条来源、261 条带标题，9 题有搜索词），API 与 MySQL 逐条一致，分析全部完成，3001 的「DeepSeek」页签同时显示 API 与网页回答。与 10-22 网页轮次逐题对比：优联提及 API 2/10、网页 4/10，同 URL 9 条，API 回答平均长约一倍。定向测试 543/543 加文档测试 26/26 通过，`dotnet build Jogeoai.slnx` 通过；前端 vitest 51/51 与 `npm run build` 通过。每日轮次的积分结算与管理员测试接口待核对。详情见 [DeepSeek API 接入说明](docx/deepseek-api-answer-recording.md)。

2026-10-22 提及识别 mention-v2 与曝光分 exposure-v2（Trellis `10-22-mention-matcher-exposure-v2`）：
- **识别修正**：正文里的域名把 `www.` 视为主站（与引用侧 `normalized_url` 一致，不受“包含子域名”开关影响）；英文或数字别名紧挨汉字时也能命中（如“优联Ulinktek”）；汉字紧贴域名（如“访问www.x.com”）时取其中的 ASCII 片段比对。识别器版本变化后，`CreateJobAsync` 记为 `extractor_version_changed`，不复用旧事实，全量重算。
- **曝光分 v2**：单条回答 = 40 × 提及 + 30 ÷ 名次（未提及记 0）+ 20 × 按出现次数的声量 + 10 × 自有引用。概览、趋势、分组和团队汇总按合并口径计算：提及率、平均名次分、合并的出现次数声量、自有引用率。`ExposureScore` 新增 `positionWeight`、`positionScore`（`MetricMean`）；品牌已提及但缺少位置时，分数不可用（`SUBJECT_ORDER_UNAVAILABLE`）。v1 为 50 × 提及 + 30 × (1 ÷ 提及主体数) + 20 × 自有引用，名次不参与计算。分数在查询时实时计算，历史数据现在全部按 v2 显示。
- **本机验证**：重启 5260 API 与 Worker 后，对优联发起全站作业（release v7，重算 310 条、复用 0 条），补回 28 条漏判（Copilot 15、ChatGPT 12、Google AI Overview 1），没有由提及变为未提及的回答。概览（09-22 至 10-23）：提及率 21.7% → 30.7%，平均名次 1.91 → 1.83，曝光分 17.7 → 23.5（其中仅更换公式时为 16.4）。只写简称“优联”或只写型号的回答仍为未提及，因为品牌配置没有改动。本机其他站点仍保留 mention-v1 事实，等下一次作业时重算。
- **测试**：`dotnet build` 与定向测试（AnalyticsCore、DashboardAnalytics、TeamSummary、MonitoringAnswerDetail/Api、CitationDomainApiDocumentation、AnalysisSql、DashboardAnalyticsSql）共 125 个通过、3 个跳过（没有隔离库的 SQL 用例），0 个失败；`AnalysisSqlTests` 的数据库用例在没有隔离库时直接返回，没有真正执行 SQL。前端已重新生成类型，定向测试 131 个通过，`npm run build` 通过；回答详情的曝光分新增分项悬浮说明。

2026-10-22 品牌配置变化后自动重新分析（Trellis `10-22-auto-reanalysis-on-config-change`）：Worker 新增 `AnalysisRebuildWorker`，每 30 秒检查一次。站点的最新主体配置版本与已发布分析结果不一致，或识别器版本落后时，自动发起全站重新分析。配置变化要在最后一次修改后等待 60 秒，以合并连续修改；识别器升级则立即发起。这一机制走与手动 `POST analysis-jobs` 相同的路径，幂等键为 `auto-rebuild:{siteId}:cfg{n}:{extractor}`；已有进行中的分析时跳过；失败不自动重试。可用 `AnalysisRebuild:Enabled=false` 关闭。只改备注、描述不会触发。本机实测：Worker 重启后，另一个仍为 mention-v1 的测试站点被自动重算（4 条，3 秒发布）。给优联加临时别名后约 85 秒自动发布 release v9；删除临时别名后再次自动发布，提及数仍为 100 条，与改动前一致。每次修改只产生 1 个作业。前端在品牌识别配置或竞品保存后提示“约 1–2 分钟后自动重新分析历史回答”。验证：`dotnet build` 通过，定向测试 28 个通过（`AnalysisRebuildRulesTests` 8 个；新增的隔离库 SQL 用例因没有隔离库直接返回，检测 SQL 已在本机库上只读执行并核对）；前端 `team-brands-logic` 16 个测试通过，`npm run build` 通过。

每日问题监控的早期定向验证：`dotnet test tests/Jogeoai.Tests/Jogeoai.Tests.csproj --no-restore --filter 'FullyQualifiedName~PromptMonitoringTests|FullyQualifiedName~Jogeoai.Tests.CollectionScheduleTests'`。2026-09-29 实际通过 15 项；当时运行态确认该品牌只有一个每日计划，并发重放复用同一首轮运行。前端联调记录见相邻项目的 `docs/verification.md`。

API 默认监听 `http://localhost:5260`。启动脚本加载 `.env`；ASP.NET Core 本身不会自动读取这个文件。执行过 setup 后，也可直接使用 `dotnet run --project src/Jogeoai.Api --launch-profile http` 和 `dotnet run --project src/Jogeoai.Worker`，数据库连接由各项目的 Development User Secrets 提供。

`.env` 是本机实际配置，`.env.example` 只是模板，启动时不会合并或读取模板。模板中额外的知识库和国内采集配置按需填写，无需为了邮件注册补齐；邮箱配置使用 `Email__*`。启动脚本通过 Bash `source` 加载 `.env`，含空格的值必须加引号，例如 `Email__FromName='Jogeo AI'`。修改 `.env` 后需重启对应服务。

| 地址                                   | 预期结果                                                                                   |
| -------------------------------------- | ------------------------------------------------------------------------------------------ |
| `GET /health/live`                     | HTTP 200，`{"status":"ok"}`，仅检查 API 进程                                               |
| `GET /health/ready`                    | 数据库可连接且查询成功时 HTTP 200 `Healthy`；失败时 HTTP 503                               |
| `GET /openapi/v1.json`                 | Development 下返回 OpenAPI JSON                                                            |
| `GET /api/v1/providers/cloro/settings` | 系统管理员：查看是否已配置 Cloro（不会返回 API Key）                                       |
| `PUT /api/v1/providers/cloro/settings` | 系统管理员：保存 Cloro API URL 和启用状态；`apiKey` 可选，兼容写入 `default` 账号           |
| `POST /api/v1/providers/cloro/test`    | 系统管理员：提交并轮询一个 Cloro 任务，返回回答、引用、搜索词、受控摘要及所用账号后 4 位    |
| `/api/v1/providers/cloro/keys`         | 系统管理员：Cloro 账号 key 池的列表、新增、修改、归档与余额刷新（需要 022）                 |
| `GET /api/v1/providers/cloro/pool`     | 系统管理员：key 池概览（可用 / 耗尽 / 冷却 / 无效账号数、已知余额、最早恢复时间）           |
| `GET /api/v1/providers/doubao/settings` | 系统管理员：查看豆包（火山方舟）地址、模型、启用、超时、选项与凭据提示（不返回凭据，需要 025） |
| `PUT /api/v1/providers/doubao/settings` | 系统管理员：保存豆包设置；`credential` 为空时保留已保存凭据                                   |
| `POST /api/v1/providers/doubao/test`    | 系统管理员：用已保存设置向豆包提一个问题，返回回答、搜索词、引用、模型版本与用量摘要           |
| `GET /api/v1/providers/deepseek/settings` | 系统管理员：查看 DeepSeek 地址、模型、启用、超时、选项（含 `thinking`）与凭据提示（不返回凭据，需要 030） |
| `PUT /api/v1/providers/deepseek/settings` | 系统管理员：保存 DeepSeek 设置；`credential` 为空时保留已保存凭据 |
| `POST /api/v1/providers/deepseek/test` | 系统管理员：用已保存设置向 DeepSeek 提一个问题，返回回答、搜索词、检索来源、质量与用量摘要 |

请求示例见 [Jogeoai.Api.http](src/Jogeoai.Api/Jogeoai.Api.http)。Development 环境可打开 [Swagger UI](http://localhost:5260/swagger)，OpenAPI JSON 仍在 `/openapi/v1.json` 和 `/swagger/v1/swagger.json` 提供。

Swagger 是否启用由 `Swagger:Enabled` 控制；默认配置仅在 Development 打开。跨域由 `Cors:AllowedOrigins` 和 `Cors:AllowAnyOrigin` 控制，Development 默认允许前端本地调试，生产环境应显式配置可信来源。

Swagger UI 使用 API、Domain、Application 和 Provider 契约中的 XML 注释展示接口摘要、参数和响应说明；新增或修改公开接口时同步维护 Controller、DTO 和枚举的中文 XML 注释。

`POST /api/v1/providers/cloro/test` 的 `model` 可填 `chatgpt`、`perplexity`、`copilot`、`gemini`、`google-ai-mode` 或 `google-ai-overview`。这里选择的是 Cloro 的回答引擎/页面类型；若提供方返回具体版本，响应的 `model` 会保留它，否则可能回退为引擎标识，不能把该回退值当作具体模型版本。当前适配器没有额外传入 GPT 版本参数。

该测试是连通性检查：从提交到拿到回答最多等 30 秒（`CloroAdapterOptions.DiagnosticTimeout`，代码默认值，未绑定配置节），超时返回 504、`code=CLORO_TEST_TIMEOUT`，后台模型配置页显示「30 秒内未返回结果，判定为不可用」。超时前 Cloro 可能已建任务并扣额度。Worker 采集仍按原来的 1 小时总时长与 10 分钟生成时长等待，不受影响。

配置并测试 Cloro 的最小请求如下（`apiUrl` 填 Cloro 的异步任务地址，例如 `https://api.cloro.dev/v1/async/task`）：

以下请求都需要系统管理员会话（`Authorization: Bearer <admin-session-token>`）；更多账号通过 `POST /api/v1/providers/cloro/keys` 录入：

```http
PUT http://localhost:5260/api/v1/providers/cloro/settings
Authorization: Bearer <admin-session-token>
Content-Type: application/json

{"apiKey":"<your-cloro-key>","apiUrl":"https://api.cloro.dev/v1/async/task","enabled":true}

###

POST http://localhost:5260/api/v1/providers/cloro/test
Authorization: Bearer <admin-session-token>
Content-Type: application/json

{"model":"chatgpt","prompt":"What are the best products for...","country":"US"}
```

全局地址和启用开关存储在 MySQL 的 `cloro_provider_settings` 单例表中；执行 022 后，调用使用的 key 来自 `cloro_api_keys`，单例表里的旧 key 只为回滚保留。应用启动时会执行幂等的建表语句，部署工具也可以直接执行 [001_cloro_provider_settings.sql](db/migrations/001_cloro_provider_settings.sql)。API 响应和日志不会打印连接 Key。

首期业务数据库结构由 [002_visibility_foundation.sql](db/migrations/002_visibility_foundation.sql) 提供，包含租户、站点、Prompt、运行、Provider 任务、回答证据、积分流水和 Outbox 表。站点 Host 由应用规范化为小写后按字节精确唯一；引用 URL 限制为 750 个字符，以满足 MySQL `utf8mb4` 唯一索引上限。它不会在 API 或 Worker 启动时自动执行，也不会修改 `cloro_provider_settings`。本机手动执行时从 `.env` 读取连接信息，避免把密码写进命令历史或日志：

```bash
set -a; . ./.env; set +a
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/002_visibility_foundation.sql
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/003_domestic_collector.sql
```

`003_domestic_collector.sql` 使用信息架构检查保护增量列、索引和约束，开发环境可重复执行；它会回填 `visibility_checks.tenant_id`，并 seed 七个国内平台的 `consumer_web` 入口。

Cloro 业务链路需要在 003 之后显式执行 004：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/004_cloro_visibility.sql
```

上层管理与多样本采集需要在 004 后显式执行 005。执行时先停止旧 API/Worker 写入，迁移会核对旧 Check 能否按 Run/Engine 唯一回填 Target；遇到无法归属的旧行会报错并保留数据，修正后可重放：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/005_elmo_management_orchestration.sql
```

提及分析和核心指标需要在 005 后显式执行 006。先停止旧 API/Worker，迁移保留原 Check/引用并为可分析的历史回答建立工作项；服务启动不自动执行它：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/006_elmo_analysis_core.sql
```

Fan-Out 和引用细分需要在 006 后显式执行 007，同样先停止旧 API/Worker。迁移会为已有站点建立新分析版本及重算工作项，启动 Worker 后异步处理；旧发布版本可继续读取核心指标，细分接口在新版本发布前返回 `ANALYSIS_VERSION_NOT_READY`：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/007_elmo_detailed_analytics.sql
```

鉴权与品牌引导需要在 007 后显式执行 008：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/008_auth_brand_onboarding.sql
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/009_system_admin_provider_access.sql
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/010_research_provider_plaintext_credential.sql
```

细分引用 URL 规范化状态需要在 007 之后显式执行 011：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/011_dashboard_analytics.sql
```

知识库结构需要在 011 之后手动执行 012，再执行 013 以保存完整的写作上下文快照；API/Worker 启动不会自动执行迁移：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/012_rag_knowledge.sql
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/013_knowledge_context_snapshot.sql
```

其他环境部署内容管理需要在 013 后显式执行 014；先核对经授权的目标库和停写窗口，再执行迁移。本机 `jogeoai` 已具备该结构，不能把它当作测试库或清空对象：

```bash
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql -u"$MYSQL_USER" "$MYSQL_DATABASE" < db/migrations/014_content_management.sql
```

提问管理页面依赖 016–018 基础结构和 019、020 增量结构。2026-10-06 对本机 `jogeoai` 的只读实查已确认 019 的两张监控积分表、账本关联列/外键、计划跳过原因列，以及 020 的 `prompt_groups`、`prompts.group_id`、分组索引/外键均存在；本轮未执行迁移，也未验证该模块业务链路。其他环境仍须按目标库状态部署。018 的 `/question-groups`、`/questions` 接口已于 2026-11-07 从 API 下线（安全修复 C1，`questions`/`question_groups` 表与数据保留），原始需求见 [提问管理 PRD](docx/question-management.md)。019 增加监控积分预留/明细及计划跳过原因，依赖 005、014、018 创建的租户、站点、运行、检查、积分和计划表；020 将现有 `prompts` 接入可选的持久化分组，依赖 `prompts` 和 `sites`。016–018 已在本机运行库中存在，脚本只负责显式执行 019 → 020；API 和 Worker 启动不会自动修改数据库。仅针对本机 Docker Compose 数据库时，可从后端目录执行可重复的入口：

```bash
./scripts/migrate-local-feature.sh
```

该脚本读取后端 `.env`，要求 Compose 的 `mysql` 服务已经运行，先用只读 `SELECT 1` 检查连接，再用 `information_schema` 检查 016–018 的产物表和 019/020 所需基础表。脚本不会启动、重建或初始化 MySQL；服务未运行、连接失败或前置表缺失时，在发送任何迁移 SQL 前退出。检查通过后按顺序执行 `db/migrations/019_prompt_monitoring_credits.sql`、`db/migrations/020_prompt_groups.sql`。任一文件失败都会停止后续步骤并保留 MySQL 错误输出；修正后重新执行脚本会从 019 开始重放，迁移中的 `IF NOT EXISTS`/信息架构检查保护已存在对象。脚本不会执行 down migration、清空命名卷或被 API/Worker 自动调用。生产部署应在停写窗口审阅同一编号顺序后由部署流程显式执行，不能把本地脚本作为启动钩子。

`./scripts/migrate-local-feature.sh --help`（或 `-h`）只显示说明，不读取 `.env`、调用 Docker 或执行迁移；未知参数会报错退出。无参数调用才显式执行上述迁移流程。可运行 `python3 tests/test_migrate_local_feature.py` 验证入口的成功顺序、失败停止和参数边界；测试使用临时目录及模拟 Docker，不连接 MySQL。

执行后可在同一后端目录检查页面所需对象（查询结果不包含凭据）：

```bash
set -a; . ./.env; set +a
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql --protocol=TCP -u"$MYSQL_USER" "$MYSQL_DATABASE" -NBe \
  "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name IN ('analytics_snapshot_projections','check_detailed_completions','question_groups','questions','monitoring_credit_reservations','monitoring_credit_items','prompt_groups') ORDER BY table_name;"
docker compose exec -T -e MYSQL_PWD="$MYSQL_PASSWORD" mysql \
  mysql --protocol=TCP -u"$MYSQL_USER" "$MYSQL_DATABASE" -NBe \
  "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = DATABASE() AND ((table_name = 'prompts' AND column_name = 'group_id') OR (table_name = 'schedule_slots' AND column_name IN ('skip_code','skip_message'))) ORDER BY table_name, column_name;"
curl -fsS http://localhost:5260/health/live
curl -fsS http://localhost:5260/health/ready
```

上述检查命令只读取 schema 和服务健康，不证明迁移执行日期或业务链路通过；只读检查无需停服。执行迁移脚本前须确认 `.env` 指向经授权的目标库并安排相关 API/Worker 的停写窗口。

按提问平台范围的 042 不在 `migrate-local-feature.sh` 中，需单独手动执行（先迁移，再同时发布 API 与 Worker，回滚脚本在存在 custom 提问时拒绝执行），说明见上文「新增监测问题弹窗与按提问平台范围」。品牌知识库的 043 同样需单独手动执行，并且必须先于新构建的 API / Worker 重启，说明见上文「品牌知识库维度列表」。回答模式与采集频率的 047 也不在该脚本中，需用 root 单独手动执行，然后同时发布 API 与 Worker，说明见上文「品牌监控模型配置：回答模式 × 采集频率」。

知识库路由包括 `POST /api/v1/knowledge/documents`（公司级上传）、`POST /api/v1/sites/{siteId}/knowledge/documents`（品牌级上传）、`GET /api/v1/knowledge/usage`、`POST /api/v1/sites/{siteId}/knowledge/search` 和 `POST /api/v1/sites/{siteId}/knowledge/context`。上传文件大小上限为 100 MB，租户保留版本容量上限为 1 GB；对象下载始终经过鉴权，不返回公开对象地址。2026-12-08 起，在已有资料上上传新版本时，对象上传期间不再持有租户行锁和资料行锁；配额和版本号仍在入库事务内的租户锁下确定。被拒绝或重放的上传会删除已上传的对象。同一资料的并发上传，版本号按入库提交的先后分配。同日起，资料列表每页补全标签和版本只用 3 条 SQL；版本发布时，切片和向量记录按每批最多 200 行写入；启用 Qdrant 时，集合校验结果在进程内复用。列表返回项目统一的 `items`/`nextCursor` 游标分页，支持 `status`、`tag` 和 `documentType` 过滤；品牌列表另支持 `scopeMode=brand_only`。游标绑定租户、品牌和过滤条件，`status` 指逻辑资料状态（替换版本处理中时，旧版仍可用的资料保持 `ready`）。品牌详情、下载、更新、重试和停用路由也必须带品牌范围。上传响应同时给出 `latestVersion` 的处理状态和 `currentVersion` 的当前可用版本。 2026-10-19 起源码另有 `/api/v1/sites/{siteId}/knowledge/products*` 产品信息路由（原 `POST …/knowledge/links` 已于 2026-11-07 下线），依赖 023，见 [素材库产品信息说明](docx/knowledge-product-library.md)。2026-11-03 起产品路由与上传接口标记 deprecated，品牌事实改用 `/api/v1/sites/{siteId}/knowledge/items` 与 `/knowledge/extract-jobs`（依赖 043），见 [品牌知识库说明](docx/brand-knowledge.md)。

文件夹更新支持 `moveToRoot=true` 将目录移回根目录，并拒绝与 `parentId` 同时设置或移动到自身后代。

开发环境默认使用本地对象目录、确定性 Embedding 和 `Knowledge__VectorRoot` 指定的持久化本地向量目录；API 与 Worker 应共享这两个目录。确定性 Embedding 仅适合本机链路验证，实际语义相关度需用真实 Embedding 模型评估。需要 MinIO/Qdrant 时可执行 `docker compose --profile knowledge up -d`，再将 `Knowledge__Storage__Provider` 设为 `s3`、`Knowledge__Embedding__Provider` 设为 `openai-compatible`、`Knowledge__Vector__Provider` 设为 `qdrant`，并通过 User Secrets 或生产密钥管理系统注入对象存储、Embedding 和 Qdrant 配置；Qdrant collection 的模型档案和维度跟随当前 Embedding 配置，`Knowledge__Embedding__Dimensions` 必须设置为正数。默认 Compose profile 不会启动这些外部服务。

首次配置系统级研究 Provider 时，先注册用户并取得该用户 ID，再由数据库管理员在目标数据库中按精确 ID 授予系统管理员权限。下面的 SQL 仅是模板，执行前必须替换为已核对的用户 ID，禁止直接对共享业务库执行未审阅的示例：

```sql
UPDATE auth_users
SET is_system_admin = TRUE, updated_at = UTC_TIMESTAMP(6)
WHERE id = UUID_TO_BIN('<registered-user-id>') AND status = 'active';
```

授权后，使用该用户登录前端，进入「后台管理 → 模型配置」（`/admin/models`）。在「采集模型」中配置 Cloro 地址与 key 池、豆包、DeepSeek 及 PackyAPI 四个渠道。启用后重新加载监控配置即可看到目录可用性。在「功能模型」中分别维护通用模型和文章模型。也可调用 Provider 配置接口，提交 `model`、完整 `apiUrl` 和 `credential`。凭据按当前部署方案保存到 MySQL，列表接口只返回 `credentialConfigured` 和脱敏提示。撤销权限时将同一用户的 `is_system_admin` 改回 `FALSE`。

注册先调用 `POST /api/v1/auth/register/email-code` 发送 6 位邮件验证码，再向 `POST /api/v1/auth/register` 提交 `email`、`password`、`emailCode` 和可选 `displayName`。前端仅显示邮箱、验证码、密码三项，不提交 `displayName`。验证成功后才创建账号、初始团队和会话。163 邮箱使用 `smtp.163.com:465` 隐式 TLS；API `.env` 中的 `Email__Username`、`Email__Password` 需填写真实邮箱及 SMTP 授权码。本机已执行新增迁移 `015_registration_onboarding.sql`；2026-09-29 已验证保存后的凭据可通过 SMTP 登录（235），并重启 API 加载配置，健康检查正常。该 SMTP 登录结果不证明实际验证码投递；发送验证状态以注册引导说明中的日期记录为准。配置、合同及定向测试见 [邮箱注册与五步引导](docx/registration-onboarding.md)。

登录和当前用户接口为 `POST /api/v1/auth/login`、`POST /api/v1/auth/logout`、`GET /api/v1/auth/me`。品牌引导摘要使用 `GET /api/v1/onboarding`（包含初始品牌、步骤、`teamConfigured`、`required`），确认团队使用 `PUT /api/v1/onboarding/team`，品牌列表使用 `GET /api/v1/onboarding/brands`，指定品牌进度使用 `GET /api/v1/onboarding/{siteId}`，品牌创建使用 `POST /api/v1/onboarding/brands`，草稿使用 `PUT /api/v1/onboarding/{siteId}/draft`。创建新品牌须填写名称和品牌介绍，官网域名可留空；最终选择 1–5 个问题、0–10 个竞品，在单一事务中保存并完成引导，重复完成保持幂等。

品牌引导完成也提供 PRD 约定的 `POST /api/v1/sites/{siteId}/onboarding/complete` 别名；品牌设置可通过 `PATCH /api/v1/sites/{siteId}` 或 `PATCH /api/v1/sites/{siteId}/onboarding-settings` 写入，均需携带当前 `expectedVersion`。

引导第三/四步自 2026-11-11 起使用 `POST /api/v1/sites/{siteId}/prompt-suggestions/quick` 与 `POST /api/v1/sites/{siteId}/competitor-suggestions` 同步推荐，不抓取官网、不创建研究任务。问题候选默认约 8 条行业词 + 2 条品牌词，引导选择 1–5 条；竞品域名由模型给出、未经联网核验。接口只推荐、不落库、不扣积分，真实模型与完整新用户流程的验收边界见 [注册引导说明](docx/registration-onboarding.md)。

「新增监测问题」弹窗的 AI 推荐仍使用 `POST /api/v1/sites/{siteId}/brand-research` 创建异步任务、GET 查询、POST `/{jobId}/cancel` 取消。`industry-v2` 策略依次收集官网资料、提取有证据的业务画像、生成候选并独立审核；资料不足返回 `RESEARCH_NEEDS_INPUT`。弹窗使用 `singleRound=true` 返回本轮已通过部分，可通过 `reuseJobId` 复用画像换批。2026-11-27 起（本机 5260 已于当日用该构建重启，其他环境未部署）发起接口有额度：每个品牌同时只能有一个进行中的任务（409 `RESEARCH_ALREADY_ACTIVE`，`error.details.jobId` 为现有任务），每个团队滚动 24 小时内最多 20 次（429 `RESEARCH_DAILY_LIMIT`），见上文「品牌研究额度与公平领取」。详细参数、写法规则、抓取与租约边界统一见注册引导说明中的「异步品牌研究」，不与同步引导混用。

本机可在另一个终端运行 `./scripts/run-local.sh research`，只启动品牌研究 Worker；`./scripts/run-local.sh worker` 保持启动全部后台任务。2026-11-11 起引导第三/四步改用同步快速推荐，不依赖研究 Worker；研究任务仍供「新增监测问题」弹窗的 AI 推荐使用。定向验证与实际模型调用记录见 [注册引导说明](docx/registration-onboarding.md)。

例如管理员登录后可将 OpenAI 兼容接口写入数据库（`apiUrl` 应填写完整的 chat-completions 地址）。凭据字段会写入 `research_provider_settings.credential`；API 列表响应仍只返回末尾脱敏提示：

```bash
curl -X PUT http://localhost:5260/api/v1/research/providers/openai-compatible \
  -H 'Content-Type: application/json' \
  -H 'Authorization: Bearer <admin-session-token>' \
  -d '{"model":"gpt-6-luna","apiUrl":"https://api.openai.com/v1/chat/completions","credential":"<provider-api-key>","enabled":true,"priority":10,"webSearchEnabled":false,"timeoutSeconds":90}'
```

Development 下可用 `X-Tenant-Id` 调用 `POST/GET/PATCH /api/v1/sites` 及站点下的 `competitors`、`prompts`、`tags`、`targets`、`collection-previews`、`collection-schedules`。品牌、竞品、标签和 Prompt 列表统一返回 `{items,nextCursor}`，接受 `cursor` 和 `limit`（默认 50、最大 100）；游标绑定租户、站点及筛选条件。`PUT /targets`、配置 PATCH 要携带响应中的预期版本；Run 或导入提交另需 `Idempotency-Key`。新编排先选择已启用 Target 并取得预览，再以 `siteId` 和 `previewId` 创建 Run；返回的 Check 含 `runTargetId`、`sampleIndex` 和 Prompt 快照。相同幂等键和规范化 HTTP 请求返回原 Run，即使随后预览过期、Prompt/Target 编辑或 Cloro 停用；不同请求返回 409。归档的工作区仍可读取历史品牌、竞品、Prompt、标签、Run 和 Check。开发租户头只在 Development 生效，不能当作认证。

**授权基线（2026-11-07，安全修复 C1）**：所有 Controller 默认要求服务端会话，无会话返回 401 `AUTHENTICATION_REQUIRED`（Development 下带有效 `X-Tenant-Id` 的兼容桥除外）；当前会话豁免清单含注册发码、注册、登录、登出、存活探针、公开免费体检和博客。网页采集、App 节点与首次激活分别使用服务令牌、节点令牌与一次性激活码，采集健康探针公开。完整清单见 [SessionAuthorizationEndpointTests](tests/Jogeoai.Tests/SessionAuthorizationEndpointTests.cs)，新增会话豁免入口须同步该测试。`/mcp`、`/health/ready` 不受此策略影响。写操作统一经 `TenantWriteAccess` 判定（owner/admin/member 可写，viewer 403 `CONTENT_FORBIDDEN`），竞品/标签写入、引导完成与草稿、品牌研究发起/取消、分析重算均已纳入。本机 5260 API 已于 2026-11-07 13:26 用该构建重启（Claude 终端标签 c1，`run-local.sh api`），匿名 401、开发兼容桥、下线路由 404、`/mcp` 不受影响均已实测；无迁移；Worker 未运行、未重启。证据见 `.trellis/tasks/archive/2026-11/11-07-sec-authz-baseline/verification.md`。

**登录防护（2026-11-08，安全修复 C2）**：只统计登录失败、不限制 IP 访问次数；同一账号（规范化邮箱，含不存在的邮箱）连续失败 30 次后锁定 1→2→4→8→15 分钟（上限 15 分钟，可经 `Auth:LoginThrottle` 配置），锁定期内直接返回 429 `RATE_LIMITED` 与 `Retry-After`，不校验密码；成功登录复位。不存在或停用账号同样执行一次等成本假散列，不按计时区分账号是否存在。计数跨实例共享（迁移 045）。身份接口响应带 `Cache-Control: no-store`；浏览器默认只写 HttpOnly Cookie，响应体不再含 `sessionToken`，非浏览器客户端需带请求头 `X-Jogeoai-Session-Delivery: token` 才在响应体取得令牌（此时不写 Cookie），其他取值返回 400 `INVALID_SESSION_DELIVERY`。本机 5260 已于 2026-11-08 10:00 用该构建重启（终端标签 c1），证据见 `.trellis/tasks/archive/2026-11/11-07-sec-login-hardening/verification.md`。

可重复的隔离库 API 验证脚本在 [tests/stage1_api_smoke.py](tests/stage1_api_smoke.py)。运行前应让 API 指向已执行 001–005 的独立测试库，并准备测试租户与测试用 Cloro 设置；脚本创建测试记录，不运行 Worker，不调用真实 Cloro，也不清理测试库。设置 `STAGE1_ALLOW_SETTINGS_MUTATION=1` 时，脚本还会暂时停用测试库的 Cloro 设置以验证幂等重放，然后恢复为启用状态。

**手动采集与采集计划计费（2026-11-27，安全修复 D，Trellis `11-27-sec-manual-run-charging`）**：代码与不连库的定向测试已完成，无迁移；SQL 测试已在本机隔离库运行：`ManualRunChargingSqlTests`、`CollectionScheduleSqlTests`、`InstantCollectionSqlTests`、`AnswerModeSqlTests` 合计 22 项通过（首次运行 19 项通过、1 项跳过，跳过的用例随后接上提问范围测试库运行，所在测试类 3/3 通过），`PromptImportSqlTests` 9 项通过；`GeminiAnswerPersistenceSqlTests` 没有运行（它只接受 33318 端口的专用实例，本机没有）。本机 5260 API 与 Worker 已于 2026-11-27 22:07 用该构建重启，健康检查为 200，`prompt-monitoring`、`collection-schedules`、`visibility-runs`、`targets` 的只读接口经 Development 兼容桥返回 200；手动采集和自建计划时隙的积分预占与结算没有运行态验证。凡是会产生真实 Provider 调用的采集都先预占积分，是否计费不看计划名称，也不看客户端提交的字段。
- `POST /api/v1/visibility-runs` 的 `previewId` / `targetIds` / `tagIds` 形态与 `targets` 形态按每日监控同价预占（检测数 × 10），余额不足返回 402 `CREDIT_INSUFFICIENT` 且不创建运行，同一 `Idempotency-Key` 重放不重复预占；系统管理员发起的也扣所在租户的积分。
- 所有采集计划的时隙运行都预占积分（原先只有每日监控主计划和凌晨计划计费）；余额不足时该时隙 `skipped`（`CREDIT_INSUFFICIENT`），计划保持启用。
- 计划名称与数量：每日监控主计划、凌晨计划不能改名（409 `SCHEDULE_NAME_LOCKED`）；自建计划不能创建为或改名为它们的保留名称，含仅大小写、全角或重音不同的写法（409 `SCHEDULE_NAME_RESERVED`；App 采集计划名称仍是 400 `INVALID_SCHEDULE_NAME`）；每个站点的自建计划数量上限由 `Collection:Schedules:MaxCustomPerSite` 决定，默认 20，超出返回 409 `SCHEDULE_LIMIT_REACHED`。保留名称先在应用层近似判断，写入后再由 MySQL 按 `name` 列自身的排序规则比较一次，以后者为准（MySQL 按 `utf8mb4_0900_ai_ci` 比较的用例已在隔离库运行并通过）。
- 已知限制：数量上限不是严格上限，创建时对站点行持有的是共享锁，同一站点的并发创建可能同时通过检查而超过上限；采集计划没有删除接口，达到上限后只能修改并复用已有计划。
- 已知限制：预占可能长期不结算。对应 Provider 的 Worker 没有运行或被关闭（`Doubao:Worker:Enabled=false` 等）时任务停在 `pending`，任务租约反复过期时这条路径没有次数上限，两种情形下预占一直是 `held`、积分不回到可用余额，目前没有自动释放。它们在每日监控中原本就存在，手动采集计费后用户发起的手动采集也会遇到（创建运行时只检查 Provider 是否已配置，不检查 Worker 是否在运行）。
- `visibility_runs.requested_by` 由服务端写入（`user:{userId:N}`；Development 的 `X-Tenant-Id` 兼容桥为 `dev-bridge`）。请求体的 `requestedBy` 保留但不再存储，只参与 HTTP 请求摘要。没有 `http_request_hash` 的早期运行用原幂等键重放会返回 409 `RUN_IDEMPOTENCY_CONFLICT`，这是已接受的兼容性损失。
- `platforms` 形态（国内网页采集通道）不计费：非 Development 环境只允许系统管理员发起（否则 403 `ADMIN_REQUIRED`，在重放查询和运行存储调用之前判定），每次最多 200 个 Prompt、20 个平台入口（超出 400 `INVALID_RUN`）；Development 下行为不变。
- 采集预览 `CollectionPreviewView.estimatedAmount` 返回「预期检测数 × 10」，不再恒为空。
- 上线影响：已有的自建计划从发布后的下一个时隙开始计费，发布前须在目标库盘点。本机开发库 `jogeoai` 于 2026-11-27 只读核对没有自建计划（3 个租户的 5 个主计划、1 个停用的凌晨计划、1 个 App 采集计划），其他运行库尚未核对。API 与 Worker 须一起发布。前端 `Jogeoai.web` 的类型尚未按新契约重新生成。细节、已知限制与回滚见 [品牌监控配置说明](docx/brand-monitoring-config.md) §4、§9。

`POST /api/v1/visibility-runs` 的 Cloro 请求使用 `targets`：每个 target 包含 `provider=cloro`、六个已注册引擎之一、可选 `locale`/`country` 和空 `options` 对象；国内 Collector 的 `platforms` 请求仍保持兼容且不能与 `targets` 混用。运行历史使用 `GET /api/v1/sites/{siteId}/visibility-runs`，接受 `status`、`provider`、`from`、`to`、`cursor` 和 `limit`，返回 `{items,nextCursor}`；不存在或跨租户的站点返回 404。详情使用 `GET /api/v1/visibility-runs/{runId}`、`GET /api/v1/visibility-runs/{runId}/checks` 和 `GET /api/v1/visibility-checks/{checkId}`，Development 下必须携带 `X-Tenant-Id`。新国内 Check 同样冻结 Prompt 版本、标签、品牌词分类与主体配置版本；旧行的 `snapshotMissing=true` 表示回填信息不完整。Cloro Check 固定为 `captureMode=scraped`、`evidenceClass=observed_surface`；原始响应只保存受控脱敏内容或哈希引用。

### 提及分析与核心指标

Development 下带 `X-Tenant-Id` 查询 `GET /api/v1/sites/{siteId}/analytics/overview`、`visibility`、`share-of-voice`、`share-of-voice/leaderboard`、`prompts`、`evidence`；`GET /api/v1/sites/{siteId}/analytics/prompts/{promptId}` 从不可变 `prompt_versions` 读取历史版本与标签快照，并按同一筛选和快照返回引擎表现、每日趋势、最近 Run、搜索词/引用摘要和逐来源竞品差距。聚合详情中的 `checkHistoryPath` 指向 `GET /api/v1/sites/{siteId}/prompts/{promptId}/checks` 跨 Run Check 历史，`GET /api/v1/visibility-checks/{checkId}` 查看回答、引用和原文命中位置。生产环境未配置可信租户身份时，这些接口关闭。采集和分析状态分别返回；无回答、待分析、分析失败及缺失快照不会被算成未提及。

以下是省略 collectionScope 的旧客户端契约，发布「国内平台主备渠道」后不再适用：客户接口固定按平台合并，`source` 改为 `platformKey`，`sourceGroups` 改为 `engineGroups`。默认是站点时区最近 30 个当地自然日的实际观测。`analytics/prompts` 与品牌概览、监控接口一样，默认覆盖 `cloro`、`doubao_api`、`deepseek_api`、`packy_qwen`、`packy_glm`、`packy_kimi`、`packy_yuanbao`、`domestic_collector` 八个 Provider、`api`/`scraped` 两种采集模式及全部证据类别；每行对应一个 Prompt 版本与来源（`provider|captureMode|evidenceClass`），按提问汇总时分子与分母分别相加。显式传入的来源筛选原样生效。其余旧分析入口仍默认 Cloro `scraped/observed_surface`。`from` 含、`to` 不含，须提供带时区的 ISO 时间；支持 Provider、Engine、国家、语言、采集模式、证据类别、Prompt/版本、标签和品牌词状态筛选。第一个响应的 `meta.snapshotToken` 可传给图表、榜单分页和下钻；令牌 15 分钟后过期返回 `SNAPSHOT_EXPIRED`。未知参数返回 `INVALID_FILTER`，游标绑定筛选与快照。跨来源请求按 `provider|captureMode|evidenceClass` 返回 `sourceGroups`/`sourceTrends`；全榜要求单一来源。

提及按 Check × 稳定主体 ID 计一次，每处原文命中留证据。`eligibleChecks` 是成功、有非空回答且指定发布版本分析完成的 Check（N）；品牌可见性为品牌命中 Check 数/N，声量份额为品牌命中数/全部配置主体命中数，自有引用率为 N 中至少有一个自有外部引用的 Check 数/N。比率均返回分子、分母和值；零分母为 `null`，有效样本中的零命中为 `0`。`aggregationMode=latest_observation` 只在 Visibility/SOV 使用，按 Prompt 版本 × Target 整组替换主体向量，给出真实观测数、延用数与来源日期。

`POST /api/v1/sites/{siteId}/analysis-jobs` 带 `Idempotency-Key` 和可选 `from`、`to`、`promptIds` 创建重算，`GET /api/v1/sites/{siteId}/analysis-jobs/{jobId}` 轮询进度。重算中的进度计数最多滞后约 5 秒（2026-12-08 起，Worker 每个版本每 2 秒至多完整统计一次）；最后一条处理完时立即统计并发布，发布不受影响。

2026-12-09 起，Worker 领取分析工作项分两步：先不加锁取本轮候选，再按主键逐个加锁。领取只锁领到的那一行，不再锁住全部候选和对应的 Check 行；队列为空时不开事务。本机隔离库 1 万条重算从 355.9 秒降到 157.8 秒。一轮之内按候选的快照顺序领取，中途才变为可领的更早工作项在下一轮领取。

同日起，分析写回先在内存算出全部行，再按表多行写入（每批不超过 500 行、估算 2 MiB），一条 Check 仍在一个事务里，写入的行与旧实现逐行相同。含 2,002 个比较词的 Check 写回往返从约 2,018 次降到 20 次；本机隔离库按典型形态（每条 Check 6 次搜索、360 个比较词、21 条引用）重算 1,000 条，从 171.7 秒降到 30.6 秒。回滚方式是用上一个构建重启 Worker，不需要修数据。

同日起，后台 Worker 的空闲轮询会退避。涉及提及分析、品牌研究、文章生成、知识入库、产品解析、品牌知识条目同步、网址识别这 7 个 Worker：

- 队列为空时，领取不开事务；
- 每次空轮询把等待时间翻倍，最长 `IdlePolling:MaxDelaySeconds`（默认 10 秒），领到任务立即回到原间隔。新任务最迟约 10 秒内被领取。
- 回滚：设 `IdlePolling__MaxDelaySeconds=2` 后重启 Worker。

以下例外：

- 提及分析有待补的进度统计时，保持 3 秒；
- 口碑 Worker 不退避，登记延迟仍约 5 秒；
- 7 个 API 采集 Worker 的领取间隔不变，但租约过期恢复改为每个 Worker 至多每 30 秒一次。任务响应的 `requestedScope` 与 `effectiveScope` 明示实际范围：主体配置未变时复用请求范围外的已完成事实；主体配置变化时完整重建工作区以保持主体集合一致。新版本发布前继续读旧版本并标记 `configurationOutdated`。

### Fan-Out 与引用细分

`GET /api/v1/sites/{siteId}/analytics/query-fanout` 返回 Q 扩展事件、F 有扩展词 Check、C 成功 Check、Q/F、Q/C、F/C、搜索词暴露率及关联回答的品牌提及率。`query-fanout/queries`、`query-fanout/queries/{queryHash}`、`query-fanout/terms` 提供搜索词、Prompt 变体和中英文词项；公共 `analytics/evidence?queryHash=...` 下钻贡献 Check。搜索词只来自 Provider 返回字段；`queryAvailability` 区分 available、empty、not_exposed、unknown，旧空数组为 unknown。原数组仍在 Check 详情，分析时同 Check 去重并排除原 Prompt 和 unavailable 哨兵。中文词项采用单字及相邻双字，英文按字词边界；其他语言仅词项为 unavailable。

`analytics/citations` 返回外部引用事件数、成功 Check 数 C、有效 Check 数 N、自有引用率 `ownCitationRate`（N 中有自有外部引用的 Check 数/N）、自有事件占比 `ownEventShare`（自有外部引用事件数/全部外部引用事件数）、来源/页面类型分布和日趋势；多来源混合时 `ownCitationRate` 没有单一核心口径，值为 `null`。`citations/urls`、`citations/domains`、`citations/changes`、`citations/gaps` 提供榜单、前后等长窗口变化和竞品引用缺口；`analytics/evidence?urlHash=...` 或 `?domain=...` 下钻贡献 Check。域名详情内联最多 100 个 URL，`urlListPath` 指向同一快照下可继续翻页的 `citations/urls?domain=...`；域名筛选绑定 URL 榜游标，单个 URL 的事件份额仍以全部外部引用为分母。变化接口接受 `minimumEvents`（默认 2）、`declineThreshold`（默认 0.5）、`cursor` 和 `limit`（默认 50、最大 100），返回 `changes` 与 `nextCursor`；游标绑定快照和两个阈值，换筛选或阈值需从第一页重新查询。变化行的 `currentEvidencePath` 与 `previousEvidencePath` 分别固定当前和前期的同一分析版本及水位，指向可翻页的 `citations/evidence`；内联 `checkIds` 超过一百个时标记 `checkIdsTruncated`。URL/域名分别计算引用事件、不同 Check 和 Prompt 覆盖；同 Check 同 URL 只计一次，原始多位置仍在 URL/域名详情。`citations/google-internal` 单列已解析的 Google 搜索或购物链接，不计入外部引用分母。分类依据只使用不可变主体配置中的域名、维护的主机规则、URL 和标题，不访问引用页正文；未知归 other。消失仅表示比较窗口内未观察到。

这些入口复用核心分析的站点/租户、时间、模型、标签、来源筛选及 15 分钟 `snapshotToken`；分页游标绑定令牌与查询范围。完整模式的 Worker 每 10 分钟删除一次过期超过 1 小时的快照行及其投影子行（2026-12-08 起）。过期与已删除的令牌都返回 409 `SNAPSHOT_EXPIRED`。配置节是 `AnalyticsSnapshotCleanup`，回滚时设 `AnalyticsSnapshotCleanup__Enabled=false` 并重启 Worker。只接受 `aggregationMode=observed`，`latest_observation` 返回 `INVALID_FILTER`。成功但无回答的 Check 进入 C，也会派生已有搜索词和引用；待分析 Check 的细分事实计入积压，不被当作零事件。

针对性验证使用隔离测试库，不指向默认 `jogeoai` 业务库。MySQL 8.4 新库执行 001–006 并重放 006；另用合成旧数据在 001–005 升级库执行并重放 006，2 条原 Check 保留、1 条有回答的旧 Check 入队并因缺冻结 terms 标为配置 unknown。设置 `JOGEOAI_STAGE2_TEST_CONNECTION` 和 `JOGEOAI_STAGE2_UPGRADE_CONNECTION` 指向独立库后执行 `dotnet test tests/Jogeoai.Tests/Jogeoai.Tests.csproj --no-restore --filter 'FullyQualifiedName~AnalysisSqlTests|FullyQualifiedName~AnalyticsCoreTests'`：10/10 通过，覆盖 Prompt 编辑与快照并发；`dotnet build Jogeoai.slnx --no-restore`：0 警告、0 错误。`tests/stage2_api_smoke.py` 对独立库上的 Development API 验证了路由、快照、分页、跨租户、Prompt 历史版本、错误和中文 Swagger 摘要。测试脚本会生成独立测试库；2026-09-29 已按项目指引删除本机测试库及 `.local/store-smoke`，正式库仅保留全局 Provider 配置和平台种子。

第三阶段针对性验证在隔离库完成：001–007 新库执行及 007 重放、001–006 带旧 Check 升级库执行及重放、旧数据异步发布、固定 Q/F/C 与引用事件算例、位置证据、Google 分流、前后窗口变化、跨租户和快照/游标，以及 `tests/stage3_api_smoke.py` 的 HTTP 与中文 Swagger 摘要。多站点同租户的旧隔离库升级与 007 重放也已验证。最终跨阶段执行 `dotnet build Jogeoai.slnx --no-restore`（0 警告、0 错误）及 `dotnet test tests/Jogeoai.Tests/Jogeoai.Tests.csproj --no-restore`（62 通过、3 跳过），并在已迁移的隔离库上复跑第一、二、三阶段 HTTP smoke，均通过。鉴权与品牌引导另外完成 PBKDF2 会话、Provider 结构化结果、子域名匹配和临时端口 Swagger/401 冒烟验证。隔离测试库和临时 store 已于 2026-09-29 清理，未删除正式库的全局 Provider 配置或平台种子。独立 AnalysisWorker 从新 Check 入库提交到细分分析可查询实测 3.145 秒，低于正常负载 60 秒目标。分析查询读取窗口内 Check 事实并在应用内投影；同一 `snapshotToken` 的 Check、前期指标和细分事实由 API 进程内最多两个快照的有界缓存复用。按 PRD §9.3 在 108,000 Check、540,000 引用、10 并发、预热后实测的 Overview、Visibility、SOV、Prompt 列表、Fan-Out、Citations 入口 P95≤1.29 秒、Check 详情 P95 25.74 毫秒；引用变化在 45 天当前窗口与前期窗口、`minimumEvents=1`、`limit=50` 下 P95 158.38 毫秒，全站 URL 榜 P95 128.33 毫秒，域名筛选 URL 榜 P95 293.01 毫秒。硬件、索引、缓存状态及局限见 [压测报告](tests/perf/analytics-108k-20260927.md)。历史 Check 缺 `capturedAt` 时进入质量计数，不以创建时间冒充采集时间。

`CREATE TABLE IF NOT EXISTS` 只保证目标表已经存在时不报错，不会把旧版 `002` 自动升级到新结构；如果某个环境已经执行过不同版本的 `002`，必须新增编号 migration 做结构变更，禁止依赖重复执行覆盖旧表。

### 断点调试

用 VS Code 打开项目根目录，安装 C# / C# Dev Kit 扩展，执行一次 setup 后，在“运行和调试”选择 `Jogeoai API`、`Jogeoai Worker` 或 `Jogeoai API + Worker`，按 F5。配置会先启动数据库、构建项目，然后加载 `.env`。

如果终端已运行 API，先在对应终端按 Ctrl+C，再启动 F5 调试，避免 5260 端口冲突。命令行启动与接口已验证；VS Code 交互断点命中尚未实测。Development 默认使用 HTTP，不需要配置 HTTPS 证书；`https` profile 是可选入口。

### 配置与数据库维护

- 数据库绑定 `127.0.0.1:3306`；Compose 项目名为 `jogeoai`，服务名为 `mysql`。
- 连接信息保存在本地 `.env`，示例中的凭据只用于本机开发；不要提交真实密钥。
- 更改端口、数据库名或账号时，同时更新 `.env` 的 `MYSQL_*` 与 `ConnectionStrings__Default`，然后重新执行 setup。
- 已初始化数据卷的账号、密码和数据库不会随 `MYSQL_*` 自动更改，需要单独执行数据库变更。
- Cloro Key 和 API URL 不再从环境变量读取，而是通过上面的配置接口写入数据库；setup 只同步数据库连接串，启动脚本和 VS Code 会加载完整 `.env`。
- 查看数据库：`docker compose ps`、`docker compose logs --tail 100 mysql`。
- 交互连接：`docker compose exec mysql mysql -u jogeoai_app -p jogeoai`，按提示输入本地配置的密码。
- 停止 API/Worker 用对应终端 Ctrl+C；停止数据库用 `docker compose stop mysql`。命名卷保留数据，`docker compose down -v` 会删除数据库数据。
- `.gitignore` 已列出 `.env`、构建输出等排除规则；2026-10-11 核对时项目根目录仍未初始化 Git，没有可核对的提交或分支。

## 项目目录

| 目录                                            | 职责 / 当前状态                                                                                                               |
| ----------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------- |
| `src/Jogeoai.Api`                               | REST API 入口，已实现健康检查、鉴权/品牌管理、Cloro 配置/诊断、Visibility Run/Check、分析查询、品牌研究、知识库和内容管理接口 |
| `src/Jogeoai.Worker`                            | 后台进程，负责国内租约恢复、Cloro Submit/Poll、豆包方舟、DeepSeek API 与 PackyAPI 同步采集、分析、品牌研究、知识库摄取、品牌知识条目同步与网址识别、产品信息识别和文章生成任务 |
| `src/Jogeoai.Infrastructure`                    | MySQL 持久化、对象存储、文档解析、Embedding、向量索引和各业务 Store                                                           |
| `src/Jogeoai.Domain`、`src/Jogeoai.Application` | 领域模型、DTO 和跨层应用接口                                                                                                  |
| `src/Jogeoai.Providers.*`                       | Provider 契约、Cloro 适配器与 Domestic 项目中的豆包方舟与 DeepSeek Anthropic 兼容适配器；国内 Collector 控制面在 API/Infrastructure                        |
| `scripts/`、`.vscode/`                          | 本机环境和调试入口                                                                                                            |
| `docx/`                                         | 当前功能使用/运行说明、目标设计及参考索引                                                                                                        |
| `references/elmo/`                              | 项目内的只读 Elmo 参考源码，不参与 .NET 构建                                                                                  |

## 验证与后续工作

```bash
bash -n scripts/setup-local.sh scripts/run-local.sh scripts/migrate-local-feature.sh
docker compose config --quiet
dotnet build Jogeoai.slnx
curl -fsS http://localhost:5260/health/live
curl -fsS http://localhost:5260/health/ready
```

### 针对性测试原则

新增加或修改功能模块时，优先执行覆盖受影响行为的针对性测试，避免每次修改都运行全量测试。测试范围按变更边界选择：API 路由或中间件改动验证对应 HTTP 状态、响应和关键 Header；Provider 改动验证协议映射、超时和错误分支；数据库改动验证对应 migration、读写和约束；Worker 改动验证任务领取、重试和租约。

只有在跨项目公共契约、共享基础设施、解决方案配置或发布流程发生变化，或定向验证不足以覆盖明确的跨模块风险时，才扩大到 `dotnet build Jogeoai.slnx` 等验证，并记录扩大范围的原因。每次提交都应记录实际执行的针对性命令和结果；Provider 回归测试位于 `tests/Jogeoai.Tests`，运行时接口检查可使用 `curl` 或 Swagger UI。

纯 Markdown 文档或规则修改只验证链接、结构及事实一致性，不运行代码构建/测试。若修改了 Controller、DTO 或影响 Swagger 输出的 XML 注释，则构建受影响的 API 项目并检查对应 OpenAPI 摘要、响应和 HTTP 行为；记录本次实际执行的命令与结果。

数据库 migration 或集成测试完成后，应清理不再需要的临时测试表和测试库。清理前必须先列出对象、确认不属于共享开发库或业务数据，并取得确认后再执行删除；禁止用清理命令处理 `jogeoai` 业务库或命名数据卷。

当前能力和迁移状态见本文“当前实现”及各功能说明；内容管理的未完成需求和验收边界见 [内容管理说明](docx/content-management.md)，邮箱注册及引导见 [注册引导说明](docx/registration-onboarding.md)。其他目标环境的迁移仍需显式部署。真实页面采集仍需在独立 `Ai-visiblility-collector` 中配置 CN Profile、Service Token 和平台 contract 后执行。

### 国内 Collector 对接

API 使用 `Collector:ChinaServiceToken` 校验 `Authorization: Bearer <token>`；生产环境可通过 `Collector:ChinaTenantIds` 配置租户白名单。业务请求使用 `X-Tenant-Id` 和 `Idempotency-Key`。Collector 请求体中的 `region` 必须为 `cn`，结果必须带 `egressCountry=CN`。结果响应同时提供 `sampleId`（参考 Collector 合同）和 `checkId`（Jogeoai 业务查询）。

随后 Node.js Collector 使用 `/internal/collector/leases` 领取任务，按租约发送心跳，并把回答和公开引用提交到 `/internal/collector/results`；结果可选携带 `citationTitles`（与 `citations` 等长，单项可为 null）和 `searchQueries`（缺省时搜索词状态保持 `unknown`）。系统不会保存 Cookie、Profile 路径、Authorization Header、HTML 或截图。

2026-12-09 起，完整模式的 Worker 每小时删除一次 `collector_attempts` 里超过 30 天的心跳行（`event_kind = 'heartbeat'`），每轮最多 20 批、每批 1,000 行；领取、结果、失败等其他事件行不动。没有代码读取这些旧心跳，不需要迁移。配置节是 `CollectorHeartbeatCleanup`（`Interval`、`Retention`、`BatchSize`、`MaxBatchesPerPass`），回滚时设 `CollectorHeartbeatCleanup__Enabled=false` 并重启 Worker，已删除的行不需要恢复。

多账号模式：Collector 配置 `COLLECTOR_SESSION_PROFILE_ID` 后，在领取请求中带上账号 ID，并调用 `eligibility`、`failures`、`session-events`；不配置时行为照旧。账号登记、平台闸门、解除熔断和按账号指标见账号池说明（文档已于 2026-12-19 删除，见 git 历史）。

早期数据库业务模型的需求与迁移顺序见已归档的 [09-25 Collector PRD](.trellis/tasks/archive/2026-09/09-25-domestic-ai-collector-integration/prd.md)；当前实现状态以本文和现行任务记录为准。
