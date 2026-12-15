# 后台用户管理（迁移 073）

系统管理员在后台查询和处置用户账号：列表与详情、禁用 / 启用、踢下线、解除登录锁定、触发密码重置、授予 / 撤销系统管理员。需求与设计见 `.trellis/tasks/12-10-admin-user-management/`（`prd.md`、`design.md`、`implement.md`）。

**状态（2026-12-10）**
- 已完成：源码；84 个新增定向用例，其中 33 个在隔离库 `jogeoai_admin_users_test` 上运行，连续两次全部通过；受影响的已有测试通过。另在临时端口 5280 核对了 Swagger 中文说明，并重新生成了 `Jogeoai.web` 的类型。
- 本机（2026-12-11）：`jogeoai` 已执行 073，5260 的 API 已重建（`c58cedcec741`）。真实 API 上核对过列表、筛选、翻页、搜索、详情和错误码，只发了 GET 请求，见 [本机状态核对](local-state-verification.md)。
- 真实重置（2026-12-11）：经用户同意，在其指定的普通账号上跑通一次「后台发信 → 邮件链接 → 设置新密码」。约 2 秒送达，送达后 41 秒链接被使用，审计和 API 日志里都没有令牌或邮箱，见 [本机状态核对](local-state-verification.md)。没有验证：用新密码重新登录（用户决定不做）；改密时吊销会话（账号当时没有有效会话）。
- 未做：没有对真实账号执行禁用、踢下线、解锁、授权，这些写操作只有隔离库测试作为证据。
- 前端（2026-12-11，`Jogeoai.web`，未提交）：后台 `/admin/users` 和免登录的 `/reset-password` 已实现。用夹具预览走查过，类型检查和定向测试通过；真实 API 上核对了用户管理页的只读接口和上面那次重置。

## 接口

除确认接口外，全部仅系统管理员可用：未登录 401，非系统管理员 403 `ADMIN_REQUIRED`，权限校验先于任何数据读写。`userId` 不存在返回 404 `USER_NOT_FOUND`。

| 接口 | 说明 |
| --- | --- |
| `GET /api/v1/admin/users` | `q`（邮箱 / 显示名包含匹配，不区分大小写，最多 200 字符）、`status`（`active` / `disabled` / `pending`）、`isSystemAdmin`、`cursor`、`limit`（1–100，默认 50）。按注册时间倒序游标分页 |
| `GET /api/v1/admin/users/{userId}` | 账号、全部成员关系（含停用租户）、有效会话（最多 100 条另给总数，不含令牌哈希）、登录频控、该用户创建的有效 MCP 令牌数、最近一次重置请求的状态 |
| `PUT /api/v1/admin/users/{userId}/status` | `{ status: active|disabled, reason }`，原因必填 |
| `POST /api/v1/admin/users/{userId}/sessions/revoke` | `{ scope: all|session, sessionId?, reason? }`，必须显式给出范围 |
| `POST /api/v1/admin/users/{userId}/unlock-login` | `{ reason? }`，可以不带请求体 |
| `POST /api/v1/admin/users/{userId}/password-reset` | `{ reason? }`，可以不带请求体；响应只有链接过期时间 |
| `PUT /api/v1/admin/users/{userId}/system-admin` | `{ isSystemAdmin, reason }`，原因必填 |
| `POST /api/v1/auth/password-reset/confirm` | 免登录。`{ token, newPassword }`，成功返回 204 |

列表每行还返回：所属租户数（不含已删除租户）、最近活跃时间（全部会话 `last_seen_at` 的最大值，精度 60 秒）、当前是否处于登录锁定。

## 规则

**禁用 / 启用**
- 禁用在同一事务内：状态改为 `disabled`，吊销该用户全部有效会话、该用户创建的全部有效 MCP 令牌，作废未使用的重置链接。被禁用用户原有的 Cookie 和 MCP 令牌在下一次请求即被拒绝。
- 启用只改回 `active`；被吊销的会话、MCP 令牌和重置链接不恢复。
- 不能禁用自己（409 `CANNOT_MODIFY_SELF`）；`pending` 账号不能切换（409 `USER_STATUS_NOT_SWITCHABLE`）。
- 登录接口行为不变：被禁用账号登录仍返回与密码错误相同的 401，不提示「已禁用」。

**踢下线**：吊销全部或指定会话，返回实际吊销数量；会话不属于该用户返回 404 `SESSION_NOT_FOUND`。不改变账号状态。管理员可以对自己使用。

**解除登录锁定**：按该用户邮箱对应的频控记录清零失败次数、清除锁定。只能按用户 ID 解锁已存在的账号。不改变账号状态。

**最后一个系统管理员**：任何时刻至少有一个 `active` 且 `is_system_admin` 的账号。禁用系统管理员和撤销权限时，在一个事务里用一条语句按主键锁住全部系统管理员与目标，再计数；不满足返回 409 `LAST_SYSTEM_ADMIN`。
- 只有两个管理员时，并发互相禁用、互相撤销、一个禁用一个撤销，都恰好只成功一个（测试各跑 25 轮）。
- 已知行为：有三个以上管理员时，两人同时禁用对方可能都成功（仍有其他启用的管理员）。事务内不复核操作人是否仍是管理员，与现有后台接口一致。
- 授予只允许 `active` 账号（409 `USER_NOT_ACTIVE`）；对已经是管理员的账号再次授予按「无变化」返回成功，即使该账号已被禁用。
- 授予和撤销在目标用户的下一次请求生效，不需要重新登录。

**原因**：状态与系统管理员接口必填，1–500 个字符；其余可选，最多 500 个字符。缺失、全空白或超长返回 400 `INVALID_REASON`。

## 密码重置

2026-12-15 起（迁移 084）用户也可以自助申请重置邮件、登录后修改密码，见 [自助找回密码说明](password-self-service.md)。两种来源共用本节的链接、60 秒间隔、作废规则和确认接口；重置行的 `origin` 区分 `admin` / `self`，详情的「最近一次重置请求」会显示来源。下面写的是管理员发起的流程。

1. 管理员触发：只对 `active` 账号可用。系统向注册邮箱发送一次性链接 `{Auth:PasswordReset:SiteUrl}/reset-password#token=…`，30 分钟内有效、只能使用一次。令牌放在 URL 片段里，不会进入前端站点的访问日志。
2. 同一用户 60 秒内只能触发一次（429 `PASSWORD_RESET_RATE_LIMITED`）。新链接发送成功后，此前未使用的链接作废。
3. 发信最长可能等 20 秒，所以不放在事务里：先登记一行（此时不可用），发信，成功后再在第二个事务里标记送达、作废旧链接、写审计。
   - 发信失败（503 `EMAIL_NOT_CONFIGURED` / `EMAIL_SEND_FAILED`）：新行作废，不写审计，旧链接仍可用，可以立即重试。
   - 发信期间账号被禁用：409 `USER_NOT_ACTIVE`。
   - 发信期间用户用旧链接改了密码，或账号被禁用后又启用：409 `PASSWORD_RESET_SUPERSEDED`，可以立即重发。
   - `Auth:PasswordReset:SiteUrl` 缺失或无效：503 `PASSWORD_RESET_NOT_CONFIGURED`，不发信、不留行。
4. 用户确认：新密码 8–128 个字符（400 `INVALID_PASSWORD`，令牌仍可用）。成功时在同一事务内改密码、吊销全部会话、清除登录锁定、标记本链接已用并作废其他链接；不自动登录。
   - 令牌不存在、过期、已用、已作废，或账号不再是 `active`，统一返回 400 `PASSWORD_RESET_TOKEN_INVALID`，并记一条 Warning（EventId 4203，只含原因和 IP）。
   - 按客户端 IP 限流，10 分钟 20 次，超出返回 429 `RATE_LIMITED`。响应带 `Cache-Control: no-store`，不写 Cookie。
   - 用户自己完成重置不写后台审计；在详情的「最近一次重置请求」里能看到状态变为已使用。
5. 数据库只保存令牌的 SHA-256；令牌和链接不出现在响应、审计和日志里。

## 审计

每个真正产生变更的写操作，在业务事务内写一条 `admin_audit_events`：目标类型 `user`，目标 ID 为用户 ID，租户为空。无变化和校验失败（400 / 404 / 409 / 429）不写；审计插入失败时业务回滚。

| 动作码 | before | after |
| --- | --- | --- |
| `user.disable` | `status` | `status`、`revokedSessionCount`、`revokedMcpTokenCount` |
| `user.enable` | `status` | `status` |
| `user.sessions.revoke` | 空 | `scope`、`sessionId`（指定会话时）、`revokedSessionCount` |
| `user.login.unlock` | `consecutiveFailures`、`lockedUntil` | 清零后的值 |
| `user.password_reset.send` | 空 | `expiresAt` |
| `user.system_admin.grant` / `user.system_admin.revoke` | `isSystemAdmin` | `isSystemAdmin` |

摘要里没有邮箱、密码哈希、任何令牌或哈希。

## 配置

| 配置 | 说明 |
| --- | --- |
| `Auth:PasswordReset:SiteUrl` | 重置链接的前端地址，绝对 http(s) 地址，不带查询和片段。**没有默认值**，不会退回到 `Blog:SiteUrl`（它默认指向生产域名）。`appsettings.Development.json` 设为 `http://localhost:3000`；服务器用 `deploy/.env` 的 `PASSWORD_RESET_SITE_URL`（只传给 api 容器） |
| `Email:*` | 与注册验证码共用 |

## 发布与回滚

1. 用应用账号执行 `db/migrations/073_auth_password_resets.sql`，加 `--default-character-set=utf8mb4`。可重复执行；缺少 `auth_users` 时拒绝执行。
2. 配置 `PASSWORD_RESET_SITE_URL`（或 `Auth__PasswordReset__SiteUrl`）。
3. 发布 API。Worker 不受影响，不需要发布。
4. 前端类型已从新 API 重新生成（2026-12-10）。

**未迁移时**：两个重置接口返回 503 `PASSWORD_RESET_SCHEMA_NOT_MIGRATED`；详情的重置信息为空；禁用跳过「作废重置链接」这一步，其余照常。045 未执行时，列表、详情、解锁和确认接口返回 503 `AUTH_THROTTLE_SCHEMA_NOT_MIGRATED`。072 未执行时沿用后台审计的行为：写操作照常成功并记警告。

**回滚**：先备份，再执行 `rollback/073_auth_password_resets_rollback.sql`（未使用的链接随之失效）。新代码在表不存在时自动退回未迁移行为，可以先回滚数据库、再回退代码。禁用、吊销、改密码这些已发生的操作不会随回滚撤销。

## 已知限制

- 列表翻页：某个注册事务开始得早、提交得晚，且恰好在第一页读取之后提交，本次翻页会看不到它。
- 列表没有状态筛选时是全表扫描加排序；用户量到十万级时再用新迁移给 `auth_users` 加 `(created_at, id)` 索引。
- 死锁或锁等待超时重试 3 次仍失败时返回 500，与登录频控一致。
- 进程在登记和标记送达之间崩溃会留下一条不可用的行，只会让下一次触发等满 60 秒。

## 测试

```bash
dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~.AdminUser|FullyQualifiedName~.PasswordReset"
```

SQL 用例需要 `JOGEOAI_ADMIN_USERS_TEST_CONNECTION`，库名必须是 `jogeoai_admin_users_test`（已执行 001–073）；未配置时跳过。两个 SQL 测试类在同一个禁止并行的集合里，会临时删表、改表并在结束时恢复，只能指向这个隔离库。
