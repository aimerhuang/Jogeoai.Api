using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>租户内品牌、竞品、Prompt 和采集选择的持久化合同。</summary>
public interface IManagementStore
{
    /// <summary>在单一事务中保存引导内容与所选的采集频率并完成引导；重复提交不会重复创建，也不改频率。</summary>
    Task<OnboardingCompletionView> CompleteOnboardingAsync(Guid tenantId, Guid siteId,
        OnboardingCompletionRequest request, CancellationToken cancellationToken = default);

    /// <summary>建立品牌或绑定已有 Site。</summary>
    Task<BrandView> CreateBrandAsync(Guid tenantId, BrandWrite request, CancellationToken cancellationToken = default);
    /// <summary>获取品牌。</summary>
    Task<BrandView?> GetBrandAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>列出租户品牌。</summary>
    Task<CursorPage<BrandView>> ListBrandsAsync(Guid tenantId, string? cursor, int limit, CancellationToken cancellationToken = default);
    /// <summary>按版本修改或归档品牌。</summary>
    Task<BrandView> UpdateBrandAsync(Guid tenantId, Guid siteId, BrandPatch request, CancellationToken cancellationToken = default);
    /// <summary>
    /// 添加一个附加域名（与 PATCH 品牌只改 additionalDomains 同一写入路径：版本校验、主体冲突、递增主体配置版本），
    /// 并在同一事务中按新域名集合重算本品牌全部发布链接的 ownership_match；可选备注写入 089 备注表（未迁移时忽略）。
    /// </summary>
    Task<OwnedDomainWriteResult> AddOwnedDomainAsync(Guid tenantId, Guid siteId, OwnedDomainCreateRequest request,
        CancellationToken cancellationToken = default);
    /// <summary>删除一个附加域名（主域名返回 400 PRIMARY_DOMAIN_LOCKED），同时删除其备注，并在同一事务中重算 ownership_match。</summary>
    Task<OwnedDomainWriteResult> RemoveOwnedDomainAsync(Guid tenantId, Guid siteId, string domain, uint? expectedVersion,
        CancellationToken cancellationToken = default);
    /// <summary>保存或清空自有域名（主域名或附加域名）的备注，不改变主体配置版本；089 未迁移时返回 503。</summary>
    Task<OwnedDomainNoteView> SetOwnedDomainNoteAsync(Guid tenantId, Guid siteId, string domain, string? note,
        CancellationToken cancellationToken = default);
    /// <summary>建立竞品。</summary>
    Task<CompetitorView> CreateCompetitorAsync(Guid tenantId, Guid siteId, CompetitorWrite request, CancellationToken cancellationToken = default);
    /// <summary>列出竞品。</summary>
    Task<CursorPage<CompetitorView>> ListCompetitorsAsync(Guid tenantId, Guid siteId, string? cursor, int limit, CancellationToken cancellationToken = default);
    /// <summary>修改或归档竞品。</summary>
    Task<CompetitorView> UpdateCompetitorAsync(Guid tenantId, Guid siteId, Guid competitorId, CompetitorPatch request, CancellationToken cancellationToken = default);
    /// <summary>建立标签。</summary>
    Task<TagView> CreateTagAsync(Guid tenantId, Guid siteId, TagWrite request, CancellationToken cancellationToken = default);
    /// <summary>列出标签。</summary>
    Task<CursorPage<TagView>> ListTagsAsync(Guid tenantId, Guid siteId, string? cursor, int limit, CancellationToken cancellationToken = default);
    /// <summary>修改或归档标签。</summary>
    Task<TagView> UpdateTagAsync(Guid tenantId, Guid siteId, Guid tagId, TagPatch request, CancellationToken cancellationToken = default);
    /// <summary>建立 Prompt。</summary>
    Task<PromptView> CreatePromptAsync(Guid tenantId, Guid siteId, PromptWrite request, CancellationToken cancellationToken = default);
    /// <summary>读取 Prompt。includeDomesticEligibility 只由提问管理的查询接口传 true：此时已开放 App 渠道的租户会带上 appEligibility；其他调用方得到的视图不含该字段。</summary>
    Task<PromptView?> GetPromptAsync(Guid tenantId, Guid siteId, Guid promptId, CancellationToken cancellationToken = default,
        bool includeDomesticEligibility = false);
    /// <summary>读取品牌 Prompt 的全量数量摘要。</summary>
    Task<PromptSummaryView> SummarizePromptsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>分页列出 Prompt。includeDomesticEligibility 只由提问管理的列表接口传 true：此时已开放 App 渠道的租户的每条提问会带上 appEligibility；其他调用方得到的视图不含该字段。</summary>
    Task<CursorPage<PromptView>> ListPromptsAsync(Guid tenantId, Guid siteId, string? search, Guid? tagId, string? cursor, int limit,
        CancellationToken cancellationToken = default, Guid? groupId = null, bool ungrouped = false, bool includeDomesticEligibility = false);
    /// <summary>修改 Prompt 并保留历史版本。</summary>
    Task<PromptView> UpdatePromptAsync(Guid tenantId, Guid siteId, Guid promptId, PromptPatch request, CancellationToken cancellationToken = default);
    /// <summary>统计品牌的提问分组数。</summary>
    Task<int> CountPromptGroupsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>分页列出现有 Prompt 的分组及筛选后的数量。</summary>
    Task<PromptGroupPage> ListPromptGroupsAsync(Guid tenantId, Guid siteId, string? search, Guid? tagId, string? cursor, int limit,
        CancellationToken cancellationToken = default);
    /// <summary>创建 Prompt 分组。</summary>
    Task<PromptGroupView> CreatePromptGroupAsync(Guid tenantId, Guid siteId, PromptGroupWrite request,
        CancellationToken cancellationToken = default);
    /// <summary>按配置版本修改 Prompt 分组名称。</summary>
    Task<PromptGroupView> UpdatePromptGroupAsync(Guid tenantId, Guid siteId, Guid groupId, PromptGroupPatch request,
        CancellationToken cancellationToken = default);
    /// <summary>预览 Prompt 批量导入。</summary>
    Task<PromptImportPreviewView> PreviewImportAsync(Guid tenantId, Guid siteId, IReadOnlyList<PromptImportRow> rows, CancellationToken cancellationToken = default);
    /// <summary>幂等提交 Prompt 批量导入或批量创建；<paramref name="platformKeys"/> 为本次新建提问统一的平台范围（平台标识），省略或包含全部已启用平台为 all。</summary>
    Task<PromptImportResult> ImportAsync(Guid tenantId, Guid siteId, IReadOnlyList<PromptImportRow> rows, string idempotencyKey,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? platformKeys = null);
    /// <summary>
    /// 查询 Provider 目标目录。App 行只在给出 <paramref name="tenantId"/> 且该租户已开放 App 渠道（在 Collector:AppTenantIds 名单内，或 AppChannel:OpenToAllTenants 开启）时返回；
    /// 不给租户时目录不含 App 行。
    /// </summary>
    Task<IReadOnlyList<CollectionTargetView>> GetTargetCatalogAsync(CancellationToken cancellationToken = default, Guid? tenantId = null);
    /// <summary>可监控的 AI 平台目录：每个平台一项，暂不可用的也返回；全系统停用或套餐不含的模型不返回。</summary>
    Task<CollectionPlatformCatalogView> GetPlatformCatalogAsync(Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>读取品牌的平台级监控配置。</summary>
    Task<SitePlatformsView> GetSitePlatformsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>
    /// 整组替换品牌的平台级监控配置，并把品牌标为单独配置。新启用暂不可用的平台返回 400 PLATFORM_UNAVAILABLE；旧配置还没有转换（迁移 094）时
    /// 启用国内平台返回 503 PLATFORM_CONVERSION_PENDING。响应附带国内平台的立即采集结果（品牌还没有开始监控时为空）。
    /// </summary>
    Task<SitePlatformsView> PutSitePlatformsAsync(Guid tenantId, Guid siteId, SitePlatformsWrite request, CancellationToken cancellationToken = default);
    /// <summary>预估用：把平台草稿按保存的规则展开成保存后启用的存储行，不检查可用性，不写入。</summary>
    Task<IReadOnlyList<SiteTargetWrite>> ExpandSitePlatformsAsync(Guid tenantId, Guid siteId, IReadOnlyList<SitePlatformWrite> platforms,
        CancellationToken cancellationToken = default);
    /// <summary>品牌恢复跟随团队默认监控配置（<see cref="FollowTeamDefaultAsync"/>），返回平台级配置；旧配置还没有转换时返回 503。</summary>
    Task<SitePlatformsView> FollowTeamDefaultPlatformsAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request,
        CancellationToken cancellationToken = default);
    /// <summary>按平台保存团队默认监控配置，规则同品牌配置，并同步到跟随的品牌；旧配置还没有转换时返回 503。</summary>
    Task<TeamMonitoringConfigView> PutTeamPlatformsAsync(Guid tenantId, Guid userId, TeamMonitoringPlatformsWrite request,
        CancellationToken cancellationToken = default);
    /// <summary>影响预估用：把团队平台草稿展开成单元格，并按每个启用且跟随的品牌物化为站点目标。只读。</summary>
    Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamPlatformsForFollowersAsync(Guid tenantId,
        IReadOnlyList<SitePlatformWrite> platforms, CancellationToken cancellationToken = default);
    /// <summary>读取站点的存储目标行（内部使用；对外用 <see cref="GetSitePlatformsAsync"/>）。</summary>
    Task<SiteTargetsView> GetSiteTargetsAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>
    /// 替换站点目标集合。<paramref name="markIndividual"/> 为 true（公开的品牌目标保存）时，同一事务内把品牌标为单独配置
    /// （不再跟随团队默认监控配置）；内部调用（首次开启监控写入默认目标）保持 false，不改跟随标记。迁移 048 未部署时忽略该标记。
    /// </summary>
    Task<SiteTargetsView> PutSiteTargetsAsync(Guid tenantId, Guid siteId, SiteTargetsWrite request, CancellationToken cancellationToken = default,
        bool markIndividual = false);
    /// <summary>
    /// 读取团队默认监控配置及团队内启用品牌的跟随状态；从未保存时版本为 0，单元格取主品牌（团队内最早创建的启用品牌）当前启用的监控单元格，
    /// 主品牌没有时为虚拟基线（见 DefaultSource）。返回值的 CanEdit 恒为 false，由调用方按角色填写。
    /// </summary>
    Task<TeamMonitoringConfigView> GetTeamMonitoringConfigAsync(Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>按版本保存团队默认监控配置的单元格（内部使用；对外用 <see cref="PutTeamPlatformsAsync"/>），并在同一事务内同步到所有启用且跟随的品牌（各品牌目标配置版本加 1）。</summary>
    Task<TeamMonitoringConfigView> PutTeamMonitoringConfigAsync(Guid tenantId, Guid userId, TeamMonitoringConfigWrite request,
        CancellationToken cancellationToken = default, IReadOnlySet<string>? stoppedPlatforms = null);
    /// <summary>品牌恢复跟随团队默认监控配置：可监控目标立即替换为有效团队默认配置（已保存 → 主品牌 → 基线，物化到该品牌），并标为跟随。</summary>
    Task<SiteTargetsView> FollowTeamDefaultAsync(Guid tenantId, Guid siteId, FollowTeamDefaultRequest request,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// 首次开启监控用：品牌跟随且没有启用的可监控目标时，返回有效团队默认配置（已保存 → 主品牌 → 系统基线，与 GET /team/monitoring-config
    /// 显示的平台相同）按该品牌物化的目标；系统基线按租户目录生成（每个可用平台一份），频率为该品牌引导里确认的频率（没有选择时 1天1次），为空时返回空列表。
    /// 已保存的或主品牌的配置里没有任何平台可用时返回 503 MONITORING_PROVIDER_UNAVAILABLE，不改用系统基线。
    /// 品牌不跟随、已有启用目标或迁移 048 未部署时返回 null，调用方按同一基线规则（PromptMonitoringDefaults.Targets）写入。只读。
    /// </summary>
    Task<IReadOnlyList<SiteTargetWrite>?> MaterializeTeamDefaultAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default);
    /// <summary>影响预估用：校验草稿单元格（与保存相同，但不因超过 20 个报错），并按每个启用且跟随的品牌物化为站点目标。只读。</summary>
    Task<IReadOnlyList<TeamMonitoringBrandTargets>> MaterializeTeamCellsForFollowersAsync(Guid tenantId,
        IReadOnlyList<TeamMonitoringCellWrite> cells, CancellationToken cancellationToken = default);
    /// <summary>固定 Prompt 与目标集合并创建采集规模预览。</summary>
    Task<CollectionPreviewView> CreatePreviewAsync(Guid tenantId, Guid siteId, CollectionSelection selection, CancellationToken cancellationToken = default);
    /// <summary>解析采集选择，验证预览并返回不可变的固定集合。</summary>
    Task<(IReadOnlyList<Guid> PromptIds, IReadOnlyList<CloroVisibilityTarget> Targets, int SampleCount)> ResolveRunAsync(Guid tenantId, Guid siteId,
        CollectionSelection selection, Guid? previewId, CancellationToken cancellationToken = default);
}
