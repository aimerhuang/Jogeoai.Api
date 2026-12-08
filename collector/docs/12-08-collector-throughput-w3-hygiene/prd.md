# 子任务 W3：卫生项

## Goal

清掉没有引用的数据库表定义，让常驻进程可以从构建产物运行。每项各自一个小改动，独立交付，不计入提速收益。

父任务：[采集端提速](../12-08-collector-throughput/prd.md)。需求编号沿用[需求文档](../2026-12-08-collector-throughput-prd.md)第 4 节“W3 卫生项”，不一致时以需求文档为准。

## 依赖与顺序

- 无前置，不依赖 W0。
- 单独交付，不与 W1、W2 同批合并（KD-7）。
- FR-H2 会动 `pool.ts` 和 `app-collect.ts` 的启动方式，与 W1 错开合并。

## Requirements

| 编号  | 内容                                                                                                         |
| ----- | ------------------------------------------------------------------------------------------------------------ |
| FR-H1 | 删除没有任何引用的 Drizzle 表定义和 `drizzle-orm` 依赖，同步 `.trellis/spec/backend/` 里的相关说明           |
| FR-H2 | `collector:app:serve` 和账号池子进程提供从构建产物运行的命令，行为、配置和环境变量不变；从源码运行的命令保留 |
| FR-H3 | 可选：运行镜像只包含目标应用的生产依赖                                                                       |

涉及文件：`packages/database/`、`apps/collector/tsup.config.ts`、`infra/docker/`。

## 约束

- SQL 迁移是表结构的唯一依据，FR-H1 不改任何迁移。
- 集成测试会清空目标库，只用一次性 PostgreSQL（Compose 默认端口 55432）。
- FR-H2 的验证用模拟控制面，不启动真实账号或设备。

## Acceptance Criteria

- [x] 需求文档第 7 节“W3”的 FR-H1 和 FR-H2 两条验收均通过。测试计数、运行环境、源码与构建入口对照见[验收记录](implement.md)。

## Out of Scope

控制面和数据库层的性能改造，理由见需求文档第 8 节。
