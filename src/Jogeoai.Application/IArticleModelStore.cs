using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 文章写作模型列表（迁移 058 article_model_settings）：后台管理读写与运行侧按优先级读取。文章写作（含旧向导）、结构提取与智能微调
/// 按列表依次尝试，失败时改用下一个模型；阶段 4 联网搜索不使用本列表，继续读取 deepseek-article 研究配置。
/// 未执行 058 时，运行侧读取退回 deepseek-article 单一配置（行为同升级前），管理读写抛出 503
/// <see cref="ArticleModelRules.SchemaNotMigratedCode"/>。
/// </summary>
public interface IArticleModelStore
{
    /// <summary>按优先级、创建时间列出全部文章模型（不含 API Key）；未迁移时 503。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<ArticleModelView>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>新增模型：字段无效 400、重名 409、已满 10 个 409；未迁移时 503。</summary>
    /// <param name="write">写入请求。</param>
    /// <param name="actor">操作的系统管理员。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ArticleModelView> CreateAsync(ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>修改模型：API Key 留空时保留原值；不存在 404、重名 409；未迁移时 503。</summary>
    /// <param name="id">模型标识。</param>
    /// <param name="write">写入请求。</param>
    /// <param name="actor">操作的系统管理员。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<ArticleModelView> UpdateAsync(Guid id, ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>删除模型（硬删除；生成版本只记录模型名文本）：不存在 404；未迁移时 503。</summary>
    /// <param name="id">模型标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 运行侧读取：启用且已配置 API Key 的模型，按优先级、创建时间排序；为空表示文章 Provider 不可用。
    /// 未迁移 058 时退回把 deepseek-article 研究配置映射为单个模型（deepseek-flash、关闭思考）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<ArticleModelConfiguration>> ListUsableAsync(CancellationToken cancellationToken = default);
}
