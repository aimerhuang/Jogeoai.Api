using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>系统告警（迁移 095）的固定取值。</summary>
public static class SystemAlertValues
{
    /// <summary>来源：API 请求。</summary>
    public const string SourceApi = "api";
    /// <summary>来源：回答分析。</summary>
    public const string SourceAnalysis = "analysis";
    /// <summary>级别：错误。</summary>
    public const string SeverityError = "error";
    /// <summary>级别：警告。</summary>
    public const string SeverityWarning = "warning";
    /// <summary>状态：未处理。</summary>
    public const string StatusOpen = "open";
    /// <summary>状态：已处理。</summary>
    public const string StatusResolved = "resolved";

    /// <summary>是否为合法来源。</summary>
    public static bool IsSource(string? value) => value is SourceApi or SourceAnalysis;
    /// <summary>是否为合法级别。</summary>
    public static bool IsSeverity(string? value) => value is SeverityError or SeverityWarning;
    /// <summary>是否为合法状态。</summary>
    public static bool IsStatus(string? value) => value is StatusOpen or StatusResolved;
}

/// <summary>
/// 一次告警的内容。只放路由模板、状态码、错误码、固定文案与异常类型名；不得放查询参数、请求体、邮箱、IP、令牌或异常消息。
/// </summary>
/// <param name="Source">来源。</param>
/// <param name="Severity">级别。</param>
/// <param name="Code">错误码。</param>
/// <param name="Message">固定文案。</param>
/// <param name="HttpMethod">请求方法。</param>
/// <param name="Route">路由模板。</param>
/// <param name="HttpStatus">响应状态码。</param>
/// <param name="ExceptionType">未捕获异常的类型名。</param>
/// <param name="TenantId">受影响的团队。</param>
/// <param name="SiteId">受影响的品牌。</param>
public sealed record SystemAlertSignal(string Source, string Severity, string Code, string? Message = null, string? HttpMethod = null,
    string? Route = null, int? HttpStatus = null, string? ExceptionType = null, Guid? TenantId = null, Guid? SiteId = null)
{
    /// <summary>同类告警的合并键：来源、请求方法、路由模板、状态码与错误码的 SHA-256（十六进制）。</summary>
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        Source, HttpMethod, Route, HttpStatus?.ToString(CultureInfo.InvariantCulture), Code))));
}

/// <summary>一段时间内合并后的同类告警。</summary>
/// <param name="Signal">最近一次的内容。</param>
/// <param name="Occurrences">次数。</param>
/// <param name="FirstSeenAt">首次发生时间。</param>
/// <param name="LastSeenAt">最近发生时间。</param>
public sealed record SystemAlertBatchItem(SystemAlertSignal Signal, long Occurrences, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt);

/// <summary>系统告警查询条件；为空的条件不筛选。</summary>
/// <param name="Status">状态。</param>
/// <param name="Severity">级别。</param>
/// <param name="Source">来源。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100。</param>
public sealed record SystemAlertQuery(string? Status = null, string? Severity = null, string? Source = null, string? Cursor = null, int Limit = 50);

/// <summary>一条系统告警。</summary>
/// <param name="Id">告警标识。</param>
/// <param name="Source">来源：api（接口请求）或 analysis（回答分析）。</param>
/// <param name="Severity">级别：error（错误）或 warning（警告）。</param>
/// <param name="Status">状态：open（未处理）或 resolved（已处理）。</param>
/// <param name="Code">错误码；接口没有返回业务错误码时为 HTTP_ 加状态码。</param>
/// <param name="Message">错误说明；没有时为空。</param>
/// <param name="HttpMethod">请求方法；仅接口告警有值。</param>
/// <param name="Route">路由模板，不含真实标识与查询参数；仅接口告警有值。</param>
/// <param name="HttpStatus">响应状态码；仅接口告警有值。</param>
/// <param name="ExceptionType">未捕获异常的类型名；没有时为空。</param>
/// <param name="Occurrences">累计发生次数。</param>
/// <param name="FirstSeenAt">首次发生时间（UTC）。</param>
/// <param name="LastSeenAt">最近发生时间（UTC）。</param>
/// <param name="LastTenantId">最近一次受影响的团队；未知时为空。</param>
/// <param name="LastTenantName">最近一次受影响的团队名称；未知或已删除时为空。</param>
/// <param name="LastSiteId">最近一次受影响的品牌；未知时为空。</param>
/// <param name="LastSiteName">最近一次受影响的品牌名称；未知或已删除时为空。</param>
/// <param name="ResolvedAt">最近一次标记已处理的时间；重新打开后保留。</param>
/// <param name="ResolvedBy">最近一次标记已处理的系统管理员；从未处理时为空。</param>
/// <param name="ResolutionNote">最近一次处理说明。</param>
public sealed record SystemAlertView(Guid Id, string Source, string Severity, string Status, string Code, string? Message, string? HttpMethod,
    string? Route, int? HttpStatus, string? ExceptionType, long Occurrences, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt,
    Guid? LastTenantId, string? LastTenantName, Guid? LastSiteId, string? LastSiteName, DateTimeOffset? ResolvedAt,
    AdminAuditActorView? ResolvedBy, string? ResolutionNote);

/// <summary>系统告警分页，按最近发生时间倒序。</summary>
/// <param name="Items">本页告警。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record SystemAlertPage(IReadOnlyList<SystemAlertView> Items, string? NextCursor);

/// <summary>未处理告警的数量，用于后台角标。</summary>
/// <param name="OpenCount">未处理的告警条数（同类合并后）。</param>
/// <param name="OpenErrorCount">其中级别为错误的条数。</param>
public sealed record SystemAlertSummary(long OpenCount, long OpenErrorCount);

/// <summary>修改告警状态的请求。</summary>
/// <param name="Status">目标状态：resolved（已处理）或 open（重新打开）。</param>
/// <param name="Note">处理说明，可空，最多 500 字符。</param>
public sealed record SystemAlertStatusRequest(string? Status, string? Note = null);
