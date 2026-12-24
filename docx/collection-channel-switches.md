# 采集渠道全局开关

Trellis `12-02-channel-collection-toggle`，国内 API 与 App 开关由 [060](../db/migrations/060_collection_channel_switches.sql) 引入，Cloro 安卓开关由 [062](../db/migrations/062_cloro_device.sql) 引入，「网页采集」开关由 [091](../db/migrations/091_web_channel_monitoring.sql) 引入（2026-12-21，见下文「网页采集（091）」）。部署状态、已验证和未验证的事项见 README「采集渠道全局开关」。

> **2026-12-23 起国内平台由系统指定主备渠道（源码与隔离库测试完成，未执行迁移 093/094，未发布）**，见[国内平台主备渠道](platform-collection-routes.md)。开关的作用随之变化，见下一节；其余章节中与它不同的国内口径只适用于 094 执行前的旧版。

## 对国内平台的作用（新版）

| 开关 | 关闭后 |
|---|---|
| App 采集 | 以 App 为主渠道的平台，新任务改用网页端；以 App 为备用的平台不再转备用。首页免费体检仍会暂停 |
| 网页采集 | 以网页端为主渠道的平台，新任务改用 App；没有备用的文心一言停采 |
| 国内 API 提问 | 只影响公开行业榜单。客户的国内平台不使用官方接口 |

- 确认框里的「受影响品牌数」：App 与网页采集为启用了以该渠道为主渠道或备用渠道的国内平台的品牌，国内 API 为仍有已启用官方接口目标的品牌。
- 主备渠道都不可用时，平台显示「该平台暂不可用」，不建任务，不预留积分。品牌已启用的平台保持启用，恢复后继续采集。
- 已建任务照常结束。转备用时会重新检查开关。
- 新启用暂不可用的平台返回 400 `PLATFORM_UNAVAILABLE`，取代原来的 `CHANNEL_DISABLED`。
- 开关对全部平台生效，不要用它来停用某一个平台的主渠道或备用渠道。
- 「网页采集」在新版上线、核对没有重复任务后立即打开，不要在旧版上提前打开。

## 用户可见行为

- **后台**：「模型配置」页顶部有一张「采集渠道」卡片，062 后包含三行开关：
  - **国内 API 提问**：覆盖六个国内模型。豆包和 DeepSeek 直连各自的提供方，千问、智谱清言、Kimi、腾讯元宝通过 PackyAPI 接入。经 Cloro 接入的 6 个国际模型（ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview）不受影响。
  - **App 采集**：安卓模拟器采集器在手机 App 里提问，首页免费体检也走这个渠道。
  - **Cloro 手机 App（安卓）**：仅控制 Google AI Overview 与 Google AI Mode 的移动网页。关闭后，待执行的采集剔除安卓，桌面行继续可用；历史回答照常计入报表。关闭期间修改这两个平台的频率会一并写入已启用的安卓行，开关恢复后按新频率采集；安卓行的启停不变。设备口径及 063 回填参见[设备说明](cloro-device.md)。

  - **网页采集**（091，2026-12-21）：国内大模型网页端采集（网页节点，provider `web_collector`），091 写入为关闭。

  旧国内桌面网页采集（`domestic_collector`）没有开关。只有系统管理员能看到和操作这张卡片。关闭前，确认框会显示受影响的品牌数。

  前端去除网页采集与精简筛选（2026-12-12，只在 `Jogeoai.web` 源码中实现，尚未发布）：卡片只列「国内 API 提问」「App 采集」两行，`cloro_android` 仍可经接口读写但不在界面出现；租户侧没有按渠道筛选的控件。见[源需求](frontend-remove-web-collection-filter-slim-prd.md)。
- **历史数据（新版）**：客户报表按平台合并，渠道关闭后已采到的回答照常计入，见[全渠道统计说明](all-channel-analytics.md)。
- **旧版的显示**：094 执行前的版本，渠道关闭后下面这些地方不再出现该渠道：
  - 目标目录；品牌监控配置里对应的「官方接口」行或「手机 App」行；团队默认配置；提问平台范围；
  - 概览、洞察、口碑、团队概览的模型筛选与指标；
  - 回答记录的模型页签、品牌 App 采集状态、旧 MCP 汇总工具（如 `get_monitoring_summary`）的指标。

  如果一个模型的可见渠道全部被关，这个模型整体不出现。
  省略 `collectionScope` 的旧报表和文章监控指标剔除该渠道的历史样本，回答记录列表与详情不受影响。
- **品牌配置不变**：关闭渠道不会修改品牌已勾选的目标、团队默认单元格或提问的自定义范围。在关闭期间保存其他改动，服务端会保留这些隐藏行。重新开启后，各品牌按原配置自动恢复采集与扣费。

## 网页采集（091，2026-12-21；旧版口径，本机已执行并打开过，未发布）

- 091 把 `web` 加进开关表约束（`ck_collection_channel_switches_device_channel`）并写入 `web` = 关闭；运行侧缺 `web` 行按关闭。打开后立即对全部租户生效（网页端没有开放名单）。
- 关闭时：目录不返回网页端行（品牌监控配置、团队默认、系统基线都没有）；网页计划时隙按渠道关闭跳过，不预留积分；保存时隐藏的网页端行原样保留。已在途的网页任务照常结束。打开后，已勾选网页端的品牌按原配置恢复；关闭期间首次开启监控的品牌没有网页端单元格，打开后也不会自动补上。
- 关闭不影响 App、国内 API 与 Cloro；管理员手动发起的 web_node 测试运行（`domestic_collector`）不受本开关控制。
- 前端：「采集渠道」卡片顺序 国内 API 提问 → App 采集 → 网页采集。
- 回滚顺序见 README「国内模型监控配置增加网页端采集」（先关开关，再执行 091 回滚前置脚本）。

## 叠加规则

下面三个开关同时生效。只有同时满足「模型启用（057）」「对应渠道开启（060 / 062）」，并且是 App 目标时「租户在 `Collector:AppTenantIds` 名单内，或 `AppChannel:OpenToAllTenants=true`」，目标才会被显示、被采集。

**国内 API 渠道默认不可用**（用户 2026-12-15 决定），只对**新环境**生效：060 的种子把 `api` 写为关闭（已执行过 060 的环境已有该行，重放不改变，开关保持原状）；运行侧表存在但缺 `api` 行时按关闭处理，`app`、`cloro_android` 缺行仍按开启；表不存在（未执行 060）仍按全部开启。没有新增迁移，已部署环境的开关不变，需要关闭的由系统管理员在后台操作。新环境的公开行业品牌榜依赖国内 API，管理员打开渠道前不会采集。

| 开关 | 粒度 | 关闭后 |
|---|---|---|
| 连接开关（Provider 编辑弹窗里的「启用」） | 单个 Provider | 国内 Provider 目标被标为不可用；每日时隙剔除这些目标，仅为剩余检测预留积分 |
| 模型「全系统显示」（057） | 单个模型，覆盖全部渠道 | 隐藏并剔除，不会让时隙整轮跳过 |
| 采集渠道（060 / 062） | 全局，国内 API、国内 App 或 Cloro 安卓 | 隐藏并剔除，不会让时隙整轮跳过 |

## 采集与计费

- **国内 API 关闭**：
  - 每日主计划和凌晨计划在预留积分、判定 Provider 可用性之前，先剔除国内 API 目标；Cloro 目标照常采集。
  - 剔除后还有目标：时隙为 `completed`，附说明码 `CHANNEL_TARGETS_SKIPPED`。如果同时有模型被剔除，模型的说明排在前面；如果同时有 Cloro 池耗尽剔除，沿用 Cloro 说明码，并合并全部说明。
  - 全部被剔除：时隙按 `MONITORING_SELECTION_EMPTY` 跳过。
- **App 关闭**：首页免费体检按「暂不可用」处理；国内平台见上文「对国内平台的作用」。旧版的 App 计划不派发任务。
- **其他入口**：立即采集、手动 `POST /api/v1/visibility-runs` 和各类预估，都按同样的规则剔除。如果手动运行只选了已关闭渠道的目标，新版返回 400 `PLATFORM_UNAVAILABLE`，旧版返回 `CHANNEL_DISABLED`；新版的手动运行不支持国内平台。
- **已建任务**：关闭前已经在途的任务不取消，照常结束。
- **写入新启用已关闭渠道的目标**：监控配置按平台判断，返回 400 `PLATFORM_UNAVAILABLE`。旧版返回 `CHANNEL_DISABLED`，模型本身也被禁用时优先返回 `MODEL_DISABLED`。把已启用的隐藏行原样重放，不会报错。
- **不受影响的调用**：品牌研究、引导快速推荐、文章写作 / 联网搜索、管理员 Provider 测试，不受本开关影响。

## 接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/admin/collection-channels` | `{ items }`，`channel`（`api` / `app`，062 后还有 `cloro_android`，091 后还有 `web`）、`displayName`、`description`、`enabled`、`updatedAt`、`updatedBy`、`updatedByName`、`affectedBrands`（API 渠道不计 Cloro 目标） |
| PUT | `/api/v1/admin/collection-channels/{channel}` | body `{ enabled, expectedUpdatedAt? }`，返回单行视图 |

只有系统管理员能调用。未登录返回 401，非管理员返回 403 `ADMIN_REQUIRED`。

| 错误码 | 状态码 | 含义 |
|---|---|---|
| `CHANNEL_NOT_FOUND` | 404 | 渠道不存在（091 之前 `web` 也返回这个错误） |
| `WEB_CHANNEL_SCHEMA_NOT_MIGRATED` | 503 | 未执行 091 时 PUT 写入 `web`；GET 不列「网页采集」 |
| `COLLECTION_CHANNEL_CONFLICT` | 409 | `expectedUpdatedAt` 已过期 |
| `COLLECTION_CHANNEL_SCHEMA_NOT_MIGRATED` | 503 | 060 未执行 |
| `DEVICE_SCHEMA_NOT_MIGRATED` | 503 | 已执行 060、尚未执行 062 时，GET 只列国内两个开关，PUT 写入 `cloro_android` 时返回此错误 |

新版分析响应不含渠道信息。旧版分析响应的 `meta.filters` 可能带 `excludedChannels`（`"api"` / `"app"` / `"cloro_android"`）。这个值冻结在快照里，快照有效期内统计口径不变。没有关闭的渠道时不出现这个字段。

## 迁移与部署

- 060 新建全局表 `collection_channel_switches`，为国内 `api`、`app` 各写一条种子：`app` 开启；`api` 原为开启，2026-12-15 起改为关闭（只影响之后首次执行 060 的新环境）。运行侧缺表时全部按开启处理；表存在时缺 `api` 行按关闭、缺 `app` 行按开启。
- 062 扩展表约束并新增默认开启的 `cloro_android`。目标库先按迁移顺序执行到相应版本，再同时发布 API 与 Worker，最后发布前端。060 和 062 均可使用应用账号和 utf8mb4 客户端执行。
- 启用 Cloro 安卓涉及设备列、自定义提问范围以及 063 回填。其冒烟验证、通知顺序和有历史设备数据时的回滚条件见[Cloro 设备说明](cloro-device.md)。
- 仅部署 060 的环境，回滚时先退前端及 API / Worker，再按需执行 [060 回滚](../db/migrations/rollback/060_collection_channel_switches_rollback.sql)。已部署 062 / 063 的环境应先完成设备说明中的回滚步骤，保留 062 结构时也应保留开关表。
- **生效时间**：开关状态和 057 共用一个进程内缓存，缓存 30 秒；写入后，本进程的缓存立即失效。Worker 处理时隙和 App 计划时在事务内直接读表。

## 验证

SQL 测试类 `CollectionChannelSqlTests` 需要设置环境变量 `JOGEOAI_COLLECTION_CHANNEL_TEST_CONNECTION`，指向一个执行过 001–060 的隔离库 `jogeoai_collection_channel_*`。
