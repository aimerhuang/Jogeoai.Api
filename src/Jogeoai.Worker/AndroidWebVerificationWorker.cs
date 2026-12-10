using Jogeoai.Application;
using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>
/// 安卓网页自动验证（design 第 5 节）：默认每 30 秒执行一轮，先为已终结且未通过的验证题记录失败并退避，再为满足条件的绑定建验证题，
/// 每轮最多 20 条（配置节 AndroidWeb:Verification）。AndroidWeb:Verification:Enabled=false 时不注册；共享绑定开关关闭或缺迁移
/// 070 / 071 时每轮什么都不做。与 <see cref="AppDeadlineWorker"/> 注册在同一处：验证题的排队截止由它判定，失败由本循环记录。
/// </summary>
public sealed class AndroidWebVerificationWorker(ILogger<AndroidWebVerificationWorker> logger, IAndroidWebVerificationStore store,
    IOptions<AndroidWebQueueOptions> options) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds((options.Value.Verification ?? new()).IntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var pass = await store.RunOnceAsync(stoppingToken);
                if (pass.Created + pass.FailuresRecorded + pass.Refused > 0)
                    logger.LogInformation("Android web verification pass: {Created} created, {Failures} failures recorded, {Refused} refused.",
                        pass.Created, pass.FailuresRecorded, pass.Refused);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Android web verification pass failed with {ExceptionType}.", exception.GetType().Name);
            }
            await Task.Delay(interval, stoppingToken);
        }
    }
}
