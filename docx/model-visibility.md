# 采集模型全系统显示开关

Trellis `12-01-model-visibility-toggle`。系统管理员在后台「模型配置」页按「国内模型 / 国际模型」两组管理采集模型。每个模型有一个「全系统显示」开关，控制该模型的新采集、配置可见性和旧版报表口径。

> 2026-12-14：体验版租户另把 6 个国外大模型按租户叠加到同一排除判定（`CollectionExclusion.ForPlan`），口径与本文的全系统停用一致，错误码为 `PLAN_MODEL_NOT_INCLUDED`、说明为「不在当前套餐内」。分析与历史报表不叠加套餐限制。见 README「体验版只能采集国内大模型」。

## 用户可见行为

- **后台**：「国内模型」7 行：豆包、DeepSeek、千问、智谱清言、Kimi、元宝、文心一言。文心没有 API 接入，显示「暂无 API 接入」。
  「国际模型」顶部是「Cloro 共享接入」行（接口地址、key 池、编辑、测试），下面是 ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview 6 行。
  关闭开关前，确认框会说明受影响的品牌数。关闭后该行置灰，并标「已在全系统隐藏」。
- **采集配置与旧版报表**：禁用的模型不出现在以下位置：
  - 目标目录、品牌监控配置、团队默认配置、提问平台范围；
  - 概览 / 洞察 / 口碑 / 团队概览的模型筛选与指标；
  - 回答记录的模型页签、品牌 App 采集状态、套餐卡片的模型图标。
  - 旧 MCP 汇总工具（如 `get_monitoring_summary`）的指标也排除它。
- **新版历史数据**：新版 Web 显式传 `collectionScope`，有历史回答的停用模型仍可在所选渠道中统计和下钻。只读 MCP 的 `get_collection_analytics` 默认使用 `all`，也支持按实际采集渠道筛选。见[全渠道统计说明](all-channel-analytics.md)。
- **旧版报表**：回答记录「全部」列表与详情仍显示禁用模型的旧回答。新签发的旧版指标快照剔除该模型的历史样本，省略 `collectionScope` 的文章监控指标也按此计算。原有快照沿用签发时的范围，重新启用后新签发的快照恢复包含。
- **品牌配置不变**：禁用不修改品牌已勾选的目标、团队默认单元格、提问的自定义平台范围。保存其他改动时，服务端保留这些隐藏行。重新启用后，各品牌按原配置自动恢复采集与扣费。

## 与连接开关的区别

编辑弹窗里原有的「启用」仍是**连接开关**：`cloro_provider_settings.enabled` 与 `answer_provider_settings.enabled`，表示这条接入能否调用，语义不变。国内 Provider 连接被停用而目标仍启用时，时隙剔除该 Provider，继续采集其余可用目标。

全系统显示开关是独立的。它按引擎代码作用于该模型的 API、网页、App 全部渠道，并在可用性判定之前就把模型剔除，因此禁用的模型不会导致整轮跳过。

## 采集与计费

- 每日主计划 / 凌晨计划的时隙在预留积分与 Provider 可用性判定之前剔除禁用模型：
  - 有剩余目标时，正常建 Run，时隙 `completed`，带说明码 `MODEL_TARGETS_SKIPPED`；
  - 同时发生 Cloro 池耗尽剔除时，说明码保持 `CLORO_TARGETS_SKIPPED`，两段说明合并；
  - 全部被剔除时，按 `MONITORING_SELECTION_EMPTY` 跳过。
- App 计划、立即采集、手动 `POST /api/v1/visibility-runs`、国内网页采集运行、各类预估都同口径剔除。只选了禁用模型的手动运行或预览返回 400 `MODEL_DISABLED`。
- 已建任务（禁用前在途的）不取消，按原流程结束。
- 写入时新启用禁用模型（品牌目标、团队默认、提问范围）返回 400 `MODEL_DISABLED`；已启用的隐藏行原样重放不报错。
- 20 个目标上限会把保留的隐藏启用行一并计入。原因是重新启用后这些行会立即参与时隙，超限会导致整轮跳过。

## 重新开启后补采今日（Trellis `12-15-model-reenable-admin-backfill`）

开关本身不补采：模型在 12:01 主时隙时处于停用状态，当天的时隙已剔除它；之后再开启，要等下一个计划时隙才恢复。12:01 之前重新开启不受影响。

为此，后台「模型配置」页在启用中的模型行提供「补采今日」按钮（`POST /api/v1/admin/model-visibility/{engine}/backfill-today`，仅系统管理员）：

- **范围**：有该模型启用目标（任一渠道）的活动品牌，排除内部系统租户和已删除租户，所以「涉及品牌数」可能小于列表的 `affectedBrands`。
- **只补该模型**：每个品牌只补这个模型今天应采但没有采到的组合（与品牌侧「一键补采」的覆盖统计口径相同），不顺带补其他模型。
- **API 与 App 分开判断，先 API 后 App**：
  - API：建一轮按每日监控计费的运行，积分不够时整轮不建、不预留（`CREDIT_INSUFFICIENT`）。
  - App：本周期还开着的该模型任务（排队未领取、失败等待重试、重试预算暂停、租约已过期）原地重新下发为立即可领取（`requeuedCount`，不新建任务、不新增预留）；检测已作废或没有任务的组合插一个只含该模型组合的补采时隙，余额必须够这批新组合的预计积分才插入（品牌侧补采只要求够一次检测），不够时该品牌 App 部分整体不补；只重新下发时不检查余额。设备持有有效租约的组合跳过，计入 `leasedCount`「正在采集中」。暂停的平台照常下发，列入 `pausedPlatforms`。积分仍在采集端领取时逐条预留。（2026-12-17 起，见下文「2026-12-17 起的变化」。）
- **跳过原因**：团队冻结 `TENANT_FROZEN`、套餐不含 `PLAN_MODEL_NOT_INCLUDED`、监控暂停 `MONITORING_PAUSED`、未开启 `MONITORING_NOT_STARTED`、定时采集进行中 `SCHEDULED_SLOT_PENDING`、今天已采到或还没到定时采集时间 `NOTHING_TO_BACKFILL`；App 另有 `APP_CHANNEL_NOT_OPEN`、`APP_PLATFORM_UNAVAILABLE`（2026-12-17 起平台暂停不再跳过，不再返回 `APP_PLATFORM_PAUSED`）。单个品牌出现内部错误时记 `BACKFILL_FAILED`，其余品牌继续处理。
- **重复点击**（2026-12-17 起不限次数）：请求头 `Idempotency-Key` 可选（8–191 个字符），运行键为「品牌 × 模型 × 调用键摘要」（`admin-model-backfill:{siteId:N}:{engine}:{摘要}`）；同一个键重试只返回已发起的补采（`replayed`），不重复扣费；不带键时服务端每次生成新键，每次点击都按当时状态重新检查、只补当时还缺的。因积分不足或定时采集进行中被跳过的不写任何数据，之后再点会正常补。API 渠道与品牌侧「一键补采」互相计入同日去重。（12-15 版本的幂等键为「品牌 × 模型 × 品牌本地日期」，同一天只能发起一次，已取消。）
- **同步执行**：逐品牌顺序处理，每个品牌最多等 5 秒品牌锁；品牌很多时请求较慢。
- **审计**：只有实际新发起了 API 运行、App 时隙或重新下发了 App 任务才写一条 `collection.model_backfill_today`，只记计数（涉及品牌、API 发起、App 排队、App 重新下发 `appRequeued`、积分不足、其他跳过），不记品牌名单。补采按品牌逐个提交，审计在之后单独写入；审计写入失败时记 Error 日志，接口照常返回结果。
- **部署**：没有迁移。先发布 API，再发布前端；Worker 不需要发布。
- **未覆盖的路径**：套餐排除（`PLAN_MODEL_NOT_INCLUDED`）和 `BACKFILL_FAILED` 两个分支没有 SQL 用例。
- **验证状态**：隔离库定向测试与夹具走查；2026-12-15 在本机库用临时 5280 API 真实核对了 API 渠道补采、重放与审计。App 渠道真实补采和积分不足的真实拒绝未核对。详情见 README。

### 2026-12-17 起的变化（Trellis `12-17-backfill-today-regardless-collector`，未发布）

- **不限次数**：见上文「重复点击」。前端改为每次点击生成一个新键，超时重试用同一个键。
- **App 部分不受采集端状态影响**：与品牌侧补采、后台「全局补采」共用同一个 App 核心——开着的任务原地重新下发（只清 `next_attempt_at`、`last_block_reason`、`failure_count`，不动状态、租约、截止、检测与积分）、设备正在采的跳过、暂停平台照常下发；`APP_PLATFORM_PAUSED` 分支删除。只因平台没有可用入口而无可补时，该模型的 App 结果仍为 `skipped` / `APP_PLATFORM_UNAVAILABLE`。详见 [品牌监控配置 §10](brand-monitoring-config.md#10-复核与一键补采)。
- **新增字段**：渠道结果 `requeuedCount`、`leasedCount`、`pausedPlatforms`；汇总 `appRequeued`、`leased`；审计摘要 `appRequeued`。
- **全局版本**：后台任务监控页「全局补采」一次处理全部模型，见 [后台任务监控说明](admin-monitoring-overview.md)。
- **部署**：没有迁移；只发布 API，再重新生成前端类型并发布前端；Worker 不需要发布。
- **验证**：构建；隔离库（001–088）`ModelBackfillTodaySqlTests`、`ModelVisibilityApiTests` 等定向测试通过（合计 71 项）。本机 5260 未重建，真实页面未走查，未发布。

## 接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/admin/model-visibility` | 13 个模型：`engine`、`displayName`、`group`（`domestic`/`international`）、`order`、`enabled`、`updatedAt`、`updatedBy`、`updatedByName`、`affectedBrands` |
| PUT | `/api/v1/admin/model-visibility/{engine}` | body `{ enabled, expectedUpdatedAt? }`；返回单行视图 |
| POST | `/api/v1/admin/model-visibility/{engine}/backfill-today` | body 可省略 `{ reason? }`；请求头 `Idempotency-Key` 可选；body 可省略 `{ reason? }`；返回汇总（`brandCount`、`apiStarted`、`appQueued`、`appRequeued`、`leased`、`creditInsufficient`、`skipped`、`replayed`）与逐品牌 `items[]`（`api` / `app` 两个渠道的 `status`、`reasonCode`、`message`、`pairCount`、`estimatedCredits`、`replayed`、`requeuedCount`、`leasedCount`、`pausedPlatforms`）；模型停用时 400 `MODEL_DISABLED`，幂等键长度不符 400 `INVALID_IDEMPOTENCY_KEY` |

仅系统管理员可调用，未登录返回 401 `AUTHENTICATION_REQUIRED`，非管理员返回 403 `ADMIN_REQUIRED`。

| 错误码 | 状态码 | 含义 |
|---|---|---|
| `MODEL_NOT_FOUND` | 404 | 未知引擎 |
| `MODEL_VISIBILITY_CONFLICT` | 409 | `expectedUpdatedAt` 已过期 |
| `MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED` | 503 | 057 未执行 |

旧版分析快照在 `meta.filters.excludedEngines` 冻结签发时停用的模型。显式指定 `collectionScope` 的新快照保留历史样本。

## 迁移 057 与部署

- `db/migrations/057_model_visibility.sql`：全局表 `model_visibility`（`engine` 主键、`enabled`、`updated_by`、`updated_at`），种子 13 行全部启用（`INSERT IGNORE`，可重放，不覆盖管理员修改）。缺行视为启用。
- 未执行时，所有读路径视同全部启用，行为与上线前一致；只有管理接口返回 503。
- **部署顺序**：执行 057（utf8mb4 客户端）→ **同时**发布 API 与 Worker → 发布前端。只发 API 会出现「用户侧已隐藏但 Worker 仍采集扣费」的不一致。
- **回滚**：先退前端，再退 API / Worker，最后执行 `rollback/057_model_visibility_rollback.sql`（删表，无拒绝条件）。品牌配置从未被修改，无需数据修复。
- 可见性在每个进程内缓存 30 秒；Worker 时隙事务内直读不走缓存。因此 API 侧最多 30 秒后生效，时隙下一轮即生效。

## 已知限制

- 若时隙在崩溃与重试之间可见性发生变化，重试找不到原 Run，时隙以 `RUN_IDEMPOTENCY_CONFLICT` 结束（与既有幂等行为一致）。
- 提问的自定义范围全部属于禁用模型时，接口返回 `targetScope=custom`、`targetKeys=[]`，前端显示为「自定义（当前无可用平台）」。
- 后台运营页（App 账号池、采集器账号池、每日汇报）不随开关变化。

## 验证状态

见 README 对应段落；SQL 测试类 `ModelVisibilitySqlTests` 需要环境变量 `JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION` 指向执行过 001–057 的隔离库 `jogeoai_model_visibility_*`。
