using System.Security.Cryptography;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AppCollectorPoolStore
{
    private static CollectorStoreException NameExists() => new("APP_NODE_NAME_EXISTS", "该终端名称已被使用。", 409);
    private static CollectorStoreException InvalidCode() => new("ACTIVATION_CODE_INVALID", "授权码无效或已失效。", 403);
    private static CollectorStoreException CodeNotFound() => new("ENROLLMENT_CODE_NOT_FOUND", "授权码记录不存在。", 404);

    private static void ValidateEnrollment(int ttl, string? note)
    {
        if (!AppEnrollmentRules.TtlValid(ttl) || note?.Length > 255)
            throw new CollectorStoreException("INVALID_ENROLLMENT_CODE", "有效期须为 10、30、120 或 1440 分钟，备注最多 255 个字符。", 400);
    }

    /// <inheritdoc />
    public Task<AppEnrollmentReveal> EnrollNodeAsync(AppEnrollRequest request, Guid? operatorUserId, CancellationToken cancellationToken = default)
    {
        ValidateEnrollment(request.TtlMinutes, request.Note);
        if (!AppEnrollmentRules.NameValid(request.Name) || !AppAdminRules.MaxDevicesValid(request.MaxDevices))
            throw new CollectorStoreException("INVALID_ENROLLMENT_CODE", "终端名称须为 1–64 个字符，模拟器配额须为 1–64。", 400);
        var name = request.Name!.Trim();
        return InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            for (var attempt = 0; ; attempt++)
            {
                var node = "t-" + RandomNumberGenerator.GetString(AppEnrollmentRules.Alphabet, 10).ToLowerInvariant();
                try
                {
                    await ExecuteAsync(c, t, """
                        INSERT INTO collector_app_nodes(node_id, display_name, max_devices, token_hash, status, created_at, updated_at)
                        VALUES (@node, @name, @max, NULL, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                        """, ct, ("@node", node), ("@name", name), ("@max", request.MaxDevices));
                }
                catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
                {
                    if (await QuerySingleAsync(c, t, "SELECT 1 FROM collector_app_nodes WHERE display_name=@name;", ct, ("@name", name)) is not null)
                        throw NameExists();
                    if (attempt == 0) continue;
                    throw;
                }
                return Done(await IssueCodeAsync(c, t, node, name, request.MaxDevices, AppEnrollmentPurpose.Enroll,
                    request.TtlMinutes, request.Note, operatorUserId, ct));
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<AppEnrollmentReveal> ReauthorizeNodeAsync(string nodeId, AppReauthorizeRequest request, Guid? operatorUserId,
        CancellationToken cancellationToken = default)
    {
        nodeId = RequireNodeId(nodeId);
        ValidateEnrollment(request.TtlMinutes, request.Note);
        return InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            var node = await LockEnrollmentNodeAsync(c, t, nodeId, ct);
            // The node serializes all issuance, activation, rotation and revocation for this terminal.
            var previous = await QueryRowsAsync(c, t, """
                SELECT BIN_TO_UUID(id) FROM collector_app_enrollment_codes
                WHERE node_id=@node AND consumed_at IS NULL AND revoked_at IS NULL AND expires_at>UTC_TIMESTAMP(6) FOR UPDATE;
                """, ct, ("@node", nodeId));
            foreach (var row in previous)
                await RevokeCodeRowAsync(c, t, Guid.Parse(row[0]), nodeId, operatorUserId, ct);
            var purpose = Flag(node[2]) ? AppEnrollmentPurpose.Reauthorize : AppEnrollmentPurpose.Enroll;
            return Done(await IssueCodeAsync(c, t, node[4], node[0], Int(node[1]), purpose, request.TtlMinutes, request.Note, operatorUserId, ct));
        }, cancellationToken);
    }

    private static async Task<AppEnrollmentReveal> IssueCodeAsync(MySqlConnection c, MySqlTransaction t, string node, string name, int max,
        AppEnrollmentPurpose purpose, int ttl, string? note, Guid? actor, CancellationToken ct)
    {
        var code = AppEnrollmentRules.NewCode();
        var id = Guid.NewGuid();
        await ExecuteAsync(c, t, """
            INSERT INTO collector_app_enrollment_codes(id, code_hash, node_id, purpose, note, expires_at, created_by, created_at)
            VALUES(UUID_TO_BIN(@id), @hash, @node, @purpose, @note, TIMESTAMPADD(MINUTE,@ttl,UTC_TIMESTAMP(6)), UUID_TO_BIN(@actor), UTC_TIMESTAMP(6));
            """, ct, ("@id", id.ToString()), ("@hash", HashToken(code)), ("@node", node), ("@purpose", AppContractNames.ToStorage(purpose)),
            ("@note", note), ("@ttl", ttl), ("@actor", actor?.ToString()));
        var times = (await QuerySingleAsync(c, t, $"SELECT {Iso("expires_at")}, {Iso("created_at")} FROM collector_app_enrollment_codes WHERE id=UUID_TO_BIN(@id);",
            ct, ("@id", id.ToString())))!;
        await InsertEventAsync(c, t, new AppEvent("enrollment_code_created", Operator(actor), node,
            Detail: new { codeId = id, purpose = AppContractNames.ToStorage(purpose), expiresAt = times[0], maxDevices = max }), ct);
        return new AppEnrollmentReveal(id, AppEnrollmentRules.Format(code), node, name, purpose, max, times[0], times[1]);
    }

    // Node first, then code. Looking up the immutable owning node without a lock avoids reversing that order during activation.
    private static Task<string[]?> FindEnrollmentNodeAsync(MySqlConnection c, MySqlTransaction t, string node, CancellationToken ct)
        => QuerySingleAsync(c, t, """
            SELECT COALESCE(display_name,node_id), max_devices, activated_at IS NOT NULL, BIN_TO_UUID(active_enrollment_code_id), node_id
            FROM collector_app_nodes WHERE node_id=@node FOR UPDATE;
            """, ct, ("@node", node));

    private static async Task<string[]> LockEnrollmentNodeAsync(MySqlConnection c, MySqlTransaction t, string node, CancellationToken ct)
        => await FindEnrollmentNodeAsync(c, t, node, ct) ?? throw new CollectorStoreException("APP_NODE_NOT_FOUND", "采集终端不存在。", 404);

    /// <inheritdoc />
    public Task<AppActivationResult> ActivateNodeAsync(AppActivationRequest request, string? remoteIp, CancellationToken cancellationToken = default)
    {
        AppEnrollmentRules.ValidateActivation(request);
        var hash = HashToken(AppEnrollmentRules.Normalize(request.Code)!);
        return InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            var owner = await QuerySingleAsync(c, t, "SELECT node_id, BIN_TO_UUID(id) FROM collector_app_enrollment_codes WHERE code_hash=@hash;",
                ct, ("@hash", hash));
            if (owner is null) throw InvalidCode();
            var nodeId = owner[0];
            var id = owner[1];
            var node = await FindEnrollmentNodeAsync(c, t, nodeId, ct);
            var row = (await QuerySingleAsync(c, t, """
                SELECT purpose, revoked_at IS NOT NULL, expires_at <= UTC_TIMESTAMP(6), consumed_at IS NOT NULL, consumed_installation_id
                FROM collector_app_enrollment_codes WHERE id=UUID_TO_BIN(@id) FOR UPDATE;
                """, ct, ("@id", id)))!;
            var retry = Flag(row[3]);
            var reason = node is null ? "missing_node" : Flag(row[1]) ? "revoked" : Flag(row[2]) ? "expired"
                : retry && (node[3] != id || row[4] != request.InstallationId) ? "consumed" : null;
            if (reason is not null)
            {
                await InsertEventAsync(c, t, new AppEvent("node_activation_refused", NodeActor(nodeId), nodeId, Detail: new { codeId = id, reason }), ct);
                return Reject<AppActivationResult>(InvalidCode());
            }
            var token = NewToken();
            await ExecuteAsync(c, t, """
                UPDATE collector_app_nodes SET token_hash=@hash, active_enrollment_code_id=UUID_TO_BIN(@id), activated_at=UTC_TIMESTAMP(6),
                    installation_id=@installation, hostname=@hostname, credential_revoked_at=NULL, last_seen_ip=@ip,
                    collector_build_revision=COALESCE(@build,collector_build_revision), updated_at=UTC_TIMESTAMP(6) WHERE node_id=@node;
                UPDATE collector_app_enrollment_codes SET consumed_at=UTC_TIMESTAMP(6), consumed_installation_id=@installation, consumed_ip=@ip
                    WHERE id=UUID_TO_BIN(@id);
                """, ct, ("@hash", HashToken(token)), ("@id", id), ("@installation", request.InstallationId), ("@hostname", request.Hostname),
                ("@ip", remoteIp), ("@build", request.CollectorBuildRevision), ("@node", nodeId));
            await InsertEventAsync(c, t, new AppEvent("node_activated", NodeActor(nodeId), nodeId,
                Detail: new { codeId = id, purpose = row[0], reactivation = Flag(node![2]), retry }), ct);
            var time = (await QuerySingleAsync(c, t, $"SELECT {Iso("activated_at")} FROM collector_app_nodes WHERE node_id=@node;", ct, ("@node", nodeId)))![0];
            // The intervals the terminal starts with (068; the defaults without it). Cached for 30 seconds.
            var runtime = (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, t, ct)).ToRuntime();
            return Done(new AppActivationResult(nodeId, node[0], token, Int(node[1]), time) { Runtime = runtime });
        }, cancellationToken);
    }

    private static readonly string EnrollmentSelect = $"""
        SELECT BIN_TO_UUID(e.id), e.node_id, n.display_name, e.purpose,
            CASE WHEN e.revoked_at IS NOT NULL THEN 'revoked' WHEN e.consumed_at IS NOT NULL THEN 'used'
                 WHEN e.expires_at<=UTC_TIMESTAMP(6) THEN 'expired' ELSE 'unused' END AS code_status,
            e.note, {Iso("e.expires_at")}, {Iso("e.created_at")}, COALESCE(NULLIF(u.display_name,''),u.email),
            {Iso("e.consumed_at")}, e.consumed_ip, {Iso("e.revoked_at")}
        FROM collector_app_enrollment_codes e LEFT JOIN collector_app_nodes n ON n.node_id=e.node_id LEFT JOIN auth_users u ON u.id=e.created_by
        """;

    private static AppEnrollmentCodeView ReadEnrollment(string[] row)
        => new(Guid.Parse(row[0]), row[1], AppAdminSql.Text(row[2]), Enum.Parse<AppEnrollmentPurpose>(row[3], true),
            Enum.Parse<AppEnrollmentCodeStatus>(row[4], true), AppAdminSql.Text(row[5]), row[6], row[7], AppAdminSql.Text(row[8]),
            AppAdminSql.Text(row[9]), AppAdminSql.Text(row[10]), AppAdminSql.Text(row[11]));

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppEnrollmentCodeView>> ListEnrollmentCodesAsync(string? nodeId, AppEnrollmentCodeStatus? status,
        int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 200) throw new CollectorStoreException("INVALID_FILTER", "limit 须为 1–200。", 400);
        await using var c = database.CreateConnection();
        await c.OpenAsync(cancellationToken);
        await AppChannelSchema.RequireEnrollmentAsync(c, null, cancellationToken);
        var rows = await QueryRowsAsync(c, null, EnrollmentSelect + """

            WHERE (@node IS NULL OR e.node_id=@node) HAVING (@status IS NULL OR code_status=@status)
            ORDER BY e.created_at DESC,e.id DESC LIMIT @limit;
            """, cancellationToken, ("@node", nodeId), ("@status", status is { } value ? AppContractNames.ToStorage(value) : null), ("@limit", limit));
        return rows.Select(ReadEnrollment).ToArray();
    }

    /// <inheritdoc />
    public Task<AppEnrollmentMutation> RevokeEnrollmentCodeAsync(Guid id, Guid? operatorUserId, CancellationToken cancellationToken = default)
        => InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            var owner = await QuerySingleAsync(c, t, "SELECT node_id FROM collector_app_enrollment_codes WHERE id=UUID_TO_BIN(@id);", ct,
                ("@id", id.ToString())) ?? throw CodeNotFound();
            await LockEnrollmentNodeAsync(c, t, owner[0], ct);
            var available = await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_app_enrollment_codes WHERE id=UUID_TO_BIN(@id) AND revoked_at IS NULL AND consumed_at IS NULL
                    AND expires_at>UTC_TIMESTAMP(6) FOR UPDATE;
                """, ct, ("@id", id.ToString()));
            if (available is not null) await RevokeCodeRowAsync(c, t, id, owner[0], operatorUserId, ct);
            var row = await QuerySingleAsync(c, t, EnrollmentSelect + " WHERE e.id=UUID_TO_BIN(@id);", ct, ("@id", id.ToString()));
            return Done(new AppEnrollmentMutation(available is not null, ReadEnrollment(row!)));
        }, cancellationToken);

    private static async Task RevokeCodeRowAsync(MySqlConnection c, MySqlTransaction t, Guid id, string node, Guid? actor, CancellationToken ct)
    {
        await ExecuteAsync(c, t, """
            UPDATE collector_app_enrollment_codes SET revoked_at=UTC_TIMESTAMP(6), revoked_by=UUID_TO_BIN(@actor) WHERE id=UUID_TO_BIN(@id);
            """, ct, ("@actor", actor?.ToString()), ("@id", id.ToString()));
        await InsertEventAsync(c, t, new AppEvent("enrollment_code_revoked", Operator(actor), node, Detail: new { codeId = id }), ct);
    }

    /// <inheritdoc />
    public Task<bool> RevokeCredentialAsync(string nodeId, Guid? operatorUserId, CancellationToken cancellationToken = default)
    {
        nodeId = RequireNodeId(nodeId);
        return InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            await LockNodeAsync(c, t, nodeId, ct);
            var changed = await ExecuteAsync(c, t, """
                UPDATE collector_app_nodes SET token_hash=NULL, active_enrollment_code_id=NULL, credential_revoked_at=UTC_TIMESTAMP(6), updated_at=UTC_TIMESTAMP(6)
                WHERE node_id=@node AND token_hash IS NOT NULL;
                """, ct, ("@node", nodeId)) != 0;
            if (changed) await InsertEventAsync(c, t, new AppEvent("node_credential_revoked", Operator(operatorUserId), nodeId), ct);
            return Done(changed);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> RenameNodeAsync(string nodeId, string? name, Guid? operatorUserId, CancellationToken cancellationToken = default)
    {
        nodeId = RequireNodeId(nodeId);
        if (!AppEnrollmentRules.NameValid(name)) throw new CollectorStoreException("INVALID_APP_NODE", "终端名称须为 1–64 个字符。", 400);
        name = name!.Trim();
        return InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            await LockNodeAsync(c, t, nodeId, ct);
            int changed;
            try
            {
                changed = await ExecuteAsync(c, t, """
                    UPDATE collector_app_nodes SET display_name=@name, updated_at=UTC_TIMESTAMP(6)
                    WHERE node_id=@node AND NOT (BINARY display_name <=> BINARY @name);
                    """, ct, ("@name", name), ("@node", nodeId));
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { throw NameExists(); }
            if (changed != 0) await InsertEventAsync(c, t, new AppEvent("node_renamed", Operator(operatorUserId), nodeId, Detail: new { name }), ct);
            return Done(changed != 0);
        }, cancellationToken);
    }
}
