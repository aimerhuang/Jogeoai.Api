namespace Jogeoai.Domain;

/// <summary>
/// 租户状态（<c>tenants.status</c>）的取值。该列没有数据库约束，状态只由后台的冻结 / 恢复接口写入；
/// 读取端只认 <see cref="Active"/> 和 <see cref="Frozen"/>，其他值按历史行为处理（成员看不到该团队）。
/// </summary>
public static class TenantStatuses
{
    /// <summary>正常。</summary>
    public const string Active = "active";

    /// <summary>已冻结（只读冻结）：成员照常登录和查看，租户侧写操作与自动监控时隙被拒绝或跳过。</summary>
    public const string Frozen = "frozen";

    /// <summary>后台可以互相切换的状态，也是成员能看到团队的状态。</summary>
    public static IReadOnlyList<string> Switchable { get; } = [Active, Frozen];

    /// <summary>是否为后台可以切换的状态（区分大小写，均为小写）。</summary>
    /// <param name="value">租户状态。</param>
    public static bool IsSwitchable(string? value) => value is Active or Frozen;

    /// <summary>是否为冻结状态（区分大小写）。</summary>
    /// <param name="value">租户状态。</param>
    public static bool IsFrozen(string? value) => string.Equals(value, Frozen, StringComparison.Ordinal);
}

/// <summary>租户冻结对租户侧的固定契约：错误码、文案和时隙跳过说明。冻结原因不向租户侧返回。</summary>
public static class TenantFreeze
{
    /// <summary>冻结租户的成员调用租户侧写接口时的错误码（403）；也是冻结期间被跳过的监控时隙的说明码。</summary>
    public const string Code = "TENANT_FROZEN";

    /// <summary>租户侧看到的固定文案。</summary>
    public const string Message = "团队已被冻结，暂时无法进行修改，请联系客服";

    /// <summary>冻结期间被跳过的监控时隙的说明。</summary>
    public const string SlotMessage = "团队已冻结，本时隙未提交，也未预留积分。";

    /// <summary>构造 403 <see cref="Code"/> 业务异常，文案固定为 <see cref="Message"/>。</summary>
    public static CollectorStoreException Error() => new(Code, Message, 403);
}

/// <summary>内部流程使用的系统租户：没有成员和订阅记录，不能冻结，也不能做成员操作。</summary>
public static class SystemTenants
{
    /// <summary>全部系统租户：首页免费体检租户（迁移 059）、网页采集验证题租户（迁移 071）与公开榜单租户（迁移 076）。</summary>
    public static IReadOnlyList<Guid> All { get; } =
        [FreeCheckDefinition.TenantId, CollectorVerificationDefinition.TenantId, PublicRankingDefinition.TenantId];

    /// <summary>是否为系统租户。</summary>
    /// <param name="tenantId">租户标识。</param>
    public static bool IsSystem(Guid tenantId)
        => tenantId == FreeCheckDefinition.TenantId || tenantId == CollectorVerificationDefinition.TenantId
            || tenantId == PublicRankingDefinition.TenantId;
}
