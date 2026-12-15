using System.Threading.Channels;

namespace Jogeoai.Api;

/// <summary>一条待处理的自助重置申请：只有规范化邮箱与入队时间，不持久化。</summary>
/// <param name="NormalizedEmail">规范化邮箱；不得写入日志。</param>
/// <param name="EnqueuedAt">入队时间（UTC）。</param>
public sealed record PasswordResetSelfRequestItem(string NormalizedEmail, DateTimeOffset EnqueuedAt);

/// <summary>
/// 自助重置申请的进程内队列（单例，有界容量 <see cref="Capacity"/>，只在 API 注册）。接口检查通过后入队并立即返回 202，
/// 查用户、判断频率与发信都由 <see cref="PasswordResetSelfRequestService"/> 在后台完成，因此响应与邮箱是否存在无关。
/// 写满时放弃本条（返回 false），接口仍返回 202。进程重启时未处理的申请丢失，用户 60 秒后可以重新申请。
/// </summary>
public sealed class PasswordResetSelfRequestQueue
{
    /// <summary>队列容量。</summary>
    public const int Capacity = 256;

    private readonly Channel<PasswordResetSelfRequestItem> channel = Channel.CreateBounded<PasswordResetSelfRequestItem>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });

    /// <summary>尝试入队；队列已满时返回 false，不等待。</summary>
    /// <param name="item">申请。</param>
    public bool TryEnqueue(PasswordResetSelfRequestItem item) => channel.Writer.TryWrite(item);

    /// <summary>后台服务读取端。</summary>
    internal ChannelReader<PasswordResetSelfRequestItem> Reader => channel.Reader;

    /// <summary>当前排队数（诊断用）。</summary>
    public int Count => channel.Reader.Count;
}
