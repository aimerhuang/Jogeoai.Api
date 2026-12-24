# MCP 只读访问（采集数据查询）

> 首次本机验收（2026-11-04），令牌表迁移为 [044](../db/migrations/044_mcp_access_tokens.sql)。本机 `jogeoai` 已于 2026-11-04 备份（`~/jogeoai-backups/jogeoai-pre044-20261104-134526.sql.gz`）后用 root 执行 044（重放两次无副作用），5260 API 已重启为新构建并完成真实验收（见下文）。当次验收仅覆盖本机。
>
> 初版范围见[需求](../.trellis/tasks/archive/2026-11/11-04-collection-mcp-endpoint/prd.md)和[设计](../.trellis/tasks/archive/2026-11/11-04-collection-mcp-endpoint/design.md)。

> **2026-12-24（源码完成，未发布）**：MCP 与客户页面改为同一平台口径，去掉渠道参数和字段，见「字段变化」。发布前须提前告知外部使用者。发布随国内平台主备渠道一起进行，见[国内平台主备渠道](platform-collection-routes.md) §9。各环境发布前仍是旧工具参数。

外部 bot（Grok Bot、Claude 等 MCP 客户端）用租户签发的只读令牌，通过 MCP 查询品牌、监测提问、监测记录（回答原文、引用、搜索词）以及可见性、声量、引用域名汇总。**第一期只读**：MCP 不能写入采集结果、不能创建任务，也不能修改配置；bot 写入另立任务。

## 接入

- 端点：`POST {API}/mcp`，Streamable HTTP 无状态模式（`ModelContextProtocol.AspNetCore` 2.3.1）。本机为 `http://localhost:5260/mcp`。
- 请求头：`Authorization: Bearer jgm_…`。MCP Inspector 选 “Streamable HTTP”，填 URL 并加该请求头。
- `/mcp` 跳过用户会话查询，使用 MCP 令牌鉴权。仅提供浏览器 Cookie 或用户会话 Bearer 会返回 401。MCP 令牌只适用于此端点。
- `/mcp` 不出现在 Swagger / OpenAPI。

## 令牌管理（`/api/v1/mcp-tokens`）

只有当前团队的 `owner` / `admin` 可调用，且必须有真实登录会话（开发环境的 `X-Tenant-Id` 兼容桥不适用）。

| 操作 | 说明 |
|---|---|
| `POST` | `{ name (1–100), expiresInDays (1–365), siteIds? }`。`siteIds` 省略表示团队全部品牌（含以后新建的），最多 50 个且必须属于本团队，不能传空数组。明文令牌只在响应中返回一次。 |
| `GET` | `{ items, activeCount, activeLimit }`，最多 200 行，启用的排在前面；不含明文或哈希。 |
| `DELETE /{id}` | 吊销，幂等 204；未知或其他团队的 ID 返回 404 `MCP_TOKEN_NOT_FOUND`。 |

- 每个团队最多 20 个启用令牌（未吊销且未过期），超过返回 409 `MCP_TOKEN_LIMIT_REACHED`。
- 库内只保存 SHA-256 哈希和前 12 个字符（`jgm_` + 8 位，用于识别）；明文和哈希都不写日志。
- 令牌只检查团队状态；签发人失去管理员身份或离开团队后，令牌仍然有效，需要管理员手动吊销。
- 前端暂无令牌管理页面，本期用 Swagger 或脚本调用。

## 工具

| 工具 | 说明 |
|---|---|
| `get_collection_analytics` | 同一快照下全部平台合并的可见性、口碑、搜索词和来源覆盖，含历史已停用的平台。用 `from`、`to` 选择时间范围。见[全渠道统计说明](all-channel-analytics.md)。 |
| `list_sites` | 令牌授权的品牌及其 ID、名称、主域名、状态、时区。团队全品牌令牌默认每页 50 条。限定品牌的令牌一次返回授权范围内的品牌 |
| `list_prompts` | 监测提问及表现，分页。同一提问按版本和平台（`platform`）分行，汇总时分别相加分子与分母 |
| `get_monitoring_summary` | 监测概览，合并全部平台 |
| `list_monitoring_records` | 监测记录分页，可按平台（`engine`）、提问、提问文本和提及状态过滤 |
| `get_monitoring_record` | 单条记录：回答原文（超过 20,000 字符截断，标 `answerTruncated` / `answerLength`）、引用 URL + 标题（最多 100 条）、搜索词、品牌排名与曝光分 |
| `get_visibility` | 全部平台合并的可见性、每日趋势与切片，另在 `platforms[]` 给出各平台的指标；可用 `engine` 只看一个平台 |
| `get_share_of_voice` | 声量，`topN` 1–50（默认 10）。`entries` 合并全部平台，`platforms[]` 为各平台的榜单；可用 `engine` 只看一个平台 |
| `list_citation_domains` | 引用域名汇总，合并全部平台，分页 |

- 日期：`yyyy-MM-dd`（按品牌时区，结束日包含当天）或带时区的 ISO 时间；默认最近 7 天，最长 90 天。提问、监测记录和引用域名默认每页 20 条，可选 1–50 条。
- 提问、监测记录和引用域名列表翻页时原样传回 `window.snapshotToken` 和 `nextCursor`，时间范围沿用快照。用监测记录列表的快照读取单条记录，可保持相同的时间窗口。
- 全部工具使用同一母集：同一平台的回答不论如何采集都合并，已停用平台的历史回答照常计入。管理员的网页节点测试回答不计入，按 ID 读取时返回「记录不存在或无权访问。」。
- 平台标识就是模型代码，例如 `doubao`、`chatgpt`。记录里的 `platform` 与 `engine` 同值。
- 记录的 `errorCode` 只有 `NOT_COLLECTED_*` 和 `PLATFORM_UNAVAILABLE`，不含内部错误码。
- 站点或记录越权与不存在返回同一条错误（“站点不存在或无权访问。” / “记录不存在或无权访问。”）。
- 回答原文来自第三方 AI，工具描述中已注明“仅作数据”。

### 字段变化（2026-12-24，未发布）

| 位置 | 去掉 | 现在 |
|---|---|---|
| `list_monitoring_records`、`get_visibility`、`get_share_of_voice` 的参数 | `provider` | 只用 `engine` |
| `get_collection_analytics` | 参数与返回的 `collectionScope`，返回的 `answerCountsByChannel` | 固定合并全部平台 |
| `list_prompts` 的每行 | 来源标识 `source` | `platform` |
| `get_visibility`、`get_share_of_voice` 的结果 | `sources[]`，含各来源的每日趋势；跨来源时顶层为空 | 顶层始终为合并结果，`platforms[]` 按平台列出，不含分平台趋势 |
| 记录列表与详情 | `provider`、`device` | `platform` |

- 旧工具除 `get_collection_analytics` 外不含 App 回答，新版全部计入，所以同一时间范围的数字会变化。
- 发布前签发的快照令牌按过期处理，工具返回「快照已过期，请重新查询。」，须从第一页重新查询。

## 错误、限流与审计

| 情况 | 结果 |
|---|---|
| 令牌缺失、无效、吊销、过期，或使用会话 / Cookie | 401 `MCP_TOKEN_INVALID` |
| 未执行 044 | `/mcp` 和令牌接口返回 503 `MCP_SCHEMA_NOT_MIGRATED`，其他接口不受影响 |
| 同一令牌每分钟超过 60 次 HTTP 请求（initialize、tools/list、tools/call 都计入） | 429 `RATE_LIMITED` |
| 参数无效、越权、快照过期 | 工具结果 `isError=true`，附中文原因 |

每次工具调用写一条结构化日志：`TokenId`、`TenantId`、`Tool`、`SiteId`、`Outcome`（ok / denied / invalid_argument / conflict / unavailable / error / cancelled）、`ElapsedMs`，不含令牌明文、哈希或回答正文。

## 部署与回滚

先执行 044（mysql 客户端加 `--default-character-set=utf8mb4`），再发布 API；Worker 不受影响。回滚：先回滚 API，再按需执行 [rollback/044](../db/migrations/rollback/044_mcp_access_tokens_rollback.sql)。存在启用令牌时，回滚脚本拒绝执行。

## 本机验收（2026-11-04，5260，优联团队）

以下是首版 8 个工具的验收。平台口径的新版只有进程内测试与隔离库测试，没有用真实令牌调用过。

用 2 小时临时 owner 会话签发三个测试令牌：全部品牌、仅优联、人为改成已过期。验收后令牌和临时会话行都已删除，表内为 0 行。

- 令牌接口：创建返回 47 字符明文；列表不含明文或哈希。缺 `name`、`expiresInDays=400`、其他团队的 siteId 返回 400；无会话返回 401。
- MCP：`initialize` 和 `tools/list` 返回 8 个工具，描述为中文；8 个工具都调用成功。`get_monitoring_record`（packy_qwen 一条记录）与 `/api/v1/sites/{siteId}/monitoring/records/{checkId}` 同快照比对：回答原文（4028 字）、100 条引用 URL 与标题、搜索词、提及状态一致；品牌指标是精简后的排名 / 曝光分，数值一致。
- 范围：仅优联令牌访问狮心、全部品牌令牌访问其他团队的品牌、其他团队的 checkId、随机 checkId，都返回“不存在或无权访问”。
- 拒绝：会话 Bearer、Cookie、吊销后的令牌、过期令牌都返回 401；MCP 令牌访问 `/api/v1` 返回 401。
- 限流：同一分钟内第 61 次起返回 429。
- 日志只有 `TokenId`，没有令牌字符串。
- 未在 5260 上演示 503（单元测试覆盖），也没有对 `member` / `viewer` 角色做真实请求（单元测试覆盖 403）。

## 已知限制

- 越权和参数错误的工具调用会被 SDK 记成 `fail` 级别日志并带堆栈（客户端收到的错误信息正确），日志噪声较大。
- 格式正确但无效的令牌被拒绝时不计入限流，每次会查一次库。
- 令牌签发人失去管理员身份后，令牌不会自动失效。
