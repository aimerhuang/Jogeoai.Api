# 自助找回密码与修改密码（迁移 084）

用户可以自己通过注册邮箱重置密码，也可以登录后修改密码，不需要找管理员。需求、设计和实施计划见 Trellis 任务 `.trellis/tasks/archive/2026-12/12-15-password-selfservice/`（`prd.md`、`design.md`、`implement.md`、`verification.md`）。管理员发起的重置仍按 [后台用户管理说明](admin-user-management.md) 执行，两者共用同一张重置链接表和同一个确认接口。

**状态（2026-12-15）**
- 已完成：后端、前端（`Jogeoai.web` 的 `/forgot-password`、`/account/security`，登录页和重置页的入口）；定向测试和隔离库 `jogeoai_admin_users_test`（001–084）上的 SQL 测试；夹具走查。
- 本机：`jogeoai` 已于 10:11 备份后执行 084，5260 只重建了 API（Worker 不受影响）。经用户同意，在其指定的普通账号上真实走通：自助申请 → 收邮件 → 设置新密码 → 用新密码登录（两个浏览器各一个会话）→ 修改密码（输错一次、再成功）→ 另一个会话失效、收到「密码已修改」通知。见 [本机状态核对](local-state-verification.md)。
- 未验证：旧密码在重置后登录失败（只有隔离库测试）；修改密码连续输错 5 次的锁定（只有测试）；`Jogeoai.web` 未发布；其他环境未部署。

## 接口

| 接口 | 权限 | 行为 |
| --- | --- | --- |
| `POST /api/v1/auth/password-reset/request` | 匿名，按客户端 IP 每 10 分钟 10 次 | `{ email }` → 202 `{ resendAfterSeconds: 60 }`。邮箱是否注册、账号状态如何，响应都相同 |
| `POST /api/v1/auth/password/change` | 需要登录（Cookie 或 Bearer） | `{ currentPassword, newPassword }` → 204；当前会话保留，其他会话吊销 |
| `POST /api/v1/auth/password-reset/confirm` | 匿名 | 不变；令牌无效时的提示改为「请重新申请重置密码」 |
| `GET /api/v1/admin/users/{userId}` | 系统管理员 | `passwordReset.origin` 新增：`admin` / `self`；084 未执行时为 `null` |

错误码：

| 接口 | 情况 | 响应 |
| --- | --- | --- |
| 申请 | 邮箱格式无效 | 400 `INVALID_EMAIL` |
| 申请 | 站点地址未配置 / 发信未配置 / 084 未执行 | 503 `PASSWORD_RESET_NOT_CONFIGURED` / `EMAIL_NOT_CONFIGURED` / `PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED` |
| 申请 | 同一 IP 超过限流 | 429 `RATE_LIMITED`，附 `Retry-After` |
| 修改 | 新密码不是 8–128 个字符 / 与当前密码相同 | 400 `INVALID_PASSWORD` / `PASSWORD_UNCHANGED` |
| 修改 | 当前密码错误，或账号没有可用的密码 | 400 `INVALID_CURRENT_PASSWORD`，失败次数加一 |
| 修改 | 处于锁定期 | 429 `RATE_LIMITED`，附 `Retry-After`，不校验密码 |
| 修改 | 校验通过后、提交前密码已被其他请求修改 | 409 `PASSWORD_CHANGED_CONCURRENTLY` |
| 修改 | 084 或 045 未执行 | 503 `PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED` / `AUTH_THROTTLE_SCHEMA_NOT_MIGRATED` |

## 规则

**自助申请**
- 接口只检查邮箱格式、站点地址、发信配置和 084 是否已执行，然后把请求放进 API 进程内的有界队列（256），立即返回 202。查用户、判断频率和发信都在后台服务里按顺序完成，所以响应不暴露邮箱是否注册。队列满时同样返回 202，只记一条警告。
- 只有 `active` 账号会收到邮件。同一账号 60 秒内只发一封，这个间隔与管理员重置共用；同一账号滚动 24 小时内最多 5 封自助邮件，只计已送达的。
- 新链接送达后，该用户此前未使用的链接全部作废。自助申请不写后台审计，只写日志 `PasswordResetSelfRequest`（EventId 4205），字段只有结果和用户 ID。
- API 重启时队列里尚未处理的申请会丢失，用户 60 秒后可以重新申请。

**修改密码**
- 先查锁定，再在事务外校验当前密码、计算新哈希；事务内按「用户行 → 会话 → 重置链接 → 频控」的顺序加锁，并复核密码哈希没有被别人改过。
- 成功时：更新密码，吊销该用户除当前会话以外的全部会话，作废未使用的重置链接，清零修改密码的失败计数（不动登录锁定）。MCP 令牌不吊销，与管理员重置一致。提交后发送「密码已修改」通知，发送失败只记警告（EventId 4206），不影响结果。
- 失败计数用 `auth_login_throttle` 的 `scope='pwd_change'`，主体是用户 ID 的 SHA-256。默认连续 5 次失败开始锁定，时长 5 → 10 → 20 → 40 → 60 分钟。错误时记日志 `PasswordChangeRejected`（EventId 4207，只有用户 ID 和原因）。
- 冻结团队的成员可以修改（`[TenantFreezeExempt(UserScoped)]`）；系统管理员只读视角下被拒绝。

## 配置

| 配置 | 说明 |
| --- | --- |
| `Auth:PasswordReset:SiteUrl` | 与管理员重置共用，没有默认值；本机 `appsettings.Development.json` 为 `http://localhost:3000` |
| `Auth:PasswordChange` | `FailureThreshold`（默认 5，允许 1–30）、`BaseBackoff`（默认 5 分钟，不少于 1 分钟）、`MaxBackoff`（默认 60 分钟，不少于 15 分钟）；环境变量写法如 `Auth__PasswordChange__FailureThreshold`，保证不会比登录锁定宽松 |
| `Email:*` | 与注册验证码共用 |

按 IP 限流依赖受信转发头（见 README「代理与来源校验」）。没有配置受信代理时，所有请求按网关地址计数，共用一个额度。

## 发布与回滚

1. 用应用账号执行 [084](../db/migrations/084_auth_password_self_service.sql)，加 `--default-character-set=utf8mb4`。依赖 045、073，可以重放。
2. 发布 API。Worker 不受影响。
3. 从新 API 重新生成前端类型（2026-12-15 已生成）并发布前端。

**未迁移时**：两个新接口返回 503；管理员重置、确认接口和登录不受影响（管理员插入重置行时不写 `origin` 列）。「未迁移」的判断缓存 60 秒，执行 084 后最多 60 秒内自动生效。

**回滚**：回退 API 代码即可，旧代码不读新列。需要回滚数据库时先备份，再执行 [084 回滚](../db/migrations/rollback/084_auth_password_self_service_rollback.sql)，它会先删除 `pwd_change` 计数行。本机回滚镜像：`jogeoai-api:pre-084-20261215`。

## 已知限制

- 浏览器已经登录 B 账号时，用 A 账号的链接重置成功后点「去登录」，会直接进入 B 账号（登录页对已登录用户直接放行）。2026-12-15 真实验收时遇到过一次。
- 修改密码的「查锁定 → 校验 → 记失败」不是原子的，并发提交在锁定生效前可以多试几次，与登录频控相同。
- 判断「不比登录锁定宽松」比较的是登录锁定的默认值，不是运行时配置。
- 判断 084 是否执行时，如果数据库本身出错，两个新接口返回 500。

## 测试

```bash
dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~.PasswordResetApiTests.|FullyQualifiedName~.PasswordResetSqlTests.|FullyQualifiedName~.PasswordSelfServiceRulesTests.|FullyQualifiedName~.PasswordChangeApiTests.|FullyQualifiedName~.AccountPasswordSqlTests."
```

SQL 用例需要 `JOGEOAI_ADMIN_USERS_TEST_CONNECTION`，库名必须是 `jogeoai_admin_users_test`（已执行 001–084）。前端：`npx vitest run tests/forgot-password.test.ts tests/account-security.test.ts tests/reset-password.test.ts tests/auth-form.test.ts`。
