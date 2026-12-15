namespace Jogeoai.Api;

/// <summary>
/// 按顺序处理自助重置申请的后台服务（只在 API 进程注册，单一读取者）。每条申请调用
/// <see cref="IPasswordResetStore.RequestSelfServiceAsync"/>，结果日志由 Store 写（4205）；这里只兜住意外异常并记录异常类型，
/// 不记录邮箱。进程停止时结束，队列里剩下的申请丢弃。
/// </summary>
/// <param name="queue">申请队列。</param>
/// <param name="store">密码重置存储。</param>
/// <param name="logger">日志。</param>
public sealed class PasswordResetSelfRequestService(PasswordResetSelfRequestQueue queue, IPasswordResetStore store,
    ILogger<PasswordResetSelfRequestService> logger) : BackgroundService
{
    private static readonly EventId SelfRequestEvent = new(4205, "PasswordResetSelfRequest");

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await store.RequestSelfServiceAsync(item.NormalizedEmail, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(SelfRequestEvent, "PasswordResetSelfRequest outcome={Outcome} user={UserId} error={ErrorType}",
                        PasswordResetSelfRequestOutcome.Failed, string.Empty, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
