using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 国内平台主备设置与切换时刻的读取和修改（迁移 093，/api/v1/admin/platform-routes），只供系统管理员接口调用。设置只追加版本，修改从各品牌的
/// 下一轮起生效，在途任务按生成时记下的主备执行。未执行 093 时全部方法返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。
/// </summary>
public interface IPlatformRouteStore
{
    /// <summary>全部平台的当前设置、两个渠道此刻的状态与切换时刻。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PlatformRouteListView> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改一个平台的主备设置并返回它的新视图。未知平台 404 PLATFORM_NOT_FOUND；主备相同 400 ROUTE_CHANNEL_SAME；改动到的渠道入口停用
    /// 400 ROUTE_ENTRY_DISABLED、采集方式开关关闭 400 ROUTE_CHANNEL_SWITCH_OFF（没有改动的渠道不校验）；版本过期 409 PLATFORM_ROUTE_CONFLICT。
    /// 与当前设置相同时不写入；实际修改在同一事务里写一条后台审计（collection_route.set）。
    /// </summary>
    /// <param name="platformKey">平台代码。</param>
    /// <param name="request">新的设置。</param>
    /// <param name="actor">执行操作的系统管理员。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PlatformRouteView> UpdateAsync(string platformKey, PlatformRouteUpdateRequest request, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改切换时刻。不是 1–12 的整数 400 INVALID_SWITCH_HOURS；版本过期 409 PLATFORM_ROUTE_CONFLICT。与当前设置相同时不写入；
    /// 实际修改在同一事务里写一条后台审计（collection_route_settings.set）。
    /// </summary>
    /// <param name="request">新的切换时刻。</param>
    /// <param name="actor">执行操作的系统管理员。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PlatformRouteSettingsView> UpdateSettingsAsync(PlatformRouteSettingsUpdateRequest request, AdminActor actor, CancellationToken cancellationToken = default);
}

/// <summary>国内平台主备渠道的观察指标（PRD 5.2）：近 7 天的成功率、引用合格率、重复发题、备用补采占比，以及切换时刻前的产能。只读，不加锁。</summary>
public interface IPlatformRouteMetricsQuery
{
    /// <summary>读取全部平台的指标；未执行 093 时返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PlatformRouteMetricsView> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>引用判定明细（PRD 4.4「后台可查看」）：每次采集尝试一行，不含管理员测试运行与回答正文。只读，不加锁。</summary>
public interface ICitationCheckQuery
{
    /// <summary>
    /// 按领取时间倒序的游标分页。缺少平台、渠道或结论取值错误、时间范围不成立或超过 31 天返回 400 INVALID_QUERY；未知平台 404 PLATFORM_NOT_FOUND；
    /// limit 与游标错误为 400 INVALID_LIMIT、INVALID_CURSOR；未执行 093 时返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CitationCheckPage> ListAsync(CitationCheckQueryOptions query, CancellationToken cancellationToken = default);
}
