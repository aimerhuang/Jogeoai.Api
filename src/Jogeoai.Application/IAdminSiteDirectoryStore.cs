using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台全局品牌目录（仅系统管理员，只读）：跨租户检索品牌及其监控状态、今日检测数和近 24 小时失败标记。
/// 调用方必须先完成系统管理员校验。读取不加锁，各列不要求来自同一个快照。
/// </summary>
public interface IAdminSiteDirectoryStore
{
    /// <summary>
    /// 按品牌创建时间倒序分页查询品牌（不含已删除租户的品牌，冻结租户的品牌照常返回）。参数非法时抛出 400：
    /// limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR，其余（q 超过 200 字符、status 取值非法）为 INVALID_QUERY。
    /// </summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminSitePage> ListAsync(AdminSiteListQuery query, CancellationToken cancellationToken = default);
}
