using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>系统管理员维护的全局官网文章分类，需要迁移 065。</summary>
public interface IBlogCategoryStore
{
    /// <summary>按导航顺序返回所有分类及文章数。</summary>
    Task<IReadOnlyList<BlogCategoryView>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>创建分类，返回保存后的字段和版本。</summary>
    Task<BlogCategoryView> CreateAsync(BlogCategorySaveRequest request, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>完整替换分类，已发布文章引用的分类禁止修改地址段。</summary>
    Task<BlogCategoryView> UpdateAsync(Guid id, BlogCategorySaveRequest request, Guid actor, CancellationToken cancellationToken = default);

    /// <summary>删除分类，任意文章引用时返回冲突。</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
