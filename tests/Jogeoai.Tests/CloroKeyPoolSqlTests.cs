using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Providers.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Tests;

public sealed class CloroKeyPoolSqlTests
{
    [Fact]
    public void Migration022IsAdditiveReplaySafeAndKeepsSingletonKeyForRollback()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations/022_cloro_api_key_pool.sql"));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        var sql = File.ReadAllText(path);

        Assert.Contains("CREATE TABLE IF NOT EXISTS cloro_api_keys", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS cloro_key_events", sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE KEY uq_cloro_api_keys_sha (api_key_sha256)", sql, StringComparison.Ordinal);
        Assert.Contains("ix_cloro_api_keys_pick (enabled, archived_at, status, priority, cycle_resets_at)", sql, StringComparison.Ordinal);
        Assert.Contains("fk_cloro_key_events_key FOREIGN KEY (key_id) REFERENCES cloro_api_keys (id)", sql, StringComparison.Ordinal);
        foreach (var column in new[] { "cloro_key_id", "credit_resubmit_count", "pool_exhausted_since" })
            Assert.Contains($"column_name = '{column}'", sql, StringComparison.Ordinal);
        Assert.Contains("index_name = 'ix_provider_tasks_cloro_key_state'", sql, StringComparison.Ordinal);
        // The singleton value is only relaxed to NULL, never cleared, so an older release can still read it.
        Assert.Contains("MODIFY COLUMN api_key TEXT NULL", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("SET api_key", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSERT IGNORE INTO cloro_api_keys", sql, StringComparison.Ordinal);
        Assert.Contains("'default'", sql, StringComparison.Ordinal);
        Assert.Contains("t.cloro_key_id IS NULL AND t.external_task_id IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("'succeeded'", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ENUM(", sql, StringComparison.OrdinalIgnoreCase);
    }

    // Requires the isolated stage-1 test database with migration 022 already applied.
    [Stage1MySqlFact]
    public async Task MigratedMySql_PicksByPriorityThenResetThenLastUseAndWritesBackStates()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION")!;
        Assert.Equal("jogeoai_stage1_20260926", new MySqlConnectionStringBuilder(connectionString).Database);
        var store = new CloroKeyPoolStore(new MySqlDatabase(connectionString), Options.Create(new CloroKeyPoolOptions()));
        ICloroKeyAdminStore admin = store;
        // Ignore keys created by other runs in the shared test database.
        var existing = (await admin.ListAsync(true)).Select(view => view.Id).ToList();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        async Task<CloroKeyView> Create(string name, int priority, bool enabled = true) =>
            await admin.CreateAsync(new CreateCloroKeyCommand($"sql-{name}-{suffix}", $"sql-key-{name}-{Guid.NewGuid():N}", priority, enabled));

        var later = await Create("later", 10);
        var sooner = await Create("sooner", 10);
        var disabled = await Create("disabled", 5, enabled: false);
        var cooling = await Create("cooling", 1);
        var now = DateTimeOffset.UtcNow;
        await store.ApplyCreditsAsync(later.Id, new CloroCreditsSnapshot(100, 500, now.AddDays(5), now));
        await store.ApplyCreditsAsync(sooner.Id, new CloroCreditsSnapshot(100, 500, now.AddDays(2), now));
        await store.MarkRejectedAsync(cooling.Id, null, CloroKeyRejection.ConcurrencyLimited, "CONCURRENCY_LIMIT_EXCEEDED");

        Assert.Equal(sooner.Id, (await store.PickAsync(existing))?.KeyId);
        Assert.Equal(CloroKeyStatus.Cooling, (await admin.GetAsync(cooling.Id))!.Status);
        Assert.False((await admin.GetAsync(disabled.Id))!.Available);

        await store.MarkRejectedAsync(sooner.Id, Guid.NewGuid(), CloroKeyRejection.InsufficientCredits, "INSUFFICIENT_CREDITS");
        var exhausted = (await admin.GetAsync(sooner.Id))!;
        Assert.Equal(CloroKeyStatus.Exhausted, exhausted.Status);
        Assert.False(exhausted.Available);
        Assert.Null(exhausted.CreditsCheckedAt);
        Assert.Equal("INSUFFICIENT_CREDITS", exhausted.LastErrorCode);
        Assert.Equal(later.Id, (await store.PickAsync(existing))?.KeyId);

        // Positive balance that has not grown since exhaustion stays exhausted; a top-up recovers it.
        await store.ApplyCreditsAsync(sooner.Id, new CloroCreditsSnapshot(100, 500, now.AddDays(2), now));
        Assert.Equal(CloroKeyStatus.Exhausted, (await admin.GetAsync(sooner.Id))!.Status);
        await store.ApplyCreditsAsync(sooner.Id, new CloroCreditsSnapshot(150, 500, now.AddDays(2), now));
        Assert.Equal(CloroKeyStatus.Active, (await admin.GetAsync(sooner.Id))!.Status);

        await store.MarkUsedAsync(sooner.Id, Guid.NewGuid(), $"sql-external-{suffix}");
        Assert.NotNull((await admin.GetAsync(sooner.Id))!.LastUsedAt);
        Assert.Equal(later.Id, (await store.PickAsync([.. existing, sooner.Id]))?.KeyId);

        var duplicate = await Assert.ThrowsAsync<CollectorStoreException>(() =>
            admin.CreateAsync(new CreateCloroKeyCommand(later.AccountLabel, $"sql-key-other-{Guid.NewGuid():N}", 1, true)));
        Assert.Equal("CLORO_KEY_DUPLICATE", duplicate.Code);

        Assert.Equal(new CloroKeyArchiveResult(true, 0), await admin.ArchiveAsync(later.Id));
        Assert.Equal(new CloroKeyArchiveResult(true, 0), await admin.ArchiveAsync(later.Id));
        Assert.DoesNotContain(await admin.ListAsync(false), view => view.Id == later.Id);
        Assert.NotNull((await store.GetAsync(later.Id))?.ApiKey);
    }

    // Requires the isolated stage-1 test database with migration 022 applied. Every change runs in one transaction that is
    // rolled back, so keys left by other runs are hidden only inside it and nothing is written.
    [Stage1MySqlFact]
    public async Task MigratedMySql_SummaryReportsExhaustedOnlyWhenNoKeyIsSelectableOrCooling()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_STAGE1_TEST_CONNECTION")!;
        Assert.Equal("jogeoai_stage1_20260926", new MySqlConnectionStringBuilder(connectionString).Database);
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task Exec(string sql)
        {
            await using var command = new MySqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        async Task Insert(string name, string status, string? credits, string? cooldownUntil = null)
        {
            var suffix = Guid.NewGuid().ToString("N");
            await Exec($"""
                INSERT INTO cloro_api_keys (id, account_label, api_key, api_key_sha256, key_hint, status, credits_remaining,
                    cooldown_until, exhausted_at, created_at, updated_at)
                VALUES (UUID_TO_BIN(UUID()), 'summary-{name}-{suffix[..8]}', 'k-{suffix}', SHA2('{suffix}', 256), 'abcd', '{status}',
                    {credits ?? "NULL"}, {cooldownUntil ?? "NULL"}, IF('{status}' = 'exhausted', UTC_TIMESTAMP(6), NULL),
                    UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """);
        }
        Task<(CloroKeyPoolSummary Summary, int EnabledKeys)> Read() =>
            CloroKeyPoolStore.ReadSummaryAsync(connection, transaction, 1m, 100m, CancellationToken.None);
        try
        {
            await Exec("UPDATE cloro_api_keys SET archived_at = UTC_TIMESTAMP(6) WHERE archived_at IS NULL;");
            Assert.Equal((0, null), ((await Read()).EnabledKeys, (await Read()).Summary.UnavailableReason));

            // Six keys out of credit, like the local pool on 2026-11-29: exhausted, or balance at or under the threshold.
            await Insert("a", "exhausted", "0");
            await Insert("b", "exhausted", "2");
            await Insert("c", "active", "1");
            var exhausted = await Read();
            Assert.Equal(3, exhausted.EnabledKeys);
            Assert.Equal(0, exhausted.Summary.AvailableKeys);
            Assert.Equal(CloroKeyPoolStatus.Exhausted, exhausted.Summary.Status);
            Assert.Equal(CloroAvailabilityRules.KeysExhausted, exhausted.Summary.UnavailableReason?.Code);

            // A key that is only cooling down after a 429 keeps the models available.
            await Insert("cooling", "cooling", "50", "DATE_ADD(UTC_TIMESTAMP(6), INTERVAL 30 SECOND)");
            Assert.Null((await Read()).Summary.UnavailableReason);
            await Exec("UPDATE cloro_api_keys SET cooldown_until = NULL, credits_remaining = 80 WHERE account_label LIKE 'summary-cooling-%';");
            var healthy = await Read();
            Assert.Equal(1, healthy.Summary.AvailableKeys);
            Assert.Null(healthy.Summary.UnavailableReason);

            await Exec("UPDATE cloro_api_keys SET status = 'invalid' WHERE account_label LIKE 'summary-%';");
            Assert.Equal(CloroAvailabilityRules.KeysInvalid, (await Read()).Summary.UnavailableReason?.Code);
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }
}
