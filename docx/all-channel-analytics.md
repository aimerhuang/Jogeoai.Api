# 全渠道统计与历史补算

> **2026-12-24（源码完成，未发布）**：客户报表固定按平台合并，不能再按渠道筛选，也不返回渠道。口径见下一节；与它不同的旧描述只适用于发布前的版本。发布与回滚见[国内平台主备渠道](platform-collection-routes.md)。

品牌报表合并原生 App、模型 API 和网页采集的回答。只要租户和品牌授权有效，已经采到的回答在渠道关闭、模型停用或 App 名单变化后仍能统计和下钻。统计读路径复用现有分析、采集审计、口碑与快照表；历史补算批次另需迁移 064（`analytics_history_batches`、`analytics_history_batch_items`，应用账号可执行，回滚脚本在 `db/migrations/rollback/`）。部署时按目标库核对这些模块的既有迁移。

## 平台口径（新版）

- **平台就是模型代码**，例如 `doubao`、`chatgpt`。同一平台由 App、网页端、官方接口采到的回答合并为一项，历史回答同样合并，库内记录不改写。
- **每个平台只出现一次**：概览、洞察矩阵、口碑、模型卡片、提问表现和团队汇总都按平台分组，返回 `platformKey`；`engine` 与它同值，并带 `displayName`。矩阵列按平台目录顺序，目录中没有的历史平台排在末尾。
- **概览、可见性、声量和提问详情**的顶层指标是全部平台合并的结果，`engineGroups` 按平台给出各自的指标，取代 `sourceGroups`、`sourceTrends`、`evidenceBySource` 和 `competitorGapsBySource`。
- **筛选**：平台用 `engine`。旧链接里的 `provider`、`captureMode`、`device`、`channel`、`collectionScope`、`evidenceClass` 被忽略，不报错。
- **停用的平台和关闭的渠道**：历史回答始终计入，不再按开关剔除。
- **不计入的回答**：管理员的网页节点测试运行，包括已有的；报表、回答记录、截图、任务透视、文章与信源、MCP 都不显示，按 ID 读取返回 404。旧桌面网页的历史回答照常计入。国内平台引用不合格的回答算失败，同样不计入。
- **记录列表与详情**返回 `citationSummary`：`displayed` 为平台展示的来源总数，可为空；`usable` 为可用网址数；`status` 为 `read`、`absent`（平台没有给引用）、`unreadable`（有来源但没读到）或 `unknown`（没有记录，包括国外平台与部分历史回答）。
- **失败与未采集原因**对外只有 `NOT_COLLECTED_*` 和 `PLATFORM_UNAVAILABLE`；库内旧码不改，后台任务监控仍显示原码。
- **旧快照**：对外快照令牌前缀升为 `v3.`，发布前生成的令牌返回 409 `SNAPSHOT_EXPIRED`，重新打开报表即可。
- **环比**：曾同时启用多个渠道的平台此后只采一份，切换后的首个环比主要反映口径变化，须告知客户。

管理员的渠道视角见[后台任务监控](admin-monitoring-overview.md)和[国内平台主备渠道](platform-collection-routes.md) §8。

## 统计规则

| 场景 | 读取规则 |
| --- | --- |
| 分母 | 每个独立、成功且有正文的 checkId 贡献一条回答。运行检测数还可包含失败检测。提及率按完成且具备配置的有效回答计算，口碑健康分按正中负已判定样本计算。缺少引用或搜索词的回答仍可参与这两项指标。 |
| 快照 | 同一个报表的分页沿用 snapshotToken。带新条件的下钻或对比使用 parentSnapshotToken 派生同一版本和水位的范围。过期后重新打开报表。 |
| 证据 | 真实 URL 可贡献引用排行。只有标题或站点的来源可贡献来源覆盖，详情显示无链接材料。平台未公开、读取失败、旧数据未知、确认读取为空分别显示。旧 App 没有读取证明的空数组记为未知。 |

发布前的版本按 `collectionScope=all|app|api|web` 选择渠道，省略时沿用各接口的旧默认值。补算命令仍按渠道输出对账，不受平台口径影响。

## 发布与抽样

先在目标库执行 064，再同时发布 API 与 Worker，随后升级采集节点、为试点品牌发布新版 Web（2026-12 的步骤；平台口径的发布顺序见[国内平台主备渠道](platform-collection-routes.md) §9）。报表和只读盘点 `audit` 使用既有分析表。批次操作 `repair`、`status`、`unrecoverable` 和 `publish` 需要 064，缺表时返回 `ANALYTICS_HISTORY_SCHEMA_NOT_MIGRATED`。先发 Web 时，旧 API 的首页等入口会对未知的 `collectionScope` 返回 400（2026-12-03 本机首页曾出现）。团队概览和内容引用等入口会忽略该参数、各自沿用旧默认。比如旧团队概览默认排除 App，即使页面选了 App 也会显示原口径的数字。统计口径变化会反映在历史趋势与对比期。用同一品牌、时区与窗口，核对各渠道的回答 ID、合格样本分母、提及数、已判定口碑数与来源覆盖。确认查询、分页、旧 token 和贡献回答一致后扩大范围。回退只能随国内平台主备渠道一起回退 API 与前端，保留已接受的原始提交及已发布分析版本。

## 盘点、修复和核销

Worker 提供一次性命令。连接串从目标环境的配置加载。audit 只读取成功检测与已发布事实，逐条输出租户、品牌、checkId、原采集日、渠道、分析阶段及贡献数量。UTC 时间区间左闭右开，本地日期按品牌时区计算。历史采集时刻缺失时仅以创建时刻定位候选，输出的 localDay 为空，保留这一组单独核查。先按品牌和小时间窗保存基线，临时文件应仅对执行人员可读。

```bash
umask 077
history_window=(--HistoryTenant "$TENANT_ID" --HistorySite "$SITE_ID" --HistoryFrom "$FROM_UTC" --HistoryTo "$TO_UTC")
dotnet run --no-build --no-launch-profile --project src/Jogeoai.Worker -- --AnalyticsHistory audit "${history_window[@]}" > before.jsonl
dotnet run --no-build --no-launch-profile --project src/Jogeoai.Worker -- --AnalyticsHistory repair "${history_window[@]}" --HistoryBatch "$BATCH_ID"
```

repair 以「租户 + 品牌 + `--HistoryBatch`」为批次（064）。按 `(采集时刻, checkId)` 分段扫描，默认每段 500 条（`--HistorySegmentSize` 取 1–5000）。每段在一个事务里补登记缺失的分析到达与口碑工作、写批次明细并推进游标；中断后用同一批次键重跑即从游标继续，不重复计数。同一批次键换窗口返回 `HISTORY_BATCH_CONFLICT`；两个进程同时推进同一批次时后者返回 `HISTORY_BATCH_BUSY`。全程不重发提问、不建采集任务、不扣积分。

扫描结束后，需要重新分析的回答（缺明细凭据、可验证的词或链接事实等）交给一个补算 release，输出里的 `job` 可用品牌分析的 `GET /api/v1/sites/{siteId}/analysis-jobs/{jobId}` 跟踪；只登记工作时 `job` 为空、批次直接 `completed`。几条规则：

- 已发布版本的配置、识别器、URL 或明细规则与当前不一致时，按窗口补算会变成整站重算。命令返回 `HISTORY_SITE_REBUILD_REQUIRED` 并停在扫描完成处；确认后加 `--HistoryAllowSiteRebuild=true` 重跑同一批次。
- 盘点后已发布版本被别的重建切换时返回 `HISTORY_RELEASE_CHANGED`，换新批次键重新执行。
- 窗口外和窗口内无需重建的回答，连同已终态的口碑判定一起带入新版本。
- 某条回答分析重试 5 次仍失败时不拖垮整批：旧版本有完整事实就原样带入（`ANALYSIS_RETRY_EXHAUSTED_PREVIOUS_KEPT`），否则保持分析失败（`ANALYSIS_RETRY_EXHAUSTED`），两者都记为无法恢复。
- 分析全部到终态后，新版本要等本版本口碑工作也到终态才原子发布，批次状态为 `awaiting_reputation`；发布前报表继续读旧版本。口碑 Worker 停用时可显式接受待判定：`--AnalyticsHistory publish ... --HistoryAcceptPendingReputation=true`。

正常分析和口碑 Worker 需继续运行；已提及品牌且无法复用判定时按已有配置调用情感模型。Worker 若在最后一次失败后未刷新进度，重跑同一 repair 会补做。查看进度与导出无法恢复的回答：

```bash
history_batch=(--HistoryTenant "$TENANT_ID" --HistorySite "$SITE_ID" --HistoryBatch "$BATCH_ID")
dotnet run --no-build --no-launch-profile --project src/Jogeoai.Worker -- --AnalyticsHistory status "${history_batch[@]}"
dotnet run --no-build --no-launch-profile --project src/Jogeoai.Worker -- --AnalyticsHistory unrecoverable "${history_batch[@]}" > unrecoverable.jsonl
```

参数错误和有稳定错误码的补算拒绝以 `{"error":{"code":"…","message":"…"}}` 写到 stderr，退出码为 2。参数错误使用 `HISTORY_INVALID_ARGUMENT`。数据库连接等未捕获的异常按宿主错误输出处理。批次从 `scanning` 开始，无需重建时直接 `completed`。需要重建时进入 `rebuilding`，有待判定口碑才停在 `awaiting_reputation`，补算版本发布后为 `published`。对已到终态失败的分析作业，先处理具体原因，重新盘点后换新批次键。暂停后续批次只须停止提交下一窗口，已提交的工作项按 Worker 的既有规则继续处理。

分析和口碑工作处理完后，用相同的品牌与完整窗口再盘点一次并对账。

```bash
dotnet run --no-build --no-launch-profile --project src/Jogeoai.Worker -- --AnalyticsHistory audit "${history_window[@]}" > after.jsonl
python3 scripts/reconcile-analytics-history.py before.jsonl after.jsonl --unrecoverable unrecoverable.jsonl
```

输出按租户、品牌、当地日和渠道分组，列出每个阶段原已具备、补齐、注明原因的不可恢复及待处理数。传入 `--unrecoverable` 后，批次已记为无法恢复的回答归入 `unrecoverable_<原因码>`，不再计为未解释差异。退出码 0 表示本次基线已核销，1 表示尚有待处理或迟到记录，2 表示有记录消失、身份漂移或贡献退减等未解释差异。迟到记录应纳入下一次基线。没有候选的时间窗会产生空文件与空对账结果，须结合品牌的历史保留范围抽样确认。queries、sources 记录原始取证状态；queryFacts、citationFacts 单独核对可恢复的词项和引用是否已写入分析事实。即使本次成功修复了词或引用，原始取证状态也可以保持相同。新分析版本中的口碑须等正常 Worker 校验判定输入与版本并完成后再核销。原始提问、正文、URL 和搜索词均不写入对账文件。
