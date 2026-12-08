# W3 验收记录

三项改动分别交付于 `725e342`（数据库）、`f99e0fd`（常驻入口）和 `8c480f0`（运行镜像）。

## FR-H1 数据库

删除未被调用的 Drizzle 定义后，Windows、Node 24.22.3 的 87 项定向单测通过。两套集成测试共 52 项，在新建的回环 PostgreSQL 18.0 集群中全部通过。应用用户执行 16 个既有迁移，测试只操作合成数据。该集群已在测试结束后停止，经确认清理。复跑前为 `DATABASE_URL` 指定可清空的一次性库，集成测试会重置其数据。

```sh
pnpm install --lockfile-only --frozen-lockfile --offline --ignore-scripts
pnpm exec vitest run packages apps/api --maxWorkers=2
pnpm exec vitest run --config vitest.integration.config.ts
```

## FR-H2 构建入口

从仓库根目录运行 `pnpm --filter @aivc/collector build` 后，App 节点入口为 `pnpm collector:app:serve:built`，账号池入口为 `pnpm collector:pool:built`。源码命令仍可用。两套入口均使用相同的操作者配置。

| 测试          | 结果                                                                                                                                                           |
| ------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| App 节点      | 两个入口解析相同的默认绑定文件。使用合成设备、注入的控制面和实际私有证据目录，从源码和编译入口分别领取一题、确认一次发送并取得结果回执。提交中的稳定字段相同。 |
| 账号池子进程  | 对回环 HTTP 服务各执行一次领题、心跳和结果提交。源码子进程使用 `tsx`，编译子进程使用 `node main.js`。两者提交的业务字段相同。                                  |
| 页面 Markdown | 从生产 `main.js` 的依赖中取出实际编译的页面函数，在本机无头浏览器中检查标题、加粗、列表与忽略元素。                                                            |

两种入口的对照共有 4 个不同用例。Windows 执行 3 项，Linux 执行包括 App 私有目录在内的 3 项，均通过。Linux 上 App 命令、账号池、绑定文件和 Appium 驱动的 4 个现有测试文件共 103 项通过。测试使用 Node 24.22.3 与 pnpm 10.34.5。

```sh
pnpm exec vitest run --config vitest.infrastructure.config.ts tests/infrastructure/collector-entrypoints.test.ts
pnpm exec vitest run apps/collector/src/app-collect.test.ts apps/collector/src/pool.test.ts apps/collector/src/app-channel/bindings.test.ts apps/collector/src/app-channel/appium-driver.test.ts --maxWorkers=2
```

App 私有目录的验证使用 POSIX 权限。包含全部 4 项入口用例的一次运行需要 POSIX 文件系统和本机可用的 Playwright Chromium。

Windows 上另执行了 `tsc --noEmit`、变更 TypeScript 文件的 ESLint 和 Prettier，以及 `node scripts/check-secrets.mjs`，均通过。

## FR-H3 运行镜像

在按 Dockerfile 生成的独立生产目录中检查依赖并启动三个应用。API、Worker、Collector 分别安装 82、2、4 个外部生产包。API 和 Worker 均保留 16 个迁移。Collector 的外部包是 Playwright、Playwright Core、PNGJS 和 Zod。使用隔离数据库，Worker 生成 300 条合成任务，API 的 `/health` 返回 `ok`，Mock Collector 领取并提交一题，收到 `accepted`。

Linux 上，Docker CLI 29.1.3 和 Compose 2.40.3 成功渲染配置，拓扑回归 1 项通过。

另在一次性 x86-64 Linux 虚机内用 Docker Engine 28.3.3 实际构建三个目标。各镜像在禁用网络的容器中通过入口语法检查和运行依赖加载，运行用户均为 UID 1000。Collector 可写入权限为 0700 的 `/var/lib/aivc/spool`。验证后已关闭并清理该虚机。

```sh
docker compose --env-file .env.example config --quiet
pnpm exec vitest run --config vitest.infrastructure.config.ts tests/infrastructure/compose.test.ts
docker compose --env-file .env.example build api worker collector-cn
```
