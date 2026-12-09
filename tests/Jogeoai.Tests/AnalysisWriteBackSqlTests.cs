using System.Globalization;
using System.Text;
using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using Xunit.Abstractions;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 共用隔离库 jogeoai_stage3_verified_20260927 并经 ProcessPendingAsync 领取全库分析工作项的测试类（明细分析、写回批量写入），
/// 彼此不能交错：一个类造的工作项会被另一个类的领取处理，写回计数器与断言都会失真。
/// </summary>
[CollectionDefinition(Name)]
public sealed class AnalysisStage3SqlCollection
{
    public const string Name = "Analysis stage3 SQL";
}

/// <summary>仅在设置 JOGEOAI_STAGE3_TEST_CONNECTION 时运行。</summary>
public sealed class Stage3MySqlFactAttribute : FactAttribute
{
    public Stage3MySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_STAGE3_TEST_CONNECTION")))
            Skip = "需提供已执行全部迁移的独立测试库 JOGEOAI_STAGE3_TEST_CONNECTION（库名 jogeoai_stage3_verified_20260927）。";
    }
}

/// <summary>
/// 分析写回批量写入（第二批 W1）的隔离库测试（JOGEOAI_STAGE3_TEST_CONNECTION，库名必须是 jogeoai_stage3_verified_20260927）。
/// 每个用例新建自己的租户和品牌，结束时删除该租户的全部行。
/// 金样用例：用一批有代表性的 Check 走完整写回，把 9 张表（7 张逐行写入的事实表、check_analysis、check_detailed_completions）
/// 按标签替换 ID、排除不确定列后导出，与改动前的构建生成的金样文件 Golden/AnalysisWriteBack.golden.txt 逐行比对。
/// 设置 JOGEOAI_WRITE_BACK_GOLDEN_OUT=文件路径 时只把导出写到该路径，不比对（用于生成金样）。
/// </summary>
[Collection(AnalysisStage3SqlCollection.Name)]
public sealed class AnalysisWriteBackSqlTests(ITestOutputHelper output)
{
    private const string DatabaseName = "jogeoai_stage3_verified_20260927";
    private const string Worker = "w1-write-back-worker";

    // 每张表排除的列：写入时间（UTC_TIMESTAMP(6)）、随机主键 mention_evidence.id、自增事件 ID 及引用它的 completed_event_id。
    private static readonly (string Table, string[] Excluded)[] GoldenTables =
    [
        ("check_analysis", ["completed_event_id", "completed_at"]),
        ("check_subject_presence", []),
        ("mention_evidence", ["id", "created_at"]),
        ("check_query_events", []),
        ("query_term_facts", []),
        ("google_internal_events", []),
        ("citation_events", []),
        ("citation_classifications", []),
        ("check_detailed_completions", ["completed_event_id", "completed_at"]),
    ];

    [Stage3MySqlFact]
    public async Task GoldenFixture_WritesTheSameRowsAsTheRowByRowWriter()
    {
        var cs = ConnectionString();
        // 免费套餐每个租户只能建一个品牌，所以两个品牌各用一个租户。
        Guid[] tenants = [Guid.NewGuid(), Guid.NewGuid()];
        try
        {
            var fixture = await SeedGoldenFixtureAsync(cs, tenants[0], tenants[1]);
            await ProcessUntilCompletedAsync(cs, new AnalysisStore(new MySqlDatabase(cs)), tenants, fixture.Checks.Count);
            var export = await ExportAsync(cs, fixture);
            var target = Environment.GetEnvironmentVariable("JOGEOAI_WRITE_BACK_GOLDEN_OUT");
            if (!string.IsNullOrWhiteSpace(target))
            {
                await File.WriteAllTextAsync(target, export, new UTF8Encoding(false));
                output.WriteLine($"金样已写入 {target}（{export.Length:N0} 个字符），本次不比对。");
                return;
            }
            var golden = await File.ReadAllTextAsync(GoldenPath());
            var expected = golden.Split('\n');
            var actual = export.Split('\n');
            for (var line = 0; line < Math.Min(expected.Length, actual.Length); line++)
                Assert.True(expected[line] == actual[line],
                    $"第 {line + 1} 行与金样不同。\n金样：{Preview(expected[line])}\n实际：{Preview(actual[line])}");
            Assert.Equal(expected.Length, actual.Length);
            output.WriteLine($"与金样逐行一致：{actual.Length:N0} 行。");
        }
        finally
        {
            foreach (var tenant in tenants) await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant);
        }
    }

    // 一个搜索词含 2,000 个不同的词：比较词 2,002 条（加上 Prompt 的两个词），写回往返不超过 30 次（逐行写入时约 2,018 次）。
    [Stage3MySqlFact]
    public Task TwoThousandCompareTerms_WriteBackInAtMostThirtyRoundTrips() => WithBrandAsync("w1 two thousand terms", async (cs, brand) =>
    {
        var query = string.Join(' ', Words(2000));
        var check = await SeedCheckAsync(cs, brand.Check("Acme is recommended.", [query], [("https://media.test/news/1", "Media")]));
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));

        Assert.Equal(1, await analyzer.ProcessPendingAsync(Worker, 100));
        var terms = DetailedAnalyticsRules.CompareTerms(query, Prompt, "en-US")!;
        Assert.Equal(2002, terms.Count);
        Assert.Equal(("completed", 2002L), (await WorkStatusAsync(cs, check), await RowsOfAsync(cs, "query_term_facts", check)));
        Assert.Equal(ExpectedTermRows([query]), await StoredTermRowsAsync(cs, check));
        Assert.Equal(1, await RowsOfAsync(cs, "check_query_events", check));
        Assert.Equal(1, await RowsOfAsync(cs, "citation_events", check));
        Assert.Equal(1, await RowsOfAsync(cs, "mention_evidence", check));
        Assert.Equal(2048, (await RowsAsync(cs, "SELECT CHAR_LENGTH(original_query) FROM check_query_events WHERE check_id = UUID_TO_BIN(@check);",
            ("@check", check.ToString())))[0][0] is { } length ? int.Parse(length, CultureInfo.InvariantCulture) : 0);
        output.WriteLine($"2,002 条比较词的 Check：写回往返 {analyzer.WriteBackRoundTrips} 次。");
        // 事务 3（隔离级别、开始、提交）+ 栅栏、守卫、事件、Check 事实、主体、证据、Check 读取、引用读取、搜索词事件 9
        // + 比较词 5 批（2,002 ÷ 500）+ 外部引用 1 + 完成证明、完成 2 = 20。
        Assert.Equal(20, analyzer.WriteBackRoundTrips);
        Assert.InRange(analyzer.WriteBackRoundTrips, 1, 30);
    });

    // query_term_facts 达 7,892 行（本机单条 Check 的最大值）：分 16 批写入，没有 packet 超限，行数正确。
    [Stage3MySqlFact]
    public Task MaximumObservedTermRows_WriteWithoutExceedingThePacketLimit() => WithBrandAsync("w1 max term rows", async (cs, brand) =>
    {
        // 4 个搜索词，每个含 1,971 个词，比较词各 1,973 条（加上 Prompt 的两个词），共 7,892 条。
        var shared = Words(1970).ToArray();
        var queries = Enumerable.Range(1, 4).Select(index => $"q{index} " + string.Join(' ', shared)).ToArray();
        var check = await SeedCheckAsync(cs, brand.Check("Acme and more Acme.", queries, []));
        var analyzer = new AnalysisStore(new MySqlDatabase(cs));

        Assert.Equal(1, await analyzer.ProcessPendingAsync(Worker, 100));
        Assert.Equal(7892, queries.Sum(query => DetailedAnalyticsRules.CompareTerms(query, Prompt, "en-US")!.Count));
        Assert.Equal(("completed", 7892L), (await WorkStatusAsync(cs, check), await RowsOfAsync(cs, "query_term_facts", check)));
        Assert.Equal(ExpectedTermRows(queries), await StoredTermRowsAsync(cs, check));
        Assert.Equal(4, await RowsOfAsync(cs, "check_query_events", check));
        Assert.Equal(2, await RowsOfAsync(cs, "mention_evidence", check));
        output.WriteLine($"7,892 条比较词的 Check：写回往返 {analyzer.WriteBackRoundTrips} 次（比较词 16 批）。");
        // 固定 14 次（同上，没有外部引用）+ 比较词 16 批（7,892 ÷ 500）= 30。
        Assert.Equal(14 + 16, analyzer.WriteBackRoundTrips);
    });

    // 配置缺失（发布版本的快照没有 terms）：没有命中，外部引用归属 unknown、依据 configuration_missing、主体为空。
    [Stage3MySqlFact]
    public Task MissingConfiguration_WritesUnknownOwnershipForExternalCitations() => WithBrandAsync("w1 missing config", async (cs, brand) =>
    {
        var check = await SeedCheckAsync(cs, brand.Check("Acme is here.", ["acme tools"],
            [($"https://{brand.Domain}/a", "Own"), ("https://other.test/b", "Other"), ("https://www.google.com/search?q=acme", null)]));
        await new AnalysisStore(new MySqlDatabase(cs)).ProcessPendingAsync(Worker, 100);

        Assert.Equal("completed", await WorkStatusAsync(cs, check));
        Assert.Equal("True", (await RowsAsync(cs, "SELECT configuration_missing FROM check_analysis WHERE check_id = UUID_TO_BIN(@check);",
            ("@check", check.ToString())))[0][0]);
        Assert.Equal(0, await RowsOfAsync(cs, "check_subject_presence", check));
        var classifications = await RowsAsync(cs, """
            SELECT ownership, rule_basis, subject_id IS NULL FROM citation_classifications WHERE check_id = UUID_TO_BIN(@check);
            """, ("@check", check.ToString()));
        Assert.Equal(2, classifications.Count);
        Assert.All(classifications, row => Assert.Equal("unknown|configuration_missing|1", string.Join("|", row)));
        Assert.Equal(1, await RowsOfAsync(cs, "google_internal_events", check));
    }, removeTerms: true);

    // 唯一键冲突（预先放入一条重复的比较词）：所在批次失败，整条 Check 回滚，工作项记为 failed；日志只有表名、批次和行数。
    [Stage3MySqlFact]
    public Task DuplicateKeyInABatch_RollsBackTheWholeCheckAndFailsTheWorkItem() => WithBrandAsync("w1 duplicate key", async (cs, brand) =>
    {
        const string query = "alpha beta";
        var check = await SeedCheckAsync(cs, brand.Check("Acme answer.", [query], [("https://media.test/news/2", "Media")]));
        var release = Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(published_release_id) FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site);",
            ("@site", brand.Site.ToString())))[0][0]!);
        await ExecAsync(cs, """
            SET SESSION foreign_key_checks = 0;
            INSERT INTO query_term_facts (release_id, check_id, query_hash, term_hash, term, relation, tokenizer_version)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), @queryHash, @termHash, 'ALPHA', 'added', 'term-v1');
            SET SESSION foreign_key_checks = 1;
            """, ("@release", release.ToString()), ("@check", check.ToString()),
            ("@queryHash", AnalysisStore.DetailHash(DetailedAnalyticsRules.Key(query))), ("@termHash", AnalysisStore.DetailHash("ALPHA")));
        var logger = new CapturingLogger();
        var analyzer = new AnalysisStore(new MySqlDatabase(cs), logger);

        Assert.Equal(1, await analyzer.ProcessPendingAsync(Worker, 100));
        Assert.Equal("failed|ANALYSIS_ERROR|1", string.Join("|", (await RowsAsync(cs, """
            SELECT status, error_code, attempt_count FROM analysis_check_work WHERE check_id = UUID_TO_BIN(@check);
            """, ("@check", check.ToString())))[0]));
        foreach (var table in new[] { "analysis_events", "check_analysis", "check_subject_presence", "mention_evidence",
                     "check_query_events", "citation_events", "citation_classifications", "check_detailed_completions" })
            Assert.True(await RowsOfAsync(cs, table, check) == 0, $"{table} 应已回滚。");
        Assert.Equal(1, await RowsOfAsync(cs, "query_term_facts", check));
        var message = Assert.Single(logger.Messages);
        Assert.Equal("分析写回批量写入失败：query_term_facts 第 1/1 批，4 行，MySQL 错误码 1062。", message);
        Assert.DoesNotContain("ALPHA", message, StringComparison.OrdinalIgnoreCase);
    });

    private const string Prompt = "best tools";

    internal sealed record Brand(Guid Tenant, Guid Site, Guid Prompt, string Domain, SeededRun Run)
    {
        internal CheckSeed Check(string answer, IReadOnlyList<string> queries, IReadOnlyList<(string Url, string? Title)> citations)
            => new(Tenant, Site, Run.Run, Run.Cloro, Prompt, 1, answer, queries, queries.Count > 0 ? "available" : "empty", citations);
    }

    // 新租户、一个品牌（Acme）和一个英文 Prompt。领取是全库的：开始前确认库里没有别的未完成工作项，否则计数器会算进别的 Check。
    private static async Task WithBrandAsync(string name, Func<string, Brand, Task> body, bool removeTerms = false)
    {
        var cs = ConnectionString();
        Assert.Equal(0, await CountAsync(cs, """
            SELECT COUNT(*) FROM analysis_check_work w JOIN analysis_releases r ON r.id = w.release_id
            WHERE r.status IN ('published','building')
              AND (w.status IN ('pending','processing') OR (w.status = 'failed' AND w.attempt_count < 5));
            """));
        var tenant = Guid.NewGuid();
        try
        {
            await InsertTenantAsync(cs, tenant, name);
            var management = new ManagementStore(new MySqlDatabase(cs));
            var domain = $"{tenant:N}.write-back.test";
            var brand = await management.CreateBrandAsync(tenant, new BrandWrite("Acme", domain, Description: "测试品牌提供设备与服务。"));
            var prompt = await management.CreatePromptAsync(tenant, brand.SiteId, new PromptWrite(Prompt));
            if (removeTerms) await RemoveTermsAsync(cs, tenant, brand.SiteId);
            await body(cs, new Brand(tenant, brand.SiteId, prompt.PromptId, domain, await SeedRunAsync(cs, tenant, brand.SiteId)));
        }
        finally { await AppSiteTargetsSqlTests.DeleteTenantAsync(cs, tenant); }
    }

    // 互不相同的短词（w0000、w0001…），英文分词后各成一个词项。
    private static IEnumerable<string> Words(int count) => Enumerable.Range(0, count).Select(index => $"w{index:x4}");

    // 比较词行直接按规则算出（不经 AnalysisStore 的行构造），与库里的行逐行比较。
    private static string[] ExpectedTermRows(IReadOnlyList<string> queries)
        => [.. queries.SelectMany(query => DetailedAnalyticsRules.CompareTerms(query, Prompt, "en-US")!.Select(term =>
                $"{AnalysisStore.DetailHash(DetailedAnalyticsRules.Key(query))}|{AnalysisStore.DetailHash(term.Text)}|{term.Text}|{term.Relation}|{DetailedAnalyticsRules.TokenizerVersion}"))
            .Order(StringComparer.Ordinal)];

    private static async Task<string[]> StoredTermRowsAsync(string cs, Guid check)
        => [.. (await RowsAsync(cs, """
            SELECT query_hash, term_hash, term, relation, tokenizer_version FROM query_term_facts WHERE check_id = UUID_TO_BIN(@check);
            """, ("@check", check.ToString()))).Select(row => string.Join('|', row)).Order(StringComparer.Ordinal)];

    private static async Task<string?> WorkStatusAsync(string cs, Guid check)
        => (await RowsAsync(cs, "SELECT status FROM analysis_check_work WHERE check_id = UUID_TO_BIN(@check);", ("@check", check.ToString())))
            .SingleOrDefault()?[0];

    private static Task<long> RowsOfAsync(string cs, string table, Guid check)
        => CountAsync(cs, $"SELECT COUNT(*) FROM `{table}` WHERE check_id = UUID_TO_BIN(@check);", ("@check", check.ToString()));

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<AnalysisStore>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }

    internal sealed record GoldenFixture(IReadOnlyList<Guid> Sites, IReadOnlyList<Guid> Checks, IReadOnlyDictionary<Guid, string> Labels);

    // 有代表性的一批 Check：中英文搜索词与比较词、重复与排除的搜索词、超过 2,048 个标量的搜索词、超过 256 个字符的词项、
    // 外部引用（自有、竞品、第三方、重复 URL、片段、www）、Google 搜索与购物链接、多主体命中、配置缺失、国内网页采集的证据恢复、空回答。
    private static async Task<GoldenFixture> SeedGoldenFixtureAsync(string cs, Guid tenant, Guid otherTenant)
    {
        var labels = new Dictionary<Guid, string> { [tenant] = "tenant:A", [otherTenant] = "tenant:B" };
        var checks = new List<Guid>();
        await InsertTenantAsync(cs, tenant, "w1 write-back golden A");
        await InsertTenantAsync(cs, otherTenant, "w1 write-back golden B");
        var management = new ManagementStore(new MySqlDatabase(cs));

        // 品牌 A：配置完整，品牌与两个竞品都有别名和域名。
        var acme = await management.CreateBrandAsync(tenant, new BrandWrite("Acme", "golden-acme.test",
            Aliases: ["艾克美"], AdditionalDomains: ["acme.test"], Description: "测试品牌提供设备与服务。"));
        var beta = await management.CreateCompetitorAsync(tenant, acme.SiteId,
            new CompetitorWrite("Beta", Aliases: ["贝塔"], Domains: ["beta.test"]));
        var ulink = await management.CreateCompetitorAsync(tenant, acme.SiteId,
            new CompetitorWrite("优联", Domains: ["ulink.test"]));
        labels[acme.SiteId] = "site:A";
        labels[beta.CompetitorId] = "subject:Beta";
        labels[ulink.CompetitorId] = "subject:优联";
        var english = await management.CreatePromptAsync(tenant, acme.SiteId, new PromptWrite("best tools for teams"));
        var chinese = await management.CreatePromptAsync(tenant, acme.SiteId, new PromptWrite("团队协作工具推荐", Locale: "zh-CN"));

        // 品牌 B：首次入队前把当前修订的 terms 去掉，发布版本的快照因此不完整（配置缺失）。
        var gamma = await management.CreateBrandAsync(otherTenant, new BrandWrite("Gamma", "golden-gamma.test",
            Description: "测试品牌提供设备与服务。"));
        labels[gamma.SiteId] = "site:B";
        var gammaPrompt = await management.CreatePromptAsync(otherTenant, gamma.SiteId, new PromptWrite("gamma tools"));
        await RemoveTermsAsync(cs, otherTenant, gamma.SiteId);

        var runA = await SeedRunAsync(cs, tenant, acme.SiteId);
        var runB = await SeedRunAsync(cs, otherTenant, gamma.SiteId);

        void Add(string label, Guid check) { labels[check] = label; checks.Add(check); }

        Add("check:C1-en", await SeedCheckAsync(cs, new CheckSeed(tenant, acme.SiteId, runA.Run, runA.Cloro, english.PromptId, 1,
            "Acme is a strong pick. Beta follows closely; 优联 is popular in China. See acme.test or www.beta.test for details. "
            + "Many teams still choose Acme, and Beta's pricing page compares both.",
            ["best tools for teams", "tool comparison for remote teams", "Tool  Comparison for REMOTE teams", "N/A",
                "acme vs beta pricing 2026"], "available",
            [("https://acme.test/x#section", "Own title"), ("https://acme.test/x", "Own title again"),
                ("https://www.beta.test/product", "Beta product"), ("https://media.test/news/1?id=2", "Media article"),
                ("https://www.google.com/search?q=best+tools+for+teams", null),
                ("https://www.google.com/shopping/product/123?q=acme+widget", "Acme Widget"),
                ("https://github.com/acme/repo", "Acme repo"), ("https://docs.thirdparty.test/docs/guide", "Guide"),
                ("https://ulink.test/p?ref=1", "优联产品")])));
        Add("check:C2-zh", await SeedCheckAsync(cs, new CheckSeed(tenant, acme.SiteId, runA.Run, runA.Cloro, chinese.PromptId, 1,
            "推荐艾克美和贝塔，优联也很好。访问www.acme.test获取更多信息，贝塔的官网是 beta.test。",
            ["团队协作工具推荐", "最好的团队协作工具 2026", "协作 软件 对比 Acme"], "available",
            [("https://zhihu.test/question/1", "知乎：团队协作工具"), ("https://ulink.test/p", "优联产品"),
                ("https://www.acme.test/zh/", "艾克美中文")], Locale: "zh-CN")));
        // 搜索词超过 2,048 个标量（含 4 字节字符），并含一个超过 256 个字符的词项；命中贴近回答首尾。
        var longQuery = "Acme " + new string('z', 300) + " " + string.Join(' ', Enumerable.Range(1, 400).Select(i => $"w{i:D3}"))
            + " 😀 tail";
        Add("check:C3-long", await SeedCheckAsync(cs, new CheckSeed(tenant, acme.SiteId, runA.Run, runA.Cloro, english.PromptId, 2,
            "Acme" + new string('.', 120) + "Beta", [longQuery, "best tools for teams"], "available",
            [("https://www.acme.test/", "Home")])));
        // 国内网页采集：citations 表只有一条，已接受的提交另有一条，分析时补回。
        var collected = await SeedCheckAsync(cs, new CheckSeed(tenant, acme.SiteId, runA.Run, runA.Domestic, chinese.PromptId, 1,
            "豆包的回答提到艾克美。", ["豆包 搜索 协作工具"], "available",
            [("https://news.test/a", "新闻甲")], Locale: "zh-CN", Provider: "domestic_collector", Engine: "doubao", Country: "CN"));
        await SeedAcceptedSubmissionAsync(cs, tenant, runA.Run, collected, """
            [{"url":"https://news.test/a","title":"新闻甲"},{"url":"https://blog.test/b","title":"博客乙","Position":2}]
            """);
        Add("check:C4-collector", collected);
        Add("check:C5-empty", await SeedCheckAsync(cs, new CheckSeed(tenant, acme.SiteId, runA.Run, runA.Cloro, english.PromptId, 3,
            "", [], "empty", [])));
        Add("check:C6-missing-config", await SeedCheckAsync(cs, new CheckSeed(otherTenant, gamma.SiteId, runB.Run, runB.Cloro, gammaPrompt.PromptId, 1,
            "Gamma is mentioned here.", ["gamma tools compared"], "available",
            [("https://golden-gamma.test/a", "Gamma"), ("https://www.google.com/search?q=gamma+tools", null),
                ("https://other.test/b", "Other")])));

        // 发布版本与快照里的品牌主体 ID（缺省为站点 ID）。
        foreach (var row in await RowsAsync(cs, """
            SELECT BIN_TO_UUID(r.id), BIN_TO_UUID(r.site_id), r.version, r.subject_snapshot FROM analysis_releases r
            WHERE r.tenant_id IN (UUID_TO_BIN(@tenant), UUID_TO_BIN(@other));
            """, ("@tenant", tenant.ToString()), ("@other", otherTenant.ToString())))
        {
            var site = labels[Guid.Parse(row[1]!)];
            labels[Guid.Parse(row[0]!)] = $"release:{site}:v{row[2]}";
            using var snapshot = JsonDocument.Parse(row[3]!);
            if (snapshot.RootElement.TryGetProperty("brandId", out var brandId) && Guid.TryParse(brandId.GetString(), out var brand)
                && !labels.ContainsKey(brand))
                labels[brand] = $"subject:brand-{site}";
        }
        return new GoldenFixture([acme.SiteId, gamma.SiteId], checks, labels);
    }

    private static async Task<string> ExportAsync(string cs, GoldenFixture fixture)
    {
        var builder = new StringBuilder();
        var list = string.Join(",", fixture.Checks.Select(id => $"UUID_TO_BIN('{id}')"));
        builder.Append("# analysis_events rows=").Append(await CountAsync(cs, $"SELECT COUNT(*) FROM analysis_events WHERE check_id IN ({list});"))
            .Append('\n');
        foreach (var (table, excluded) in GoldenTables)
        {
            var columns = (await RowsAsync(cs, """
                SELECT column_name, data_type FROM information_schema.columns
                WHERE table_schema = DATABASE() AND table_name = @table ORDER BY ordinal_position;
                """, ("@table", table))).Where(column => !excluded.Contains(column[0])).ToArray();
            Assert.NotEmpty(columns);
            var select = string.Join(", ", columns.Select(column => column[1] == "binary" ? $"BIN_TO_UUID(`{column[0]}`)" : $"`{column[0]}`"));
            var lines = (await RowsAsync(cs, $"SELECT {select} FROM `{table}` WHERE check_id IN ({list});"))
                .Select(row => string.Join('\t', row.Select((value, index) => Render(value, columns[index][1]!, fixture.Labels))))
                .Order(StringComparer.Ordinal).ToArray();
            builder.Append("## ").Append(table).Append(" (").AppendJoin(", ", columns.Select(column => column[0]))
                .Append(") rows=").Append(lines.Length).Append('\n');
            foreach (var line in lines) builder.Append(line).Append('\n');
        }
        Assert.Equal(fixture.Checks.Count, await CountAsync(cs, $"SELECT COUNT(*) FROM check_analysis WHERE check_id IN ({list});"));
        return builder.ToString();
    }

    private static string Render(string? value, string dataType, IReadOnlyDictionary<Guid, string> labels)
    {
        if (value is null) return "NULL";
        if (dataType == "binary")
            return labels.TryGetValue(Guid.Parse(value), out var label) ? label : throw new InvalidOperationException($"金样导出遇到未登记的 ID {value}。");
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
    }

    private static string Preview(string line) => line.Length <= 400 ? line : line[..400] + "…";

    private static string GoldenPath()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Golden", "AnalysisWriteBack.golden.txt"));

    internal static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("JOGEOAI_STAGE3_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(value), "未设置 JOGEOAI_STAGE3_TEST_CONNECTION。");
        Assert.Equal(DatabaseName, new MySqlConnectionStringBuilder(value!).Database);
        return value!;
    }

    internal sealed record SeededRun(Guid Run, Guid Cloro, Guid Domestic);

    internal static async Task<SeededRun> SeedRunAsync(string cs, Guid tenant, Guid site)
    {
        var run = new SeededRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecAsync(cs, """
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key,
                requested_at, total_checks, succeeded_checks, created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'succeeded', @key,
                UTC_TIMESTAMP(6), 10, 10, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode, country, locale, created_at)
            VALUES (UUID_TO_BIN(@cloro), UUID_TO_BIN(@run), 'chatgpt', 'cloro', SHA2(CONCAT(@run, ':cloro'), 256),
                    'scraped', 'US', 'en-US', UTC_TIMESTAMP(6)),
                   (UUID_TO_BIN(@domestic), UUID_TO_BIN(@run), 'doubao', 'domestic_collector', SHA2(CONCAT(@run, ':domestic'), 256),
                    'scraped', 'CN', 'zh-CN', UTC_TIMESTAMP(6));
            """, ("@run", run.Run.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()),
            ("@key", Guid.NewGuid().ToString()), ("@cloro", run.Cloro.ToString()), ("@domestic", run.Domestic.ToString()));
        return run;
    }

    internal sealed record CheckSeed(Guid Tenant, Guid Site, Guid Run, Guid Target, Guid Prompt, int Sample, string? Answer,
        IReadOnlyList<string> Queries, string Availability, IReadOnlyList<(string Url, string? Title)> Citations,
        string Locale = "en-US", string Provider = "cloro", string Engine = "chatgpt", string Country = "US");

    // 写入一条成功的 Check 及其引用，并在同一事务里入队（日常入库路径）。
    internal static async Task<Guid> SeedCheckAsync(string cs, CheckSeed seed)
    {
        var id = Guid.NewGuid();
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new MySqlCommand("""
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine,
                provider, status, prompt_snapshot, answer, answer_present, search_queries,
                query_availability, captured_at, capture_mode, evidence_class, country, locale,
                run_target_id, sample_index, prompt_version_id, prompt_tags_snapshot,
                branded_status_snapshot, subject_config_version, created_at, updated_at)
            SELECT UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run),
                   p.id, @engine, @provider, 'succeeded', p.content, @answer, @answerPresent,
                   @queries, @availability, UTC_TIMESTAMP(6), 'scraped', 'observed_surface',
                   @country, @locale, UUID_TO_BIN(@target), @sample, p.current_version_id,
                   JSON_ARRAY(), 'unbranded', b.subject_config_version, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM prompts p JOIN site_brand_settings b ON b.site_id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@check", id.ToString());
            insert.Parameters.AddWithValue("@tenant", seed.Tenant.ToString());
            insert.Parameters.AddWithValue("@site", seed.Site.ToString());
            insert.Parameters.AddWithValue("@run", seed.Run.ToString());
            insert.Parameters.AddWithValue("@engine", seed.Engine);
            insert.Parameters.AddWithValue("@provider", seed.Provider);
            insert.Parameters.AddWithValue("@answer", seed.Answer);
            insert.Parameters.AddWithValue("@answerPresent", !string.IsNullOrWhiteSpace(seed.Answer));
            insert.Parameters.AddWithValue("@queries", JsonSerializer.Serialize(seed.Queries));
            insert.Parameters.AddWithValue("@availability", seed.Availability);
            insert.Parameters.AddWithValue("@country", seed.Country);
            insert.Parameters.AddWithValue("@locale", seed.Locale);
            insert.Parameters.AddWithValue("@target", seed.Target.ToString());
            insert.Parameters.AddWithValue("@sample", seed.Sample);
            insert.Parameters.AddWithValue("@prompt", seed.Prompt.ToString());
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        for (var i = 0; i < seed.Citations.Count; i++)
        {
            await using var insert = new MySqlCommand("""
                INSERT INTO citations (id, check_id, normalized_url, title, source_domain, position, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@check), @url, @title, @domain, @position, UTC_TIMESTAMP(6));
                """, connection, transaction);
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString());
            insert.Parameters.AddWithValue("@check", id.ToString());
            insert.Parameters.AddWithValue("@url", seed.Citations[i].Url);
            insert.Parameters.AddWithValue("@title", seed.Citations[i].Title);
            insert.Parameters.AddWithValue("@domain", new Uri(seed.Citations[i].Url).Host);
            insert.Parameters.AddWithValue("@position", i + 1);
            await insert.ExecuteNonQueryAsync();
        }
        await AnalysisEnqueue.QueueAsync(connection, transaction, id, CancellationToken.None);
        await transaction.CommitAsync();
        return id;
    }

    // 国内网页采集任务与一条已接受的提交，供分析时的证据恢复读取。
    private static async Task SeedAcceptedSubmissionAsync(string cs, Guid tenant, Guid run, Guid check, string citationsJson)
    {
        var task = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language,
                channel, question_snapshot, status, next_attempt_at, completed_at, created_at, updated_at)
            SELECT UUID_TO_BIN(@task), UUID_TO_BIN(@tenant), UUID_TO_BIN(@run), UUID_TO_BIN(@check), e.id, 'doubao', 'cn', 'zh-CN',
                   'consumer_web', '团队协作工具推荐', 'succeeded', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collector_platform_entries e WHERE e.entry_code = 'doubao.consumer_web' ORDER BY e.version LIMIT 1;
            INSERT INTO collector_result_submissions (id, tenant_id, collector_task_id, lease_version, node_id, region,
                idempotency_key, payload_hash, disposition, answer_text, citations, egress_country, collector_build_revision,
                provider_metadata, completed_at, received_at)
            VALUES (UUID_TO_BIN(@submission), UUID_TO_BIN(@tenant), UUID_TO_BIN(@task), 1, 'w1-golden-node', 'cn',
                @key, REPEAT('a', 64), 'accepted', '豆包的回答提到艾克美。', @citations, 'CN', 'w1-golden', NULL,
                UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, UTC_TIMESTAMP(6) - INTERVAL 1 SECOND);
            """, ("@task", task.ToString()), ("@tenant", tenant.ToString()), ("@run", run.ToString()), ("@check", check.ToString()),
            ("@submission", Guid.NewGuid().ToString()), ("@key", Guid.NewGuid().ToString("N")), ("@citations", citationsJson));
        Assert.Equal(1, await CountAsync(cs, "SELECT COUNT(*) FROM collector_tasks WHERE id = UUID_TO_BIN(@task);", ("@task", task.ToString())));
    }

    internal static Task InsertTenantAsync(string cs, Guid tenant, string name) => ExecAsync(cs, """
        INSERT INTO tenants (id, name, status, created_at, updated_at)
        VALUES (UUID_TO_BIN(@tenant), @name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
        """, ("@tenant", tenant.ToString()), ("@name", name));

    // 在首次入队（建立已发布的初始版本）之前去掉当前修订的 terms：发布版本的快照不完整，即配置缺失。
    internal static Task RemoveTermsAsync(string cs, Guid tenant, Guid site) => ExecAsync(cs, """
        UPDATE subject_config_revisions SET snapshot = JSON_REMOVE(snapshot, '$.terms')
        WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
        """, ("@tenant", tenant.ToString()), ("@site", site.ToString()));

    // 反复领取直到这些租户的工作项全部完成；领取是全库的，同库的其他类在同一集合里，不会交错。
    internal static async Task ProcessUntilCompletedAsync(string cs, AnalysisStore analyzer, IReadOnlyList<Guid> tenants, int expected)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (await CompletedAsync(cs, tenants) >= expected) break;
            await analyzer.ProcessPendingAsync(Worker, 100);
        }
        Assert.Equal(expected, await CompletedAsync(cs, tenants));
    }

    private static Task<long> CompletedAsync(string cs, IReadOnlyList<Guid> tenants)
        => CountAsync(cs, $"SELECT COUNT(*) FROM analysis_check_work WHERE tenant_id IN ({string.Join(",", tenants.Select(t => $"UUID_TO_BIN('{t}')"))}) AND status = 'completed';");

    internal static async Task<long> CountAsync(string cs, string sql, params (string Name, object? Value)[] args)
        => long.Parse((await RowsAsync(cs, sql, args))[0][0]!, CultureInfo.InvariantCulture);
}
