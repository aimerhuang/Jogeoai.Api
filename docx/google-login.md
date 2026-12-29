# 谷歌账号登录（迁移 085）

用户可以用谷歌账号登录或注册；谷歌邮箱已验证且与已有普通账号相同时，直接登录并自动绑定。已登录用户可以在「账号与安全」里绑定或解绑。系统管理员在后台「登录方式」页面配置开关、客户端 ID、密钥和回调地址。需求、设计与实施记录见 Trellis 任务 `.trellis/tasks/archive/2026-12/12-15-google-login/`（父任务 `12-15-account-auth-selfservice`）。依赖 [自助找回密码](password-self-service.md)：只用谷歌注册的账号没有密码，要通过「忘记密码」设置。

**状态（2026-12-15）**
- 已完成：后端、前端（登录 / 注册页按钮、`/account/security` 谷歌卡片、后台 `/admin/login-providers` 与用户管理的登录方式）；定向测试、隔离库 `jogeoai_admin_users_test`（001–085）SQL 测试、独立审查；夹具走查。
- 本机：`jogeoai` 已于 14:22 备份后执行 085，5260 只重建了 API（同批带上另一个会话未完成的「打开模型时补采当天任务」代码，用户同意）。用户在后台填写了真实 OAuth 客户端，并用真实谷歌账号走通：同邮箱自动关联、新账号注册（进引导、500 积分、体验版、没有密码）、解绑、重新绑定。见 [本机状态核对](local-state-verification.md)。
- 未验证：只用谷歌注册的账号通过「忘记密码」设置密码后用密码登录（只有隔离库测试）；带邀请码的谷歌注册（只有隔离库测试）；系统管理员 / 禁用账号被拒、`email_verified=false` 被拒（只有测试）；前端未发布；其他环境未部署。

## 接口

| 接口 | 权限 | 行为 |
| --- | --- | --- |
| `GET /api/v1/auth/providers` | 匿名 | `{ google: { enabled } }`，配置完整且开关打开时为 true |
| `GET /api/v1/auth/google/start?returnTo=&inviteCode=` | 匿名，按 IP 每 10 分钟 30 次（与回调共用） | 建一次授权流程（10 分钟、只能用一次、与浏览器 Cookie `jogeoai_oauth` 绑定），302 到谷歌；不可用时 302 `/login?authError=GOOGLE_LOGIN_UNAVAILABLE` |
| `GET /api/v1/auth/google/callback` | 匿名 | 校验流程与浏览器绑定 → 用流程里记下的回调地址和 PKCE 兑换授权码 → 校验 id_token → 按账号匹配规则登录、注册或绑定 → 写会话 Cookie 并 302；失败 302 `/login?authError=代码`（绑定时 `/account/security?google=代码`），统一 `no-store`、`Referrer-Policy: no-referrer` |
| `POST /api/v1/auth/google/link` | 需要登录，冻结豁免 `UserScoped` | 返回 `{ authorizationUrl }`，由前端跳转；已绑定 409 `GOOGLE_ALREADY_LINKED` |
| `DELETE /api/v1/auth/google/link` | 需要登录，冻结豁免 `UserScoped` | 解绑；没有密码 409 `GOOGLE_UNLINK_REQUIRES_PASSWORD`，没有绑定 404 `GOOGLE_NOT_LINKED` |
| `GET` / `PUT /api/v1/admin/auth-providers/google` | 系统管理员，冻结豁免 `SystemAdministrator` | 读写后台配置；不返回密钥 |
| `GET /auth/me` | — | 新增 `hasPassword`、`google: { linked, email }`（邮箱脱敏） |
| `GET /admin/users`、`/admin/users/{id}` | 系统管理员 | 新增 `loginMethods`（`password` / `google`），详情另有谷歌邮箱、绑定时间、最近一次谷歌登录 |

新注册的账号进入引导，`returnTo` 不生效；唯一例外是官网诊断结果页 `/site-check`，先回到原来的结果（2026-12-28）。

回调错误码：`GOOGLE_LOGIN_UNAVAILABLE`、`GOOGLE_LOGIN_EXPIRED`（流程不存在、过期、已用或浏览器不符）、`GOOGLE_LOGIN_CANCELLED`、`GOOGLE_LOGIN_FAILED`、`GOOGLE_EMAIL_UNVERIFIED`、`GOOGLE_ADMIN_LINK_REQUIRED`、`ACCOUNT_UNAVAILABLE`、`GOOGLE_ALREADY_LINKED`、`GOOGLE_ALREADY_LINKED_OTHER`。085 未执行时绑定与后台接口返回 503 `EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED`，登录按钮不显示。

## 账号匹配

1. 谷歌账号（`sub`）已绑定 → 登录该用户（必须 active）。
2. 未绑定、谷歌邮箱已验证、与已有用户邮箱相同：普通 active 用户 → 自动绑定并登录，发通知邮件；系统管理员 → `GOOGLE_ADMIN_LINK_REQUIRED`（先用密码登录再手动绑定）；disabled / pending → `ACCOUNT_UNAVAILABLE`；该用户已绑定另一个谷歌账号 → `GOOGLE_ALREADY_LINKED`。
3. 邮箱不存在 → 新建账号，与邮箱注册相同的建账号逻辑（团队、owner、引导、注册积分、体验版、邀请奖励按回调请求 IP 判断新 IP），密码为占位值 `!external-only`，`email_verified_at` 为当前时间，落点 `/onboarding`。
4. 谷歌邮箱未验证 → `GOOGLE_EMAIL_UNVERIFIED`，不建任何数据。
- 绑定（已登录发起）：会话用户必须等于发起绑定的用户；谷歌邮箱可以与登录邮箱不同。
- 并发：同一谷歌账号两次回调同时新建时，唯一键冲突后重来一次，只会建一个账号。

**没有密码的账号**：`password_hash` 是占位值，任何密码都不通过；密码登录失败时与普通账号一样跑一次假 PBKDF2，耗时没有差别。通过「忘记密码」设置真实密码后两种方式都能登录。

## 配置

生效值由 `GoogleLoginSettingsStore` 读取：`auth_provider_settings` 的 `google` 行逐项覆盖配置文件 `Auth:Google:*`（`Enabled`、`ClientId`、`ClientSecret`、`RedirectUri`；`Authority` 只在配置文件）。进程内缓存 30 秒，本实例保存后立即失效，其他实例最多 30 秒。

后台「登录方式」页面：
- 密钥只写不读，页面显示末 4 位；留空表示不修改，「清除密钥」保存为空串，回落到配置文件。
- 回调地址：绝对地址、不带查询和片段、路径必须是 `/api/v1/auth/google/callback`，除 localhost / 127.0.0.1 外必须 https。**域名必须与用户访问的站点相同**（浏览器绑定 Cookie 写在发起站点上），并已在谷歌控制台「已获授权的重定向 URI」登记；一次只能有一个回调地址生效。
- 每次实际修改写后台审计：动作 `auth_provider.google.update`，目标类型沿用 072 的 `feature_flag`，target_id `auth_provider.google`，摘要不含密钥。

谷歌控制台：创建「Web 应用」OAuth 客户端；同意屏幕只要 `openid email profile`；处于「测试」状态时要把使用的谷歌账号加入测试用户。服务端需要能访问 `accounts.google.com`、`www.googleapis.com`、`oauth2.googleapis.com`（本机经 Clash TUN；服务器在中国大陆时可能整体不可用）。

## 安全要点

- 授权流程只存 `state`、`nonce` 和浏览器绑定值的 SHA-256；PKCE S256；id_token 校验签名（发现文档 + JWKS，签名失败强制刷新一次）、`iss`、`aud`、`exp`（2 分钟偏差）、`nonce`。
- `returnTo` 只接受站内相对路径，不能指向登录、注册、找回、重置页。
- 不保存谷歌 access_token，不申请 refresh_token。
- 日志只记原因码、用户 ID、IP 和异常类型（EventId 4210–4214），不出现授权码、令牌、state、nonce、verifier、密钥、Cookie、邮箱明文或谷歌 `sub`。

## 发布与回滚

1. 执行 [085](../db/migrations/085_auth_external_identities.sql)（应用账号、utf8mb4；只依赖 008、084，不改审计表，可重放）。
2. 发布 API（Worker 不受影响）→ 重新生成前端类型并发布前端。
3. 在后台「登录方式」页面填写配置并打开开关。

关闭：后台关闭开关即可，已有绑定保留。回滚代码：旧代码不读三张新表；只用谷歌注册的账号用密码登录照常得到 401，可通过「忘记密码」恢复。数据库回滚前先统计受影响账号并备份，再执行 [085 回滚](../db/migrations/rollback/085_auth_external_identities_rollback.sql)（只删三张表，保留审计记录）。本机回滚镜像：`jogeoai-api:pre-085-20261215`。

## 已知限制

- 从 `/login?redirect=…` 发起谷歌登录后失败，回到登录页时原 `redirect` 会丢失。
- 已登录的用户打开带 `authError` 的登录页会先被路由守卫转走，看不到提示（正常流程不会出现）。
- 自动关联把「谷歌已验证的邮箱」当作所有权证明；系统管理员已排除。
- 已登录用户再走一次谷歌登录时，旧会话不吊销，与密码登录一致。

## 测试

```bash
dotnet test tests/Jogeoai.Tests --filter "FullyQualifiedName~.ExternalLoginRulesTests.|FullyQualifiedName~.GoogleOidcClientTests.|FullyQualifiedName~.ExternalLoginSqlTests.|FullyQualifiedName~.ExternalAuthApiTests.|FullyQualifiedName~.AdminAuthProvidersApiTests."
```

SQL 用例需要 `JOGEOAI_ADMIN_USERS_TEST_CONNECTION`（库名 `jogeoai_admin_users_test`，001–085）。测试不访问网络，谷歌服务用本地生成的密钥和假端点代替。前端：`npx vitest run tests/google-login.test.ts tests/account-security.test.ts tests/admin-login-providers.test.ts tests/auth-form.test.ts`；夹具见 `Jogeoai.web/tests/google-login-fixture.mjs` 文件头。
