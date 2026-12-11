# 《下线并移除安卓网页采集》PRD 审计意见

> 审计对象：[remove-android-web-collection-prd.md](remove-android-web-collection-prd.md)（2026-12-11 草案）。
> 审计日期：2026-12-11；依据 `main@eb2455f` 加当前工作区未提交改动逐项核对源码。

## 结论

方向和范围没有问题：保留 066/067/070/071 表与历史数据、保留验证租户过滤、旧桌面采集不动（Q1-A）、`webProbeIntervalSeconds` 兼容保留（Q2-A），都可以照做。但有 5 处必须先修正再开工，其中 2 处照原文执行会造成线上回归（A1、A2），另有若干清单遗漏和数量错误。修正后可开工。

## A. 必须修正

**A1. App 领题的设备行锁不能删。** PRD 3.3-B-3 要求删掉 `AppCollectorPoolStore.Lease.cs` 中对 `AndroidWebNodeStore.Installed / LockDevice / BrowserBusySeconds` 的调用。其中 `LockDevice` 实际是 `SELECT … FROM collector_app_devices … FOR UPDATE`，它同时串行化同一台模拟器上不同 App 绑定的领题；紧随其后的「同设备一次一单」检查（步骤 4）是无锁读。整段删掉会让同设备两条绑定并发领题时都通过检查。修正：把设备行锁内联到 `AppCollectorPoolStore.Lease.cs`，前提从「067 已安装」改为「053 已安装」（设备表由 053 建立，067 对它有外键），只删 `BrowserBusySeconds`。

**A2. 在途任务的处置在新代码里无法完成。** 删掉 `ExpireAsync` 之后，新代码没有任何路径会收尾 `android_browser` 任务：桌面端的领题、心跳、失败上报、租约回收共 7 处都用 `NOT {AndroidRunTask}` 排除它们。PRD 第 4 节建议「等其自然过期或批量标记为已取消」，但前者依赖的正是要删的 `ExpireAsync`；后者如果手写 SQL，要同时完成任务终态、检查置失败、分析入队和运行状态重算（`AndroidWebNodeStore.Terminal`），很难做得等价。修正：发布前用旧版 Worker 排空。具体顺序见下方「修正后的发布顺序」。

**A3. `AndroidRunTask` 排除条件必须保留。** PRD 3.3-B-7 写「清理 `DomesticCollectorStore.cs` 的 `android_browser` 分支」，没有区分写路径和排除条件。`DomesticCollectorStore.AndroidRunTask` 及其 7 处引用（`DomesticCollectorStore`、`CollectorSessionDispatch`、`CollectorSessionPoolStore`）必须保留，否则历史安卓任务一旦有残留就会被桌面采集器领走。应把它写进「明确保留」。

**A4. 建单接口要保留 `requiredWebExecutor` 字段并拒收。** PRD 给了「返回 400」或「直接移除」两个选项。如果从请求 DTO 中删掉这个字段，旧前端发来的安卓建单会被当作未知字段忽略，静默变成一张桌面网页采集单。必须定为保留字段，并对任何非空值返回 `400 INVALID_WEB_EXECUTOR`。

**A5. 历史运行详情的读路径漏列。** `DomesticCollectorStore.GetChecksAsync` 对历史安卓运行调用 `AndroidWebRouting.Load` 计算排队等待原因，`AndroidWebRouting.cs` 删除后这里会编译失败。修正：保留历史安卓运行的只读投影（`webEvidence`、尝试表的发送状态等）和 `CountAndroidAnalyzedAsync` 分析计数，只去掉等待原因（排空后不会再有排队中的安卓任务）。

## B. 清单遗漏与数量错误

- 数量：Infrastructure 标题写 13 个，列出和实际都是 17 个；波次 2 写「23 个」，实际是 26 个；采集端 `android-web/` 目录是 24 个 `.ts`，不是 21 个。
- `ReportedWebProbeSeconds` 定义在 `AppAdminModels.cs`，不在 `AppCollectorPoolModels.cs`。
- `CollectorSessionDispatch.cs` 被归到「建单清理」，实际要删的是桌面账号派发里对 `collector_android_web_attempts` 的占用检查（安卓尝试不再产生后恒为空）。
- `DomesticCollectorStore` 的结果写入、`UpdateRunStatusAsync`、`ValidateResultCommand` 里各有一个安卓分支参数，应一并收为桌面单一路径。
- `CollectorRuntimeSettings` 中 `WebFreshness`、`AndroidWebFreshness`、`WebDeviceFreshnessSeconds`、`WebProbeFreshnessSeconds`、`WebFreshnessFloorSeconds` 只被安卓网页使用，应删；`WebProbeIntervalSeconds` 及其取值范围按 Q2-A 保留。
- `AppDailyReportModels` 除了属性，还有汇报文案和 Markdown 段落两处要删。
- 采集端漏列：`tests/perf/startup.mjs` 引用了 `android-web-serve` 入口；`collector/.gitattributes` 中有 `jogeo-foreground-lock` 一行；`collector/README.md` 与 `docs/runbooks/app-channel-node.md` 第 150–152 行描述了网页节点；`concurrent-reads.ts` 中的 `choosePageReads` 在删掉 `bench-page-reads.ts` 后无人使用（`together` 仍被桌面 `consumer-web` 使用，保留）。
- `runtime-intervals.ts` 的 `webProbeIntervalSeconds` 由 App 节点照常上报、后端忽略，按 Q2-A 保留不动。
- `tests/perf/history.ts` 读取历史安卓证据做性能对比，属于历史只读，保留。

## C. 执行前提

- 工作区有未提交改动：`android-web/` 下 13 个已修改、2 个未跟踪文件（`foreground-lock*`），以及 `app-channel/`、`adapters/qingyan*`、运行手册等其他改动。删除 `android-web/` 会连同其中未提交的改动一起删掉，这批代码本来就要删，可以接受；其他未提交改动不触碰，也不混入本次变更。
- 前端仓库 `Jogeoai.web` 不在本次会话可访问的目录中，前端波次需要另行挂载或单独执行。
- 沙箱可以编译 .NET 和跑采集端单测；依赖隔离 MySQL 的 SQL 测试跑不了，需在本机补跑。

## 修正后的发布顺序

1. 停掉所有宿主机的 `collector:android-web:serve` 进程与计划任务。
2. 旧版 Worker 设置 `AndroidWeb:Verification:Enabled=false` 后重启，停止自动发验证题；同时不再手动发起安卓网页建单。
3. 等旧版 Worker 的 `ExpireAsync` 收尾剩余任务（排队截止余量默认 30 分钟，执行上限 15 分钟，最多约 45 分钟）。
4. 只读确认没有在途任务：

   ```sql
   SELECT status, COUNT(*) FROM collector_tasks
   WHERE channel = 'consumer_web' AND required_web_executor = 'android_browser'
     AND status IN ('pending', 'leased', 'collecting', 'retryable_failed')
   GROUP BY status;
   ```

5. 结果为空后，同时发布新版 API 与 Worker，再发布前端。原生 App 节点不受影响，可按常规节奏升级。
