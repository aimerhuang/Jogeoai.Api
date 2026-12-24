# 后台任务监控：全平台任务大盘与计划时隙（无迁移）

系统管理员不进入任何租户，就能看到全平台此刻的排队与执行量、一段时间内的成功率与失败原因、异常的轮次，以及指定日期各计划时隙的执行结果和漏采原因。需求与设计见 `.trellis/tasks/archive/2026-12/12-12-admin-monitoring-overview/`（`prd.md`、`design.md`、`implement.md`），源 PRD 是 `docx/admin-cross-tenant-view-monitoring-prd.md` 第 5、6 节。本文与源码不一致时以源码为准。

> **2026-12-24（源码与隔离库测试完成，未执行迁移 093/094，未发布）**：大盘改为先按平台、再按渠道分组，轮次增加平台、渠道、备用补采筛选，计划类型增加国内平台计划，全局补采按平台返回。本文的接口、口径与补采各节已按新源码改写，随国内平台主备渠道一起发布，见[国内平台主备渠道](platform-collection-routes.md)。下面的状态与文末的验证记录属于各自日期的旧版。

**状态（2026-12-12）**
- 已完成：后端源码，4 个只读接口（`AdminMonitoringController`、`AdminMonitoringStore`、`AdminMonitoringRules`）。没有数据库迁移，不写审计，不改 Worker。
- 前端：`Jogeoai.web` 已有后台「任务监控」页（`/admin/monitoring`，三个页签）。2026-12-12 已按本机 5260 的 OpenAPI 重新生成 `src/types/generated/api.ts`，`src/api/adminMonitoring.types.ts` 的响应类型改为生成类型的别名（查询参数仍为前端收窄的手写类型）。
- 证据：构建、隔离库上的定向测试、前端测试与构建、内存夹具走查，以及 2026-12-12 本机 5260 重建后在管理员会话下的一次真实后端核对，逐项见文末「验证状态」。
- **没有验证**：未登录 401 与非管理员 403 的真实请求；轮次、时隙两个页签在真实后端上的渲染与筛选；执行计划和生产量级下的耗时；没有发布到任何环境。
- 发布前必读：执行计划核对按用户 2026-12-12 的决定延后到发布前，见「发布与回滚」。
- **2026-12-17 新增「全局补采」**（写操作，Trellis `12-17-backfill-today-regardless-collector`）：`POST /api/v1/admin/monitoring/backfill-today`，见下文「全局补采」。后端源码与隔离库测试完成；前端按钮在 `Jogeoai.web` 源码中实现；本机 5260 未重建，未发布。

## 接口

全部仅系统管理员可用；四个 GET 只读、不写审计，「全局补采」见下文：未登录 401 `AUTHENTICATION_REQUIRED`，非系统管理员 403 `ADMIN_REQUIRED`，权限校验先于任何数据读取。

| 接口 | 说明 |
| --- | --- |
| `GET /api/v1/admin/monitoring/overview` | 任务大盘：实时部分与窗口部分，先按平台、再按渠道分组 |
| `GET /api/v1/admin/monitoring/runs` | 轮次列表，游标分页。返回 `{ items, nextCursor }` |
| `GET /api/v1/admin/monitoring/schedule-slots` | 某一天（北京时间）的计划时隙与当天汇总。返回 `{ date, summary, items, nextCursor }` |
| `GET /api/v1/admin/monitoring/overdue-schedules` | 逾期未生成时隙的计划，游标分页。返回 `{ items, nextCursor }` |
| `POST /api/v1/admin/monitoring/backfill-today` | 全局补采（2026-12-17）：全部活动品牌当前周期还缺的组合重新下发或新排队，返回 `GlobalBackfillTodayView`；有实际下发时写一条审计 |

公共约定：

- `includeSystemTenants`：四个接口都有，默认 `false`，此时排除 `SystemTenants.All` 里的全部系统租户（目前 3 个：免费体检、网页采集验证题、公开榜单；SQL 按列表展开，不写死个数）。轮次、时隙、逾期计划接口里**显式传了系统租户的 `tenantId` 时以 `tenantId` 为准**，不受开关影响。
- 只统计未删除的租户（`tenants.deleted_at IS NULL`）；品牌不按状态过滤。
- `tenantId`、`siteId` 查不到时返回空结果，不是 404。
- 渠道按检测上的 Provider 判断，写成小写：`api`（国外平台、公开榜单与历史官方接口）、`app`、`web`（网页端采集、旧桌面网页与网页节点测试运行）。任务转备用后只计在最终的渠道上。
- 没有 503。口碑表（038）未迁移时，口碑判定的分析中数量为 0（与租户侧「任务透视」相同）；093 未执行时，备用补采数为 0。

### 概览的参数与内容

| 参数 | 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `window` | `today`、`24h`、`7d` | `today` | `today` 是北京时间当天 0 点到次日 0 点；`24h`、`7d` 是截止到现在的滚动窗口 |
| `part` | `all`、`live` | `all` | `live` 只返回实时部分（`window` 字段为 `null`），供页面 15 秒轮询。`part=live` 时也校验 `window` |
| `includeSystemTenants` | 布尔 | `false` | |

- **实时部分**（不受 `window` 影响）：排队中、执行中（合计与 `platforms[]`）；分析中的规则解析、口碑判定两个合计；进行中的轮次数与涉及的租户数；最早一条仍在排队的检测的创建时间 `oldestQueuedAt`，每个渠道行也带自己的 `oldestQueuedAt`（国内平台的检测可以排队数天，看渠道行才看得出国外平台有没有积压）。
- **窗口部分**：已完成、失败、未采集、成功率（合计与 `platforms[]`），渠道行另有 `backupTasks`（由备用渠道补采的任务数）；桌面网页采集器失败的采集任务数 `collectorFailedTasks`；失败原因 Top 10（原因码、类别 `failed` / `not_collected`、数量、涉及的 Provider 去重后按字典序）。原因码为空时写 `UNKNOWN`。
- `platforms[]` 每项为 `{ platformKey, channels[] }`，平台按 `ModelCatalog` 顺序，平台内按 api、app、web 排列。实时与窗口两部分各自只列计数不全为 0 的渠道。检测没有 Provider 时计入 `api`。
- 不看 `visibility_checks.device`：移动网页的检测并入同一平台的 `api` 行。

### 轮次列表的参数

| 参数 | 规则 |
| --- | --- |
| `state` | `active`（默认，`queued`、`running`）、`finished`（`succeeded`、`partial_failed`、`failed`、`cancelled`）、`all` |
| `status` | 可重复，轮次的 6 个状态之一；与 `state` 取交集，交集为空返回空页；未知状态 `INVALID_QUERY` |
| `tenantId`、`siteId` | GUID |
| `provider` | `AnswerProviderDefinition.All` 的 Provider、`app_collector`、`web_collector`（网页端采集，2026-12-21 起）、`domestic_collector`（桌面网页采集）之一，其他值 `INVALID_QUERY`。轮次里任意一条检测由它采集即命中 |
| `platform` | 平台代码，例如 `doubao`；轮次里有该平台的目标即命中 |
| `channel` | `api`、`app`、`web`；轮次里任意一条检测由它采集即命中，转备用后以最终渠道为准 |
| `backupOnly` | 布尔，只看含备用补采任务的轮次；093 未执行时返回空页 |
| `minFailureRate` | 0 到 1，只对已结束的轮次；传了以后结果只含已结束的轮次；检测总数为 0 的轮次不命中 |
| `stuckMinutes` | 1 到 14400，只对进行中的轮次：创建时间早于 N 分钟前 |
| `from`、`to` | 按创建时间 `[from, to)`。都不传时：`state=active` 不设时间范围，`finished`、`all` 为最近 24 小时；只传一个时另一个按 24 小时补齐（只传 `from` 时 `to` 不晚于现在）。`from >= to` 或跨度超过 7 天 `INVALID_QUERY` |
| `includeSystemTenants` | 见公共约定 |
| `cursor`、`limit` | `limit` 1–100，默认 50。按创建时间倒序（同一时间按轮次 ID 倒序） |

- `platform`、`provider`、`channel`、`backupOnly` 同时使用时，要求是同一平台的检测满足。
- 互斥组合返回 `INVALID_QUERY`：`minFailureRate` 与 `state=active` 同传、`stuckMinutes` 与 `state=finished` 同传、`minFailureRate` 与 `stuckMinutes` 同传。
- 每行：轮次 ID、租户（ID、名称、状态、是否系统租户）、品牌、`providers` 数组（实际采集用到的，去重）、`channels` 数组（按 api、app、web 排列，没有目标时为空数组）、`backupTasks`（由备用渠道补采的任务数）、`fromSchedule`（`requested_by` 以 `schedule:` 开头）、状态、`checks`（总数、成功、失败、未采集、未结束）、创建 / 开始 / 结束时间、`durationSeconds`（已结束：结束 − 创建；进行中：现在 − 创建）、`failureRate`（只有已结束且总数大于 0 时有值）、`topErrorCode`（出现最多的错误码，并列取字典序最小，空码记 `UNKNOWN`；桌面网页轮次另计采集任务的错误码）。
- 「失败率高」只做筛选，不做排序。

### 时隙列表的参数

| 参数 | 规则 |
| --- | --- |
| `date` | `yyyy-MM-dd`，北京时间，默认今天；按时隙的物化时间（`schedule_slots.created_at`）归日。早于 30 天前、晚于今天或格式不对 `INVALID_QUERY` |
| `kind` | `daily`、`domestic`（国内平台计划）、`app` 与 `web`（已退役，只出现在历史时隙）、`custom` |
| `outcome` | 可重复，9 种执行结果之一（见「执行结果判定表」），未知值 `INVALID_QUERY` |
| `skipCode` | 1–64 个字符，只匹配状态为 `skipped` 的时隙，区分大小写。completed 时隙上的说明码在 `noteCode` 里，不被匹配 |
| `problemOnly` | 布尔，只看异常时隙 |
| `tenantId`、`siteId`、`includeSystemTenants` | 见公共约定 |
| `cursor`、`limit` | 同轮次列表，按物化时间倒序 |

- **`summary` 是当天全量**，只受 `date` 和 `includeSystemTenants` 影响，不受其余筛选影响（原因筛选项由它生成，不会随筛选消失）：
  - `byKind`：固定五行 `daily`、`domestic`、`app`、`web`、`custom`，每行是 9 种执行结果的数量、总数和异常数；
  - `skipReasons`：当天实际出现的跳过原因（原因码、数量、涉及的租户数、`normal` 是否在「正常跳过」名单内），按数量倒序、再按原因码；空码写 `UNKNOWN`；
  - `problemTenants`：异常租户，按异常时隙数倒序最多 50 个，每个带 `topReason`（skipped 用原因码，其余用执行结果名）；`problemTenantCount` 是真实总数；
  - `overdueSchedules`：此刻逾期未生成时隙的计划数，与 `date` 无关。
- 每行：时隙 ID、租户、品牌、计划（ID、名称、`kind`、`variant`）、`localSlotKey`、时区、`instant`（是否为即时或补采时隙，只在 `kind` 为 `domestic`、`app`、`web` 时判定）、物化时间、原始状态、`outcome`、`problem`、`skipCode` / `skipMessage`（只有 skipped 有值）、`noteCode` / `noteMessage`、`missedSlots`、关联轮次（ID、状态、检测数；没有时为 `null`）。
- 任何查询都不读 `selection_snapshot`（大 JSON）。

### 逾期计划的参数

`kind`、`tenantId`、`siteId`、`includeSystemTenants`、`cursor`、`limit`。条件是计划已启用且 `next_slot_at` 早于现在 15 分钟以上（整 15 分钟也算），逾期最久的在前。每行：计划 ID、名称、`kind`、`variant`、租户、品牌、应执行时间、已逾期秒数、时区。不带 `kind`、`tenantId`、`siteId` 时总条数等于 `summary.overdueSchedules`。

正常情况下列表是空的。Worker 每次只物化一个到期计划，排在最前面的计划反复出错时，后面的计划会跟着逾期，所以先看第一行。

### 错误码

| 状态 | 错误码 | 何时 |
| --- | --- | --- |
| 400 | `INVALID_LIMIT` | `limit` 超出 1–100 |
| 400 | `INVALID_CURSOR` | 游标无法解析 |
| 400 | `INVALID_QUERY` | 取值不在允许范围（`window`、`part`、`state`、`status`、`provider`、`platform`、`channel`、`kind`、`outcome`、`date`、`skipCode` 长度）、`minFailureRate` / `stuckMinutes` 越界、互斥组合、时间范围不合法或超过 7 天 |
| 401 | `AUTHENTICATION_REQUIRED` | 未登录 |
| 403 | `ADMIN_REQUIRED` | 不是系统管理员 |

`tenantId`、`siteId` 不是合法 GUID，布尔、整数、小数或时间无法解析时，由框架返回默认的 400，不带上表的错误码。窗口查询超时（每条 15 秒）返回 500。

### 全局补采（2026-12-17）

用户 2026-12-17 决定：不做租户侧补采按钮，由系统管理员在后台一键检查全部品牌、全部平台，当前周期没有采到结果的组合不管采集端是什么原因都重新下发。

- **接口**：`POST /api/v1/admin/monitoring/backfill-today`。仅系统管理员（未登录 401、非管理员 403，先于其他校验）；冻结豁免为 `SystemAdministrator`。请求头 `Idempotency-Key` 必填：缺失 400 `IDEMPOTENCY_KEY_REQUIRED`，不是 8–191 个字符 400 `INVALID_IDEMPOTENCY_KEY`；请求体可省略，`{ "reason"?: string }` 超过 500 字符 400 `INVALID_REASON`。
- **范围**：活动或冻结团队下、启用了任一监控平台的活动品牌，排除内部系统租户（与按模型「补采今日」相同，只是不按模型过滤）。按团队名称、品牌名称逐个、顺序、同步处理。
- **每个品牌**：团队冻结记 `TENANT_FROZEN`；否则国外与国内分开处理，各自判断余额，须够该部分的全部新组合，不够则该部分整体跳过。
  - 国外平台：补今天失败或未生成的组合，建一轮按每日监控计费的运行。
  - 国内平台：按各平台当前频率的周期判断，任一渠道已采到就不补；没结束的任务原地重新下发，不另扣积分；问题可能已发出的先尝试转备用；正在采集的跳过；都已结束且未采到或没有任务的新排队。各状态的处理见[国内平台主备渠道](platform-collection-routes.md) §7。
  - 某个平台在 App 或网页端暂停时，新任务改用另一个渠道。主备都不可用的平台不新排队，记 `PLATFORM_UNAVAILABLE`；已有的任务照常重新下发。
  - 监控暂停或未开启、定时采集进行中等按原因码跳过，不影响其他品牌。单个品牌内部错误记 `BACKFILL_FAILED`，其余继续。
- **响应 `GlobalBackfillTodayView`**：只有逐品牌的 `items[]`，不含汇总，汇总由页面计算。每项为团队、品牌和 `result`，`result` 的形状同[品牌侧补采](brand-monitoring-config.md#10-复核与一键补采)：`status`、`queuedCount`、`requeuedCount`、`leasedCount`、`skippedForCredits`、`estimatedCredits`、`reasonCode`、`replayed` 和 `platforms[]`。`status` 另有 `partial`（一部分已提交、另一部分被跳过）和 `not_applicable`（品牌没有可补采的平台）。
- **幂等与次数**：不限次数，每次按当时状态重新检查。服务端只保存键的摘要。同一个键重试（如超时）返回已提交的运行或时隙，`replayed=true`，不会重复排队。只重新下发、没有新排队的品牌没有可重放的记录，会再检查一次并重置仍开着的任务（重置本身幂等）。
- **审计**：有新排队或重新下发时写一条 `collection.global_backfill_today`，`target_type = feature_flag`、`target_id = all`，摘要只含计数（`brandCount`、`queuedCount`、`requeuedCount`、`leasedCount`、`skippedForCredits`、`skippedCount`、`replayedCount`），不含品牌名单与提问正文。请求中途取消时，已下发的部分仍写审计。审计写入失败记 Error 日志，接口照常返回。
- **注意**：第二次点击（新键）通常还会看到「重新下发」——刚重置的任务还没被领取，会被再次重置，并再写一条审计。
- **页面**：`/admin/monitoring` 的「全局补采」按钮，点后先确认，再按品牌显示一组平台结果。
- **发布**：随 093 / 094 发布，API 与 Worker 须同时更新，再重新生成前端类型并发布前端。2026-12-17 的旧版没有迁移，按 API 与 App 两个渠道返回，除本机外没有发布。
- **验证**：新版在隔离库上通过 `GlobalBackfillTodaySqlTests`、`ModelBackfillTodaySqlTests` 等定向测试（2026-12-24）。未验证：真实页面、真实设备领取重新下发的任务，以及品牌很多时同步请求的耗时（超时后用同一个键重试是安全的）。

## 口径

### 与品牌目录的关系

- 窗口部分的已完成、失败、未采集，与[品牌目录](admin-tenant-directory.md)每行「今日检测数」的成员条件逐条相同，只是把「当前页的品牌」换成「全部品牌」。所以同一时刻 `window=today` 的合计等于品牌目录各行今日完成、失败、未采集之和；实时的排队中、执行中合计也等于各行之和。品牌目录不筛系统租户，对比时按相同的系统租户筛选。
- 已完成：窗口内采集成功的检测，按完成时间归入窗口（从到达记录出发）。采集器验证租户的检测完成时不写到达记录，所以打开系统租户开关也不会计入已完成；它的失败与未采集会计入。
- 失败（`failed`）、未采集（`cancelled`）：按完成时间归入窗口，没有完成时间的按创建时间；候选轮次的创建时间放宽到窗口前 9 天、窗口后 1 天（`CollectionTaskStatusRules.FailureRunRange`）。

### 与租户侧「任务透视」的关系

- 排队中、执行中用同一个判定函数 `CollectionTaskStatusRules.Classify`（检测状态、采集方式、采集任务状态），SQL 不重写这套规则。
- 分析中：只算各品牌已发布版本（`site_analysis_state.published_release_id`）下、检测已成功的工作项；规则解析看 `analysis_check_work`，口碑判定看 `reputation_check_work`。064 历史补算在未发布版本下堆积的工作项不算。
- 对单个品牌，大盘的排队中、执行中、分析中与「任务透视」（`GET /api/v1/sites/{siteId}/monitoring/task-status`）一致。两边都不套用模型显示开关（057）和渠道开关（060）；区别是租户侧不含管理员的网页节点测试运行，大盘计入，所以有测试运行时大盘数字会比租户页面大。

### 成功率与失败率

- 概览成功率 = 已完成 ÷（已完成 + 失败 + 未采集），分母为 0 时为 `null`；页面按渠道折叠时由合计重新算，不平均各组成功率。
- 轮次失败率 =（检测总数 − 成功）÷ 检测总数，失败与未采集都算，与成功率的分母一致。

### 桌面网页采集器

- 桌面网页采集器失败时只改采集任务（`terminal_failed` / `retryable_failed`），检测保持 `pending`。网页节点任务（`required_web_executor = 'web_node'`：网页端采集 `web_collector` 与管理员测试运行）终态失败时检测记为未采集（`cancelled`），算在未采集里，不计入 `collectorFailedTasks`（2026-12-21 起，源码完成、未发布）。所以它们不进失败数、成功率和失败原因 Top 10，而是单独给出 `collectorFailedTasks`：窗口内（按采集任务的 `updated_at`）变成 `terminal_failed` 的采集任务数，只有 web 渠道分组有值。`retryable_failed` 还会重试，不计。
- 这些检测在轮次结束前一直算在「排队中」，与租户侧相同。
- 轮次行的 `checks` 取轮次行上的汇总列：桌面网页轮次的 `failed` 含仍会重试的 `retryable_failed` 采集任务，重新领取时不重算，所以进行中的桌面网页轮次 `failed` 偏大、`open` 偏小，并可能在还有任务排队时就已是 `partial_failed`。大盘照轮次行展示，不另行重算。`notCollected` 是该轮次 `cancelled` 检测的数量，只有 App 轮次可能非 0。

## 执行结果判定表

时隙状态只有 `pending`、`completed`、`skipped`；执行结果由时隙状态和关联轮次的当前状态派生，不重新统计检测。

| 时隙状态 | 关联轮次 | 其他条件 | 执行结果 | 算异常 |
| --- | --- | --- | --- | --- |
| `pending` | 不看 | 物化至今不到 15 分钟 | `pending` | 否 |
| `pending` | 不看 | 物化至今满 15 分钟 | `overdue` | 是 |
| `skipped` | 不看 | | `skipped` | 原因码不在「正常跳过」名单内时是 |
| `completed` | 无 | | `completed` | 否 |
| `completed` | `queued`、`running` | | `running` | 否 |
| `completed` | `succeeded` | | `succeeded` | 否 |
| `completed` | `partial_failed` | | `partial_failed` | 是 |
| `completed` | `failed` | | `failed` | 是 |
| `completed` | `cancelled` | | `not_collected` | 是 |

- 关联轮次是未知状态时落到 `completed`。
- `overdue`：处理时隙时抛出非终态异常（Worker 在内存里退避重试），或者 Worker 停了。
- `partial_failed` 包含「有成功也有未采集」的 App 轮次。
- 同一判定在 C#（`AdminMonitoringRules.SlotOutcome`）和 SQL（`AdminMonitoringStore.Slots.cs` 的 `SlotOutcomeSql`）各有一份；SQL 测试用同一批数据断言两者逐条一致。

计划类型按计划名精确匹配（区分大小写，SQL 用 `utf8mb4_0900_bin`），只引用 `PromptMonitoringIdentity` 的六个常量。时刻以时隙键为准：

| 计划名 | `kind` | `variant` |
| --- | --- | --- |
| `jogeoai:auto-prompt-monitoring:v1`（每日监控时刻，默认 12:01；转换后只含国外平台） | `daily` | `main` |
| `jogeoai:auto-prompt-monitoring:domestic:v1`（国内平台计划，每日监控时刻） | `domestic` | `domestic` |
| `jogeoai:auto-prompt-monitoring:night:v1`（凌晨计划，已退役） | `daily` | `night` |
| `jogeoai:auto-prompt-monitoring:app:v1`（App 计划，094 后退役） | `app` | `app` |
| `jogeoai:auto-prompt-monitoring:app-evening:v1`（App 晚间计划，已退役） | `app` | `app_evening` |
| `jogeoai:auto-prompt-monitoring:web:v1`（网页端计划，094 后退役） | `web` | `web` |
| 其他任何名字（含保留名改大小写） | `custom` | `custom` |

## 「正常跳过」名单

判定标准：这次跳过是不是系统按设计、或者按客户自己的操作应该发生的，并且不需要运营跟进。**名单在代码里只有一处：`AdminMonitoringRules.NormalSkipCodes`**，SQL 参数和 C# 判定都从它取；比较区分大小写。

正常（5 个）：

| 原因码 | 理由 |
| --- | --- |
| `MONITORING_NOT_DUE` | 客户选的频率低于每天，今天本来就不该采 |
| `MONITORING_ALREADY_COLLECTED` | 本周期已经采过，时隙只是去重 |
| `INITIAL_RUN_ALREADY_EXECUTED` | 首轮已经执行，时隙只是去重 |
| `SCHEDULE_DISABLED` | 客户自己暂停或停用了计划、品牌或目标 |
| `PLAN_RETIRED` | 旧的 App 计划或网页端计划已由国内平台计划取代 |

异常（名单外一律算异常）：

| 原因码 | 理由 |
| --- | --- |
| `TENANT_FROZEN` | 运营冻结造成的停采，需要看得见（代码日志按 Information 记，以 PRD 为准） |
| `APP_CHANNEL_NOT_OPEN` | 租户建了 App 计划却不在开放名单里（旧版时隙） |
| `CREDIT_INSUFFICIENT` | 积分不足导致漏采 |
| `CLORO_KEY_POOL_EXHAUSTED` | 平台侧故障 |
| `TARGET_UNAVAILABLE` | 预检判定目标不可用，属于平台侧或配置问题 |
| `APP_PLATFORM_UNAVAILABLE` | 国内平台的主备渠道都不可用，或旧版没有可用的 App 平台 |
| `MONITORING_TOO_LARGE` | 整个时隙没采，需要调整配置 |
| `MONITORING_SELECTION_EMPTY` | 同一个码下混着「客户没有启用项」（正常）、自定义范围无交集（配置问题）、被全局模型或渠道开关全部裁掉（平台动作）、App 侧问题都不符合条件，只看码分不开，**暂按异常**（D3） |
| `MONITORING_ACTIVATION_PENDING` | 刚开启时的头一两个时隙是正常的，但首轮一直没完成时会每天出现，只看码分不出「刚开启」和「卡住了」，**暂按异常**（D3） |
| 创建轮次时抛出的其余码（`RESOURCE_NOT_FOUND`、`TARGET_NOT_ENABLED`、`RUN_IDEMPOTENCY_CONFLICT`、`PREVIEW_EXPIRED`、各参数校验码） | 计划处理路径上不该出现，出现就是数据或代码问题 |
| 原因码为空 | 不知道为什么跳过（汇总里写 `UNKNOWN`） |
| 以后新增的任何码 | 名单外一律算异常 |

- 把可能是故障的码放进名单，会让它从「仅看异常」里消失，代价大于多几行噪音。要把两个「暂按异常」的码拆开，需要在采集路径上拆出更细的原因码，不在本任务内。
- completed 时隙上的说明码（`MONITORING_PAIRS_SKIPPED`、`CHANNEL_TARGETS_SKIPPED`、`RECOVERED_TARGETS_SKIPPED`、`CLORO_TARGETS_SKIPPED`、`PROVIDER_TARGETS_SKIPPED`、`MODEL_TARGETS_SKIPPED`、`APP_SELECTION_TRIMMED`、`CREDIT_PARTIAL`）不是跳过原因，只进 `noteCode`，不参与异常判定。
- **新增跳过原因码时**：先按上面的标准判定；要算正常，就改 `AdminMonitoringRules.NormalSkipCodes`，同时更新本节、`skipReasons[].normal` 的 XML 注释、`AdminMonitoringRulesTests` 的名单用例和前端夹具的 `NORMAL_SKIP_CODES`。不改名单时新码自动算异常。全部写入点与逐个码的出处见任务 `design.md` 第 6 节，约定见 `.trellis/spec/backend/admin-monitoring.md`。

## 缓存与超时

- 服务端缓存放在单例 Store 的实例字段里（`AdminMonitoringCache`），有效期从开始查询时起算：实时部分 10 秒、窗口部分 60 秒、时隙汇总 30 秒。轮次列表、时隙 `items`、逾期计划不缓存。
- 同一个键的并发请求共用一次查询；查询失败不缓存，下一次重新查询。共用的查询不随单个请求取消，由命令超时兜底。
- `today` 跨过北京时间 0 点时范围对不上，视为未命中。
- 响应里的 `live.asOf`、`window.asOf` 是实际计算时间，页面「更新于」用它们。接口层面两个数字可能相差一个缓存周期。
- 多实例部署时各实例各自缓存，数字最多相差一个缓存周期。
- 实时部分、窗口部分各在一个 RepeatableRead 只读事务里执行，保证各自的数字出自同一个快照。窗口部分每条语句的命令超时 15 秒（本机连接串默认 5 秒，compose 部署 30 秒，其余查询沿用默认值），超时返回 500。

## 后台页面

`Jogeoai.web` 的 `/admin/monitoring`（`src/views/Admin/Monitoring/`，接口封装 `src/api/adminMonitoring.ts`）：「任务大盘」「轮次」「计划时隙」三个页签，顶部是 Cloro key 池状态和采集容量（App 与网页端分行；调用现有的 `GET /api/v1/providers/cloro/pool` 与 `GET /api/v1/admin/collector-app/capacity`，各自容错）和「包含系统租户」开关（URL `system=1`）。实时计数每 15 秒轮询 `part=live`，页面隐藏时暂停；轮次和时隙页只有手动刷新。「只读查看」入口等只读视角（F4.1）上线后再接入。

平台口径的页面已于 2026-12-24 合入 `Jogeoai.web` 的 `main`（`2f9f34d`），须配合新后端使用，未发布。

## 发布与回滚

> 平台口径的新版随国内平台主备渠道一起发布和回滚，接口返回结构与旧前端不兼容，见[国内平台主备渠道](platform-collection-routes.md) §9、§10。以下第 1、2、5 条是 2026-12-12 旧版单独发布时的步骤。

1. **没有数据库迁移**，不依赖任何新表。
2. 发布顺序：**先 API，再前端**。前端先发会出现页面请求 404。Worker 不需要发布。
3. 前端类型已于 2026-12-12 按本机 5260 重新生成（`npm run api:generate`），`src/api/adminMonitoring.types.ts` 的响应类型是生成类型的别名，前端定向测试与构建已补跑通过。后端改动这四个接口的 DTO 后要重新生成。
4. **执行计划核对延后到发布前**（用户 2026-12-12 决定）：先按「不加索引、靠缓存」上线代码；发布前在生产只读副本或数据快照上核对 7 天窗口、轮次列表、时隙列表等语句（新版的窗口查询另连采集任务表统计备用补采，轮次筛选改为逐轮读取检测，须按新语句核对；任务 `design.md` 第 9 节 E1–E9 与阈值），结果写进任务目录 `research/explain-check.md`。超过阈值时再单独出索引迁移（`design.md` 第 4.9 节的两个备选），届时发布顺序改为「先迁移，再发布 API」，大表建索引挑低峰。
5. 回滚：撤掉前端入口，再撤掉 API 的这一版；两步互不依赖，不需要动数据。

## 已知限制

1. 窗口部分最多滞后 60 秒，实时部分 10 秒，时隙汇总 30 秒。「与品牌目录相等」在不走缓存的 Store 方法上验证；接口层面可能相差一个缓存周期。
2. 采集器验证租户的成功检测不写到达记录，打开系统租户开关也不计入已完成；它的失败与未采集会计入。
3. 桌面网页的检测在采集任务终态失败后仍是 `pending`，轮次结束前一直算在「排队中」；采集器失败按采集任务的 `updated_at` 归窗口，没有原因分布。
4. 国外平台移动网页与桌面的检测合并在同一行。
5. 时隙完成但部分目标被裁掉（说明码）不算异常，只在 `noteCode` 里可见。
6. `summary.overdueSchedules` 是此刻的值；看历史日期时它仍然是现在的逾期数。
7. Worker 停机期间错过的时隙不会补出一行，只体现在后续时隙的 `missedSlots` 和逾期计划里。被永久停用的计划不产生时隙，看不到。
8. `stuckMinutes` 按创建时间算，App 周期轮次按设计会进行数天，值小时它们全部命中，需要配合 `provider` 筛选。
9. 国内平台的轮次可以同时含 App 与网页端检测，`channels` 会列出两个。检测转备用后只反映最终渠道，要看主渠道那次尝试，用任务的尝试历史或引用判定明细。
10. 进行中的桌面网页轮次 `checks.failed` 偏大、`open` 偏小（见「桌面网页采集器」）。
11. `MONITORING_SELECTION_EMPTY`、`MONITORING_ACTIVATION_PENDING` 按异常显示，会混入一部分正常情况。
12. 没有生产数据量的信息，「不加索引」的结论只是读 migration 和现有 SQL 推出来的；没有核对执行计划，生产量级下的耗时未知。

## 验证状态

截至 2026-12-12。每项后面标明证据等级，没有列出的都没有验证过。

- 构建：`dotnet build Jogeoai.slnx` 通过，本次新文件没有警告。（本机构建）
- 后端定向测试 196 项全部通过、0 失败、0 跳过：规则 108（`AdminMonitoringRulesTests`）、概览 12（`AdminMonitoringOverviewSqlTests`）、轮次 5（`AdminMonitoringRunsSqlTests`）、时隙与逾期计划 8（`AdminMonitoringSlotsSqlTests`）、接口 10（`AdminMonitoringApiTests`）、路由鉴权 53（`SessionAuthorizationEndpointTests`）。SQL 用例只在隔离库 `jogeoai_admin_monitoring_test`（迁移到 076）上运行，没有连开发库。（隔离库与进程内测试）
  - 与品牌目录翻完全部页的各行之和相等（系统租户开关开、关各一次）；对单个品牌与 `MonitoringTaskStatusAsync` 的排队中、执行中、分析中一致；分母为 0 时成功率为空；9 种执行结果与 C# 判定逐条一致；`summary` 与翻完全部 `items` 的统计一致；名单内、名单外、空码、两个「暂按异常」的码；逾期计划数等于不带筛选的列表总数；四个接口 401 / 403 时 Store 调用 0 次。
  - 窗口查询的命令超时在隔离库实测：只读事务里超时抛 `MySqlException`（`CommandTimeoutExpired`），同一事务后续语句与连接复用正常。接口层的 500 只读代码，没有经过 HTTP 实测。
- 独立检查：后端检查阶段修了 2 处（其中一处是缓存：唯一等待者在查询失败前已取消时，失败项不再被当作命中，见任务 `design.md` 第 7 节）。（代码评审与定向测试）
- Swagger：进程内宿主里核对了四个路径只有 GET、参数齐全且说明是中文、响应码为 200 / 400 / 401 / 403、23 个响应 DTO 及全部字段说明是中文。（进程内测试，不是 5260 的真实 OpenAPI 输出）
- 前端：`npx vitest run tests/admin-monitoring-logic.test.ts tests/admin-navigation.test.ts` 27 个用例通过，`npm run build` 通过。（前端测试与构建）
- 夹具走查（2026-12-12，3025 / 5295，`SUBSCRIPTION_FIXTURE_ADMIN=1`）：三个页签、按渠道折叠与展开、窗口切换只发一次请求、系统租户开关写入地址、轮次默认 `state=active&limit=50`、时隙汇总与「仅看异常」、逾期计划抽屉、隐藏标签页后停止轮询与恢复后立即刷新、`MONITORING_FIXTURE_FAIL=pool,capacity,live` 下状态条与实时区的降级提示。（内存夹具，不是真实后端）
- 前端类型：2026-12-12 按本机 5260（303 个路径）运行 `npm run api:generate`，响应类型改为生成类型的别名，定向测试与构建补跑通过。（类型生成）
- 本机运行态（2026-12-12）：5260 的 API / Worker 于 15:37:40 用当前完整源码同时重建（由公开品牌榜会话执行，同时在开发库执行了 076、077；本功能没有迁移），健康检查 200，OpenAPI 303 个路径、含四个 `/admin/monitoring/*`。主会话在 3001 预览连 5260、管理员会话下核对：概览 `today` 约 10 ms、`7d` 约 6 ms、轮次 9 ms、时隙 9 ms，都是 200；不含系统租户时概览的已完成 37 / 失败 12 / 未采集 72 / 排队 82 / 执行中 0 与品牌目录（剔除 3 个系统租户）逐项相等；打开系统租户开关后出现公开榜单系统租户的 API 轮次；「任务大盘」页签的状态条、此刻、时间窗口与分组、失败原因正常渲染；逾期计划 0 条。本机数据量很小，耗时不能外推。（真实后端）

没有做的：

- 未登录 401、非管理员 403 没有在真实运行态上请求；Swagger UI 的中文说明只在进程内核对。
- 轮次、时隙两个页签在真实后端上的渲染、筛选与翻页、逾期计划抽屉没有单独核对（两个接口本身返回 200）；数字没有与数据库直接查询对照。
- 执行计划与生产量级的耗时没有核对（延后到发布前，见「发布与回滚」）。
- 没有发布到任何环境。

## 测试

```bash
.local/m4-monitoring/with-test-env.sh dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~.AdminMonitoringRulesTests.|FullyQualifiedName~.AdminMonitoringOverviewSqlTests.|FullyQualifiedName~.AdminMonitoringRunsSqlTests.|FullyQualifiedName~.AdminMonitoringSlotsSqlTests.|FullyQualifiedName~.AdminMonitoringApiTests.|FullyQualifiedName~.SessionAuthorizationEndpointTests."
```

- `.local/m4-monitoring/with-test-env.sh` 从 `.env` 拼出 `JOGEOAI_ADMIN_MONITORING_TEST_CONNECTION`（不打印）再执行命令；连接串的值不写进文档和日志。不设置这个变量时 SQL 用例跳过。
- 库名必须正好是 `jogeoai_admin_monitoring_test`：测试夹具先断言库名，再清空非系统租户的数据；库名不对直接失败，不执行任何删除。不要复用别的隔离库：大盘的数字是跨租户合计，别的测试类留下的数据会让精确断言失败。
- 这个库由 `.local/m4-monitoring/create-db.sh` 创建并迁移到 076，截至 2026-12-12 仍保留；删除用 `.local/m4-monitoring/drop-db.sh`，执行前须再次取得同意。
- `AdminMonitoringRulesTests`、`AdminMonitoringApiTests`、`SessionAuthorizationEndpointTests` 不需要数据库。
- 前端：在 `Jogeoai.web` 里运行 `npx vitest run tests/admin-monitoring-logic.test.ts tests/admin-navigation.test.ts` 与 `npm run build`。
