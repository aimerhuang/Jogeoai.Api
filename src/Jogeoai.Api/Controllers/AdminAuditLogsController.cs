namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台审计日志（只读）：系统管理员的后台写操作（生成 / 作废卡密、指派订阅、修改套餐目录、发积分、模型显示开关、采集渠道开关）
/// 各留一条只追加的记录。仅系统管理员可用：未登录 401、非系统管理员 403；依赖迁移 072，未执行时返回 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
/// 没有任何修改或删除审计记录的接口。
/// </summary>
/// <param name="store">审计日志查询。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/audit-logs")]
public sealed class AdminAuditLogsController(IAdminAuditStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 按写入顺序倒序分页查询后台审计记录；各筛选条件可单独或组合使用。翻页使用上一页返回的 nextCursor，
    /// 翻页过程中新写入的记录不会出现在后续页。参数非法返回 400：limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR，
    /// 时间格式错误或 from 不早于 to 为 INVALID_TIME_RANGE，targetType 不在白名单或只给 targetId 为 INVALID_TARGET_TYPE。
    /// </summary>
    /// <param name="actorUserId">操作人用户标识。</param>
    /// <param name="action">动作码（精确匹配），如 credit.grant、plan_code.revoke、feature_flag.model_visibility.set。</param>
    /// <param name="tenantId">关联租户标识。</param>
    /// <param name="targetType">目标类型：user、tenant、site、credit、subscription、feature_flag、impersonation、plan、plan_code 之一。</param>
    /// <param name="targetId">目标标识（GUID、引擎代码、渠道代码或套餐编码）；只能与 targetType 一起使用。</param>
    /// <param name="from">起始时间（含），ISO 8601 且必须带时区，如 2026-12-01T00:00:00Z。</param>
    /// <param name="to">结束时间（不含），ISO 8601 且必须带时区。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<AdminAuditLogPage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<AdminAuditLogPage>> List([FromQuery] Guid? actorUserId, [FromQuery] string? action,
        [FromQuery] Guid? tenantId, [FromQuery] string? targetType, [FromQuery] string? targetId, [FromQuery] string? from,
        [FromQuery] string? to, [FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(new AdminAuditLogQuery(actorUserId, action, tenantId, targetType, targetId,
            ParseTime(from, "from"), ParseTime(to, "to"), cursor, limit), cancellationToken));
    }

    private static DateTimeOffset? ParseTime(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Length > 64 || !HasExplicitOffset(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
            throw new CollectorStoreException("INVALID_TIME_RANGE", $"{key} 必须是带时区的 ISO 8601 时间，如 2026-12-01T00:00:00Z。", 400);
        return parsed;
    }

    // 只接受显式时区：结尾为 Z，或 ±hh:mm / ±hhmm；不带时区的时间会被按服务器本地时区解释，因此拒绝。
    private static bool HasExplicitOffset(string text)
    {
        if (text.EndsWith('Z') || text.EndsWith('z')) return true;
        static bool Digits(ReadOnlySpan<char> span) => span.Length > 0 && span.IndexOfAnyExceptInRange('0', '9') < 0;
        var tIndex = text.IndexOfAny(['T', 't', ' ']);
        if (tIndex < 0) return false;
        var time = text.AsSpan(tIndex + 1);
        var sign = time.LastIndexOfAny('+', '-');
        if (sign < 0) return false;
        var offset = time[(sign + 1)..];
        return offset.Length == 5 ? offset[2] == ':' && Digits(offset[..2]) && Digits(offset[3..])
            : offset.Length == 4 && Digits(offset);
    }
}
