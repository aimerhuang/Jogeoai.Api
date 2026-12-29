using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>一次人机验证的结论。</summary>
public enum HumanVerificationOutcome
{
    /// <summary>验证通过，或验证已关闭。</summary>
    Passed,

    /// <summary>验证服务明确判定不通过，或请求没有带验证参数；必须拒绝。</summary>
    Rejected,

    /// <summary>验证服务超时或故障，得不到结论；放行，由每日名额兜底，实现负责记录警告。</summary>
    Unavailable,
}

/// <summary>体检提交前的人机验证。实现不得记录验证参数或密钥。</summary>
public interface IHumanVerifier
{
    /// <summary>前端加载验证组件所需的公开参数；验证关闭时为空。</summary>
    FreeCheckCaptchaView? ClientParameters { get; }

    /// <summary>校验前端提交的验证参数。除调用方取消外不抛异常。</summary>
    /// <param name="token">前端验证组件返回的参数，原样转发；每个参数只能用一次。</param>
    /// <param name="ct">取消令牌。</param>
    Task<HumanVerificationOutcome> VerifyAsync(string? token, CancellationToken ct);
}

/// <summary>关闭人机验证（<c>FreeCheck:Captcha:Provider = none</c>）：任何提交都视为通过。</summary>
public sealed class DisabledHumanVerifier : IHumanVerifier
{
    /// <inheritdoc />
    public FreeCheckCaptchaView? ClientParameters => null;

    /// <inheritdoc />
    public Task<HumanVerificationOutcome> VerifyAsync(string? token, CancellationToken ct) => Task.FromResult(HumanVerificationOutcome.Passed);
}
