# Cloro 网页端与手机 App（安卓）

Google AI Overview 与 Google AI Mode 各有两个可以独立选择的采集目标。网页端保持原有目标键。界面中的「手机 App（安卓）」指由 Cloro 访问模型的移动版网页，使用与网页端相同的国家、语言、回答模式与品牌频率规则。ChatGPT、Perplexity、Copilot 和 Gemini 仍只有网页端。

> 前端去除网页采集与精简筛选（2026-12-12，只在 `Jogeoai.web` 源码中实现，尚未发布）：新前端不再展示安卓行、设备筛选、安卓联动和后台的安卓开关，回答记录不再显示设备标签；本文的接口与采集规则不变。发布新前端前须先关闭 `cloro_android` 开关，关闭后保存品牌目标时省略的安卓目标保持原状。见[源需求](frontend-remove-web-collection-filter-slim-prd.md)。

## 配置与计费

品牌监控和提问范围中新勾选 Google 网页端时，界面会同时勾选可用的安卓行，可以单独取消其中一项。品牌目标和团队默认单元格的写入接口按提交的实际选择保存。回答记录保留设备和 App 标签。国内原生 App 使用独立的设备绑定、任务队列和时隙。

两个设备各产生一条检测，均按每条 10 平台积分预占。Cloro 接受提交后逐条结算。每轮最多 20 个目标和 1000 条检测。如果只是加入安卓目标导致自动监控时隙超限，该时隙会剔除安卓目标，其余目标照常采集。时隙说明写明「Cloro 手机 App（安卓）目标加入后超过每轮监控上限…本时隙跳过安卓目标（未提交、未预留其积分）」，完成后的说明码为 `CHANNEL_TARGETS_SKIPPED`。品牌配置仍保留安卓勾选，账单视图的下一轮检测数与积分也按剔除后的规模计算。安卓当天不到期时不附说明；当天只有安卓到期时，时隙以 `MONITORING_NOT_DUE` 跳过并说明原因。桌面目标本身超限时，整轮仍跳过，跳过码为 `MONITORING_TOO_LARGE`。新增提问和保存品牌目标仍按原规则校验规模，超限返回 400 `MONITORING_TOO_LARGE`；品牌目标预估也仍按包含安卓的规模报告该阻断项。立即采集超过 1000 次检测时不采集。安卓使用 API 时隙，主轮为品牌当地 09:01，1 天 2 次另有 00:05。Cloro 的账号、并发与上游余额由桌面和安卓共用。自建采集计划保留原冻结选择，需要时可手动加入安卓目标。

## 接口与统计

| 位置 | 约定 |
|---|---|
| 目标、手动运行、团队默认 | 设备字段为 `device`。省略或传 `desktop` 生成历史桌面键；安卓键的 SHA-256 原文以 `\|device=android` 结尾。不支持安卓的引擎写入返回 400 `DEVICE_NOT_SUPPORTED`。 |
| Cloro 请求 | Google Search（AI Overview）发送 `device=android`，AI Mode 发送 `device=mobile`。桌面请求省略该字段。 |
| 概览、洞察、引用域名、口碑、团队概览 | 不传 `device` 合并两种设备。`android` 只含 Cloro 安卓；`desktop` 保留相同筛选条件下除 Cloro 安卓外的回答。 |
| MCP | 旧分页工具合并设备，传入带 `device`、原生 App 来源或 `collectionScope` 的快照会返回 `invalid_argument`。新工具 `get_collection_analytics` 支持按渠道汇总，`web` 包含 Cloro 桌面和安卓移动网页，`app` 仅指原生 App。见 [MCP 工具说明](mcp-access.md)。 |
| 引用域名下钻 | 汇总、详情和 URL 分页沿用同一快照、渠道和设备。带了设备的摘要在下钻时要传同值，不一致返回 400 `INVALID_FILTER`。 |
| 回答记录与详情 | Cloro 历史回答显示为 `desktop`，安卓为 `android`，其他提供商的设备为空。`channel=app` 仍表示国内原生 App。 |
| 系统管理员 | `PUT /api/v1/admin/collection-channels/cloro_android` 关闭后，目录和按旧契约签发的指标快照排除安卓，[新版报表](all-channel-analytics.md)保留已有安卓网页回答，后续采集不为安卓建任务、预占积分。在途任务继续，历史回答仍可查。重新开启会恢复原勾选。关闭期间新启用返回 400 `CHANNEL_DISABLED`；已含安卓的暂停自建计划仍可恢复，安卓目标在时隙中剔除，恢复时同时新增安卓目标仍返回 400。 |

## 发布与回滚

全新服务器 MySQL 卷首次启动时，默认镜像会执行包括 063 在内的初始化脚本。空库也会写入一次性回填标记。首次启动前按[部署说明 §2.3](deployment.md#23-启动)推迟 063，再依下列顺序发布。

1. 备份目标库。核对 `site_targets`、`visibility_checks`、048 的 `tenant_monitoring_default_cells` 和 060 的 `collection_channel_switches` 表及其渠道约束均已就绪。061 的博客表与设备迁移独立。用应用账号和 utf8mb4 客户端执行 [062](../db/migrations/062_cloro_device.sql)。初始开关为开启。未迁移时新代码可读写桌面配置，安卓写入返回 503 `DEVICE_SCHEMA_NOT_MIGRATED`。
2. 同时发布新 API 和 Worker，再发布由新 OpenAPI 生成类型的前端。旧 Worker 不识别设备，旧前端会把同模型的两行合并。
3. 取得真实调用的积分授权，两个 Google 引擎各跑一条安卓检测。核对设备、回答与来源 URL、Cloro 账号账单和平台积分。AI Mode 的 `mobile` 是否实际对应安卓 Chrome 仍需上游证据。
4. 向受影响团队提前通知。现有 Google 网页目标将加入安卓，同一提问会增加检测与积分消耗；历史趋势在启用日出现口径断点。上线前核对每轮规模、余额和每个 Cloro 账号的并发能力。余额不足会整轮 `CREDIT_INSUFFICIENT`。只因安卓超出上限时，时隙剔除安卓、桌面照常采集；桌面本身超限仍为 `MONITORING_TOO_LARGE`。
5. 执行 [063](../db/migrations/063_cloro_android_backfill.sql)，记录三个插入数。它扩展已启用品牌目标、团队单元格和自定义提问范围，并推进受影响的配置版本。范围中停用的桌面目标也可保留对应安卓范围键，实际执行仍以品牌启用目标为准。事务中的完成标记防止重放覆盖后续手动取消。
6. 到下一个到期时隙，逐项核对目标、检测、预占、结算、回答与分析分母。

### 上线通知样稿

> 从【启用日期】起，已监控 Google AI Overview 或 Google AI Mode 网页端的品牌，将同时监控对应的手机移动网页。同一提问在已选的每个设备上各执行一次、各计 10 积分。这两款模型的检测量可能翻倍。您可以在品牌监控配置中单独取消「手机 App（安卓）」。分析默认合并设备，比较启用前后的趋势时可选择「网页端」保持一致口径。请提前核对积分余额，整轮所需积分不足时，该轮将跳过。

### 回滚

回滚时先关闭安卓开关。列出并备份将移除的安卓品牌目标、团队单元格和自定义范围，取得确认，再运行 [063 回滚](../db/migrations/rollback/063_cloro_android_backfill_rollback.sql)。该脚本也会移除上线后手工新增的安卓配置。用新版本移除自建计划中的安卓目标，核对自动计划已重新生成，并等待所有含安卓的待处理时隙和在途任务结束，再回退前端及 API/Worker。可在 `collection_schedules` 与 `schedule_slots` 上用 `JSON_CONTAINS(selection_snapshot, JSON_OBJECT('device','android'), '$.targets')` 定位冻结选择。旧 Worker 会用桌面参数执行遗留的安卓任务，旧 API 会按旧口径解读历史回答。如需继续区分历史设备，保留新版本并保持开关关闭。已有安卓检测时保留 062 结构与来源历史；只在没有安卓数据的库执行 [062 回滚](../db/migrations/rollback/062_cloro_device_rollback.sql)。

## 验证状态

2026-12-02 已在隔离 MySQL 和 HTTP 夹具核对迁移与重放、旧库行为、设备请求体、租约、每条 10 积分的预占与模拟提交结算，以及设备筛选和历史回答展示。前端已通过生产构建、定向测试与浏览器夹具验收。

同日 20:09，本机共享库 `jogeoai` 备份后执行 062。22:18 重启 5260 API 与 Worker，目标目录返回两个 Google 引擎各自的安卓行。当日的本机发布记录止于这一步。2026-12-03 再次只读核对，三张表的设备列都存在，063 的 `cloro_android_rollout` 标记表尚不存在。真实付费冒烟、AI Mode 移动设备身份、来源与账单核对、对团队的通知和首个到期时隙仍待验收。见[部署与验证记录](../.trellis/tasks/archive/2026-12/12-02-cloro-web-android-channel/verification.md)。
