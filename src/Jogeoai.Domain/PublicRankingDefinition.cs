namespace Jogeoai.Domain;

/// <summary>公开榜单的一个平台：公开地址段与国内 API 渠道 Provider 的对应。</summary>
/// <param name="Slug">公开地址段（小写），如 <c>/rankings/smartphone/doubao</c> 里的 doubao；结果快照的范围也用它标识平台。</param>
/// <param name="Provider">采集用的 Provider 标识，与 <see cref="AnswerProviderDefinition.Provider"/> 相同。</param>
/// <param name="Engine">该 Provider 的引擎代码，与 <see cref="ModelCatalog"/> 相同。</param>
/// <param name="DisplayName">公开显示的平台名称。</param>
public sealed record PublicRankingPlatform(string Slug, string Provider, string Engine, string DisplayName);

/// <summary>公开榜单的固定契约：榜单租户、口径版本、平台地址段。种子见迁移 076。</summary>
public static class PublicRankingDefinition
{
    /// <summary>
    /// 承载全部榜单采集（提问、采集轮次、回答与积分流水）的系统租户，种子见迁移 076。
    /// 没有成员、订阅和引导记录；榜单的计算只读这个租户的数据。
    /// </summary>
    public static readonly Guid TenantId = Guid.Parse("e01a0760-0000-4000-8000-000000000076");

    /// <summary>榜单指标的口径版本，写入每期的 <c>calc_version</c> 与结果快照。指标定义变化时升版本，已发布的各期不重算。</summary>
    public const string CalcVersion = "public-ranking-v1";

    /// <summary>
    /// 首期参与采集的 6 个国内 API 平台，按公开页面的筛选顺序排列。地址段发布后不能修改：它是公开地址和结果快照的一部分。
    /// </summary>
    public static IReadOnlyList<PublicRankingPlatform> Platforms { get; } =
    [
        new("doubao", "doubao_api", "doubao", "豆包"),
        new("deepseek", "deepseek_api", "deepseek", "DeepSeek"),
        new("qwen", "packy_qwen", "qwen", "千问"),
        new("yuanbao", "packy_yuanbao", "tencent_yuanbao", "腾讯元宝"),
        new("qingyan", "packy_glm", "zhipu_qingyan", "智谱清言"),
        new("kimi", "packy_kimi", "kimi", "Kimi"),
    ];

    /// <summary>按公开地址段查找平台。只接受固定的小写地址段，不做去空白或大小写转换；其他值返回空值。</summary>
    /// <param name="slug">地址段。</param>
    public static PublicRankingPlatform? TryGetBySlug(string? slug)
    {
        foreach (var platform in Platforms)
            if (string.Equals(platform.Slug, slug, StringComparison.Ordinal)) return platform;
        return null;
    }

    /// <summary>按 Provider 标识查找平台（区分大小写）；不是榜单平台时返回空值。</summary>
    /// <param name="provider">Provider 标识，如 <c>visibility_checks.provider</c>。</param>
    public static PublicRankingPlatform? TryGetByProvider(string? provider)
    {
        foreach (var platform in Platforms)
            if (string.Equals(platform.Provider, provider, StringComparison.Ordinal)) return platform;
        return null;
    }
}

/// <summary>榜单管理接口的业务错误码。</summary>
public static class PublicRankingErrorCodes
{
    /// <summary>输入不合规（名称、别名、排除词、问题、分类的长度或字符）：400。</summary>
    public const string InvalidInput = "PUBLIC_RANKING_INVALID_INPUT";

    /// <summary>别名在同一张榜单内重复，或与排除词相同：409。</summary>
    public const string TermConflict = "PUBLIC_RANKING_TERM_CONFLICT";

    /// <summary>问题文本与同一采集用品牌下未归档的提问（含已停用问题的提问）重复：409。</summary>
    public const string QuestionDuplicate = "PUBLIC_RANKING_QUESTION_DUPLICATE";

    /// <summary>
    /// 问题集过大：新增或恢复问题后启用的问题会超过 <see cref="PublicRankingAdminLimits.MaxActiveQuestions"/> 个时 409；
    /// 建采集时问题快照超过 <see cref="PublicRankingAdminLimits.MaxQuestionSnapshotBytes"/> 字节时这一期记为 failed 并用这个错误码。
    /// </summary>
    public const string QuestionLimit = "PUBLIC_RANKING_QUESTION_LIMIT";

    /// <summary>公开示例问题超过上限：400。</summary>
    public const string ExampleLimit = "PUBLIC_RANKING_EXAMPLE_LIMIT";

    /// <summary>写操作携带的版本与当前版本不一致（已被其他管理员修改）：409。</summary>
    public const string VersionConflict = "PUBLIC_RANKING_VERSION_CONFLICT";

    /// <summary>启用榜单时没有启用的问题，或启用的品牌少于 2 个：409。</summary>
    public const string NotReady = "PUBLIC_RANKING_NOT_READY";

    /// <summary>发布时「全部」范围样本不足：409。</summary>
    public const string SampleInsufficient = "PUBLIC_RANKING_SAMPLE_INSUFFICIENT";

    /// <summary>发布时未配置申诉邮箱（<c>PublicRanking:ContactEmail</c>）：409。</summary>
    public const string ContactMissing = "PUBLIC_RANKING_CONTACT_MISSING";

    /// <summary>这一期当前的状态不允许该操作：409。</summary>
    public const string InvalidState = "PUBLIC_RANKING_INVALID_STATE";

    /// <summary>榜单相关的表不存在（迁移 076 未执行）：503。</summary>
    public const string SchemaNotMigrated = "PUBLIC_RANKING_SCHEMA_NOT_MIGRATED";
}
