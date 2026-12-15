using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>团队邀请码与邀请注册记录（迁移 082）。</summary>
public interface IReferralStore
{
    /// <summary>读取团队邀请概况；团队还没有邀请码时生成一个（并发安全，结果不变）。</summary>
    /// <param name="tenantId">邀请方团队。</param>
    /// <param name="userId">当前用户，记为邀请码创建人。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ReferralSummaryView> GetSummaryAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>分页读取通过本团队邀请码注册的记录，按注册时间倒序。</summary>
    /// <param name="tenantId">邀请方团队。</param>
    /// <param name="cursor">上一页返回的游标；首页为空。</param>
    /// <param name="limit">每页条数，1–100。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ReferralInvitationPage> ListInvitationsAsync(Guid tenantId, string? cursor, int limit, CancellationToken cancellationToken = default);
}
