using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>自有域名在品牌配置中的类型。</summary>
public enum OwnedDomainKind
{
    /// <summary>主域名（品牌配置的 primaryDomain），只能在团队管理的品牌设置中修改，不能在信源管理中删除。</summary>
    [JsonStringEnumMemberName("primary")] Primary,
    /// <summary>附加域名（品牌配置的 additionalDomains），可以在信源管理中添加或删除。</summary>
    [JsonStringEnumMemberName("additional")] Additional
}

/// <summary>一个自有域名及其被引统计。</summary>
/// <param name="Domain">规范化后的域名（IDN 转 ASCII、小写），与品牌配置中保存的值相同。</param>
/// <param name="Kind">域名类型：primary（主域名）或 additional（附加域名）。</param>
/// <param name="Note">团队备注，最长 100 字；未填写或迁移 089 未执行时为 null。</param>
/// <param name="CitedSourceCount">该域名下被 AI 引用过的信源（有效发布链接）条数；每条链接只归入最长匹配的一个自有域名。</param>
/// <param name="CitationCount">该域名下全部信源被引用的次数：按回答去重（同一回答引用了该域名下多条链接只计一次），不限统计区间。</param>
/// <param name="FirstSeenAt">该域名下信源最早被引用的 UTC 时间；从未被引用时为 null。</param>
/// <param name="LastSeenAt">该域名下信源最近被引用的 UTC 时间；从未被引用时为 null。</param>
public sealed record OwnedDomainView(string Domain, OwnedDomainKind Kind, string? Note, long CitedSourceCount, long CitationCount,
    DateTimeOffset? FirstSeenAt, DateTimeOffset? LastSeenAt);

/// <summary>自有域名的汇总统计。</summary>
/// <param name="DomainCount">自有域名数量（主域名与附加域名合计）。</param>
/// <param name="CitedSourceCount">全部自有域名下被 AI 引用过的信源条数（各域名之和，链接不会重复计入）。</param>
/// <param name="CitationCount">全部自有域名下信源被引用的次数：按回答去重，因此可能小于各域名之和。</param>
public sealed record OwnedDomainSummary(int DomainCount, long CitedSourceCount, long CitationCount);

/// <summary>品牌的自有域名列表（信源管理「自有域名」标签页）。</summary>
/// <param name="Items">自有域名：主域名在前，附加域名按域名排序；品牌没有任何域名时为空。</param>
/// <param name="Summary">汇总统计。</param>
/// <param name="IncludeSubdomains">品牌配置是否把子域名视为自有；为 true 时子域名下的链接归入最长匹配的自有域名。</param>
/// <param name="ConfigVersion">当前品牌主体配置版本；添加或删除域名时作为 expectedVersion 传回。</param>
/// <param name="AnalysisPending">品牌配置版本高于已发布分析版本所用的配置版本时为 true：新的域名设置还在重算，概览等处的「自有引用」统计稍后更新。</param>
public sealed record OwnedDomainListView(IReadOnlyList<OwnedDomainView> Items, OwnedDomainSummary Summary, bool IncludeSubdomains,
    uint ConfigVersion, bool AnalysisPending);

/// <summary>添加附加域名的请求。</summary>
/// <param name="Domain">域名，只填主机名（如 blog.example.com），不能包含协议、端口、路径或参数；规范化规则与品牌配置的附加域名相同。</param>
/// <param name="Note">可选备注，去首尾空白后最多 100 字；迁移 089 未执行时忽略。</param>
/// <param name="ExpectedVersion">必填的当前品牌主体配置版本（自有域名列表的 configVersion）。</param>
public sealed record OwnedDomainCreateRequest(string Domain, string? Note = null, uint? ExpectedVersion = null);

/// <summary>修改自有域名备注的请求。</summary>
/// <param name="Note">新备注，去首尾空白后最多 100 字；null 或空白表示清空备注。</param>
public sealed record OwnedDomainNoteRequest(string? Note);

/// <summary>修改备注后的结果。</summary>
/// <param name="Domain">规范化后的域名。</param>
/// <param name="Note">保存后的备注；已清空时为 null。</param>
public sealed record OwnedDomainNoteView(string Domain, string? Note);

/// <summary>添加或删除自有域名后的写入结果（内部使用，接口返回刷新后的 <see cref="OwnedDomainListView"/>）。</summary>
/// <param name="Domain">规范化后的域名。</param>
/// <param name="ConfigVersion">写入后的品牌主体配置版本。</param>
/// <param name="OwnershipChangedLinks">按新域名集合重算后「是否自有域名」发生变化的发布链接条数。</param>
public sealed record OwnedDomainWriteResult(string Domain, uint ConfigVersion, int OwnershipChangedLinks);

/// <summary>一条有效发布链接（信源）被引用的一次观测：同一链接、同一回答只保留一条。</summary>
/// <param name="LinkId">发布链接标识。</param>
/// <param name="CheckId">引用了该链接的回答（检测）标识。</param>
/// <param name="Engine">回答所属平台代码。</param>
/// <param name="CapturedAt">回答的采集 UTC 时间。</param>
public sealed record LinkCitationObservation(Guid LinkId, Guid CheckId, string Engine, DateTimeOffset CapturedAt);

/// <summary>某个平台引用信源的次数。</summary>
/// <param name="Engine">平台代码，如 chatgpt、doubao。</param>
/// <param name="Count">该平台引用的次数（按回答去重）。</param>
public sealed record SourceEngineCount(string Engine, long Count);

/// <summary>一组观测的引用统计。</summary>
/// <param name="CitationCount">引用次数（按回答去重）。</param>
/// <param name="Engines">各平台引用次数：次数降序，再按平台代码排序。</param>
/// <param name="FirstCitedAt">最早被引用的 UTC 时间；没有观测时为 null。</param>
/// <param name="LastCitedAt">最近被引用的 UTC 时间；没有观测时为 null。</param>
public sealed record SourceCitationStats(long CitationCount, IReadOnlyList<SourceEngineCount> Engines, DateTimeOffset? FirstCitedAt,
    DateTimeOffset? LastCitedAt)
{
    /// <summary>没有任何观测时的统计。</summary>
    public static SourceCitationStats Empty { get; } = new(0, [], null, null);
}

/// <summary>信源与自有域名的纯规则：链接归属的最长匹配与引用统计聚合。</summary>
public static class SourceManagementRules
{
    /// <summary>自有域名备注的最大长度。</summary>
    public const int NoteMaxLength = 100;

    /// <summary>
    /// 链接主机命中的自有域名：与 <see cref="CitationDomainRules.Ownership"/> 同序——主域名精确命中、附加域名精确命中、
    /// 子域名（仅 <paramref name="includeSubdomains"/> 为 true）中较长者依次优先；比较前双方都经 <see cref="CitationDomainRules.CanonicalHost"/>
    /// （去一个前导 www.）。没有命中或主机无效时返回 null。
    /// </summary>
    /// <param name="host">链接主机（可以带 www.）。</param>
    /// <param name="domains">自有域名及类型，按列表顺序；返回值取自该列表的 Domain。</param>
    /// <param name="includeSubdomains">是否把子域名视为自有。</param>
    /// <param name="alreadyCanonical">主机已经过规范化（例如取自已去掉一个前导 www. 的发布链接 URL），不再去 www.。</param>
    public static string? MatchOwnedDomain(string? host, IEnumerable<(string Domain, OwnedDomainKind Kind)> domains, bool includeSubdomains,
        bool alreadyCanonical = false)
    {
        var canonical = CitationDomainRules.CanonicalHost(host, alreadyCanonical);
        if (canonical is null) return null;
        return domains
            .Select(item => (item.Domain, item.Kind, Host: CitationDomainRules.CanonicalHost(item.Domain)))
            .Where(item => item.Host is not null && (canonical == item.Host
                || includeSubdomains && canonical.EndsWith('.' + item.Host, StringComparison.Ordinal)))
            .OrderBy(item => canonical == item.Host ? item.Kind == OwnedDomainKind.Primary ? 0 : 1 : 2)
            .ThenByDescending(item => item.Host!.Length)
            .ThenBy(item => item.Host, StringComparer.Ordinal)
            .Select(item => item.Domain)
            .FirstOrDefault();
    }

    /// <summary>
    /// 聚合一组观测：同一回答只计一次（与文章 citationSummary 的「按回答去重」一致），平台按回答去重计数，
    /// 最早 / 最近被引取采集时间的最小 / 最大值。
    /// </summary>
    /// <param name="observations">观测；可以跨多条链接（例如一个域名下的全部链接）。</param>
    public static SourceCitationStats Aggregate(IEnumerable<LinkCitationObservation> observations)
    {
        var byCheck = observations.GroupBy(item => item.CheckId).Select(group => group.First()).ToArray();
        if (byCheck.Length == 0) return SourceCitationStats.Empty;
        var engines = byCheck.GroupBy(item => item.Engine, StringComparer.Ordinal)
            .Select(group => new SourceEngineCount(group.Key, group.LongCount()))
            .OrderByDescending(item => item.Count).ThenBy(item => item.Engine, StringComparer.Ordinal)
            .ToArray();
        return new SourceCitationStats(byCheck.LongLength, engines, byCheck.Min(item => item.CapturedAt),
            byCheck.Max(item => item.CapturedAt));
    }

    /// <summary>规范化备注：去首尾空白，空白视为清空（null）；超过 <see cref="NoteMaxLength"/> 字返回 400 VALIDATION_FAILED。</summary>
    /// <param name="note">原始备注。</param>
    public static string? NormalizeNote(string? note)
    {
        var value = note?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > NoteMaxLength)
            throw new CollectorStoreException("VALIDATION_FAILED", $"域名备注不能超过 {NoteMaxLength} 字。", 400);
        return value;
    }
}
