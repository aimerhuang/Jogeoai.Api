using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>官网诊断报告的合成内容与替身；不访问网站，不调用模型。</summary>
internal static class SiteReportFakes
{
    private static readonly string[] Keys = ["identity", "quotable", "authority", "coverage", "distinct", "technical"];

    internal static SiteCheckResult Result(string url = "https://www.example.test/", string? finalUrl = null) => new(url, finalUrl ?? url,
        new DateTimeOffset(2026, 12, 28, 17, 30, 15, 123, TimeSpan.Zero), true, 11, 1, 0,
        [new("static_text", "readable", "正文可读", "issue", "正文 320 字", "把正文写进页面")], [new("GPTBot", "OpenAI", "training", true)], [new(url, "home", "read", 320)], null);

    internal static SiteDiagnosis Diagnosis(string mark = "") => new($"总体结论{mark}", "AI 会这样介绍。", ["价格多少"],
        [.. Keys.Select((key, index) => new SiteDimension(key, $"维度{index}", index % 2 == 0 ? "improve" : "weak", $"结论{index}",
            [new("细分一", "strong", "写明了。", "原话", "https://www.example.test/"), new("细分二", "weak", "没有看到。", null, null)], [Idea(key, index)]))],
        [.. Keys.Take(5).Select(Idea)], null);

    private static SiteImprovement Idea(string key, int index) => new(key, "细分二", $"建议{index}", "为什么", "怎么做", index == 0 ? "【补充】" : null, "high");

    internal static SiteReportRecord Record(SiteReportStatus status = SiteReportStatus.Ready, SiteReportChargeStatus charge = SiteReportChargeStatus.None, string? brand = "优联 科技/（深圳）") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), SiteReportSource.Homepage, status, brand, "www.example.test", "https://www.example.test/",
            status == SiteReportStatus.Ready ? Result() : null, status == SiteReportStatus.Ready ? Diagnosis() : null, charge, 0, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    internal sealed class Runner(Func<Action<SiteReportProgress>, CancellationToken, Task<SiteDiagnosisOutcome>> run) : ISiteDiagnosisRunner
    {
        internal int Runs;
        internal List<string> Hosts { get; } = [];
        public bool AnalysisEnabled { get; init; } = true;

        public Task<SiteDiagnosisOutcome> RunAsync(string host, Action<SiteReportProgress> progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            lock (Hosts) Hosts.Add(host);
            return run(progress, cancellationToken);
        }

        internal static Runner Complete() => new((_, _) => Task.FromResult(new SiteDiagnosisOutcome(Result(), Diagnosis(), null)));
        internal static Runner Fails(string code) => new((_, _) => Task.FromResult(new SiteDiagnosisOutcome(null, null, code)));
    }

    internal sealed class Pdf(Func<SiteReportRecord, byte[]>? render = null) : ISiteReportPdfRenderer
    {
        internal int Renders;

        public byte[] Render(SiteReportRecord report)
        {
            Interlocked.Increment(ref Renders);
            return render is null ? [37, 80, 68, 70] : render(report);
        }
    }
}
