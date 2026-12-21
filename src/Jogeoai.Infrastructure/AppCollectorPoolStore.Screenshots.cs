using Amazon.Runtime;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using System.Runtime.InteropServices;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 回答长截图存证的上传（迁移 086，design.md §5）。只读核对被接受的结果与声明的哈希，写对象后再写存证行；
/// 任何情况下都不修改任务、检测、结果提交或积分。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    /// <inheritdoc />
    public Task<AppScreenshotUploadResult> StoreScreenshotAsync(AppScreenshotUploadCommand command, IObjectStorage storage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        // The controller has already checked all of this; a direct caller must not get around it.
        if (AppScreenshotRules.NormalizeSha256(command.Sha256) != command.Sha256 || command.LeaseVersion < 1 || command.TaskId == Guid.Empty
            || command.Content.Length is < 1 or > AppScreenshotRules.MaxBytes || !AppScreenshotRules.ContentTypes.Contains(command.ContentType)
            || command.Width is < 1 or > AppScreenshotRules.MaxWidth || command.Height is < 1 or > AppScreenshotRules.MaxHeight)
            throw new CollectorStoreException(AppScreenshotRules.InvalidCode, "长截图上传的参数不完整。", 400);
        var windowHours = appChannel?.Value.Screenshot.EffectiveUploadWindowHours() ?? AppScreenshotRules.DefaultUploadWindowHours;
        return InTransactionAsync(async (c, t, ct) =>
        {
            try
            {
                return Done(await StoreScreenshotAsync(c, t, command, storage, windowHours, ct));
            }
            catch (MySqlException exception) when (AppScreenshotSchema.IsMissingTable(exception))
            {
                // 086 was rolled back while this process had it cached as applied: back to 503, not 500.
                AppScreenshotSchema.Forget(c);
                throw AppScreenshotRules.NotMigrated();
            }
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.LockWaitTimeout)
            {
                // Only another upload of the same result holds the submission row lock (while it writes the object); retryable.
                throw new CollectorStoreException(AppScreenshotRules.StorageUnavailableCode, "这条结果的长截图正在由另一个请求保存，请稍后重试。", 503);
            }
        }, cancellationToken);
    }

    private async Task<AppScreenshotUploadResult> StoreScreenshotAsync(MySqlConnection c, MySqlTransaction t, AppScreenshotUploadCommand command,
        IObjectStorage storage, int windowHours, CancellationToken ct)
    {
        await AppScreenshotSchema.RequireAsync(c, t, ct);
        var task = ("@task", (object)command.TaskId.ToString());
        var owner = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(check_id), channel, required_web_executor FROM collector_tasks WHERE id = UUID_TO_BIN(@task);
            """, ct, task);
        // A task of the old desktop web path is not a node task: the node route does not say whether it exists (web_node tasks are, 090).
        if (owner is null || (owner[2] != AppChannel && !IsWebNodeTask(owner[2], owner[3].Length == 0 ? null : owner[3])) || owner[1].Length == 0)
            throw new CollectorStoreException("TASK_NOT_FOUND", "采集任务不存在。", 404);
        var (tenantId, checkId) = (Guid.Parse(owner[0]), Guid.Parse(owner[1]));

        // The accepted submission of exactly this node and lease version. Its row lock serializes concurrent uploads for the
        // task, so the object key below has a single writer at a time. Stale, missing and other nodes' results look the same.
        // Lock scope: this lock (and the transaction) is held while the object is written (up to 20 MiB). No other path locks
        // collector_result_submissions rows — results intake only reads them and inserts new ones, lease / failure / sent flows
        // do not touch them — so only a second upload of the same result waits. A task has one check (uq_collector_tasks_check)
        // and at most one accepted submission, so this is the only writer of the check's key. The request body was read
        // completely before the transaction began.
        var accepted = await QuerySingleAsync(c, t, """
            SELECT received_at < UTC_TIMESTAMP(6) - INTERVAL @hours HOUR FROM collector_result_submissions
            WHERE collector_task_id = UUID_TO_BIN(@task) AND lease_version = @version AND node_id = @node AND disposition = 'accepted'
            ORDER BY received_at LIMIT 1 FOR UPDATE;
            """, ct, task, ("@hours", windowHours), ("@version", command.LeaseVersion), ("@node", command.NodeId))
            ?? throw new CollectorStoreException(AppScreenshotRules.ResultNotFoundCode, "没有该节点在这个租约版本上被接受的结果。", 404);
        if (Flag(accepted[0]))
            throw new CollectorStoreException(AppScreenshotRules.UploadWindowClosedCode, $"结果被接受已超过 {windowHours} 小时，不再接收长截图。", 410);

        var declared = await QuerySingleAsync(c, t, """
            SELECT CASE WHEN JSON_TYPE(JSON_EXTRACT(result_metadata, '$.app.screenshotSha256')) = 'STRING'
                        THEN JSON_UNQUOTE(JSON_EXTRACT(result_metadata, '$.app.screenshotSha256')) END
            FROM visibility_checks WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@check", checkId.ToString()), ("@tenant", tenantId.ToString()));
        var expected = AppScreenshotRules.NormalizeSha256(declared?[0])
            ?? throw new CollectorStoreException(AppScreenshotRules.NotDeclaredCode, "这条结果没有声明 screenshotSha256，不接收长截图。", 409);
        // Also covers a different file after one was stored: the stored file always has the declared hash.
        if (!string.Equals(expected, command.Sha256, StringComparison.Ordinal))
            throw new CollectorStoreException(AppScreenshotRules.HashMismatchCode, "文件的 SHA-256 与结果声明的不一致，未保存。", 409);

        // READ COMMITTED (InTransactionAsync): this read runs after the lock was granted, so it sees the row a concurrent
        // upload committed before releasing the lock. The delete below therefore never runs on a key whose row exists.
        if (await AppScreenshotSchema.ReadAsync(c, t, tenantId, checkId, ct) is { } existing)
            return Uploaded(AppScreenshotUploadDisposition.Duplicate, existing);

        var key = AppScreenshotKeys.For(tenantId, checkId);
        try
        {
            // No row and the lock is held: anything at the key was left by an attempt whose row was never committed, so a
            // failure between this delete and the write below can only lose an orphan, never a stored screenshot.
            await storage.DeleteAsync(key, ct);
            using var content = MemoryMarshal.TryGetArray(command.Content, out var segment)
                ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(command.Content.ToArray(), writable: false);
            await storage.PutAtAsync(key, content, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AmazonServiceException
                                               or AmazonClientException or HttpRequestException)
        {
            logger?.LogWarning("App screenshot storage write failed: task {TaskId}, check {CheckId}, {ErrorType}.",
                command.TaskId, checkId, exception.GetType().Name);
            throw new CollectorStoreException(AppScreenshotRules.StorageUnavailableCode, "长截图暂时无法保存，请稍后重试。", 503);
        }

        // The object is written first: if this insert or the commit fails the object stays at its deterministic key and the
        // retry replaces it with the same bytes.
        var inserted = await ExecuteAsync(c, t, """
            INSERT IGNORE INTO app_answer_screenshots
                (check_id, tenant_id, collector_task_id, lease_version, node_id, sha256, content_type, byte_size, width, height, storage_key, stored_at)
            VALUES (UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@task), @version, @node, @sha, @type, @size, @width, @height, @key,
                UTC_TIMESTAMP(6));
            """, ct, task, ("@check", checkId.ToString()), ("@tenant", tenantId.ToString()), ("@version", command.LeaseVersion),
            ("@node", command.NodeId), ("@sha", command.Sha256), ("@type", command.ContentType), ("@size", command.Content.Length),
            ("@width", command.Width), ("@height", command.Height), ("@key", key));
        var row = await AppScreenshotSchema.ReadAsync(c, t, tenantId, checkId, ct)
            ?? throw new InvalidOperationException("The screenshot row was not found after the insert.");
        if (inserted == 0) return Uploaded(AppScreenshotUploadDisposition.Duplicate, row);
        logger?.LogInformation("App screenshot stored: task {TaskId}, check {CheckId}, node {NodeId}, sha256 {Sha}…, {Bytes} bytes, {Width}x{Height}.",
            command.TaskId, checkId, command.NodeId, command.Sha256[..12], command.Content.Length, command.Width, command.Height);
        return Uploaded(AppScreenshotUploadDisposition.Stored, row);
    }

    private static AppScreenshotUploadResult Uploaded(AppScreenshotUploadDisposition disposition, AppScreenshotRecord row)
        => new(disposition, row.CheckId, row.Sha256, row.ContentType, row.ByteSize, row.Width, row.Height);
}
