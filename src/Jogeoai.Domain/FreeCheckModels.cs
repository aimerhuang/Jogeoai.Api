namespace Jogeoai.Domain;

/// <summary>免费体检的三项输入。</summary>
/// <param name="BrandName">本品牌名称。</param><param name="Category">核心品类词。</param><param name="CompetitorName">竞品名称。</param>
public sealed record FreeCheckInput(string BrandName, string Category, string CompetitorName);

/// <summary>访客接收报告的方式。</summary>
/// <param name="Email">规范化后的收件邮箱；不得写入日志或返回给前端。</param>
/// <param name="ContactConsent">是否勾选了「愿意让顾问联系我」；未勾选时邮箱在报告发出后清除。</param>
public sealed record FreeCheckContact(string Email, bool ContactConsent);

/// <summary>参与免费体检的 AI 平台。</summary>
/// <param name="Engine">平台代码。</param><param name="DisplayName">平台名称。</param>
public sealed record FreeCheckPlatform(string Engine, string DisplayName);

/// <summary>首页表单的可用性与当日剩余名额。</summary>
/// <param name="Available">当前是否可以创建体检。</param><param name="ReasonCode">不可用的业务原因码。</param>
/// <param name="Platforms">当前可用的 AI 平台。</param><param name="QuestionCount">每份体检的提问数。</param>
/// <param name="DailyRemaining">剩余全站名额。</param>
/// <param name="Captcha">提交前需要完成的人机验证的公开参数；为空表示不需要验证。</param>
public sealed record FreeCheckAvailability(bool Available, string? ReasonCode, IReadOnlyList<FreeCheckPlatform> Platforms,
    int QuestionCount, int DailyRemaining, FreeCheckCaptchaView? Captcha = null);

/// <summary>前端加载人机验证组件所需的公开参数，不含任何密钥。</summary>
/// <param name="Service">验证服务，目前只有 aliyun（阿里云验证码 2.0，弹出式无痕验证）。</param>
/// <param name="SceneId">场景 ID。</param>
/// <param name="Prefix">身份标。</param>
/// <param name="Region">区域：cn 或 sgp。</param>
public sealed record FreeCheckCaptchaView(string Service, string SceneId, string Prefix, string Region);

/// <summary>已创建的免费体检及其访问令牌。</summary>
/// <param name="Token">用于回看报告的令牌。</param><param name="TotalChecks">本次实际创建的检测数。</param>
/// <param name="Platforms">本次参与检测的平台。</param><param name="CollectDeadlineAt">本次采集截止时间。</param>
/// <param name="ExpiresAt">报告链接的过期时间。</param>
public sealed record FreeCheckCreated(string Token, int TotalChecks, IReadOnlyList<FreeCheckPlatform> Platforms,
    DateTimeOffset CollectDeadlineAt, DateTimeOffset ExpiresAt);

/// <summary>报告页及引导预填共用的体检结果。</summary>
/// <param name="Status">报告状态，generating 为生成中，ready 为已结束。</param><param name="BrandName">品牌名。</param>
/// <param name="Category">品类词。</param><param name="CompetitorName">竞品名。</param>
/// <param name="Prompts">本次实际采集的三个提问，按模板顺序排列。</param><param name="CompletedChecks">已结束的检测数。</param>
/// <param name="TotalChecks">检测总数。</param><param name="Unlocked">当前会话可查看完整报告。</param>
/// <param name="Report">已结束的简报，生成期间为空。</param>
/// <param name="Platforms">本次参与检测的平台，按平台目录顺序排列；生成期间也返回。</param>
/// <param name="RequestedAt">提交体检的时间。</param>
/// <param name="ExpiresAt">报告链接的过期时间。</param>
/// <param name="EmailDelivery">报告邮件的发送情况；没有留邮箱的旧体检为空。</param>
/// <param name="Insight">体检解读，访客可见全部内容；只在 <paramref name="InsightStatus"/> 为 ready 时有值。</param>
/// <param name="InsightStatus">解读的状态：pending 为正在整理，ready 为已有，none 为没有、页面不用再等；报告还在生成时为空。</param>
public sealed record FreeCheckResult(string Status, string BrandName, string Category, string CompetitorName,
    IReadOnlyList<string> Prompts, int CompletedChecks, int TotalChecks, bool Unlocked, FreeCheckReportView? Report,
    IReadOnlyList<FreeCheckPlatform> Platforms, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt,
    FreeCheckEmailDeliveryView? EmailDelivery = null, FreeCheckInsight? Insight = null, string? InsightStatus = null);

/// <summary>报告邮件的发送情况。</summary>
/// <param name="Status">waiting 为等待报告生成或等待重试，sending 为正在发送，sent 为已发送，failed 为不会再发送。</param>
/// <param name="MaskedEmail">打码后的收件邮箱，例如 z***@163.com；报告过期清理后为空。</param>
public sealed record FreeCheckEmailDeliveryView(string Status, string? MaskedEmail);

/// <summary>一条尚未结束的检测对应的采集任务状态，用于判断体检是否停滞。</summary>
/// <param name="AttemptCount">该任务已被领取的次数。</param>
/// <param name="InFlight">当前是否有设备持有未过期的租约。</param>
public sealed record FreeCheckOpenTask(int AttemptCount, bool InFlight);

/// <summary>用于投影的检测终态及其监控快照。</summary>
/// <param name="PromptIndex">在本次体检提问列表中的下标，从 0 开始。</param><param name="Platform">建单时的平台。</param>
/// <param name="CheckStatus">检测的真实终态。</param><param name="Detail">成功检测的监控详情，含已确认无回答的检测。</param>
public sealed record FreeCheckCheckFact(int PromptIndex, FreeCheckPlatform Platform, string CheckStatus, MonitoringAnswerDetailView? Detail);

/// <summary>两个品类提问的提及对比，按回答条数计。</summary>
/// <param name="BrandMentions">提及本品牌的回答数。没有有效分析时为空。</param>
/// <param name="CompetitorMentions">提及竞品的回答数。没有有效分析时为空。</param>
/// <param name="EligibleAnswers">具有回答且主体分析有效的品类检测数。</param>
public sealed record FreeCheckComparison(int? BrandMentions, int? CompetitorMentions, int EligibleAnswers);

/// <summary>已判定正、中、负的回答数。</summary>
/// <param name="Positive">正面条数。</param><param name="Neutral">中性条数。</param><param name="Negative">负面条数。</param>
/// <param name="Total">三类有效判定的合计。</param>
public sealed record FreeCheckSentiment(int Positive, int Neutral, int Negative, int Total);

/// <summary>规范化主机的引用次数。</summary>
/// <param name="Domain">规范化的域名。</param><param name="Count">该主机的引用条数，包含重复引用。</param>
public sealed record FreeCheckDomainCount(string Domain, int Count);

/// <summary>一个实际提问和平台组合的报告结果。</summary>
/// <param name="PromptIndex">提问下标，从 0 开始。</param><param name="Engine">平台代码。</param><param name="DisplayName">平台名称。</param>
/// <param name="Status">done 表示有回答，no_answer 表示成功但无回答，not_collected 表示未采集。</param>
/// <param name="BrandMentioned">是否提及品牌，无有效分析时为空。</param>
/// <param name="BrandRank">本品牌与竞品在同一条回答里都被提及时，两者的先后：1 表示本品牌先于竞品出现，2 表示晚于竞品。
/// 它不是回答推荐清单里的名次；只提及其中一方或无法取得出现位置时为空。</param>
/// <param name="CompetitorMentioned">是否提及竞品，无有效分析时为空。</param><param name="CitationCount">来源总数，无法判断时为空。</param>
/// <param name="Summary">公开的回答摘要，至多 120 个字符。</param><param name="Answer">完整回答，仅对已登录用户提供。</param>
/// <param name="Citations">按原位置排列的带链接引用，仅对已登录用户提供。</param>
/// <param name="SourcesWithoutUrl">回答中没有链接的来源，仅对已登录用户提供。</param>
public sealed record FreeCheckCell(int PromptIndex, string Engine, string DisplayName, string Status,
    bool? BrandMentioned, int? BrandRank, bool? CompetitorMentioned, int? CitationCount,
    string? Summary, string? Answer, IReadOnlyList<AnalysisCitationView>? Citations, IReadOnlyList<AppSourceWithoutUrlView>? SourcesWithoutUrl);

/// <summary>已经生成的可见度体检简报。</summary>
/// <param name="Comparison">两条品类提问的提及对比。</param><param name="Matrix">建单时每个提问与平台的检测结果。</param>
/// <param name="Sentiment">已有结果的情感统计，无有效判定时为空。</param><param name="Domains">按引用次数降序、域名升序排列的来源。</param>
/// <param name="Partial">本次体检包含未采集的检测。</param><param name="LockedCitationCount">游客视图隐藏的引用链接数。</param>
/// <param name="LockedDomainCount">游客视图隐藏的来源域名数。</param>
public sealed record FreeCheckReportView(FreeCheckComparison Comparison, IReadOnlyList<FreeCheckCell> Matrix,
    FreeCheckSentiment? Sentiment, IReadOnlyList<FreeCheckDomainCount> Domains, bool Partial, int LockedCitationCount, int LockedDomainCount)
{
    /// <summary>裁剪全部回答正文和引用明细，并只公开前五个域名。</summary>
    public FreeCheckReportView ForGuest() => this with
    {
        Matrix = Matrix.Select(cell => cell with { Answer = null, Citations = null, SourcesWithoutUrl = null }).ToArray(),
        Domains = Domains.Take(5).ToArray(),
        LockedCitationCount = LockedCitationCount + Matrix.Sum(cell => cell.Citations?.Count ?? 0),
        LockedDomainCount = LockedDomainCount + Math.Max(0, Domains.Count - 5)
    };
}
