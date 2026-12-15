using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 进程内的派单信号：本进程里发生了可能让候选变化的事（结果、失败、租约过期处理、绑定或平台恢复、免费体检建单）之后调用，
/// 让候选探测提前一轮。只在 API 进程注册；Worker 不注册，跨进程的变化由固定节奏的探测兜底。
/// </summary>
public interface IAppDispatchSignal
{
    /// <summary>通知候选探测提前执行一轮；没有等待者时什么都不做。不阻塞、不抛出。</summary>
    void Pulse();
}

/// <summary>候选探测的只读查询（迁移 049–053；无事务、不加锁、不写入）。</summary>
public interface IAppCandidateQuery
{
    /// <summary>
    /// 一次聚合探测：先用一条便宜的 EXISTS 判断开放租户里有没有此刻可领的 App 任务，没有时返回 null；有时再用一条查询读出这些节点名下
    /// 可能领到任务的绑定（lease）和可复查的离线绑定（recheck），以及每个平台可领的任务数（上限 64）。
    /// </summary>
    /// <param name="nodeIds">正在等待的节点。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AppCandidateSnapshot?> ProbeAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken = default);
}

/// <summary>一个正在等待的终端请求。</summary>
public sealed class AppCandidateWaiter
{
    private readonly TaskCompletionSource<IReadOnlyList<AppCandidate>> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AppCandidateWaiter(string nodeId, int capacity, IReadOnlyCollection<AppCandidateUnavailable> unavailable)
        => (NodeId, Capacity, Unavailable) = (nodeId, capacity, unavailable);

    /// <summary>节点标识。</summary>
    public string NodeId { get; }

    /// <summary>可接单容量。</summary>
    public int Capacity { get; }

    /// <summary>暂不可用的范围。</summary>
    public IReadOnlyCollection<AppCandidateUnavailable> Unavailable { get; }

    /// <summary>等待结束时得到的提示（空集合表示被新等待替换或进程停止）。</summary>
    public Task<IReadOnlyList<AppCandidate>> Completion => completion.Task;

    /// <summary>以给定提示结束等待；已结束时返回 false。</summary>
    /// <param name="hints">提示。</param>
    public bool TryComplete(IReadOnlyList<AppCandidate> hints) => completion.TrySetResult(hints);
}

/// <summary>
/// 候选等待的进程内登记表（单例，只在 API 进程注册），同时是 <see cref="IAppDispatchSignal"/>。每个节点最多一个在途等待：
/// 同一节点的新等待登记时，旧等待立即以空集合结束。等待期间不持有数据库连接；探测由后台服务按固定节奏或信号进行。
/// </summary>
public sealed class AppCandidateWaitRegistry : IAppDispatchSignal
{
    private readonly object gate = new();
    private readonly Dictionary<string, AppCandidateWaiter> waiters = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim wake = new(0, 1);
    private volatile bool stopping;

    /// <summary>进程正在停止：新等待立即以空集合结束，响应带 retryAfterSeconds。</summary>
    public bool Stopping => stopping;

    /// <summary>当前在途等待数。</summary>
    public int Count { get { lock (gate) return waiters.Count; } }

    /// <summary>登记一个等待；同一节点已有的等待以空集合结束。进程停止时返回已结束的等待。</summary>
    /// <param name="nodeId">令牌对应的节点。</param>
    /// <param name="capacity">可接单容量。</param>
    /// <param name="unavailable">暂不可用的范围。</param>
    public AppCandidateWaiter Register(string nodeId, int capacity, IReadOnlyCollection<AppCandidateUnavailable> unavailable)
    {
        var waiter = new AppCandidateWaiter(nodeId, capacity, unavailable);
        AppCandidateWaiter? replaced;
        lock (gate)
        {
            if (stopping)
            {
                waiter.TryComplete([]);
                return waiter;
            }
            waiters.TryGetValue(nodeId, out replaced);
            waiters[nodeId] = waiter;
        }
        replaced?.TryComplete([]);
        Pulse();
        return waiter;
    }

    /// <summary>注销一个等待（请求结束、超时或客户端断开）；表里已是同一节点的新等待时不动它。</summary>
    /// <param name="waiter">登记时返回的等待。</param>
    public void Unregister(AppCandidateWaiter waiter)
    {
        lock (gate)
            if (waiters.TryGetValue(waiter.NodeId, out var current) && ReferenceEquals(current, waiter)) waiters.Remove(waiter.NodeId);
        waiter.TryComplete([]);
    }

    /// <summary>当前全部等待的快照。</summary>
    public IReadOnlyList<AppCandidateWaiter> Snapshot() { lock (gate) return [.. waiters.Values]; }

    /// <summary>按一次探测结果结束有提示的等待：每个等待按自己的容量与不可用范围裁剪，有结果的从表中移除并完成。返回完成的等待数。</summary>
    /// <param name="snapshot">探测结果。</param>
    public int Deliver(AppCandidateSnapshot snapshot)
    {
        var byNode = snapshot.Candidates.GroupBy(candidate => candidate.NodeId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var done = 0;
        foreach (var waiter in Snapshot())
        {
            if (!byNode.TryGetValue(waiter.NodeId, out var rows)) continue;
            var hints = AppCandidateWaitRules.Select(rows, snapshot.PlatformTaskCounts, waiter.Capacity, waiter.Unavailable);
            if (hints.Count == 0) continue;
            lock (gate)
                if (waiters.TryGetValue(waiter.NodeId, out var current) && ReferenceEquals(current, waiter)) waiters.Remove(waiter.NodeId);
            if (waiter.TryComplete(hints)) done++;
        }
        return done;
    }

    /// <summary>进程停止：结束全部等待（空集合），之后的登记立即结束。</summary>
    public void Stop()
    {
        AppCandidateWaiter[] all;
        lock (gate)
        {
            stopping = true;
            all = [.. waiters.Values];
            waiters.Clear();
        }
        foreach (var waiter in all) waiter.TryComplete([]);
        Pulse();
    }

    /// <inheritdoc />
    public void Pulse()
    {
        try { if (wake.CurrentCount == 0) wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>等待信号或超时；返回 true 表示被信号唤醒。</summary>
    /// <param name="timeout">最长等待时间；<see cref="Timeout.InfiniteTimeSpan"/> 表示一直等。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken cancellationToken) => wake.WaitAsync(timeout, cancellationToken);
}
