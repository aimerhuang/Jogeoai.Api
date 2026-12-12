namespace Jogeoai.Infrastructure;

/// <summary>
/// 租户用量的计数条件与「生效套餐」表达式的唯一出处。套餐上限守卫（<see cref="SubscriptionLimitGuard"/>）、
/// 订阅视图（<c>SubscriptionStore.BuildViewAsync</c>）和后台租户列表（<see cref="AdminTenantStore"/>）都引用这里的片段，
/// 所以「上限按什么数」和「列表里显示的用量」不会各算各的。片段全部是编译期常量，不拼接任何外部输入。
/// </summary>
internal static class TenantUsageSql
{
    /// <summary>库时钟。上限守卫用它判断套餐是否已到期。</summary>
    internal const string DatabaseClock = "UTC_TIMESTAMP(6)";

    /// <summary>活跃品牌：作用于 <c>sites</c> 的行（不带表别名）。</summary>
    internal const string ActiveBrand = "status = 'active'";

    /// <summary>占用名额的成员（含所有者）：作用于 <c>tenant_members</c> 的行（不带表别名）。</summary>
    internal const string SeatedMember = "status IN ('active','invited')";

    /// <summary>活跃提问所用的表与别名：<c>p</c> 是提问，<c>s</c> 是它所属的品牌。</summary>
    internal const string PromptsWithBrand = "prompts p JOIN sites s ON s.id = p.site_id";

    /// <summary>活跃提问：启用、未归档且所属品牌 active。别名见 <see cref="PromptsWithBrand"/>。</summary>
    internal const string ActivePrompt = "s.status = 'active' AND p.enabled = TRUE AND p.archived_at IS NULL";

    /// <summary>
    /// 生效套餐编码：付费套餐已到期但尚未被 Worker 降级时按免费体验版计算。<c>s</c> 是 <c>tenant_subscriptions</c> 的别名。
    /// </summary>
    /// <param name="now">
    /// 「现在」的 SQL 写法，只能传代码里的固定文本：<see cref="DatabaseClock"/>，或调用方自己绑定的参数名（如 <c>@now</c>）。
    /// </param>
    internal static string EffectivePlan(string now)
        => $"IF(s.expires_at IS NOT NULL AND s.expires_at <= {now}, 'free_trial', s.plan_code)";
}
