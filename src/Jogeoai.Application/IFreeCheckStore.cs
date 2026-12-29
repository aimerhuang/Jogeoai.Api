using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>首页免费体检的名额、建单与首次认领。</summary>
public interface IFreeCheckStore
{
    /// <summary>
    /// 不查库的前置检查：入口关闭时抛出 503 FREE_CHECK_DISABLED，发件配置或站点地址缺失时抛出 503 FREE_CHECK_EMAIL_NOT_CONFIGURED。
    /// 在人机验证之前调用，避免白白消耗一次验证。
    /// </summary>
    void EnsureOpen();

    /// <summary>按当前日期和可信访客来源查询可用平台与剩余名额。</summary>
    Task<FreeCheckAvailability> AvailabilityAsync(string? clientIp, CancellationToken ct);

    /// <summary>在同一事务内占用名额（全站、来源、邮箱）、创建 App 采集任务并登记报告邮件。</summary>
    Task<FreeCheckCreated> CreateAsync(FreeCheckInput input, FreeCheckContact contact, string? clientIp, CancellationToken ct);

    /// <summary>记录首个凭有效会话认领此报告的用户，重复请求幂等。</summary>
    Task ClaimAsync(string token, Guid userId, CancellationToken ct);

    /// <summary>
    /// 记录报告就绪后第一次被访客或用户打开的时间，只写一次；未执行迁移 096 或报告不存在时不做任何事。
    /// 只由公开读取接口调用，后台为发信读取报告时不调用。
    /// </summary>
    Task MarkViewedAsync(string token, CancellationToken ct);
}

/// <summary>按报告令牌读取生成状态或体检简报。</summary>
public interface IFreeCheckReportService
{
    /// <summary>仅当请求具备已验证的会话时返回全文和完整引用。</summary>
    Task<FreeCheckResult> GetAsync(string token, bool unlocked, CancellationToken ct);
}
