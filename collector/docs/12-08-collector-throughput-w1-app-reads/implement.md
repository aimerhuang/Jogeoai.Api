# W1 离线验收与复跑

本次使用合成问题、虚拟时钟、假 adb 和假 WebDriver 协议端。执行路径包含实际的 AppAdapter、AppiumDrivers、记录校验和任务结束时的会话清理。设备锁名称按本次合成运行隔离。

## FR-M1 命令预算

从 `collector/` 分别运行以下命令。每组连续运行两次，三行 JSON 均逐字相同。每次单题测量另建一个会话，WebDriver 命令数包含最终销毁会话。两组均为每屏 5 条，合成回答生成 15 秒。

```sh
node --import tsx tests/perf/bench-app-budget.ts
node --import tsx tests/perf/bench-app-budget.ts --w1
```

| 必需链接 | 设置 | DeviceDriver 调用 | WebDriver 命令 | 固定等待合计 | 层级导出 | 来源标题属性读取 |
| -------: | ---- | ----------------: | -------------: | -----------: | -------: | ---------------: |
|        0 | 全关 |               112 |            168 |       18.0 s |        6 |                0 |
|        0 | 全开 |                69 |             76 |       18.0 s |        9 |                0 |
|       10 | 全关 |               596 |          1,176 |       53.3 s |       40 |              250 |
|       10 | 全开 |               398 |            466 |       43.8 s |       42 |               30 |
|       28 | 全关 |             1,448 |          2,946 |      121.1 s |      100 |              700 |
|       28 | 全开 |               980 |          1,156 |       93.6 s |      102 |               84 |

28 条链接的命令减少 60.8%，回归测试同时固定 W0 的 2,946 条基线和 W1 的 1,178 条上限。固定等待包括手势时长、回答生成期间的轮询和返回等待。28 条场景增加了 2 次层级导出，其实际耗时需在真机上测量。

## 第 7 节离线用例

| 需求                | 验证                                                                                                                                                                                   |
| ------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| FR-A1               | 给目标增加 20 个同类无关元素，累计定位、点击前复核和点击的增量不超过 20 条。完全无标签时每个额外元素读 1 次边界，共增加 20 条。另覆盖元素移动、重名、单行快照、Java 正则与不可读层级。 |
| FR-A2               | 连续 3 题共建 1 个会话，每题使用新的引用和尺寸缓存。模拟会话失效、serial 变更、锁竞争和节点停止。准备阶段失效可重建一次；已进入发送意图的题目保持原发送事实。                          |
| FR-A3               | 模拟面板在 300 ms 后关闭，全开时 300 ms 继续，全关时等待 2,000 ms。同页重按和跨页再按均至少相隔 2,000 ms。登录、验证、限流在返回后出现时保留原失败分类。                               |
| FR-A3、INV-1、INV-4 | 两种配置均修复异常清理和复制归属：遇到已知阻断时保留屏幕供人工处理，关闭会话；上一行有未确认的复制时，下一行必须取得独立证据才记录 URL。                                               |
| FR-A4、FR-A6        | 录屏关闭、单次激活开启时只激活 1 次；录屏开启时仍激活 2 次并保存录像。环境变量逐项测试默认关闭、单独开启及非法值被拒绝。                                                               |
| FR-A5               | 0、10、28 条成功样本和末条无法复制的失败样本均比较完整记录，排除领题、开始、发送、回答完成及结束时刻。另在全关和全开下分别运行现有 App 测试。                                          |

在支持 POSIX 私有目录权限的 Linux 检出中，使用 Node 24 和仓库锁定的依赖运行以下测试。两组均使用合成设备。

```sh
for mode in off on; do
  APP_COLLECTOR_TARGETED_READS=$mode APP_COLLECTOR_REUSE_SESSION=$mode \
  APP_COLLECTOR_EARLY_BACK_RETURN=$mode APP_COLLECTOR_SINGLE_ACTIVATION=$mode \
    node node_modules/vitest/vitest.mjs run apps/collector/src/app-channel \
      apps/collector/src/app-collect.test.ts tests/perf/app-read-budget.test.ts --maxWorkers=2 || exit 1
done
```

Linux（Node 24.22.3）结果：全关 25 个测试文件、698 项通过；全开 25 个测试文件、698 项通过。两次运行均包含记录等价和 28 条命令预算门禁。

从 `collector/` 执行 `node node_modules/typescript/bin/tsc --noEmit` 和 `node scripts/check-secrets.mjs` 均通过。本次 15 个变更 TypeScript 文件通过 ESLint 及 Prettier。检查本次已暂存的变更可在 PowerShell 使用以下命令。

```powershell
$changedTs = @(git diff --cached --relative --name-only -- '*.ts')
node node_modules/eslint/bin/eslint.js @changedTs
node node_modules/prettier/bin/prettier.cjs --check @changedTs
git diff --cached --check
```

## 真机对比

D-2 尚待授权。使用同一设备、同一时段与同一批已审批问题交替运行，两组各至少 20 题。按第 6 节比较发题前耗时、带链接题发题后耗时、必需 URL 完整率和 `citation_incomplete` 失败率。验收完成前四个开关保持默认关闭。
