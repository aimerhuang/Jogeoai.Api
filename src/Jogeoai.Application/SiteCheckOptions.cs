namespace Jogeoai.Application;

/// <summary>首页官网 AI 可读性检测的开关与资源上限（配置节 <c>SiteCheck</c>）。</summary>
public sealed class SiteCheckOptions
{
    /// <summary>是否开放检测，默认关闭。</summary>
    public bool Enabled { get; set; }
    /// <summary>每个 API 进程同时进行的检测数。</summary>
    public int MaxConcurrency { get; set; } = 8;
    /// <summary>一次检测的总时长上限（秒）；到时已读到的照常出结果。</summary>
    public int TotalTimeoutSeconds { get; set; } = 25;
    /// <summary>读取单个文件的时长上限（秒），包含跳转。</summary>
    public int FileTimeoutSeconds { get; set; } = 8;
    /// <summary>结果缓存的分钟数；首页没有打开的结果固定只缓存 1 分钟。</summary>
    public int CacheMinutes { get; set; } = 10;

    /// <summary>是否用模型分析内容；关闭后只有技术检查。</summary>
    public bool AnalysisEnabled { get; set; } = true;
    /// <summary>每个 API 进程每天最多分析的网站数（北京时间），用来限制模型费用。</summary>
    public int AnalysisDailyLimit { get; set; } = 300;
    /// <summary>每个可确定的访客地址每天最多分析的网站数。</summary>
    public int AnalysisPerClientDailyLimit { get; set; } = 10;
    /// <summary>一次内容分析的时长上限（秒）。</summary>
    public int AnalysisTimeoutSeconds { get; set; } = 150;
    /// <summary>每个 API 进程同时进行的内容分析数。</summary>
    public int AnalysisConcurrency { get; set; } = 6;

    /// <summary>校验上限。</summary>
    public bool IsValid() => AnalysisDailyLimit is >= 0 and <= 100_000 && AnalysisPerClientDailyLimit is >= 1 and <= 1_000
        && AnalysisTimeoutSeconds is >= 20 and <= 300 && AnalysisConcurrency is >= 1 and <= 32 && MaxConcurrency is >= 1 and <= 64 && TotalTimeoutSeconds is >= 5 and <= 60
        && FileTimeoutSeconds is >= 2 and <= 20 && FileTimeoutSeconds <= TotalTimeoutSeconds && CacheMinutes is >= 1 and <= 60;
}
