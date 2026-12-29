namespace Jogeoai.Application;

/// <summary>
/// 体检提交的人机验证配置（配置节 <c>FreeCheck:Captcha</c>）。<see cref="Provider"/> 为 <c>none</c>（默认）时不验证；
/// 为 <c>aliyun</c> 时使用阿里云验证码 2.0，场景、身份标与子账号密钥缺一不可，缺失时 API 拒绝启动。
/// </summary>
public sealed class FreeCheckCaptchaOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "FreeCheck:Captcha";

    /// <summary>不验证。</summary>
    public const string None = "none";

    /// <summary>阿里云验证码 2.0。</summary>
    public const string Aliyun = "aliyun";

    /// <summary>验证服务：none 或 aliyun。</summary>
    public string Provider { get; set; } = None;

    /// <summary>场景 ID（公开，前端使用；服务端校验时一并提交，防止被换成其他场景）。</summary>
    public string SceneId { get; set; } = "";

    /// <summary>身份标（公开，前端使用）。</summary>
    public string Prefix { get; set; } = "";

    /// <summary>区域：cn（默认）或 sgp，须与控制台一致；决定服务端调用地址。</summary>
    public string Region { get; set; } = "cn";

    /// <summary>RAM 子账号的 AccessKey ID，只授予验证码权限；不得使用主账号。</summary>
    public string AccessKeyId { get; set; } = "";

    /// <summary>RAM 子账号的 AccessKey Secret；只放环境变量或 User Secrets，不写入日志。</summary>
    public string AccessKeySecret { get; set; } = "";

    /// <summary>校验取值：aliyun 时五项都要有效。</summary>
    public bool IsValid() => Provider switch
    {
        None => true,
        Aliyun => !string.IsNullOrWhiteSpace(SceneId) && !string.IsNullOrWhiteSpace(Prefix) && !string.IsNullOrWhiteSpace(AccessKeyId)
            && !string.IsNullOrWhiteSpace(AccessKeySecret) && Region is "cn" or "sgp",
        _ => false,
    };
}
