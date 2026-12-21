# 下线并彻底移除 App 体系中的安卓网页采集（`android-web`）PRD 与删除计划

> 状态：已定稿并开工，2026-12-11。经 [审计意见](remove-android-web-collection-prd-audit.md) 修正 A1–A5；第 8 节 Q1、Q2 均定为 A。
> 策略：方案 A（彻底清理代码、接口、Worker、采集端目录与前端入口，保留数据库既有表结构与历史采集数据的只读兼容）。
> 涉及三个仓库：后端 `Jogeoai.Api`、采集端 `collector`（本仓库子目录）、后台前端 `Jogeoai.web`（相邻仓库）。本轮只改后端与采集端，前端另行执行。
> 说明：本文中的文件清单与耦合点均基于 2026-12-11 当前源码核对。代码是否已改、是否已发布以 README 和提交记录为准，本文不代表运行态。

---

## 1. 背景与目标

当前安卓网页采集（`android-web`）运行在雷电 9 模拟器自带浏览器（Chromium 91 WebView）上，并与原生 App 渠道（`app_collector`）共用同一批模拟器和设备管理控制面。在真实运行中，它不仅自身配置繁琐、频繁出现页面读取失败/身份不符/WebView 卡死，还通过前台锁、定时探活、自动验证题 Worker 和合并告警持续干扰原生 App 渠道的稳定运行。

业务已决定：**先从 App 采集体系中彻底去掉安卓网页采集及其全部监控、探活、自动验证题、告警与前端入口**，让雷电模拟器与后端控制面回归纯粹、稳定的原生 App 渠道；后续再独立重新规划桌面/托管网页采集方案，避免背负历史代码包袱。

### 核心目标
- **G1 零网页探活与后台扫描**：彻底移除 `AndroidWebVerificationWorker`、期限扫描 `ExpireAsync`、网页心跳与探活接口，Worker 与宿主机不再产生任何安卓网页相关的定时查询或发题行为。
- **G2 解除与原生 App 渠道的所有耦合**：移除 App 领题事务中的跨通道设备锁检查、移除 App 告警与每日汇报中的网页告警、移除跨系统 SSH 前台锁，原生 App 节点独享全部雷电模拟器。
- **G3 彻底清理代码与前端入口**：删除后端 `AndroidWeb*` 代码与接口、采集端 `android-web` 目录与入口、前端设备管理页的「网页采集」页签与手动建单入口，为未来新网页采集方案留出干净起点。
- **G4 零数据丢失、零历史报表破坏**：不删除数据库表，不破坏历史 `visibility_checks` 回答、引用统计和旧运行详情的只读查询；保留对历史验证题租户的统计隔离过滤。

---

## 2. 范围界定（移除 vs 保留）

| 类别 | 明确移除 | 明确保留（护栏） |
| --- | --- | --- |
| **采集通道** | 安卓浏览器网页采集（`requiredWebExecutor=android_browser`、`/internal/collector/android-web/*`、`collector/apps/collector/src/android-web/`） | 原生 App 渠道（`app_collector`）、国内 API 提问（Packy/DeepSeek/豆包等）、Cloro 国际模型、旧版桌面采集器（`/internal/collector/*`、`pool.ts`，默认不动，见第 8 节 Q1） |
| **后台监控与定时任务** | `AndroidWebVerificationWorker`（每 30 秒验证题扫描）、`AppDeadlineWorker` 中的 `androidWeb.ExpireAsync`、`AppAlertQuery` 中的 `AndroidWebAlerts` | `AppDeadlineWorker` 的 App 任务截止处理、`AppDailyReportWorker` 的纯 App 每日汇报、`CollectorHeartbeatCleanupWorker` |
| **设备与配置** | 跨系统 SSH 前台锁、终端视图里的网页探测间隔展示、前端「采集参数」中的网页探测间隔、设备管理页「网页采集」页签 | 绑定码激活（`enrollment-codes`）、App 终端与模拟器管理、App 心跳间隔（`heartbeatIntervalSeconds`）、`app-channel/node.ts` 本地防双开锁 `lockDevice`、**App 领题事务里对 `collector_app_devices` 的设备行锁（审计 A1）**、**桌面入口对历史安卓任务的排除条件 `DomesticCollectorStore.AndroidRunTask`（审计 A3）** |
| **数据库与历史数据** | 停止向 `collector_android_web_*` 表写入新数据；清理/收尾未完成的在途 `android_browser` 任务 | **保留 `066 / 067 / 070 / 071` 全部数据库表与历史行**（不执行 DROP 回滚脚本）；保留 `visibility_checks` 历史回答及全渠道分析数据；**保留**对 `CollectorVerificationDefinition.TenantId` 的统计/分析/文章监控过滤 |
| **历史只读展示** | 禁止新建 `requiredWebExecutor=android_browser` 运行单（请求字段保留，非空一律 400，审计 A4） | 保留 `VisibilityRunQueryStore`、`AppAnswerMetadataCodec`、`DomesticCollectorStore.GetRunAsync / GetChecksAsync` 对历史已采安卓网页回答的只读解析（`GetChecksAsync` 只去掉排队等待原因，审计 A5），打开历史详情页不报错 |

---

## 3. 分仓精确删除与修改清单

### 3.1 宿主机与现网运行态（代码上线前先执行）
1. 在所有采集宿主机（如 `aimer-office`）停止 `collector:android-web:serve` 进程，禁用/删除对应的 Windows 计划任务或开机自启脚本。
2. 移除宿主机环境变量 `ANDROID_WEB_FOREGROUND_LOCK_SSH_CONFIG`、`ANDROID_WEB_FOREGROUND_LOCK_SSH_HOST`，以及 Linux/QEMU 客机上的 `/usr/local/bin/jogeo-foreground-lock`。
3. 备份并清理不再使用的本地 `android-web` 配置与 spool（或归档至只读目录）。
4. 在后台设备管理页停用已废弃的旧终端（如 `mac-local`）。

---

### 3.2 后端 Worker（`src/Jogeoai.Worker`）

**直接删除（1 个文件）**
- `src/Jogeoai.Worker/AndroidWebVerificationWorker.cs`

**修改解耦（2 个文件）**
- `src/Jogeoai.Worker/Program.cs`：
  - 移除 `AndroidWebQueueOptions` 绑定与 `ValidateOnStart`；
  - 移除 `IAndroidWebNodeStore`、`IAndroidWebVerificationStore` 单例注册；
  - 移除 `AddHostedService<AndroidWebVerificationWorker>()`。
- `src/Jogeoai.Worker/AppDeadlineWorker.cs`：
  - 构造函数移除 `IAndroidWebNodeStore androidWeb`；
  - 循环中移除 `await androidWeb.ExpireAsync(stoppingToken)` 及对应异常日志，仅保留 `appCollectionStore.ExpireOverdueTasksAsync(stoppingToken)`。

---

### 3.3 后端 API / Application / Domain / Infrastructure

#### A. 直接删除的核心源文件（26 个文件）
- **Controllers（3 个）**：
  - `src/Jogeoai.Api/Controllers/AndroidWebNodeController.cs`
  - `src/Jogeoai.Api/Controllers/AndroidWebAdminController.cs`
  - `src/Jogeoai.Api/Controllers/AndroidWebGlobalAdminController.cs`
- **Application（3 个）**：
  - `src/Jogeoai.Application/AndroidWebQueueOptions.cs`
  - `src/Jogeoai.Application/IAndroidWebNodeStore.cs`
  - `src/Jogeoai.Application/IAndroidWebVerificationStore.cs`
- **Domain（3 个）**：
  - `src/Jogeoai.Domain/AndroidWebAuditModels.cs`
  - `src/Jogeoai.Domain/AndroidWebGlobalModels.cs`
  - `src/Jogeoai.Domain/AndroidWebManagementModels.cs`
- **Infrastructure（17 个）**：
  - `src/Jogeoai.Infrastructure/AndroidWebAccounts.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebAdminStore.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebAdminStore.Audit.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebAdminStore.Devices.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebAdminStore.Global.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebAlerts.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebForecast.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Accounts.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Actions.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Declarations.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Expiry.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Heartbeat.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebNodeStore.Lease.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebRouting.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebSharedSchema.cs`
  - `src/Jogeoai.Infrastructure/AndroidWebVerificationStore.cs`
  *(注：Infrastructure 实际为 17 个 `AndroidWeb*.cs` 文件，连同 API 3 个 + Application 3 个 + Domain 3 个，合计 **26 个**核心源文件。)*

#### B. 必须修改解耦的文件（13 个文件）
1. `src/Jogeoai.Api/Program.cs`：
   - 移除 `AndroidWebQueueOptions`、`AndroidWebAdminStore`、`IAndroidWebNodeStore` 注册。
2. `src/Jogeoai.Api/Security/CollectorRequestLimits.cs`：
   - 移除 `/internal/collector/android-web/` 专用请求体限制分支（如有）。
3. `src/Jogeoai.Infrastructure/AppCollectorPoolStore.Lease.cs`（L126–133）：
   - **关键解耦**：删除 App 领题事务中对 `AndroidWebNodeStore.Installed` 门控和 `AndroidWebNodeStore.BrowserBusySeconds` 的调用。
   - **保留设备行锁（审计 A1）**：`LockDevice` 实为 `SELECT … FROM collector_app_devices … FOR UPDATE`，它同时串行化同一设备不同 App 绑定的领题，后面的「同设备一次一单」检查是无锁读。把这条行锁内联到本文件，前提从「067 已安装」改为「053 已安装」（设备表由 053 建立，067 对它有外键，所以原来加锁的库现在仍加锁），设备行不存在时返回 `DeviceBusy`。
   - `src/Jogeoai.Infrastructure/CollectorSessionDispatch.cs`：删除桌面账号资格判断里对 `collector_android_web_attempts` 的占用检查（安卓尝试不再产生，恒为空）。
4. `src/Jogeoai.Infrastructure/AppAlertQuery.cs`（L162–165）& `src/Jogeoai.Domain/AppDailyReportModels.cs`：
   - 移除 `AndroidWebAlerts.Read(c, ct)` 调用；
   - `AppAlertsView` / `AppDailyReportModels` 移除 `AndroidWebAlerts` 告警聚合（不再因网页绑定状态触发 `HasAlerts = true`）。
5. `src/Jogeoai.Infrastructure/AppCollectorPoolStore.AdminReads.cs`（L40, L67）& `src/Jogeoai.Domain/AppAdminModels.cs`：
   - 按 Q2-A，终端视图的 `ReportedWebProbeSeconds` 保留为兼容字段（只读历史自报值，前端隐藏），不改 068 表。
6. `src/Jogeoai.Api/Controllers/CollectorRuntimeSettingsController.cs` & `src/Jogeoai.Domain/CollectorRuntimeSettings.cs`：
   - 删除网页新鲜度计算：`WebFreshness`、`AndroidWebFreshness`、`WebDeviceFreshnessSeconds`、`WebProbeFreshnessSeconds`、`WebFreshnessFloorSeconds`（只被安卓网页使用）；
   - `PUT /api/v1/admin/collector-runtime-settings` 中 `WebProbeIntervalSeconds` 处理策略按第 8 节 Q2 执行（推荐改为可选字段、默认保持库内原值，避免前端未同步前报错，同时前端隐藏该输入项）。
7. `src/Jogeoai.Api/Controllers/VisibilityRunsController.cs` & `src/Jogeoai.Application/IVisibilityRunQueryStore.cs` & `src/Jogeoai.Infrastructure/DomesticCollectorStore.cs` & `src/Jogeoai.Infrastructure/CollectorSessionDispatch.cs`：
   - 建单接口**保留** `requiredWebExecutor` 请求字段，任何非空值返回 `400 INVALID_WEB_EXECUTOR`（审计 A4：若删字段，旧前端的安卓建单会被静默当成桌面网页单）；`CreateVisibilityRunCommand` 删除 `RequiredWebExecutor`、`WebTargetBindingId`；
   - `DomesticCollectorStore.cs` 清理 `android_browser` 建单、预计耗时、路由检查与排队截止分支，结果写入、`UpdateRunStatusAsync`、`ValidateResultCommand` 的安卓参数收为桌面单一路径；
   - **保留** `AndroidRunTask` 排除条件及其 7 处引用（审计 A3）；
   - 历史查询接口（`VisibilityRunQueryStore.cs`、`AppAnswerMetadataCodec.cs`、`DomesticCollectorStore.GetRunAsync / GetChecksAsync`）**保持只读兼容**，确保能正常读取历史上由 `android_browser` 采集的旧回答与来源元数据；`GetChecksAsync` 去掉依赖 `AndroidWebRouting` 的排队等待原因（审计 A5）。
8. `src/Jogeoai.Domain/CollectorVerificationDefinition.cs`：
   - 精简为只保留静态常量 `TenantId`（并加中文注释说明仅用于过滤历史 071 验证题租户数据），删除验证题文本、退避算法、幂等键与阶段判定逻辑。
9. **明确不动的文件（核对确认保留过滤）**：
   - `src/Jogeoai.Infrastructure/AnalysisEnqueue.cs`
   - `src/Jogeoai.Infrastructure/AnalyticsHistoryStore.cs`
   - `src/Jogeoai.Infrastructure/ArticleLinkMonitoringStore.cs`
   以上 3 处继续保留对 `CollectorVerificationDefinition.TenantId` 的排除过滤。

#### C. 后端单元测试清理与适配（`tests/Jogeoai.Tests`）
- **直接删除（6 个纯安卓网页测试文件）**：
  - `AndroidWebAdminApiTests.cs`
  - `AndroidWebAnalysisSqlTests.cs`
  - `AndroidWebForecastTests.cs`
  - `AndroidWebNodeSqlTests.cs`
  - `AndroidWebOnboardingSqlTests.cs`
  - `AndroidWebReadbackTests.cs`
- **修改适配（9 个受影响的跨模块测试文件）**：
  - `AppAnalyticsTests.cs`（验证历史只读过滤仍正常，去除依赖已删类的引用）
  - `CollectorRuntimeReportSqlTests.cs`、`CollectorRuntimeSettingsApiTests.cs`、`CollectorRuntimeSettingsSqlTests.cs`、`CollectorRuntimeSettingsTests.cs`（去掉网页心跳/探测新鲜度用例，保留 App 心跳间隔用例）
  - `DomesticRecoveryScanSqlTests.cs`（去掉 `android_browser` 扫描分支用例）
  - `SchemaProbeCacheSqlTests.cs`（去掉 `AndroidWebSharedSchema` 探针用例）
  - `SessionAuthorizationEndpointTests.cs`（去掉已删除的 `AndroidWebNodeController` 节点令牌端点）
  - `VisibilityRunPermissionTests.cs`（去掉 `requiredWebExecutor=android_browser` 建单权限测试）

---

### 3.4 采集端（`collector/`）

**直接删除**
- 整个目录：`collector/apps/collector/src/android-web/`（含全部实现与单测，共 24 个 `.ts` 文件）
- 顶层入口（3 个）：
  - `collector/apps/collector/src/android-web-activate.ts`
  - `collector/apps/collector/src/android-web-serve.ts`
  - `collector/apps/collector/src/android-web-survey.ts`
- 跨系统前景锁脚本：`collector/scripts/jogeo-foreground-lock`
- 运维手册：`collector/docs/runbooks/android-web-node.md`
- 安卓网页性能测试（3 个）：
  - `collector/tests/perf/android-web-20-questions.test.ts`
  - `collector/tests/perf/android-web-idle.test.ts`
  - `collector/tests/perf/bench-page-reads.ts`

**修改清理**
- `collector/package.json`：删除 `collector:android-web:activate`、`collector:android-web:serve`、`collector:android-web:serve:built`、`collector:android-web:survey` 4 条脚本。
- `collector/apps/collector/tsup.config.ts`：移除上述 3 个 `android-web-*.ts` 构建入口。
- `collector/tests/perf/history.ts`：读取历史安卓证据做性能对比，属于历史只读，保留。
- `collector/tests/perf/startup.mjs`：移除 `android-web-serve` 两个入口（审计 B）。
- `collector/.gitattributes`：移除 `scripts/jogeo-foreground-lock` 一行。
- `collector/apps/collector/src/concurrent-reads.ts`：删除只被安卓网页与 `bench-page-reads.ts` 使用的 `choosePageReads` 等；`together` 仍被桌面 `consumer-web` 使用，保留。
- `collector/README.md`、`collector/docs/runbooks/app-channel-node.md`：删除网页节点说明。
- `collector/apps/collector/src/runtime-intervals.ts`：按 Q2-A 保留 `webProbeIntervalSeconds`（App 节点照常上报，后端忽略）。
- `collector/apps/collector/src/app-channel/node.ts`：**保留**轻量本机 `lockDevice(freshSerial)`（防止本机误开两个 App 进程冲突），无需改动核心 App 采集逻辑。

---

### 3.5 管理后台前端（`Jogeoai.web`）
1. **设备管理页（`src/views/Admin/Devices/`）**：
   - 删除「网页采集」页签及全部相关组件（设备列表、绑定矩阵、熔断与告警区块、确认身份/暂停/恢复交互）；
   - 「采集参数」弹窗移除「网页探测间隔」表单项，仅保留「心跳间隔（15–300 秒）」；
   - 「终端与模拟器」页签移除终端自报的网页探测间隔展示。
2. **手动发起采集入口**：
   - 移除发起 `requiredWebExecutor=android_browser` 的按钮/弹窗与 `web-collection/availability` 预检调用；
   - 回答记录/运行详情页保留对历史「网页 · 安卓浏览器」样本的只读标签展示。
3. **API 类型与文档**：
   - 基于清理后的后端 OpenAPI 重新生成前端类型文件，移除已删接口客户端代码；
   - 同步更新 `Jogeoai.web` 的 README。

---

### 3.6 仓库脚本与文档收尾
- 删除 `scripts/submit-android-web-run.ps1`。
- 更新 `README.md` 与 `AGENTS.md`：移除「手动安卓网页采集」「安卓网页免登记 070/071」的现行入口描述，注明已于执行日下线（数据库表保留归档）。
- 在历史文档顶部加注「已下线归档」横幅（不删历史设计留档）：
  - `docx/android-browser-collector-prd.md`
  - `docx/android-browser-collector-prd-audit.md`
  - `docx/android-browser-collector-exception-fix-prd.md`
  - `docx/android-browser-collector-validation.md`
  - `docx/web-collector-managed-browser-prd.md`（标明作为后续独立重构的参考草案）
- 注（2026-12-19）：以上 5 份文档已按用户决定删除，网页采集按 `collector/docs/12-19-web-camoufox-cn/prd.md` 重做。

---

## 4. 数据库与在途任务处置策略

1. **不做破坏性结构回滚**：
   - 不执行 `066 / 067 / 070 / 071` 的 `DROP TABLE / DROP COLUMN` 回滚脚本；
   - 原因：零风险、零锁表、保留历史审计事件与外键完整性，且一旦发版异常可无缝回退 API/Worker 镜像。
2. **上线前用旧版 Worker 排空在途任务（审计 A2）**：
   - 新版代码删除了 `ExpireAsync`，桌面入口又通过 `AndroidRunTask` 排除安卓任务，所以发布后**没有任何路径**能收尾残留的 `android_browser` 任务；手写 SQL 很难等价于 `AndroidWebNodeStore.Terminal`（任务终态、检查置失败、分析入队、运行状态重算）。
   - 因此必须在发布前，由仍在运行的旧版 Worker 的 `ExpireAsync` 收尾：停宿主机进程、关验证题、停手动建单后，最多约 45 分钟（排队余量 30 分钟 + 执行上限 15 分钟）全部进入终态；
   - 然后在目标库只读确认为空：`SELECT status, COUNT(*) FROM collector_tasks WHERE channel='consumer_web' AND required_web_executor='android_browser' AND status IN ('pending','leased','collecting','retryable_failed') GROUP BY status;`
   - 对 071 创建的内部验证租户（`CollectorVerificationDefinition.TenantId`）保持原样，不删行。

---

## 5. 建议实施顺序与发布步骤

### 开发实施顺序（4 个原子波次，便于审查和回滚）
1. **波次 1（后端 Worker + App 解耦）**：删除 `AndroidWebVerificationWorker`、清理 `AppDeadlineWorker`、`AppCollectorPoolStore.Lease.cs`、`AppAlertQuery.cs`。
2. **波次 2（后端 API & Store 彻底清理）**：删除全部 26 个 `AndroidWeb*` 文件（含 3 个 Controller），收口 `VisibilityRunsController` / `DomesticCollectorStore` / `CollectorRuntimeSettingsController`，清理和修复测试，跑通 `dotnet build` 与定向测试。
3. **波次 3（采集端清理）**：删除 `collector/apps/collector/src/android-web/`、入口、脚本与性能测试，跑通 `collector` 构建与 `app-channel` 定向测试。
4. **波次 4（前端清理 & 文档同步）**：清理 `Jogeoai.web` 页面与类型，同步 `README.md`、`AGENTS.md` 与归档标注。

### 生产/本机发布顺序（确保原生 App 渠道零中断）
1. **停宿主机网页采集进程**：先停 `aimer-office` 等宿主机的 `android-web` 进程与计划任务（原生 App 节点继续正常运行）。
2. **旧版 Worker 排空**：旧版 Worker 设置 `AndroidWeb:Verification:Enabled=false` 并重启，不再手动发起安卓网页建单；等待最多约 45 分钟，用第 4 节的只读查询确认无在途 `android_browser` 任务。
3. **同时发布新版 API 与 Worker**：下线接口、验证题 Worker、期限扫描、网页告警和 App 领题互锁；核对 `/health/live`、`/health/ready`。
4. **发布新版前端**：刷新设备管理页，确认只剩原生 App 终端与模拟器视图、无 404 报错。
5. **（可选）更新采集端**：由于 `android-web` 进程已停，原生 App 节点可按常规节奏升级。

### 回滚预案
- 因数据库表结构与历史数据全部保留，任何阶段如发现意外回归，直接回滚 API / Worker / 前端构建镜像即可恢复，无需数据库恢复操作。

---

## 6. 验收清单

### 代码与构建验收
- [ ] `dotnet build Jogeoai.slnx` 0 Error、0 新增 Warning；全库搜索 `AndroidWeb` / `android-web` / `android_browser` 仅剩历史只读兼容注释/解析与归档文档。
- [ ] 后端定向测试通过：`AppCollector*`、`AppAlert*`、`AppDeadline*`、`CollectorRuntimeSettings*`、`VisibilityRunPermissionTests`、`SessionAuthorizationEndpointTests`、`AppAnalyticsTests`、`DomesticRecoveryScanSqlTests`、`SchemaProbeCacheSqlTests`。
- [ ] 采集端构建通过，`app-channel` 定向单测全部通过。
- [ ] 前端重新生成 OpenAPI 类型后构建通过，设备管理页单测通过。

### 运行态验收
- [ ] 启动 API + Worker：日志中不再出现 `Android web verification pass` 或 `Android browser deadline pass`；Worker 30 秒空转不再扫描任何网页表。
- [ ] 调用原 `/internal/collector/android-web/*`、`/api/v1/admin/web-collection/*`、`/api/v1/sites/{siteId}/web-collection/*` 返回 `404`。
- [ ] 原生 App 渠道端到端正常：终端心跳上报、模拟器在线展示、App 领题（无网页锁阻挡）、发题入库、App 告警与每日汇报均正常。
- [ ] 后台设备管理页：无「网页采集」页签、无网页探测间隔配置、无控制台 404/500 报错。
- [ ] 历史数据验证：打开之前已采过的历史回答详情与全渠道统计报表，展示正常且不混入历史验证题数据。

---

## 7. 风险与缓解

| 风险 | 说明 | 缓解措施 |
| --- | --- | --- |
| 删掉设备行锁导致同设备并发领题 | `LockDevice` 名义上属于安卓网页，实际串行化同一模拟器上所有 App 绑定的领题 | 行锁内联到 `AppCollectorPoolStore.Lease.cs` 保留（审计 A1） |
| 发布后残留安卓任务无人收尾 | 新代码既无 `ExpireAsync`，桌面入口又排除安卓任务 | 发布前用旧版 Worker 排空并只读确认（审计 A2） |
| 删错历史验证租户过滤导致统计污染 | 071 曾用专用验证租户跑过自动验证题，若误删过滤条件，旧验证题会进入全渠道报表或文章监控 | `CollectorVerificationDefinition.TenantId` 常量及 3 处过滤（`AnalysisEnqueue`、`AnalyticsHistoryStore`、`ArticleLinkMonitoringStore`）显式列入保护白名单，并在验收项中核对 |
| 前端尚未发版时旧页面调已删接口报错 | 若先发新版 API 后发前端，打开旧前端的「网页采集」页签会报 404 | 前端与后端同步发布（或先发移除页签的新前端，再发新版 API），且设备管理默认页签落在「终端与模拟器」 |
| `PUT collector-runtime-settings` 参数兼容 | 若旧前端仍传 `webProbeIntervalSeconds` 而新版 API 拒收未知字段，会导致无法保存心跳间隔 | 后端 `CollectorRuntimeSettingsController` 保持 `webProbeIntervalSeconds` 可选兼容，不破坏旧请求 |
| 宿主机残留 `android-web` 进程继续刷 404 触发限流 | 进程未停会按心跳间隔持续请求 `/internal/collector/android-web/*` 返回 404，消耗同 IP 限流配额 | 发布顺序第一步强制先停宿主机进程与计划任务 |

---

## 8. 开工前最后确认 2 个细节（2026-12-11 已确认：Q1、Q2 均选 A）

| 编号 | 待确认问题 | 选项 | 推荐 |
| --- | --- | --- | --- |
| **Q1** | 旧版桌面网页采集接口（`/internal/collector/*`、`CollectorController`、`CollectorPoolAdminController`、`collector/apps/collector/src/pool.ts`）是否本次不动？ | A. 本次不动，只彻底删除 App 体系里的安卓网页采集（`android-web`）；B. 连旧版桌面采集接口也一起删除 | **推荐 A**（控制变更面，聚焦彻底解耦 App 渠道） |
| **Q2** | 后端 `collector-runtime-settings` 接口里的 `webProbeIntervalSeconds` 字段如何处理？ | A. 后端保留可选字段默认透传（兼容 068 表与平滑发布），仅在前端隐藏、不再用于任何逻辑；B. 前后端同步彻底移除该字段 | **推荐 A**（兼容平滑、不改 068 表，零发布竞态风险） |
