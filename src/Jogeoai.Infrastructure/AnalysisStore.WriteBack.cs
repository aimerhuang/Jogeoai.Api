using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

// Analysis write-back (batch two W1): CompleteAsync first computes every fact row of a Check in memory, with the same
// rule calls in the same order as the old row-by-row writer, and then writes each table with multi-row INSERTs, still
// in the one completion transaction. Parents go before children (check_analysis <- presence <- evidence, check_analysis
// <- query events <- term facts, check_analysis <- citation events <- classifications, check_analysis <- Google links).
// Within a table the rows of one Check go in primary-key order: subject_id is written with UUID_TO_BIN without the swap
// flag, so its byte order is the ordinal order of Guid.ToString(); the hashes are lowercase hex compared with
// utf8mb4_0900_bin, i.e. ordinal. mention_evidence is the exception: its key is a random id, so its rows keep the order
// in which they were generated (subject group order, then match order) until batch five D1 makes that key time-ordered.
public sealed partial class AnalysisStore
{
    /// <summary>分析写回一条多行写入语句最多包含的行数。</summary>
    internal const int WriteBackBatchMaxRows = 500;

    /// <summary>
    /// 分析写回一条多行写入语句的估算字节上限（2 MiB）。本机 max_allowed_packet 为 64 MiB（MySQL 8.4 默认值，2026-12-09 只读查询），
    /// 估算已按最坏转义乘 2，余量充足。按当前截断规则，单行估算最大约 33 KB（两列 2,048 个四字节标量的搜索词）。
    /// </summary>
    internal const long WriteBackBatchMaxBytes = 2L * 1024 * 1024;

    private long writeBackStatements;

    /// <summary>
    /// 本实例写回（CompleteAsync）发出的语句数，测试据此验证往返次数不随行数增长。开始事务按 2 条计
    /// （set session transaction isolation level 与 start transaction），提交按 1 条计；打开连接时连接池的重置不计。
    /// </summary>
    internal long WriteBackRoundTrips => Interlocked.Read(ref writeBackStatements);

    private void CountWriteBack(int statements = 1) => Interlocked.Add(ref writeBackStatements, statements);

    internal sealed record PresenceRow(Guid SubjectId, string SubjectType, int FirstOffset);

    internal sealed record EvidenceRow(Guid Id, Guid SubjectId, string SubjectType, string MatchedText, string Snippet,
        string Basis, int OffsetStart, int OffsetEnd);

    internal sealed record QueryEventRow(string Hash, string Key, string Original, int Position, bool Included,
        string? ExclusionReason);

    internal sealed record TermRow(string QueryHash, string TermHash, string Term, string Relation);

    internal sealed record GoogleRow(string Hash, GoogleInternalEvent Event);

    // Ownership, SubjectId and RuleBasis already reflect a missing configuration (unknown / null / configuration_missing).
    internal sealed record ExternalRow(string Hash, CitationEvent Event, string Ownership, Guid? SubjectId, string RuleBasis);

    internal sealed record DetailedRows(IReadOnlyList<QueryEventRow> Queries, IReadOnlyList<TermRow> Terms,
        IReadOnlyList<GoogleRow> Google, IReadOnlyList<ExternalRow> External);

    internal static readonly MultiRowTable PresenceTable = new("check_subject_presence",
        ["release_id", "check_id", "subject_id", "subject_type", "first_offset"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "UUID_TO_BIN(@subject#)", "@type#", "@offset#"]);

    internal static readonly MultiRowTable EvidenceTable = new("mention_evidence",
        ["id", "release_id", "check_id", "subject_id", "subject_type", "matched_text", "snippet", "match_basis",
            "offset_start", "offset_end", "extractor_version", "subject_config_version", "created_at"],
        ["UUID_TO_BIN(@id#)", "UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "UUID_TO_BIN(@subject#)", "@type#", "@text#",
            "@snippet#", "@basis#", "@start#", "@end#", "@version", "@config", "UTC_TIMESTAMP(6)"]);

    internal static readonly MultiRowTable QueryEventTable = new("check_query_events",
        ["release_id", "check_id", "query_hash", "query_key", "original_query", "first_position", "included",
            "exclusion_reason", "normalization_version"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "@hash#", "@key#", "@original#", "@position#", "@included#",
            "@reason#", "@version"]);

    internal static readonly MultiRowTable TermTable = new("query_term_facts",
        ["release_id", "check_id", "query_hash", "term_hash", "term", "relation", "tokenizer_version"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "@queryHash#", "@termHash#", "@term#", "@relation#", "@version"]);

    internal static readonly MultiRowTable GoogleTable = new("google_internal_events",
        ["release_id", "check_id", "url_hash", "normalized_url", "kind", "search_query", "product", "availability",
            "ownership", "subject_id", "first_position", "rule_version"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "@hash#", "@url#", "@kind#", "@query#", "@product#",
            "@availability#", "@ownership#", "UUID_TO_BIN(@subject#)", "@position#", "@version"]);

    internal static readonly MultiRowTable CitationEventTable = new("citation_events",
        ["release_id", "check_id", "url_hash", "normalized_url", "domain", "title", "first_position", "url_version",
            "normalization_status"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "@hash#", "@url#", "@domain#", "@title#", "@position#",
            "@urlVersion", "'complete'"]);

    internal static readonly MultiRowTable ClassificationTable = new("citation_classifications",
        ["release_id", "check_id", "url_hash", "source_category", "page_type", "ownership", "subject_id", "rule_version",
            "rule_basis"],
        ["UUID_TO_BIN(@release)", "UUID_TO_BIN(@check)", "@hash#", "@category#", "@pageType#", "@ownership#",
            "UUID_TO_BIN(@subject#)", "@ruleVersion", "@basis#"]);

    // A citation event and its classification share one command, as the old per-URL command did; @hash# serves both.
    internal static string ExternalCitationSql(int rowCount)
        => CitationEventTable.Sql(rowCount) + "\n" + ClassificationTable.Sql(rowCount);

    /// <summary>
    /// 命中主体与命中证据：按主体分组的顺序（首次出现的顺序）生成，组内按命中顺序；命中文本截到 512 个字符，片段截到 600 个字符。
    /// 主体行按 subject_id 排序后返回，证据行保持生成顺序。
    /// </summary>
    internal static (IReadOnlyList<PresenceRow> Presence, IReadOnlyList<EvidenceRow> Evidence) MentionRows(
        IReadOnlyList<MentionMatch> matches)
    {
        var presence = new List<PresenceRow>();
        var evidence = new List<EvidenceRow>(matches.Count);
        foreach (var group in matches.GroupBy(m => m.SubjectId))
        {
            var first = group.MinBy(m => m.OffsetStart)!;
            presence.Add(new PresenceRow(group.Key, first.SubjectType, first.OffsetStart));
            foreach (var match in group)
                evidence.Add(new EvidenceRow(Guid.NewGuid(), match.SubjectId, match.SubjectType,
                    match.MatchedText.Length <= 512 ? match.MatchedText : match.MatchedText[..512],
                    match.Snippet.Length <= 600 ? match.Snippet : match.Snippet[..600],
                    match.Basis, match.OffsetStart, match.OffsetEnd));
        }
        return ([.. presence.OrderBy(row => SubjectKey(row.SubjectId), StringComparer.Ordinal)], evidence);
    }

    /// <summary>
    /// 明细事实：搜索词事件、比较词、Google 内部链接和外部引用，规则调用与旧的逐行写入相同（去重集合、截断、配置缺失时的归属）。
    /// 各表的行按主键第三列（哈希）排序后返回。
    /// </summary>
    internal static DetailedRows DetailedFactRows(IReadOnlyList<string> queries, string prompt, string locale,
        IReadOnlyList<AnalysisCitationView> citations, SubjectConfiguration configuration, string urlVersion,
        bool configurationMissing)
    {
        var queryRows = new List<QueryEventRow>();
        var termRows = new List<TermRow>();
        foreach (var query in DetailedAnalyticsRules.Queries(queries, prompt))
        {
            var hash = DetailHash(query.Key);
            queryRows.Add(new QueryEventRow(hash, BoundQueryText(query.Key), BoundQueryText(query.Original), query.Position,
                query.Included, query.ExclusionReason));
            if (!query.Included) continue;
            foreach (var term in DetailedAnalyticsRules.CompareTerms(query.Original, prompt, locale) ?? [])
            {
                var text = term.Text.Length > 256 ? term.Text[..256] : term.Text;
                termRows.Add(new TermRow(hash, DetailHash(text), text, term.Relation));
            }
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var googleRows = new List<GoogleRow>();
        var externalRows = new List<ExternalRow>();
        foreach (var item in citations)
        {
            var url = DetailedAnalyticsRules.NormalizeUrl(item.Url, urlVersion);
            if (url is null || !seen.Add(url)) continue;
            var hash = DetailHash(url);
            var google = DetailedAnalyticsRules.GoogleInternal(url, item.Title, item.Position, configuration);
            if (google is not null)
            {
                googleRows.Add(new GoogleRow(hash, google));
                continue;
            }
            // Classify performs release normalization itself. Passing the already
            // normalized URL would strip a second www prefix and disagree with its hash.
            var classified = DetailedAnalyticsRules.Classify(item.Url, item.Title, item.Position, configuration, urlVersion);
            externalRows.Add(new ExternalRow(hash, classified,
                configurationMissing ? "unknown" : classified.Ownership,
                configurationMissing ? null : classified.SubjectId,
                configurationMissing ? "configuration_missing" : classified.RuleBasis));
        }
        return new DetailedRows(
            [.. queryRows.OrderBy(row => row.Hash, StringComparer.Ordinal)],
            [.. termRows.OrderBy(row => row.QueryHash, StringComparer.Ordinal).ThenBy(row => row.TermHash, StringComparer.Ordinal)],
            [.. googleRows.OrderBy(row => row.Hash, StringComparer.Ordinal)],
            [.. externalRows.OrderBy(row => row.Hash, StringComparer.Ordinal)]);
    }

    /// <summary>subject_id 的排序键：Guid.ToString() 的 ordinal 顺序等于 UUID_TO_BIN（不交换字节）后的字节序。</summary>
    internal static string SubjectKey(Guid subjectId) => subjectId.ToString();

    private async Task WriteMentionFactsAsync(MySqlConnection connection, MySqlTransaction transaction, Lease lease,
        IReadOnlyList<MentionMatch> matches, CancellationToken cancellationToken)
    {
        var (presence, evidence) = MentionRows(matches);
        await InsertBatchesAsync(connection, transaction, lease, PresenceTable.Table, PresenceTable.Sql, presence,
            row => MultiRowInsert.EstimateRowBytes(SubjectKey(row.SubjectId), row.SubjectType),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@subject", index), row.SubjectId.ToString());
                parameters.AddWithValue(MultiRowInsert.Parameter("@type", index), row.SubjectType);
                parameters.AddWithValue(MultiRowInsert.Parameter("@offset", index), row.FirstOffset);
            }, null, cancellationToken);
        await InsertBatchesAsync(connection, transaction, lease, EvidenceTable.Table, EvidenceTable.Sql, evidence,
            row => MultiRowInsert.EstimateRowBytes(row.Id.ToString(), SubjectKey(row.SubjectId), row.SubjectType,
                row.MatchedText, row.Snippet, row.Basis),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@id", index), row.Id.ToString());
                parameters.AddWithValue(MultiRowInsert.Parameter("@subject", index), row.SubjectId.ToString());
                parameters.AddWithValue(MultiRowInsert.Parameter("@type", index), row.SubjectType);
                parameters.AddWithValue(MultiRowInsert.Parameter("@text", index), row.MatchedText);
                parameters.AddWithValue(MultiRowInsert.Parameter("@snippet", index), row.Snippet);
                parameters.AddWithValue(MultiRowInsert.Parameter("@basis", index), row.Basis);
                parameters.AddWithValue(MultiRowInsert.Parameter("@start", index), row.OffsetStart);
                parameters.AddWithValue(MultiRowInsert.Parameter("@end", index), row.OffsetEnd);
            },
            parameters =>
            {
                parameters.AddWithValue("@version", MentionMatcher.Version);
                parameters.AddWithValue("@config", lease.ConfigVersion);
            }, cancellationToken);
    }

    private async Task WriteDetailedRowsAsync(MySqlConnection connection, MySqlTransaction transaction, Lease lease,
        DetailedRows rows, CancellationToken cancellationToken)
    {
        await InsertBatchesAsync(connection, transaction, lease, QueryEventTable.Table, QueryEventTable.Sql, rows.Queries,
            row => MultiRowInsert.EstimateRowBytes(row.Hash, row.Key, row.Original, row.ExclusionReason),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@hash", index), row.Hash);
                parameters.AddWithValue(MultiRowInsert.Parameter("@key", index), row.Key);
                parameters.AddWithValue(MultiRowInsert.Parameter("@original", index), row.Original);
                parameters.AddWithValue(MultiRowInsert.Parameter("@position", index), row.Position);
                parameters.AddWithValue(MultiRowInsert.Parameter("@included", index), row.Included);
                parameters.AddWithValue(MultiRowInsert.Parameter("@reason", index), row.ExclusionReason);
            },
            parameters => parameters.AddWithValue("@version", DetailedAnalyticsRules.QueryVersion), cancellationToken);
        await InsertBatchesAsync(connection, transaction, lease, TermTable.Table, TermTable.Sql, rows.Terms,
            row => MultiRowInsert.EstimateRowBytes(row.QueryHash, row.TermHash, row.Term, row.Relation),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@queryHash", index), row.QueryHash);
                parameters.AddWithValue(MultiRowInsert.Parameter("@termHash", index), row.TermHash);
                parameters.AddWithValue(MultiRowInsert.Parameter("@term", index), row.Term);
                parameters.AddWithValue(MultiRowInsert.Parameter("@relation", index), row.Relation);
            },
            parameters => parameters.AddWithValue("@version", DetailedAnalyticsRules.TokenizerVersion), cancellationToken);
        await InsertBatchesAsync(connection, transaction, lease, GoogleTable.Table, GoogleTable.Sql, rows.Google,
            row => MultiRowInsert.EstimateRowBytes(row.Hash, row.Event.Url, row.Event.Kind, row.Event.Query, row.Event.Product,
                row.Event.Availability, row.Event.Ownership, row.Event.SubjectId?.ToString()),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@hash", index), row.Hash);
                parameters.AddWithValue(MultiRowInsert.Parameter("@url", index), row.Event.Url);
                parameters.AddWithValue(MultiRowInsert.Parameter("@kind", index), row.Event.Kind);
                parameters.AddWithValue(MultiRowInsert.Parameter("@query", index), row.Event.Query);
                parameters.AddWithValue(MultiRowInsert.Parameter("@product", index), row.Event.Product);
                parameters.AddWithValue(MultiRowInsert.Parameter("@availability", index), row.Event.Availability);
                parameters.AddWithValue(MultiRowInsert.Parameter("@ownership", index), row.Event.Ownership);
                parameters.AddWithValue(MultiRowInsert.Parameter("@subject", index), row.Event.SubjectId?.ToString());
                parameters.AddWithValue(MultiRowInsert.Parameter("@position", index), row.Event.FirstPosition);
            },
            parameters => parameters.AddWithValue("@version", DetailedAnalyticsRules.ClassificationVersion), cancellationToken);
        await InsertBatchesAsync(connection, transaction, lease, "citation_events+citation_classifications",
            ExternalCitationSql, rows.External,
            row => MultiRowInsert.EstimateRowBytes(row.Hash, row.Hash, row.Event.Url, row.Event.Domain, row.Event.Title,
                row.Event.SourceCategory, row.Event.PageType, row.Ownership, row.SubjectId?.ToString(), row.RuleBasis),
            (parameters, row, index) =>
            {
                parameters.AddWithValue(MultiRowInsert.Parameter("@hash", index), row.Hash);
                parameters.AddWithValue(MultiRowInsert.Parameter("@url", index), row.Event.Url);
                parameters.AddWithValue(MultiRowInsert.Parameter("@domain", index), row.Event.Domain);
                parameters.AddWithValue(MultiRowInsert.Parameter("@title", index), row.Event.Title);
                parameters.AddWithValue(MultiRowInsert.Parameter("@position", index), row.Event.FirstPosition);
                parameters.AddWithValue(MultiRowInsert.Parameter("@category", index), row.Event.SourceCategory);
                parameters.AddWithValue(MultiRowInsert.Parameter("@pageType", index), row.Event.PageType);
                parameters.AddWithValue(MultiRowInsert.Parameter("@ownership", index), row.Ownership);
                parameters.AddWithValue(MultiRowInsert.Parameter("@subject", index), row.SubjectId?.ToString());
                parameters.AddWithValue(MultiRowInsert.Parameter("@basis", index), row.RuleBasis);
            },
            parameters =>
            {
                parameters.AddWithValue("@urlVersion", lease.UrlVersion);
                parameters.AddWithValue("@ruleVersion", DetailedAnalyticsRules.ClassificationVersion);
            }, cancellationToken);
    }

    // One command per batch, in row order. A failed batch is logged with the table, its batch number and row count only
    // (never a value: a duplicate-key message would quote the key) and rethrown; the whole Check then rolls back and
    // ProcessPendingAsync records ANALYSIS_ERROR as before.
    private async Task InsertBatchesAsync<T>(MySqlConnection connection, MySqlTransaction transaction, Lease lease,
        string tables, Func<int, string> sql, IReadOnlyList<T> rows, Func<T, long> estimate,
        Action<MySqlParameterCollection, T, int> bind, Action<MySqlParameterCollection>? shared,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        var bytes = new long[rows.Count];
        for (var index = 0; index < rows.Count; index++) bytes[index] = estimate(rows[index]);
        var batches = MultiRowInsert.PlanBatches(bytes, WriteBackBatchMaxRows, WriteBackBatchMaxBytes);
        for (var batch = 0; batch < batches.Count; batch++)
        {
            var (start, count) = batches[batch];
            await using var command = new MySqlCommand(sql(count), connection, transaction);
            AddIds(command, lease);
            shared?.Invoke(command.Parameters);
            for (var row = 0; row < count; row++) bind(command.Parameters, rows[start + row], row);
            CountWriteBack();
            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (MySqlException exception)
            {
                logger?.LogWarning("分析写回批量写入失败：{Tables} 第 {Batch}/{Batches} 批，{Rows} 行，MySQL 错误码 {ErrorCode}。",
                    tables, batch + 1, batches.Count, count, (int)exception.ErrorCode);
                throw;
            }
        }
    }
}
