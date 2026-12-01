using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>全局引用来源域名类型字典（表 <c>citation_domain_types</c>，迁移 034）。</summary>
public interface ICitationDomainTypeStore
{
    /// <summary>读取整个字典并建立索引；实现可在短时间内缓存。</summary>
    /// <param name="cancellationToken">取消请求令牌。</param>
    Task<CitationDomainTypeIndex> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>读取含网站细类的完整字典；缺少分类列时返回投影未迁移错误。</summary>
    /// <param name="forceRefresh">签发新快照或已绑定的摘要与缓存不一致时，读取最新规则。</param>
    /// <param name="cancellationToken">取消请求令牌。</param>
    Task<CitationDomainTypeIndex> LoadWebsiteCategoriesAsync(bool forceRefresh, CancellationToken cancellationToken = default);
}
