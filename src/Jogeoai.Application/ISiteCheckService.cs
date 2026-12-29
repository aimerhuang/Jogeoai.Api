using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>首页的官网 AI 可读性诊断：读取公开网页，先按固定规则检查技术基础，再由模型分析内容。返回的都是公开内容：进行中只有阶段和计数，已保存的完整诊断只有锁定版。</summary>
public interface ISiteCheckService
{
    /// <summary>发起检测，或加入同一网站正在进行、刚完成的检测；立即返回当前进度。</summary>
    /// <param name="url">访客填写的地址，可以不带协议。</param>
    /// <param name="client">访客地址，用于每日内容分析名额；无法确定时为空。</param>
    /// <param name="cancellationToken">只取消排队等待，不影响已经开始的检测。</param>
    /// <exception cref="CollectorStoreException">未开放（404）、地址无效（400）或同时检测的人太多（429）。</exception>
    Task<SiteCheckView> StartAsync(string? url, string? client, CancellationToken cancellationToken);

    /// <summary>读取进度或结果；内存里没有时读保存 7 天的快照。编号不存在或已过期时为空。</summary>
    /// <param name="id">检测编号。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SiteCheckView?> GetAsync(Guid id, CancellationToken cancellationToken);
}
