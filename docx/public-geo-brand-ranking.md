# 公开行业品牌榜（迁移 076）

> 现状说明（2026-12-12）。需求与目标设计见 [PRD](public-geo-brand-ranking-prd.md)；技术设计与实现细节见 `.trellis/tasks/12-12-public-geo-brand-ranking/design.md`。
> **状态：源码完成，未上线。** 076 只在隔离测试库执行过，本机 `jogeoai` 未执行；本机 5260 的 API / Worker 未重建；没有调用过真实平台，没有发布过任何一期。

## 做了什么

免登录可看的行业品牌榜。首期一张榜单「智能手机品牌 AI 提及榜」（`smartphone`）。

- **数据**：只用内部榜单租户（`e01a0760-0000-4000-8000-000000000076`，系统租户）采集的回答，不读任何客户租户的数据。榜单自己维护品牌名单、别名、排除词和问题集。
- **采集**：Worker 每周按配置的时刻为每张启用的榜单建一期，经国内 API 渠道的 6 个平台（豆包、DeepSeek、千问、元宝、智谱清言、Kimi）各采 1 次。积分从榜单租户的内部余额预留和结算。
- **计算**：对合格回答（采集成功且有正文）用 `MentionMatcher` 识别品牌，排除词优先。算出「全部」和 6 个平台共 7 个范围的提及次数、提及率、平均提及排名、排名，存成这一期不可变的结果快照。
- **发布**：每期由系统管理员在后台确认后公开，可以下线。
- **公开页面**：`/rankings` 下由后端输出 HTML，含方法说明、样本量和申诉邮箱，进 sitemap。匿名请求只读已发布的快照，按 IP 限流。
- **后台**：前端 `/admin/rankings`（侧栏「榜单管理」），接口 `api/v1/admin/public-rankings`（16 个，只有系统管理员可用，写操作留审计）。

指标口径、页面结构和合规要求以 PRD 第 6、8、10 节为准。

## 地址

| 地址 | 内容 |
| --- | --- |
| `/rankings` | 只有一张榜单时直接显示它的最新一期（规范链接指向 `/rankings/smartphone`）；多张时是目录 |
| `/rankings/smartphone`、`/rankings/smartphone/{平台}` | 最新一期；平台取 `doubao`、`deepseek`、`qwen`、`yuanbao`、`qingyan`、`kimi` |
| `/rankings/smartphone/weeks/{周一日期}`、`…/{平台}` | 指定的一期 |

不存在、未发布或已下线的返回 404。200 页面 `Cache-Control: public, max-age=300`，404 页 `max-age=60`。

## 配置（API 与 Worker 共用 `PublicRanking__…`）

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `Worker__Enabled` | `false` | Worker 的每周采集与计算 |
| `TimeZone` | `Asia/Shanghai` | 统计周与采集时刻的时区 |
| `CollectDayOfWeek` / `CollectTime` | `Monday` / `02:00` | 每周采集时刻 |
| `MaxCollectHours` | 24 | 超过后用已有回答计算 |
| `MinEligiblePerPlatform` / `MinEligibleTotal` | 30 / 150 | 单平台、「全部」的样本量门槛；「全部」不足时不能发布 |
| `ContactEmail` | 无 | 申诉邮箱；为空时不能发布 |
| `StylesheetUrl` | `/rankings.css` | 页面同时引用 `Blog:StylesheetUrl` |
| `RateLimit__PerIpPerMinute` / `SharedPerMinute` | 120 / 1200 | 公开页面限流 |

站点地址复用 `Blog:SiteUrl`。前端首页入口由构建变量 `VITE_PUBLIC_RANKINGS_ENABLED=true` 打开，默认不显示。

## 发布顺序

1. 在目标库用应用账号和 `--default-character-set=utf8mb4` 执行 `db/migrations/076_public_rankings.sql`。
2. **同时**发布 API 与 Worker；Worker 设 `PublicRanking__Worker__Enabled=true`。
3. 网关把 `/rankings` 及其子路径转给后端（与 `/blog` 相同）；`/rankings.css` 由前端静态目录提供。
4. 配置 `PublicRanking__ContactEmail`。
5. 发布前端（后台「榜单管理」）。
6. 管理员录入审定后的问题集、品牌名单、排除词，启用榜单。
7. 第一期采集、计算、抽查、发布；核对公开页面后再打开首页入口。

未执行 076 时：公开页面 404，后台接口 503 `PUBLIC_RANKING_SCHEMA_NOT_MIGRATED`，Worker 的榜单任务停用并记警告，其他功能不受影响。

## 回滚

- 内容：下线有问题的一期，或暂停榜单。
- 入口：关闭首页入口开关；去掉网关的 `/rankings` 规则。
- 数据：`db/migrations/rollback/076_public_rankings_rollback.sql` 只删 5 张榜单表并改回审计白名单，保留榜单租户、品牌行、提问、采集和积分记录。

## 已验证

2026-12-12：
- 后端定向测试 161 项通过，含隔离库上的 SQL 用例。
- 授权与博客相关测试 141 项通过；博客输出与改动前逐字节一致。
- 前端定向测试 79 项通过，`npm run build` 成功。
- 迁移 076 在隔离库上从 001 执行、重放和回滚都通过。
- 后台页面在内存夹具上走查过（1440px 与 375px）；公开页面用测试数据渲染的 HTML 走查过（1440px 与 375px）。

命令与结果见任务目录的 `verification.md`。

## 未验证与已知限制

- 没有在本机 `jogeoai` 执行 076，没有起真实 API / Worker 跑过一期，没有调用真实平台，积分的真实预留与结算未核对。
- 网关规则不在仓库里，`/rankings` 的转发未在真实网关上核对。
- 首份问题集、品牌名单、别名、排除词已于 2026-12-12 审定（任务目录 `content/smartphone-draft.md`：16 个品牌，子品牌单独上榜，产品线名只收 iPhone 与 Galaxy），尚未录入任何环境。
- 页面文案与方法说明待法务审阅。
- 后台各期列表接口不带各平台合格回答数和发布人，前端为最近 12 期逐个读取详情补齐，更早的期这两列显示「—」；发布人只显示「我」或「管理员 + 标识前 8 位」。
- 后台品牌目录没有系统标记字段，榜单的采集用品牌只能靠名称「榜单采集占位品牌（系统）」识别。
- 建采集过程中进程崩溃，可能留下一轮没有任何一期引用的采集（浪费一轮调用，不影响公开数据）。
