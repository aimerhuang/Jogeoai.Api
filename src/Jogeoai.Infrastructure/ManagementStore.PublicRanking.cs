using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class ManagementStore
{
    /// <summary>
    /// 在公开榜单租户的采集用品牌下新建一条提问（迁移 076），返回提问标识。写法同 <see cref="CreateFreeCheckSubjectsAsync"/>：
    /// 直接调用提问的插入逻辑，不经过套餐的提问数上限（榜单租户没有订阅）。同一品牌下未归档的提问内容重复时抛出 409 PROMPT_DUPLICATE。
    /// 调用方持有榜单行锁并在自己的事务内调用。
    /// </summary>
    internal static Task<Guid> CreatePublicRankingPromptAsync(MySqlConnection connection, MySqlTransaction transaction, Guid tenantId,
        Guid siteId, string content, CancellationToken cancellationToken)
        => InsertPrompt(connection, transaction, tenantId, siteId, new PromptWrite(content, "zh-CN"), cancellationToken);
}
