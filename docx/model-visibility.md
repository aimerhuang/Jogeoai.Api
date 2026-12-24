# 采集模型全系统显示开关

Trellis `12-01-model-visibility-toggle`。系统管理员在后台「模型配置」页按「国内模型 / 国际模型」两组管理采集模型。每个模型有一个「全系统显示」开关，控制该模型的新采集和配置可见性。

> 2026-12-14：体验版租户另把 6 个国外大模型按租户叠加到同一排除判定（`CollectionExclusion.ForPlan`），口径与本文的全系统停用一致，错误码为 `PLAN_MODEL_NOT_INCLUDED`、说明为「不在当前套餐内」。分析与历史报表不叠加套餐限制。见 README「体验版只能采集国内大模型」。

> **2026-12-23（源码与隔离库测试完成，未执行迁移 093/094，未发布）**：国内平台不再分渠道配置和采集，见[国内平台主备渠道](platform-collection-routes.md)。全系统停用仍对平台的主备渠道同时生效；「补采今日」的国内部分按平台处理，本文已按新源码改写。

## 用户可见行为

- **后台**：「国内模型」7 行：豆包、DeepSeek、千问、智谱清言、Kimi、腾讯元宝、文心一言。文心没有 API 接入，显示「暂无 API 接入」。
  「国际模型」顶部是「Cloro 共享接入」行（接口地址、key 池、编辑、测试），下面是 ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview 6 行。
  关闭开关前，确认框会说明受影响的品牌数。关闭后该行置灰，并标「已在全系统隐藏」。
- **配置**：禁用的模型不出现在平台目录、提问平台范围和套餐卡片的模型图标里。品牌监控配置与团队默认配置中未启用的也不出现，已启用的保留并显示「该平台暂不可用」。
- **报表（新版）**：已采到的历史回答照常计入概览、洞察、口碑、团队汇总、回答记录和 MCP，禁用只影响以后的采集。见[全渠道统计说明](all-channel-analytics.md)。
- **报表（旧版）**：094 执行前的版本，省略 `collectionScope` 的指标、文章监控和旧 MCP 汇总工具剔除禁用模型的历史样本；回答记录仍可查看。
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
- 品牌配置与团队默认新启用已停用的模型，返回 400 `PLATFORM_UNAVAILABLE`；已启用的保持启用，恢复后继续采集。
- 20 个目标上限会把保留的隐藏启用行一并计入。原因是重新启用后这些行会立即参与时隙，超限会导致整轮跳过。

## 重新开启后补采今日（Trellis `12-15-model-reenable-admin-backfill`）

开关本身不补采：模型在 12:01 主时隙时处于停用状态，当天的时隙已剔除它；之后再开启，要等下一个计划时隙才恢复。12:01 之前重新开启不受影响。

为此，后台「模型配置」页在启用中的模型行提供「补采今日」按钮（`POST /api/v1/admin/model-visibility/{engine}/backfill-today`，仅系统管理员）：

- **范围**：启用了该平台的活动品牌，排除内部系统租户和已删除租户，所以涉及的品牌数可能小于列表的 `affectedBrands`。
- **只补该平台**：只补本周期应采但没有采到的组合，不顺带补其他平台。
- **国内与国外分开判断**：
  - 国外平台建一轮按每日监控计费的运行，积分不够时整批不补。
  - 国内平台按周期处理：正在采集的不动，没结束的任务重新下发，都已结束且未采到的新建任务，由系统选渠道。余额须覆盖全部新组合，否则该品牌的国内部分整体不补，没结束的任务也不重新下发。各状态的处理见[国内平台主备渠道](platform-collection-routes.md) §7。
- **跳过原因**：团队冻结 `TENANT_FROZEN`、套餐不含 `PLAN_MODEL_NOT_INCLUDED`、监控暂停 `MONITORING_PAUSED`、未开启 `MONITORING_NOT_STARTED`、定时采集进行中或即将开始 `SCHEDULED_SLOT_PENDING`、积分不足 `CREDIT_INSUFFICIENT`、平台暂不可用 `PLATFORM_UNAVAILABLE`、没有可补的组合 `NOTHING_TO_BACKFILL`。单个品牌出现内部错误时记 `BACKFILL_FAILED`，其余品牌继续处理。
- **重复点击**：不限次数。请求头 `Idempotency-Key` 可选（8–191 个字符）；同一个键重试返回已提交的补采（`replayed`），不重复扣费；不带键时每次点击都按当时状态重新检查。
- **同步执行**：逐品牌顺序处理，品牌很多时请求较慢。
- **审计**：只有实际新排队或重新下发了任务才写一条 `collection.model_backfill_today`，只记计数，不记品牌名单。审计写入失败时记 Error 日志，接口照常返回结果。
- **部署**：按平台补采随 093 / 094 一起发布，API 与 Worker 须同时更新，见[国内平台主备渠道](platform-collection-routes.md) §9。
- **未覆盖的路径**：套餐排除（`PLAN_MODEL_NOT_INCLUDED`）和 `BACKFILL_FAILED` 两个分支没有 SQL 用例。
- **全局版本**：后台任务监控页「全局补采」一次处理全部平台，见[后台任务监控说明](admin-monitoring-overview.md)。
- **验证状态**：旧版在 2026-12-15 用临时 5280 API 真实核对过官方接口的补采、重放与审计。新版的平台级补采只有测试，未在真实环境核对。

## 接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/admin/model-visibility` | 13 个模型：`engine`、`displayName`、`group`（`domestic`/`international`）、`order`、`enabled`、`updatedAt`、`updatedBy`、`updatedByName`、`affectedBrands` |
| PUT | `/api/v1/admin/model-visibility/{engine}` | body `{ enabled, expectedUpdatedAt? }`；返回单行视图 |
| POST | `/api/v1/admin/model-visibility/{engine}/backfill-today` | body 可省略 `{ reason? }`；请求头 `Idempotency-Key` 可选。返回 `engine` 与逐品牌 `items[]`，没有顶层汇总；`items[].result` 的形状同品牌侧补采，`status` 另有 `partial`（国内与国外一部分已提交、一部分被跳过）和 `not_applicable`。模型停用时 400 `MODEL_DISABLED`，幂等键长度不符 400 `INVALID_IDEMPOTENCY_KEY` |

仅系统管理员可调用，未登录返回 401 `AUTHENTICATION_REQUIRED`，非管理员返回 403 `ADMIN_REQUIRED`。

| 错误码 | 状态码 | 含义 |
|---|---|---|
| `MODEL_NOT_FOUND` | 404 | 未知引擎 |
| `MODEL_VISIBILITY_CONFLICT` | 409 | `expectedUpdatedAt` 已过期 |
| `MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED` | 503 | 057 未执行 |

旧版分析快照在 `meta.filters.excludedEngines` 冻结签发时停用的模型；新版客户报表不剔除，也不返回这个字段。

## 迁移 057 与部署

- `db/migrations/057_model_visibility.sql`：全局表 `model_visibility`（`engine` 主键、`enabled`、`updated_by`、`updated_at`），种子 13 行全部启用（`INSERT IGNORE`，可重放，不覆盖管理员修改）。缺行视为启用。
- 未执行时，所有读路径视同全部启用，行为与上线前一致；只有管理接口返回 503。
- **部署顺序**：执行 057（utf8mb4 客户端）→ **同时**发布 API 与 Worker → 发布前端。只发 API 会出现「用户侧已隐藏但 Worker 仍采集扣费」的不一致。
- **回滚**：先退前端，再退 API / Worker，最后执行 `rollback/057_model_visibility_rollback.sql`（删表，无拒绝条件）。品牌配置从未被修改，无需数据修复。
- 可见性在每个进程内缓存 30 秒；Worker 时隙事务内直读不走缓存。因此 API 侧最多 30 秒后生效，时隙下一轮即生效。

## 已知限制

- 若时隙在崩溃与重试之间可见性发生变化，重试找不到原 Run，时隙以 `RUN_IDEMPOTENCY_CONFLICT` 结束（与既有幂等行为一致）。
- 提问的自定义范围全部属于禁用模型时，接口返回 `targetScope=custom`、`platformKeys=[]`（旧版为 `targetKeys=[]`），前端显示为「自定义（当前无可用平台）」。
- 后台运营页（App 账号池、采集器账号池、每日汇报）不随开关变化。

## 验证状态

见 README 对应段落；SQL 测试类 `ModelVisibilitySqlTests` 需要环境变量 `JOGEOAI_MODEL_VISIBILITY_TEST_CONNECTION` 指向执行过 001–057 的隔离库 `jogeoai_model_visibility_*`。
