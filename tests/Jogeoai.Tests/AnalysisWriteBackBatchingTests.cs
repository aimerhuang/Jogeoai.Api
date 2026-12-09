using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>第二批 W1：分析写回的分批规划、多行语句构造和同表内的主键顺序（不需要数据库）。</summary>
public sealed partial class AnalysisWriteBackBatchingTests
{
    [GeneratedRegex(@"@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex ParameterName();

    [Fact]
    public void Limits_AreFiveHundredRowsAndTwoMebibytes()
    {
        Assert.Equal(500, AnalysisStore.WriteBackBatchMaxRows);
        Assert.Equal(2L * 1024 * 1024, AnalysisStore.WriteBackBatchMaxBytes);
    }

    [Fact]
    public void PlanBatches_SplitsOnRowCountAndOnEstimatedBytes()
    {
        Assert.Empty(MultiRowInsert.PlanBatches([], 500, 100));
        Assert.Equal([(0, 500), (500, 500), (1000, 234)], MultiRowInsert.PlanBatches(Enumerable.Repeat(300L, 1234).ToArray(),
            AnalysisStore.WriteBackBatchMaxRows, AnalysisStore.WriteBackBatchMaxBytes));
        Assert.Equal([(0, 500)], MultiRowInsert.PlanBatches(Enumerable.Repeat(1L, 500).ToArray(), 500, 100_000));
        Assert.Equal([(0, 500), (500, 1)], MultiRowInsert.PlanBatches(Enumerable.Repeat(1L, 501).ToArray(), 500, 100_000));
        // 字节上限含边界：4 × 25 = 100 同一批，第 5 行另起一批；3 × 40 > 100，每批 2 行。
        Assert.Equal([(0, 4), (4, 1)], MultiRowInsert.PlanBatches(Enumerable.Repeat(25L, 5).ToArray(), 500, 100));
        Assert.Equal([(0, 2), (2, 2), (4, 1)], MultiRowInsert.PlanBatches(Enumerable.Repeat(40L, 5).ToArray(), 500, 100));
    }

    [Fact]
    public void PlanBatches_OversizeRowFormsItsOwnBatch()
    {
        Assert.Equal([(0, 1)], MultiRowInsert.PlanBatches([150L], 500, 100));
        Assert.Equal([(0, 1), (1, 1), (2, 1)], MultiRowInsert.PlanBatches([10L, 150L, 10L], 500, 100));
        Assert.Equal([(0, 2), (2, 1), (3, 1)], MultiRowInsert.PlanBatches([10L, 10L, 150L, 150L], 500, 100));
    }

    [Fact]
    public void PlanBatches_IsTheAlgorithmKnowledgePublishForwardsTo()
    {
        var random = new Random(20261209);
        for (var round = 0; round < 100; round++)
        {
            var rows = Enumerable.Range(0, random.Next(0, 1200))
                .Select(_ => random.Next(10) == 0 ? (long)random.Next(1, 3_000_000) : random.Next(256, 60_000)).ToArray();
            Assert.Equal(MultiRowInsert.PlanBatches(rows, KnowledgeStore.PublishBatchMaxRows, KnowledgeStore.PublishBatchMaxBytes),
                KnowledgeStore.PlanPublishBatches(rows));
        }
    }

    [Fact]
    public void EstimateRowBytes_IsUtf8BytesTimesTwoPlus256_AndSkipsNulls()
    {
        Assert.Equal(256L, MultiRowInsert.EstimateRowBytes());
        Assert.Equal((6 + 3) * 2 + 256L, MultiRowInsert.EstimateRowBytes("中文", null, "a'b"));
        Assert.Equal(KnowledgeStore.EstimatePublishRowBytes("正文", "章节", "{}"), MultiRowInsert.EstimateRowBytes("正文", "章节", "{}"));
    }

    [Fact]
    public void Sql_ListsColumnsOnceAndSuffixesEveryRowParameterWithItsRowNumber()
    {
        var sql = AnalysisStore.PresenceTable.Sql(2);
        Assert.Equal("""
            INSERT INTO check_subject_presence (release_id, check_id, subject_id, subject_type, first_offset)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@subject_0), @type_0, @offset_0),
                   (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@subject_1), @type_1, @offset_1);
            """, sql);
        Assert.Equal("@hash_12", MultiRowInsert.Parameter("@hash", 12));
        Assert.Throws<ArgumentException>(() => MultiRowInsert.Sql("t", ["a", "b"], ["@a#"], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MultiRowInsert.Sql("t", ["a"], ["@a#"], 0));
    }

    // 列与旧的逐行语句相同、顺序相同；每行的参数个数固定，四个 ID 与常量每条语句只用一个参数。
    public static TheoryData<string, string[], int, string[]> Tables() => new()
    {
        { "check_subject_presence", ["release_id", "check_id", "subject_id", "subject_type", "first_offset"], 3,
            ["@release", "@check"] },
        { "mention_evidence", ["id", "release_id", "check_id", "subject_id", "subject_type", "matched_text", "snippet",
            "match_basis", "offset_start", "offset_end", "extractor_version", "subject_config_version", "created_at"], 8,
            ["@release", "@check", "@version", "@config"] },
        { "check_query_events", ["release_id", "check_id", "query_hash", "query_key", "original_query", "first_position",
            "included", "exclusion_reason", "normalization_version"], 6, ["@release", "@check", "@version"] },
        { "query_term_facts", ["release_id", "check_id", "query_hash", "term_hash", "term", "relation", "tokenizer_version"], 4,
            ["@release", "@check", "@version"] },
        { "google_internal_events", ["release_id", "check_id", "url_hash", "normalized_url", "kind", "search_query", "product",
            "availability", "ownership", "subject_id", "first_position", "rule_version"], 9, ["@release", "@check", "@version"] },
        { "citation_events", ["release_id", "check_id", "url_hash", "normalized_url", "domain", "title", "first_position",
            "url_version", "normalization_status"], 5, ["@release", "@check", "@urlVersion"] },
        { "citation_classifications", ["release_id", "check_id", "url_hash", "source_category", "page_type", "ownership",
            "subject_id", "rule_version", "rule_basis"], 6, ["@release", "@check", "@ruleVersion"] },
    };

    [Theory]
    [MemberData(nameof(Tables))]
    public void EveryTable_KeepsTheOldColumnsAndBindsPerRowAndSharedParameters(string table, string[] columns, int perRow,
        string[] shared)
    {
        var shape = new[]
        {
            AnalysisStore.PresenceTable, AnalysisStore.EvidenceTable, AnalysisStore.QueryEventTable, AnalysisStore.TermTable,
            AnalysisStore.GoogleTable, AnalysisStore.CitationEventTable, AnalysisStore.ClassificationTable,
        }.Single(item => item.Table == table);
        Assert.Equal(columns, shape.Columns);
        Assert.Equal(columns.Length, shape.Values.Count);
        const int rows = 3;
        var names = ParameterName().Matches(shape.Sql(rows)).Select(match => match.Value).Distinct().ToArray();
        Assert.Equal(perRow * rows + shared.Length, names.Length);
        Assert.Equal(shared.Order(StringComparer.Ordinal), names.Where(name => !name.Contains('_')).Order(StringComparer.Ordinal));
        for (var row = 0; row < rows; row++)
            Assert.Equal(perRow, names.Count(name => name.EndsWith($"_{row}", StringComparison.Ordinal)));
        Assert.DoesNotContain("#", shape.Sql(rows), StringComparison.Ordinal);
    }

    [Fact]
    public void ExternalCitations_WriteEventsAndClassificationsInOneCommandSharingTheRowHash()
    {
        var sql = AnalysisStore.ExternalCitationSql(2);
        Assert.Equal(2, Regex.Matches(sql, "INSERT INTO").Count);
        Assert.True(sql.IndexOf("INSERT INTO citation_events", StringComparison.Ordinal)
            < sql.IndexOf("INSERT INTO citation_classifications", StringComparison.Ordinal));
        Assert.Equal(2, Regex.Matches(sql, "@hash_1\\b").Count);
    }

    // subject_id 用 UUID_TO_BIN（不交换字节）写入：库里按 16 个字节比较，等于 Guid.ToString() 的 ordinal 顺序。
    [Fact]
    public void SubjectKey_OrdinalOrderEqualsUuidToBinByteOrder()
    {
        var subjects = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid())
            .Append(Guid.Parse("00000000-0000-0000-0000-000000000001")).Append(Guid.Parse("ffffffff-0000-0000-0000-000000000000"))
            .ToArray();
        var byKey = subjects.OrderBy(AnalysisStore.SubjectKey, StringComparer.Ordinal).ToArray();
        var byBytes = subjects.OrderBy(id => Convert.FromHexString(id.ToString("N")), ByteOrder.Instance).ToArray();
        Assert.Equal(byBytes, byKey);
    }

    // 哈希是小写十六进制，库里用 utf8mb4_0900_bin 比较：ordinal 顺序等于摘要字节的顺序。
    [Fact]
    public void DetailHash_IsLowercaseHexWhoseOrdinalOrderEqualsByteOrder()
    {
        var values = Enumerable.Range(0, 2000).Select(index => $"term {index}").ToArray();
        var hashes = values.Select(AnalysisStore.DetailHash).ToArray();
        Assert.All(hashes, hash => Assert.Matches("^[0-9a-f]{64}$", hash));
        Assert.Equal(hashes.OrderBy(Convert.FromHexString, ByteOrder.Instance), hashes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MentionRows_PresenceInSubjectOrder_EvidenceInGenerationOrder_TextAndSnippetTruncated()
    {
        var late = Guid.Parse("ffffffff-1111-4111-8111-111111111111");
        var early = Guid.Parse("00000000-2222-4222-8222-222222222222");
        var longText = new string('x', 700);
        MentionMatch[] matches =
        [
            new(late, "competitor", "Beta", "…Beta…", "name", 30, 34),
            new(early, "brand", longText, longText, "alias", 50, 750),
            new(late, "competitor", "beta.test", "…beta.test…", "domain", 5, 14),
        ];
        var (presence, evidence) = AnalysisStore.MentionRows(matches);
        Assert.Equal([new AnalysisStore.PresenceRow(early, "brand", 50), new AnalysisStore.PresenceRow(late, "competitor", 5)],
            presence);
        Assert.Equal([(late, 30), (late, 5), (early, 50)], evidence.Select(row => (row.SubjectId, row.OffsetStart)));
        Assert.Equal(512, evidence[2].MatchedText.Length);
        Assert.Equal(600, evidence[2].Snippet.Length);
        Assert.Equal(3, evidence.Select(row => row.Id).Distinct().Count());
    }

    [Fact]
    public void DetailedFactRows_UseTheSameRulesAndComeBackInPrimaryKeyOrder()
    {
        var brand = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var configuration = new SubjectConfiguration(brand, 3, [new AnalysisSubject(brand, "brand", "Acme")],
            [new AnalysisTerm(brand, "brand", "name", "Acme"), new AnalysisTerm(brand, "brand", "primary_domain", "acme.test")], true);
        var longWord = new string('k', 300);
        var longQuery = string.Concat(Enumerable.Repeat("长", 2100));
        string[] queries = ["acme pricing " + longWord, "best tools", "N/A", "ACME  pricing " + longWord, longQuery];
        AnalysisCitationView[] citations =
        [
            new("https://www.acme.test/x#top", null, "Own", 1), new("https://acme.test/x", null, "Own again", 2),
            new("https://www.google.com/search?q=acme+widget", null, null, 3), new("https://media.test/news/1", null, "Media", 4),
        ];
        var rows = AnalysisStore.DetailedFactRows(queries, "best tools", "en-US", citations, configuration, DetailedAnalyticsRules.UrlV2, false);

        var events = DetailedAnalyticsRules.Queries(queries, "best tools");
        Assert.Equal(events.Count, rows.Queries.Count);
        Assert.Equal(rows.Queries.Select(row => row.Hash).Order(StringComparer.Ordinal), rows.Queries.Select(row => row.Hash));
        Assert.Equal(events.Select(item => AnalysisStore.DetailHash(item.Key)).Order(StringComparer.Ordinal), rows.Queries.Select(row => row.Hash));
        var chinese = rows.Queries.Single(row => row.Original.StartsWith('长'));
        Assert.Equal(2048, chinese.Original.Length);
        Assert.Equal(AnalysisStore.DetailHash(DetailedAnalyticsRules.Key(longQuery)), chinese.Hash);

        Assert.Equal(rows.Terms.OrderBy(row => row.QueryHash, StringComparer.Ordinal).ThenBy(row => row.TermHash, StringComparer.Ordinal),
            rows.Terms);
        var truncated = Assert.Single(rows.Terms, row => row.Term.StartsWith('K'));
        Assert.Equal(256, truncated.Term.Length);
        Assert.Equal(AnalysisStore.DetailHash(truncated.Term), truncated.TermHash);
        Assert.Equal("added", truncated.Relation);
        // 被排除的搜索词（与 Prompt 相同、占位符）没有比较词；英文以外的语言没有比较词。
        Assert.Equal(rows.Queries.Where(row => row.Included).Select(row => row.Hash).ToHashSet(),
            rows.Terms.Select(row => row.QueryHash).ToHashSet());

        var google = Assert.Single(rows.Google);
        Assert.Equal(("search", "acme widget", "brand", (Guid?)brand), (google.Event.Kind, google.Event.Query, google.Event.Ownership, google.Event.SubjectId));
        Assert.Equal(2, rows.External.Count);
        Assert.Equal(rows.External.Select(row => row.Hash).Order(StringComparer.Ordinal), rows.External.Select(row => row.Hash));
        var own = Assert.Single(rows.External, row => row.Event.Domain == "acme.test");
        Assert.Equal(("brand", (Guid?)brand, "configured_domain", "Own", 1), (own.Ownership, own.SubjectId, own.RuleBasis, own.Event.Title, own.Event.FirstPosition));

        var missing = AnalysisStore.DetailedFactRows(queries, "best tools", "en-US", citations, configuration, DetailedAnalyticsRules.UrlV2, true);
        Assert.All(missing.External, row => Assert.Equal(("unknown", (Guid?)null, "configuration_missing"), (row.Ownership, row.SubjectId, row.RuleBasis)));
        Assert.Equal(rows.Terms, missing.Terms);
        Assert.Equal(rows.Google, missing.Google);
    }

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static readonly ByteOrder Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            for (var index = 0; index < Math.Min(x!.Length, y!.Length); index++)
                if (x[index] != y[index]) return x[index].CompareTo(y[index]);
            return x.Length.CompareTo(y.Length);
        }
    }

    // 防止误用：分批之外的语句文本不含行号占位符。
    [Fact]
    public void RowPlaceholder_IsReplacedInEveryRow()
    {
        var sql = MultiRowInsert.Sql("t", ["a", "b"], ["@a#", "@b"], 12);
        Assert.Equal(12, Regex.Matches(sql, "@a_\\d+").Count);
        Assert.Equal(12, Regex.Matches(sql, "@b\\b").Count);
        Assert.Contains("@a_11", sql, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(sql), Encoding.UTF8.GetByteCount(sql.Trim()));
    }
}
