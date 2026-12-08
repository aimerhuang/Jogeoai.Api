# W0 复跑与验收记录

从 `collector/` 运行以下命令，使用已安装的仓库依赖。验收使用本地合成界面、虚拟设备以及既有导出。

## FR-M1 豆包调用预算

```powershell
node --import tsx tests/perf/bench-app-budget.ts
```

连续运行两次的三行 JSON 逐行相同。每次另建 1 次会话。基准同时输出各类 WebDriver 命令明细。

| 必需链接 | DeviceDriver 调用 | WebDriver 命令 | 固定等待累计 | 来源标题属性读取 |
| -------: | ----------------: | -------------: | -----------: | ---------------: |
|        0 |               112 |            168 |    18,000 ms |                0 |
|       10 |               596 |          1,176 |    53,300 ms |              250 |
|       28 |             1,448 |          2,946 |   121,100 ms |              700 |

## FR-M2 本地计时

Android Web 的合成页面测试覆盖正常提交、提交重试、旧日志恢复和终止。检查本地每个阶段的顺序、上传字段以及接收回执后的归档。App 的合成测试覆盖试跑派发、领题、发送前中止、回答超时、来源失败和恢复。

```powershell
node node_modules/vitest/vitest.mjs run apps/collector/src/android-web/node.test.ts apps/collector/src/android-web/probe.test.ts apps/collector/src/android-web/receipt.test.ts
node node_modules/vitest/vitest.mjs run apps/collector/src/app-channel/scheduler.test.ts
node node_modules/vitest/vitest.mjs run apps/collector/src/app-channel/adapter.test.ts apps/collector/src/app-channel/node.test.ts apps/collector/src/app-channel/evidence.test.ts -t 'records only the reached milestones|preserves observed timing milestones|aborts the attempt in flight|submits the same result whether|has exactly the designed fields|stores each time in UTC|recovers an older .* outbox missing a link'
```

Android Web 62 项、App 调度 25 项、App 计时和投递 13 项通过。Windows 下另有一项既有的 App 适配器实盘用例因 POSIX 私有目录权限检查返回 `evidence_unavailable`。本机没有 WSL，已使用真实适配器、合成存储和相同记录 schema 验证计时。

实盘用例可单独复核：

```powershell
node node_modules/vitest/vitest.mjs run apps/collector/src/app-channel/adapter.test.ts -t 'asks in a new conversation and records answer, sources, evidence and metadata'
```

## FR-M3 历史报告

已读取本机 7 份 Android Web 审计导出，并检查 3 个既有 spool。去重结果为 9 次尝试，9 次有服务端开始和结束，5 次有意图，4 次有确认发题。各平台的中位数和 P90 已回填[总 PRD 第 6 节](../2026-12-08-collector-throughput-prd.md#6-基线与目标)。本机未找到 App 题目记录，3 个 spool 均无新版计时文件。

这次历史快照可用 PowerShell 复跑。命令只输出聚合结果。

```powershell
$roots = Get-ChildItem D:/Project/.jogeoai-runtime -Directory -Filter 'android-web-*-intake*'
$inputs = foreach ($file in ($roots | Get-ChildItem -Recurse -File -Filter results.json)) {
  '--web-export'
  $file.FullName
}
$inputs += foreach ($spool in ($roots | Get-ChildItem -Directory -Filter spool)) {
  '--web'
  $spool.FullName
}
node --import tsx tests/perf/history.ts @inputs
```

后续可重复提供 `--app <App 证据根>`、`--web <Web spool>`、`--web-export <历史导出.json>`。App 质量指标同时输出必需行数、可入库 URL 数、来源列表读取不全的题数，以及 `citation_incomplete` 失败题数和有记录的总尝试数。分母未知时保留空值。每平台各段积累至少 20 条有效常规记录后复算。

```powershell
node node_modules/vitest/vitest.mjs run tests/perf/history.test.ts
```

3 项聚合测试通过，覆盖旧记录、缺失端点、同租约重复导出、时钟倒序和 20 条有效样本门槛。

## FR-M4 Android Web 空闲成本

```powershell
node node_modules/vitest/vitest.mjs run tests/perf/android-web-idle.test.ts
```

两种模式均通过。以下为一台虚机首分钟的合成结果。

| 绑定模式 | API 请求 | adb 子进程 | ldconsole 子进程 | CDP 建立 / 关闭 | 端口转发建立 / 移除 | 前台锁                 |
| -------- | -------: | ---------: | ---------------: | --------------: | ------------------: | ---------------------- |
| 静态配置 |       48 |        192 |               24 |         24 / 24 |             24 / 24 | 24 次，共 32.4 秒，54% |
| 动态同步 |       49 |        192 |               24 |         24 / 24 |             24 / 24 | 24 次，共 32.4 秒，54% |

两种模式均发出 24 次探测和 24 次空领题；动态模式另有 1 次节点级绑定同步。绝对占用比例依赖[合成延迟设定](design.md#历史统计与空闲测量)。

105 项定向测试通过。另已通过 `node node_modules/typescript/bin/tsc --noEmit`、变更 TypeScript 文件的 ESLint 和 `node scripts/check-secrets.mjs`。Prettier 整文件检查仅在基线已存在格式差异的 `app-channel/adapter.ts` 和 `adapter.test.ts` 上仍有提示。
