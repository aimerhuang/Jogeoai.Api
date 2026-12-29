using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>付费报告使用的诊断：总是重新读取和分析，不用缓存，不占首页的每日名额，与首页共用并发上限。</summary>
public interface ISiteDiagnosisRunner
{
    /// <summary>内容分析是否开放；关闭时不能生成报告。</summary>
    bool AnalysisEnabled { get; }

    /// <summary>诊断一个网站并等到结束。网站打不开、分析没有完整完成都以 FailureCode 返回，不抛异常。</summary>
    /// <param name="host">品牌的域名。</param>
    /// <param name="progress">进度变化时调用。</param>
    /// <param name="cancellationToken">取消时抛出 <see cref="OperationCanceledException"/>。</param>
    Task<SiteDiagnosisOutcome> RunAsync(string host, Action<SiteReportProgress> progress, CancellationToken cancellationToken);
}
