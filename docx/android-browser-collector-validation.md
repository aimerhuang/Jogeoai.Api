# 安卓虚机网页采集开发验收

> **已下线归档（2026-12-11）**：安卓网页采集已从代码中移除，本验收记录仅作历史留档。见[下线 PRD](remove-android-web-collection-prd.md)。

日期为 2026-12-04，测试宿主机时区为 America/Los_Angeles。正式链路列指源码版 API、Windows 常驻节点与真实官网之间的收发，使用独立的开发品牌、测试账号代号和本机 MySQL 8.4.11。逐步的绑定准入及生产发布要求见[产品需求](android-browser-collector-prd.md)。

> 2026-12-10：绑定准入改为采集端心跳上报 + 自动验证题（迁移 070 / 071，见 README「手动安卓网页采集」）。本文记录的是 2026-12-04 旧准入流程下的开发验收，新流程还没有真机证据。

## 真实网页结果

隔离 API 共创建 9 条独立的实站检查，覆盖 5 个实际派单的平台。4 条完整回答入库，4 条停在点击前，1 条在实际点击后崩溃并最终未取得可归属的回答。按全部派单计为 **4/9（44.4%）**；按已实际点击的检查计为 **4/5（80%）**。分母中的点击包括现场观察到、但旧版 API 仅登记意图的一次 Kimi 点击。每条有点击的检查都只点击一次。文心和智谱清言本轮无正式派单，成功率暂无分母。

| 平台 | 设备及实测 | 正式 API 检查 |
| --- | --- | --- |
| 豆包 | AI-04；开发题读到完整正文及 1 个可打开的来源 | 成功，世界环境日为 6 月 5 日；本题未展示来源。检查 `dcc86921-07b7-4bae-ab99-e991a8ab9454` |
| 腾讯元宝 | AI-02；开发题读到完整正文，来源面板 5/5 | 成功，世界环境日为 6 月 5 日；本题 5 条来源已按原序入库。检查 `307a3b13-6972-41bd-9a72-0dae56706d97` |
| DeepSeek | AI-03；开发题取得 397 字符正文，来源面板显示并读回 13 张卡片 | 成功，96 字符回答包含 H₂O；本题未展示来源链接。检查 `8d74e580-1ea0-48ce-b7ec-1fdcece53cb9` |
| Kimi | AI-03 开发题取得 666 字符正文，引用面板有 2 个链接，正文另列 4 个链接 | 4 单均未入库。前两单在发送前停止，第三单点击后崩溃，第四单在开页时崩溃。独立记录见下文 |
| 千问 | AI-01 账户菜单有「退出登录」。开发题取得 874 字符正文，页面列出 23 张有标题而无可读 URL 的来源卡，记录为 `partial` | 首单被侧栏遮挡，未发送。契约 v2 下另建一单，实际发送一次，入库完整回答 `64`，本题未展示来源。检查 `f997fbaf-1c9c-41f1-9a7e-953fcfdc4584`。领取至入库约 10 秒 |
| 文心 | 四台页面均有输入框；AI-01、AI-02、AI-04 的追加核验均未取得当前用户的肯定身份标识 | 待核实登录会话和移动页面契约，本轮未正式发题 |
| 智谱清言 | 四台页面均有输入框；AI-02、AI-04 的移动页面显示推荐智能体和下载入口，AI-01 也未见当前用户的肯定身份标识 | 待核实登录会话和移动页面契约，本轮未正式发题 |

豆包、腾讯元宝的同次运行有两个不同的检查。各有一次租约、一次发送和一份被接受的回答。DeepSeek 与 Kimi 首次同机联调中，两次领取之间遵守设备冷却，Kimi 在 DeepSeek 完成 103 秒后取得租约。上述真机品牌没有发布分析主体配置，已核实分析到达记录；以下独立测试另行验证有分析版本时的完成状态。

Kimi 检查 `1b649b80-0804-46ff-97bc-41427988530d` 的唯一一次尝试在发送前登记了意图。实际点击后浏览器进程崩溃，重启后旧页面标识失效。现场能看到原题和一份 34 字符回答，但原账本缺少可核对的会话标识。Worker 自然触发截止回收，API 读回的结束时间为 18:02:54 UTC，终态为 `terminal_failed`，检查错误码 `WEB_ANDROID_SEND_UNKNOWN`，没有入库正文。之后修改了采集端，点击后立即保存点击记录，并尽早绑定对话标识。

最后用独立的新题复验 Kimi。检查 `5a0ea5ed-04d0-4f09-b0fd-018362e5c348` 在打开页面时再次观察到浏览器进程 SIGTRAP，未登记意图、未点击、未产生回答。原浏览器包随后正常启动。该次执行没有进入已点击任务的会话恢复分支。此后修正断线归类，已在合成页面验证浏览器于意图前关闭时上报 `browser_unavailable / not_sent`；本次现场记录保留实际发生时的 `contract_invalid / not_sent`。

测试宿主机保留以下证据。实测选择器、回答正文、来源原文和凭证按采集器仓库约定置于 Git 之外。

| 证据 | 宿主机位置 |
| --- | --- |
| 4 台 × 7 站无发题探测与两站技术验证 | `D:\Project\.jogeoai-runtime\android-web-d1-20261204` |
| AI-02、AI-04 两站正式 API 回传、回答及来源 | `D:\Project\.jogeoai-runtime\android-web-ai02-ai04-intake-20261204\results.json` |
| AI-03 两站正式 API 的首轮、Kimi 独立复验 | `D:\Project\.jogeoai-runtime\android-web-ai03-intake-20261204` |
| AI-01 千问与另外两站的契约证据 | `D:\Project\.jogeoai-runtime\android-web-ai01-contract-review-20261204` |
| AI-01 千问首单、v2 入库的正式读回 | `D:\Project\.jogeoai-runtime\android-web-ai01-intake-20261204\results.json`、`android-web-ai01-intake-v2-20261204\results.json` |
| AI-02、AI-04 文心和智谱清言的账号身份核验 | `D:\Project\.jogeoai-runtime\android-web-d1-20261204\ernie-qingyan-auth-review.json` |

## 控制面与隔离库验证

- 在本机专用实例从空库执行迁移 001–067，并重放 066、067。测试库为 `jogeoai_android_web_test`。开发未迁移共享库，试点默认关闭。
- 真实 HTTP 搭配合成题目验证了管理员权限、跨租户读回、缺路由时整单拒绝且没有写入、六个并发请求共享一个幂等运行，以及同键切换桌面／安卓返回冲突。不传执行方式的另一单只生成桌面任务。
- 宿主机使用项目提供的 PowerShell 脚本完成七站预检、成功建单和同键重放。将脚本指向仅返回 404 的旧 API 测试端点时，只收到预检 GET，一次建单 POST 都未收到。
- 一题七站产生 7 个不同的检查，4 个不同设备各持一份租约，其余 3 个显示等待原因。测试提交的 4 个回答各重传一次，实际入库 4 条。另行验证了 `stale` 重放和 `review_required` 显示、设备下钻的管理员权限、告警查询、暂停／恢复，以及原生 App 与网页争用同一设备。
- 单机验收模式下用两个已启用提问做真实 API／合成正文测试。每台两条不同的检查均已接受，其中业务题须有完整来源。两台完成后可切换为试点；变更契约版本后，旧检查不能用于该绑定再次验收。该测试没有给真实设备授予试点资格。
- 有已发布分析配置的隔离品牌通过建单、领取、保存、重复回传和分析工作处理，验证同一条回答只产生一份分析工作，并经历 `in_progress → completed`。
- 依用户提供的工程约定，管理前端位于独立的 `Jogeoai.web` 仓库。当前工作区可提供经过实际 API 导出的 OpenAPI 和 TypeScript 声明，品牌入口、设备矩阵和页面独立闭环需在实际前端源码中接入验证。

## 构建与回归

| 验证 | 实际结果 |
| --- | --- |
| `dotnet build Jogeoai.slnx --no-restore`（.NET SDK 10.0.301） | 构建成功 |
| `dotnet test tests/Jogeoai.Tests --no-build --filter "FullyQualifiedName~AndroidWeb\|FullyQualifiedName~VisibilityRunPermissionTests\|FullyQualifiedName~AppAnalyticsTests\|FullyQualifiedName~SessionAuthorizationEndpointTests\|FullyQualifiedName~AppAdminApiTests\|FullyQualifiedName~AppBindingApprovalRulesTests"` | 189/189 通过，含隔离 MySQL 的节点租约、回执和分析回归 |
| 最终源码版 HTTP 回归 | 运行 `7690747e-1ff0-4e96-9611-f1188c6c1ee4` 同时核对排队、权限、四台并发与回传。七条检查分页为 2、2、2、1，逐页去重后仍为七条 |
| 程序调用 | 派单脚本用 7 站预检、同键重放和旧 API 的 404 验证通过；最终合成运行 `186d204f-a150-49fd-a9ae-c56a2c8ac747` |
| 网页采集端 | 网页节点定向测试 21/21 通过，TypeScript、定向 ESLint 和 Prettier 通过。覆盖同题单次点击、原会话恢复、长文展开、截止、回执、加密留存及诊断截图仅在本地保存并满七天清理 |
| Windows 宿主机互斥 | 两个独立 Node 进程使用原生 App 和网页节点共用的设备锁，同时争用同一模拟设备时只有一方取得锁。另一设备可独立取得锁，持锁进程退出后原设备能立即重新取得锁 |
| API 类型 | `/openapi/v1.json` 和 `/swagger/v1/swagger.json` 均导出两种检查页类型及设备指标参数。用 `openapi-typescript@7.10.1 --default-non-nullable false` 生成的声明已通过 TypeScript 编译检查，位于宿主机的 `android-web-openapi-20261204` 目录 |
| 原生 App 采集端邻近回归 | 当前分支与独立 HEAD 副本在同一台 Windows 机器上均为 26/67 通过。其余 41 项受既有 POSIX 证据目录权限校验影响，未取得这些 App 场景在 Windows 上的通过证据 |

本次使用的临时 API 与独立 MySQL 实例已停止；测试库文件及本机验收证据保留供复核。

正式上线还需确认实际品牌、两个已启用的验收提问、28 个绑定的实际账号代号／配额，并按设备和平台完成 56 条独立检查。上述开发样本不作为各站连续 14 天的成功率统计。

## 管理前端接入（2026-12-09）

`Jogeoai.web` 接入提问页「发起网页采集」、`/prompts/web-runs` 运行记录与详情、设备管理页「网页采集」标签；后端运行列表新增可选 `requiredWebExecutor=android_browser` 筛选。隔离库 `jogeoai_android_web_test_20261209` 的后端定向测试与前端定向测试（132 项）通过，页面只在内存夹具中走查。连真实 API 的派单、设备矩阵操作和真机发题尚未验证。
