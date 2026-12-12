# 后台审计日志（迁移 072）

系统管理员的后台写操作，统一追加记录到 `admin_audit_events` 表，并通过 `GET /api/v1/admin/audit-logs` 查询。需求与设计见 `.trellis/tasks/archive/2026-12/12-10-admin-audit-log/`（`prd.md`、`design.md`、`verification.md`）。

**状态（2026-12-10）**
- 已完成：源码、定向单测，以及在隔离库 `jogeoai_admin_audit_test` 上的 SQL 测试。另在临时端口 5280 核对了 Swagger 中文说明，并重新生成了前端类型。
- 11:39 本机 `jogeoai` 已执行 072，5260 的 API 容器已重建。真实的卡密批次和作废两条留痕、筛选和翻页已核对，见 [本机状态核对](local-state-verification.md)。
- 指派订阅、改套餐、发积分和两个开关，只有隔离库 SQL 测试作为证据。
- 本机经 Docker 端口转发，记录的 IP 是网桥网关地址；服务器上需要配置 `ForwardedHeaders` 受信代理才能拿到真实 IP。
- 前端入口：`Jogeoai.web` 的 `/admin/audit-logs`（2026-12-10），兑换码页的生成批次和作废对话框可以填写可选原因。用 3001 真实 API 核对过列表、北京时间、筛选和详情；13:35–13:36 通过页面带原因生成 1 张 starter 卡密并作废（批次 `eaa6976f…`），两条审计记录的原因和摘要都正确，审计行中没有卡密末 4 位。详见 `Jogeoai.web/README.md`。

## 记录哪些操作

| 接口 | 动作码 | 目标类型 / 目标 ID | 租户 | before | after |
| --- | --- | --- | --- | --- | --- |
| `POST /api/v1/admin/plan-codes/batches` | `plan_code.batch_create` | `plan_code` / 批次 ID | 空 | 空 | `batchId, planCode, months, quantity, expiresAt, note` |
| `POST /api/v1/admin/plan-codes/{codeId}/revoke` | `plan_code.revoke` | `plan_code` / 卡密 ID | 空 | `status, planCode, batchId` | `status` |
| `POST /api/v1/admin/tenants/{tenantId}/subscription` | `subscription.assign` | `subscription` / 租户 ID | 该租户 | `planCode, effectivePlanCode, source, startedAt, expiresAt, periodIndex, periodStartedAt, periodEndsAt` | 同左（变更后） |
| `PUT /api/v1/admin/plans/{code}` | `plan.update` | `plan` / 套餐编码 | 空 | 有变化的字段的旧值 | 有变化的字段的新值 |
| `POST /api/v1/admin/tenants/{tenantId}/credits/grants` | `credit.grant` | `credit` / 账本记录 ID | 该租户 | `availableCredits` | `ledgerEntryId, amount, balanceAfter, externalReference` |
| `PUT /api/v1/admin/model-visibility/{engine}` | `feature_flag.model_visibility.set` | `feature_flag` / 引擎代码 | 空 | `enabled` | `enabled` |
| `PUT /api/v1/admin/collection-channels/{channel}` | `feature_flag.collection_channel.set` | `feature_flag` / 渠道代码 | 空 | `enabled` | `enabled` |
| `POST /api/v1/admin/view-sessions`（迁移 077，2026-12-12） | `impersonation.view_start` | `impersonation` / 视图会话 ID | 被查看的租户 | 空 | `tenantId, siteId, expiresAt`；续期时多一个 `renewedFrom`（被取代的视图会话 ID） |
| `POST /api/v1/admin/view-sessions/{viewSessionId}/end`（迁移 077，2026-12-12） | `impersonation.view_end` | `impersonation` / 视图会话 ID | 被查看的租户 | 空 | `endedAt` |

每条记录还会保存：
- 操作人
- 客户端 IP：取受信转发头处理后的 `RemoteIpAddress`
- User-Agent：去掉控制字符，截断到 512
- 原因
- UTC 时间

目标类型白名单为 `user`、`tenant`、`site`、`credit`、`subscription`、`feature_flag`、`impersonation`、`plan`、`plan_code`，迁移 074 起再加 `collector`。`collector` 原本由网页采集的批量绑定操作与平台暂停写入（`web_binding.*`、`web_platform.*`），这两个接口已随安卓网页采集于 2026-12-11 删除，见 README「安卓网页采集下线」；白名单和库内约束保留，已写入的历史行照常可查，前端按原始动作码显示。其中 `site`、`collector` 目前没有写入方；`impersonation` 由系统管理员跨租户只读视角写入（上表最后两行，迁移 077，2026-12-12 源码与隔离库测试，本机未执行 077，见 [只读视角说明](admin-cross-tenant-view.md)）。`user` 由后台用户管理写入（7 个 `user.*` 动作，2026-12-10，见 [后台用户管理说明](admin-user-management.md)）。

**原因字段**
- 指派订阅、发积分：沿用原来的必填原因。
- 其余 5 个接口：请求体新增可选的 `reason`，最多 500 字符，超长返回 400 `INVALID_REASON`。
- 作废卡密：可以不带请求体。

## 规则

- **不记敏感信息**：before/after 只来自每个动作的白名单摘要，不序列化请求或实体。卡密明文、哈希、末 4 位、密码、会话 Token、Provider 凭据都不会写入审计表。
- **只追加**：代码里只有 INSERT 和 SELECT，没有修改或删除审计记录的路径。数据库层面不加触发器。
- **与业务同事务**：审计记录在业务事务内写入。写入失败时业务一起回滚。
- **无实际变化不记录**：以下情况不写审计：
  - 发积分时外部流水号重放
  - 作废已作废的卡密
  - 开关提交的值等于当前生效值（缺行视为开启）
  - 改套餐时没有任何字段变化
- **校验失败不记录**：返回 400、404、409 的请求不写审计。
- **未迁移时**：
  - 7 个写操作照常成功，每次记一条 Warning（EventId 7201，只含动作码和目标）。
  - 查询接口返回 503 `ADMIN_AUDIT_SCHEMA_NOT_MIGRATED`。

## 查询接口

`GET /api/v1/admin/audit-logs` 仅系统管理员可用：未登录返回 401，非系统管理员返回 403。

| 参数 | 说明 |
| --- | --- |
| `actorUserId`、`tenantId` | GUID |
| `action` | 精确匹配 |
| `targetType` | 必须在白名单内 |
| `targetId` | 必须和 `targetType` 一起使用，否则 400 `INVALID_TARGET_TYPE` |
| `from`（含）、`to`（不含） | ISO 8601，必须带 `Z` 或 `±hh:mm`；查询串里的 `+` 要写成 `%2B`。格式错误或 `from` 不早于 `to` 时 400 `INVALID_TIME_RANGE` |
| `cursor` | 上一页返回的 `nextCursor`；无法解析时 400 `INVALID_CURSOR` |
| `limit` | 1–100，默认 50；超出范围 400 `INVALID_LIMIT` |

- 结果按写入顺序倒序排列，只有还有下一页时才返回 `nextCursor`。翻页过程中新写入的记录不会出现在后续页。
- 已知限制：两个审计事务并发时，后提交的那条记录可能拿到更小的序号；如果它在第一页读取之后才提交，本次翻页会看不到它。后台写操作频率低，接受这一限制。
- 操作人的名称和邮箱、租户名称在查询时关联读取。用户或租户已被删除时显示为空。
- 非法 GUID、非整数的 `limit` 会被框架模型绑定拦下，返回默认的 400 ProblemDetails，和其他后台列表接口一致。

## 发布与回滚

1. 用应用账号执行 `db/migrations/072_admin_audit_events.sql`，必须加 `--default-character-set=utf8mb4`。脚本可重复执行，没有前置迁移依赖。
2. 发布 API。
3. Worker 随下次发布带上新的依赖注册即可：Worker 不调用这些写操作，但构造这几个 Store 需要 `AdminAuditWriter`。
4. 从新 API 重新生成 `Jogeoai.web` 类型（本次已生成）。

**回滚**：先备份，再执行 `rollback/072_admin_audit_events_rollback.sql`（会删除全部审计记录）。新代码在表不存在时自动按“未迁移”处理，所以可以先回滚数据库，再回退代码。

## 不在本期范围

- 后台审计日志的前端页面。
- 导入 `subscription_events`、`collector_app_events` 的历史数据（两张表继续照常写入）。
- 保留期、归档和导出。
- App 账号池、采集参数等其他后台写操作接入审计。
