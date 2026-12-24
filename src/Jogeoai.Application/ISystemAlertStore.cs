using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>系统告警（迁移 095 system_alerts）的写入、查询与处理。查询与处理只供系统管理员接口调用，授权在 Controller 里完成。</summary>
public interface ISystemAlertStore
{
    /// <summary>
    /// 合并写入一批告警：同类只有一行，累加次数；已处理的告警在处理之后再次发生时改回未处理。
    /// 迁移 095 未执行时返回 false，不写入。
    /// </summary>
    /// <param name="item">合并后的同类告警。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> RecordAsync(SystemAlertBatchItem item, CancellationToken cancellationToken = default);

    /// <summary>按最近发生时间倒序分页查询。</summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SystemAlertPage> ListAsync(SystemAlertQuery query, CancellationToken cancellationToken = default);

    /// <summary>未处理告警的数量。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SystemAlertSummary> SummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>标记已处理或重新打开，同事务写后台审计；状态没有变化时不写。告警不存在时返回 404 SYSTEM_ALERT_NOT_FOUND。</summary>
    /// <param name="id">告警标识。</param>
    /// <param name="request">目标状态与说明。</param>
    /// <param name="actor">执行操作的系统管理员。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<SystemAlertView> SetStatusAsync(Guid id, SystemAlertStatusRequest request, AdminActor actor, CancellationToken cancellationToken = default);
}

/// <summary>记录系统告警。实现只做内存操作，不抛异常、不等待数据库，因此可以在用户请求里调用。</summary>
public interface ISystemAlertRecorder
{
    /// <summary>记录一次告警。</summary>
    /// <param name="signal">告警内容。</param>
    void Record(SystemAlertSignal signal);
}
