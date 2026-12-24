using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>计划管理、到期领取与崩溃恢复的应用层契约。</summary>
public interface ICollectionScheduleStore
{
    /// <summary>
    /// 创建自定义计划；未指定启用时默认为关闭。名称为系统保留名称（每日监控主计划、已停用的凌晨计划）时返回 409 SCHEDULE_NAME_RESERVED，
    /// App 采集计划名称返回 400 INVALID_SCHEDULE_NAME；站点的自定义计划数量达到上限时返回 409 SCHEDULE_LIMIT_REACHED。
    /// 公开接口只能调用本方法。
    /// </summary>
    Task<CollectionScheduleView> CreateAsync(CreateCollectionScheduleCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// 创建系统维护的每日监控计划（名称必须是每日监控主计划的保留名称，否则抛出 <see cref="ArgumentException"/>；已停用的凌晨计划不再创建）。
    /// 仅供服务端内部（每日监控服务）调用：不做保留名称与数量上限校验，公开接口不得调用。
    /// </summary>
    Task<CollectionScheduleView> CreateAutomaticPlanAsync(CreateCollectionScheduleCommand command, CancellationToken cancellationToken = default);

    /// <summary>按租户和站点稳定分页列出计划。</summary>
    Task<CursorPage<CollectionScheduleView>> ListAsync(Guid tenantId, Guid siteId,
        string? cursor, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按租户和站点稳定分页列出对外的计划：每日监控合成一条（主计划，没有时为国内平台计划），已停用或已被取代的系统计划不列出。
    /// </summary>
    Task<CursorPage<PlatformScheduleView>> ListPlatformSchedulesAsync(Guid tenantId, Guid siteId,
        string? cursor, int limit, CancellationToken cancellationToken = default);

    /// <summary>一条计划的对外视图；主计划并入品牌的国内平台计划。</summary>
    Task<PlatformScheduleView> DescribeAsync(Guid tenantId, CollectionScheduleView schedule, CancellationToken cancellationToken = default);

    /// <summary>
    /// 把按平台给出的计划选择展开成品牌已启用的采集目标。国内平台只按每日监控采集，返回 400 PLATFORM_MANUAL_RUN_UNSUPPORTED；
    /// 未知平台返回 400 TARGET_NOT_ALLOWED；品牌没有启用的平台返回 404 TARGET_NOT_ENABLED。
    /// </summary>
    Task<CollectionScheduleSelection> ExpandSelectionAsync(Guid tenantId, Guid siteId, PlatformScheduleSelection selection,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改计划；跨租户或不存在时返回 null。每日监控主计划不能改名（409 SCHEDULE_NAME_LOCKED），已停用的凌晨 / App 晚间计划不能修改（400 INVALID_SCHEDULE），
    /// 自定义计划不能改名为它们的保留名称（409 SCHEDULE_NAME_RESERVED）。
    /// </summary>
    Task<CollectionScheduleView?> UpdateAsync(UpdateCollectionScheduleCommand command, CancellationToken cancellationToken = default);

    /// <summary>以数据库行锁领取到期计划，只记录最近时隙和遗漏数。</summary>
    Task<int> MaterializeDueSlotsAsync(DateTimeOffset nowUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>读取尚未关联 Run 的时隙，供 Worker 恢复。</summary>
    Task<IReadOnlyList<PendingCollectionSlot>> GetPendingSlotsAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>锁定一个时隙，按计划启用状态创建或恢复唯一 Run，并关联或跳过该时隙。</summary>
    Task<bool> ProcessSlotAsync(PendingCollectionSlot slot, ICloroVisibilityStore runs, CancellationToken cancellationToken = default);
}

/// <summary>创建计划的应用命令。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="SiteId">站点标识。</param>
/// <param name="Name">计划名称。</param>
/// <param name="Cadence">daily 或 weekly。</param>
/// <param name="DayOfWeek">每周计划的星期日 0 至星期六 6。</param>
/// <param name="LocalTime">当地时刻，格式 HH:mm。</param>
/// <param name="TimeZone">IANA 时区标识。</param>
/// <param name="Selection">固定的 Prompt、Target 与样本数选择。</param>
/// <param name="Enabled">是否立即启用，默认关闭。</param>
public sealed record CreateCollectionScheduleCommand(
    Guid TenantId, Guid SiteId, string Name, string Cadence, int? DayOfWeek,
    string LocalTime, string TimeZone, CollectionScheduleSelection Selection,
    bool Enabled = false);

/// <summary>修改计划的应用命令；null 属性保持原值。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="SiteId">站点标识。</param>
/// <param name="ScheduleId">计划标识。</param>
/// <param name="ExpectedVersion">客户端读取到的配置版本。</param>
/// <param name="Name">新的名称。</param>
/// <param name="Cadence">新的频率。</param>
/// <param name="DayOfWeek">新的每周星期；每日计划自动清空。</param>
/// <param name="LocalTime">新的当地时刻。</param>
/// <param name="TimeZone">新的 IANA 时区。</param>
/// <param name="Selection">新的采集选择。</param>
/// <param name="Enabled">新的启用状态。</param>
public sealed record UpdateCollectionScheduleCommand(
    Guid TenantId, Guid SiteId, Guid ScheduleId, int ExpectedVersion, string? Name = null,
    string? Cadence = null, int? DayOfWeek = null, string? LocalTime = null,
    string? TimeZone = null, CollectionScheduleSelection? Selection = null,
    bool? Enabled = null);
