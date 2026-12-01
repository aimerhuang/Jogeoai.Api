using System.Text.Json;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using static Jogeoai.Tests.AppLeaseSqlTests;

namespace Jogeoai.Tests;

/// <summary>在已迁移 053 的隔离库验证授权、并发激活、凭证替代及审计。每条用例只清理其夹具创建的行。</summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed class AppEnrollmentSqlTests
{
    private const string Installation = "install-0123456789";
    private const string Ip = "192.0.2.34";

    private static async Task<AppEnrollmentReveal> EnrollAsync(Pool pool, Guid? actor = null)
    {
        var issued = await pool.Store().EnrollNodeAsync(new($"终端-{Guid.NewGuid():N}"), actor);
        pool.Track(issued.NodeId);
        return issued;
    }

    private static Task<AppActivationResult> Activate(AppCollectorPoolStore store, AppEnrollmentReveal issue, string id = Installation)
        => store.ActivateNodeAsync(new(issue.Code, id, "mac-mini", "rev"), Ip);

    [AppChannelMySqlFact]
    public Task EnrollmentAndActivationKeepOnlyDigestsAndNeverDiscloseTheReasonForARejectedCode() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var actor = Guid.NewGuid();
        var issue = await EnrollAsync(pool, actor);
        var id = issue.NodeId;
        var hash = AppCollectorPoolStore.HashToken(AppEnrollmentRules.Normalize(issue.Code)!);
        Assert.Equal(hash, await pool.RowAsync("SELECT code_hash FROM collector_app_enrollment_codes WHERE id=UUID_TO_BIN(@id);", ("@id", issue.Id.ToString())));
        Assert.Equal("1", await pool.RowAsync("SELECT token_hash IS NULL FROM collector_app_nodes WHERE node_id=@n;", ("@n", id)));
        var duplicate = await Assert.ThrowsAsync<CollectorStoreException>(() => store.EnrollNodeAsync(new(issue.Name.ToUpperInvariant()), actor));
        Assert.Equal((409, "APP_NODE_NAME_EXISTS"), (duplicate.StatusCode, duplicate.Code));
        var activated = await Activate(store, issue);
        Assert.Equal((id, AppNodeStatus.Active), ((await store.AuthenticateNodeAsync(activated.Token))!.NodeId, (await store.AuthenticateNodeAsync(activated.Token))!.Status));
        Assert.Equal(AppCollectorPoolStore.HashToken(activated.Token), await pool.RowAsync("SELECT token_hash FROM collector_app_nodes WHERE node_id=@n;", ("@n", id)));
        var used = Assert.Single(await store.ListEnrollmentCodesAsync(id, AppEnrollmentCodeStatus.Used, 1));
        Assert.Equal((issue.Id, Ip), (used.Id, used.UsedIp));
        Assert.False((await store.RevokeEnrollmentCodeAsync(issue.Id, actor)).Changed);
        var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, issue, Installation.ToUpperInvariant()));
        var expiring = await store.ReauthorizeNodeAsync(id, new(), actor);
        await pool.ExecAsync("UPDATE collector_app_enrollment_codes SET expires_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);", ("@id", expiring.Id.ToString()));
        Assert.Equal(expiring.Id, Assert.Single(await store.ListEnrollmentCodesAsync(id, AppEnrollmentCodeStatus.Expired, 10)).Id);
        Assert.False((await store.RevokeEnrollmentCodeAsync(expiring.Id, actor)).Changed);
        var expired = await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, expiring));
        var pending = await store.ReauthorizeNodeAsync(id, new(), actor);
        Assert.Equal(expiring.Id, Assert.Single(await store.ListEnrollmentCodesAsync(id, AppEnrollmentCodeStatus.Expired, 10)).Id);
        Assert.True((await store.RevokeEnrollmentCodeAsync(pending.Id, actor)).Changed);
        var revoked = await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, pending));
        var missing = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ActivateNodeAsync(new(AppEnrollmentRules.NewCode(), Installation), Ip));
        foreach (var ex in new[] { refused, expired, revoked, missing })
            Assert.Equal((403, "ACTIVATION_CODE_INVALID", missing.Message), (ex.StatusCode, ex.Code, ex.Message));
        Assert.Equal(3, await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND event_kind='node_activation_refused';", ("@n", id)));
        var details = await pool.RowAsync("SELECT GROUP_CONCAT(CAST(detail AS CHAR)) FROM collector_app_events WHERE node_id=@n;", ("@n", id));
        var views = JsonSerializer.Serialize(await store.ListEnrollmentCodesAsync(id, null, 200));
        foreach (var secret in new[] { issue.Code, AppEnrollmentRules.Normalize(issue.Code)!, activated.Token, hash })
        {
            Assert.DoesNotContain(secret, details);
            Assert.DoesNotContain(secret, views);
        }
        Assert.True(await pool.CountAsync("SELECT COUNT(*) FROM collector_app_events WHERE node_id=@n AND actor=@a AND event_kind='enrollment_code_created';",
            ("@n", id), ("@a", $"operator:{actor:N}")) > 0);
    });

    [AppChannelMySqlFact]
    public Task RetryWorksOnlyForTheCurrentCredentialAndReauthorizationPreservesBindings() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var first = await EnrollAsync(pool);
        var node = first.NodeId;
        var one = await Activate(store, first);
        var retry = await Activate(store, first);
        Assert.Null(await store.AuthenticateNodeAsync(one.Token));
        var binding = await pool.BindAsync(node, "avd", "doubao");
        var second = await store.ReauthorizeNodeAsync(node, new(), null);
        Assert.Equal(AppEnrollmentPurpose.Reauthorize, second.Purpose);
        Assert.NotNull(await store.AuthenticateNodeAsync(retry.Token));
        var refreshed = await Activate(store, second);
        Assert.Null(await store.AuthenticateNodeAsync(retry.Token));
        Assert.NotNull(await store.AuthenticateNodeAsync(refreshed.Token));
        Assert.Equal(binding, Assert.Single(await store.ListBindingsAsync(node, null, null)).Id);
        await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, first));
        Assert.True(await store.RevokeCredentialAsync(node, null));
        Assert.False(await store.RevokeCredentialAsync(node, null));
        Assert.Null(await store.AuthenticateNodeAsync(refreshed.Token));
        await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, second));
        var third = await store.ReauthorizeNodeAsync(node, new(), null);
        await store.SetNodeStatusAsync(node, AppNodeStatus.Disabled, null);
        var disabled = await Activate(store, third);
        Assert.Equal(AppNodeStatus.Disabled, (await store.AuthenticateNodeAsync(disabled.Token))!.Status);
        var rotated = await store.RotateNodeTokenAsync(node, null);
        Assert.NotNull(await store.AuthenticateNodeAsync(rotated.Token));
        Assert.Null(await store.AuthenticateNodeAsync(disabled.Token));
        await Assert.ThrowsAsync<CollectorStoreException>(() => Activate(store, third));
        Assert.False(await store.RenameNodeAsync(node, first.Name, null));
        Assert.True(await store.RenameNodeAsync(node, "改名-" + node, null));
    });

    [AppChannelMySqlFact]
    public Task ConcurrentIssuanceLeavesOneUnusedCodeAndConcurrentRetriesLeaveOneValidToken() => PoolAsync(async (pool, _) =>
    {
        var store = pool.Store();
        var issue = await EnrollAsync(pool);
        var codes = await Task.WhenAll(store.ReauthorizeNodeAsync(issue.NodeId, new(), null), store.ReauthorizeNodeAsync(issue.NodeId, new(), null));
        var pending = Assert.Single(await store.ListEnrollmentCodesAsync(issue.NodeId, AppEnrollmentCodeStatus.Unused, 50));
        var winner = Assert.Single(codes, c => c.Id == pending.Id);
        var tokens = await Task.WhenAll(Activate(store, winner), Activate(store, winner));
        Assert.NotEqual(tokens[0].Token, tokens[1].Token);
        var valid = await Task.WhenAll(tokens.Select(t => store.AuthenticateNodeAsync(t.Token)));
        Assert.Single(valid, value => value is not null);
        Assert.Equal(2, (await store.ListEnrollmentCodesAsync(issue.NodeId, AppEnrollmentCodeStatus.Revoked, 50)).Count);
    });
}
