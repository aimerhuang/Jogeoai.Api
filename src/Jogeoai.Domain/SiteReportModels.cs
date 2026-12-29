using System.Text;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>官网诊断报告的来源。</summary>
public enum SiteReportSource
{
    /// <summary>从首页诊断领取：网页版免费，第一次下载 PDF 前付费。</summary>
    [JsonStringEnumMemberName("homepage")] Homepage,
    /// <summary>在报告管理里生成：生成时付费，含网页版和 PDF。</summary>
    [JsonStringEnumMemberName("console")] Console
}

/// <summary>官网诊断报告的状态。</summary>
public enum SiteReportStatus
{
    /// <summary>正在生成，积分已预占。</summary>
    [JsonStringEnumMemberName("generating")] Generating,
    /// <summary>可以查看。</summary>
    [JsonStringEnumMemberName("ready")] Ready,
    /// <summary>没有生成，积分已退回。</summary>
    [JsonStringEnumMemberName("failed")] Failed
}

/// <summary>报告的收费状态；一份报告只有一个，所以不会收两次。</summary>
public enum SiteReportChargeStatus
{
    /// <summary>没有收费。</summary>
    [JsonStringEnumMemberName("none")] None,
    /// <summary>已预占。</summary>
    [JsonStringEnumMemberName("held")] Held,
    /// <summary>已收费。</summary>
    [JsonStringEnumMemberName("captured")] Captured,
    /// <summary>已退回。</summary>
    [JsonStringEnumMemberName("released")] Released
}

/// <summary>首页一次完整诊断的快照；没有主人，7 天后删除。</summary>
/// <param name="CheckId">公开接口的检测编号。</param>
/// <param name="Result">技术检查结果。</param>
/// <param name="Diagnosis">完整诊断。</param>
public sealed record SiteCheckSnapshot(Guid CheckId, SiteCheckResult Result, SiteDiagnosis Diagnosis);

/// <summary>一次付费诊断的结果。</summary>
/// <param name="Result">技术检查结果；没有完整完成时可能为空。</param>
/// <param name="Diagnosis">完整诊断；没有完整完成时为空。</param>
/// <param name="FailureCode">没有完整完成的原因；完成时为空。</param>
public sealed record SiteDiagnosisOutcome(SiteCheckResult? Result, SiteDiagnosis? Diagnosis, string? FailureCode);

/// <summary>保存的报告。内容是保存时的样子；网页版与 PDF 都由它得出。</summary>
/// <param name="ReportId">报告标识。</param>
/// <param name="TenantId">所属团队。</param>
/// <param name="SiteId">所属品牌；引导完成前领取的报告还没有品牌。</param>
/// <param name="Source">来源。</param>
/// <param name="Status">状态。</param>
/// <param name="BrandName">保存时的品牌名称；还没有品牌时为空。</param>
/// <param name="Host">诊断的主机名。</param>
/// <param name="Url">网站地址；生成完成后为跳转后的首页地址。</param>
/// <param name="Result">技术检查结果；只有 ready 时有值。</param>
/// <param name="Diagnosis">诊断；只有 ready 时有值。</param>
/// <param name="ChargeStatus">收费状态。</param>
/// <param name="Credits">预占或收取的积分；没有收费时为 0。</param>
/// <param name="ErrorCode">没有生成的原因；其他状态为空。</param>
/// <param name="CreatedAt">领取或开始生成的时间。</param>
/// <param name="CompletedAt">诊断完成的时间。</param>
/// <param name="ChargedAt">收费时间。</param>
public sealed record SiteReportRecord(Guid ReportId, Guid TenantId, Guid? SiteId, SiteReportSource Source, SiteReportStatus Status, string? BrandName,
    string Host, string Url, SiteCheckResult? Result, SiteDiagnosis? Diagnosis, SiteReportChargeStatus ChargeStatus, decimal Credits, string? ErrorCode,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ChargedAt);

/// <summary>生成一份报告的请求。</summary>
/// <param name="TenantId">团队。</param>
/// <param name="SiteId">品牌。</param>
/// <param name="UserId">发起人。</param>
/// <param name="Host">要诊断的域名；为空时用品牌的主域名。</param>
/// <param name="IdempotencyKey">幂等键，团队内唯一。</param>
public sealed record SiteReportOrder(Guid TenantId, Guid SiteId, Guid UserId, string? Host, string IdempotencyKey);

/// <summary>预占的结果。</summary>
/// <param name="Report">报告。</param>
/// <param name="Created">是否由这次请求新建；重放同一幂等键时为 false，不再开始生成。</param>
public sealed record SiteReportHold(SiteReportRecord Report, bool Created);

/// <summary>领取首页诊断报告的请求。</summary>
/// <param name="CheckId">首页诊断的编号。</param>
/// <param name="SiteId">当前品牌；网站与某个品牌的域名相同时归到那个品牌，否则归到这里。没有品牌时省略。</param>
public sealed record SiteReportClaimRequest(Guid CheckId, Guid? SiteId = null);

/// <summary>生成报告的请求。</summary>
/// <param name="Host">要诊断的域名，只能是本品牌的主域名或附加域名；省略时用主域名，没有主域名时用第一个附加域名。</param>
public sealed record SiteReportCreateRequest(string? Host = null);

/// <summary>一个维度的水平。</summary>
/// <param name="Key">维度标识，与诊断里的相同。</param>
/// <param name="Title">维度名称。</param>
/// <param name="Level">strong 表现良好、improve 可以提升、weak 明显短板。</param>
/// <param name="FactorLevels">各细分项的水平，次序与诊断里的细分项相同，用来画缩略图。</param>
public sealed record SiteReportLevel(string Key, string Title, string Level, IReadOnlyList<string> FactorLevels);

/// <summary>报告列表的一行。</summary>
/// <param name="ReportId">报告标识。</param>
/// <param name="Source">来源。</param>
/// <param name="Status">状态。</param>
/// <param name="Host">诊断的主机名。</param>
/// <param name="Url">网站地址。</param>
/// <param name="CheckedAt">诊断时间；没有完成时为空。</param>
/// <param name="Levels">六个维度的水平，次序固定；没有完成时为空列表。</param>
/// <param name="PriorityCount">优先提升的条数。</param>
/// <param name="Paid">是否已收费；已收费的可以下载 PDF。</param>
/// <param name="FailureReason">没有生成的原因；其他状态为空。</param>
/// <param name="CreatedAt">领取或开始生成的时间。</param>
public sealed record SiteReportListItem(Guid ReportId, SiteReportSource Source, SiteReportStatus Status, string Host, string Url, DateTimeOffset? CheckedAt,
    IReadOnlyList<SiteReportLevel> Levels, int PriorityCount, bool Paid, string? FailureReason, DateTimeOffset CreatedAt);

/// <summary>一个品牌的报告列表与生成报告需要的信息。</summary>
/// <param name="Items">报告，新的在前，最多 200 份。</param>
/// <param name="UnitPrice">一份报告的积分，含网页版和 PDF。</param>
/// <param name="AvailableCredits">可用积分；只读成员与只读视角不能查看余额，为空。</param>
/// <param name="Hosts">可以诊断的域名，主域名在前；为空时要先给品牌补上官网。</param>
public sealed record SiteReportListView(IReadOnlyList<SiteReportListItem> Items, decimal UnitPrice, decimal? AvailableCredits, IReadOnlyList<string> Hosts);

/// <summary>生成中的进度，与首页诊断相同的五步。</summary>
/// <param name="Stage">reading 读取网站、technical 检查技术基础、analyzing 分析内容、verifying 核对结论、concluding 整理建议。</param>
/// <param name="PagesRead">已读到的页面数。</param>
/// <param name="TextLength">已读到的正文字数。</param>
/// <param name="DimensionsAnalyzed">已分析完的内容维度数，共 5 个。</param>
public sealed record SiteReportProgress(string Stage, int PagesRead, int TextLength, int DimensionsAnalyzed);

/// <summary>一份报告。</summary>
/// <param name="ReportId">报告标识。</param>
/// <param name="SiteId">所属品牌；引导完成前领取的报告为空，完成引导后归到新品牌。</param>
/// <param name="Source">来源。</param>
/// <param name="Status">状态；generating 时继续轮询。</param>
/// <param name="BrandName">保存时的品牌名称；还没有品牌时为空。</param>
/// <param name="Host">诊断的主机名。</param>
/// <param name="Url">网站地址。</param>
/// <param name="Paid">是否已收费；已收费的可以下载 PDF。</param>
/// <param name="UnitPrice">一份报告的积分；没有收费的报告付这些积分后可以下载 PDF。</param>
/// <param name="ErrorCode">没有生成的原因码；其他状态为空。</param>
/// <param name="FailureReason">没有生成的原因；其他状态为空。</param>
/// <param name="CreatedAt">领取或开始生成的时间。</param>
/// <param name="CompletedAt">诊断完成的时间。</param>
/// <param name="ChargedAt">收费时间。</param>
/// <param name="Progress">生成中的进度；不在生成，或由另一个进程生成时为空。</param>
/// <param name="Result">技术检查结果；只有 ready 时有值。</param>
/// <param name="Diagnosis">完整诊断；只有 ready 时有值。</param>
public sealed record SiteReportView(Guid ReportId, Guid? SiteId, SiteReportSource Source, SiteReportStatus Status, string? BrandName, string Host, string Url,
    bool Paid, decimal UnitPrice, string? ErrorCode, string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ChargedAt,
    SiteReportProgress? Progress, SiteCheckResult? Result, SiteDiagnosis? Diagnosis);

/// <summary>PDF 文件。</summary>
/// <param name="Content">文件内容。</param>
/// <param name="FileName">文件名，含品牌和诊断日期。</param>
public sealed record SiteReportPdf(byte[] Content, string FileName);

/// <summary>报告接口的错误码。</summary>
public static class SiteReportErrorCodes
{
    /// <summary>迁移 097 没有执行（503）。</summary>
    public const string SchemaNotMigrated = "SITE_REPORT_SCHEMA_NOT_MIGRATED";
    /// <summary>首页诊断不存在或已过期（404）。</summary>
    public const string CheckNotFound = "SITE_CHECK_NOT_FOUND";
    /// <summary>团队已经用过免费的一份（409）。</summary>
    public const string FreeUsed = "SITE_REPORT_FREE_USED";
    /// <summary>这个品牌已有一份正在生成（409）。</summary>
    public const string Generating = "SITE_REPORT_GENERATING";
    /// <summary>今天没有生成成功的次数太多（429）。</summary>
    public const string TooManyFailures = "SITE_REPORT_TOO_MANY_FAILURES";
    /// <summary>品牌没有官网（400）。</summary>
    public const string WebsiteRequired = "SITE_REPORT_WEBSITE_REQUIRED";
    /// <summary>不是本品牌的域名（400）。</summary>
    public const string HostNotAllowed = "SITE_REPORT_HOST_NOT_ALLOWED";
    /// <summary>报告还没有生成好（409）。</summary>
    public const string NotReady = "SITE_REPORT_NOT_READY";
    /// <summary>报告没有付费，不能下载（402）。</summary>
    public const string NotPaid = "SITE_REPORT_NOT_PAID";
    /// <summary>暂时不能生成 PDF（503）。</summary>
    public const string PdfUnavailable = "SITE_REPORT_PDF_UNAVAILABLE";
    /// <summary>同时下载的人太多（429）。</summary>
    public const string PdfBusy = "SITE_REPORT_PDF_BUSY";
    /// <summary>内容分析已关闭，不能生成报告（503）。</summary>
    public const string Unavailable = "SITE_REPORT_UNAVAILABLE";
    /// <summary>网站没有打开（报告的失败原因）。</summary>
    public const string SiteUnreachable = "SITE_UNREACHABLE";
    /// <summary>生成被中断（报告的失败原因）。</summary>
    public const string Interrupted = "SITE_REPORT_INTERRUPTED";
    /// <summary>生成或保存时出错（报告的失败原因）。</summary>
    public const string Failed = "SITE_REPORT_FAILED";
}

/// <summary>报告的价格、期限与文案。</summary>
public static class SiteReportRules
{
    /// <summary>一份报告的积分，含网页版和 PDF，只收一次。</summary>
    public const decimal UnitPrice = 50m;
    /// <summary>一个团队 24 小时内最多可以失败的次数，不计网站打不开、排队和中断；失败都退积分，但模型已经调用。</summary>
    public const int MaxDailyFailures = 5;
    /// <summary>保存内容的格式版本。</summary>
    public const int SchemaVersion = 1;
    /// <summary>生成的期限；一次诊断最长约 8 分钟，超过期限视为中断并退回积分。</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);
    /// <summary>未认领的首页快照保留的时间。</summary>
    public static readonly TimeSpan SnapshotLifetime = TimeSpan.FromDays(7);

    /// <summary>没有生成的原因。</summary>
    /// <param name="code">失败原因码。</param>
    public static string FailureReason(string? code) => code switch
    {
        SiteReportErrorCodes.SiteUnreachable => "网站没有打开，积分已退回。请确认网址能访问后再试。",
        SiteReportErrorCodes.Interrupted => "生成被中断，积分已退回，可以重新生成。",
        "TOO_LITTLE_TEXT" => "不运行脚本时读到的正文太少，没有内容可以分析，积分已退回。",
        "QUEUE_FULL" => "现在诊断的人比较多，没有排上，积分已退回，请稍后再试。",
        _ => "内容分析没有完成，积分已退回，请稍后再试。",
    };

    /// <summary>PDF 的文件名：官网诊断报告-品牌-日期（北京时间）。</summary>
    /// <param name="report">报告。</param>
    public static string FileName(SiteReportRecord report)
    {
        var name = new StringBuilder();
        foreach (var rune in (report.BrandName ?? report.Host).EnumerateRunes())
            name.Append(Rune.IsLetterOrDigit(rune) || rune.Value is '-' or '.' ? rune.ToString() : "_");
        var date = (report.Result?.CheckedAt ?? report.CreatedAt).ToOffset(TimeSpan.FromHours(8));
        return $"官网诊断报告-{name.ToString().Trim('_', '.')}-{date:yyyyMMdd}.pdf";
    }
}
