# 第一性原理系统架构重塑与极限提速方案

- 日期：2026-12-08
- 状态：提案（仅探索与方案设计，未修改代码）
- 约束前提：不增加硬件/账号/设备资源；不牺牲任何功能、正确性、稳定性、可维护性与数据安全性；严守 [AGENTS.md](../../AGENTS.md) 与各 runbook 的合规红线（绝不绕过登录/验证码/设备校验，绝不增加 stealth/指纹伪装/拟人输入，不批量获取账号）。

---

## 1. 执行摘要与第一性原理裁决

应用 **利特尔法则（$X = L / W$）** 与 **阿姆达尔定律**，本系统的端到端性能由两类性质完全不同的边界共同决定：

1. **外部物理与合规墙（$T_{\text{ext}}, R_{\text{ext}}$）**：
   - 消费级 AI 平台的云端 LLM 推理生成时间（真机实测 13–56 秒/题，短答移动网页约 4.6 秒）。
   - 外部平台针对单账号/单出口 IP 的风控频率上限，以及不可突破的合规边界。
2. **内部软件、协议、调度与资源自耗（$T_{\text{sw}} + T_{\text{idle}} + \text{RAM/CPU 浪费}$）**：
   - 基于源码审查与本机实测，**当前系统将 60%–96% 的墙钟时间与宿主机内存消耗在内部自耗上**，实际只发挥了现有硬件与合法账号理论极限的 **3%–20%**。

因此，必须诚实拆解“100 倍提升”在不同子系统的真实物理极限：

| 维度                                              | 当前实测基线                                                                                          | 同资源/同合规理论极限                                                                          | 可实现倍率                                         | 能否达 100×                            |
| ------------------------------------------------- | ----------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------- | -------------------------------------------------- | -------------------------------------- |
| **控制面 + DB + 排期 + Mock 管道**                | Mock 采集 **94.5 tasks/s**（2 ms RTT）；排期 300 题 = 301 次串行 SQL；30 引用入库 = 37 次串行 SQL     | 批量 SQL + Prepared Statement + 批并发 + 去阻塞首心跳 + 健康路径免盘直传 → **>10,000 tasks/s** | **100×–150×**                                      | **可达**                               |
| **Android Web 空闲探测与 DOM 读页**               | 空闲 7 绑定轮询 **18 s/圈**，每次建/拆 ADB forward + CDP + 8 子进程；读页 15–70 次 CDP RTT            | 资格先行 + 持久 ADB/CDP 长连接 + 单次 `page.evaluate` 原子读页（1 次 CDP RTT）                 | 空闲开销降 **30×–100×**；读页快 **10×–30×**        | 内部开销 **可达**                      |
| **Desktop Web 单机密度与来源提取**                | 1 账号 = 1 `tsx` + 1 独立 Chromium（~500 MB），96% 时间空转；清言 30 引用开 30 真弹窗 + $O(N^2)$ 重读 | 单 built 进程 + Chromium 多 Profile / 空闲休眠 + 单次 `evaluate` + 弹窗拦截                    | 同内存密度 **5×–10×**；DOM/引用读 **10×–50×**      | 局部 **近 50×**                        |
| **Android App 单题采集（以豆包 28–69 引用为例）** | 28 引用 **220–420 s**（69 引用 5–10 分钟），其中 LLM 仅 **15–33 s**，其余全为 UI 自动化自耗           | 持久会话 + 消灭 `1+5k` 属性 N+1 + 事件驱动去盲等 + 去 Appium 轻量守护 + 跨平台流水线重叠       | 单通道 **5×–12×**；叠加流水线 **10×–30×**          | 受限于 LLM 与单前台，极限 **~15×–30×** |
| **同资源整体有效业务吞吐（含渠道分工重构）**      | 慢速 App 逐条点开链路占用大量设备时长；账号池 600 s 间隔叠加 30 s 轮询底线                            | 若业务允许 **Web/Mobile Web 承接全量 + App 聚焦差异抽样**，叠加全部技术改造                    | **20×–80×**（取决于 App/Web 配比与平台真实风控墙） | 逼近外部风控墙                         |

**核心结论**：在不增加资源与账号、严守合规的前提下，单账号真实外网 QPS 不可能突破外部平台风控墙 100 倍；但**内部软件与控制面管道可真实做到 100×+ 提升**，且通过消灭 80%–93% 的自动化自耗、提升单机账号密度 5×–10×、并重构“串行死等”和“App 逐条点开”的作业形态，可将**真实有效采集速度推至硬件与账号风控的物理极限**，同时将代码量瘦身约 35%–45%，实现“代码能力”的跃升。

---

## 2. 真实代码与运行数据证据

以下全部数据来自本仓库源码分析、仓库已归档的真机实测记录，以及本机在只读/合成环境下运行的微基准与插桩测量（未访问任何真实账号或外部平台）。

### 2.1 代码库规模与结构性膨胀

- 全仓 TypeScript 规模：**86 个生产文件（24,546 行）+ 59 个测试文件（24,713 行）**。
- 单体超大文件集中度极高：
  - [apps/collector/src/app-channel/adapter.ts](../../apps/collector/src/app-channel/adapter.ts)：**2,883 行**（占全仓生产代码 11.7%），对应测试 [adapter.test.ts](../../apps/collector/src/app-channel/adapter.test.ts) 高达 **5,438 行**（占全仓测试代码 22.0%）。
  - [packages/database/src/session-profiles.ts](../../packages/database/src/session-profiles.ts)：**1,411 行**。
  - [apps/collector/src/app-channel/node.ts](../../apps/collector/src/app-channel/node.ts)：**1,206 行**。
  - [packages/database/src/index.ts](../../packages/database/src/index.ts)：**967 行**。
  - [apps/collector/src/app-channel/evidence.ts](../../apps/collector/src/app-channel/evidence.ts)：**952 行**。
  - [apps/collector/src/android-web/node.ts](../../apps/collector/src/android-web/node.ts)：**663 行**；[answer-markdown.ts](../../apps/collector/src/adapters/answer-markdown.ts)：**661 行**；[consumer-web.ts](../../apps/collector/src/adapters/consumer-web.ts)：**631 行**。
- 零收益依赖与死代码抽象：
  - [packages/database/src/schema.ts](../../packages/database/src/schema.ts)（497 行）与 `drizzle-orm@0.45.2` 在全仓**零查询调用**，仅在 [packages/database/src/index.ts](../../packages/database/src/index.ts) 第 35 行被 `export *`，实际查询 100% 为手写原始 SQL，却要求每次迁移人工维护双份 schema。
  - [apps/api/src/main.ts](../../apps/api/src/main.ts)（193 行）仅有 7 个薄路由（1 GET + 6 POST，逻辑均为鉴权 → Zod 解析 → 1 次 DB 调用），却引入 `@nestjs/common`、`@nestjs/core`、`@nestjs/platform-fastify`、`reflect-metadata`、`rxjs`。
  - [infra/docker/app.Dockerfile](../../infra/docker/app.Dockerfile) 第 17 行将构建阶段完整的 `/app/node_modules`（包含 `playwright`、`appium`、`webdriverio`、`vitest`、`typescript`、`eslint` 等全部开发/桌面依赖）直接拷贝进生产 API/Worker/Mock 镜像。

### 2.2 仓库真机实测参考数据

- **各平台 App 端 LLM 生成耗时**（[driver-spike.md](../../.trellis/tasks/11-15-local-emulator-app-collection/research/driver-spike.md) §18–§21）：
  - DeepSeek：13–16 s；千问：14–25 s；豆包：13–50 s（移动网页短答 4.6 s，见 [readiness.md](../../.trellis/tasks/12-04-android-mobile-web-feasibility/research/readiness.md)）；腾讯元宝：18–40 s；Kimi：33–56 s。
- **豆包 App 逐条点开来源提取链接耗时**（[doubao-source-open-spike.md](../../.trellis/tasks/archive/2026-11/11-24-doubao-app-citation-urls/research/doubao-source-open-spike.md) §33–§42）：
  - 单条来源成功耗时 **4–7 s**（点来源开网页 0.55–0.65 s + 分享/等面板停稳/复制/读剪贴板 2.1–3.1 s + 返回面板 0.9–3.1 s）。
  - 28 条来源约 **2–3 分钟**，69 条来源约 **5–8 分钟**（不含滚动与重试）。
- **Android Web 空闲探测实测**（[android-web-node.md](../../docs/runbooks/android-web-node.md)）：
  - 每个空闲绑定探测约 **1.5 s + 1 s 等待**；7 绑定轮一圈约 **18 s**，单虚机每分钟发 **48 次 API 请求**，且持续抢占与原生 App 节点共享的前台锁。

### 2.3 本机实测微基准与调用链插桩数据

#### (A) `AppAdapter.collect` 精确 RPC / 子进程 / 睡眠插桩（固定 15 s 生成耗时、每屏 5 条来源）

| 场景                       |      `adb` 子进程 | `DeviceDriver` 调用数 | 折合 UiAutomator2 串行 RPC | XML 导出次数（实际解析次数） | 剪贴板读取（触发 Android IME 切换） | 滑动次数 | 纯 `sleep` + 滑动硬等待 |
| -------------------------- | ----------------: | --------------------: | -------------------------: | ---------------------------: | ----------------------------------: | -------: | ----------------------: |
| 豆包 10 引用（无 `links`） | 9（+node 3 = 12） |                   125 |                        195 |                     11（22） |                                   0 |        4 |                  22.4 s |
| 豆包 10 引用（含 `links`） | 9（+node 3 = 12） |                   597 |                  **1,176** |                     40（80） |                              **21** |        8 |              **53.3 s** |
| 豆包 28 引用（含 `links`） | 9（+node 3 = 12） |             **1,449** |                  **2,946** |               **100（200）** |                              **57** |       26 |             **121.1 s** |

关键放大器（源码铁证）：

1. **`1 + 5k` 属性 N+1 风暴**：[appium-driver.ts](../../apps/collector/src/app-channel/appium-driver.ts) 第 198–235 行，每次 `find()` 先发 1 次 `findElements`，随后对每个匹配元素**串行发 5 次 `getElementAttribute`**。而 [adapter.ts](../../apps/collector/src/app-channel/adapter.ts) 第 1615–1634 行 `linkRow()` 刚解析完 XML 拿到卡片精确 `bounds`，立刻又调用 `driver.find({ className, clickable: true })` 拉全屏可点元素 × 5 属性。
2. **每题建/拆整个 Appium Session + 双重 `activateApp` + 12 次 `adb`**：[node.ts](../../apps/collector/src/app-channel/node.ts) 第 1058 行 `onlineDevices()` 后紧接 [adapter.ts](../../apps/collector/src/app-channel/adapter.ts) 第 2155–2164 行 `inspectAll()` + `installedAppVersion()`；每题新建 UiAutomator2 会话（5–15 s），题尾 [screen.leave()](../../apps/collector/src/app-channel/adapter.ts) 第 2085 行直接 `deleteSession()` 销毁；[adapter.ts](../../apps/collector/src/app-channel/adapter.ts) 第 2240 行 `warmUp()` 后第 2484 行 `open()` 完整重复激活一次。
3. **盲等叠加**：[backOutOf](../../apps/collector/src/app-channel/adapter.ts) 第 1914 行每次按返回键强制盲睡 **`PANEL_BACK_WAIT_MS = 2,000 ms`**（28 条 = 56 s）；[snapshotAtRest](../../apps/collector/src/app-channel/adapter.ts) 第 1872 行每次强制 2 次整树导出 + 500 ms 盲睡；[copyBaseline](../../apps/collector/src/app-channel/adapter.ts) 第 1341 行每条复制前多读一次剪贴板导致 IME 切换翻倍；[AppiumDriver.hierarchy()](../../apps/collector/src/app-channel/appium-driver.ts) 第 329 行与 [Screen.snapshot()](../../apps/collector/src/app-channel/adapter.ts) 第 566 行对同一 XML 重复解析两次。

#### (B) 本机微基准汇总

| 测试项                                                                        | 实测结果                                                                                                                            | 根因源码                                                                                                                                                              |
| ----------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Mock `runCollector`（50 题，capacity=5，0 ms RTT）                            | **273.4 ms**（5.47 ms/题，**182.9 tasks/s**），111 次 HTTP（含 50 次阻塞首心跳）+ 50 次 `fsync`                                     | [heartbeat.ts](../../apps/collector/src/heartbeat.ts) L57-72、[runner.ts](../../apps/collector/src/runner.ts) L196、[spool.ts](../../apps/collector/src/spool.ts) L48 |
| Mock `runCollector`（50 题，capacity=5，2 ms RTT）                            | **529.1 ms**（10.58 ms/题，**94.5 tasks/s**），111 次 HTTP                                                                          | 同上（严格串行处理租约批 + 强制首心跳）                                                                                                                               |
| 单次磁盘 `fsync`（`spoolSubmission` / `writeJsonAtomic`）                     | **5.11 ms** / **5.14 ms**                                                                                                           | [spool.ts](../../apps/collector/src/spool.ts) L48、[evidence.ts](../../apps/collector/src/app-channel/evidence.ts) L589                                               |
| 进程启动与常驻内存（[tests/perf/startup.mjs](../../tests/perf/startup.mjs)）  | `android-web-serve (tsx)` **441 ms / 154.5 MB RSS**；`main (tsx)` **163 ms / 58.6 MB RSS**（Linux 实测 tsx 197 MB vs built 138 MB） | [pool.ts](../../apps/collector/src/pool.ts) L360、`package.json` 生产跑 `tsx`                                                                                         |
| `parseHierarchy` + 4 `findNodes` + `layoutSignature`（304 节点 / 138 KB XML） | **1.511 ms/次**（其中 `parseHierarchy` 占 1.326 ms）                                                                                | [hierarchy.ts](../../apps/collector/src/app-channel/hierarchy.ts) L58-103（正则 `matchAll` 逐标签/逐属性解析，且被重复调用两次）                                      |
| `RateGate.decide`（12 绑定单次调度 tick）                                     | 100 条账本 **0.188 ms** → 1,000 条 **1.409 ms** → 10,000 条 **13.788 ms**（$O(L)$ 线性恶化）                                        | [rate-gate.ts](../../apps/collector/src/app-channel/rate-gate.ts) L124-138（每 tick 两次全扫账本 + 逐条计算上海日期）                                                 |
| `footnoteCenters`（1080×2400，10 个可点文本视图）                             | **29.66 ms** + **26 MB** `Uint8Array` 分配（且每点 1 个角标重截屏解码一次 PNG）                                                     | [footnotes.ts](../../apps/collector/src/app-channel/footnotes.ts) L16（每个视图分配全屏 `Uint8Array`）                                                                |
| `answerToMarkdown`（20 段落 / 3,029 字）                                      | **0.509 ms**，但存在逐字符对象分配 + `tokens.splice()` 导致的 $O(N^2)$ 最坏复杂度                                                   | [answer-markdown.ts](../../apps/collector/src/adapters/answer-markdown.ts) L190-388                                                                                   |

#### (C) 数据库与桌面 Web 瓶颈清单

- **PostgreSQL 逐行串行 SQL 与锁放大**：
  - [packages/database/src/index.ts](../../packages/database/src/index.ts) L130：`prepare: false` 禁用所有查询计划缓存。
  - `generateDailyTasks`（L420-453）：$1 + N$ 次串行 `INSERT`（300 题 = 301 次往返；50 项目 = 15,000 次往返）。
  - `submitTaskResult`（L603-724）：持有任务 `FOR UPDATE` 行锁期间发 $7 + K$ 次串行 SQL（$K \le 100$ 条引用 → 最多 **107 次往返**）。
  - `leaseTasks` 账号池路径（[session-profiles.ts](../../packages/database/src/session-profiles.ts) L322-544）：持有 `platform_dispatch_states` `FOR UPDATE` 平台全局锁期间发 **9–11 次串行 SQL**，含 `collection_attempts JOIN collection_tasks` 关联子查询；且 `ELIGIBILITY_RETRY_MIN_SECONDS = 30`（L214）强行制造最高 29 秒的调度死区。
  - `persistDailyBrandMetricRollup`（[index.ts](../../packages/database/src/index.ts) L753-926）：串行写 observations/memberships/corrections/sov，且重复计算两次 `deriveBrandGeoMetricInputs`（[index.ts](../../packages/database/src/index.ts) L757 与 [domain/index.ts](../../packages/domain/src/index.ts) L319）。
- **Desktop Web 与账号池瓶颈**：
  - [pool.ts](../../apps/collector/src/pool.ts) L360：每账号独立 `tsx` 子进程 + 独立完整 Chromium（~400–600 MB），在 `min_interval_seconds = 600 s` 下 96% 时间空转烧内存。
  - [consumer-web.ts](../../apps/collector/src/adapters/consumer-web.ts) L471-538：流式生成期间每 500 ms 读全量可见引用 `href`（30 引用 × 60 轮 = 3,600+ 次无效 CDP 调用）；完成后再死等 `stableMs = 2,000 ms`。
  - [qingyan.ts](../../apps/collector/src/adapters/qingyan.ts) L134-248：每点 1 张来源卡都全量重读所有卡片 `innerText`（$O(N^2)$）并串行开关 $N$ 个完整真实标签页。
  - [runner.ts](../../apps/collector/src/runner.ts) L264-276：控制面已限速的常驻模式下，仍额外死睡 `COLLECTOR_MIN_REQUEST_INTERVAL_MS`（默认 15 s）。

---

## 3. 从第一性原理质疑现有架构：“哪些工作本身就不该存在？”

```mermaid
flowchart LR
  subgraph Current["现状：串行死等 + 多跳代理 + 三套重复内核"]
    A1["1账号 = 1 tsx + 1 Chromium\n96% 时间空转"] --> A2["30-120s 轮询 / 先开CDP再问API"]
    A2 --> A3["发题后原地死等 LLM 15-50s"]
    A3 --> A4["App: 1449次Driver / 2946次RPC\n逐条点开+切输入法+盲等2s"]
    A4 --> A5["DB: 7+K次串行SQL + prepare:false"]
  end

  subgraph Target["目标：统一内核 + 批/事件驱动 + 跨平台流水线"]
    B1["单 built 进程 + Chromium 多Profile/休眠\n内存密度 5-10x"] --> B2["服务端 Push/Long-Poll + 资格先行\n零空闲设备占用"]
    B2 --> B3["7平台多标签/多App流水线重叠\nLLM云端并行生成 5-7x"]
    B3 --> B4["单次 evaluate 读页 / 端侧轻量守护\n事件推送消灭盲等"]
    B4 --> B5["单CTE批量SQL + prepare:true\n控制面/Mock >100x"]
  end
```

七项根本性质疑：

1. **质疑 Appium + WebdriverIO 4 跳链路与每题建/拆会话**：Appium 面向隔离式 E2E 测试，不适配高频常驻采集。短期通过会话复用 + 单快照坐标操作消灭 90% RPC；终局应以**极简端侧 Instrumentation/Accessibility 本地 Socket 守护**替代 Appium，支持单次组合断言与 `AccessibilityEvent` 推送。
2. **质疑“所有任务都在 App 端逐条点开 28–69 篇网页并切输入法读剪贴板”**：Web / Mobile Web 端可在 **< 300 ms** 内直接从 DOM 拿到全部 28–69 条真实 URL + 标题 + 搜索词 + Markdown 正文，速度是 App 逐条点开的 **20×–50×**。业务上应评估“Web/Mobile Web 承接全量 + App 仅采差异抽样”；必须走 App 时彻底消灭盲睡、重复剪贴板读取与 `1+5k` 属性查询。
3. **质疑“发题后独占设备/浏览器原地干等 15–50 秒 LLM 生成”**：点击发送并确认用户气泡上屏（~1 s）后，推理全部发生在平台云端。同一浏览器/设备内的 6–7 个不同平台彼此独立，**发完平台 A 立即切平台 B 发题，待生成完毕再轮转收割**，可在**完全不触碰任何单平台/单账号限速**的前提下将单设备吞吐提升 **5×–7×**。
4. **质疑“1 账号 = 1 `tsx` 子进程 + 1 独立 Chromium”**：账号占空比不足 4%，合并为单 built 进程协程调度 + Chromium 原生多 `--profile-directory`（或冷/热休眠池），可在相同内存下承载 **5×–10×** 账号。
5. **质疑“Android Web 空闲期先连浏览器建 CDP 探测、再问 API 有没有题”**：因果完全颠倒。改为先查控制面待采队列/资格，有题时再获取设备锁并复用持久 CDP 连接。
6. **质疑“三套复制粘贴的采集栈 + 2,883 行 God File + 零使用 Drizzle + 7 路由 NestJS + 生产 `tsx`”**：全部属于历史演进残留的纯负资产，统一收敛可同时提升性能与可维护性。
7. **质疑“逐行 SQL + `prepare: false` + 同步阻塞首心跳 + 健康路径强同步 `fsync` + $O(L)$ 全扫历史账本”**：纯实现层低效，改造零功能损失、直接释放控制面与本地管道 **100×** 潜力。

---

## 4. 分阶段架构重构与提速实施方案

### 阶段 P0：不改外部协议的高杠杆速赢改造（预计 1–2 周）

#### P0.1 控制面 PostgreSQL 批量化与查询计划缓存

- **文件**：[packages/database/src/index.ts](../../packages/database/src/index.ts)、[packages/database/src/session-profiles.ts](../../packages/database/src/session-profiles.ts)
- **改造**：
  1. `createDatabase` 开启 `prepare: true`（注意：仅直连 PostgreSQL；若后续前置 PgBouncer transaction pooling 则通过环境变量切换）。
  2. `generateDailyTasks` 改写为**单条集合 SQL**（`INSERT INTO collection_tasks ... SELECT ... FROM matrix_cells CROSS JOIN generate_series(1, mm.samples_per_period) ON CONFLICT (business_key) DO NOTHING RETURNING id`），300–15,000 行从 301–15,001 次往返降至 **1 次**。
  3. `submitTaskResult` 将插入 `result_submissions` → `answer_samples` → `raw_answers` → `unnest($citations)` 批量插 `citations` → 更新 `collection_tasks` → 写 `collection_attempts` 合并为 **1–2 次 SQL 往返**（Writable CTE），大幅缩短 `FOR UPDATE` 行锁持有时间。
  4. `leaseTasks` 批量插入 `collection_attempts`；`persistDailyBrandMetricRollup` 移除 `hashBrandMetricMemberships` 内部重复的 `deriveBrandGeoMetricInputs()`，observations / memberships / sov 全部改为 `unnest()` 批量写。
  5. `evaluateProfileDispatch` 合并关联子查询并引入覆盖索引/轻量统计视图，缩短 `platform_dispatch_states` 的 `FOR UPDATE` 锁时长；将 `ELIGIBILITY_RETRY_MIN_SECONDS` 从 30 s 降至可配的 1–3 s。
- **预期收益**：排期 **30×–150×**；结果入库 DB 耗时降 **15×–40×**；账号池调度死区降 **90%+**。

#### P0.2 采集端热路径：去阻塞首心跳 + 租约批并发 + 分级落盘

- **文件**：[apps/collector/src/heartbeat.ts](../../apps/collector/src/heartbeat.ts)、[apps/collector/src/runner.ts](../../apps/collector/src/runner.ts)、[apps/collector/src/spool.ts](../../apps/collector/src/spool.ts)
- **改造**：
  1. 移除 `withHeartbeat` 在执行 `work()` 前的同步 `await initialRenewal`——新领到的租约本身即带有完整 `leaseExpiresAt`，首次心跳延后至 `COLLECTOR_HEARTBEAT_INTERVAL_MS`（或剩余租约的 1/3）触发。
  2. `runner.ts` 对 `capacity > 1` 的批次采用有界并发（`Promise.all` / 并发信号量）执行 `tasks`，不再串行 `for...of`。
  3. 常驻账号池模式下，去掉客户端冗余的 `COLLECTOR_MIN_REQUEST_INTERVAL_MS` 15 秒额外死睡（限速完全由控制面精确控制）。
  4. `spoolSubmission`：Mock 模式免落盘加密直传；Real 模式引入分级/合并提交或先尝试带短超时的直传（页面与内存保留完整答案直至 API 回执确认，仅当 HTTP 失败/超时/收到停止信号时立即同步 AES-GCM + `fsync` 落盘，零丢失且消除正常路径 5 ms `fsync` + `unlink` 磁盘磨损；若要求强先落盘语义则改为单一预分配 WAL 顺序追加 + 异步清理，避免每次 `mkdir + open + rename + unlink` 4 次元数据操作）。
- **预期收益**：Mock 管道吞吐 **94.5 → >10,000 tasks/s（>100×）**；Real 模式每题减少 1 次 HTTP + 1 次 DB 写事务。

#### P0.3 桌面 Web 与 Android Web 单次 `evaluate` 原子读页引擎

- **文件**：[apps/collector/src/adapters/consumer-web.ts](../../apps/collector/src/adapters/consumer-web.ts)、[apps/collector/src/android-web/page.ts](../../apps/collector/src/android-web/page.ts)、[apps/collector/src/adapters/doubao.ts](../../apps/collector/src/adapters/doubao.ts)、[apps/collector/src/adapters/qwen.ts](../../apps/collector/src/adapters/qwen.ts)、[apps/collector/src/adapters/qingyan.ts](../../apps/collector/src/adapters/qingyan.ts)
- **改造**：
  1. 将 `blockers` + `message` + `answerBody` + `generating` + `completed` 全部合并为**单个页面内 `evaluate()` 原子快照函数**（1 次 CDP RTT 替代 15–70 次），同时天然保证 DOM 状态判定的一致性（不再出现“检查完 A 后 DOM 变化导致 B 不一致”的非原子竞态）。
  2. **流式生成期间完全停止读取引用链接**，仅在检测到 `complete && !generating` 后一次性通过 `evaluate` 批量提取所有引用 URL、标题与搜索词（同时消灭 `doubao.ts`/`qwen.ts`/`android-web/page.ts` 中的串行 `for...of` `isVisible`/`getAttribute`/`innerText` 循环）。
  3. 页面内挂载轻量 `MutationObserver`（结合超时兜底），替代 450–500 ms 盲轮询与 2,000 ms 固定 `stableMs` 等待。
  4. `qingyan.ts`：`verifyPanel` 改单次 `evaluate` 消除 $O(N^2)$；弹窗捕获到目标导航 URL 后立即 `route.abort()` 阻止第三方外站下载整页资源（不触碰清言主域）。
- **预期收益**：每轮读页 CDP 往返降 **15×–70×**；来源提取快 **10×–50×**；`adb forward` 慢链路上收益尤为显著。

#### P0.4 Android Web 节点：资格前置 + 持久 ADB/CDP 长连接

- **文件**：[apps/collector/src/android-web/node.ts](../../apps/collector/src/android-web/node.ts)、[apps/collector/src/android-web/device.ts](../../apps/collector/src/android-web/device.ts)
- **改造**：
  1. 设备元数据（`vbox UUID`、`serial`、`browserVersion`）带 TTL/异常失效缓存，不再每 2.5 秒重跑 `ldconsole` + 3 次 `adb` + `dumpsys package`。
  2. 每台虚机维护**长驻 `adb forward` + CDP `Browser` 连接池**（检测 `browser.isConnected()` 断开时才重连），消灭每轮 `connectOverCDP` / `close` / `adb forward --remove`。
  3. 空闲轮询改为**先轻量询问控制面是否有可执行任务**（或按退避时间窗口低频巡检），仅在确有任务或定时健康探活时获取设备前台锁与访问浏览器。
- **预期收益**：空闲探测开销降 **30×–100×**；ADB 子进程减少 **95%+**；彻底解除对同机原生 App 节点的前台锁争抢。

#### P0.5 Android App 渠道核心止血（保持现有 UiAutomator2 兼容）

- **文件**：[apps/collector/src/app-channel/appium-driver.ts](../../apps/collector/src/app-channel/appium-driver.ts)、[adapter.ts](../../apps/collector/src/app-channel/adapter.ts)、[devices.ts](../../apps/collector/src/app-channel/devices.ts)、[footnotes.ts](../../apps/collector/src/app-channel/footnotes.ts)、[rate-gate.ts](../../apps/collector/src/app-channel/rate-gate.ts)、[approval-guard.ts](../../apps/collector/src/approval-guard.ts)
- **改造**：
  1. **每设备持久化复用 Appium Session**（在 `AppiumDrivers` 层按 `deviceId + serial` 池化，仅在 `invalid session id`/超时/崩溃时重建），单题立省 **5–15 s**。
  2. 删除 `collect()` 先 `warmUp()` 再 `open()` 的重复激活与双重就绪检查。
  3. 合并 `devices.ts` 中 5 条 `adb shell getprop/settings/getconf` 为 **1 条 `adb shell` 组合命令**，并缓存静态设备信息与已装 App 版本（按设备重启/异常失效）。
  4. `AppiumDriver.hierarchy()` 返回缓存好的 `{ xml, root }` 对象，消除每次快照的双重正则 XML 解析；并用状态机扫描器替换 [hierarchy.ts](../../apps/collector/src/app-channel/hierarchy.ts) 的双层正则 `matchAll`（解析提速 4×–6×）。
  5. **消灭 `1 + 5k` 属性 N+1**：对 `assertHealthy`、`linkHealth`、`linkRow`、多条件查找，改为“1 次 `hierarchy()` + 本地树匹配 + 基于稳定 `bounds` 中心点或精准单元素 `tap`”，且在 `AppiumDriver.find` 必须查属性时对同一元素的 5 个属性并发请求或按需仅查筛选所需字段。
  6. **消灭盲等与双倍 IME 切换**：`backOutOf` 改 100 ms 反应式检测面板回归即返回（砍掉 28 × 2 s = 56 s 盲等）；`snapshotAtRest` 缩短检测间隔至 150–200 ms；追踪本地已知 `previousClipboard`，去掉 `copyBaseline` 冗余剪贴板读取（IME 切换减半）。
  7. **算法修复**：`RateGate` 改按 `bindingKey`/`platformCode` 维护递增有序时间戳滑动窗口（$O(1)$ 均摊，10,000 条账本从 13.79 ms 降至 **< 0.01 ms**）；`approval-guard.ts` 内存索引增量读取新行而非每题全量重读 Zod 解析；`footnotes.ts` 将 `visited` 数组缩至 `region` 大小并在同一截图的多个视图间复用（内存分配降 >95%，耗时从 29.7 ms 降至 **< 3 ms**），且同一屏只截一次图并依次点完所有可见角标。
- **预期收益**：豆包 28 引用单题 RPC 从 **~2,946 次降至 < 250 次**；墙钟耗时从 **220–420 s 降至 50–85 s（提速 4×–6×）**。

---

### 阶段 P1：架构大收敛与代码能力跃升（预计 2–3 周）

#### P1.1 收敛三套重复采集器为统一内核 `@aivc/collector-core`

将 Desktop Web、Android Web、Android App 共享的分布式执行骨架下沉为唯一内核：

```mermaid
flowchart TB
  Core["@aivc/collector-core\n统一状态机: Lease → DurableWAL → Heartbeat → Collect → Receipt → Recovery\n统一安全 HTTP 客户端 (2MB 上限/禁重定向/脱敏) · 统一激活 · 统一前景锁"]
  WebEngine["@aivc/web-dom-engine\n共享单次 evaluate 原子读页 · MutationObserver · Markdown 转换"]
  AppEngine["@aivc/app-engine\n拆分 adapter.ts 为 5 个正交模块\nSession · HealthGuard · AnswerReader · SourceReader · LinkExtractor"]

  Core --> D1["Desktop Web Channel\n单进程协程池 + Chromium 多Profile"]
  Core --> D2["Android Web Channel\n持久 ADB+CDP 池 + 多标签"]
  Core --> D3["Android App Channel\n持久会话 / 端侧守护"]
  D1 --> WebEngine
  D2 --> WebEngine
  D3 --> AppEngine
```

- 代码收益：预计减少 **~8,000–10,000 行**重复生产与测试代码（瘦身 35%–45%）；新增一个 AI 平台或渠道只需实现窄契约适配器，彻底终结“改一个安全修复要同步改三处”的脆弱现状。
- 将 [adapter.ts](../../apps/collector/src/app-channel/adapter.ts)（2,883 行）与 [adapter.test.ts](../../apps/collector/src/app-channel/adapter.test.ts)（5,438 行）按 5 个领域职责拆分，单文件控制在 400 行以内。
- 优化 [answer-markdown.ts](../../apps/collector/src/adapters/answer-markdown.ts) 为区间切片/线性双指针规整，彻底消除 $O(N^2)$ 风险，且因淘汰 `tsx` 可恢复正常模块化函数写法。

#### P1.2 技术栈减重与单进程高密度账号池

1. **API 去除 NestJS**：用仓库已有的原生 `fastify@5.6.0` 直接承接 7 个路由，移除 `@nestjs/*`、`reflect-metadata`、`rxjs`。
2. **Database 去除空壳 `drizzle-orm` + `schema.ts`**（以 16 个 SQL 迁移文件为唯一事实源，配合轻量 TS 行类型与集成测试校验）。
3. **生产全面淘汰 `tsx`**：所有常驻进程改为 `tsup` 构建后的 Node 24 原生 ESM 产物运行；[infra/docker/app.Dockerfile](../../infra/docker/app.Dockerfile) 改用 `pnpm deploy --prod` 仅打包目标 app 生产依赖（镜像瘦身 70%–85%）。
4. **单进程账号池 + Chromium 多 Profile / 空闲休眠**：改造 [pool.ts](../../apps/collector/src/pool.ts)，由单个 built Node 进程协程管理全部账号；同机 Chromium 共享单一浏览器主进程（各账号独立 `--profile-directory` 与独立 Cookie/Storage 隔离）并在冷却期自动释放/休眠渲染进程，同 RAM 下可承载账号数提升 **5×–10×**。

---

### 阶段 P2：逼近物理天花板的终局演进（预计 3–5 周）

#### P2.1 控制面事件驱动派单（Push / Long-Poll + PostgreSQL `LISTEN/NOTIFY`）

- 取代客户端周期轮询：控制面维护内存中各平台/账号精确到期时间堆 + PG `LISTEN/NOTIFY` 监听新任务入队；采集节点通过长轮询或 SSE 挂起，任务到达或冷却到期毫秒级精准派发，零空闲轮询流量、零调度抖动。

#### P2.2 单机/单设备跨平台“LLM 生成期流水线重叠”

- **Desktop Web / Android Web（优先落地）**：同一浏览器维护 7 个平台常驻标签页，将采集拆分为：
  - `Stage 1 (Send, ~1–2 s)`：切前景 → 核验空白新对话 → 填题 → 持久化意图 → 点击发送 → 确认用户气泡上屏 → **立即交出前台锁**；
  - `Stage 2 (Harvest, ~0.5 s)`：后台标签页 `MutationObserver` 监测完成或定时轮转切回 → 一次 `evaluate` 收割完整正文与全部引用 → 校验回执上传。
  - **收益**：7 个平台云端 LLM 生成并行重叠，单台模拟器的有效吞吐提升 **5×–7×**，且**单平台、单账号频率严格不变**。
- **Android App（需按平台先行只读实测验证）**：逐一确认豆包、DeepSeek、元宝、千问、Kimi、清言在发送确认后切后台是否保持云端生成完整落地；对确认安全的平台开启多 App 流水线，预计再提速 **2×–4×**。

#### P2.3 去 Appium：端侧轻量 Instrumentation / Accessibility Socket 守护

- 针对 [driver.ts](../../apps/collector/src/app-channel/driver.ts) 仅依赖的 12 个基础操作，构建极简常驻端侧代理（或直连底层 `uiautomator2-server` 跳过 Node Appium 代理层）：
  - 单次持久 TCP Socket JSON-RPC 完成“健康检查 + 节点定位 + 文本读取 + 操作执行”（往返延迟 ~10–30 ms）；
  - 基于 Android `AccessibilityEvent` 推送页面变化与静止通知，彻底告别所有固定轮询与盲等；
  - 叠加 P0.5 与 P2.2，Android App 渠道综合采集速度可达现状 **10×–30×**。

#### P2.4 渠道分工动态路由（业务层终极倍增）

- 建立 Web / Mobile Web 与 App 端答案与引用重合度巡检指标；对高重合平台将日常全量监测路由至低耗时（~20 s/题）的 Web/Mobile Web 流水线，App 模拟器集中服务存在显著 App 端差异的抽样与专项任务。同资源下整体有效业务吞吐可逼近 **30×–80×**。

---

## 5. 收益评估总览

| 阶段             | 核心交付                                                                                  | 软件/内部开销提速                                                     | 真实有效采集提速（同资源）                             | 内存/镜像节省                                      | 代码能力改善                                       |
| ---------------- | ----------------------------------------------------------------------------------------- | --------------------------------------------------------------------- | ------------------------------------------------------ | -------------------------------------------------- | -------------------------------------------------- |
| **P0（1–2 周）** | DB 批处理 + 去阻塞首心跳 + 单次 `evaluate` + Android Web 长连 + App 会话复用与去 N+1/盲等 | 控制面/Mock **100×+**；Android Web 空闲 **50×+**；App RPC 降 **90%+** | Android App **4×–6×**；Web 读页 **10×–30×**            | 减少大量临时 GC（`footnotes` 降 95%+）             | 消除最严重的性能缺陷与算法退化                     |
| **P1（2–3 周）** | 统一 `@aivc/collector-core` + 拆 `adapter.ts` + 去 NestJS/Drizzle/`tsx` + 单进程账号池    | 进程启动快 **2×–3×**                                                  | 同内存账号承载密度 **5×–10×**                          | 20 账号 RAM 降 **75%+**；Docker 镜像降 **70%–85%** | 生产/测试代码瘦身 **35%–45%**，安全边界唯一化      |
| **P2（3–5 周）** | Push/Long-Poll 派单 + 跨平台 LLM 生成期流水线 + 去 Appium 轻量守护 + 渠道智能路由         | 调度延迟 **30 s → <50 ms**；App 轮询降 **95%+**                       | 单设备有效吞吐 **10×–30×**（含渠道重分配 **30×–80×**） | 消灭 Appium Node 服务端常驻开销                    | 彻底从“测试框架驱动”进化为“生产级事件驱动采集引擎” |

---

## 6. 量化验证方法与自动化门禁

每个阶段均须通过以下五层验收，**任何一项不达标不得合并**：

### 层 1：数据库与控制面压测（隔离一次性 PostgreSQL `55432`）

- `EXPLAIN (ANALYZE, BUFFERS)` 断言核心调度与入库路径无全表扫描；
- SQL 往返预算门禁：
  - `generateDailyTasks(3,000 rows)`：SQL 往返 `<= 3`，耗时 `< 50 ms`；
  - `submitTaskResult(30 citations)`：SQL 往返 `<= 3`，P99 `< 8 ms`；
  - `leaseTasks`（20 并发账号）：锁等待 P99 `< 10 ms`，零死锁；
- Mock 端到端压测（单容器固定资源跑 10,000 任务）：吞吐 `>= 10,000 tasks/s`（对比基线 `94.5 tasks/s` = **>100×**）。

### 层 2：协议 RPC 预算自动化测试（纳入 `tests/perf/` 与 CI）

- 将 `MockDriver` 与假 CDP 延迟代理插桩固化为持续回归测试：
  - 豆包 App 28 引用合成任务：`DeviceDriver` 调用 `<= 250`（基线 1,449），折合 UiAutomator2 RPC `<= 300`（基线 2,946），纯睡眠等待 `<= 20 s`（基线 121.1 s）；
  - 桌面 Web / Android Web 30 引用采集（[tests/perf/bench-page-reads.ts](../../tests/perf/bench-page-reads.ts) 5 ms 延迟代理）：每轮状态检查 CDP 调用 `<= 2`，整题读页耗时较基线下降 `>= 80%`。

### 层 3：CPU、内存与算法微基准

- [tests/perf/startup.mjs](../../tests/perf/startup.mjs)：常驻构建产物 RSS `< 90 MB`；20 账号池总内存较基线下降 `>= 75%`；
- `RateGate.decide`（10,000 条账本）：单 tick `< 0.05 ms`（基线 13.79 ms）；
- `footnoteCenters`（1080×2400，10 视图）：`< 3 ms`（基线 29.66 ms）；
- [tests/perf/bench-hierarchy.ts](../../tests/perf/bench-hierarchy.ts)：`parseHierarchy` `< 0.35 ms`（基线 1.326 ms）。

### 层 4：正确性、安全与混沌故障注入回归

- 仓库全部质量门禁必须绿灯：`pnpm format:check`、`pnpm lint`、`pnpm typecheck`、`pnpm test`、`pnpm test:integration`、`pnpm test:infrastructure`、`pnpm secrets:check`、`pnpm compose:config`。
- 新增故障注入用例：在 `intent` 后、`click` 前、`click` 后、`upload` 前分别注入进程强杀、断网、租约过期、HTTP 409 冲突与多租户交叉请求，断言 **0 次重复发题、0 条有效样本丢失、0 次跨租户数据泄漏、0 条敏感文本进入日志**。

### 层 5：受控真机 A/B 验收（仅在用户明确授权后执行）

- 在隔离队列上使用同一组已审批短题，分别用基线版本与优化版本执行 1 轮受控实采，对比：
  1. 单题端到端墙钟耗时（拆分为准备 / 发送 / 生成 / 来源读取 / 上传 5 段）；
  2. 回答文本一致性与引用 URL 完整率（要求 `>=` 基线，零回归）；
  3. 宿主机 CPU、RAM 与设备前台锁占用曲线。

---

## 7. 待拍板的关键架构决策

在进入代码实施前，需先确认以下三项边界：

1. **演进节奏选择**：
   - **方案 A（推荐）**：按 `P0 → P1 → P2` 稳步落地，先在不改外部 Jogeoai .NET API 协议的前提下拿到控制面 100×、App 4×–6×、Android Web 空闲降 50×、账号池内存密度 5× 和代码量瘦身 40%，验证稳定后再推进 P2（多标签流水线与去 Appium）。
   - **方案 B**：直接以 P2 终局架构为主线同步推进采集端与控制面改造。
2. **跨平台流水线与渠道重分配口径**：
   - 同浏览器内 7 个不同平台的标签页流水线重叠（严格遵守各自单平台/单账号限速），以及将高一致度任务从 App 迁移至 Web/Mobile Web 承接，是否符合当前产品与客户交付口径？
3. **控制面长期归属**：
   - 本仓库 `apps/api`（PostgreSQL）是否仍为长期生产演进目标，还是现网真实调度已全部由外部 `Jogeoai.Api`（.NET + MySQL）承接？这将决定 P0/P1 对 `apps/api` 与 `packages/database` 的投入权重及 P2 Push/Long-Poll 协议是否需要跨仓联动。
