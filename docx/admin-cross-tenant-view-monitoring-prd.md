# 管理员跨租户只读视角与全平台任务大盘（M4）PRD

> 状态：需求已于 2026-12-12 确认。Trellis 父任务 `12-12-admin-m4-cross-tenant-view-monitoring` 下三个子任务的状态以各自任务目录和说明文档为准。
> F4.1 后端（子任务 A，`12-12-admin-view-backend`）：2026-12-12 源码、迁移 077、定向测试与隔离库 SQL 测试已完成，第 4 节的视图会话、请求识别、三层护栏、放行清单和审计按第 12 节的决定落地，另有定稿时补充的 5 个放行接口与若干细化（新错误码 `ADMIN_VIEW_SESSION_NOT_FOUND`、审计 `renewedFrom`、两个视图会话接口忽略只读头、表未迁移的 503 排在不读库的判断之后）。现状、契约与验证状态见 [跨租户只读视角说明](admin-cross-tenant-view.md)。2026-12-12 本机 `jogeoai` 已执行 077、API / Worker 已重建，在一个真实租户上走查了进入、逐页读取、清单外读取被拒、退出与审计，走查前后业务数据不变；真实后端上的写请求拒绝、续期与到期、网关透传未核对，未发布；本文第 4 节仍是目标设计，与说明文档不一致处以说明文档和源码为准。
> F4.1 前端（子任务 B，`12-12-admin-view-frontend`）：2026-12-12 `Jogeoai.web` 源码完成，按 4.8 实现了租户详情与品牌目录两个入口（任务大盘与时隙行的入口留给子任务 C）、独立标签页、请求头、横幅、只读表现、导航、引导守卫、到期续期、被拒提示和审计日志页标签，另把提问页的写入口与监控状态读取接到统一的可写判断上（对真实 viewer 成员同样生效）。证据有定向测试、构建、内存夹具走查和 2026-12-12 一次本机真实后端走查（从租户详情进入、11 个页面、退出与审计），接口类型已按本机 5260 的 OpenAPI 重新生成；普通浏览器的多标签页未走查，未发布。实现与验证状态见 [跨租户只读视角说明](admin-cross-tenant-view.md)「前端」。
> 范围：后端 `Jogeoai.Api` 与前端 `Jogeoai.web`。F4.4（免登录公开页面）是 2026-12-12 追加的，已确认独立立项、不属于 M4，本文只给评审结论和范围轮廓。
> 说明：第 3 节的现状来自 2026-12-12 对源码和迁移的核对。本文是目标设计，不代表已实现；已确认的决定见第 12 节。

---

## 1. 背景与目标

系统管理员现在看不到自己不是成员的租户的数据：`TenantContextResolver` 只在调用者的成员关系里选租户，非成员一律 403 `TENANT_FORBIDDEN`。排查客户问题时只能把自己加进客户团队（`POST /api/v1/admin/tenants/{tenantId}/members`），这会占用成员名额、出现在客户的成员列表里，并且拿到写权限。

后台也没有全平台的运行态视图。现有的 `GET /api/v1/admin/sites` 能看到每个品牌今日的检测数，但没有全平台合计、没有跨租户的轮次列表，也看不到计划时隙是否执行。

### 目标

- **G1 只读查看任意租户**：系统管理员不加入团队就能用租户侧页面查看该租户的监控、分析和配置。
- **G2 查看期间零业务副作用**：不改客户数据，不触发采集，不扣积分。
- **G3 每次查看都有记录**：记录由服务端产生，不依赖前端是否配合。
- **G4 全平台运行态一屏可见**：此刻的排队与执行量、区间成功率与失败原因、异常轮次、当天计划时隙的执行结果。
- **G5（追加）公开展示页**：免登录的行业品牌榜，用于获客。已确认独立立项，不属于 M4；评审结论见第 7 节。

---

## 2. 需求评审结论

| 编号 | 原需求 | 结论 | 修订 |
| --- | --- | --- | --- |
| F4.1 前提 | 改 `SessionAuthenticationMiddleware.cs` 与 `ContentControllerBase.cs` 两处即可解决 | **不成立** | 成员关系和角色的判断分散在 20 多处，其中 5 处查不到成员关系时按「不是 viewer」放行，见 3.1。必须收敛成一个入口 |
| F4.1 | 独立请求头 `X-Admin-View-Tenant-Id` | **合理** | 采纳。与 `X-Tenant-Id` 同时出现时返回 400 |
| F4.1-1 | 真实会话、`is_system_admin`、目标租户存在 | **合理** | 采纳。补一条边界：管理员账号自身至少要有一条成员关系才登录得上（现有规则，本期不变） |
| F4.1-2 | 拦截全部 POST / PUT / PATCH / DELETE 即可保证只读 | **不充分** | 有 GET 会写库：`GET …/prompt-monitoring` 会对账监控计划并可能插入 App 即时时隙，Worker 随后展开成计费采集。改为三层护栏，见 4.4 |
| F4.1-3 | 放行「所有」租户侧只读接口 | **不合理** | 改为显式放行清单，测试对账。新增的 GET 默认不对跨租户开放 |
| F4.1-3 | 监控与分析接口清单 | **合理** | 采纳。路由写法以 3.4 为准（多数在 `sites/{siteId}/` 下） |
| F4.1-3 | 配置核查含 `credits` | **部分合理** | 只读视角按 viewer 口径，viewer 读不到积分接口。一期在后台租户详情看积分，见 4.6 |
| F4.1-3 | 配置核查含 `articles`、`knowledge` | **部分合理** | 建议放到二期，并且不含导出和原文件下载，见 4.5 |
| F4.1-4 | 前端调用 `POST /admin/view-sessions` 登记审计 | **不充分** | 审计靠前端自觉，直接带请求头调接口不留痕。改为服务端视图会话：没有有效会话的请求一律拒绝，见 4.2 |
| F4.1-4 | 顶部持续提示「只读管理员视角」 | **合理** | 采纳 |
| F4.2 | 全平台实时计数 queued / running / analyzing | **合理** | 采纳。三项都是派生量，口径沿用租户侧「任务透视」 |
| F4.2 | 分析中拆成规则解析与口碑判定 | **合理** | 采纳。两者本来就是两张工作表 |
| F4.2 | 按渠道分组「API / App / 桌面网页 / 安卓网页」 | **不合理** | 安卓网页采集已于 2026-12-11 从代码移除；代码里对 Cloro 归 API 还是网页有两套口径。改为按 Provider 与模型分组，见 5.2 |
| F4.2 | 区间健康度：今日 / 近 24h / 近 7 天 | **合理** | 采纳。一次请求只算一个窗口；`visibility_checks` 没有跨租户可用的时间索引，7 天窗口需要先核对执行计划 |
| F4.2 | 活跃轮次列表含「失败率高」 | **部分合理** | 轮次状态没有 completed / analyzing。「失败率高」改为筛选条件，不做排序 |
| F4.3 | 时隙状态 completed / partial / skipped / pending / failed | **不合理** | 时隙只有 pending / completed / skipped。completed 只表示已建轮次，成败要看关联轮次。改为派生的「执行结果」，见 6.2 |
| F4.3 | 按 `skip_code` 筛选 | **合理** | 采纳。三个举例的码都存在。取值集合是开放的，且有些跳过属于正常（未到期），需要区分，见 6.3 |
| F4.3 | 每日监控 / App 监控 / 自定义计划 | **合理** | 采纳。三类共用一组表，靠保留计划名区分 |
| F4.4 | 免登录的「实时监测」页面（参考图为行业品牌榜） | **可做，前提不同** | 不能用客户租户的数据；现有数据缺行业归属、竞品的情感与得分；「实时」做不到也没必要。建议独立立项，见第 7 节 |

---

## 3. 现状核对

### 3.1 租户解析与角色判断

- `TenantContextResolver.Resolve`（`src/Jogeoai.Api/SessionAuthenticationMiddleware.cs`）：按 `X-Tenant-Id` 在调用者的成员关系里选租户，系统管理员没有旁路。冻结拦截用的 `TryResolveMembership` 与它共用同一段选择逻辑。
- 会话本身要求至少一条成员关系：`IdentityStore` 在登录和每次会话校验时，成员关系为空就返回空。
- `is_system_admin` 已随会话每次请求读出（`AuthUserView.IsSystemAdmin`），目前 API 里没有代码用它做授权；后台接口统一走 `SystemAdministratorAccess.RequireAsync`，每次再查一次库。
- 29 个租户侧 Controller 的租户与角色判断分三种写法：
  - 12 个只调用 `Resolve`，GET 不再校验成员（分析、采集覆盖、采集计划、品牌与提问管理、监控配置、轮次等）。
  - 13 个走 `ContentControllerBase.RequireUser()`，要求一条 active 成员关系（文章、知识库、积分、订阅、团队、MCP 令牌等）。
  - 4 个只有写接口。
- **5 处角色判断在查不到成员关系时按「不是 viewer」处理**：`VisibilityRunsController`、`KnowledgeController`、`CollectionSchedulesController`、`PromptMonitoringController`、`CollectionCoverageController`。今天安全，是因为非成员过不了 `Resolve`。一旦 `Resolve` 放行非成员的管理员，这 5 处会把管理员当成可写角色，并返回对 viewer 隐藏的计费字段。

### 3.2 会写库的 GET

| 接口 | 写了什么 | 只读视角下的处理 |
| --- | --- | --- |
| `GET sites/{siteId}/prompt-monitoring` | 对账 `site_targets`、`collection_schedules`，新建或修改凌晨计划、App 计划、App 晚间计划；条件满足时插入一条 pending 的 App 即时时隙，Worker 随后展开成采集轮次。viewer 访问同样会触发 | 必须跳过全部对账，只读出已保存的状态 |
| 分析类 GET（未带 `snapshotToken`） | 锁 `sites`、`site_analysis_state` 行；懒创建 `analysis_releases`、`site_analysis_state`；插入 `analytics_snapshots` 与投影缓存 | 保留。与冻结租户的处理一致，属于幂等的技术性写入 |
| `GET credits`、`article-generation/options`、`article-studio/prepare` | `INSERT IGNORE credit_accounts` | 一期不在放行清单内 |
| `GET article-studio/prepare`（带 `promptId` 且可写） | 写知识上下文、调用向量模型、写素材预览 | 一期不在放行清单内 |

`monitoring/task-status` 没有任何写入。

### 3.3 可以复用的现有机制

- 冻结拦截（`TenantFreezeGate.cs`）：默认会话策略的第二个授权要求，在模型绑定之前按 HTTP 方法拦截，带一份由测试对账的豁免清单。只读护栏可以照这个模式做。
- 审计表 072：目标类型白名单里已有 `impersonation`，至今没有写入方，库内 CHECK 约束也已包含，不需要改表。`AdminAuditWriter` 只能在调用方的事务内写入。
- 后台租户详情（`GET /api/v1/admin/tenants/{tenantId}`）已提供成员、订阅与配额、积分和最近 10 条账本、旗下品牌、特性。
- 品牌目录（`GET /api/v1/admin/sites`）已提供每个品牌今日（北京时间）的完成、排队、执行、失败、未采集五个数，以及近 24 小时失败标记。
- `GET /api/v1/admin/collector-app` 下的 capacity 与 alerts、`providers/cloro/pool` 已提供 App 队列和 Cloro key 池的全平台状态。

### 3.4 需求稿里的路由与实际不同之处

- `prompts`、`competitors`、`targets`、`collection-schedules`、`articles` 都在 `sites/{siteId}/` 下，没有顶层路由。目标目录是顶层的 `collection-targets`。
- 没有不带 `siteId` 的轮次列表，只有 `sites/{siteId}/visibility-runs`、`visibility-runs/{runId}` 和 `visibility-runs/{runId}/checks`。
- 没有裸的 `knowledge` 路由，实际是 `knowledge/folders|documents|usage` 和 `sites/{siteId}/knowledge/…`。
- `analytics/brand-dashboard`、`share-of-voice`、`query-fanout`、`citations` 下各有子路由（如 `breakdowns`、`leaderboard`、`queries`、`urls`、`domains`、`evidence`）。

### 3.5 监控数据

- 轮次 `visibility_runs.status`：queued、running、succeeded、partial_failed、failed、cancelled。cancelled 只出现在 App 全部未采集时。
- 检测 `visibility_checks.status`：pending、running、succeeded、failed、cancelled（cancelled 即 App 未采集）。
- 排队中、执行中是派生量（`CollectionTaskStatusRules.Classify`）：App 与桌面网页的检测被领取后仍是 pending，要结合 `collector_tasks.status` 判断。
- 分析中是派生量：当前生效分析版本下，`analysis_check_work`（规则解析）与 `reputation_check_work`（口碑判定）里未完成的工作项。
- 桌面网页采集器失败时不回写检测状态，只记在 `collector_tasks`，检测停在 pending。
- 渠道有两套归类：`MonitoringProviders.Channel` 把 Cloro 归 API，`AnalyticsCollectionScope.Classify` 把 Cloro 归网页。
- 计划与时隙：`collection_schedules` 加 `schedule_slots`，三类计划共用。主计划、凌晨计划、App 计划、App 晚间计划用 4 个保留计划名区分，其余是自定义计划。
- 时隙状态只有 pending、completed、skipped。`skip_code` 的取值是开放集合：除固定的十余个码外，建轮次时返回的 400 / 402 / 404 / 409 错误码也会原样写入。completed 的时隙也可能带说明码（如 `CHANNEL_TARGETS_SKIPPED`）。
- 时隙的 `local_slot_key` 是计划时区的当地时刻，`created_at` 是 UTC 物化时刻。积压时只物化最近一个时隙，错过的只记在 `missed_slots` 计数里。
- 索引：`visibility_runs (status, created_at)`、`schedule_slots (status, created_at)`、`collection_schedules (enabled, next_slot_at, id)` 可用于跨租户查询。`visibility_checks` 只有 `(run_id, status)` 和 `(tenant_id, created_at, id)`。
- 数据规模只有本机开发库的数字（6 个租户、9 个品牌、约 3,900 条检测），生产量级未知。

### 3.6 前端

- `X-Tenant-Id` 在 `src/utils/request.ts` 统一附加。当前租户存在 localStorage，`selectTenant` 只接受自己的 active 成员关系。
- 没有集中的权限模块：15 处各自读 `user.currentTenant?.role`，白名单（owner / admin / member）和 `!== 'viewer'` 两种写法并存。
- 冻结横幅 `TenantFrozenBanner.vue` 挂在 `AppShell.vue` 顶栏与内容之间，可以作为只读横幅的参照。
- 租户未完成引导时，路由守卫强制跳转 `/onboarding`。
- 后台租户详情和品牌目录没有跳到租户侧页面的入口。
- 审计日志页已有目标类型标签 `impersonation: '代登录'`。（2026-12-12 前端任务已改为「只读视角」，并补了 `impersonation.view_start`、`impersonation.view_end` 的中文名。）

---

## 4. F4.1 跨租户只读视角

### 4.1 使用流程

1. 管理员在后台租户详情、品牌目录、任务大盘或时隙列表点「只读查看」。
2. 弹窗显示目标租户名，要求填写查看原因，确认后创建视图会话。
3. 浏览器新开标签页，进入该租户的租户侧页面（带品牌时直接落在该品牌）。原标签页留在后台。
4. 查看期间顶部固定显示只读横幅。所有写操作入口不可用。
5. 会话到期后任何请求被拒，页面提示续期或退出。管理员也可以主动退出。

### 4.2 视图会话

查看权由服务端的视图会话授予，请求头只用来指明目标租户。

| 接口 | 说明 |
| --- | --- |
| `POST /api/v1/admin/view-sessions` | 创建。请求 `{ tenantId, siteId?, reason }`。返回 `{ viewSessionId, tenant: { tenantId, name, status, isSystemTenant }, siteId, expiresAt }` |
| `POST /api/v1/admin/view-sessions/{viewSessionId}/end` | 主动结束。只能结束自己的会话，重复结束不报错；会话不存在或属于别人时返回 404 `ADMIN_VIEW_SESSION_NOT_FOUND` |

规则：

- 仅系统管理员可用，校验先于任何读写。未登录 401 `AUTHENTICATION_REQUIRED`，非管理员 403 `ADMIN_REQUIRED`。
- 目标租户不存在或已删除返回 404 `TENANT_NOT_FOUND`。冻结的租户、系统租户可以查看。
- `siteId` 可选，只用于记录入口，不限制可看的品牌。给了但不属于该租户时返回 404 `RESOURCE_NOT_FOUND`。
- `reason` 必填，去掉首尾空白后 1 到 500 个字符，否则 400 `INVALID_REASON`。
- 有效期固定 60 分钟，不随请求延长。
- 同一管理员对同一租户同时只有一条有效会话。有效期内再次创建视为续期：旧会话结束，新会话生效。
- 管理员自己是该租户成员时也可以创建，查看期间同样只读。
- 需要一张新表保存视图会话（开工时取下一个可用的迁移编号；075 已在 2026-12-12 被另一个任务的迁移占用）。未迁移时，两个接口和带只读头的请求里需要读库的步骤返回 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED`，不读库的 401 / 403 / 400 照常返回。

### 4.3 请求识别

带 `X-Admin-View-Tenant-Id` 的请求按下表判定，自上而下取第一个命中的结果。全部判定在模型绑定和 Controller 激活之前完成。

| 条件 | 结果 |
| --- | --- |
| 没有真实会话（包括 Development 兼容桥） | 401 `AUTHENTICATION_REQUIRED` |
| 会话用户不是系统管理员 | 403 `ADMIN_REQUIRED`。不透露租户是否存在；即使该用户是目标租户的成员也不回退到成员身份 |
| 同时带了 `X-Tenant-Id` | 400 `TENANT_HEADER_CONFLICT` |
| 请求头不是有效的非空 GUID | 400 `INVALID_ADMIN_VIEW_TENANT` |
| 目标租户不存在或已删除 | 404 `TENANT_NOT_FOUND` |
| 该管理员对该租户没有有效的视图会话 | 403 `ADMIN_VIEW_SESSION_REQUIRED` |
| 请求方法不是 GET / HEAD / OPTIONS（4.2 的两个接口不走本表，见下） | 403 `ADMIN_VIEW_READ_ONLY` |
| 接口不在放行清单内 | 403 `ADMIN_VIEW_NOT_AVAILABLE` |
| 以上都不命中 | 以目标租户、管理员自己的用户 ID、角色 viewer 进入接口 |

4.2 的两个视图会话接口忽略只读头，按普通后台接口处理，不走上表。否则会话到期后带着只读头的页面无法续期。

- 不带这个请求头的请求，行为与现在完全一致。
- 请求头只对会话接口有意义。`/internal`、`/mcp` 不加载会话，不识别这个请求头。
- 带只读头的请求调用后台接口（`/api/v1/admin/*`）同样受限：除 4.2 的两个接口外都不在放行清单内。

### 4.4 只读护栏

三层都要有，任何一层单独都不够。

1. **入口层**：按 4.3 拦截非读方法和清单外的接口。
2. **角色层**：只读视角下的角色恒为 `viewer`。所有读取成员关系或角色的代码都经由同一个入口取得「租户、用户、角色」，查不到成员关系时一律拒绝，不能再当作可写角色。3.1 列出的 5 处要改成这个入口。
3. **读取层**：放行清单里会写库的 GET 逐个处理。
   - `GET sites/{siteId}/prompt-monitoring`：只读视角下不做任何计划对账，不插入时隙。
   - 分析类 GET 的快照缓存、分析状态懒创建：保留，列为已知的技术性写入。
   - 以后把会写库的 GET 加进放行清单时，必须先说明它写什么、只读视角下怎么处理。

不变量：只读视角下的任何请求都不会新建轮次、检测、采集任务、时隙、积分预占或账本记录，也不会修改品牌、提问、竞品、目标、计划、文章、知识库和团队成员。

### 4.5 放行清单

放行按接口逐个登记，清单与一份测试对账：登记了但不存在、存在但没登记而被放行，都会让测试失败。

**一期放行**（全部是 GET，路径相对 `api/v1`。最终登记 57 个 action：原表 51 个，加上 2026-12-12 定稿补充的 `sites/{siteId}`、`sites/{siteId}/prompts/summary`、`sites/{siteId}/prompts/{promptId}`、`sites/{siteId}/analytics/prompts`、`auth/me`，以及同日补登记的 `sites/{siteId}/analytics/prompt-matrix`（只读视角保留的洞察分析页要用）。逐条清单以[跨租户只读视角说明](admin-cross-tenant-view.md)「放行清单」和后端源码为准）

| 分组 | 接口 |
| --- | --- |
| 账号 | `auth/me`：只返回管理员自己的资料，不含目标租户数据 |
| 品牌与配置 | `sites`、`sites/{siteId}`；`sites/{siteId}` 下的 `prompts`、`prompts/summary`、`prompts/{promptId}`、`prompt-groups`、`tags`、`competitors`、`targets`、`collection-schedules`、`prompt-monitoring`；顶层 `collection-targets`、`team/summary`、`team/monitoring-config`、`subscription`、`plans` |
| 监控 | `sites/{siteId}` 下的 `monitoring/task-status`、`monitoring/summary`、`monitoring/models`、`monitoring/records`、`monitoring/records/{checkId}`、`visibility-runs`、`collection-coverage`、`app-collection/status`；`visibility-runs/{runId}`、`visibility-runs/{runId}/checks`、`visibility-checks` |
| 分析 | `sites/{siteId}/analytics` 下的 `brand-dashboard`、`prompt-matrix`、`overview`、`visibility`、`share-of-voice`、`reputation`、`query-fanout`、`citations` 及各自的子路由；`sites/{siteId}/analytics/prompts`（只有列表本身，不含子路由）；`citation-domain-summary` 及其子路由 |

**二期候选**（一期不放行。文章、知识库、内容图片已确认放到二期；积分一期按 viewer 口径不开放，是否单独放开留到二期评估）

- 文章列表与详情、文章监控的汇总与证据。
- 知识库的文件夹、资料列表、用量、条目、产品库、提取任务。
- 内容图片：`<img>` 带不了请求头，需要按「调用者对图片所属租户有有效视图会话」放行。
- 积分余额、账本、用量。

**不放行**

- 一切写接口，包括冻结拦截里标为只读的 4 个 POST 查询（3 个预估对 viewer 本来就返回 403；知识库检索随知识库一起放到二期）。
- `sites/{siteId}` 下的 `analytics/prompts/{promptId}`、`analytics/evidence`、`prompts/{promptId}/checks` 一期不放行。
- 导出与原文件下载：文章导出、知识库原文件下载。
- MCP 令牌、引导流程、文章工作台与生成选项、品牌研究与各类 AI 建议。

### 4.6 角色口径

只读视角的角色就是 `viewer`，不新增角色值。原因：现有代码里「白名单放行」和「不是 viewer 就放行」两种写法并存，新增任何角色值都会被后一种写法当成可写。

由此带来的一期限制：

- 对 viewer 隐藏的字段同样隐藏：监控配置里的计费信息、采集覆盖里的预估补采积分。
- viewer 读不到的接口同样读不到：积分余额、账本、用量。
- 积分余额和最近 10 条账本在后台租户详情里看。

### 4.7 审计

| 动作码 | 何时 | 目标类型 / 目标 ID | 租户 | after | 原因 |
| --- | --- | --- | --- | --- | --- |
| `impersonation.view_start` | 创建视图会话（含续期） | `impersonation` / 视图会话 ID | 目标租户 | `tenantId, siteId, expiresAt, renewedFrom`（续期时为上一条会话的 ID） | 必填 |
| `impersonation.view_end` | 主动结束 | 同上 | 目标租户 | `endedAt` | 空 |

- 与视图会话的写入在同一个事务里，沿用审计表的现有规则。
- 到期自动失效不写审计，起止时间看会话行。
- 查看期间的每个读取请求不逐条记审计。
- 审计表（072）未迁移时沿用现有行为：视图会话照常创建，记一条 Warning。

### 4.8 前端

2026-12-12 前端实现与本节原稿的差别已就地注明（「实现：」），现状以[跨租户只读视角说明](admin-cross-tenant-view.md)「前端」和 `Jogeoai.web` 源码为准。

- **入口**：后台租户详情抽屉、品牌目录行、任务大盘的轮次行、时隙行。每个入口都先弹出原因对话框；提供几个常用原因的快捷选项，仍可自由填写。实现：只有租户详情抽屉和品牌目录行两个入口，快捷选项为「排查采集异常」「客户咨询」「例行巡检」，原因最多 500 字；任务大盘与时隙行的入口由子任务 C 在 F4.1 上线后接入。
- **独立标签页**：只读视角的状态只存在于这个标签页，不写入保存「当前租户」的 localStorage。管理员其他标签页里自己的团队不受影响。实现：状态放在该标签页的 sessionStorage，由 `/admin-view/enter#av=…` 地址片段交接（片段进入后即从地址栏清除，过期的片段不进入）；进入时一个页面生命周期内不变，退出用整页跳转回 `/admin/tenants`。
- **请求头**：只读视角下发 `X-Admin-View-Tenant-Id`，不发 `X-Tenant-Id`。实现：`/auth/*` 和两个视图会话接口两个头都不发。
- **横幅**：固定在顶栏下方，不可关闭，颜色与冻结横幅区分。内容为「只读管理员视角」、租户名、剩余时间、「退出」按钮。租户处于冻结状态时一并提示。实现：深色横幅；系统租户另加标签；倒计时到 0 显示「已到期」与「续期」，不自动弹框；只读视角下不显示冻结横幅。
- **只读表现**：向各页面提供的当前租户角色为 `viewer`，复用现有的 viewer 处理。切换器只列出该租户的品牌，不能切换租户。提问页现有的写入口对 viewer 没有全部禁用，随前端任务一并接到统一的可写判断上。实现：提问页没有写权限时还改为只用 GET 读取监控状态，这两处改动对真实 viewer 成员同样生效。
- **导航**：放行清单以外的页面入口隐藏。实现：路由守卫同时拦截文章、知识库、引导、添加品牌、免费体检和全部后台路由，直接输入地址时回到概览。
- **引导守卫**：只读视角下不跳转 `/onboarding`。未完成引导的租户显示其现有数据。
- **到期**：收到 `ADMIN_VIEW_SESSION_REQUIRED` 时弹出「续期 / 退出」。续期沿用上次的原因，可修改。实现：对话框不能用遮罩或 Esc 关闭。带只读头的请求收到 403 `ADMIN_REQUIRED`、404 `TENANT_NOT_FOUND` 或 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED` 时另弹只能「退出」的对话框。
- **被拒**：收到 `ADMIN_VIEW_READ_ONLY` 或 `ADMIN_VIEW_NOT_AVAILABLE` 时给出统一提示，不跳转。实现：「统一提示」是请求层固定的两句文案，显示在页面原有的错误位置，不另弹全局提示；页面不写这三个码的分支。
- **审计日志页**：`impersonation` 的标签改为「只读视角」，补两个动作码的中文名。实现：「进入只读视角」「退出只读视角」，续期也记为进入。

### 4.9 不做

- 可写的代登录。
- 比系统管理员更细的运营角色，或按租户授权的查看范围。
- 查看期间逐请求的访问日志。
- 向客户展示「管理员查看过你的团队」。

---

## 5. F4.2 全平台任务大盘

### 5.1 接口

| 接口 | 说明 |
| --- | --- |
| `GET /api/v1/admin/monitoring/overview` | 此刻的实时计数，加一个时间窗口的健康度 |
| `GET /api/v1/admin/monitoring/runs` | 跨租户的轮次列表 |

两个接口都仅系统管理员可用（401 / 403 的口径同其他后台接口），只读，不写审计，不需要视图会话。

### 5.2 概览

参数：

| 参数 | 规则 |
| --- | --- |
| `window` | `today`（北京时间自然日）、`24h`、`7d`，默认 `today` |
| `includeSystemTenants` | 默认 `false`：不计首页免费体检租户和已停用的验证题租户 |

返回：

- **实时**（此刻的数量，不受 `window` 影响）
  - 排队中、执行中：按 Provider 与模型分组，附合计。判定规则与租户侧「任务透视」相同。
  - 分析中：规则解析、口碑判定两个合计。
  - 进行中的轮次数、涉及的租户数。
  - 最早一条仍在排队的检测的创建时间。
- **窗口健康度**
  - 已完成、失败、未采集、成功率：合计，并按 Provider 与模型分组。
  - 失败原因 Top 10：原因码、类别（失败 / 未采集）、数量、涉及的 Provider。
- 每个分组带 `provider`、`engine`，以及按 `MonitoringProviders.Channel` 得到的 `channel`（api / app / web），供前端折叠展示。
- `generatedAt`：数据生成时间。

口径：

- 已完成、失败、未采集与品牌目录的「今日检测数」是同一口径：完成按完成时间归入窗口；失败（`failed`）和未采集（`cancelled`）按完成时间归入，没有完成时间的按创建时间。
- 成功率 = 已完成 ÷（已完成 + 失败 + 未采集）。分母为 0 时为空，不显示 0%。
- 不套用模型显示开关和采集渠道开关，与品牌目录一致。
- 同一时刻、同样的筛选下，`window=today` 的合计应等于品牌目录各行之和。
- 桌面网页采集器失败时不回写检测状态。该 Provider 的分组单独给出失败的采集任务数，不并入成功率，页面注明。
- 不设「安卓网页」分组。历史上的安卓网页回答归在其原有 Provider 下。

### 5.3 轮次列表

参数（可组合）：

| 参数 | 规则 |
| --- | --- |
| `state` | `active`（queued、running，默认）、`finished`、`all` |
| `status` | 精确状态，可多值：queued、running、succeeded、partial_failed、failed、cancelled |
| `tenantId`、`siteId`、`provider` | 精确匹配 |
| `minFailureRate` | 0 到 1。只对已结束的轮次生效：（检测总数 − 成功）÷ 检测总数不低于该值，失败与未采集都算 |
| `stuckMinutes` | 只对进行中的轮次生效：创建至今超过该分钟数 |
| `from`、`to` | 按创建时间，ISO 8601 带时区。不传时：`state=active` 不设时间范围，`finished` 和 `all` 默认最近 24 小时。跨度不超过 7 天 |
| `cursor`、`limit` | 按创建时间倒序游标分页；`limit` 1 到 100，默认 50 |

每行：轮次 ID、租户（ID、名称、状态）、品牌（ID、名称）、Provider 数组（一个轮次可以含多个 Provider）与渠道、是否由计划时隙创建、状态、检测数（总数、成功、失败、未采集、未结束）、创建时间、结束时间、耗时、出现最多的错误码。

- 错误码取值、参数校验的错误码沿用品牌目录的写法（`INVALID_LIMIT`、`INVALID_CURSOR`、`INVALID_QUERY`）。
- 「失败率高」不做排序，只做筛选：游标分页按时间排序才稳定。

### 5.4 前端

- 后台新增「任务监控」页，含「任务大盘」「轮次」「计划时隙」三个页签。
- 实时计数每 15 秒刷新一次，页面不可见时暂停。窗口健康度随窗口切换和手动刷新更新。
- 页面顶部并排显示 Cloro key 池状态和 App 队列容量，直接调用现有的两个后台接口，不新增后端。
- 轮次行可以点「只读查看」进入 F4.1（F4.1 上线前不显示这个按钮）。

---

## 6. F4.3 计划时隙执行监控

### 6.1 接口

`GET /api/v1/admin/monitoring/schedule-slots`，仅系统管理员可用，只读。

| 参数 | 规则 |
| --- | --- |
| `date` | 北京时间日期 `yyyy-MM-dd`，默认今天。按时隙的物化时间归日。最早可查 30 天前 |
| `kind` | `daily`（主计划、凌晨计划）、`app`（App 计划、App 晚间计划）、`custom` |
| `outcome` | 见 6.2，可多值 |
| `skipCode` | 精确匹配，只匹配状态为 skipped 的时隙 |
| `problemOnly` | `true` 时只返回 6.3 定义的异常时隙 |
| `tenantId`、`siteId` | 精确匹配 |
| `cursor`、`limit` | 按物化时间倒序游标分页；`limit` 1 到 100，默认 50 |

返回 `{ date, summary, items, nextCursor }`。

- `summary`（当天全量，只受 `date` 和是否计入系统租户影响，不受分页和其余筛选项影响）
  - 按计划类型 × 执行结果的数量。
  - 跳过原因分布：当天实际出现的每个原因码、数量、涉及的租户数。前端的筛选项由它生成，不写死枚举。
  - 异常租户：有异常时隙的租户，按异常数倒序，最多 50 个，每个带异常数和最多的原因。
  - 逾期未生成时隙的计划数（见 6.4）。
- `items` 每行：时隙 ID、租户（ID、名称、状态）、品牌（ID、名称）、计划（ID、名称、类型）、当地时隙时刻与时区、物化时间、状态、执行结果、跳过原因码与说明、说明码、错过的时隙数、关联轮次（ID、状态、检测数）。

### 6.2 执行结果

时隙自身只有三个状态，执行结果由时隙和关联轮次一起得出。

| 执行结果 | 条件 |
| --- | --- |
| `pending` | 时隙 pending，物化至今不超过 15 分钟 |
| `overdue` | 时隙 pending，物化至今超过 15 分钟 |
| `skipped` | 时隙 skipped |
| `running` | 时隙 completed，关联轮次 queued 或 running |
| `succeeded` | 关联轮次 succeeded |
| `partial_failed` | 关联轮次 partial_failed |
| `failed` | 关联轮次 failed |
| `not_collected` | 关联轮次 cancelled（App 全部未采集） |
| `completed` | 时隙 completed 但没有关联轮次 |

completed 时隙上的说明码（如部分目标被跳过）单独放在 `noteCode`，不参与 `skipCode` 筛选。

### 6.3 异常与正常跳过

「漏采」指异常时隙：`overdue`、`failed`、`partial_failed`、`not_collected`，以及原因不在「正常跳过」名单里的 `skipped`。

- 正常跳过指按规则本来就不该采的情况，例如频率未到期。名单在设计阶段对照全部跳过原因码逐个确定，并写进接口文档。
- 名单之外的原因码一律算异常，包括以后新增的码。
- `CREDIT_INSUFFICIENT`、`CLORO_KEY_POOL_EXHAUSTED`、`TENANT_FROZEN`、`APP_CHANNEL_NOT_OPEN` 属于异常。
- `MONITORING_SELECTION_EMPTY`、`MONITORING_ACTIVATION_PENDING` 只看原因码分不出正常与故障，暂按异常（2026-12-12 设计阶段定下）。

### 6.4 逾期未生成时隙的计划

Worker 停止时不会有新时隙，只看时隙表发现不了。因此另外给出：已启用、下一个时隙时间早于当前时间 15 分钟以上的计划。

- `summary` 里给数量。
- `GET /api/v1/admin/monitoring/overdue-schedules` 给列表：租户、品牌、计划名与类型、应执行时间、已逾期时长。游标分页。

### 6.5 不做

- 被永久停用的计划（品牌归档等）不产生时隙，不在本接口内。用品牌目录的「每日监控状态」筛选查看。
- 在后台重跑时隙或手动补采。

---

## 7. F4.4 免登录公开页面（追加）

### 7.1 对需求的理解

参考图是一个按行业分类的公开品牌榜：行业页签、细分榜、周榜日期、AI 平台筛选，列为品牌提及率、提及次数、平均提及排名、正面 / 中性情感倾向、品牌得分。本节按「公开的行业品牌榜」评审，2026-12-12 已确认需求就是这个意思。

把 F4.2 的运营大盘免登录公开不在范围内：它会暴露客户名称、采集量、失败原因和平台容量。

### 7.2 评审结论

| 方面 | 结论 |
| --- | --- |
| 数据来源 | 不能用客户租户的数据。客户的提问、品牌表现和竞品名单属于客户；而且每个客户的提问都围绕自己的品牌，拿来排名不公平。需要平台自建基准：内部榜单租户、按行业设计的中立问题集、每个榜单一份品牌名单 |
| 行业与品牌归属 | 品牌现在没有行业或品类字段，也没有去重的全局品牌库（`sites` 归属租户）。榜单、问题集、品牌名单都要新建并长期维护 |
| 提及率、提及次数、平均排名 | 现有分析已能对「一个品牌加它配置的竞品」算出这三项（`share-of-voice/leaderboard`），可以复用计算口径 |
| 情感倾向、品牌得分 | 现在只给本品牌计算，竞品没有。要给榜单上每个品牌都算，口碑判定的模型调用量按品牌数成倍增加；曝光分的公式含「自有引用率」，对榜单品牌不适用，需要另定公式并另起名称 |
| 「实时」 | 回答是批量采集的，做不到实时，也没有必要。改为定期更新并标注数据更新时间，榜单按周发布 |
| 公开访问 | 现有的分析查询会写快照并加行锁，不能直接给匿名请求用。榜单结果要预先算好存成已发布的快照，公开接口只读快照，加缓存和按 IP 限流，并登记进匿名白名单测试 |
| 成本 | 每周回答数 = 榜单数 × 问题数 × 平台数 × 每周轮数。按 50 个问题、4 个平台算，一个榜单每周采一轮是 200 次回答，每天一轮是 1,400 次。参考图的规模（约 10 个行业，每个行业十余个细分榜）在同样假设下约为每周 2 万到 14 万次 |
| 合规 | 公开展示第三方品牌的名称、商标和排名，需要方法说明、样本量披露、中性措辞和申诉更正入口。不展示负面标签 |
| 搜索可见性 | 前端是单页应用，公开路由在浏览器端渲染。想从搜索引擎获客，需要像 `/blog` 那样由后端输出页面 |

### 7.3 建议的最小范围

- 1 个行业、1 个综合榜，走国内 API 渠道，每周发布一期。
- 列：排名、品牌、提及率、提及次数、平均提及排名。情感倾向和品牌得分放到下一期。
- 平台筛选：全部、豆包、DeepSeek、元宝、千问。
- 每期由管理员在后台确认后发布，可以下线。
- 页面带方法说明、样本量、数据更新时间，以及「提升 AI 曝光」入口（指向注册或现有的免费体检）。
- 需要迁移（榜单定义、已发布快照、内部榜单租户），并把榜单租户加入系统租户名单，使它不进入运营统计。

### 7.4 与本 PRD 其余部分的关系

F4.4 与 F4.1 到 F4.3 没有代码依赖。它是一条独立的产品线，主要成本在问题集和品牌名单的持续运营。

2026-12-12 已确认：做公开的行业品牌榜，独立立项，不属于 M4，另写 PRD、另建任务。数据渠道和更新频率在那个项目立项时确定，7.3 的范围只是评审时的设想。本节的评审结论和范围轮廓作为那个项目的输入。

---

## 8. 非功能要求

- **鉴权顺序**：所有新增后台接口第一行校验系统管理员，先于任何读写。测试覆盖 401、403 且零 Store 调用。
- **默认拒绝**：只读视角的放行清单、冻结豁免清单、匿名白名单三者互不影响。本期不新增匿名接口。
- **一处解析**：冻结拦截、只读护栏、Controller 对「这次请求指向哪个租户」的判断必须出自同一段逻辑。
- **不缓存会话**：管理员身份、视图会话、租户状态每次请求读库，撤销在下一次请求生效。
- **性能**：只读视角每个请求最多增加一次带索引的查询。概览的实时部分服务端缓存不超过 10 秒，窗口部分不超过 60 秒。7 天窗口和时隙列表在开工前用生产量级的数据核对执行计划；需要加索引时单独出迁移。
- **时间**：「今日」和 `date` 统一按北京时间。响应里的时间戳都带时区。
- **文档**：新增的 Controller、DTO、枚举使用中文 XML 注释。契约变更后重新生成前端类型，并同步两边 README。

---

## 9. 发布与回滚

**F4.1**

1. 用应用账号执行视图会话表的迁移（`--default-character-set=utf8mb4`）。
2. 发布 API。Worker 的行为不变；是否需要随下次发布带上依赖注册，在设计阶段确定。
3. 发布前端。
4. 回滚：先回退前端和 API，再回滚迁移。回滚迁移会删除视图会话记录，审计记录保留。

**F4.2、F4.3**

- 没有迁移（除非核对执行计划后需要加索引）。只发布 API，再发布前端。
- 回滚：回退前端和 API 即可。

两部分可以分开发布，先后不限。F4.1 未上线时，大盘里的「只读查看」入口不显示。

---

## 10. 验收清单

### F4.1

- [ ] 非成员的系统管理员创建视图会话后，带只读头读取放行清单内的每个接口都返回 200，数据属于目标租户。
- [ ] 没有视图会话或会话过期时，带只读头的请求返回 403 `ADMIN_VIEW_SESSION_REQUIRED`。
- [ ] 非系统管理员带只读头，返回 403 `ADMIN_REQUIRED` 且零 Store 调用，即使该用户是目标租户的成员。
- [ ] 黑盒测试：每一个租户侧写接口在只读视角下都返回 403 `ADMIN_VIEW_READ_ONLY`，零 Store 调用。
- [ ] 黑盒测试：每一个不在放行清单内的 GET 在只读视角下都返回 403 `ADMIN_VIEW_NOT_AVAILABLE`。
- [ ] 清单对账测试：放行清单与实际路由一致。
- [ ] 第二道防线：绕过入口层直接调用时，3.1 的 5 处角色判断对只读视角都判为不可写。
- [ ] 在隔离库上：只读视角读取 `prompt-monitoring` 前后，`site_targets`、`collection_schedules`、`schedule_slots` 的行没有变化；对照组（成员读取）会发生对账。
- [ ] 4.3 的每一行都有对应用例，包括两个请求头同时出现、请求头格式错误、租户不存在。
- [ ] 创建、续期、主动结束各写一条审计，目标类型为 `impersonation`，租户为目标租户，原因正确。
- [ ] 不带只读头的请求行为不变：现有的会话、冻结、viewer 写入拦截测试全部通过。
- [ ] 前端：横幅在所有租户侧页面可见且不可关闭；写操作入口不可用；退出后回到后台；管理员自己团队的当前租户选择没有被改动。
- [ ] 真实后端走查一次：进入、查看监控与分析、到期续期、退出、审计日志可查。

### F4.2

- [ ] 同一时刻 `window=today` 的合计等于品牌目录各行今日检测数之和（相同的系统租户筛选）。
- [ ] 实时的排队中、执行中、分析中，对单个品牌筛选时与租户侧「任务透视」一致（关闭模型与渠道开关的影响后）。
- [ ] 分母为 0 的分组成功率为空。
- [ ] 轮次列表的每个筛选参数、游标翻页、参数校验错误都有用例。
- [ ] 401、403 且零 Store 调用；Swagger 中文说明。

### F4.3

- [ ] 9 种执行结果各有用例。
- [ ] `skipCode` 只匹配 skipped 的时隙；completed 时隙上的说明码不被匹配。
- [ ] `summary` 的跳过原因分布与 `items` 全量统计一致。
- [ ] 正常跳过名单内的原因不计入异常；名单外的未知原因计入异常。
- [ ] 逾期未生成时隙的计划能被列出。
- [ ] 401、403 且零 Store 调用；Swagger 中文说明。

---

## 11. 风险与缓解

| 风险 | 说明 | 缓解 |
| --- | --- | --- |
| 放开租户解析后，原本靠它兜底的判断失效 | 5 处角色判断查不到成员关系时按可写处理 | 角色判断收敛到一个入口；黑盒测试覆盖全部写接口 |
| 管理员查看触发采集 | `GET prompt-monitoring` 的对账会插入 App 即时时隙 | 只读视角下跳过对账；用隔离库测试证明前后无变化 |
| 新增的 GET 被自动暴露给跨租户访问 | 以后新增的接口可能返回敏感内容或带写入 | 显式放行清单加对账测试 |
| 前端把别人的租户写进本地状态 | 当前租户存在 localStorage，多个标签页共享 | 只读视角的状态只存在于当前标签页 |
| 新角色值被当成可写 | 前后端都有「不是 viewer 就可写」的写法 | 不新增角色值，只读视角就是 viewer |
| 审计可以被绕过 | 审计由前端主动登记时，直接调接口不留痕 | 视图会话由服务端校验，没有会话就拒绝 |
| 大盘查询拖慢数据库 | `visibility_checks` 没有跨租户可用的时间索引，生产量级未知 | 开工前核对执行计划；服务端短缓存；窗口上限 7 天 |
| 大盘数字与租户页面对不上 | 模型显示开关、渠道开关、系统租户的处理不同 | 口径写进接口文档；验收里与品牌目录、任务透视对账 |
| 跳过原因被误判 | 原因码是开放集合，有的跳过属于正常 | 维护正常跳过名单，名单外一律算异常 |
| 公开榜单引发品牌方异议 | 公开第三方品牌的排名 | 方法说明、样本量披露、申诉入口、人工确认后发布 |

---

## 12. 已确认的决定

Q1 到 Q8 由用户在 2026-12-12 确认。

| 编号 | 问题 | 决定 |
| --- | --- | --- |
| Q1 | 查看权怎么授予：服务端视图会话加请求头，还是只用请求头、由前端登记审计（原稿） | 服务端视图会话。多一张表，换来绕不过去的记录和自动到期 |
| Q2 | 进入时原因是否必填 | 必填，提供快捷选项，续期沿用上次的原因 |
| Q3 | 视图会话多长 | 固定 60 分钟，不随使用延长，到期续期 |
| Q4 | 文章和知识库是否在一期开放 | 文章、知识库、内容图片放到二期，不含导出与原文件下载 |
| Q5 | 只读视角是否要看到积分余额、账本和计费字段 | 一期完全按 viewer 口径，积分在后台租户详情看 |
| Q6 | 大盘按什么分组 | 按 Provider 与模型分组，附 api / app / web 标签；不设「安卓网页」 |
| Q7 | 大盘默认是否包含系统租户 | 默认不计入，页面提供开关 |
| Q8 | F4.4 指的是公开的行业品牌榜，还是公开运营大盘 | 公开的行业品牌榜，独立立项，不属于 M4；公开运营大盘不做 |
| Q9 | F4.4 的数据渠道和更新频率 | 已移交公开品牌榜的独立项目，在那边立项时确定，不阻塞 M4 |

F4.1 相关的 Q1 到 Q5 已在后端源码中按上表落地（2026-12-12，子任务 `12-12-admin-view-backend`）。同日定稿的补充决定：两个视图会话接口忽略只读头；补充放行 `sites/{siteId}`、`sites/{siteId}/prompts/summary`、`sites/{siteId}/prompts/{promptId}`、`sites/{siteId}/analytics/prompts`、`auth/me`，另外 `analytics/prompts/{promptId}`、`analytics/evidence`、`prompts/{promptId}/checks` 一期不放行；表未迁移的 503 排在不读库的 401 / 403 / 400 之后；新错误码 `ADMIN_VIEW_SESSION_NOT_FOUND`，`siteId` 不属于该租户用 `RESOURCE_NOT_FOUND`；续期审计带 `renewedFrom`。Q2 的「快捷选项、续期沿用上次原因」属于前端。实现现状与验证范围见 [跨租户只读视角说明](admin-cross-tenant-view.md)。

---

## 13. 任务拆分

Trellis 父任务 `12-12-admin-m4-cross-tenant-view-monitoring` 保存子任务划分和跨子任务验收，下表是它的三个子任务（目录都在 `.trellis/tasks/` 下）。

| 任务 | Trellis 目录 | 内容 | 顺序与依赖 |
| --- | --- | --- | --- |
| A | `12-12-admin-view-backend` | F4.1 后端：视图会话、请求识别、三层护栏、放行清单、审计 | 不依赖其他任务 |
| B | `12-12-admin-view-frontend` | F4.1 前端：入口、独立标签页、横幅、只读表现 | A 的契约 |
| C | `12-12-admin-monitoring-overview` | F4.2、F4.3 后端与后台「任务监控」页 | 不依赖 A、B |

A 和 C 改动的文件不重叠，可以并行。C 不改鉴权，风险最低，可以先发布。

F4.4 公开品牌榜已确认独立立项，不属于 M4，不在上表内。
