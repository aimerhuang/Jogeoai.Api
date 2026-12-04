namespace Jogeoai.Domain;

/// <summary>创建或完整替换官网文章分类。</summary>
/// <param name="Slug">地址段，与官网文章使用相同的格式。</param>
/// <param name="Name">分类名称，最多三十字，全局唯一。</param>
/// <param name="Description">分类简介，最多一百六十字。</param>
/// <param name="SeoTitle">搜索引擎标题，最多八十字。</param>
/// <param name="SortOrder">分类导航顺序，较小的值排在前面。</param>
/// <param name="IsVisible">是否在公开页面显示。</param>
/// <param name="ExpectedUpdatedAt">编辑时读取的更新时间，用于检查并发修改。</param>
public sealed record BlogCategorySaveRequest(string Slug, string Name, string? Description = null,
    string? SeoTitle = null, int SortOrder = 0, bool IsVisible = true, DateTimeOffset? ExpectedUpdatedAt = null);

/// <summary>后台分类及其使用情况。</summary>
/// <param name="Id">分类标识。</param>
/// <param name="Slug">地址段。</param>
/// <param name="Name">分类名称。</param>
/// <param name="Description">分类简介。</param>
/// <param name="SeoTitle">搜索引擎标题。</param>
/// <param name="SortOrder">导航顺序。</param>
/// <param name="IsVisible">是否公开显示。</param>
/// <param name="ArticleCount">所有状态的文章数。</param>
/// <param name="PublishedCount">当前已发布文章数。</param>
/// <param name="SlugLocked">当前已有已发布文章，地址段锁定。</param>
/// <param name="CreatedAt">创建时间。</param>
/// <param name="UpdatedAt">更新时间和并发版本。</param>
public sealed record BlogCategoryView(Guid Id, string Slug, string Name, string Description, string? SeoTitle,
    int SortOrder, bool IsVisible, int ArticleCount, int PublishedCount, bool SlugLocked, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>公开导航、分类页与网站地图使用的可见且非空的分类。</summary>
/// <param name="Id">分类标识。</param>
/// <param name="Slug">地址段。</param>
/// <param name="Name">分类名称。</param>
/// <param name="Description">分类简介。</param>
/// <param name="SeoTitle">搜索引擎标题。</param>
/// <param name="UpdatedAt">分类内已发布文章的最近更新时间。</param>
public sealed record BlogVisibleCategory(Guid Id, string Slug, string Name, string Description, string? SeoTitle,
    DateTimeOffset UpdatedAt);
