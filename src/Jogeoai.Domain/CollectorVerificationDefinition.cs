namespace Jogeoai.Domain;

/// <summary>
/// 安卓网页自动验证题的系统租户（迁移 071 的种子）。安卓网页采集已于 2026-12-11 下线，验证题不再产生；
/// 这里只保留租户标识，供分析入队、全渠道统计和文章监控继续排除 071 留下的历史验证数据。
/// </summary>
public static class CollectorVerificationDefinition
{
    /// <summary>承载全部历史验证题的系统租户。</summary>
    public static readonly Guid TenantId = Guid.Parse("e01a0710-0000-4000-8000-000000000071");
}
