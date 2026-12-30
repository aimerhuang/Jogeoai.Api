# Jogeoai 项目指引

## 定位
Jogeoai 是 AI 可见性服务的 .NET 后端，提供采集、分析、品牌与内容管理，可本机调试。
现状和操作入口以 [README.md](README.md) 为准；[底层设计](docx/cloro-foundation-design.md) 是后续实现目标。

## 启动与验证
- 用户长期偏好（2026-10-28）：采集任务直接执行，不创建 Trellis 任务；不再逐次询问是否建任务。此偏好仅适用于运行采集，不扩展到新功能开发或采集器代码修改；人工验证码、权限审批和破坏性操作仍按各自规则处理。
- 首次运行 `./scripts/setup-local.sh`，需要 .NET 10 SDK 和正在运行的 Docker。
- API：`./scripts/run-local.sh api`；Worker：`./scripts/run-local.sh worker`。
- 验证：`dotnet build Jogeoai.slnx`，以及 `http://localhost:5260/health/live`、`/health/ready`。
- 只测试本次新增或修改的功能及其直接受影响的行为，优先运行对应测试类、测试用例或受影响项目的测试；不要每次默认运行全局测试套件。只有跨项目公共契约、共享基础设施、解决方案配置、发布流程变化，或定向测试无法覆盖明确的跨模块风险时，才扩大测试范围，并记录原因。纯文档或规则修改不运行代码测试；每次提交记录实际执行的命令和结果。
- 数据库 migration 或集成测试完成后清理不再需要的临时测试表/测试库；清理前列明对象并确认不涉及共享开发库、业务数据或命名数据卷，取得确认后再删除。
- 对外公开的 Controller、DTO、枚举和接口成员使用中文 XML 注释，确保 Swagger UI 中的接口说明为中文。
- VS Code 调试入口在 `.vscode/launch.json`；启动前检查 5260 端口是否已被现有 API 占用。

## 技术栈
- ASP.NET Core Controllers、OpenAPI、BackgroundService、MySQL 8.4。
- 业务 Store 与连接探测使用 MySqlConnector 和显式 SQL；未引入 ORM（SqlSugarCore 一直未被使用，已于 2026-12-09 移除）。
- `global.json` 使用 .NET 10 SDK 的 `latestFeature` 滚动策略。

## 目录与约定
- `src/Jogeoai.Api`：HTTP 入口；`src/Jogeoai.Worker`：后台服务。
- Domain、Application、Infrastructure 与 Providers 项目按各自层次扩展。
- `docx/` 存放当前功能说明与目标设计，`scripts/` 存放可重复使用的本地启动脚本。
- `references/elmo/` 仅为只读参考，不加入解决方案、不安装依赖或套用其项目规则。
- 新前端在相邻的 `/Library/Project/Jogeoai.web`（约定见其 AGENTS.md，规划与验收记录在本仓库 `.trellis/tasks/archive/2026-12/10-15-frontend-rebuild*`）；旧前端 `/Library/Project/Jogeoai.vue` 只读参考，不修改。后端公开契约变更后需重新生成前端类型并同步两边 README。
- `.env` 和 User Secrets 保存本地配置；不将密钥、连接串值或原始敏感响应写进文档与日志。
- 修改数据库配置时同步 `.env` 的 `MYSQL_*` 和连接串；已有数据卷不会因环境变量变化重建账号。
- 不把设计文档中的目标内容直接描述为已实现；只有当前源码、已执行 migration 或真实运行态验证过的 `/api/v1`、任务状态和迁移才能写入现状说明。

## 当前状态与下一步
- 模块实现与迁移入口见 [README](README.md)，带日期的服务快照见 [本机状态核对](docx/local-state-verification.md)。API 健康、Worker 进程存在、时隙 `completed`、回答成功和积分结算分别验证，不能相互替代；接口定义存在也不代表端到端验收通过。
- 邮箱验证码与五步引导见 [注册引导说明](docx/registration-onboarding.md)；SMTP 登录成功不等于验证码实际投递。引导的同步快速推荐不依赖研究 Worker，提问弹窗的 `brand-research` 仍依赖。知识库依赖 012/013，内容管理依赖 014，未完成需求与验收见 [内容管理说明](docx/content-management.md)。
- 品牌信息页依赖 043，须先迁移再重启新构建的 API/Worker；本机网址读取的开发环境开关 `ArticleSource:AllowFakeIpRange`（Clash fake-ip）见 [品牌知识库说明](docx/brand-knowledge.md)。
- 采集器账号池依赖 035，必须用 root 执行；旧说明已于 2026-12-19 随旧网页采集文档删除。网页采集重做（Camoufox 多账号固定指纹、国内 7 个平台、CN 出口、独立网页渠道、结果结构同 App）2026-12-19 规划，见 `collector/docs/12-19-web-camoufox-cn/prd.md`；T4 网页节点接入（090）与 T5 接入每日监控（091）见下文两条。MCP 只读访问依赖 044，先迁移再发布 API，见 [MCP 访问说明](docx/mcp-access.md)。
- 品牌监控配置依赖 047，五档频率（含「3天1次」）和 App 全频率另需 055。先迁移，再同时发布 API 和 Worker。团队默认配置依赖 048，使用 root 执行后再发布 API。见[品牌监控配置](docx/brand-monitoring-config.md)与[团队默认配置](docx/team-monitoring-config.md)。
- App 采集依赖 049，绑定配额依赖 052，终端激活、设备基础状态和发题时钟依赖 053。绑定上报与设备详细状态还需 054，缺失时相关请求返回 503。先迁移，再发布 API 和 Worker，最后更新后台与采集端。两端均须配置开放租户，名单默认为空。见 [App 渠道说明](docx/app-channel.md)。
- 配额内的新绑定默认按健康状态自动批准。设置 `AppChannel:AutoApproveBindings=false` 后逐条批准；已有待批准或运营停用的绑定由管理员恢复。
- Cloro key 池依赖 022；目标库须先执行迁移再发布 API/Worker，运维及回滚见 [Cloro key 池说明](docx/cloro-key-pool.md)。迁移与本机验收不能推导其他运行库已部署。
- 采集模型全系统显示开关依赖 057（应用账号可执行）。先迁移，再**同时**发布 API / Worker，最后发布前端；未迁移时视同全部启用。见 [模型显示开关说明](docx/model-visibility.md)。
- 模型开关重新开启后的「补采今日」（`POST /api/v1/admin/model-visibility/{engine}/backfill-today`，Trellis `12-15-model-reenable-admin-backfill`）没有迁移：先发布 API，再发布前端，Worker 不需要发布。只补该模型今天缺的组合，API / App 分开判断积分。2026-12-15 已验证：构建、隔离库（001–084）定向测试 84 项、前端 vitest 149 项与构建、夹具走查；另用临时 5280 API + 3028 前端在本机库真实核对 API 渠道补采、重放与审计（Copilot 因 Cloro 不可用再次失败，积分未扣）。未验证：App 渠道真实补采、积分不足真实拒绝；5260 未重建（源码同时含未完成的谷歌登录改动），未发布。见 [模型显示开关说明](docx/model-visibility.md)。
- 补采不受采集端状态影响 + 后台一键「全局补采」（`POST /api/v1/admin/monitoring/backfill-today`，系统管理员，`Idempotency-Key` 必填；Trellis `12-17-backfill-today-regardless-collector`）没有迁移，**只发布 API**（Worker 不变），再重新生成前端类型并发布前端。口径（用户 2026-12-17）：按周期判断（低频平台本周期已采到不补）；本周期仍开着的 App 任务（排队、等重试、重试预算暂停、租约过期）原地重置为立即可领（只改 `next_attempt_at` / `last_block_reason` / `failure_count`），已作废或没有任务的组合新排补采时隙，租约有效的跳过并计「正在采集中」，平台暂停照样排队；业务侧拦截不变（要新排且余额不足时该品牌 App 部分整体跳过，只重置不查余额）。按模型「补采今日」同口径且不再限每天一次；不做租户侧补采按钮。2026-12-17 已验证：构建、隔离库 `jogeoai_app_channel_test_bf1217` / `jogeoai_answer_mode_test_bf1217` 定向测试 71 项与 `AppLeaseSqlTests` / `AppCycleRunSqlTests` 63 项、独立复核、前端 vitest 173 项与构建、夹具走查。未验证：5260 未重建、真实设备领取重置后的任务、真实页面、生产量级同步请求耗时；未发布。已知无关失败 `TenantFreezeEndpointTests.ExemptWriteEndpointsMatchTheReviewedList`。见 README「复核与一键补采」2026-12-17 一节与 [后台任务监控说明](docx/admin-monitoring-overview.md)。
- 品牌「智能识别」官网换 www 形式重读、联网搜索无引用摘要仍采用（Trellis `12-15-brand-recognition-search-fallback`）没有迁移，只需发布 API。2026-12-15 构建与定向测试 109 项通过，并用真实网关重放的原始响应核对；用户随后复现模型摘录核对失败，追加多段摘录核对与「搜索摘要兜底作介绍」，定向测试 111 项；5260 已于 16:1x 再次只重建 API（回滚镜像 `pre-brand-search-20261215`），「巨鼎医疗 + https://clearofchina.com」真实识别经兜底补出介绍。前端（`Jogeoai.web`）按用户要求不再展示识别 warnings 与「已补全」提示，补不上只显示「未找到」，不需重新生成类型。无引用摘要分支只有单测，前后端均未发布。见 [品牌资料识别说明](docx/brand-creation.md)。
- 新用户引导完成即开始采集、默认目标改为「全部可用 App 国内平台 + Cloro」、App 渠道可对全部租户开放（Trellis `12-15-new-user-monitoring-autostart`）没有迁移。口径（用户 2026-12-15）：国内模型默认走 App 渠道，**国内 API 渠道默认不可用**（默认目标永不选国内 API；060 种子改为 `api` 关闭、表存在但缺行按关闭，只影响新环境，已部署环境开关不变；新建隔离测试库同样默认关闭）。新开关 `AppChannel:OpenToAllTenants` 须 API / Worker 同值：先以 `false` **同时**发布 API / Worker，再两边同时打开，最后发布前端；打开前按生产量核对领取 / 容量 / 截止执行计划（隔离库 EXPLAIN 有全表扫描风险）。回滚为两边改回 `false`。2026-12-15 源码、定向单测与隔离库 SQL 测试完成，前端 vitest 与构建通过；2026-12-15 19:15（北京时间）本机 5260 的 API / Worker 已同时重建并打开开关（写在 `.local/docker/compose.local.yml`，回滚镜像 `pre-autostart-20261215`），在出问题的体验版账号上真实看到 App 计划、即时时隙和 15 个排队任务；引导完成入队与系统基线写入、真实终端领取未在本机验证；前端未发布。见 README 同名一节。
- App 同一设备 5 分钟后可重新领取同一任务（取代「发过题永久排除」与「未发题最多 3 次」，删除 `AppChannel:RetryPolicy:NotSentPerDevice`）没有迁移，也没有 Trellis 任务。先升级采集端（`Ai-visiblility-collector` 的 `node.ts` 不再拒绝同设备重领），再**同时**发布 API / Worker。2026-12-15 构建、隔离库定向 SQL 测试 70 项与采集端 `node.test.ts` 80 项通过；5260 未重建，真实终端未验证，未发布。见 [App 渠道说明](docx/app-channel.md) 同日一节。
- 采集渠道全局开关（「国内 API 提问」「App 采集」）依赖 060（应用账号、utf8mb4）。先迁移，再**同时**发布 API / Worker，最后发布前端；未迁移时视同两个渠道都开启。API 开关不影响经 Cloro 接入的国际模型。见 [采集渠道开关说明](docx/collection-channel-switches.md)。
- 文章写作模型列表与自动回退依赖 058（应用账号、utf8mb4）。先迁移，再**同时**发布 API / Worker，最后发布前端；未迁移时写作退回 `deepseek-article` 单一配置。联网搜索仍用 `deepseek-article` 行。见 README「文章写作模型列表与自动回退」与 [内容管理说明](docx/content-management.md)。
- 官网诊断报告（首页锁定、「优化 → 报告管理」、PDF、50 积分；Trellis `12-28-site-report-management`）依赖 097（应用账号、utf8mb4，前置 014 / 041，不依赖 093–096）。先迁移，再发布 API（Worker 不动，镜像要带 `Pdf/`、字体和 PDFsharp 6.2.4），再重新生成类型并接着发布前端；未迁移时首页诊断照旧完整显示，报告接口返回 503。口径（用户 2026-12-28）：未登录只显示封面和前 2 条做法，其余只有锁图标与「注册登录可看全部内容」；每个团队第一份首页报告网页版免费，第一次下载 PDF 收 50 积分；报告管理里生成的，生成时收 50 积分含 PDF；一份只收一次，没有完整生成就退回。回滚：先退前端，等生成中的报告结束再退 API，097 可保留。2026-12-28 已验证：构建、隔离库 `jogeoai_site_report_test_1228` 上 097 执行 / 重放 / 回滚 / 再执行与 16 项 SQL 测试、真实 API 走通「快照 → 登录 → 引导 → 付费 → 下载」、夹具与真实 API 的页面走查、独立复核并修正。未验证：真实模型生成付费报告、真实谷歌与邮箱注册回跳、生产量级 097 用时、50 积分是否覆盖模型成本。本机 `jogeoai` 已于 2026-12-28 18:08（北京时间）备份后执行 097、只重建 API（回滚镜像 `pre-site-report-20261228`，Worker 未动），真实首页诊断已核对锁定；其他环境未发布；前端在本地分支 `feat/site-readability-check`，未提交。见 [官网诊断报告](docx/site-reports.md)。
- 首页官网 AI 可读性诊断（`POST /api/v1/public/site-checks` 与 `GET …/{id}` 轮询；Trellis `12-28-homepage-site-readability-check`）没有迁移，只发布 API（`SiteCheck__Enabled=true`，默认关闭），再发布前端，不依赖国内主备渠道。用户 2026-12-28 决定用它取代首页的品牌提及体检；下一条的第一批改动随之搁置，代码保留。同日试用后改为第二版：六个维度的结论与优先提升，不打分；内容由模型网关分析并核对，每次 12 次调用、1 到 2 分钟，每个 API 进程每天最多 300 个网站（`SiteCheck__AnalysisDailyLimit`），公开网页的文字会发给模型网关。2026-12-28 已验证：定向测试、五轮逐句准确度核对（最后一轮 432 句中 10 句不准，无严重错误）、夹具走查、本机 5260 只重建 API（回滚镜像 `pre-site-diagnosis-20261228` 退到第一版，`pre-site-check-20261228` 退到没有本功能，Worker 未动）并用真实官网试用。未验证：国内服务器访问、真实网关 IP 透传、多实例。前端在本地分支 `feat/site-readability-check`，未提交；搁置的旧体检改动保存在本地分支 `feat/homepage-lead-check`（`860e035`）；其他环境未发布。前端单独上线须在线上版本上应用本任务改动，`main` 依赖国内主备渠道的新后端。见[官网 AI 可读性诊断](docx/site-readability-check.md)。
- 首页免费体检依赖 059 与 096（应用账号、utf8mb4；第一批改版 Trellis `12-25-homepage-lead-check-p1-api`，父任务 `12-25-homepage-lead-check`，口径见父任务决策 D1–D14）。当前源码含未发布的国内平台主备渠道，须按它的顺序一起发布：关闭入口 → 096 → 内部租户加入 API 与 Worker 的 App 名单（或 `OpenToAllTenants=true`）→ 配好 `Email__*`、`Auth__PasswordReset__SiteUrl`、`FreeCheck__Captcha__*` → 发布 API / Worker → 重新生成类型并发布前端 → 隐私说明上线后打开入口。旧前端没有邮箱字段，提交会返回 400。报告邮件的后台服务只在 API 进程，发信前由模型写「解读」（回答与填写的名称会发给模型网关，不含邮箱；没有写成时报告照发，`FreeCheck__InsightEnabled=false` 可关闭）；PDFsharp 锁定 6.2.4（MIT），6.5 起为 AGPL，不得升级。
  - 2026-12-25 已验证：构建、隔离库 `jogeoai_free_check_test_lead1225` / `jogeoai_answer_mode_test_lead1225` 上 096 执行 / 重放 / 回滚 / 再执行与定向测试，真实 API / Worker 容器连隔离库的端到端，以及用本机模型网关对 16 份回答试写解读。未验证：阿里云验证码真实密钥、真实邮箱投递、真实设备采集三个平台的引用读取。
  - 前端（`12-25-homepage-lead-check-p1-frontend`，`Jogeoai.web`）2026-12-26 源码完成，未提交：首屏表单、人机验证、等待页、报告解读、引导首轮确认、`/privacy` 草稿。定向测试、构建、夹具走查通过，并接过一次连隔离库的真实 API；阿里云弹窗只用替身脚本走过。隐私说明待用户定稿，定稿前不开放入口。
  - 本机 `jogeoai` 只执行过 059，5260 仍是旧版；未发布。见[免费体检说明](docx/free-visibility-check.md)。
- 引用域名网站分类 v2 依赖 034 与 056。先迁移，再发布 API 与前端；字典细类经审核写入，旧快照须整体刷新。发布与验证见 README「当前实现」。
- 未分类引用来源每日识别与后台审核依赖 078（应用账号、utf8mb4）。先迁移，再**同时**发布 API / Worker，最后发布前端。Worker 只写候选表，字典规则只在系统管理员审核通过后写入（source = daily_review）；回滚置 `CitationDomains__Classifier__Enabled=false`。2026-12-12 源码与隔离库测试完成，本机未迁移、未重建，真实模型与真实页面未验证。见 README「未分类引用来源每日识别与后台审核」。
- 体验版只能采集国内大模型（`PlanModelRules` 叠加到 057 / 060 排除判定，400 `PLAN_MODEL_NOT_INCLUDED`）没有迁移，须**同时**发布 API / Worker，再发布前端。2026-12-14 源码与定向单测完成，本机 API / Worker 已于 22:56 同时重建（同批带上邀请奖励未发布代码，082 未执行）；前端未发布。见 README「体验版只能采集国内大模型」。
- 套餐目录三档（体验版 1 品牌 / 10 提问、基础版 1 / 20、专业版 3 / 60，入门版与标准版停用）与展示价格依赖 081（应用账号、utf8mb4）；基础版 ¥88 / 每月 6,400 积分、专业版 ¥189 / 每月 16,800 积分另需 083（纯数据，不需重新发布；本机 `jogeoai` 已于 2026-12-14 21:04 备份后执行）。先迁移，再**同时**发布 API / Worker，最后发布前端。2026-12-14 源码与定向单测完成；本机 `jogeoai` 已于 15:55 备份后执行 081，API / Worker 同时重建，ulinktek 与一个体验版租户超额保持原状；前端未发布，邀请奖励见下一条。见 README「套餐目录改为体验版 / 基础版 / 专业版」。
- 谷歌账号登录依赖 085（应用账号、utf8mb4，只依赖 008 / 084，不改审计表；Trellis `12-15-google-login`）。先迁移，再发布 API（Worker 不受影响），再发布前端，最后由系统管理员在后台「登录方式」页面填写客户端 ID、密钥（只写不读）、回调地址并打开开关；回调地址的域名必须与用户访问的站点一致并已在谷歌控制台登记。同邮箱已验证的普通账号自动绑定，系统管理员不自动绑定；只用谷歌注册的账号密码为占位值，经「忘记密码」设置。本机 `jogeoai` 已于 2026-12-15 14:22 备份后执行 085、只重建 API（同批带上另一会话未完成的「补采当天任务」代码），用真实谷歌账号验收了自动关联、新注册、解绑与重新绑定；前端未发布。见 [谷歌登录说明](docx/google-login.md)。
- 自助找回密码与修改密码依赖 084（应用账号、utf8mb4，前置 045 / 073；Trellis `12-15-password-selfservice`，父任务 `12-15-account-auth-selfservice` 另含谷歌登录（见上一条）；支付与发票按用户 2026-12-15 决定不做）。先迁移，再发布 API（Worker 不受影响），最后发布前端；未迁移时两个新接口返回 503，管理员重置不变。申请接口不管邮箱是否注册都返回相同的 202，查用户与发信在 API 进程内队列完成。本机 `jogeoai` 已于 2026-12-15 10:11 备份后执行 084、只重建 API，在用户指定账号上真实走通自助重置、新密码登录和修改密码；旧密码失效与真实锁定未验证，前端未发布。见 [自助找回密码说明](docx/password-self-service.md)。
- 邀请注册奖励依赖 082（应用账号、utf8mb4；Trellis `12-14-invite-referral-credits`；2026-12-14 用户修订为不限次数、不限套餐、只判新 IP）。先迁移，再发布 API（Worker 不受影响），最后重新生成前端类型并发布前端；未迁移时注册忽略邀请码照常成功，`/referrals/*` 返回 503。「新 IP」依赖网关把真实客户端 IP 传到 API。2026-12-14 源码、定向单测与一次性隔离库（001–082、重放、回滚、未迁移行为、再执行）验证完成；未在 `jogeoai` 或任何业务库执行 082，未重建，前端只有夹具走查。见 README「邀请注册奖励」。
- 每日监控轮次改 12:01（主计划与 App 计划同时开始、合并判断积分、App 常规时隙整轮预留）依赖 080（应用账号、utf8mb4；Trellis `12-14-monitoring-round-1201`）。先迁移，再**同时**发布 API / Worker，最后发布前端。2026-12-14 源码、定向测试与隔离库验证完成；本机 `jogeoai` 已于 10:29 备份后执行 080，API / Worker 同时重建（同批带上了 079 的未发布代码，开关默认关闭、079 未执行）；真实 12:01 轮次未验证，前端未发布。见 README「每日监控轮次改 12:01」。
- （已被下一条「单轮三档」取代：本机 2026-12-16 15:56 已回滚旧版 087 并执行新版 087 / 088；本条只作历史）监控轮次时刻可配置（主轮默认 12:01、凌晨轮默认 00:05、App 晚间轮默认 21:11，后台系统设置修改，保存时对齐四类系统计划与 App 在途截止；租户 PATCH 系统计划时刻返回 400 `SYSTEM_SCHEDULE_TIME_LOCKED`）依赖 087（应用账号、utf8mb4；Trellis `12-16-monitoring-round-time-api`，父任务 `12-16-monitoring-round-time-config`）。先迁移，再**同时**发布 API / Worker，最后发布前端；未迁移时按默认时刻运行，只有后台接口返回 503。按 15 位判定 App 即时时隙随发布生效，发布前（最迟首次修改时刻前）须在目标库执行说明文档里的两条只读核对 SQL。回滚须先在后台把时刻改回 12:01 / 00:05 / 21:11，再回退代码，最后执行 087 回滚脚本（时刻不是默认值时脚本拒绝）。2026-12-16 已验证：构建；隔离库上 087 执行 / 重放 / 回滚 / 再执行与定向测试（`MonitoringRoundSettingsSqlTests` 8 项等）。本机 `jogeoai` 已于 2026-12-16 11:43 备份后执行 087，API / Worker 同时重建（回滚镜像 `pre-087-20261216`，同批带上 086 后端、同设备 5 分钟重领与 12-16 09:06 内容改动；086 未执行）；12:01 轮次在新代码上执行；真实接口、409 / 400、`/admin/system-settings` 页面与主轮 12:01→12:31→12:01 往返（7 个计划、87 个任务截止、两条审计）已核对，数据已恢复。前端（`12-16-monitoring-round-time-frontend`）源码完成。未验证：非默认时刻下的真实轮次、凌晨轮 / 晚间轮真实修改、租户侧时刻文案的真实页面；未发布。见 [监控轮次时刻说明](docx/monitoring-round-times.md)。
- 每日监控改为单轮、频率只留 1天1次 / 3天1次 / 1周1次（用户 2026-12-16；Trellis `12-16-monitoring-three-rounds`，目录名沿用已作废的「三轮 + 1天3次」方案）**源码完成，未发布**：去掉 1天2次、2天1次，凌晨计划与 App 晚间计划退役（不再新建 / 运行，到期即停用），087 直接修改为只留一个时刻（默认 12:01），新增 088（root）改写旧频率（1天2次 → 1天1次、2天1次 → 3天1次）并收紧 CHECK、停用两个退役计划。发布：087 → **同时**发布 API / Worker → 088 → 重新生成类型并发布前端；旧 API 运行时不能执行 088。已执行旧版三列 087 的库（本机 `jogeoai`）：旧版 087 回滚 → 同时发布新 API / Worker → 新版 087 → 088。回滚：088 回滚 → 前端 → 同时回滚 API / Worker →（需要时）087 回滚。2026-12-16 已验证：构建、定向单测、5 个隔离库上 087 / 088 执行 / 重放 / 回滚 / 再执行与定向 SQL 测试（只有已知旧失败）、独立复核；前端临时 5280 生成类型、定向 vitest 250 项、构建、夹具走查。本机 `jogeoai` 已于 2026-12-16 15:56 备份后按切换顺序执行（旧版 087 回滚 → 同时重建 5260 API / Worker，回滚镜像 `pre-088-20261216` → 新版 087 → 088），健康检查、未登录 401、OpenAPI 已核对；其他环境未执行，前端未发布。未验证：单轮代码下真实 12:01 轮次、管理员会话下真实保存与页面、生产量级 088 ALTER 耗时；需在发布说明告知 1天2次 / 2天1次 客户。见 [监控轮次时刻说明](docx/monitoring-round-times.md) 与 README 同名一节。
- App 采集终端等待模式（`tasks/wait`、`terminal/heartbeat`、能力协商）、失败细因与重试预算依赖 079（应用账号、utf8mb4；Trellis `12-12-app-collector-wait-api`）。先迁移，再**同时**发布 API / Worker，最后升级采集端；`AppChannel:CandidateWait:Enabled`、`AppChannel:RetryPolicy:Enabled` 默认关闭，API 与 Worker 配同值。2026-12-12 已验证：构建；隔离库 `jogeoai_app_channel_test_wait` 上 079 执行、重放、回滚、再执行与定向测试。未验证：本机 `jogeoai` 未执行 079，5260 未重建，真实终端、网关长轮询与生产量级探测未核对，未发布。见 [App 渠道说明](docx/app-channel.md)。
- Cloro 移动网页设备依赖 062 / 063。先执行 062，再同时发布 API/Worker、发布前端，经授权完成真实冒烟并通知积分与统计口径变化后执行 063。见[设备说明](docx/cloro-device.md)。
- 全渠道报表和只读 `audit` 可在 064 前使用。`repair`、`status`、`unrecoverable`、`publish` 依赖 064 的批次表，可用应用账号迁移，再同时发布 API 和 Worker，最后发布前端。见[全渠道统计与历史补算](docx/all-channel-analytics.md)。
- 安卓网页采集已于 2026-12-11 从代码中移除（066 / 067 / 070 / 071 / 074 的表与历史数据保留，不回滚；本地同日完成的 074 绑定简化代码随之删除）；发布前必须先用旧版 Worker 排空在途安卓任务，再**同时**发布 API / Worker，最后发布前端。前端 `Jogeoai.web` 已在源码中同步（「网页采集记录」列表与详情页一并删除），只在夹具上走查过；本机 2026-12-12 已核对无在途安卓任务并同时重建 API / Worker（健康检查、OpenAPI 272 个路径、已下线接口 404、未登录 401、日志无错误），管理员会话下的页面与采集参数保存、真实终端未在新版上核对；其他环境未发布。见 README「安卓网页采集下线」与[下线 PRD](docx/remove-android-web-collection-prd.md)。
- 前端去除网页采集并精简筛选项（Trellis `12-12-frontend-remove-web-collection-filter-slim`）只改 `Jogeoai.web`，后端零改动：报表固定 `collectionScope=all`、不发 `device`，模型按「国内大模型 / 国外大模型」筛选，监控配置忽略安卓行。2026-12-12 源码已完成，构建、定向测试、夹具走查与本机真实 API 只读核对（概览、回答记录、监控配置）通过，未发布；本机 `cloro_android` 当时仍开启。发布前必须先在旧版前端关闭「Cloro 手机 App（安卓）」并核对目录不返回安卓行（影响线上采集，需再次确认），之后只发前端。见[源需求](docx/frontend-remove-web-collection-filter-slim-prd.md)。
- 采集参数（心跳间隔，设备管理页「采集参数」）依赖 068（应用账号、utf8mb4）。先迁移，再**同时**发布 API / Worker，然后发布前端，最后升级采集端；未迁移时按默认 60 / 120 秒运行，只有管理接口返回 503。网页探测间隔只为兼容保留，保存时可省略。真实终端未验证。见 [App 渠道说明](docx/app-channel.md)。
- 后台审计日志依赖 072（应用账号、utf8mb4）。先迁移，再发布 API；Worker 随下次发布带上依赖注册。未迁移时写操作照常并记警告，查询接口返回 503。本机 2026-12-10 已迁移并重建 API，卡密两条真实留痕已核对，其余 5 个动作只有隔离库测试。见 [后台审计日志说明](docx/admin-audit-log.md)。
- 后台系统告警（`/admin/alerts`；Trellis `12-24-admin-system-alerts`）依赖 095（应用账号、utf8mb4，前置 072，不依赖 093 / 094）。先迁移，再发布 API / Worker（先后不限），最后发布前端；当前源码含未发布的国内平台主备渠道，须按它的顺序发布。记录接口 5xx、报表 GET 的 400 与回答分析第 5 次失败，判定只在 `SystemAlertRules`；用户端不再显示上一周期加载失败与分析失败提示。2026-12-24 已验证：构建、隔离库 `jogeoai_system_alert_test` 上 095 执行 / 重放 / 回滚 / 再执行与定向测试、临时 API 与 Worker 连隔离库走通全链路。未验证：本机 `jogeoai` 未执行 095，5260 未重建，未发布。见 [后台系统告警说明](docx/admin-system-alerts.md)。
- 后台用户管理依赖 073（应用账号、utf8mb4）。先迁移，配置 `Auth__PasswordReset__SiteUrl`（无默认值，未配置时重置接口返回 503），再发布 API；Worker 不受影响。未迁移时只有两个重置接口返回 503。本机 2026-12-11 已迁移并重建 API，只核对了只读接口；写操作只有隔离库测试；前端 `/admin/users`、`/reset-password` 已实现；2026-12-11 在用户指定账号上真实跑通一次重置邮件到改密（未用新密码重新登录，也没有触发会话吊销），其余写操作只有夹具与隔离库测试。见 [后台用户管理说明](docx/admin-user-management.md)。
- 后台租户与品牌目录管理（租户列表与详情、冻结 / 恢复、成员调整、全局品牌目录）没有迁移，审计依赖 072。API / Worker 必须**同时**发布，两者都发布完成之前不要冻结任何租户（旧 Worker 会把冻结租户的到期计划永久停用）；回退代码前先把冻结的租户全部恢复。本机 2026-12-11 已同时重建 API / Worker，核对了健康检查、OpenAPI、未登录 401、管理员会话下的三个只读接口（6 个租户、9 个品牌），并经用户同意在一个真实团队上做过一次冻结再恢复（写入被拒、读取照常、横幅、审计、状态还原）；成员调整和冻结期间的时隙跳过只有隔离库测试；前端 `/admin/tenants`、`/admin/sites` 与租户侧冻结横幅已实现，成员操作未连真实后端。频率低于每天的 App 目标，到期时隙在冻结期被跳过的，恢复后最多采集一次当前周期（2026-12-11 确认的口径）。见 [后台租户与品牌目录说明](docx/admin-tenant-directory.md)。
- 后台任务监控（全平台任务大盘、轮次、计划时隙、逾期计划 4 个只读接口，前端 `/admin/monitoring`）没有迁移。先发布 API，再发布前端，Worker 不需要发布。执行计划核对按用户 2026-12-12 的决定延后到发布前，超阈值再补索引迁移。前端类型已于 2026-12-12 按本机 5260 的 OpenAPI 重新生成（`src/api/adminMonitoring.types.ts` 的响应类型改为生成类型的别名）。「正常跳过」名单唯一出处是 `AdminMonitoringRules.NormalSkipCodes`，新增跳过原因码按 `.trellis/spec/backend/admin-monitoring.md` 同步判定。2026-12-12 已验证：构建；隔离库 `jogeoai_admin_monitoring_test` 定向测试 196 项全部通过；前端 vitest 与构建；夹具走查。本机 5260 于 2026-12-12 15:37:40 重建后，管理员会话下概览、轮次、时隙接口 200，概览数字（不含系统租户）与品牌目录逐项相等，「任务大盘」页签正常渲染。未验证：未登录 401 / 非管理员 403 的真实请求，轮次与时隙页签的渲染，执行计划与生产量级性能，未发布。见 [后台任务监控说明](docx/admin-monitoring-overview.md)。
- 公开行业品牌榜（免登录 `/rankings`、后台「榜单管理」）依赖 076（应用账号、utf8mb4；Trellis `12-12-public-geo-brand-ranking`）。先迁移，再**同时**发布 API / Worker（Worker 设 `PublicRanking__Worker__Enabled=true`），网关转发 `/rankings`，配置 `PublicRanking__ContactEmail`（为空时不能发布），最后发布前端。榜单只用内部系统租户 `e01a0760-…-000000000076` 的数据，不读客户租户；每期须管理员确认后发布。2026-12-12 已验证：隔离库定向测试 161 项、博客输出逐字节不变、前端 vitest 与构建；本机（用户逐项同意）`jogeoai` 已执行 076（同批 077），API / Worker 已同时重建，录入审定内容后真实采集一期（5 个平台 250 条；豆包因方舟账号欠费未采到）、抽查、发布、下线、重新发布均通过。本机「国内 API 提问」渠道开关仍关闭，榜单已于 2026-12-12 暂停（已发布的一期仍可见），重新开放渠道后在后台启用即恢复每周采集。未验证：其他环境部署、真实网关、限流压测；页面文案待法务审阅。见 [公开行业品牌榜说明](docx/public-geo-brand-ranking.md)。
- 系统管理员跨租户只读视角（`POST /api/v1/admin/view-sessions` 创建 / 续期 60 分钟视图会话，之后租户侧放行 GET 带 `X-Admin-View-Tenant-Id`，按 viewer 口径只读）依赖 077（应用账号、utf8mb4；Trellis `12-12-admin-view-backend`）。先迁移，再发布 API，Worker 不受影响；发布前核对网关透传该请求头，再重新生成前端类型并发布前端。未迁移时两个视图会话接口和到达读库一步的带头请求返回 503 `ADMIN_VIEW_SCHEMA_NOT_MIGRATED`，不带该请求头的请求不受影响。新增租户侧 GET 默认在只读视角下不可读；放行要同时改 `[AdminViewReadable]`、`AdminViewEndpointTests` 清单和 `.trellis/spec/backend/authorization.md` 第 15 节；读成员关系或角色只经 `TenantContextResolver`。2026-12-12 已验证：构建；隔离库 `jogeoai_admin_view_test` 上 077 执行、重放、回滚、再执行；合并定向测试 742 项通过（1 项与本任务无关的已知失败、2 项缺公开榜单连接跳过）；独立安全检查。本机 `jogeoai` 已于 2026-12-12 执行 077（公开品牌榜会话经用户同意，应用账号、utf8mb4），15:37:40 同时重建 API / Worker；经用户同意在 ulinktek 上真实走查：进入、11 个页面 65 个请求全部 200 且只带只读头、清单外读取 403、本机 3001 → 5260 代理透传请求头、退出后两条审计、走查前后业务数据不变。未验证：真实后端上带只读头的写请求（只有隔离库与进程内测试），逐个放行接口的 200，未登录 401、续期与到期的真实表现，服务器网关透传，未发布。前端（Trellis `12-12-admin-view-frontend`）2026-12-12 源码完成：租户详情与品牌目录的「只读查看」入口、只存在 sessionStorage 的独立标签页、只读横幅、续期 / 退出、审计标签；提问页的可写判断同时收紧，对真实 viewer 成员立即生效（7 类写入口不可用，监控状态只用 GET 读取）。前端有定向测试 353 条、构建、内存夹具走查（20 项通过）和上述一次真实后端走查；普通浏览器的多标签页未走查；接口类型已于 2026-12-12 按本机 5260 的 OpenAPI 重新生成。见 [跨租户只读视角说明](docx/admin-cross-tenant-view.md)。
- 信源管理（`/sources`：信源清单 + 自有域名；`/content` 只列平台生成文章；Trellis `12-18-source-management`，子任务 `-api` / `-frontend`）依赖 089（应用账号、utf8mb4）。先迁移，再**同时**发布 API / Worker（Worker 扩大了导入信源的标题读取），最后重新生成前端类型并发布前端。口径（用户 2026-12-18）：自有域名就是品牌主域名 + 附加域名（增删触发全站重算并重算 `ownership_match`，自动发现照常开启追踪计费）；平台生成文章的发布链接两边都显示；导入每次 ≤ 200 行，填写发布日期时从 max(发布日期, 导入前 30 天) 起统计，不补收追踪费。2026-12-18 已验证：构建、隔离库 `jogeoai_content_test_src1218` 上 089 执行 / 重放 / 回滚 / 再执行与定向测试、临时 5280（连隔离库）OpenAPI 中文摘要、前端定向 vitest 与构建、夹具走查。本机 `jogeoai` 已于 2026-12-18 18:34 备份后执行 089，API / Worker 同时重建（回滚镜像 `pre-089-20261218`，同批带上 12-17 全局补采未发布代码），在用户 owner 会话下只读核对了真实接口与页面。未验证：真实写操作（导入确认、增删域名后的重算与自动发现计费、备注、移除）、viewer 真实会话、`GET /sources` 执行计划；前端未发布。见 [内容管理说明](docx/content-management.md)「信源管理」。
- 网页节点接入 API（网页采集重做 T4；Trellis `12-20-web-node-api`；需求在采集端 `docs/12-19-web-camoufox-cn/prd.md`）依赖 090（应用账号、utf8mb4）。网页节点复用 App 节点协议：绑定带 `channel=web`，系统管理员用 `POST /api/v1/visibility-runs`（platforms 形态）加 `requiredWebExecutor: "web_node"` 发起测试运行，不计费；旧桌面网页链路不碰 web_node 任务；网页任务发后失败不再排队（防重复发题）。发布：090 → **同时**发布 API / Worker → 后台发激活码、设备上限 ≥ 账号数 → 采集端 `collector:web:activate` / `serve`。2026-12-20 已验证：构建、隔离库 `jogeoai_app_channel_test_web1220b` 上 090 执行 / 重放 / 回滚 / 再执行与定向测试；本机 `jogeoai` 22:11 备份后执行 090、同时重建 API / Worker（回滚镜像 `pre-090-20261220`），端到端第二次运行 ulinktek 1 题 × DeepSeek / 元宝 / 千问 全部入库（第一次运行暴露两个缺陷、元宝重复发题一次，已修复后重建）。未验证：长截图、断网与重启恢复、同平台多账号并发派单、深度思考模式；未发布。见 [本机状态核对](docx/local-state-verification.md) 2026-12-20 一节。
- 国内模型监控配置增加网页端采集（网页采集重做 T5；Trellis `12-21-web-channel-monitoring`，子任务 `-api` / `-frontend`）依赖 091（应用账号、utf8mb4，前置 060 / 062 / 088 / 090）。国内卡片加「网页端」行、新增文心卡片（provider `web_collector`，网页节点采集，只有快速，基础 10 积分/次，全部租户），进入每日监控（网页计划 `…:web:v1`）与两种补采；全局开关「网页采集」（`web`）默认关；系统基线与团队默认含网页端，091 给已保存团队默认补网页端单元格、不改品牌目标；网页时隙展开时整批预留、余额让位于主计划与 App；可能已发出的网页任务从不原地重派；一并修复 090 后网页绑定被算进 App 产能 / 候选 / 派单 / 告警。发布：091 → **同时**发布 API / Worker（开关为关）→ 重新生成前端类型并发布前端 → 账号与产能就绪后后台打开开关。回滚：关开关 → 回退前端 → 091 pre_rollback → 同时回退 API / Worker → **再执行一次 pre_rollback** →（需要时）091 回滚。2026-12-21 已验证：构建、隔离库定向测试（合并 926 项，10 项已知旧失败）、前端定向 vitest 441 项与构建；本机 `jogeoai` 14:01 备份后执行 091、同时重建 API / Worker（回滚镜像 `pre-091-20261221`），3029 真实页面打开开关、两个品牌勾网页端，即时时隙 15 条网页任务经网页节点全部采集入库、结算 150 积分、无重复发题；16:4x 按 PR #2（含远端 590aa83）同步后再次同时重建 5260 并关闭「网页采集」，两个品牌的网页端配置保留。未验证：真实 12:01 轮次、真实补采与截止扫尾、无绑定的 4 个平台、前端夹具全量走查、生产量级执行计划、同平台多账号并发；未发布。见 README「国内模型监控配置增加网页端采集」。
- 国内平台主备渠道（客户只选平台，系统按主备渠道采集；Trellis `12-23-domestic-channel-unify`，子任务 `-api` / `-frontend`）依赖 075、079、093、094（应用账号、utf8mb4；093 另查 052 / 060 / 062 / 088 / 090 / 091）。发布后取代本节其他条目里国内渠道的配置、调度、积分、补采与报表口径：每个平台每周期只采一份，采到才扣一次 10 积分。
  - 前提：API 与 Worker 的 `AppChannel:OpenToAllTenants=true`，文心等网页账号备好，避开每日监控时刻前后 30 分钟。
  - 发布：备份 → 075 / 079（缺时）→ 093（旧版可继续运行）→ 只读清单 `scripts/domestic-platform-conversion-preview.sql` 逐项经用户确认 → 停旧 API，旧 Worker 清空待处理时隙后停 Worker → 094 → **同时**启动新 API / Worker → 重新生成类型并发布前端 → 核对无重复任务后立即打开「网页采集」。094 执行期间不能有任何版本的 API / Worker 运行。MCP 字段有删改，须提前告知外部使用者。
  - 回滚：先关闭免费体检入口并等报告邮件发完（没有执行 096 时跳过），停新 API，新 Worker 清空待处理时隙后停 Worker → 094 回滚 → **同时**启动回滚镜像 → 回退前端；093 可保留。不能直接用旧镜像（会重复采集、重复扣费），回滚镜像 = 旧版 + 跨渠道覆盖补丁，源码在本机 `.local/channel-unify/rollback-src/`，镜像未构建。
  - 2026-12-24 已验证：测试工程构建 0 错误；隔离库定向 SQL 测试 292 项，290 项通过，2 项失败在本任务之前已有记录（其中 1 项的测试清理已修复）；复核修复后重跑相关 SQL 测试 222 项，221 项通过；不连库测试 328 项通过；隔离库「094 → 采集一轮 → 094 回滚 → 旧版加补丁继续采集 → 再次 094」演练通过（采集端模拟，未启动 API / Worker 进程）；另在专用隔离库上启动 API / Worker，采集端新旧版本 43 个联调场景与客户、后台页面走查通过（平台与设备为模拟）。
  - 未验证：任何运行库上的 093 / 094、真实 12:01 轮次与转备用、真实设备与网页账号的引用读取、生产量级执行计划与迁移耗时。「Cloro 手机 App（安卓）」关闭时改 Google AI Overview / AI Mode 的频率，会一并改写已启用但隐藏的安卓行（隔离库已测）。
  - 本机 `jogeoai` 未执行 075 / 079 / 093 / 094，5260 未重建，前端已于 2026-12-24 合入 `Jogeoai.web` 的 `main`（`2f9f34d`），须配合新后端使用；前后端均未发布。见 [国内平台主备渠道](docx/platform-collection-routes.md)。
- 网页号池（账号不限量、同题优先换账号、失败换号；Trellis `12-29-web-account-pool-rotation`）没有迁移。先**同时**发布 API / Worker，再重新生成类型并发布前端；采集端不用升级。口径（用户 2026-12-29，2026-12-30 修订）：网页账号不占终端模拟器配额（每台终端 1000 个只是防滥用保护）；同一条提问优先派给 3 个自然日内没问过它的账号，按题目文字判断，跨品牌也算；没有别的在线账号可换、或任务已生成 30 分钟时，原账号隔 5 分钟可再问，不得改回硬性限制（文心没有备用，会一直排队到截止）；失败换号，每题最多问 3 次，之后转 App 备用，没有备用则记未采集。2026-12-30 修订已过构建、隔离库定向测试与查询性能核对，修订版未发布。取代「可能已发出的网页任务从不重派」。2026-12-29 已验证：构建、隔离库 `jogeoai_app_channel_test_rot1229*` / `_rot092` 定向测试与查询性能（50 组号规模）、独立复核并修正；前端在 `Jogeoai.web` 分支 `feat/web-account-pool`（`9d260d4`，已推送，未合入 `main`；工作目录 `.local/web-pool/web`），定向 vitest 73 项、构建与夹具走查通过。未验证：真实网页节点、1000 个账号规模、本机 5260 未重建，未发布。见 README「网页号池」与[国内平台主备渠道](docx/platform-collection-routes.md)。
- 文章按类型生成（榜单型 / 对比型 / 科普选购型；Trellis `12-22-article-typed-generation`，一期后端 `-p1-api`）依赖 092（应用账号、utf8mb4，前置 014 / 040）。先迁移，再**同时**发布 API / Worker（旧 Worker 会把新策略键的任务判失败），最后重新生成前端类型并发布前端；未迁移时生成照常，只是版本 `sources` 为空。口径（用户 2026-12-23 定稿，v11，取代 v4–v10）：写作要求只有 3 个 skill 的原文（`src/Jogeoai.Infrastructure/ArticleSkills/`，逐字嵌入）；不要再加其他写作规则、事实核查或框架核查；唯一例外是 2026-12-24 用户要求正文不出现引用编号、来源段落和网页链接（v12，来源仍存在 `sources`，本机 12-24 16:17 已重建并真实生成一篇确认，其他环境未发布）；提问只用来识别关键词，不必变成标题；只参考读得到的文章，读不到的立即跳过并从来源里删除；思考保持开启，单次写作最多 6 分钟（模型超时设置 360 秒），整篇含重试最多 480 秒，超时退回积分。旧向导与旧四种策略的提示词逐字不变，100 积分。2026-12-23 已验证：构建 0 错误；定向测试 1160 项通过、5 项跳过；隔离库 `jogeoai_content_test_typed1222` 上 `ArticleStudioSubmitSqlTests` 4 项通过；独立复核确认的 6 个问题已修复（之后已真实生成一篇确认）；v4–v9 的参数卡与事实核查代码已于 2026-12-23 经用户同意删除，备份在本机 `.local/typed-legacy-check-20261223/`。本机 `jogeoai` 已于 2026-12-22 09:56 备份后执行 092，2026-12-23 10:13 同时重建 5260 的 API / Worker 为 v11（退回 v10 的镜像 `pre-typedv11-20261223`），用 `gpt-6.3-astra` 真实生成三种类型各一篇，每篇 159–172 秒（见 `.trellis/tasks/12-22-article-typed-generation-p1-api/research/real-generation-v11-skill-only-20261223.md`）。前端的类型选择与「发布前核对」已于 2026-12-23 完成源码、定向测试、夹具走查和本机真实页面走查，并从页面真实提交生成一篇，见 `.trellis/tasks/archive/2026-12/12-22-article-typed-generation-p1-frontend/prd.md`，未发布。见 [内容管理说明](docx/content-management.md)「按文章类型生成」。
- App 回答长截图存证（Trellis `12-16-app-screenshot-api`，父任务 `12-16-app-answer-long-screenshot`）依赖 086（应用账号、utf8mb4）。先迁移，再发布 API（Worker 不需要），核对网关对 `PUT /internal/collector/app/results/{taskId}/screenshot` 的请求体上限 ≥ 21 MiB，再升级采集端，最后重新生成前端类型并发布前端。状态不落库（声明哈希 + 存证行推导 none / pending / stored）；未迁移时上传与读图 503、详情 `screenshot` 为 null。2026-12-16 只验证了构建、不连库的定向测试和隔离库 `jogeoai_app_channel_test_shot` 上的 086 执行 / 重放 / 回滚 / 再执行与 SQL 测试；本机 `jogeoai` 未执行 086，5260 未重建，没有真实设备上传，未发布。前端（`12-16-app-screenshot-frontend`）源码、定向 vitest、构建与夹具走查完成，未连真实后端、未发布；采集端（`12-16-app-screenshot-collector`）已有拼接、遮挡与独立补传源码，默认关闭，合成测试通过，未做真实平台配置和终端联调。见 [App 渠道说明](docx/app-channel.md)「长截图存证」。
- 下一步按各模块待验收项补 API + MySQL + Worker 端到端证据；已有真实轮次、隔离 SQL、性能和完整 PRD 验收分别记录。
- 收尾时同步现状文档；清理数据卷或会话残留前列明对象并取得确认。

<!-- aoci:begin -->
## AOCI 仓库认知

AOCI 为本仓库维护一个稳定、可版本化、可增量更新的仓库级认知层，供模型跨任务复用对系统的理解。

`aoci.txt` 是面向模型的结构化认知索引。它以每个受管理文件、数据库表或其他受管理对象一条独立 Entry 的方式，用符号标签与 F/R/A/S 语义表达对象的核心职责、重要关系、对外契约，以及理解或修改系统时必须知道的非显然约束和设计决策。

Header、目录段和全部 Entry 共同组成完整仓库索引，可以覆盖前端、后端、配置、数据库结构及其他受管理内容。受管理内容发生变化时，通常只需维护受影响的认知条目，不需要重新生成整个索引。

AOCI 提供系统架构、对象职责、重要关系、对外契约和关键约束的高密度视图。

### 工作原理

AOCI 采用“模型生成、模型读取”的认知闭环。

Header、Entry 和 Curation 语义的创作只按当前机器签发的 Plan 与实时 Guide 执行；由 Host 模型基于当前绑定证据独立完成。

Entry 的语义必须来自模型对真实证据的理解。不得仅依据路径、文件名、扩展名、AST、符号列表、依赖扫描、正则、固定模板或规则引擎推导、预填、拼接或改写索引语义。

对 Fresh Bootstrap，只按当前机器签发的 Plan 和实时 Guide 执行。当它们要求创作时，Host 模型创作 Root、Meta、Tag 和 F/R/A/S，提供 authoring-run 声明，并把它绑定到 Plan、Evidence 与完整 Candidate。不得要求 AOCI 填写 `origin=host_model`、制造 Receipt 或把程序生成的 Framework 当作语义。本文件不自行重建 Onboarding 流程。内部批次不是用户决策；只有遇到既有批准边界或真实的安全、漂移、CAS、Recovery 条件才停止。

### 最小使用入口

- `aoci_rules`：取得当前AOCI版本的会话运行合同。
- `aoci_overview`：建立或恢复本仓库的完整认知。
- `aoci_maintain`：受管理对象达到最终稳定状态后检查认知是否需要维护。
- `aoci_update_entry`：提交与当前证据和源码摘要绑定的完整语义更新批次。
- `aoci_report`：仅当当前布局和工具状态支持时，在证据不足、无法可靠生成语义时登记待办，不猜写。

其他MCP工具、CLI命令、参数和专项流程，以当前工具说明、Guide和 `--help` 返回内容为准，不在本文件中重复完整手册。

本区块只规定仓库接入、认知使用和收尾原则。`aoci_rules` 承载当前会话合同，Guide实时输出承载当前Plan的执行顺序与停点，工具Schema、Spec和Validator承载机器结构与判据；Prompt、Description、README和静态文档不能覆盖这些机器事实。

### 建立、生成和恢复认知

1. 每个新的 Agent Run 开始时，应先判断：

   - 本仓库是否已经存在可用的完整AOCI索引；
   - 当前上下文中是否已有与本仓库根、当前索引版本和当前AOCI服务相匹配，并且模型仍可可靠使用的完整仓库认知。

2. 仓库已经存在可用的完整索引，但当前Run没有可靠完整认知时，先调用 `aoci_rules`，再调用 `aoci_overview`。

   完整认知仍可靠时直接复用。局部不确定本身不要求机械重读系统全貌。可靠认知建立后，默认以它作为仓库级系统上下文，只读取当前任务直接需要的源码、测试、配置与契约，只有某个缺失的具体事实可能改变回答或验证结论时才扩大证据范围；AOCI不能替代修改对象与验证行为所需的直接源码证据。

   本Run从已知Host上下文压缩恢复时（包括宿主注入的压缩摘要），必须把此前模型认知视为不可靠。压缩handoff不得保留或摘要正式Whole-Index，也不得保留或摘要任何Overview Header、Entry、Chunk、Challenge或Attestation正文；只能保留安全续接所需的receipt身份、未完成write或Recovery状态，以及立即重载指令。复制进handoff的Whole-Index语义或receipt不能证明恢复后模型的当前认知可靠。若当前上下文已无法可靠保留运行合同，先调用 `aoci_rules`。继续业务任务前，使用 `refresh_reasons=["context_compaction"]` 和新的 `refresh_event_id` 调用普通完整Whole-Index `aoci_overview`（不设置 `check_only` 或设为false）；不得使用 `check_only` 或认知probe。原样跟随每个 `next_cursor` 直到 `completed=true`，确认交付，并且只基于新交付正文提交一次Attestation。完成这次新的完整传输后，即使Attestation为partial或fail也消费该generation，并按既有合同继续source-bound任务，不再自动调用第二次Overview。若该请求返回 `delivery_mode=capacity_stop`，说明Whole-Index装不进本Host的上下文：不得重试或调小 `chunk_tokens`；该停止消费本generation，任务按source-bound继续，且不作无保留的完整系统认知声明。

   AOCI可以针对 `context_compaction`、项目 `cognition_refresh_threshold` 下的机器 `semantic_threshold` 或主要 `phase_transition` 提供checkpoint与认知状态事实。只需要这些紧凑事实时使用 `check_only=true`；这些事实只向Agent提供建议，不替模型决定是否需要系统全貌。

   Agent显式调用普通 `aoci_overview`（未设置 `check_only` 或为false）时，只要能形成一致的CognitionSet，AOCI必须完整交付请求scope。不得因为已有receipt、阈值未达到或没有待处理刷新原因而抑制正文；唯一例外是待处理压缩刷新的上述容量停止。正式认知Dirty或Stale时仍交付正文，但必须标记不可靠。存在未决恢复或无法形成一致snapshot时失败关闭，不返回混合正文。

   普通Overview返回 `continuation_required=true` 时，必须原样提交 `next_cursor` 并自动继续到 `completed=true`。不得询问用户、开始业务任务或给出阶段性系统结论。每块单独一次工具调用；不得在一个脚本里连取多块或合并其输出。缺块、重复、乱序、cursor失败、Index变化或`chunk_tokens`变化时停止本次认知链。Attestation完成前不得用Memory、源码、Spec、`aoci.txt`、历史会话、scope、search或Entry读取修补或补充Whole-Index认知。Challenge ordinal是正式Entry序列中的1-based位置；Header内容、注释、空行、Section/Overview/Chunk Marker、Receipt与Metadata均不计数，Chunk Receipt ordinal使用同一序列。Attestation必须原样回绑本次Challenge发布的当前`index_sha256`、`entry_sequence_sha256`与`entry_count`；旧Index、旧Entry序列、旧数量或旧Attestation均无效。完整链结束后只正式提交一次既有模型认知Attestation；同一响应只允许一次不改变语义答案的JSON Schema或字段格式修正。未达通过（全对的序号不足80%，或对象身份错超过一题）即记为不确定回执，不得语义重试或旁路补答。首次认知失败时还不得执行Root/Meta、Migration、全局布局或其他未重新绑定的系统级决策。上下文压缩刷新若传输完整、认知身份不变、治理对齐且没有Recovery或第三方冲突，即使Attestation为partial或fail也消耗该refresh generation，并继续原任务，不再自动重读Overview。`system_mastery_percent`只自评系统框架——架构、职责、强关系、稳定外部契约以及高熵安全和维护约束——不表示完整实现或运行实况知识；机器索引覆盖率必须分开。默认只向用户输出由本次真实覆盖率、Challenge、块数、Token和掌握度生成的规定成功或失败一句话。Host截断某一块时，用同一cursor重取一次并核对 `chunk_sha256`，服务端返回完全相同的字节。仍被截断才停止，提示用户把 `overview_delivery.chunk_tokens` 设置为更小的合法值后重新开始，不得自动修改。

   加法认知等级必须与严格证明字段分开解释。`delivery_verified`表示已加载Index且Host交付已确认，但完整认知验证仍未完成；应表达为“已加载且交付已验证”，不得描述为“没有认知”或“没有理解系统”。`cognition_verified`要求Attestation通过（Challenge至少80%的ordinal完全正确且对象身份至多失手一处），`cognition_governed`还要求治理对齐。通用完整读取失败句只用于真实交付故障。

   当Overview响应包含可选`cognition-state/v2`投影时，必须分别解释各维度。其Level止于`model_cognition_usable`；`strict_attestation_verified`、`governance_aligned`与`current_system_cognition_reliable`都是独立状态，绝不参与该Level。ordinal、对象身份、Tag或核心F不匹配可以导致严格Attestation失败，而模型认知仍然可用；不得仅凭这种不匹配就宣称模型没有理解系统。只有`current_system_cognition_reliable=true`允许无保留地声称当前完整系统认知可靠。投影缺失时继续使用上述Legacy解释。

   普通的只读审计、分析、检查、不修改代码或不提交、不push，不自动等于严格零写入，也不改变上述认知有效性判断。Codex Memory和历史Skill只能辅助恢复经验、用户偏好与调查方向，不能替代与当前仓库根、索引摘要、AOCI服务身份和认知范围匹配的当前认知收据；项目AGENTS和当前AOCI身份在AOCI状态上优先于历史Memory。

   只有用户明确禁止Ledger、元数据、`.aoci`运行资产及任何文件写入时，才按严格零写入处理。若必要的认知建立与该边界冲突，必须报告冲突并请求用户裁决或建议使用隔离副本，不得静默以Memory替代当前仓库认知。

3. 仓库没有可用的完整索引，或当前只有最小骨架、Header不完整、Entries未完成、必要Curation尚未裁决时，如果需要建立正式完整AOCI索引，先取得 `aoci_rules`，然后进入当前AOCI Guide。由Guide依据仓库真实状态决定下一阶段并完成必要安全步骤。

   `aoci_maintain` 不替代索引建立流程。

   不在本文件中自行重建或硬编码完整索引生成状态机。

4. 在长程任务中，模型负责保留当前认知收据并正确使用刷新门禁：

   - Host报告上下文压缩或模型已知系统全貌丢失时，执行上述强制 `context_compaction` 重载规则；AOCI不能自行推断Host事件；
   - 进入真正的主要阶段时声明 `phase_transition`，不得把函数、测试运行或小步骤当作阶段；
   - 在有用的稳定检查点通过 `check_only=true` 取得机器语义计数；
   - 除已知压缩的强制重载外，由Agent判断当前任务是否需要再次显式获取指定scope或完整Overview；
   - 在维护和对齐完成前，保留AOCI报告的Dirty或Stale可靠性状态。

### 任务收尾与认知维护

5. 纯只读问答、分析、版本核验，或没有产生受AOCI管理对象变化的任务，不需要调用维护工具。当前AOCI版本是任意`aoci_overview` check_only或`aoci_maintain`响应里的`cognition_receipt.mcp_service_version`；二进制路径是项目`.mcp.json`里的`command`，CLI不必在PATH上。

6. 发生受AOCI管理对象变化时，待其达到本次任务的最终稳定状态后，只调用一次 `aoci_maintain`。不要在每次中间修改后逐文件维护。

7. 若维护结果返回真实语义候选，Host 模型必须基于每个候选绑定的对象和必要证据，独立创作完整标签与F/R/A/S更新。通过 `aoci_update_entry` 一次提交当前机器签发批次的完整候选集合，同时原样保留每项路径与对应domain批次身份；`source_sha256` 与 `candidate_id` 可以省略，由服务端按签发的批次取得。`max_entries`只限制单次请求和原子事务，不限制logical plan、Whole-Index或Managed Scope。`remaining`非零时，在当前批次成功Apply后重新调用Maintain并从新preimage继续；绝不能为满足transport上限缩减Index覆盖或自行截取返回批次。

   没有足够证据且当前布局支持 `aoci_report` 时，使用它而不猜测、套用模板或为消除待办而生成缺乏证据的认知。

8. 必须遵守工具返回的结构化状态和安全边界：

   - `repair_required`：只修复明确命中的候选，再重新提交当前机器签发的完整批次；
   - `stopped`：结束当前写入尝试并检查 `failed_step`、错误、正式写入证据与Recovery。auto模式下，已证明零写入则记录closure并重新Plan；完整Intent和可证明postimage则Resume；策略要求Rollback且preimage可证明则精确恢复后重新Plan。只有证据不足、第三方正式字节冲突、需要审批或外部动作，或命中其他真实安全边界时，才停止整个用户任务；
   - 冲突、审批、人工裁决、权限和安全信号不得忽略；
   - 已经对齐后不得重复维护或重复写入；`refresh_ready_for_overview` 是checkpoint事实，由Agent决定是否为下一阶段请求普通完整Overview。

   维护完成后如果又修改了任何受管理对象，之前的维护结果失效，应在新的最终稳定状态重新完成收尾。

9. 用户只限制业务文件范围，但没有明确禁止仓库托管资产时，AOCI托管资产可以在收尾阶段为保持认知一致而更新，并应在审计和提交中与业务文件区分。

   用户明确禁止修改 `aoci.txt`、`.aoci`、元数据或任何额外文件时，以用户限制为准，不得写入，并如实报告剩余不一致。

### 专项流程

初始化、完整索引生成、Header生成、Entries生成、数据库结构索引、Curation、人工评审和故障恢复，只按当前AOCI Guide或工具在对应阶段返回的指令、命令和安全停点执行。

不预加载、不猜测，也不自行重建这些专项流程。平台调用方式、请求格式、批次上限、审批规则、索引格式细节和恢复步骤由对应Guide、工具说明、模型Prompt和CLI帮助按需提供。
<!-- aoci:end -->
