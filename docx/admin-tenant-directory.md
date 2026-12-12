# 后台租户与全局品牌目录管理（无迁移）

系统管理员在后台查找租户和品牌、查看租户详情、冻结 / 恢复租户、调整租户成员。需求与设计见 `.trellis/tasks/12-11-admin-tenant-brand-directory/`（`prd.md`、`design.md`、`implement.md`）。本文与源码不一致时以源码为准。

**状态（2026-12-11）**
- 已完成：后端源码，包括 6 个接口、租户侧写入的冻结拦截、Worker 对冻结租户的处理。没有数据库迁移。
- 证据主要是构建和隔离库上的定向测试，逐项见文末「验证状态」。本机 5260 的 API / Worker 已于 2026-12-11 15:53 用新代码同时重建，核对了健康检查、OpenAPI 和未登录 401；17:52 用系统管理员会话核对了三个只读接口（本机数据只有 6 个租户、9 个品牌）；18:11–18:15 经用户同意对一个真实团队做了一次冻结再恢复，写入被拒、读取照常、横幅、审计和状态还原都已核对。成员调整没有在真实接口上执行过；冻结期间的时隙跳过仍然只有隔离库测试（冻结窗口内没有到期的时隙）。
- 前端：`Jogeoai.web` 已有后台「租户管理」（`/admin/tenants`）、「品牌目录」（`/admin/sites`）两个页面和租户侧「团队已冻结」横幅（2026-12-11，由另一个会话实现）。证据是前端测试和夹具预览，加上 2026-12-11 在本机真实后端上的只读显示（两个列表页和租户详情抽屉）、一次通过页面完成的冻结与恢复、租户侧的冻结横幅；成员操作没有在真实后端上核对过。租户管理页里没有指派套餐和发放积分的入口。
- 发布前必读：API 和 Worker 必须**同时**发布，两者都发布完成之前不要冻结任何租户；回退代码之前先把所有冻结的租户恢复。见「发布与回滚」。

## 接口

全部仅系统管理员可用：未登录 401 `AUTHENTICATION_REQUIRED`，非系统管理员 403 `ADMIN_REQUIRED`，权限校验先于任何数据读写。`tenantId` 不存在或租户已删除返回 404 `TENANT_NOT_FOUND`。

| 接口 | 说明 |
| --- | --- |
| `GET /api/v1/admin/tenants` | 租户分页列表与检索，参数见下表。返回 `{ items, nextCursor }` |
| `GET /api/v1/admin/tenants/{tenantId}` | 租户详情：基础信息、成员、订阅与配额、积分、旗下品牌、已开启的特性 |
| `PUT /api/v1/admin/tenants/{tenantId}/status` | 冻结 / 恢复。`{ status: active|frozen, reason }`，原因必填。返回 `{ tenantId, status, changed }` |
| `PATCH /api/v1/admin/tenants/{tenantId}/members/{userId}` | 改成员角色或状态。`{ role | status, reason, allowExceedMemberLimit? }`，`role` 与 `status` 恰好给一个，原因必填 |
| `POST /api/v1/admin/tenants/{tenantId}/members` | 把已有注册用户加入租户。`{ userId | email, role, reason, allowExceedMemberLimit? }`，`userId` 与 `email` 恰好给一个，原因必填 |
| `GET /api/v1/admin/sites` | 全局品牌目录，参数见下表。返回 `{ items, nextCursor }` |

两个成员接口成功时都返回 200 和 `{ tenantId, userId, role, status, changed, revokedMcpTokenCount, memberLimitExceeded }`。

有了租户列表，现有的 `POST /api/v1/admin/tenants/{tenantId}/subscription`（指派套餐）和 `POST /api/v1/admin/tenants/{tenantId}/credits/grants`（发放积分）才查得到要填的租户 ID；这两个接口本身没有改动。

### 租户列表的参数

各筛选条件可以单独或组合使用。按创建时间倒序（同一时间按租户 ID 倒序）游标分页，已删除的租户不出现。

| 参数 | 规则 |
| --- | --- |
| `q` | 租户名包含匹配，不区分大小写。去掉首尾空白后最多 200 个字符，空串等同于不筛选 |
| `tenantId` | 租户 ID 精确匹配 |
| `memberEmail` | 成员邮箱精确匹配，不区分大小写。返回该邮箱对应用户所属的全部租户，包括成员关系已停用的 |
| `status` | `active` / `frozen` |
| `planCode` | 生效套餐编码。付费套餐已到期但尚未被 Worker 降级的，按 `free_trial` 匹配 |
| `expiry` | `expired`：付费套餐到期后尚未续费。`expiring`：付费套餐未到期，且在 `expiringWithinDays` 天内到期 |
| `expiringWithinDays` | 1–90，默认 7。只在 `expiry=expiring` 时生效 |
| `appChannelOpen` | `true` / `false`，按 API 进程当前的 `Collector:AppTenantIds` 判断 |
| `cursor`、`limit` | `cursor` 是上一页返回的 `nextCursor`；`limit` 1–100，默认 50 |

### 品牌目录的参数

按品牌创建时间倒序（同一时间按品牌 ID 倒序）游标分页。已删除租户的品牌不出现；冻结租户的品牌照常出现，行里带 `tenantStatus`。

| 参数 | 规则 |
| --- | --- |
| `q` | 品牌名或主域名包含匹配，不区分大小写，最多 200 个字符。不搜索别名和附加域名 |
| `tenantId` | 所属租户精确匹配 |
| `status` | `active` / `archived` |
| `monitoringEnabled` | `true`：每日监控开启。`false`：已暂停或从未建立 |
| `hasFailure24h` | `true` / `false`：最近 24 小时内是否有检测失败或未采集 |
| `cursor`、`limit` | 同上 |

### 错误码

| 状态 | 错误码 | 何时 |
| --- | --- | --- |
| 400 | `INVALID_LIMIT` | 两个列表的 `limit` 超出 1–100 |
| 400 | `INVALID_CURSOR` | 两个列表的游标无法解析 |
| 400 | `INVALID_QUERY` | `q` 超过 200 个字符；`status`、`expiry` 取值不在允许范围；`expiringWithinDays` 超出 1–90（不论是否带 `expiry`）；`memberEmail` 格式不合法；`planCode` 不存在 |
| 400 | `INVALID_REASON` | 三个写接口的原因缺失、全空白或超过 500 个字符 |
| 400 | `INVALID_STATUS` | 冻结接口的 `status` 不是 `active` / `frozen`；成员接口的 `status` 不是 `active` / `suspended` |
| 400 | `INVALID_ROLE` | 角色不是 `owner` / `admin` / `member` / `viewer`；加入成员时没有给角色 |
| 400 | `INVALID_MEMBER_UPDATE` | 改成员时 `role` 和 `status` 都给了或都没给 |
| 400 | `INVALID_MEMBER_TARGET` | 加入成员时 `userId` 和 `email` 都给了或都没给，或者邮箱格式不合法 |
| 404 | `TENANT_NOT_FOUND` | 租户不存在或已删除 |
| 404 | `MEMBER_NOT_FOUND` | 改成员时，用户不存在或不是这个租户的成员 |
| 404 | `USER_NOT_FOUND` | 加入成员时用户不存在 |
| 409 | `TENANT_PROTECTED` | 对系统租户做冻结或成员操作 |
| 409 | `TENANT_STATUS_NOT_SWITCHABLE` | 租户当前状态既不是 `active` 也不是 `frozen`（历史脏值） |
| 409 | `LAST_TENANT_OWNER` | 降级或停用最后一个 `active` 的 owner |
| 409 | `LAST_ACTIVE_MEMBERSHIP` | 停用某个用户唯一可用的成员关系 |
| 409 | `USER_NOT_ACTIVE` | 加入成员时账号不是 `active` |
| 409 | `MEMBER_ALREADY_EXISTS` | 加入成员时该用户已经是成员（任何状态） |
| 409 | `PLAN_LIMIT_EXCEEDED` | 加入或恢复成员会超出成员上限，且没有声明允许超限。沿用现有的结构化字段 |
| 503 | `SUBSCRIPTION_SCHEMA_NOT_MIGRATED` | 迁移 024 未执行时检查成员上限（沿用现有行为） |

- 查询参数里 `tenantId` 不是合法 GUID、布尔参数不是布尔值、`limit` 不是整数时，由框架返回默认的 400，不带上表的错误码。
- 写接口的校验先后是：原因 → 取值与参数组合 → 系统租户保护，这三步都不读库。所以对系统租户提交缺原因的请求得到 400，请求本身合法时才看到 409 `TENANT_PROTECTED`。
- 加入成员时，事务内的先后是：用户是否存在 → 账号是否 `active` → 是否已是成员。已被禁用的账号即使已经是成员，得到的也是 `USER_NOT_ACTIVE`。
- 租户侧另有一个新错误码：冻结团队的成员调用写接口时返回 403 `TENANT_FROZEN`，见「冻结的效果」。

## 规则

### 租户列表每行的口径

- **所有者**：最早加入的 `active` owner 的用户 ID、邮箱、显示名；没有时为空。
- **当前套餐**：生效套餐的编码与名称、到期时间、到期状态。
  - 付费套餐到期后、被 Worker 降级之前，生效套餐按免费体验版（`free_trial`）显示。
  - 到期时间：免费体验版或已到期时为空。
  - 到期状态 `expired`：订阅来源是 `expiry`（已被降级），或付费套餐的到期时间已过但尚未被降级。
  - 到期状态 `expiring`：付费套餐未到期，且在窗口内到期。窗口默认 7 天；只有请求带 `expiry=expiring` 时，筛选和行里的状态才按 `expiringWithinDays` 计算。
  - 其余为 `none`。从未付费的免费体验版租户既不是 `expired` 也不是 `expiring`。
  - 没有订阅记录的租户（目前只有两个系统租户）这一项为空，三项用量的上限也为空，并且不匹配任何 `planCode` 和 `expiry` 筛选。
- **积分**：可用、预占，直接读积分账户；没有账户行按 0 显示，读取时不会补建账户。
- **品牌、提问、成员的用量与上限**：计数规则与租户自己在套餐页看到的是同一份。品牌计 `active`；提问计启用、未归档且所属品牌 `active`；成员计 `active` 与 `invited`。上限为空表示不限。成员超限后如实显示（例如 4 / 3）。
- **近 7 天检测数**：最近 7×24 小时内创建的检测，不分状态和渠道，包含立即采集与补采。
- **是否开放 App 渠道**：按 API 进程当前的 `Collector:AppTenantIds`。名单为空时所有租户都是未开放，`appChannelOpen=true` 直接返回空页。Worker 读的是它自己进程的配置，这里显示的只是 API 进程的值。
- **是否系统租户**：见「成员操作的保护」。

### 租户详情

各部分分别读取，不要求来自同一个快照。

- **基础信息**：ID、名称、状态、是否系统租户、创建与最近更新时间。冻结中的租户另带本次冻结的时间、原因和操作人，取自最近一条 `tenant.freeze` 审计记录；审计表（072）未执行时这一项为空。
- **成员**：所有状态的成员都列出，owner 在前，其余按加入时间。最多 200 条，另返回总数。每条带账号状态、角色、成员状态。
- **订阅与配额**：直接取 `GET /api/v1/admin/tenants/{tenantId}/subscription` 用的同一个视图，两个接口的数字不会有差异。没有订阅记录的租户这一部分为空。
- **积分**：可用、预占、累计入账、累计结算，以及最近 10 条账本记录。
- **旗下品牌**：含已归档，按创建时间升序。最多 200 条，另返回总数。每条带活跃提问数、启用目标数、每日监控状态，口径与品牌目录相同。
- **已开启的特性**：生效套餐的功能标记、App 渠道是否开放、是否为首页免费体检的内部租户、有效 MCP 令牌数量（未吊销且未过期）。模型显示和采集渠道是全局开关，不在这里重复。

### 冻结 / 恢复

- 只改 `tenants.status` 一列，不动计划、令牌、会话、任务和订阅。
- 在目标租户成员的下一次请求生效，不需要重新登录。会话每次请求都读库，没有进程内缓存。
- 提交的状态等于当前状态：返回成功，`changed=false`，不做任何改动，不写审计。
- 管理员可以冻结自己所在的租户，后台接口不受冻结影响。
- 冻结状态下仍可指派套餐、发放积分、调整成员。

### 成员操作

- **改角色**：四种角色之间可以互相切换。一个租户可以有多个 owner，转移所有权的做法是先把新人升为 owner，再把原 owner 降级。
- **停用**（`status=suspended`）：该用户从下一次请求起看不到这个团队。不吊销他的会话，因为他可能还属于别的团队。
- **停用时吊销 MCP 令牌**：同一事务内吊销该用户在这个租户创建的全部有效 MCP 令牌，数量在响应的 `revokedMcpTokenCount` 里返回。之后恢复成员，这些令牌**不会还原**，需要重新创建。
- **恢复**（`status=active`）：已停用的成员恢复时重新占用一个成员名额，受成员上限约束。
- **加入**：目标必须是已注册且 `active` 的账号，加入后直接是 `active` 成员。没有邀请确认步骤，不发邮件，也不创建账号。冻结的租户也可以加成员。
- **一次只改一项**：角色和状态不能在同一个请求里一起改。
- **无变化**：提交值等于当前值时返回成功，`changed=false`，不写审计。
- 账号已被禁用的用户，其成员关系仍然可以调整。
- 加入之后该用户属于多个团队，用会话令牌直接调用接口时必须带 `X-Tenant-Id`，否则收到 400 `TENANT_REQUIRED`。新前端已经带这个请求头。

### 成员操作的保护

- **系统租户**：首页免费体检租户（`e01a0590-0000-4000-8000-000000000059`）和网页采集验证题租户（`e01a0710-0000-4000-8000-000000000071`）是内部流程用的，没有成员和订阅记录。它们不能冻结，也不能做成员操作，三个写接口都返回 409 `TENANT_PROTECTED`。列表和详情里用 `isSystem` 标出。
- **最后一个所有者**：每个租户任何时刻至少有一个 `active` 的 owner。把最后一个降级或停用返回 409 `LAST_TENANT_OWNER`。成员操作先锁租户行，并发下同样成立。
- **最后一条可用的成员关系**：不能停用一个用户唯一可用的成员关系，返回 409 `LAST_ACTIVE_MEMBERSHIP`。没有任何可用团队的用户无法登录；要让某人完全不能使用，应该用[后台用户管理](admin-user-management.md)的禁用账号。「可用」指成员关系为 `active`，且所在租户是 `active` 或 `frozen`、未删除，所以冻结的团队也算可用。
- **成员上限**：加入和恢复默认遵守生效套餐的成员上限（计 `active` 与 `invited`），超出返回 409 `PLAN_LIMIT_EXCEEDED`。
- **声明超限**：请求带 `allowExceedMemberLimit=true` 时可以超出上限。操作后人数确实超过上限时，响应的 `memberLimitExceeded` 为真，审计记录里记下 `limitExceeded`、当时的上限和操作后的人数。超限之后不做任何自动清理。
- 计数和写入都在租户行锁之内，并发加入不会在没有声明的情况下突破上限。
- `invited` 状态目前没有写入方，只可能来自历史数据。这样的成员可以被停用或改为 `active`；它本来就占着名额，改为 `active` 时不再检查上限。

### 品牌目录每行的口径

- **今日检测数**共 5 个数字，「今日」统一按北京时间自然日（UTC+8，当日 0 点到次日 0 点）。
  - 今日完成：今日采集成功的检测，按完成时间归日。
  - 排队中、执行中：当前值，不分哪天创建。
  - 今日失败（`failed`）、今日未采集（`cancelled`）：按完成时间归日，没有完成时间的按创建时间。
  - 口径与租户侧「任务透视」相同。区别是后台不套用模型显示开关和渠道开关，有被隐藏的模型时数字会比租户页面大。
- **近 24 小时失败标记**：最近 24 小时内是否有 `failed` 或 `cancelled` 的检测。之后补采成功不会让它变回「否」。筛选用的和行里显示的是同一个值。
- **每日监控状态**：`enabled` / `paused` / `none`，沿用租户侧现有的判断。
  - 品牌有主计划时，看主计划是否启用。
  - 没有主计划、租户开放了 App 渠道且品牌有 App 计划时，看 App 计划是否启用。
  - 其余为 `none`。凌晨计划和 App 晚间计划不参与判断。
  - `monitoringEnabled=false` 返回 `paused` 和 `none` 两种。
- **最近采集时间**：最近一条成功检测的完成时间，没有为空。
- **活跃提问数**：启用且未归档，不看品牌状态。所以已归档品牌的行里仍可能有活跃提问数，而租户列表的提问用量不计它们。
- **启用目标数**：配置值，不扣除被全局开关隐藏或因 App 渠道未开放而不生效的目标。

## 冻结的效果

冻结是「只读冻结」：成员照常登录和查看，改不了任何东西，自动监控暂停。

1. **会话仍然有效**。成员照常登录、切换到这个团队、查看全部数据和报表。只属于冻结团队的用户也可以登录。会话信息（`GET /api/v1/auth/me`）里每条成员关系多一个 `tenantStatus` 字段，冻结的团队为 `frozen`，前端据此显示提示。
2. **租户侧写接口统一拒绝**。对所有角色生效，包括 owner；系统管理员以成员身份调用租户侧接口时同样被拒绝。响应固定为：

   ```json
   {"error":{"code":"TENANT_FROZEN","message":"团队已被冻结，暂时无法进行修改，请联系客服"}}
   ```

   状态码 403。拒绝发生在进入 Controller 之前，不会读写任何业务数据，也不会预占积分。冻结原因不向租户侧返回。
3. **读接口照常**。GET 请求不经过拦截。两处会在 GET 里写业务数据的接口在冻结时改为不写：监控页不再对账监控计划；创作准备页按只读角色处理，不建素材预览。
4. **名字像只读、但有成本或会写临时行的 POST 照常拒绝**：提问导入预览、AI 推荐提问与竞品、品牌识别、采集预览、知识上下文、文章素材预览、文章生成预览、文章导入预览。
5. **MCP 令牌被拒绝**。冻结期间该租户的 MCP 令牌不可用；令牌没有被吊销，恢复后原令牌继续可用。
6. **自动任务**：
   - 冻结期间到期的监控时隙（4 个自动计划和自定义计划）不建 Run、不预占积分，留下一条状态为 `skipped`、说明码为 `TENANT_FROZEN` 的时隙记录，说明文字是「团队已冻结，本时隙未提交，也未预留积分。」。
   - 计划本身保持启用，`next_slot_at` 照常推进。
   - 冻结之前已经生成、但还没有建 Run 的时隙同样被跳过，说明码相同。
   - 监控计划的对账是空操作：不改监控目标和计划，也不插入 App 即时时隙。
   - 文章链接监控不为冻结租户发现新链接、不开新轮次。
7. **在途任务跑完**。冻结之前已经建立的 Run、检测、文章生成任务、已开的文章链接监控轮次照常执行，照常结算积分。App 任务在领取时才预占积分，冻结之后的领取、预占、结算也照常。
8. **恢复之后**：
   - 从下一个到期的时隙起自动继续，不需要人工操作。
   - 不自动补采冻结期间错过的时隙。频率低于每天的 App 目标有一个例外，见「已知限制与偏差」第 1 条。
   - 用户可以立刻手动补采，包括 App 渠道的补采，按正常规则扣积分。

## 冻结不做的事

- 不吊销会话，不强制下线，不拦截登录和登出。
- 不停用监控计划，不删除任何时隙。
- 不取消在途任务，不释放任何预占，不退积分。
- 不吊销 MCP 令牌，只在冻结期间拒绝它们。
- 不动订阅和积分：到期降级、周期滚动、月度额度发放照常进行，不暂停也不顺延。
- 不向租户侧返回冻结原因，不发通知邮件。
- 不拦截采集端和节点回传结果的接口（`/internal/**`）。
- 不影响后台接口：冻结状态下仍可指派套餐、发放积分、调整成员。
- 不拦截报表的查询缓存和积分账户的补建。这两处是幂等的技术性写入，拦了报表就打不开。
- 没有按欠费或到期自动冻结，冻结只能由系统管理员手动执行。

## 写入豁免清单

冻结拦截默认覆盖全部需要会话的写接口（POST / PUT / PATCH / DELETE）。新增的租户侧写接口不需要任何标注就会被拦截；不想被拦截的接口必须显式标注 `[TenantFreezeExempt(理由)]`。

**权威出处是测试里的清单**：`tests/Jogeoai.Tests/TenantFreezeEndpointTests.cs` 的 `BuildExemptions`，按 action 逐条列。测试会枚举全部路由并与它对账：多一个没登记的豁免、少一个已登记的豁免、理由不一致，都会失败。

- 新增豁免，必须同时改这份测试清单和 `.trellis/spec/backend/authorization.md`。
- 给一个已经类级豁免的 Controller 新增写 action，也要把它加进测试清单。
- 下面的清单是 2026-12-11 的快照。其他任务会增减后台接口，条数以测试清单为准。

豁免只有三类理由。

**1. 仅系统管理员可用的后台接口**（`SystemAdministrator`）。操作对象不是调用者自己的租户；管理员自己的租户被冻结时后台仍要可用。除 `CreditsController.Grant` 标在方法上之外，其余都标在 Controller 类上。

| Controller | 写 action |
| --- | --- |
| `AdminTenantsController` | `SetStatus`、`UpdateMember`、`AddMember` |
| `AdminUsersController` | `SetStatus`、`RevokeSessions`、`UnlockLogin`、`SendPasswordReset`、`SetSystemAdmin` |
| `AndroidWebAdminController` | `Binding`、`SetEnabled`、`Qualify`、`Route`、`Reset` |
| `AndroidWebGlobalAdminController` | `SetEnabled`、`Reverify`、`Batch`、`SetPlatformPaused`、`UpdateAccount` |
| `AppCollectorAdminController` | `RegisterNode`、`RotateNodeToken`、`DisableNode`、`ResumeNode`、`SetNodeMaxDevices`、`DisableBinding`、`ResumeBinding`、`SetBindingLimits`、`PausePlatform`、`ResumePlatform`、`SetPlatformLimits`、`RestorePlatformEntry`、`ExcludePrompt`、`RevokePromptExclusion` |
| `AppCollectorTerminalAdminController` | `Enroll`、`Reauthorize`、`RevokeCode`、`Rename`、`RevokeCredential` |
| `ArticleModelsController` | `Create`、`Update`、`Delete` |
| `BlogArticlesAdminController` | `Create`、`Update`、`Publish`、`Unpublish`、`Delete`、`UploadImage`、`UploadVideo` |
| `BlogCategoriesAdminController` | `Create`、`Update`、`Delete` |
| `CloroController` | `SaveSettings`、`Test` |
| `CloroKeysController` | `Create`、`Update`、`Archive`、`RefreshCredits`、`RefreshAllCredits` |
| `CollectionChannelsController` | `Update` |
| `CollectorPoolAdminController` | `RegisterProfile`、`SetProfileStatus`、`ConfigurePlatform`、`ResumePlatform` |
| `CollectorRuntimeSettingsController` | `Update` |
| `DeepSeekProviderController` | `SaveSettings`、`Test` |
| `DoubaoProviderController` | `SaveSettings`、`Test` |
| `ModelVisibilityController` | `Update` |
| `PackyProviderController` | `SaveSettings`、`Test` |
| `ResearchProvidersController` | `Save` |
| `SubscriptionAdminController` | `CreateBatch`、`RevokeCode`、`AssignTenantSubscription`、`UpdatePlan` |
| `CreditsController` | `Grant`（`POST /api/v1/admin/tenants/{tenantId}/credits/grants`） |

这一类豁免是否真的只有管理员能调用，清单对账的测试证明不了，靠各 Controller 自己的 403 测试和评审。

**2. 不涉及租户数据的用户级操作**（`UserScoped`）。

| Controller | 写 action |
| --- | --- |
| `FreeCheckController` | `Claim`（认领免费体检结果，只写调用者本人的数据，不解析租户） |

**3. 用 POST 传参的只读查询**（`ReadOnly`）。只读页面会调用它们，拦了会让只读页面报错。

| Controller | 写 action | 路由 |
| --- | --- | --- |
| `MonitoringTargetsEstimateController` | `Estimate` | `POST /api/v1/sites/{siteId}/targets/estimate` |
| `PromptMonitoringController` | `Estimate` | `POST /api/v1/sites/{siteId}/prompt-monitoring/estimate` |
| `TeamController` | `EstimateMonitoringConfig` | `POST /api/v1/team/monitoring-config/estimate` |
| `KnowledgeController` | `Search` | `POST /api/v1/sites/{siteId}/knowledge/search` |

3 个预估接口不写库、不扣积分、不调用外部模型。

知识库检索豁免的原因：它是资料页的「检索测试」，属于读取，不写库、不扣积分。配置了真实向量模型时，每次检索会调用一次向量模型把问题转成向量，这是读取本身的开销；开发环境的确定性向量不调用外部服务。

## 审计

三个写接口每次真正产生变更时，在业务事务内写一条 `admin_audit_events`：目标类型 `tenant`，目标 ID 和关联租户都是该租户 ID，并记录操作人、IP、User-Agent 和原因。无变化和校验失败（400 / 404 / 409）不写；审计插入失败时业务改动一并回滚。

| 动作码 | 触发操作 | before | after |
| --- | --- | --- | --- |
| `tenant.freeze` | 状态接口，`active` → `frozen` | `status` | `status` |
| `tenant.unfreeze` | 状态接口，`frozen` → `active` | `status` | `status` |
| `tenant.member.add` | 加入成员 | 空 | `userId`、`role`、`status`、`limitExceeded`、`memberLimit`、`memberCountAfter` |
| `tenant.member.role_change` | 成员接口改 `role` | `userId`、`role` | `userId`、`role` |
| `tenant.member.suspend` | 成员接口 `status=suspended` | `userId`、`status` | `userId`、`status`、`revokedMcpTokenCount` |
| `tenant.member.restore` | 成员接口 `status=active` | `userId`、`status` | `userId`、`status`、`limitExceeded`、`memberLimit`、`memberCountAfter` |

- 摘要里只有用户 ID，没有邮箱、令牌或哈希。操作原因在审计记录自己的原因列里，不在摘要里。
- `memberLimit` 为空表示生效套餐不限成员数。`limitExceeded` 只在操作后人数确实超过上限时为真。
- 动作码不需要另外登记：审计日志的动作筛选是精确匹配，可以直接按这 6 个码筛选。
- 写操作成功时另记一条 Information 日志（动作、租户 ID、目标用户 ID、操作人 ID），不含邮箱和原因原文。

通用规则见[后台审计日志说明](admin-audit-log.md)。

## 发布与回滚

1. **没有数据库迁移**。本功能用到的表都是当前 API 已有的前置（002、008、014、024、044，审计用 072）。`tenants.status` 没有取值约束，`frozen` 可以直接写入；冻结的时间、原因、操作人从审计记录读取。
2. **API 与 Worker 必须同时发布**，前端后发。**两者都发布完成之前，不要冻结任何租户**：
   - 旧 Worker 遇到冻结租户的到期计划，会把计划永久停用（`enabled=FALSE`、`next_slot_at=NULL`）。租户之后恢复，计划也不会自己重新开启。
   - 旧 API 只认 `active` 的租户，冻结租户的成员会无法登录，读写全部不可用。
3. 没有新的配置项。`Collector:AppTenantIds` 沿用现有配置，API 和 Worker 各读各的。
4. 会话响应多了 `tenantStatus` 字段，是加法变更。旧前端会忽略它；冻结团队的写操作收到 403 和固定文案，通用错误提示可以显示出来。

**审计表（072）缺失时**：写操作照常成功，每次记一条警告日志，不留审计记录；租户详情里没有冻结信息。迁移 024 缺失时，加入和恢复成员在检查上限时返回 503 `SUBSCRIPTION_SCHEMA_NOT_MIGRATED`。

**回滚**：没有迁移，回退代码即可，但**回退之前必须先把所有冻结的租户恢复为 `active`**。

```sql
SELECT COUNT(*) FROM tenants WHERE status = 'frozen';
```

- 结果不为 0 时，先用状态接口逐个恢复，再回退代码。否则旧代码会让这些租户的成员完全无法访问，并永久停用它们的监控计划。
- 成员角色、成员状态、新加入的成员是普通数据，不会随回退撤销。
- 被吊销的 MCP 令牌不会恢复。

## 已知限制与偏差

1. **频率低于每天的 App 目标，恢复后会采集一次当前周期**。这是 2026-12-11 确认的口径，验收标准 AC13 已按它改写；最初的标准写的是「对账也不会补建」。
   - 涉及每 2 天、每 3 天、每周 1 次的 App 目标。它们到期的那条时隙落在冻结期并被跳过之后，恢复后的下一条常规 App 时隙对它们是「未到期」，随后的对账发现当前周期没有覆盖，会插入一条即时时隙，把这个周期采一次。
   - 上限：每个品牌每次冻结最多 1 条即时时隙。积分按正常规则扣一次，不会重复扣。
   - 每天 1 次和 2 次的目标不受影响。
   - 同品牌同时有每天 1 次的目标时，Worker 处理完恢复后第一条常规时隙就会自动触发；只有低频目标的品牌，要等一次对账（用户打开监控页、保存目标或提问）。
   - 不修。以后如果要堵住，需要改采集主路径里的覆盖规划，详见 `design.md` §6.4。当前行为有测试钉住。
   - 相关的副作用：恢复之后、下一条 App 时隙之前新开启的 App 目标不会立即采集，最长等一个周期。用户手动补采一次之后，这个限制随之解除。
2. **`memberEmail` 的两种情况不同**：格式不合法返回 400 `INVALID_QUERY`；格式合法但没有对应用户，返回空列表。
3. **无会话的 Development 兼容桥不经过写入拦截**。拦截依赖会话里的租户状态；开发环境里只带 `X-Tenant-Id`、没有会话的请求不会被拦。这条路径上只有三处 Store 的事务内检查兜底：建 Run、建品牌、国内采集建 Run。其他写接口在这条路径上对冻结的租户仍然可写。生产环境没有这条路径。
4. **通过拦截之后才被冻结的请求**：除上面三处有事务内检查的操作之外，这个请求会完成，等同于冻结前一刻发出的请求。其中团队改名（`PUT /api/v1/onboarding/team`）会被拒绝，但错误码是 `TEAM_OWNER_REQUIRED`，不是 `TENANT_FROZEN`。
5. **文章链接监控只过滤候选**。同一遍处理里，候选读取之后才提交的冻结，仍可能为这个租户开出一轮并预占积分。
6. **「最近采集时间」的最坏情况**：到达记录很多、但一条成功都没有的品牌，仍然要把它的全部到达记录读完才能得出空值。
7. **前端的成员操作没有在真实后端上核对过**：后台「租户管理」「品牌目录」页面和租户侧「团队已冻结」横幅已在 `Jogeoai.web` 实现；真实后端上核对过只读显示、冻结、恢复和横幅，成员操作只有前端测试和夹具预览。租户管理页没有指派套餐和发放积分的入口。
8. 国内网页桌面采集的任务失败不改变检测状态，在今日失败数和失败标记里看不到。
9. API 渠道失败的检测没有完成时间，按创建时间归日：前一天创建、今天才失败的检测算在前一天。与租户侧相同。
10. 两个列表在租户、品牌总量上是全表读取加排序。数量到十万级时，再用新迁移给 `sites` 加 `(created_at, id)` 索引。
11. 列表翻页：某个注册事务开始得早、提交得晚，且恰好在第一页读取之后提交，本次翻页会看不到它。与后台用户列表相同。
12. 事务内不复核操作人是否仍是系统管理员，与现有后台接口一致。
13. 数据库不拦错误的租户状态值。读取端只认 `active` 和 `frozen`，其他值保持上线前的行为：成员看不到该团队，到期的监控计划被永久停用。
14. **冻结只拦截写请求，读取触发的缓存照常写入**。2026-12-11 的真实冻结期间打开概览页，`analytics_snapshots` 和 `analytics_snapshot_projections` 新增了行。

## 验证状态

截至 2026-12-11。每项后面标明证据等级，没有列出的都没有验证过。

- 构建：`dotnet build Jogeoai.slnx` 通过。（本机构建）
- 定向测试结果（2026-12-11，最终代码，未跑全量测试）：新接口与冻结相关的测试类 100 个用例全部通过；会话、授权、后台用户与审计 282 个里通过 276 个、跳过 6 个；计划物化、App 计划、监控页、覆盖视图、文章链接监控、套餐、任务透视、MCP 335 个里通过 326 个、跳过 9 个；没有失败。跳过的 15 个都是因为对应的隔离库没有建：`AdminAuditStoreSqlTests` 6 个、`MonitoringTaskStatusSqlTests` 5 个、`McpTokenStoreSqlTests` 3 个、`CollectionScheduleSqlTests` 里需要提问范围库的 1 个。（隔离库与进程内测试）
- 定向测试的 SQL 用例只在隔离库上运行：本功能新增的用例用 `jogeoai_admin_tenants_test`；受影响的已有测试类用各自的隔离库，没有配置隔离库的类被跳过（见上一条）。（隔离库）
- 低频 App 目标恢复后最多采集一次当前周期（AC13 确认后的口径），有测试钉住这个行为：`TenantFreezeScheduleSqlTests.CurrentBehaviourALowFrequencyAppCycleSkippedWhileFrozenIsCollectedByAnInstantSlotAfterTheNextRegularSlot`。（隔离库）
- Swagger：在临时端口 5281 启动新构建的 API（连接本机配置，启动后只读取 OpenAPI 文档，随后停止），6 个新接口的说明、参数、状态码，22 个新 DTO 的属性说明和会话成员关系的 `tenantStatus` 都是中文。（临时进程上的真实 OpenAPI 输出，不是 5260）
- `Jogeoai.web` 的 `src/types/generated/api.ts` 已按这份 OpenAPI 重新生成，新增的只有这 6 个路径和对应类型，`vue-tsc -b` 通过。（本机生成与类型检查）
- 前端页面（2026-12-11，由另一个会话实现）：`/admin/tenants`、`/admin/sites` 和租户侧冻结横幅。17:10 在 `Jogeoai.web` 复核：`vue-tsc -b` 通过；该会话当天改过的 7 个测试文件（`admin-tenants-logic`、`admin-tenants-fixture`、`admin-sites-logic`、`admin-navigation`、`admin-users-logic`、`request`、`session`）167 个用例全部通过。夹具预览里的页面走查由前端会话完成，这里没有重做。（前端测试与夹具，不是真实后端）
- 本机 5260：2026-12-11 15:53 同时重建并重启 API 与 Worker 容器（无迁移）。`/health/live`、`/health/ready` 为 200，两个容器启动日志无错误；`/openapi/v1.json` 298 个路径，含 6 个新接口；不带会话请求这 6 个接口均返回 401 `AUTHENTICATION_REQUIRED`。详见 [本机状态核对](local-state-verification.md)。（真实运行态，仅限这几项）
- 本机 5260 的管理员会话只读核对（2026-12-11 17:52–17:54，经 3001 预览的开发代理）：租户列表、租户详情、品牌目录各连续请求 5 次均为 200，第一次 35–55 毫秒，其后 9–17 毫秒；列表 6 个租户、目录 9 个品牌，数量和每个租户的品牌数、活跃成员数与主库只读计数一致；详情里的成员数、品牌数、积分与列表一致；不存在的租户返回 404 `TENANT_NOT_FOUND`，格式不合法的 `memberEmail` 返回 400 `INVALID_QUERY`。前端 `/admin/tenants`（含详情抽屉）和 `/admin/sites` 在真实后端上正常显示。核对后冻结中的租户为 0，没有 `tenant.*` 审计行。（真实运行态，只读；数据量很小，不说明数据量大时的耗时）
- 本机 5260 的真实冻结 → 恢复（2026-12-11 18:11–18:15，经用户同意，对象是操作人自己所在的团队，通过后台页面操作）：冻结后租户侧的两个对照写请求返回 403 `TENANT_FROZEN`，读取仍为 200，会话里的 `tenantStatus` 变为 `frozen`，租户侧页面出现冻结横幅，后台接口照常可用；恢复后全部还原。主库前后快照对比：该团队的采集计划没有变化，除状态列外只多了 `tenant.freeze`、`tenant.unfreeze` 两条审计行，以及冻结期间读取概览页产生的分析缓存行。窗口约 4 分钟，其间没有到期的时隙。详见 [本机状态核对](local-state-verification.md)。（真实运行态；时隙跳过、MCP 令牌、在途任务结算不在这次覆盖范围内）
- 查询的执行计划：`design.md` §4.4 记录了在本机主库上只看计划、不执行的核对结果，以及隔离库上「最近采集时间」的读取量对比。（只有执行计划，没有耗时）

没有做的：

- 成员调整（改角色、停用、恢复、加入成员）没有在真实接口上执行过，也没有核对非管理员的 403：403 只有进程内测试（`AdminTenantsApiTests`），成员调整只有隔离库测试。
- 真实冻结只做过一次，约 4 分钟，窗口内没有到期的时隙：时隙跳过、恢复后从下一个时隙继续、低频 App 目标补采、MCP 令牌不可用、在途任务结算，仍然只有隔离库测试。
- 两个列表 `limit=50` 第一页的耗时只在本机现有数据量（6 个租户、9 个品牌）上测过，都在 60 毫秒以内，验收标准 AC25 的「1 秒内」在这个数据量上成立；数据量大时的耗时没有测。
- 采集端没有参与任何验证，没有在真实设备上观察过冻结期间的 App 任务。
- 前端的成员操作没有在真实后端上核对；在租户侧页面里真实提交一次写操作之后的提示也没有核对（冻结期间只看了横幅）。

## 测试

```bash
dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~.AdminTenant|FullyQualifiedName~.AdminSite|FullyQualifiedName~.TenantFreeze"
```

SQL 用例需要 `JOGEOAI_ADMIN_TENANTS_TEST_CONNECTION`，库名必须是 `jogeoai_admin_tenants_test`，并且要先按文件名顺序执行 001–074；未配置时跳过。本机的这个库和同批建的另外 5 个隔离库已在 2026-12-11 验证完成后删除，重跑前要先重建并迁移。这些 SQL 测试类在同一个禁止并行的集合里，只能指向这个隔离库。`TenantFreezeEndpointTests`、`AdminTenantsApiTests`、`AdminSiteRulesTests` 不需要数据库。
