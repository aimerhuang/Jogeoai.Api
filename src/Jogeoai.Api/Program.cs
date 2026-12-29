using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
var database = new MySqlDatabase(builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Default. Run ./scripts/setup-local.sh first."));
builder.Services.AddSingleton(database);
builder.Services.AddSingleton<IVisibilityCollectorStore, DomesticCollectorStore>();
// 采集器账号池（迁移 035）；缺表时运维接口返回 503，Collector 领取 / 结果接口返回 500，发布顺序为先迁移再发 API。
builder.Services.AddSingleton<ICollectorSessionPoolStore, CollectorSessionPoolStore>();
builder.Services.AddSingleton<ICloroVisibilityStore, CloroVisibilityStore>();
builder.Services.AddSingleton<IVisibilityRunQueryStore, VisibilityRunQueryStore>();
// App 渠道的开放范围：Collector:AppTenantIds 的形态与解析同 Collector:ChinaTenantIds，但为空或缺失表示不对任何租户开放。
// AppChannel:MaxLeaseTotalSeconds：一次 App 租约从领取起最多续到多少秒（900–86400，默认 1800）；取值无效时在这里启动失败。
// AppChannel:OpenToAllTenants：App 渠道对全部租户开放（默认 false，与 Worker 必须同值；关闭时回到名单模式）；非布尔值在这里启动失败。
var appOpenToAllTenants = AppChannelOptions.ParseOpenToAllTenants(builder.Configuration[AppChannelOptions.OpenToAllTenantsKey]);
var appMaxLeaseTotalSeconds = AppChannelOptions.ParseMaxLeaseTotalSeconds(builder.Configuration[AppChannelOptions.MaxLeaseTotalSecondsKey]);
var appAutoApproveBindings = AppChannelOptions.ParseAutoApproveBindings(builder.Configuration[AppChannelOptions.AutoApproveBindingsKey]);
var appTerminalStaleSeconds = AppChannelOptions.ParseTerminalStaleSeconds(builder.Configuration[AppChannelOptions.TerminalStaleSecondsKey]);
// AppChannel:CandidateWait（候选等待与终端轻心跳）与 AppChannel:RetryPolicy（失败重试预算）：默认全部关闭；取值无效时在这里启动失败。
var (appCandidateWait, appRetryPolicy) = AppChannelOptions.ParseDispatchSections(
    key => builder.Configuration[$"{AppCandidateWaitOptions.SectionName}:{key}"], key => builder.Configuration[$"{AppRetryPolicyOptions.SectionName}:{key}"]);
// AppChannel:Screenshot:UploadWindowHours（长截图上传窗口，迁移 086）：结果被接受后多少小时内可上传，1–8760，默认 168；取值无效时在这里启动失败。
var appScreenshotUploadWindowHours = AppScreenshotOptions.ParseUploadWindowHours(builder.Configuration[AppScreenshotOptions.UploadWindowHoursKey]);
builder.Services.Configure<AppChannelOptions>(options =>
{
    options.AppTenantIds = builder.Configuration.GetSection(AppChannelOptions.TenantIdsKey).Get<string[]>() ?? [];
    options.OpenToAllTenants = appOpenToAllTenants;
    options.MaxLeaseTotalSeconds = appMaxLeaseTotalSeconds;
    options.AutoApproveBindings = appAutoApproveBindings;
    options.TerminalStaleSeconds = appTerminalStaleSeconds;
    options.CandidateWait = appCandidateWait;
    options.RetryPolicy = appRetryPolicy;
    options.Screenshot = new AppScreenshotOptions { UploadWindowHours = appScreenshotUploadWindowHours };
});
// 候选等待（POST internal/collector/app/tasks/wait，迁移 079 之后的等待模式）：进程内登记表同时是派单信号，结果、失败、绑定上报、
// 运营恢复与免费体检建单提交后通知探测提前一轮。探测是只在 API 注册的后台服务：没有等待者时不查库，有等待者时每实例按固定节奏一次聚合查询。
builder.Services.AddSingleton<AppCandidateWaitRegistry>();
builder.Services.AddSingleton<IAppDispatchSignal>(sp => sp.GetRequiredService<AppCandidateWaitRegistry>());
builder.Services.AddSingleton<IAppCandidateQuery, AppCandidateQuery>();
builder.Services.AddHostedService<AppCandidateProbe>();
builder.Services.AddOptions<FreeCheckOptions>().Bind(builder.Configuration.GetSection("FreeCheck"))
    .Validate(options => options.IsValid(), "FreeCheck 配额、时效或时区配置无效。")
    .Validate<IOptions<AppChannelOptions>>((options, appChannel) => !options.Enabled || appChannel.Value.IsOpen(FreeCheckDefinition.TenantId),
        "启用 FreeCheck 时必须将体检内部租户加入 Collector:AppTenantIds（或开启 AppChannel:OpenToAllTenants）。")
    .ValidateOnStart();
builder.Services.AddSingleton<IFreeCheckStore, FreeCheckStore>();
builder.Services.AddSingleton<IFreeCheckReportService, FreeCheckReportService>();
// 首页官网 AI 可读性诊断（SiteCheck:Enabled，默认关闭）：匿名。完整的诊断存成快照（迁移 097）保留 7 天，公开接口只给锁定版；未执行 097 时不保存、不锁定。读取公开网页后用模型网关（openai-compatible，没有凭据时用 openai-api）分析内容，有每日名额。
// 专用客户端：连接时再次校验公网地址；去掉自带的请求日志，访客填写的网址不进日志。
builder.Services.AddOptions<SiteCheckOptions>().Bind(builder.Configuration.GetSection("SiteCheck"))
    .Validate(options => options.IsValid(), "SiteCheck 并发、时长或缓存配置无效。").ValidateOnStart();
builder.Services.AddSingleton<ISiteCheckSnapshotStore, Jogeoai.Infrastructure.SiteReports.SiteCheckSnapshotStore>();
builder.Services.AddSingleton<Jogeoai.Infrastructure.SiteCheck.SiteCheckService>();
builder.Services.AddSingleton<ISiteCheckService>(sp => sp.GetRequiredService<Jogeoai.Infrastructure.SiteCheck.SiteCheckService>());
builder.Services.AddHttpClient(Jogeoai.Infrastructure.SiteCheck.SiteCheckService.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => Jogeoai.Infrastructure.SiteCheck.SiteCheckService.CreateHandler(sp.GetRequiredService<ArticleSourceAddressPolicy>())).RemoveAllLoggers();
// 官网诊断报告（迁移 097；未执行时接口返回 503）：领取首页报告、付费生成与付费下载，每份 50 积分。生成在本进程后台进行，与首页诊断共用并发上限，
// 不受 SiteCheck:Enabled 影响；后台服务每分钟退回中断的预占、每小时删除过期快照。PDF 渲染失败时付费下载与下载返回 503，不扣积分。
builder.Services.AddSingleton<ISiteDiagnosisRunner>(sp => sp.GetRequiredService<Jogeoai.Infrastructure.SiteCheck.SiteCheckService>());
builder.Services.AddSingleton<ISiteReportStore, Jogeoai.Infrastructure.SiteReports.SiteReportStore>();
builder.Services.AddSingleton<ISiteReportPdfRenderer, Jogeoai.Infrastructure.SiteReports.SiteReportPdfRenderer>();
builder.Services.AddSingleton<ISiteReportService, Jogeoai.Infrastructure.SiteReports.SiteReportService>();
builder.Services.AddHostedService<Jogeoai.Infrastructure.SiteReports.SiteReportCleanupService>();
// 体检提交前的人机验证（FreeCheck:Captcha）：none 不验证；aliyun 用阿里云验证码 2.0，场景、身份标与子账号密钥缺失时应用不启动。
// 只有 Provider = aliyun 时才会访问阿里云；验证服务故障时放行，由每日名额兜底。
builder.Services.AddOptions<FreeCheckCaptchaOptions>().Bind(builder.Configuration.GetSection(FreeCheckCaptchaOptions.SectionName))
    .Validate(options => options.IsValid(),
        "FreeCheck:Captcha 配置无效：Provider 只能是 none 或 aliyun；aliyun 时 SceneId、Prefix、AccessKeyId、AccessKeySecret 必填，Region 只能是 cn 或 sgp。")
    .ValidateOnStart();
// 单次调用的超时由 AliyunHumanVerifier 控制。不跟随重定向：否则已签名的请求（含访客的验证参数）会被转发到别的主机，并采用那边的结论。
builder.Services.AddHttpClient(AliyunHumanVerifier.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AliyunHumanVerifier>();
builder.Services.AddSingleton<IHumanVerifier>(sp => sp.GetRequiredService<IOptions<FreeCheckCaptchaOptions>>().Value.Provider == FreeCheckCaptchaOptions.Aliyun
    ? sp.GetRequiredService<AliyunHumanVerifier>() : new DisabledHumanVerifier());
// 体检报告邮件（迁移 096）：后台服务推进没有人打开的体检，报告就绪后生成 PDF 并发到访客填写的邮箱。只在 API 注册：体检与发信服务都在 API，
// Worker 不受影响。发件配置（Email）或站点地址（Auth:PasswordReset:SiteUrl）缺失时体检入口不可用；未执行 096 时后台服务不做任何事。
// 体检解读：发信之前由同一个后台服务生成一次，复用模型网关（openai-compatible，没有凭据时用 openai-api）；FreeCheck:InsightEnabled=false 时不调用。
builder.Services.AddSingleton<IFreeCheckInsightProvider, FreeCheckInsightProvider>();
builder.Services.AddSingleton<IFreeCheckInsightStore, FreeCheckInsightStore>();
builder.Services.AddSingleton<IFreeCheckInsightService, FreeCheckInsightService>();
builder.Services.AddSingleton<IFreeCheckPdfRenderer, FreeCheckPdfRenderer>();
builder.Services.AddSingleton<IFreeCheckEmailStore, FreeCheckEmailStore>();
builder.Services.AddHostedService<FreeCheckEmailService>();
builder.Services.AddSingleton<IManagementStore, ManagementStore>();
// 统一后台审计日志（迁移 072）：订阅 / 积分 / 两个开关 Store 在写事务内经 AdminAuditWriter 追加记录；/api/v1/admin/audit-logs 只读查询。
// 未迁移时写操作照常执行并记警告日志，查询接口返回 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
builder.Services.AddSingleton<AdminAuditWriter>();
builder.Services.AddSingleton<IAdminAuditStore, AdminAuditStore>();
// 后台系统告警（迁移 095）：请求里只写内存缓冲，后台服务每 10 秒落库；未迁移时不落库，管理接口返回 503。
builder.Services.AddSingleton<SystemAlertBuffer>();
builder.Services.AddSingleton<ISystemAlertRecorder>(sp => sp.GetRequiredService<SystemAlertBuffer>());
builder.Services.AddSingleton<ISystemAlertStore, SystemAlertStore>();
builder.Services.AddHostedService<SystemAlertWriterService>();
// 采集模型的全系统可见性开关（迁移 057）：后台 /api/v1/admin/model-visibility 读写；未迁移时读取视同全部启用、管理接口返回 503。
builder.Services.AddSingleton<IModelVisibilityStore, ModelVisibilityStore>();
// 采集渠道全局开关（迁移 060）：后台 /api/v1/admin/collection-channels 读写；未迁移时读取视同两个渠道都开启、管理接口返回 503。
builder.Services.AddSingleton<ICollectionChannelStore, CollectionChannelStore>();
// 国内平台主备设置、观察指标与引用判定明细（迁移 093）：后台 /api/v1/admin/platform-routes；未迁移时返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。
builder.Services.AddSingleton<IPlatformRouteStore, PlatformRouteStore>();
builder.Services.AddSingleton<IPlatformRouteMetricsQuery, PlatformRouteMetricsQuery>();
builder.Services.AddSingleton<ICitationCheckQuery, CitationCheckQuery>();
// 采集端运行参数（迁移 068）：心跳间隔推算终端失联阈值；网页探测间隔只为兼容保留、不再参与任何逻辑。未迁移时按默认值 60 / 120 运行、管理接口返回 503。
builder.Services.AddSingleton<ICollectorRuntimeSettings, CollectorRuntimeSettingsStore>();
// 监控轮次时刻（迁移 087）：后台 /api/v1/admin/system-settings/monitoring-round-times 读写，租户只读 /api/v1/monitoring/round-times；
// 未迁移时按默认值 12:01（每天只有一轮监控）运行、后台接口返回 503。与 Worker 必须同批发布。
builder.Services.AddSingleton<IMonitoringRoundSettingsStore, MonitoringRoundSettingsStore>();
// 官网文章（迁移 061、065）：后台 /api/v1/admin/blog-articles、/api/v1/admin/blog-categories，首页 /api/v1/public/blog-articles，
// 以及服务端输出的 /blog、/blog/category/{slug}、/blog/{slug}.md、/blog/rss.xml、/blog/videos/、/sitemap.xml、/robots.txt、/llms.txt。
// 缺 061 时对外页面视同没有文章；缺 061 或 065 时管理接口返回 503。Blog 配置无效时应用不启动。
builder.Services.AddOptions<BlogSiteOptions>().Bind(builder.Configuration.GetSection(BlogSiteOptions.SectionName))
    .Validate(options => options.IsValid(),
        "Blog 配置无效：SiteUrl 必须是不带查询或片段的绝对 http(s) 地址，StylesheetUrl 与 SiteName 不能为空，SiteDescription 最多 300 字。")
    .ValidateOnStart();
builder.Services.AddSingleton<IBlogStore, BlogStore>();
builder.Services.AddSingleton<IBlogCategoryStore, BlogCategoryStore>();
// 采集计划参数：Collection:Schedules:MaxCustomPerSite（每个站点的自定义计划数量上限，默认 20）。
builder.Services.Configure<CollectionScheduleOptions>(builder.Configuration.GetSection(CollectionScheduleOptions.SectionName));
builder.Services.AddSingleton<ICollectionScheduleStore, CollectionScheduleStore>();
builder.Services.AddSingleton<IAppCollectionStore, AppCollectionStore>();
// App 全局账号池（迁移 049）：节点令牌鉴权、绑定登记、领取、续租与失败上报；未迁移时这些接口返回 503。
builder.Services.AddSingleton<IAppCollectorPoolStore, AppCollectorPoolStore>();
// 各平台的容量视图（design 6.5）；只读。
builder.Services.AddSingleton<IAppCapacityQuery, AppCapacityQuery>();
// App 账号池的运营接口（/api/v1/admin/collector-app，只限系统管理员）：运营读写由同一个无状态的账号池实现提供；
// 告警信息与每日汇报的历史读同一个查询（Worker 负责每天生成汇报）。发送渠道首期只有不发送的占位实现（KD-19）。
builder.Services.AddSingleton<IAppCollectorAdminStore, AppCollectorPoolStore>();
builder.Services.AddSingleton<IAppAlertQuery, AppAlertQuery>();
builder.Services.AddSingleton<IDailyReportSender, NotConfiguredDailyReportSender>();
builder.Services.AddSingleton<IAppDailyReportStore, AppDailyReportStore>();
builder.Services.AddSingleton<IPromptMonitoringService, PromptMonitoringService>();
// 采集完成度复核与一键补采（GET collection-coverage / POST collection-runs）。显式传入每日监控服务：没有它补采不含国外平台。
// 补采时隙由 Worker 的时隙处理展开，Worker 不需要这个服务。
builder.Services.AddSingleton<ICollectionCoverageService>(sp => new CollectionCoverageService(sp.GetRequiredService<MySqlDatabase>(),
    sp.GetRequiredService<IOptions<AppChannelOptions>>(), sp.GetRequiredService<IPromptMonitoringService>(),
    sp.GetService<ILogger<CollectionCoverageService>>(), sp.GetRequiredService<IManagementStore>()));
// 后台「模型配置」的「补采今日」（POST /api/v1/admin/model-visibility/{engine}/backfill-today）：复用上面的补采核心，只补该模型的组合；
// 国内平台的补采时隙由 Worker 的时隙处理展开，Worker 不需要这个服务。
builder.Services.AddSingleton<IModelBackfillTodayService>(sp => new ModelBackfillTodayService(sp.GetRequiredService<MySqlDatabase>(),
    sp.GetRequiredService<IPromptMonitoringService>(), sp.GetRequiredService<AdminAuditWriter>(),
    sp.GetRequiredService<IOptions<AppChannelOptions>>(), sp.GetService<ILogger<ModelBackfillTodayService>>()));
// 后台任务监控的「全局补采」（POST /api/v1/admin/monitoring/backfill-today，12-17-backfill-today-regardless-collector）：同一套补采核心，
// 不按模型过滤；重新下发在 API 事务内完成，国内平台的补采时隙由 Worker 的时隙处理展开，Worker 不需要这个服务。
builder.Services.AddSingleton<IGlobalBackfillTodayService>(sp => new GlobalBackfillTodayService(sp.GetRequiredService<MySqlDatabase>(),
    sp.GetRequiredService<IPromptMonitoringService>(), sp.GetRequiredService<AdminAuditWriter>(),
    sp.GetRequiredService<IOptions<AppChannelOptions>>(), sp.GetService<ILogger<GlobalBackfillTodayService>>()));
builder.Services.AddSingleton<IAnalysisStore, AnalysisStore>();
builder.Services.AddSingleton<IAnalyticsQueryStore, AnalyticsQueryStore>();
// 口碑补录任务与情感事实（迁移 038）；缺表时口碑接口返回 503 REPUTATION_SCHEMA_NOT_MIGRATED，其余接口不受影响。
builder.Services.AddSingleton<IReputationStore, ReputationStore>();
builder.Services.AddSingleton<ICloroSettingsStore, CloroSettingsStore>();
builder.Services.Configure<CloroKeyPoolOptions>(builder.Configuration.GetSection("Cloro:KeyPool"));
builder.Services.AddSingleton<CloroKeyPoolStore>();
builder.Services.AddSingleton<ICloroKeyPool>(sp => sp.GetRequiredService<CloroKeyPoolStore>());
builder.Services.AddSingleton<ICloroKeyAdminStore>(sp => sp.GetRequiredService<CloroKeyPoolStore>());
// API 回答 Provider（doubao_api、deepseek_api、packy_qwen、packy_glm、packy_kimi、packy_yuanbao）的设置行；
// 依赖迁移 025（deepseek_api 种子行见 030，PackyAPI 三行见 036、packy_yuanbao 见 046），缺失时接口返回 503。
builder.Services.AddSingleton<IAnswerProviderSettingsStore, AnswerProviderSettingsStore>();
builder.Services.AddSingleton<IIdentityStore, IdentityStore>();
// 登录失败频控（迁移 045）：只按账号统计连续失败、不设 IP 维度，多实例共享计数；缺表时登录返回 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。
builder.Services.AddOptions<LoginThrottleOptions>().Bind(builder.Configuration.GetSection(LoginThrottleOptions.SectionName))
    .Validate(options => options.IsValid(),
        "Auth:LoginThrottle requires AccountFailureThreshold >= 1, AccountBaseBackoff > 0 and AccountMaxBackoff >= AccountBaseBackoff.")
    .ValidateOnStart();
builder.Services.AddSingleton<ILoginThrottleStore, MySqlLoginThrottleStore>();
builder.Services.TryAddSingleton(TimeProvider.System);
// MCP 只读访问令牌（迁移 044）；缺表时 /api/v1/mcp-tokens 与 /mcp 返回 503 MCP_SCHEMA_NOT_MIGRATED，其余接口不受影响。
builder.Services.AddSingleton<IMcpTokenStore, McpTokenStore>();
builder.Services.Configure<SubscriptionOptions>(builder.Configuration.GetSection("Subscription"));
builder.Services.AddSingleton<ISubscriptionStore, SubscriptionStore>();
builder.Services.AddSingleton<IReferralStore, ReferralStore>();
builder.Services.Configure<RegistrationEmailOptions>(builder.Configuration.GetSection("Email"));
// 注册验证邮件与密码重置邮件共用一个 SMTP 发送器实例（配置节 Email）。
builder.Services.AddSingleton<RegistrationEmailSender>();
builder.Services.AddSingleton<IRegistrationEmailSender>(sp => sp.GetRequiredService<RegistrationEmailSender>());
builder.Services.AddSingleton<IPasswordResetEmailSender>(sp => sp.GetRequiredService<RegistrationEmailSender>());
builder.Services.AddSingleton<IFreeCheckEmailSender>(sp => sp.GetRequiredService<RegistrationEmailSender>());
// 后台用户管理（/api/v1/admin/users，仅系统管理员）与管理员触发的密码重置（迁移 073）。重置链接的站点地址 Auth:PasswordReset:SiteUrl
// 没有默认值：未配置或无效时发送重置链接返回 503 PASSWORD_RESET_NOT_CONFIGURED。未执行 073 时两个重置接口返回 503，其余接口照常。
builder.Services.AddOptions<PasswordResetOptions>().Bind(builder.Configuration.GetSection(PasswordResetOptions.SectionName));
builder.Services.AddSingleton<IAdminUserStore, AdminUserStore>();
builder.Services.AddSingleton<IPasswordResetStore, PasswordResetStore>();
// 自助找回密码与修改密码（迁移 084）：POST /api/v1/auth/password-reset/request 只做与账号无关的检查后入进程内队列（容量 256）并返回 202，
// 查用户、60 秒间隔 / 每天 5 封与发信由后台服务完成（只在 API 注册，Worker 不注册）；POST /api/v1/auth/password/change 的当前密码错误计数
// 存在 auth_login_throttle（scope = pwd_change），参数见 Auth:PasswordChange。未执行 084 时两个接口返回 503 PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED。
builder.Services.AddSingleton<IPasswordSelfServiceSchema, PasswordSelfServiceSchema>();
builder.Services.AddSingleton<PasswordResetSelfRequestQueue>();
builder.Services.AddHostedService<PasswordResetSelfRequestService>();
builder.Services.AddOptions<PasswordChangeThrottleOptions>().Bind(builder.Configuration.GetSection(PasswordChangeThrottleOptions.SectionName))
    .Validate(options => options.IsValid(),
        "Auth:PasswordChange requires FailureThreshold 1–30, BaseBackoff >= 1 minute, MaxBackoff >= BaseBackoff and MaxBackoff >= 15 minutes.")
    .ValidateOnStart();
builder.Services.AddSingleton<IAccountPasswordStore, AccountPasswordStore>();
// 谷歌账号登录（迁移 085）：匿名 GET /api/v1/auth/providers、google/start、google/callback，已登录用户 POST / DELETE google/link，
// 后台 /api/v1/admin/auth-providers/google。生效配置 = 后台保存的值逐项覆盖 Auth:Google:*（ClientId / ClientSecret 只放 User Secrets
// 或环境变量），进程内缓存 30 秒。启动时只校验配置格式（Authority、RedirectUri），不访问谷歌；第一次登录时才拉发现文档与 JWKS（缓存 24 小时）。
// 未执行 085 时：发起登录回到 /login?authError=GOOGLE_LOGIN_UNAVAILABLE，绑定 / 解绑 / 后台接口 503，开关状态取配置文件。Worker 不受影响。
builder.Services.AddOptions<GoogleLoginOptions>().Bind(builder.Configuration.GetSection(GoogleLoginOptions.SectionName))
    .Validate(options => options.IsValid(),
        "Auth:Google 配置无效：Authority 必须是绝对 https 地址；RedirectUri 为空或是路径为 /api/v1/auth/google/callback、不带查询和片段的绝对地址（非本机必须 https）。")
    .ValidateOnStart();
builder.Services.AddSingleton<IGoogleLoginSettingsStore, GoogleLoginSettingsStore>();
builder.Services.AddSingleton<IExternalIdentityEmailSender>(sp => sp.GetRequiredService<RegistrationEmailSender>());
builder.Services.AddSingleton<IExternalLoginStore, ExternalLoginStore>();
builder.Services.AddSingleton<IGoogleOidcClient, GoogleOidcClient>();
builder.Services.AddHttpClient(GoogleOidcClient.ClientName, client => client.Timeout = GoogleOidcClient.TokenTimeout);
// 后台租户管理（/api/v1/admin/tenants）与全局品牌目录（/api/v1/admin/sites），仅系统管理员；没有新增迁移。冻结 / 恢复只改 tenants.status，
// 写操作在同一事务内写后台审计（迁移 072，未迁移时照常执行并记警告）。App 开放范围取本进程的 Collector:AppTenantIds 与 AppChannel:OpenToAllTenants。
builder.Services.AddSingleton<IAdminTenantStore, AdminTenantStore>();
builder.Services.AddSingleton<IAdminSiteDirectoryStore, AdminSiteDirectoryStore>();
// 系统管理员的跨租户只读视角（/api/v1/admin/view-sessions，迁移 077）：视图会话的创建、续期与结束，同事务写审计（072）。只在 API 注册，
// Worker 不读写这张表。未执行 077 时两个接口返回 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED，不带只读请求头的请求不受影响。
builder.Services.AddSingleton<IAdminViewSessionStore, AdminViewSessionStore>();
// 后台任务监控（/api/v1/admin/monitoring，仅系统管理员，只读）：没有迁移；概览与时隙汇总在本实例内缓存（10 / 60 / 30 秒）。
builder.Services.AddSingleton<IAdminMonitoringStore, AdminMonitoringStore>();
// 公开榜单（迁移 076）：后台榜单管理的配置读写、各期状态流转与命中片段抽查；写操作在同一事务内写后台审计。
// 未迁移时这些操作返回 503 PUBLIC_RANKING_SCHEMA_NOT_MIGRATED。配置节 PublicRanking 与 Worker 共用，取值无效时应用不启动。
builder.Services.AddOptions<PublicRankingOptions>().Bind(builder.Configuration.GetSection(PublicRankingOptions.SectionName))
    .Validate(options => options.IsValid(), "PublicRanking 配置无效：时区、采集时刻（HH:mm）、等待小时数、样本量门槛、申诉邮箱或限流取值超出范围。")
    .ValidateOnStart();
builder.Services.AddSingleton<IPublicRankingAdminStore, PublicRankingAdminStore>();
// 后台「来源域名审核」（迁移 078）：Worker 每日识别的未分类引用域名，系统管理员审核通过后写入来源域名字典。
builder.Services.AddSingleton<ICitationDomainCandidateAdminStore, CitationDomainCandidateStore>();
builder.Services.AddSingleton<IPublicRankingCollector, PublicRankingCollector>();
// 公开榜单页面（/rankings 下的 HTML 与 sitemap 的榜单部分）：只读已发布的期，进程内缓存不超过 60 秒；未迁移时页面 404、sitemap 只有博客部分。
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IPublicRankingPublishedReader, PublicRankingPublishedReader>();
// 采集接口限流阈值（Collector:RateLimit:PermitPerMinute，缺省 600）：不是不小于 1 的整数时在这里抛出，应用不启动。
var collectorPermitPerMinute = CollectorRateLimit.ParsePermitPerMinute(builder.Configuration);
var activationPermitPerMinute = CollectorRateLimit.ParseActivationPermitPerMinute(builder.Configuration);
builder.Services.AddRateLimiter(options =>
{
    // 所有策略共用：429、Retry-After 与 RATE_LIMITED 错误体。
    options.OnRejected = RateLimitRejection.WriteAsync;
    options.AddPolicy("registration-email", context => PerClientIp(context, 20, TimeSpan.FromHours(1)));
    options.AddPolicy("registration", context => PerClientIp(context, 30, TimeSpan.FromMinutes(10)));
    options.AddPolicy("password-reset-confirm", context => PerClientIp(context, 20, TimeSpan.FromMinutes(10)));
    options.AddPolicy("password-reset-request", context => PerClientIp(context, 10, TimeSpan.FromMinutes(10)));
    // 谷歌登录的发起与回调共用：按客户端 IP 每 10 分钟 30 次。
    options.AddPolicy(ExternalAuthController.RateLimitPolicy, context => PerClientIp(context, 30, TimeSpan.FromMinutes(10)));
    options.AddPolicy(BrandRecognitionRateLimit.Policy, BrandRecognitionRateLimit.Partition);
    options.AddPolicy(PromptSuggestionsRateLimit.Policy, PromptSuggestionsRateLimit.Partition);
    options.AddMcpTokenPolicy();
    options.AddFreeCheckPolicies();
    options.AddSiteCheckPolicy();
    options.AddPublicRankingPolicies();
    // /internal/collector 下的全部接口（含 health）按客户端 IP 限流；分区键是转发头中间件处理后的 Connection.RemoteIpAddress。
    // 没有启用受信转发头，或处理后的地址仍是受信代理（网关没有给出客户端地址）时不限流，见 CollectorRateLimit.LimitedClient。
    options.AddCollectorInternalPolicy(collectorPermitPerMinute);
    options.AddCollectorActivationPolicy(activationPermitPerMinute);
});
builder.Services.AddSingleton<TenantContextResolver>();
// 品牌研究入队额度（Research:Quota:MaxActivePerSite 默认 1、DailyPerTenant 默认 20）：任一数值小于 1 时应用不启动。
builder.Services.AddResearchQuota(builder.Configuration);
builder.Services.AddSingleton<IResearchStore, ResearchStore>();
builder.Services.AddSingleton<IOnboardingProgressStore, OnboardingProgressStore>();
builder.Services.AddSingleton<IResearchProvider, OpenAiCompatibleResearchProvider>();
builder.Services.AddSingleton<IBrandRecognitionProvider, LunaBrandRecognitionProvider>();
builder.Services.AddSingleton<IBrandSearchProvider, LunaBrandSearchProvider>();
builder.Services.AddSingleton<IBrandRecognitionService, BrandRecognitionService>();
builder.Services.AddSingleton<IPromptKeywordExpansionService, PromptKeywordExpansionService>();
builder.Services.AddSingleton<IQuickSuggestionService, QuickSuggestionService>();
builder.Services.AddKnowledgeServices(builder.Configuration);
builder.Services.AddSingleton<ICreditStore, CreditStore>();
builder.Services.AddSingleton<IArticleSourceReader, ArticleSourceReader>();
builder.Services.AddSingleton<IArticleGenerationProvider, ArticleGenerationProvider>();
// 文章写作模型列表（迁移 058）：写作、结构提取与智能微调按优先级回退；未迁移时退回 deepseek-article 单一配置，后台列表接口返回 503。
// API 与 Worker 必须同批发布（Worker 负责生成时的回退，API 负责提交与微调前的可用性检查）。
builder.Services.AddSingleton<IArticleModelStore, ArticleModelStore>();
builder.Services.AddSingleton<IContentStore, ContentStore>();
builder.Services.AddSingleton<IArticleMaterialSelectionService, ArticleMaterialSelectionService>();
// 文章创作（article-studio）：依赖迁移 040；未执行时提交与轮询返回 503 ARTICLE_STUDIO_SCHEMA_NOT_MIGRATED，旧向导不受影响。
builder.Services.AddSingleton<IArticleStudioStore>(sp => (ContentStore)sp.GetRequiredService<IContentStore>());
builder.Services.AddSingleton<IArticleStudioService, ArticleStudioService>();
// 文章编辑器（草稿自动保存、智能微调、图片、docx 导出）：依赖迁移 041；未执行时草稿 / 微调 / 图片返回 503 ARTICLE_EDITOR_SCHEMA_NOT_MIGRATED，
// PATCH 编辑与 Markdown 导出不受影响。图片对象复用知识库对象存储（content-images/ 前缀）。
builder.Services.AddSingleton<IArticleEditorStore>(sp => (ContentStore)sp.GetRequiredService<IContentStore>());
builder.Services.AddSingleton<IArticleRefineProvider, ArticleRefineProvider>();
builder.Services.AddSingleton<IArticleRefineService, ArticleRefineService>();
builder.Services.AddSingleton<IContentImageService, ContentImageService>();
builder.Services.AddSingleton<ICitationDomainTypeStore, CitationDomainTypeStore>();
builder.Services.AddSingleton<IArticleMonitoringQuery, ArticleMonitoringQuery>();
builder.Services.AddSingleton<ITeamSummaryQuery, TeamSummaryQuery>();
// The per-provider timeout is persisted in MySQL (5–600 seconds) and enforced by OpenAiCompatibleResearchProvider with a linked
// cancellation token.  A shorter HttpClient-wide timeout would silently cap valid database settings.
builder.Services.AddHttpClient("research", client => client.Timeout = Timeout.InfiniteTimeSpan);
// 网页读取的地址放行规则：ArticleSource:AllowFakeIpRange 只在 Development 生效；ArticleSourceReader 的 DNS 预检
// 与 research-web 客户端的连接回调共用同一实例。
builder.Services.Configure<ArticleSourceOptions>(builder.Configuration.GetSection("ArticleSource"));
builder.Services.AddSingleton(sp => ArticleSourceAddressPolicy.Create(sp.GetRequiredService<IOptions<ArticleSourceOptions>>().Value,
    sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<ArticleSourceAddressPolicy>()));
builder.Services.AddHttpClient("research-web", client => client.Timeout = TimeSpan.FromSeconds(35)).ConfigurePrimaryHttpMessageHandler(sp =>
    ArticleSourceReader.CreatePinnedHandler(sp.GetRequiredService<ArticleSourceAddressPolicy>().IsAllowed));
// 引用来源站点图标（GET /api/v1/site-icons/{domain}）；依赖迁移 028 的全局表 site_icons。
// 出站请求复用 SSRF pinned handler；单次超时与总预算由 SiteIconFetcher 的取消令牌控制，客户端超时只作兜底。
builder.Services.Configure<SiteIconOptions>(builder.Configuration.GetSection("SiteIcons"));
builder.Services.AddSingleton<ISiteIconStore, SiteIconStore>();
// AllowFakeIpRange 只在 Development 生效；DNS 预检与连接回调共用同一放行规则。
builder.Services.AddSingleton(sp => SiteIconAddressPolicy.Create(sp.GetRequiredService<IOptions<SiteIconOptions>>().Value,
    sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<SiteIconAddressPolicy>()));
builder.Services.AddSingleton<ISiteIconHostGuard, PublicSiteIconHostGuard>();
builder.Services.AddSingleton<SiteIconFetcher>();
builder.Services.AddSingleton<ISiteIconService, SiteIconService>();
builder.Services.AddHttpClient(SiteIconFetcher.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60)).ConfigurePrimaryHttpMessageHandler(sp =>
    ArticleSourceReader.CreatePinnedHandler(sp.GetRequiredService<SiteIconAddressPolicy>().IsAllowed));
builder.Services.AddCloroAdapter();
// Registers the named "doubao" / "deepseek" / "packy" HttpClients (infinite timeout, per-settings timeout enforced by the adapter)
// and IDoubaoAnswerClient / IDeepSeekAnswerClient / IPackyAnswerClient.
builder.Services.AddDoubaoProvider();
builder.Services.AddDeepSeekProvider();
builder.Services.AddPackyProvider();
builder.Services.AddHealthChecks().AddAsyncCheck("mysql", async cancellationToken =>
{
    try { await database.CheckConnectionAsync(cancellationToken); }
    // Do not expose connection strings or database exceptions in the health response/log.
    catch (Exception) { return HealthCheckResult.Unhealthy("MySQL is unavailable."); }
    return HealthCheckResult.Healthy();
});
// MCP（Streamable HTTP，无状态）：只读工具按 MCP 令牌的租户与站点范围查询现有 Store；工具通过 HttpContext 读取调用方。
builder.Services.AddJogeoaiMcp();
// /api/v1 等 Controller 默认要求服务端会话；匿名入口以 [AllowAnonymous] 显式标注，白名单由 SessionAuthorizationEndpointTests 维护。
builder.Services.AddJogeoaiSessionAuthorization();
builder.Services.AddControllers(options => options.Filters.Add<SystemAlertResultFilter>()).AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.OperationFilter<AnalyticsOpenApiOperationFilter>();
    options.OperationFilter<VisibilityChecksOpenApi>();
    options.UseAllOfToExtendReferenceSchemas();
    options.SwaggerDoc("v1", new OpenApiInfo
        { Title = "Jogeoai API", Version = "v1", Description = "AI visibility API and Cloro provider diagnostics." });
    options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml"), true);
    foreach (var name in new[] { "Providers.Abstractions", "Domain", "Application", "Providers.Domestic" })
        options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, $"Jogeoai.{name}.xml"));
});
// 受信转发头（ForwardedHeaders:KnownProxies / KnownNetworks / ForwardLimit）：两个列表都为空时不处理任何 X-Forwarded-*；
// 某一项无法解析或 ForwardLimit 超出 1–5 时在这里抛出，应用不启动。
builder.Services.AddJogeoaiForwardedHeaders(builder.Configuration);
var allowedCorsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
var allowAnyCorsOrigin = builder.Configuration.GetValue("Cors:AllowAnyOrigin", false);
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
{
    if (allowAnyCorsOrigin) policy.AllowAnyOrigin();
    else if (allowedCorsOrigins.Length > 0) policy.WithOrigins(allowedCorsOrigins);
    policy.AllowAnyHeader().AllowAnyMethod();
}));
// [Obsolete] 接口在 /openapi/v1.json 中标记为 deprecated（Swashbuckle 文档自带该行为）。
builder.Services.AddOpenApi(options => options.AddOperationTransformer<ObsoleteOpenApiOperationTransformer>()
    .AddOperationTransformer<VisibilityChecksOpenApi>()
    .AddSchemaTransformer<AppUtcTimestampSchemaTransformer>()
    .AddOperationTransformer<BlogVideoUploadOperationTransformer>());
var swaggerEnabled = builder.Configuration.GetValue("Swagger:Enabled", builder.Environment.IsDevelopment());

var app = builder.Build();
// 体检入口开放却没有人机验证时提醒：提交接口匿名、会占用采集设备并向所填邮箱发信。
if (app.Services.GetRequiredService<IOptions<FreeCheckOptions>>().Value.Enabled
    && app.Services.GetRequiredService<IOptions<FreeCheckCaptchaOptions>>().Value.Provider == FreeCheckCaptchaOptions.None)
    app.Logger.LogWarning("免费体检已开放，但没有启用人机验证（FreeCheck:Captcha:Provider = none）。");
// 启动时即计算站点图标 fake-ip 开关，非开发环境误配时立即记录警告。
app.Services.GetRequiredService<SiteIconAddressPolicy>();
// 同理计算网页读取 fake-ip 开关（开发环境生效时记录一行信息日志）。
app.Services.GetRequiredService<ArticleSourceAddressPolicy>();
// The first schema is intentionally additive and safe to run on every local start.
// The SQL is also checked in under db/migrations for deployment tooling.
await database.EnsureSchemaAsync();
// 必须是第一个中间件：之后的 CORS、会话、限流分区、HTTPS 重定向和 Controller 读到的都是处理后的客户端 IP 与协议。
app.UseJogeoaiForwardedHeaders();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/v1/public/visibility-checks"), branch =>
    branch.Use((context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    }));
// 没有启用受信转发头时采集接口的应用内限流不生效：记录一行日志（Development 为 Information，其他环境为 Warning）。
CollectorRateLimit.LogStartupState(app.Services, app.Environment);
app.UseCors("Frontend");
// 系统告警：在会话中间件之外，会话校验自身出错也能记录；不改变响应。
app.UseMiddleware<SystemAlertMiddleware>();
// User sessions are server-side records; this middleware only loads a valid
// session into the request context and never trusts a client-supplied user ID.
// /internal 与 /mcp 不使用用户会话：中间件对这两个前缀直接放行，不查 auth_sessions。
app.UseMiddleware<SessionAuthenticationMiddleware>();
// 系统管理员只读视角（迁移 077）：为带 X-Admin-View-Tenant-Id 的请求算出视图会话状态，放行或拒绝由默认会话策略的第三个要求决定。
// 不带该请求头时不读库、不写状态。必须紧跟会话中间件、位于 UseAuthorization 之前；漏挂时只读视角一律被拒绝，不会放行。
app.UseMiddleware<AdminViewContextMiddleware>();
// /mcp 只认 MCP 令牌（清除会话身份后按令牌哈希校验，失败直接 401）；必须在限流之前，限流才能按令牌分区。其他路径不经过此中间件。
app.UseMcpTokenAuthentication();
app.UseRateLimiter(); // 品牌识别按已解析的真实会话用户分区，不能按未验证的租户头分区。
if (swaggerEnabled)
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Jogeoai API v1");
        options.RoutePrefix = "swagger";
    });
}
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers().RequireJogeoaiSession();
app.MapJogeoaiMcp();
app.MapHealthChecks("/health/ready");
app.Run();

// 注册与验证邮件接口共用的固定窗口：按客户端 IP 分区，不排队。
static RateLimitPartition<string> PerClientIp(HttpContext context, int permitLimit, TimeSpan window)
    => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = permitLimit, Window = window, QueueLimit = 0 });
