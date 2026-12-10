namespace Jogeoai.Application;

/// <summary>
/// 安卓网页自动验证（design 第 5 节）。Worker 每轮调用一次：先为已经终结、尚未通过的当前验证题记录失败阶段并退避，
/// 再为满足条件的绑定各建一道定向验证题。共享绑定开关关闭、自动验证关闭或缺迁移 070 / 071 时什么都不做。
/// </summary>
public interface IAndroidWebVerificationStore
{
    /// <summary>执行一轮记录失败与建单。</summary>
    /// <param name="ct">取消令牌。</param>
    Task<AndroidWebVerificationPass> RunOnceAsync(CancellationToken ct);
}

/// <summary>一轮自动验证的结果。</summary>
/// <param name="FailuresRecorded">本轮记录失败并退避的绑定数。</param>
/// <param name="Created">本轮新建验证题的绑定数。</param>
/// <param name="Refused">建单被拒绝（例如平台已停用）的绑定数，下一轮重试。</param>
public sealed record AndroidWebVerificationPass(int FailuresRecorded, int Created, int Refused)
{
    /// <summary>没有运行（开关关闭或缺迁移）时的结果。</summary>
    public static AndroidWebVerificationPass Idle { get; } = new(0, 0, 0);
}
