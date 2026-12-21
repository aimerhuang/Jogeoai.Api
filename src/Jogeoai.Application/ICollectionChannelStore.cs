using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 采集渠道全局开关（迁移 060 / 062 / 091 的 collection_channel_switches）的管理读写。运行侧的读取（含 057 模型开关的叠加判定）统一经
/// <see cref="IModelVisibilityStore.GetExclusionAsync"/>；本存储写入后使同一进程缓存失效。表已存在但缺行时按
/// <see cref="CollectionChannelRules.EnabledWhenMissing"/>（国内 API 与网页采集关闭，其余开启）；未执行迁移时读取视同所有渠道都开启，
/// 管理读写抛 503 <see cref="CollectionChannelRules.SchemaNotMigratedCode"/>。
/// </summary>
public interface ICollectionChannelStore
{
    /// <summary>列出已迁移渠道的开关、最后修改人与时间，以及已启用该渠道目标的活动品牌数（cloro_android 需 062，web 需 091）；未迁移 060 时 503。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CollectionChannelListView> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 开启或关闭一个渠道并返回新视图。未知渠道 404 <see cref="CollectionChannelRules.ChannelNotFoundCode"/>；
    /// <paramref name="expectedUpdatedAt"/> 与当前最后修改时间不一致时 409 <see cref="CollectionChannelRules.VersionConflictCode"/>；未迁移 060 时 503；
    /// web 在未执行 091 时 503 <see cref="CollectionChannelRules.WebSchemaNotMigratedCode"/>，cloro_android 在未执行 062 时 503。
    /// </summary>
    /// <param name="channel">渠道代码：api、app、cloro_android 或 web。</param>
    /// <param name="enabled">是否开启。</param>
    /// <param name="expectedUpdatedAt">可选的预期最后修改时间。</param>
    /// <param name="actor">操作的系统管理员上下文；开关实际变化时在同一事务内写一条后台审计记录，提交相同值不写。</param>
    /// <param name="reason">修改原因（可选），最多 500 字符。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<CollectionChannelView> SetAsync(string channel, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
        string? reason, CancellationToken cancellationToken = default);
}
