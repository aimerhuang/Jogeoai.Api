using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 信源导入：预览只做规范化、校验与去重（不抓网页、不写库）；确认在一个事务内逐行复用自有标记的写入路径（published_import、追踪开启），
/// 写入发布日期与回溯追踪窗口，并把结果以 Idempotency-Key 记录在 article_import_previews（不新增表）。
/// </summary>
public sealed partial class ContentStore
{
    /// <summary>信源导入确认的幂等记录在 response_json 中的类型标记，用来与旧「导入链接」预览区分。</summary>
    private const string SourceImportRecordKind = "source_import";

    /// <summary>导入未填写标题时引用的读取状态：交给 ArticleLinkMonitoringWorker 读取网页标题。</summary>
    internal const string SourceImportPendingReadStatus = "pending";

    private sealed record SourceImportRecord(string Kind, Guid SiteId, string RequestHash, SourceImportConfirmResult Result);

    /// <inheritdoc />
    public async Task<SourceImportPreview> PreviewSourceImportAsync(Guid tenantId, Guid siteId, IReadOnlyList<SourceImportRow>? rows,
        CancellationToken cancellationToken = default)
    {
        SourceImportRules.EnsureRowCount(rows?.Count);
        await using var connection = database.CreateConnection(); await connection.OpenAsync(cancellationToken);
        await AssertSiteAsync(connection, tenantId, siteId, cancellationToken);
        var zone = (await LoadCitationWindowAsync(connection, tenantId, siteId, 1, cancellationToken)).Zone;
        var candidates = SourceImportRules.Validate(rows, LocalToday(zone));
        var existing = await LoadExistingSourceLinksAsync(connection, tenantId, siteId,
            candidates.Where(item => item.Status == SourceImportRowStatus.Ok).Select(item => item.UrlHash!).ToArray(), cancellationToken);
        var items = candidates.Select(candidate =>
        {
            var (status, articleId, message) = (candidate.Status, (Guid?)null, candidate.Message);
            if (status == SourceImportRowStatus.Ok && existing.TryGetValue(candidate.UrlHash!, out var link))
                (status, articleId, message) = link.Active
                    ? (SourceImportRowStatus.AlreadyTracked, link.ArticleId, "该链接已是信源，不会重复导入。")
                    : (SourceImportRowStatus.Reactivate, link.ArticleId, "该链接之前被移除过，确认后恢复为信源。");
            return new SourceImportPreviewItem(candidate.Index, candidate.UrlOriginal, candidate.UrlNormalized, candidate.UrlHash,
                candidate.Title, candidate.PublishedDateText, status, articleId, message);
        }).ToArray();
        return new SourceImportPreview(items, SourceImportRules.RequestHash(siteId, candidates), items.Length,
            items.Count(item => item.Status == SourceImportRowStatus.Ok),
            items.Count(item => item.Status == SourceImportRowStatus.Reactivate),
            items.Count(item => item.Status == SourceImportRowStatus.AlreadyTracked),
            items.Count(item => item.Status == SourceImportRowStatus.DuplicateInBatch),
            items.Count(item => item.Status is SourceImportRowStatus.InvalidUrl or SourceImportRowStatus.InvalidDate));
    }

    /// <inheritdoc />
    public async Task<SourceImportConfirmResult> ConfirmSourceImportAsync(Guid tenantId, Guid siteId, Guid userId,
        SourceImportConfirmRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "请提供 Idempotency-Key。", 400);
        if (idempotencyKey.Length > 191) throw new CollectorStoreException("INVALID_IDEMPOTENCY_KEY", "幂等键无效。", 400);
        SourceImportRules.EnsureRowCount(request?.Rows?.Count);
        // Same server-side ownership rule as marks and publication links; read before the transaction (no row lock held).
        var brand = await management.GetBrandAsync(tenantId, siteId, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            try { return await ConfirmSourceImportOnceAsync(tenantId, siteId, userId, request!, idempotencyKey, brand, cancellationToken); }
            // Concurrent confirms (same key, or the same new URL) lose a unique key or a gap-lock deadlock; the retry
            // replays the winner's record or sees the winner's link as already tracked.
            catch (MySqlException exception) when (attempt < 3
                && exception.ErrorCode is MySqlErrorCode.DuplicateKeyEntry or MySqlErrorCode.LockDeadlock)
            {
            }
        }
    }

    private async Task<SourceImportConfirmResult> ConfirmSourceImportOnceAsync(Guid tenantId, Guid siteId, Guid userId,
        SourceImportConfirmRequest request, string idempotencyKey, BrandView? brand, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection(); await connection.OpenAsync(cancellationToken);
        await AssertSiteAsync(connection, tenantId, siteId, cancellationToken);
        var zone = (await LoadCitationWindowAsync(connection, tenantId, siteId, 1, cancellationToken)).Zone;
        var candidates = SourceImportRules.Validate(request.Rows, LocalToday(zone));
        var requestHash = SourceImportRules.RequestHash(siteId, candidates);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Claim the key first: a concurrent confirm with the same key blocks on this uncommitted unique row (no gap locks that
        // would deadlock on the content tables) and then replays the committed record. The FK check also takes the shared
        // site-row lock before any link lock, the same order as owned-domain writes (site row → publication links).
        // The tenant-unique request_hash column gets a per-key digest so that the same rows can be imported again under a new key.
        var recordId = Guid.NewGuid();
        try
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO article_import_previews
                    (id,tenant_id,site_id,created_by,request_hash,response_json,expires_at,confirm_idempotency_key,created_at)
                VALUES (UUID_TO_BIN(@id),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),UUID_TO_BIN(@user),@hash,JSON_OBJECT('kind','source_import_pending'),
                        UTC_TIMESTAMP(6),@key,UTC_TIMESTAMP(6));
                """, cancellationToken, ("@id", recordId.ToString()), ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()),
                ("@user", userId.ToString()), ("@hash", Hash("source-import-confirm\n" + idempotencyKey)), ("@key", idempotencyKey));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            var record = await RowAsync(connection, transaction,
                "SELECT response_json FROM article_import_previews WHERE tenant_id=UUID_TO_BIN(@tenant) AND confirm_idempotency_key=@key LIMIT 1 FOR UPDATE;",
                cancellationToken, ("@tenant", tenantId.ToString()), ("@key", idempotencyKey));
            SourceImportRecord? stored = null;
            try { stored = record is null ? null : JsonSerializer.Deserialize<SourceImportRecord>(record[0], JsonOptions); }
            catch (JsonException) { }
            if (stored is null || stored.Kind != SourceImportRecordKind || stored.SiteId != siteId || stored.RequestHash != requestHash)
                throw new CollectorStoreException("IDEMPOTENCY_CONFLICT", "幂等键已用于其他导入请求。", 409);
            await transaction.CommitAsync(cancellationToken);
            return stored.Result;
        }
        if (!string.Equals(requestHash, request.RequestHash?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new CollectorStoreException("IMPORT_PREVIEW_STALE", "导入内容与预览不一致，请重新预览后再确认。", 409);

        var now = DateTimeOffset.UtcNow;
        var items = new List<SourceImportConfirmItem>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (candidate.Status != SourceImportRowStatus.Ok)
            {
                items.Add(new(candidate.Index, candidate.UrlOriginal, candidate.UrlNormalized, candidate.UrlHash, candidate.Status,
                    SourceImportOutcome.Skipped, null, candidate.Message));
                continue;
            }
            DateTimeOffset? publishedAt = candidate.PublishedDate is { } date ? SourceImportRules.PublishedAtUtc(date, zone) : null;
            var (outcome, articleId) = await UpsertOwnedUrlAsync(connection, transaction, new OwnedUrlUpsert(tenantId, siteId, userId,
                candidate.UrlOriginal, candidate.UrlNormalized!, candidate.UrlHash!, OwnedUrlTitle(candidate.Title, candidate.UrlNormalized!),
                candidate.Title is null ? SourceImportPendingReadStatus : OwnedUrlReadStatus,
                ComputeOwnership(candidate.UrlNormalized!, brand), publishedAt, SourceImportRules.MonitorFrom(publishedAt, now)),
                cancellationToken);
            items.Add(outcome switch
            {
                OwnedUrlMarkOutcome.Created => new(candidate.Index, candidate.UrlOriginal, candidate.UrlNormalized, candidate.UrlHash,
                    SourceImportRowStatus.Ok, SourceImportOutcome.Created, articleId, candidate.Message),
                OwnedUrlMarkOutcome.Reactivated => new(candidate.Index, candidate.UrlOriginal, candidate.UrlNormalized, candidate.UrlHash,
                    SourceImportRowStatus.Reactivate, SourceImportOutcome.Reactivated, articleId, "已恢复为信源。"),
                _ => new(candidate.Index, candidate.UrlOriginal, candidate.UrlNormalized, candidate.UrlHash,
                    SourceImportRowStatus.AlreadyTracked, SourceImportOutcome.Skipped, articleId, "该链接已是信源，未重复导入。")
            });
        }
        var result = new SourceImportConfirmResult(items.Count(item => item.Outcome == SourceImportOutcome.Created),
            items.Count(item => item.Outcome == SourceImportOutcome.Reactivated), items.Count(item => item.Outcome == SourceImportOutcome.Skipped),
            items, requestHash);
        var articleIds = items.Where(item => item.Outcome != SourceImportOutcome.Skipped).Select(item => item.ArticleId!.Value).ToArray();
        await ExecAsync(connection, transaction, """
            UPDATE article_import_previews SET response_json=@response,confirmed_article_ids_json=@ids,confirmed_at=UTC_TIMESTAMP(6)
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND id=UUID_TO_BIN(@id);
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@id", recordId.ToString()),
            ("@response", JsonSerializer.Serialize(new SourceImportRecord(SourceImportRecordKind, siteId, requestHash, result), JsonOptions)),
            ("@ids", JsonSerializer.Serialize(articleIds)));
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>本批链接摘要在本品牌已有的发布链接：有效链接优先，否则取最近停用的一条。</summary>
    private static async Task<Dictionary<string, (bool Active, Guid ArticleId)>> LoadExistingSourceLinksAsync(MySqlConnection connection,
        Guid tenantId, Guid siteId, IReadOnlyList<string> hashes, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, (bool Active, Guid ArticleId)>(StringComparer.Ordinal);
        if (hashes.Count == 0) return result;
        var parameters = new List<(string Name, object? Value)> { ("@tenant", tenantId.ToString()), ("@site", siteId.ToString()) };
        parameters.AddRange(hashes.Select((hash, index) => ($"@h{index}", (object?)hash)));
        var rows = await RowsAsync(connection, null, $"""
            SELECT r.url_hash,BIN_TO_UUID(p.article_id),p.status
            FROM content_publication_links p
            JOIN content_references r ON r.tenant_id=p.tenant_id AND r.id=p.reference_id
            WHERE p.tenant_id=UUID_TO_BIN(@tenant) AND p.site_id=UUID_TO_BIN(@site)
              AND r.url_hash IN ({string.Join(',', hashes.Select((_, index) => $"@h{index}"))})
            ORDER BY p.status='active' DESC, COALESCE(p.disabled_at,p.created_at) DESC, p.id;
            """, cancellationToken, [.. parameters]);
        foreach (var row in rows)
            result.TryAdd(row[0], (row[2].Equals("active", StringComparison.OrdinalIgnoreCase), Guid.Parse(row[1])));
        return result;
    }

    private static DateOnly LocalToday(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
}
