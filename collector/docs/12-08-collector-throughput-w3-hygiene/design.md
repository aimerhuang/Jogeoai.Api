# W3 实现范围

## 数据库

仓库的查询和迁移使用 `postgres` 客户端执行 SQL。旧 Drizzle 表定义仅由数据库包入口转导，仓库内没有调用方。移除定义、转导和依赖，保留 `packages/database/migrations` 中的 16 个 SQL 文件。当前检出没有 `.trellis/spec/backend/`，可用的数据库与测试说明在仓库 README。

## 常驻进程

App 节点与账号池复用现有 tsup 配置。源码目录和构建目录都位于 `apps/collector` 下一级，可以从模块位置定位默认绑定文件、Appium 安装目录及项目根目录。宿主工作区提供 Appium、UiAutomator2 与 WebdriverIO。编译版账号池直接以 Node 启动同目录的 `main.js`。源码版保留 `tsx` 加载 `main.ts` 的方式。两条路径共用子进程环境过滤、租约和提交流程。

## 运行镜像

Compose 向同一 Dockerfile 传入目标应用。构建阶段编译该应用并按 pnpm 生产依赖关系选出所需工作区包，在独立目录用冻结锁文件安装生产依赖。运行阶段保留原入口、包路径和迁移路径，使用 `node` 用户。两个地区共用同一 Collector 镜像，各自挂载原有的结果暂存卷。
