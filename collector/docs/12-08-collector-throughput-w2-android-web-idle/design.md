# W2 Android Web 空闲巡检设计

## C-1 领题后、发题前的失败

已核对本检出中 Jogeoai.Api 的租约和 SQL 状态转换。领题会增大 `lease_version` 和 `attempt_count`，记录一行安卓网页尝试和一条审计事件，并更新账号最近领题时间。[LeaseAsync](../../../src/Jogeoai.Infrastructure/AndroidWebNodeStore.Lease.cs)

| 已观测的状态                                                                                                     | 服务端处理                                                                                                                                       |
| ---------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------ |
| 尚无发送意图，报告 `device_offline`、`device_busy` 或 `browser_unavailable`，仍在排队期限内                      | 结束该尝试，任务回到 `retryable_failed`，撤回这次 `attempt_count` 增量。审计历史保留，同一节点、设备、任务已有三条 `not_sent` 时不再派给该设备。 |
| 尚无意图，报告 `login_required`、`challenge_required`、`rate_limited`、`contract_invalid` 或 `identity_mismatch` | 保留本次计数，任务结束为 `WEB_ANDROID_FAILED`。服务端同步登记相应健康状态；验证码与限流还影响账号验证或冷却。                                    |
| 尚无意图，短租约过期且没有失败上报                                                                               | 本次尝试计数保留。次数不足 3、仍在排队及执行期限内才可重排。                                                                                     |
| 已登记意图且发送结果未知                                                                                         | 原节点、设备和绑定在执行期限内恢复原尝试。执行期限后按服务端终态处理。                                                                           |

见 [失败、重派和终态](../../../src/Jogeoai.Infrastructure/AndroidWebNodeStore.Actions.cs)、[过期处理](../../../src/Jogeoai.Infrastructure/AndroidWebNodeStore.Expiry.cs) 与[账号健康](../../../src/Jogeoai.Infrastructure/AndroidWebNodeStore.Accounts.cs)。以上为对本检出源码的核对。

## 续期、领题和物理锁

开启全部 W2 开关后，同一虚机在一个周期内错开各绑定的完整探测。每个绑定仍轮流领题。已在服务端就绪的绑定可以在本进程首次续期前取得任务。新绑定或已过期的绑定须先完成首次探测。服务器路由与领题判定都使用五分钟有效期；节点配置的续期目标为 120 秒，超过 120 秒会被拒绝。[路由](../../../src/Jogeoai.Infrastructure/AndroidWebRouting.cs) · [就绪条件](../../../src/Jogeoai.Infrastructure/AndroidWebNodeStore.cs)

空闲期间只用先前确认的 serial 定位互斥锁。节点通过本机 ADB 服务的 `host:track-devices-l` 观察 transport_id。相同 serial 断开又连上时，旧映射也会作废。监听中断或 ADB 版本不提供 transport_id 时重新识别设备。这个订阅只读取 ADB 主机的设备列表。每次浏览器会话单独建立并移除端口转发。

领题前检查其他绑定未收尾的发送意图并持有同一台设备的前台锁。已领的新题在本次持锁期间重新识别虚机、读取安装版本、核对契约、检查页面和登录状态，再进入现有的发送意图流程。保留旧任务的账本、回执和只读恢复入口。

完整空闲巡检成功后，节点记录这次在本机花费的时间。后续的轻量巡检以该绑定的实测时间补足轮询间距，未完成过续期的绑定先使用同一虚机最近的样本。续期本身占用的时间抵扣这段等待，原配置的绑定间隔仍在锁外。健康浏览器的续期只需查询一次准确的 PID 即可验证其 WebView 套接字。PID 不确定时沿用既有的启动检查。

## FR-W5 条件项

W0 的九次 Android Web 历史尝试来自五个平台，缺少可分离的本地读页时段，无法计算读页占单题时长的比例。本次交付 FR-W1 至 FR-W4 的四个独立开关。FR-W5 待常规运行记录证明占比达到 10% 后再实施。现有 `pageReads` 配置和回答稳定两秒、读完来源再核对的规则继续使用。[W0 基线](../2026-12-08-collector-throughput-prd.md#6-基线与目标)
