# 系统管理员跨租户只读视角（迁移 077）

系统管理员不加入客户团队，就能用租户侧接口按 viewer 口径读取任意租户的监控、分析和配置。查看权由服务端的视图会话授予，固定 60 分钟；进入、续期和主动结束都写后台审计。需求与设计见 `.trellis/tasks/archive/2026-12/12-12-admin-view-backend/`（`prd.md`、`design.md`、`implement.md`），源 PRD 是 [管理员跨租户只读视角与全平台任务大盘 PRD](admin-cross-tenant-view-monitoring-prd.md) 第 4 节。本文与源码不一致时以源码为准。

**状态（2026-12-12）**
- 已完成：后端源码（视图会话表迁移 077、两个后台接口、请求识别中间件、默认会话策略的第三个授权要求、57 个放行接口的登记、`prompt-monitoring` 的纯读路径、审计）。
- 证据：构建、进程内测试、隔离库上的 SQL 测试，以及 2026-12-12 在本机真实后端上的一次走查，逐项见文末「验证状态」。
- 前端（`Jogeoai.web`，`12-12-admin-view-frontend`）：源码已完成，有定向测试、构建、内存夹具走查和同一次真实后端走查，见下文「前端」。
- 本机：开发库 `jogeoai` 已于 2026-12-12 执行 077（公开品牌榜会话经用户逐项同意，应用账号、utf8mb4），5260 的 API / Worker 于 15:37:40 同时重建。
- **没有验证**：真实后端上带只读头的写请求被拒（只有隔离库与进程内测试）；逐个放行接口的 200；未登录 401、续期与到期的真实表现；服务器网关是否透传 `X-Admin-View-Tenant-Id`；普通浏览器的多标签页；没有发布到任何环境。

## 使用流程

1. 管理员在后台对某个租户调用 `POST /api/v1/admin/view-sessions`，填写原因，拿到 `viewSessionId` 和 `expiresAt`。
2. 之后在有效期内，给租户侧的放行接口（全部是 GET）带请求头 `X-Admin-View-Tenant-Id: <目标租户 ID>`，**不带** `X-Tenant-Id`。接口以目标租户、管理员自己的用户 ID、角色 `viewer` 处理请求。
3. 到期后再次调用创建接口即续期（同一管理员对同一租户同时只有一条有效会话）。查看结束时调用 `POST /api/v1/admin/view-sessions/{viewSessionId}/end`。

前端约定：只在只读视角标签页的租户侧 API 请求上带这个请求头；两个视图会话接口、`/auth/*` 和匿名页面不带。前端已按此实现，见下文「前端」。

## 接口

两个接口都在 `AdminViewSessionsController`，仅系统管理员可用，权限校验在任何读写之前：未登录 401 `AUTHENTICATION_REQUIRED`，非系统管理员 403 `ADMIN_REQUIRED`。管理员自己的租户被冻结时这两个接口仍然可用（冻结豁免 `SystemAdministrator`）。

| 接口 | 请求 | 成功响应 |
| --- | --- | --- |
| `POST /api/v1/admin/view-sessions` | `{ tenantId, siteId?, reason }` | 200 `{ viewSessionId, tenant: { tenantId, name, status, isSystemTenant }, siteId, expiresAt }` |
| `POST /api/v1/admin/view-sessions/{viewSessionId}/end` | 无请求体 | 200 `{ viewSessionId, changed, endedAt }` |

- `reason` 必填，去掉首尾空白后 1–500 字符，写进审计行的 `reason` 列。
- `siteId` 可选，只记录进入时所在的品牌，不限制可看的品牌；给了就必须属于该租户。
- 冻结的租户、系统租户可以查看；管理员自己是目标租户成员时也可以创建，查看期间同样只读。
- 有效期固定 60 分钟（`AdminViewSessionRules.Lifetime`，不是配置项），不随请求延长。
- 再次创建时，同一管理员对同一租户未结束的旧行被关闭：旧行未到期记为 `renewed`（续期），已到期记为 `expired`。
- 结束：会话已经结束或已经到期时返回 200、`changed = false`，不写审计。`endedAt` 是会话失效的时间：本次或之前的结束时间；因到期失效而未被关闭的会话返回到期时间。
- **这两个接口带不带 `X-Admin-View-Tenant-Id` 结果相同**（请求头被忽略），所以会话到期后可以带着只读头续期。

### 错误码

| 情况 | 结果 |
| --- | --- |
| 未登录 | 401 `AUTHENTICATION_REQUIRED` |
| 不是系统管理员 | 403 `ADMIN_REQUIRED` |
| 原因不合法 | 400 `INVALID_REASON` |
| `tenantId` 缺失或是全零 GUID | 400 `INVALID_ADMIN_VIEW_TENANT` |
| 租户不存在或已删除 | 404 `TENANT_NOT_FOUND` |
| `siteId` 不属于该租户（全零 GUID 按不存在处理，未单独测试） | 404 `RESOURCE_NOT_FOUND` |
| 结束：会话不存在，或不是自己的 | 404 `ADMIN_VIEW_SESSION_NOT_FOUND` |
| 创建事务内复核：操作人已不是系统管理员或账号已停用 | 403 `ADMIN_REQUIRED` |
| 视图会话表（077）不存在 | 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED` |

非法 GUID 的路由参数由路由约束返回 404，非法 JSON 由框架模型绑定返回 400，都不会到达 Store。

## 请求头与判定表

带 `X-Admin-View-Tenant-Id` 的请求（按键是否存在判断，值为空白也算带了）在授权阶段处理，早于模型绑定和 Controller 激活。自上而下取第一个命中的结果：

| 顺序 | 条件 | 结果 | 读库 |
| --- | --- | --- | --- |
| 1 | 没有真实会话（含 Development 兼容桥） | 401 `AUTHENTICATION_REQUIRED` | 否 |
| 2 | 不是系统管理员 | 403 `ADMIN_REQUIRED`（不回退到成员身份，不透露租户是否存在） | 否 |
| 3 | 同时带非空白的 `X-Tenant-Id` | 400 `TENANT_HEADER_CONFLICT` | 否 |
| 4 | 只读头不是恰好一个有效的非空 GUID | 400 `INVALID_ADMIN_VIEW_TENANT` | 否 |
| — | 视图会话表（077）不存在 | 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED` | 是（一次查询） |
| 5 | 租户不存在或已删除 | 404 `TENANT_NOT_FOUND` | 同上 |
| 6 | 没有有效的视图会话 | 403 `ADMIN_VIEW_SESSION_REQUIRED` | 同上 |
| 7 | 方法不是 GET / HEAD / OPTIONS | 403 `ADMIN_VIEW_READ_ONLY` | 否 |
| 8 | 接口不在放行清单内 | 403 `ADMIN_VIEW_NOT_AVAILABLE` | 否 |
| 9 | 其余 | 以目标租户、管理员自己的用户 ID、角色 `viewer` 进入接口 | — |

- 第 1–4 步不读库：非管理员带只读头时，除会话校验外没有任何 Store 调用。
- 管理员标记来自每个请求的会话校验（账号须为 `active`），撤销或停用在下一次请求生效。会话的结束、续期、到期也都在下一次请求生效，不缓存。
- 其他情况：
  - 两个视图会话接口：请求头被忽略（见上）。
  - `[AllowAnonymous]` 接口（登录、退出、公开榜单页等）：不评估会话策略，请求头不起作用。`/internal`、`/mcp` 不加载会话，也不识别这个请求头。
  - 后台接口 `/api/v1/admin/*` 的 GET 带只读头：403 `ADMIN_VIEW_NOT_AVAILABLE`。
  - 目标租户已冻结：读照常；写请求是 `ADMIN_VIEW_READ_ONLY`，不是 `TENANT_FROZEN`。
  - 不带这个请求头：行为与改动前完全一致。

### 三层只读护栏

1. **入口层**：上表第 7、8 行（`AdminViewHandler`，默认会话策略的第三个授权要求）。
2. **角色层**：只读视角的角色恒为 `viewer`。成员关系与角色的读取都经由 `TenantContextResolver`（`RequireAccess` / `TryResolveAccess` / `FindMembership` / `Memberships`），只读视角下不回退到成员关系，也不回退到兼容桥。`TenantWriteAccess.Require` 在只读视角下一律 403 `ADMIN_VIEW_READ_ONLY`，5 处 viewer 判断（可见性轮次、知识库、采集计划、监控进度、采集覆盖）判为不可写。
3. **读取层**：`GET sites/{siteId}/prompt-monitoring` 在只读视角下走 `IPromptMonitoringService.ReadAsync`：不对账、不建计划、不插入时隙。

## 放行清单

共 58 个 action，全部是 GET，路径相对 `api/v1`。源 PRD 4.5 表里的 51 个，加上 2026-12-12 定稿补充的 5 个（标「补充」）、2026-12-12 补登记的 `analytics/prompt-matrix`（标「补登记」：只读视角保留的洞察分析页调用它，读路径与品牌概览相同，只有下文「已知限制」里的技术性写入），以及 2026-12-16 随迁移 086 新增的回答长截图读图（标「086」）。登记方式是 action 上的 `[AdminViewReadable(AdminViewArea.…)]`，清单由 `AdminViewEndpointTests.ReadableEndpointsMatchTheReviewedList` 对账。

**品牌与配置（16 个，`Configuration`）**：`sites`、`sites/{siteId}`（补充）、`sites/{siteId}/prompts`、`sites/{siteId}/prompts/summary`（补充）、`sites/{siteId}/prompts/{promptId}`（补充）、`sites/{siteId}/prompt-groups`、`sites/{siteId}/tags`、`sites/{siteId}/competitors`、`sites/{siteId}/targets`、`collection-targets`、`sites/{siteId}/collection-schedules`、`sites/{siteId}/prompt-monitoring`、`team/summary`、`team/monitoring-config`、`subscription`、`plans`。

**监控（12 个，`Monitoring`）**：`sites/{siteId}/monitoring/` 下的 `task-status`、`summary`、`models`、`records`、`records/{checkId}`、`records/{checkId}/screenshot`（086）；`sites/{siteId}/visibility-runs`、`visibility-runs/{runId}`、`visibility-runs/{runId}/checks`、`visibility-checks/{checkId}`、`sites/{siteId}/collection-coverage`、`sites/{siteId}/app-collection/status`。

**分析（29 个，`Analytics`，前缀 `sites/{siteId}/analytics/`）**：`prompts`（补充）、`brand-dashboard`、`brand-dashboard/breakdowns`、`prompt-matrix`（补登记）、`overview`、`visibility`、`share-of-voice`、`share-of-voice/leaderboard`、`reputation`、`query-fanout`、`query-fanout/queries`、`query-fanout/queries/{queryHash}`、`query-fanout/terms`、`query-fanout/evidence`、`citations`、`citations/urls`、`citations/urls/{urlHash}`、`citations/domains`、`citations/domains/{domain}`、`citations/changes`、`citations/gaps`、`citations/google-internal`、`citations/evidence`，以及 `citation-domain-summary` 与它的 `domains`、`urls`、`evidence`、`domain-detail`、`url-prompts`。

**账号（1 个，`Account`）**：`auth/me`（补充）。只返回管理员自己的资料和成员关系，与不带只读头时相同，不含目标租户的数据。

**不放行**（默认拒绝，不需要标注）：

- 一切写接口，包括冻结豁免里标为只读的 4 个 POST 查询。
- `sites/{siteId}/analytics/prompts/{promptId}`、`sites/{siteId}/analytics/evidence`、`sites/{siteId}/prompts/{promptId}/checks`（一期不放行）。
- 文章、文章监控、文章工作台、生成选项、知识库、产品库、内容图片、积分（`credits`、`credits/ledger`、`credits/usage`）、MCP 令牌、引导流程、品牌研究、各类建议；导出与原文件下载；`analysis-jobs/{jobId}`、`reputation-jobs/{jobId}`、`site-icons/{domain}`；全部 `/api/v1/admin/*`。
- 2026-12-12 之后新增的租户侧 GET 都不在清单里，默认拒绝（`analytics/prompt-matrix` 已补登记，见上）。

新增放行要同时改三处：action 上的特性、`AdminViewEndpointTests` 里的清单、`.trellis/spec/backend/authorization.md` 第 15 节的表。会写库的 GET 加进清单之前，必须先写明它写什么、只读视角下怎么处理。

## viewer 口径带来的限制

只读视角完全按 viewer 处理，不为管理员单独放开（2026-12-12 确认）：

- `prompt-monitoring` 的 `billing` 为空；`collection-coverage` 的两个预估补采积分为空；`team/monitoring-config` 的 `canEdit` 为假。
- 积分余额、账本和用量接口不可读（403 `ADMIN_VIEW_NOT_AVAILABLE`），积分在后台租户详情里看。
- 系统租户没有订阅和成员，对它读 `subscription` 等接口得到的是这些接口对这类租户原有的错误。
- `team/summary` 等接口收到的用户 ID 是管理员自己的。放行清单内没有按用户 ID 写业务行的接口。

## 审计

| 动作码 | 何时 | 目标类型 / 目标 ID | 租户 | 原因 | before | after |
| --- | --- | --- | --- | --- | --- | --- |
| `impersonation.view_start` | 创建，含续期 | `impersonation` / 视图会话 ID | 目标租户 | 请求里的原因 | 空 | `tenantId, siteId, expiresAt`；续期时多一个 `renewedFrom` |
| `impersonation.view_end` | 主动结束 | 同上 | 目标租户 | 空 | 空 | `endedAt` |

- `renewedFrom` 是被取代的视图会话 ID，只在旧会话还没到期时出现；首次进入和过期后重新进入不带。
- 与视图会话的写入同事务，审计写入失败时视图会话回滚。审计表（072）未迁移时视图会话照常创建，记一条 Warning。
- 到期自动失效、重复结束、结束已到期的会话不写审计。读取请求不逐条记审计。
- 在审计日志接口里按 `targetType=impersonation` 可查到这两类记录。

## 迁移、发布与回滚

`db/migrations/077_admin_view_sessions.sql` 只新建 `admin_view_sessions` 一张表，不改已有表；审计的 `impersonation` 目标类型在 072 里已经合法。应用账号即可执行，mysql 客户端须加 `--default-character-set=utf8mb4`；可重放（`CREATE TABLE IF NOT EXISTS`）；API / Worker 启动时不执行它。文件头有预检语句和可选清理语句。

发布顺序：

1. 用应用账号执行 077。
2. 发布 API。Worker 不读写这张表，不需要同时发布，下次发布时带上共享程序集即可。
3. 发布前确认网关（以及本机 vite 代理）会把 `X-Admin-View-Tenant-Id` 原样传给 API。API 的 CORS 是 `AllowAnyHeader`，不需要改。
4. 重新生成 `Jogeoai.web` 的接口类型，发布前端。

各种次序下的行为：

| 状态 | 行为 |
| --- | --- |
| 新 API，未执行 077 | 两个接口和到达读库一步的带头请求返回 503；其他请求不受影响 |
| 旧 API，已执行 077 | 没有人读写这张表；带只读头的请求按旧逻辑处理（请求头被忽略，按成员关系解析） |
| 新 API，旧前端 | 没有人发只读头，行为与现在相同 |

回滚：先回退前端和 API，再执行 `db/migrations/rollback/077_admin_view_sessions_rollback.sql`（删表，视图会话记录随之丢失，审计记录保留）。也可以先回滚数据库：新版 API 自动退回未迁移行为（503）。执行回滚前用文件头的统计语句列明对象、备份并取得确认。

## 已知限制

- **分析类 GET 的技术性写入保留。** 只读视角读分析接口时仍会锁 `sites`、`site_analysis_state` 行，懒创建 `analysis_releases`、`site_analysis_state`，插入 `analytics_snapshots` 和投影缓存。这些行属于目标租户，与冻结租户的处理一致，不算业务写入。
- **管理员带只读头的请求都会查一次库，非 1146 的数据库错误时返回 500。** 中间件只看请求头和会话，不看 endpoint：只要是系统管理员、通过了前四步，就查一次视图会话表，匿名接口和两个视图会话接口也一样（它们随后忽略这个结果）。查库遇到 1146（表不存在）以外的数据库错误时异常照常抛出，这些接口返回 500。维持设计、不改代码：前端只在只读视角标签页的租户侧 API 请求上带这个头，视图会话接口和匿名页面不带。
- **`EndAsync` 不在事务内复核管理员身份。** 创建事务会锁操作人自己的 `auth_users` 行并复核管理员标记；结束只依赖 Controller 的 `SystemAdministratorAccess` 校验。结束的只能是本人的会话，属于降权操作，维持设计、不改代码。
- **只在请求开始时校验。** 到期或结束之前已经开始的请求会正常完成。
- **过期的行可能长期保持未结束。** 它们靠 `expires_at` 判为无效，下一次创建时才被关闭为 `expired`。
- **没有逐请求的访问记录。** 审计只有进入、续期和主动结束，到期时间看会话行。
- **Development 兼容桥不能用只读视角。** 没有会话时带只读头一律 401。
- **普通 viewer 的 `GET prompt-monitoring` 仍会触发对账。** 这是现有行为，本任务不改；只有只读视角走纯读。
- **OpenAPI 不逐个声明这个请求头。** 它写在 `AdminViewSessionsController` 的中文说明和本文里。
- **放行清单的写入核对不是编译器级的。** 补充的 5 个接口和补登记的 `prompt-matrix` 逐个从 action 读到 SQL；其余 51 个用脚本在各 Store 文件范围内按方法名展开检索写语句（`INSERT`、`UPDATE … SET`、`DELETE FROM`、`REPLACE`、`GET_LOCK`、`FOR UPDATE`、`ON DUPLICATE KEY`），没有逐行读每个被调用的方法。没有发现业务写入。

## 前端

`Jogeoai.web` 的实现（Trellis `12-12-admin-view-frontend`，需求、设计与走查记录在该任务目录）。页面说明见前端 README「当前功能入口」。

- **入口**：后台租户详情抽屉的「操作」区、品牌目录行「只看该租户的品牌」旁的「只读查看」。冻结的租户和系统租户也能进入。对话框显示租户名（从品牌目录进入时加品牌名），原因必填、最多 500 字，带「排查采集异常」「客户咨询」「例行巡检」快捷选项。有效品牌带 `siteId`，已归档的品牌只带租户。任务大盘的入口不在本任务内。
- **独立标签页**：确认时先同步打开空白标签页，创建会话成功后跳到 `/admin-view/enter#av=<base64url(JSON)>`，路由守卫把状态收进本标签页的 sessionStorage（`jogeoai:admin-view`）并以 replace 转到 `/overview`。只读状态不写 localStorage，管理员其他标签页的当前团队不变。片段里没有凭证；片段里的会话按浏览器时钟已过期 30 秒以上时不进入，显示「这个只读视角链接已失效」。
- **请求头**：只读标签页的业务请求只发 `X-Admin-View-Tenant-Id`；`/auth/*` 与两个视图会话接口两个头都不发；站点图标由 `<img>` 加载，不带请求头。
- **只读表现**：向页面提供的当前角色是合成的 `viewer`，只要只读状态存在就不为空。切换器只列该租户的品牌，不能切换租户。可进入：概览、引用来源、用户提问、洞察分析、品牌口碑、回答记录、团队管理各页、套餐与积分；文章、知识库、引导、添加品牌、免费体检和全部后台路由隐藏入口并在守卫里转回概览。只读视角下不读取引导状态、不跳 `/onboarding`。保留页面调用的接口都在 57 个放行接口内（洞察分析页的 `analytics/prompt-matrix` 是为此补登记的）。
- **横幅与对话框**：顶栏下方固定深色横幅，不可关闭，显示租户名、系统租户 / 已冻结标签、剩余时间和「退出」；只读视角下不显示冻结横幅。`ADMIN_VIEW_READ_ONLY`、`ADMIN_VIEW_NOT_AVAILABLE` 由请求层换成固定文案，显示在页面原有的错误位置，不弹全局提示、不跳转。`ADMIN_VIEW_SESSION_REQUIRED` 弹出关不掉的「续期 / 退出」，续期预填上次的原因。带只读头的请求收到 403 `ADMIN_REQUIRED`、404 `TENANT_NOT_FOUND` 或 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED` 时，只能退出。
- **退出**：调用结束接口，不论返回 200（`changed` 真或假）、404 `ADMIN_VIEW_SESSION_NOT_FOUND`、503 还是网络失败，都清掉 sessionStorage 并整页回到 `/admin/tenants`。关闭标签页不发结束请求，会话到期自动失效，审计里只有进入。
- **提问页（同时影响真实 viewer 成员）**：可写判断只留一份（owner / admin / member）。没有写权限时，新建分组、批量选择及批量操作、重命名分组、行内启用开关、编辑提问、移动到分组、删除提问不可用；监控状态只发 `GET sites/{siteId}/prompt-monitoring`，不再先发启动用的 POST。有写权限的成员不变。冻结团队里的 viewer 成员因此能看到监控状态了。普通 viewer 的 GET 在后端仍会对账（见「已知限制」），只读视角走纯读。
- **审计日志页**：目标类型 `impersonation` 显示「只读视角」，`impersonation.view_start` / `view_end` 显示「进入只读视角」「退出只读视角」。
- **类型**：2026-12-12 按本机 5260 的 OpenAPI 运行 `npm run api:generate` 重新生成，`src/api/adminView.ts` 与 `src/utils/adminView.ts` 的请求、响应类型改为引用生成类型（`Schema<'AdminViewSession…'>`）。

前端验证状态（2026-12-12）：

- 已验证：15 个定向测试文件 353 条通过；`npm run build` 通过；测试类型检查中本任务 0 个错误（另有 34 个属于其他任务）。内存夹具（`tests/admin-view-fixture.mjs`，判定顺序与 57 个放行接口照后端代码抄录）上走查 20 项通过：进入与原因校验、创建请求不带租户头、交接后地址栏无片段、12 个页面的请求只带只读头且都在清单内、夹具上 vite 代理透传请求头（清单外 GET 得 403 `ADMIN_VIEW_NOT_AVAILABLE`）、横幅与冻结 / 系统租户标签、提问页写入口与只发 GET、导航与路由拦截、刷新后保持、退出与两条审计、到期续期、未迁移时的进入对话框、viewer 成员夹具的提问页。过期交接链接的落地页在浏览器里看过。
- 类型重新生成后（15:40）复跑同一组 15 个文件 353 条、`npm run build` 与测试类型检查，结果不变。
- 真实后端走查（2026-12-12，3001 连 5260，见下文「验证状态」）：从后台租户详情进入 ulinktek，交接后横幅正常；11 个页面的请求只带只读头、全部 200；`prompt-monitoring` 只有 GET；退出后回到 `/admin/tenants`、sessionStorage 清空。
- 没有验证：真实后端上带只读头的写请求（页面写入口的禁用只有夹具证据，后端拒绝只有测试证据）；普通浏览器里的「原标签页团队不变、关掉后重开回到自己的团队」和「弹出窗口被拦截时的链接」没有做；到期后退出、复制标签页后在副本里退出没有走查；可写成员的提问页只点了行内开关和分组菜单；从品牌目录进入时是否选中目标品牌要在真实后端核对（夹具里落到第一个品牌）；服务器网关透传未核对；未发布。

## 验证状态

**已验证（2026-12-12）**

- `dotnet build Jogeoai.slnx`：0 错误。
- 隔离库 `jogeoai_admin_view_test`（001–077）：077 执行、重放（结构指纹不变）、回滚、再执行（指纹与第一次相同）；`AdminViewSessionSqlTests` 14 项、`AdminViewPromptMonitoringSqlTests` 3 项通过。用例结束后核对过库里没有遗留测试数据。
- 经用户同意重建的隔离库 `jogeoai_admin_tenants_test`（001–077）：冻结、租户目录相关的 SQL 测试与本任务一起复跑通过。
- 合并定向测试组（本任务的全部测试类，加上经过共享鉴权入口的 Controller 测试类和租户冻结、租户目录的 SQL 测试类）：通过 742，失败 1，跳过 2。失败的是 `TenantFreezeEndpointTests.ExemptWriteEndpointsMatchTheReviewedList`：别的会话新增的 `AdminCitationDomainCandidatesController` 的豁免没有登记进清单，与本任务无关。跳过的 2 项是 `PublicRankingPagesReaderSqlTests`，缺公开榜单自己的 SQL 测试连接。
- 进程内黑盒（测试输出）：判定表每一行有用例；放行的 56 条 GET 通过授权；55 条（`auth/me` 除外）到达 Store 时参数是目标租户，不含管理员自己的租户；未登记的 92 条 GET 全部 403 `ADMIN_VIEW_NOT_AVAILABLE`；需要会话的写路由 172 条（170 个 action）全部 403 `ADMIN_VIEW_READ_ONLY`，业务 Store 零调用；全部匿名路由带只读头照常；13 个代表性接口返回 200。
- 补登记 `prompt-matrix` 后复跑（`AdminViewEndpointTests`、`AdminViewAccessTests`、`SessionAuthorizationEndpointTests`，通过 115，失败 0）：带放行标注的 action 57 个与清单一致；放行的 57 条 GET 通过授权；56 条（`auth/me` 除外）到达 Store 时参数是目标租户；未登记的 91 条 GET 全部 403 `ADMIN_VIEW_NOT_AVAILABLE`；写路由数不变。
- `prompt-monitoring` 纯读：隔离库上读取前后 `site_targets`、`collection_schedules`、`schedule_slots` 该品牌的全部行逐列相同，对照组（成员读取）确实发生了对账。
- 独立安全检查：没有发现越权或业务写入的缺陷，补了 2 个测试。
- Swagger：`AdminViewSessionsApiTests` 核对了两个接口、参数、请求体和 4 个 DTO 的中文说明。

**本机真实后端（2026-12-12）**

- 部署：公开品牌榜会话经用户逐项同意，在开发库 `jogeoai` 用应用账号、utf8mb4 执行了 076 和 077（075、078 未执行）；15:37:40 同时重建并启动 API / Worker；健康检查 200，OpenAPI 303 个路径，含两个视图会话路径。
- 走查（主会话，3001 预览连 5260，管理员会话；经用户同意进入 ulinktek，原因「M4 本机真实后端走查（用户 2026-12-12 同意）」）：
  - 从后台租户详情进入，交接后横幅正常。
  - 逐页打开提问、洞察、口碑、回答记录、引用来源、团队概览、团队设置、品牌管理、监控配置、套餐与积分、概览 11 个页面，共 65 个请求全部 200，全部只带 `X-Admin-View-Tenant-Id`、没有 `X-Tenant-Id`，没有「暂不提供」；`prompt-monitoring` 只有 GET。
  - 控制台带只读头请求 `/credits` 与 `/admin/monitoring/overview` 都得 403 `ADMIN_VIEW_NOT_AVAILABLE`；带一个不存在的租户 ID 得 404 `TENANT_NOT_FOUND`，这同时证明本机 3001 的 vite 代理透传了这个请求头。
  - 退出后回到 `/admin/tenants`，sessionStorage 清空；审计有 `impersonation.view_start`（含原因）与 `impersonation.view_end` 两条。
- 零副作用：走查前后只读查询 ulinktek 的 `visibility_runs`（186）、`visibility_checks`（4209）、`schedule_slots`（166）、`collection_schedules`（5）、`credit_ledger`（3618）、`credit_reservations`（11），计数与最大时间完全相同；只多了 1 条 `admin_view_sessions` 和 2 条 impersonation 审计。

**没有验证**

- 其他运行库没有执行 077。
- 真实后端上带只读头的写请求：没有发送（自动审批拒绝了对真实租户发 POST），`ADMIN_VIEW_READ_ONLY` 只有隔离库与进程内测试证据。
- 「放行清单内每个接口都返回 200」：进程内有授权通过、租户参数和代表性 200，真实后端上只有 11 个页面实际发出的 65 个请求，没有逐个请求 57 个放行接口。
- 未登录调用两个视图会话接口的 401、续期、到期、结束后再读取被拒，没有在真实运行态核对；真实审计里没有续期记录（没有续期）。
- 服务器网关是否透传 `X-Admin-View-Tenant-Id`：未核对（本机只核对了 3001 的 vite 代理，3000 的开发服务器没有单独核对）。
- 普通浏览器的多标签页（原标签页团队不变、关掉后重开回到自己的团队）没有走查。
- 性能与执行计划没有核对（按用户决定延后到发布前）。
- 没有发布到任何环境。

## 测试

| 测试类 | 内容 | 需要隔离库 |
| --- | --- | --- |
| `AdminViewSessionsApiTests` | 两个接口的 401 / 403 与零 Store 调用、错误码透传、操作人与请求体、打开连接之前的校验、冻结豁免、只在 API 注册、Swagger 中文 | 否 |
| `AdminViewEndpointTests` | 判定表、503 的位置、黑盒（写路由、未登记 GET、放行 GET）、清单对账、到达 Store 的租户、`auth/me`、代表性 200、viewer 口径、匿名接口、兼容桥、漏挂中间件 | 否 |
| `AdminViewAccessTests` | 统一入口在只读视角下的取值、第二道防线（5 处 viewer 判断、`TenantWriteAccess`、内容基类）、`prompt-monitoring` 只走 `ReadAsync` | 否 |
| `TenantAccessTests` | 统一入口在不带只读头时与改动前等价；源码扫描 `User.Memberships` | 否 |
| `AdminViewSessionSqlTests` | 创建、续期、过期、结束、`FindGrantAsync`、事务内复核、审计回滚、缺表、并发 25 轮、迁移重放与回滚 | `JOGEOAI_ADMIN_VIEW_TEST_CONNECTION`，库名必须是 `jogeoai_admin_view_test` |
| `AdminViewPromptMonitoringSqlTests` | 纯读前后三张表不变、冻结租户、对照组 | 同上 |

定向运行：

```bash
dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~AdminView|FullyQualifiedName~TenantAccessTests"
```

没有设置连接变量时 SQL 用例跳过。
