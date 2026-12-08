# 子任务 W0：采集耗时测量与基线

## Goal

给 App 和 Android Web 两条通道建立可复现的调用预算和耗时基线，让 W1、W2 的目标值有据可依。

父任务：[采集端提速](../12-08-collector-throughput/prd.md)。需求编号沿用[需求文档](../2026-12-08-collector-throughput-prd.md)第 4 节“W0 测量与基线”，不一致时以需求文档为准。

## 依赖与顺序

- 前置：当前工作区的在途改动已提交。
- W1、W2 依赖本任务的基线。本任务完成前不合并任何提速改动（KD-4）。

## Requirements

| 编号 | 内容 |
| --- | --- |
| FR-M1 | 调用预算基准：豆包 App 合成任务（必需链接 0、10、28 条，每屏 5 条），脚本入库，一条命令复跑，结果确定 |
| FR-M2 | 耗时分段：每题在本地记录里留下领题、发题、回答完成、结束等时刻，只记时间戳 |
| FR-M3 | 基线报告：用既有证据目录里的历史记录统计各平台各段的中位数和 P90，不新发题 |
| FR-M4 | Android Web 空闲成本：每台虚机空闲时的 API 请求数、子进程与调试连接数、前台锁占用 |

涉及文件：`tests/perf/`、`apps/collector/src/app-channel/evidence.ts`、`apps/collector/src/android-web/journal.ts`。

## 约束

- 不发真实问题，不启动真实账号或设备。FR-M3 只读既有证据。
- FR-M2 新增的时刻只写本地记录，不改请求与响应（INV-12）。
- 新增的日志和记录字段只含标识、计数、时间戳和枚举（INV-13）。

## Acceptance Criteria

- [x] 需求文档第 7 节“W0”四项已核对。[测量设计](design.md)和[复跑命令与输出](implement.md)已记录，样本条件与待补指标见总 PRD 第 6 节。

## Out of Scope

任何提速改动；真机对比。
