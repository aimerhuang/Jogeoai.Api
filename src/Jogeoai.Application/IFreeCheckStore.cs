using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>首页免费体检的名额、建单与首次认领。</summary>
public interface IFreeCheckStore
{
    /// <summary>按当前日期和可信访客来源查询可用平台与剩余名额。</summary>
    Task<FreeCheckAvailability> AvailabilityAsync(string? clientIp, CancellationToken ct);

    /// <summary>在同一事务内占用名额并创建 App 采集任务。</summary>
    Task<FreeCheckCreated> CreateAsync(FreeCheckInput input, string? clientIp, CancellationToken ct);

    /// <summary>记录首个凭有效会话认领此报告的用户，重复请求幂等。</summary>
    Task ClaimAsync(string token, Guid userId, CancellationToken ct);
}

/// <summary>按报告令牌读取生成状态或体检简报。</summary>
public interface IFreeCheckReportService
{
    /// <summary>仅当请求具备已验证的会话时返回全文和完整引用。</summary>
    Task<FreeCheckResult> GetAsync(string token, bool unlocked, CancellationToken ct);
}
