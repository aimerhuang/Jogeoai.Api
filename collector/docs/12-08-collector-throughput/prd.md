# 采集端提速：App 来源读取与 Android Web 空闲成本

## Goal

缩短 Android App 通道单题占用设备的时间，降低 Android Web 节点空闲时对虚机、前台锁和控制面的占用，并建立可复现的基线。不承诺倍数。

需求全集是[采集端提速 PRD](../2026-12-08-collector-throughput-prd.md)（v0.1 草案）。本任务只管任务拆分、先后顺序和跨子任务验收。需求、不变量和验收条目的编号都沿用该文档，两处不一致时以该文档为准。

## 子任务

| 子任务 | 范围 | 前置 |
| --- | --- | --- |
| [W0 测量与基线](../12-08-collector-throughput-w0-baseline/prd.md) | FR-M1 到 FR-M4 | 在途改动已提交 |
| [W1 App 来源读取](../12-08-collector-throughput-w1-app-reads/prd.md) | FR-A1 到 FR-A6 | W0 |
| [W2 Android Web 空闲成本](../12-08-collector-throughput-w2-android-web-idle/prd.md) | FR-W1 到 FR-W6 | W0、C-1 |
| [W3 卫生项](../12-08-collector-throughput-w3-hygiene/prd.md) | FR-H1 到 FR-H3 | 无 |

## 顺序与依赖

W1 已完成离线开发，四项开关均默认关闭。真机对比待 D-2 授权，合成预算和复跑方法见 [W1 验收记录](../12-08-collector-throughput-w1-app-reads/implement.md)。

W2 已完成空闲巡检的离线开发与 C-1 核对。FR-W5 等待读页占比数据，真机对比待 D-2 授权。[W2 验收记录](../12-08-collector-throughput-w2-android-web-idle/implement.md)

在同一份 20 道合成题上，App 和 Android 网页各完成全关、全开两组，共 80 次成功提交。App 带链接题的模拟发题后耗时中位数下降 17.8%，网页单题耗时基本持平，空闲巡检连接减少。[逐题结果与复跑方法](simulated-20-questions.md)

W3 已通过数据库清理及 App 节点、账号池构建入口验收。API、Worker 和 Collector 三张镜像已按目标应用分别构建并验证。[W3 验收记录](../12-08-collector-throughput-w3-hygiene/implement.md)

- 开工前先提交当前工作区的在途改动。W1、W2 要改的文件都在这批未提交的改动里。
- W0 完成前不合并任何提速改动（KD-4）。
- W1 与 W2 不改同一批文件，可以并行。
- W3 的 FR-H2 会动 `pool.ts` 和 `app-collect.ts` 的启动方式，与 W1 错开合并。
- 每个子任务开工前重新核对需求文档第 2 节引用的行号，以当时的代码为准。

## Requirements

- 每个子任务各自规划、实现、检查和归档。复杂子任务在 `task.py start` 之前补齐 `design.md` 和 `implement.md`。
- 每项提速有独立开关，默认关闭（KD-6）。
- 任何子任务都不得放宽需求文档第 5 节的 INV-1 到 INV-13。
- 不改 Jogeoai 的请求与响应（KD-3、INV-12）。

## Acceptance Criteria

- [ ] 四个子任务各自的验收条目全部通过，或写明未做的原因。
- [ ] 需求文档第 6 节的基线现值已回填，目标值已按基线确认或修订。
- [ ] W1、W2 的真机对比各完成一次（需求文档第 7 节“真机对比”），每次执行前另行取得同意。
- [ ] 全部开关保持默认关闭时，采集行为与改动前一致。

## 待确认

D-1、D-2、D-3、C-1、C-2 见需求文档第 9 节。D-4（建成 Trellis 父任务）已于 2026-12-08 确认。

## Out of Scope

见需求文档第 8 节。
