using Jogeoai.Worker;
using Jogeoai.Infrastructure;
using Jogeoai.Application;
using Jogeoai.Providers.Abstractions;
using Jogeoai.Providers.Cloro;
using Jogeoai.Providers.Domestic;

var builder = Host.CreateApplicationBuilder(args);
// 引导页可单独运行品牌研究，避免依赖采集、文章和知识库的后台任务。
var researchOnly = builder.Configuration.GetValue<bool>("ResearchOnly");
var monitoringOnly = builder.Configuration.GetValue<bool>("MonitoringOnly");
var reconcileRunId = builder.Configuration.GetValue<Guid?>("ReconcileCloroRun");
// 只跑口碑情感判定：与正在采集的完整 Worker 并行启动，不必为开启判定而重启采集进程。
var reputationOnly = builder.Configuration.GetValue<bool>("ReputationOnly");
if (researchOnly && monitoringOnly) throw new InvalidOperationException("ResearchOnly 与 MonitoringOnly 不能同时启用。");
if (reputationOnly && (researchOnly || monitoringOnly || reconcileRunId is not null))
    throw new InvalidOperationException("ReputationOnly 不能与 ResearchOnly、MonitoringOnly 或 Cloro 运行修复同时使用。");
if (reconcileRunId is not null && researchOnly) throw new InvalidOperationException("Cloro 运行修复不能使用 ResearchOnly 模式。");
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Default. Run ./scripts/setup-local.sh first.");
var database = new MySqlDatabase(connectionString);
// 历史补算只从命令行参数触发，避免同名环境变量或配置文件让普通 Worker 误入一次性命令。
var historyArguments = new ConfigurationBuilder().AddCommandLine(args).Build();
// 只有显式命令行才进入数据修复。遇到缺失动作或孤立的 Repair 参数时也应失败退出。
if (PromptScopeRepairCommand.Requested(args))
{
    if (!PromptScopeRepairCommand.ValidArguments(args))
    {
        Console.Error.WriteLine("每个提问范围修复参数均须提供一次且带有值。");
        Environment.ExitCode = 2;
        return;
    }
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    var appOptions = new AppChannelOptions
    {
        AppTenantIds = builder.Configuration.GetSection(AppChannelOptions.TenantIdsKey).Get<string[]>() ?? [],
        OpenToAllTenants = AppChannelOptions.ParseOpenToAllTenants(builder.Configuration[AppChannelOptions.OpenToAllTenantsKey]),
    };
    Environment.ExitCode = await PromptScopeRepairCommand.RunAsync(database, appOptions, historyArguments,
        researchOnly || monitoringOnly || reputationOnly || reconcileRunId is not null || AnalyticsHistoryCommand.Action(historyArguments) is not null,
        Console.Out, Console.Error, cancellation.Token);
    return;
}
if (AnalyticsHistoryCommand.Action(historyArguments) is { } historyAction)
{
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    await AnalyticsHistoryCommand.RunAsync(database, historyArguments, historyAction, cancellation.Token);
    return;
}
builder.Services.AddSingleton(database);
builder.Services.AddSingleton<IVisibilityCollectorStore, DomesticCollectorStore>();
builder.Services.AddSingleton<ICloroVisibilityStore, CloroVisibilityStore>();
// App 渠道的开放范围：与 API 进程相同的绑定（Collector:AppTenantIds，为空或缺失表示不对任何租户开放；
// AppChannel:OpenToAllTenants 开启时对全部租户开放，必须与 API 同值，非布尔值在这里启动失败）。
// Worker 里读取它的是 CollectionScheduleStore（App 计划的时隙与惰性对账）和 ManagementStore。
// AppChannel:CandidateWait:Enabled（与 API 同值）：开启时截止处理先为仍没有阻塞原因的 App 任务补齐原因（等待模式下没有空领取替它们写）。
// Worker 不注册候选探测与派单信号；重试预算只在 API 的失败上报里执行，这里解析只为与 API 同样拒绝无效配置。
var appOpenToAllTenants = AppChannelOptions.ParseOpenToAllTenants(builder.Configuration[AppChannelOptions.OpenToAllTenantsKey]);
var (appCandidateWait, appRetryPolicy) = AppChannelOptions.ParseDispatchSections(
    key => builder.Configuration[$"{AppCandidateWaitOptions.SectionName}:{key}"], key => builder.Configuration[$"{AppRetryPolicyOptions.SectionName}:{key}"]);
builder.Services.Configure<AppChannelOptions>(options =>
{
    options.AppTenantIds = builder.Configuration.GetSection(AppChannelOptions.TenantIdsKey).Get<string[]>() ?? [];
    options.OpenToAllTenants = appOpenToAllTenants;
    options.CandidateWait = appCandidateWait;
    options.RetryPolicy = appRetryPolicy;
});
builder.Services.AddSingleton<ICollectionScheduleStore, CollectionScheduleStore>();
builder.Services.AddSingleton<IAppCollectionStore, AppCollectionStore>();
builder.Services.AddSingleton<IAnalysisStore, AnalysisStore>();
builder.Services.AddSingleton<ICloroSettingsStore, CloroSettingsStore>();
builder.Services.Configure<CloroKeyPoolOptions>(builder.Configuration.GetSection("Cloro:KeyPool"));
builder.Services.AddSingleton<CloroKeyPoolStore>();
builder.Services.AddSingleton<ICloroKeyPool>(serviceProvider => serviceProvider.GetRequiredService<CloroKeyPoolStore>());
// API 回答 Provider（doubao_api、deepseek_api）的设置行；依赖迁移 025（deepseek_api 种子行见 030）。
builder.Services.AddSingleton<IAnswerProviderSettingsStore, AnswerProviderSettingsStore>();
builder.Services.AddSingleton<IResearchStore, ResearchStore>();
builder.Services.AddSingleton<IManagementStore, ManagementStore>();
// 统一后台审计日志（迁移 072）：Worker 不调用后台写方法，但订阅 / 积分 / 开关 Store 的构造函数依赖 AdminAuditWriter，不注册会启动失败。
builder.Services.AddSingleton<AdminAuditWriter>();
// 后台系统告警（迁移 095）：回答分析重试耗尽时记录。先于其他后台服务注册，停机时最后停止，能写入它们最后记录的告警。
builder.Services.AddSingleton<SystemAlertBuffer>();
builder.Services.AddSingleton<ISystemAlertRecorder>(sp => sp.GetRequiredService<SystemAlertBuffer>());
builder.Services.AddSingleton<ISystemAlertStore, SystemAlertStore>();
builder.Services.AddHostedService<SystemAlertWriterService>();
// 采集模型的全系统可见性（迁移 057）：Worker 的时隙与 App 计划在事务内直接读表剔除已禁用的模型；与 API 必须同批发布。
builder.Services.AddSingleton<IModelVisibilityStore, ModelVisibilityStore>();
// 采集渠道全局开关（迁移 060）：Worker 的时隙与 App 计划经 ModelVisibilityStore 在事务内直接读表剔除已关闭渠道；与 API 必须同批发布。
builder.Services.AddSingleton<ICollectionChannelStore, CollectionChannelStore>();
// 采集端运行参数（迁移 068）：Worker 建单与预估读安卓网页新鲜度阈值（进程内缓存 30 秒）；未迁移时按默认值运行；与 API 必须同批发布。
builder.Services.AddSingleton<ICollectorRuntimeSettings, CollectorRuntimeSettingsStore>();
// 监控轮次时刻（迁移 087）：Worker 的 App 周期截止、覆盖判断与系统计划新建在事务内直接读表；未迁移时按默认值运行；与 API 必须同批发布。
builder.Services.AddSingleton<IMonitoringRoundSettingsStore, MonitoringRoundSettingsStore>();
builder.Services.AddSingleton<IResearchProvider, OpenAiCompatibleResearchProvider>();
builder.Services.AddKnowledgeServices(builder.Configuration);
builder.Services.AddSingleton<ICreditStore, CreditStore>();
builder.Services.AddSingleton<IArticleSourceReader, ArticleSourceReader>();
builder.Services.AddSingleton<IArticleGenerationProvider, ArticleGenerationProvider>();
// 文章写作模型列表（迁移 058）：写作、结构提取与智能微调按优先级回退；未迁移时退回 deepseek-article 单一配置，后台列表接口返回 503。
// API 与 Worker 必须同批发布（Worker 负责生成时的回退，API 负责提交与微调前的可用性检查）。
builder.Services.AddSingleton<IArticleModelStore, ArticleModelStore>();
builder.Services.AddSingleton<IContentStore, ContentStore>();
builder.Services.AddSingleton<IArticleMaterialSelectionService, ArticleMaterialSelectionService>();
// 文章创作六阶段管线（迁移 040）：阶段 1 读引用分析，阶段 3 结构提取，阶段 4 联网搜索（deepseek-article 行开启 web_search_enabled 才调用）。
builder.Services.AddSingleton<ICitationDomainTypeStore, CitationDomainTypeStore>();
builder.Services.AddSingleton<IAnalyticsQueryStore, AnalyticsQueryStore>();
builder.Services.AddSingleton<IArticleStudioStore>(serviceProvider => (ContentStore)serviceProvider.GetRequiredService<IContentStore>());
builder.Services.AddSingleton<IArticleStructureExtractor, ArticleStructureExtractor>();
builder.Services.AddSingleton<IArticleWebResearchService, ArticleWebResearchService>();
builder.Services.AddSingleton<ArticleStudioPipeline>();
builder.Services.AddHttpClient(ArticleWebResearchService.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
// The per-provider timeout is persisted in MySQL (5–600 seconds) and enforced
// by OpenAiCompatibleResearchProvider with a linked cancellation token.  A
// shorter HttpClient-wide timeout would silently cap valid database settings.
builder.Services.AddHttpClient("research", client => client.Timeout = Timeout.InfiniteTimeSpan);
// 网页读取的地址放行规则：ArticleSource:AllowFakeIpRange 只在 Development 生效；ArticleSourceReader 的 DNS 预检
// 与 research-web 客户端的连接回调共用同一实例。
builder.Services.Configure<ArticleSourceOptions>(builder.Configuration.GetSection("ArticleSource"));
builder.Services.AddSingleton(serviceProvider => ArticleSourceAddressPolicy.Create(
    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ArticleSourceOptions>>().Value,
    serviceProvider.GetRequiredService<IHostEnvironment>(),
    serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger<ArticleSourceAddressPolicy>()));
builder.Services.AddHttpClient("research-web", client => client.Timeout = TimeSpan.FromSeconds(35))
    .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
        ArticleSourceReader.CreatePinnedHandler(serviceProvider.GetRequiredService<ArticleSourceAddressPolicy>().IsAllowed));
builder.Services.AddCloroAdapter();
// Registers the named "doubao" HttpClient and IDoubaoAnswerClient; the DoubaoApiTaskWorker below consumes doubao_api tasks.
builder.Services.AddDoubaoProvider();
builder.Services.Configure<DoubaoWorkerOptions>(builder.Configuration.GetSection("Doubao:Worker"));
var doubaoWorkerEnabled = builder.Configuration.GetValue<bool?>("Doubao:Worker:Enabled") ?? true;
// Registers the named "deepseek" HttpClient and IDeepSeekAnswerClient; the DeepSeekApiTaskWorker below consumes deepseek_api tasks.
builder.Services.AddDeepSeekProvider();
builder.Services.Configure<DeepSeekWorkerOptions>(builder.Configuration.GetSection("DeepSeek:Worker"));
var deepSeekWorkerEnabled = builder.Configuration.GetValue<bool?>("DeepSeek:Worker:Enabled") ?? true;
// Registers the named "packy" HttpClient and IPackyAnswerClient; the four Packy*TaskWorker below consume packy_qwen,
// packy_glm, packy_kimi and packy_yuanbao tasks (one PackyAPI group key each).
builder.Services.AddPackyProvider();
builder.Services.Configure<PackyWorkerOptions>(builder.Configuration.GetSection("Packy:Worker"));
var packyWorkerEnabled = builder.Configuration.GetValue<bool?>("Packy:Worker:Enabled") ?? true;
// 口碑情感判定（迁移 038）；appsettings 默认启用并自动登记历史与新回答，配置节缺失时按关闭处理；
// 回滚：置 Reputation__Worker__Enabled=false 后重启 Worker，已写入的判定保留。
// 独立于采集与提及分析：未注册、缺表或 Provider 未配置时，既有 Worker 行为不变。ReputationOnly 模式总是注册判定 Worker。
builder.Services.Configure<ReputationSentimentWorkerOptions>(builder.Configuration.GetSection("Reputation:Worker"));
builder.Services.AddSingleton<IReputationStore, ReputationStore>();
builder.Services.AddSingleton<IReputationClassifierSettings, ResearchStoreReputationClassifierSettings>();
builder.Services.AddSingleton<IReputationSentimentClassifier, LunaReputationSentimentClassifier>();
// 空闲退避（第二批 W3）：品牌研究、文章生成、知识入库、产品解析、条目同步、网址识别与提及分析 Worker 连续空轮询时把等待从初始间隔
// 逐次翻倍到 IdlePolling:MaxDelaySeconds（默认 10，限定 1–60），领到任务后回到初始间隔。所有运行模式都绑定。
// 回滚：置 IdlePolling__MaxDelaySeconds=2 后重启 Worker，各 Worker 回到原来的固定间隔（提及分析仍为 3 秒）。口碑 Worker 不退避。
builder.Services.Configure<IdlePollingOptions>(builder.Configuration.GetSection(IdlePollingOptions.Section));
if (reputationOnly)
    builder.Services.AddHostedService<ReputationSentimentWorker>();
else if (!monitoringOnly) builder.Services.AddHostedService<BrandResearchWorker>();
if (!researchOnly && !reputationOnly)
{
    if (!monitoringOnly)
    {
        builder.Services.AddHostedService<ArticleGenerationWorker>();
        builder.Services.AddHostedService<KnowledgeIngestWorker>();
        builder.Services.AddHostedService<ProductParseWorker>();
        // 品牌知识条目检索投影同步（迁移 043）：条目增删改后由它单写知识库文档，再由 KnowledgeIngestWorker 摄取。
        builder.Services.AddHostedService<KnowledgeItemSyncWorker>();
        // 品牌知识网址识别（迁移 043）：读取公开网页 → Luna 识别 → 候选校验与查重；网页正文不落库。
        builder.Services.AddHostedService<KnowledgeExtractWorker>();
        builder.Services.AddHostedService<Worker>();
        // App 渠道每日告警汇报（results.md 8.4，迁移 049）：每天在 AppChannel:DailyReport:LocalTime（默认 09:30，
        // 时区 AppChannel:DailyReport:TimeZone，默认 Asia/Shanghai）生成并存档一份；内容与运营接口的告警视图同一个查询（含容量）。
        // 发送只占位（KD-19）：不发出任何网络请求，状态记为 not_configured。AppChannel:DailyReport:Enabled=false 时不注册。
        builder.Services.Configure<AppDailyReportWorkerOptions>(builder.Configuration.GetSection(AppDailyReportWorkerOptions.Section));
        builder.Services.AddSingleton<IAppCapacityQuery, AppCapacityQuery>();
        builder.Services.AddSingleton<IAppAlertQuery, AppAlertQuery>();
        builder.Services.AddSingleton<IDailyReportSender, NotConfiguredDailyReportSender>();
        builder.Services.AddSingleton<IAppDailyReportStore, AppDailyReportStore>();
        if (builder.Configuration.GetValue<bool?>($"{AppDailyReportWorkerOptions.Section}:Enabled") ?? true)
            builder.Services.AddHostedService<AppDailyReportWorker>();
        // 套餐周期滚动与到期降级只在完整 Worker 中运行；依赖迁移 024。
        builder.Services.Configure<SubscriptionOptions>(builder.Configuration.GetSection("Subscription"));
        builder.Services.AddSingleton<ISubscriptionStore, SubscriptionStore>();
        builder.Services.AddHostedService<SubscriptionWorker>();
        // 过期分析快照清理：小批量删除过期超过宽限期（默认 1 小时）的 analytics_snapshots 及其投影子行，不需要迁移；
        // 回滚：置 AnalyticsSnapshotCleanup__Enabled=false 后重启 Worker，不注册该后台任务。
        builder.Services.Configure<AnalyticsSnapshotCleanupOptions>(builder.Configuration.GetSection(AnalyticsSnapshotCleanupOptions.Section));
        builder.Services.AddSingleton<IAnalyticsSnapshotCleanupStore, AnalyticsSnapshotCleanupStore>();
        if (builder.Configuration.GetValue<bool?>($"{AnalyticsSnapshotCleanupOptions.Section}:Enabled") ?? true)
            builder.Services.AddHostedService<AnalyticsSnapshotCleanupWorker>();
        // 采集心跳行保留期（第二批 W6）：按租户与地区小批量删除 collector_attempts 中超过保留期（默认 30 天）的心跳行，
        // 其他事件行不动，不需要迁移；回滚：置 CollectorHeartbeatCleanup__Enabled=false 后重启 Worker，不注册该后台任务。
        builder.Services.Configure<CollectorHeartbeatCleanupOptions>(builder.Configuration.GetSection(CollectorHeartbeatCleanupOptions.Section));
        builder.Services.AddSingleton<ICollectorHeartbeatCleanupStore, CollectorHeartbeatCleanupStore>();
        if (builder.Configuration.GetValue<bool?>($"{CollectorHeartbeatCleanupOptions.Section}:Enabled") ?? true)
            builder.Services.AddHostedService<CollectorHeartbeatCleanupWorker>();
        // 文章链接自动发现（链接追踪不消耗积分）；依赖迁移 027，ArticleLinkMonitoring:Enabled=false 时不注册以便回滚。
        builder.Services.Configure<ArticleLinkMonitoringOptions>(builder.Configuration.GetSection("ArticleLinkMonitoring"));
        builder.Services.AddSingleton<IArticleLinkMonitoringStore, ArticleLinkMonitoringStore>();
        if (builder.Configuration.GetValue<bool?>("ArticleLinkMonitoring:Enabled") ?? true)
            builder.Services.AddHostedService<ArticleLinkMonitoringWorker>();
        // 未分类引用域名每日识别（迁移 078）：每天 CitationDomains:Classifier:LocalTime（默认 03:00 Asia/Shanghai）统计近 30 天的
        // 未分类引用域名并调用通用模型给出建议，只写候选表，管理员审核通过后才写入字典。appsettings 默认启用，配置节缺失时关闭；
        // 回滚：置 CitationDomains__Classifier__Enabled=false 后重启 Worker，已有候选与字典规则保留。078 未迁移时记一条警告并跳过。
        builder.Services.Configure<CitationDomainClassificationOptions>(builder.Configuration.GetSection(CitationDomainClassificationOptions.Section));
        builder.Services.AddSingleton<ICitationDomainCandidateStore, CitationDomainCandidateStore>();
        builder.Services.AddSingleton<ICitationDomainClassifier, OpenAiCitationDomainClassifier>();
        if (builder.Configuration.GetValue<bool?>($"{CitationDomainClassificationOptions.Section}:Enabled") ?? false)
            builder.Services.AddHostedService<CitationDomainClassificationWorker>();
    }
    builder.Services.AddHostedService<CloroTaskWorker>();
    // 豆包任务与 Cloro 任务同属监控采集；Doubao:Worker:Enabled=false 时跳过，便于回滚。
    if (doubaoWorkerEnabled) builder.Services.AddHostedService<DoubaoApiTaskWorker>();
    // DeepSeek 任务同理；DeepSeek:Worker:Enabled=false 时跳过，便于回滚（已创建的任务保持 pending）。
    if (deepSeekWorkerEnabled) builder.Services.AddHostedService<DeepSeekApiTaskWorker>();
    // PackyAPI 千问 / 智谱清言 / Kimi / 元宝同理；Packy:Worker:Enabled=false 时四个都跳过（已创建的任务保持 pending）。
    if (packyWorkerEnabled)
    {
        builder.Services.AddHostedService<PackyQwenTaskWorker>();
        builder.Services.AddHostedService<PackyGlmTaskWorker>();
        builder.Services.AddHostedService<PackyKimiTaskWorker>();
        builder.Services.AddHostedService<PackyYuanbaoTaskWorker>();
    }
    builder.Services.AddHostedService<CloroKeyCreditsWorker>();
    builder.Services.AddHostedService<CollectionScheduleWorker>();
    // App 渠道的截止处理（design 4.3）与创建 App 周期任务的计划 Worker 注册在一起，完整模式和 MonitoringOnly 模式都运行。
    builder.Services.AddHostedService<AppDeadlineWorker>();
    // 公开榜单（迁移 076）：每 5 分钟到点建新一期、发起采集并计算；PublicRanking:Worker:Enabled 默认 false（不注册）。
    // 表不存在时记一条警告并停止本任务，其他后台任务不受影响。配置无效（时区、采集时刻、门槛）时启动失败。与 API 必须同批发布。
    builder.Services.AddOptions<PublicRankingOptions>().Bind(builder.Configuration.GetSection(PublicRankingOptions.SectionName))
        .Validate(options => options.IsValid(), "PublicRanking 配置无效：时区、采集时刻（HH:mm）、等待小时数、样本量门槛、申诉邮箱或限流取值超出范围。")
        .ValidateOnStart();
    builder.Services.AddSingleton<IPublicRankingCollector, PublicRankingCollector>();
    if (builder.Configuration.GetValue<bool?>($"{PublicRankingOptions.SectionName}:Worker:Enabled") ?? false)
        builder.Services.AddHostedService<PublicRankingWorker>();
    builder.Services.AddHostedService<AnalysisWorker>();
    if (builder.Configuration.GetValue<bool?>("Reputation:Worker:Enabled") ?? false)
        builder.Services.AddHostedService<ReputationSentimentWorker>();
    // 识别配置或识别器版本变化后自动全站重算；AnalysisRebuild:Enabled=false 时不注册，恢复手动发起。
    builder.Services.Configure<AnalysisRebuildOptions>(builder.Configuration.GetSection("AnalysisRebuild"));
    if (builder.Configuration.GetValue<bool?>("AnalysisRebuild:Enabled") ?? true)
        builder.Services.AddHostedService<AnalysisRebuildWorker>();
}

var host = builder.Build();
// 启动时即计算网页读取 fake-ip 开关：开发环境生效时记录一行信息日志，非开发环境误配时记录警告。
host.Services.GetRequiredService<ArticleSourceAddressPolicy>();
if (reconcileRunId is { } runId)
{
    var count = await host.Services.GetRequiredService<ICloroVisibilityStore>().RecoverTimedOutTasksAsync(runId);
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CloroRecovery")
        .LogInformation("Requeued {Count} timed-out Cloro tasks in run {RunId} for external status reconciliation.", count, runId);
    return;
}
await host.RunAsync();
