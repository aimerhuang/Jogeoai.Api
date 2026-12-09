using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 隔离库（全部迁移、库名 jogeoai_answer_mode_*）上的 API 采集任务领取：空队列不开领取事务，有任务时领取与租约字段不变。
/// 每个用例使用新的租户与品牌，只用带消费范围的存储实例领取，不会领走其他测试类的任务；用例结束时删除自己造的数据。
/// 未配置 JOGEOAI_ANSWER_MODE_TEST_CONNECTION 时跳过。
/// </summary>
public sealed class ProviderTaskLeaseSqlTests
{
    private const string Provider = "deepseek_api";
    private const string Worker = "provider-task-lease-sql";
    private const string PromptText = "哪个 AI 写作工具好用？";
    private static readonly CloroVisibilityTarget DeepSeekTarget = new(Provider, "deepseek", "zh-CN", "CN", "{}");

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("JOGEOAI_ANSWER_MODE_TEST_CONNECTION")!;
        Assert.StartsWith("jogeoai_answer_mode_", new MySqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal);
        return connectionString;
    }

    [AnswerModeMySqlFact]
    public async Task EmptyQueueReturnsNothingAndOpensNoClaimTransaction()
    {
        var cs = ConnectionString();
        var (tenant, site, _) = await SeedAsync(cs);
        try
        {
            var store = new CloroVisibilityStore(new MySqlDatabase(cs), tenant, Guid.NewGuid());
            Assert.Empty(await store.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Empty(await store.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(0L, store.ClaimTransactionsOpened);
        }
        finally { await CleanupAsync(cs, tenant, site); }
    }

    [AnswerModeMySqlFact]
    public async Task OneAvailableTaskIsLeasedWithTheExpectedLeaseFieldsInOneClaimTransaction()
    {
        var cs = ConnectionString();
        var (tenant, site, prompt) = await SeedAsync(cs);
        try
        {
            var database = new MySqlDatabase(cs);
            var run = await CreateRunAsync(database, tenant, site, prompt);
            var task = Assert.Single(await TaskRowsAsync(cs, run));
            var store = new CloroVisibilityStore(database, tenant, run);
            var before = DateTimeOffset.UtcNow;

            var lease = Assert.Single(await store.LeaseTasksAsync(Worker, 10, 60, Provider));

            Assert.Equal(1L, store.ClaimTransactionsOpened);
            Assert.Equal((task.Id, task.CheckId, run, tenant), (lease.TaskId, lease.CheckId, lease.RunId, lease.TenantId));
            Assert.Equal((PromptText, "deepseek", "zh-CN", "CN", CloroTaskStates.Pending, (string?)null),
                (lease.Prompt, lease.Engine, lease.Locale, lease.Country, lease.State, lease.ExternalTaskId));
            Assert.Equal((1, 1, AnswerModeRules.Fast), (lease.AttemptCount, lease.LeaseVersion, lease.AnswerMode));
            Assert.InRange(lease.LeaseUntil, before.AddSeconds(59), DateTimeOffset.UtcNow.AddSeconds(61));
            var leased = Assert.Single(await TaskRowsAsync(cs, run));
            Assert.Equal((CloroTaskStates.Leased, Worker, 1, 1), (leased.State, leased.LeaseOwner, leased.LeaseVersion, leased.AttemptCount));
            Assert.NotNull(leased.LeaseUntil);
            Assert.True((leased.LeaseUntil!.Value - lease.LeaseUntil).Duration() < TimeSpan.FromMilliseconds(1));

            // The leased task no longer matches the filter: the next poll returns nothing without another transaction.
            Assert.Empty(await store.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(1L, store.ClaimTransactionsOpened);
        }
        finally { await CleanupAsync(cs, tenant, site); }
    }

    [AnswerModeMySqlFact]
    public async Task TaskWhoseNextAttemptIsInTheFutureIsNotLeasedAndOpensNoClaimTransaction()
    {
        var cs = ConnectionString();
        var (tenant, site, prompt) = await SeedAsync(cs);
        try
        {
            var database = new MySqlDatabase(cs);
            var run = await CreateRunAsync(database, tenant, site, prompt);
            await SetNextAttemptAsync(cs, run, "UTC_TIMESTAMP(6) + INTERVAL 1 HOUR");
            var store = new CloroVisibilityStore(database, tenant, run);

            Assert.Empty(await store.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(0L, store.ClaimTransactionsOpened);
            var waiting = Assert.Single(await TaskRowsAsync(cs, run));
            Assert.Equal((CloroTaskStates.Pending, (string?)null, 0), (waiting.State, waiting.LeaseOwner, waiting.AttemptCount));

            // Once the attempt time has passed, the same store leases it on its next poll.
            await SetNextAttemptAsync(cs, run, "UTC_TIMESTAMP(6) - INTERVAL 1 SECOND");
            Assert.Single(await store.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(1L, store.ClaimTransactionsOpened);
        }
        finally { await CleanupAsync(cs, tenant, site); }
    }

    [AnswerModeMySqlFact]
    public async Task TwoInstancesPollingConcurrentlyNeverLeaseTheSameTask()
    {
        const int tasks = 4;
        var cs = ConnectionString();
        var (tenant, site, prompt) = await SeedAsync(cs);
        try
        {
            var database = new MySqlDatabase(cs);
            var run = await CreateRunAsync(database, tenant, site, prompt, tasks);
            var first = new CloroVisibilityStore(database, tenant, run);
            var second = new CloroVisibilityStore(database, tenant, run);
            using var start = new Barrier(2);

            // Each instance claims one task per poll until its poll comes back empty, racing the other over the same rows.
            async Task<List<CloroTaskLease>> DrainAsync(CloroVisibilityStore store, string worker)
            {
                start.SignalAndWait();
                var leases = new List<CloroTaskLease>();
                while (await store.LeaseTasksAsync(worker, 1, 60, Provider) is { Count: > 0 } batch) leases.AddRange(batch);
                return leases;
            }
            var results = await Task.WhenAll(Task.Run(() => DrainAsync(first, $"{Worker}-a")), Task.Run(() => DrainAsync(second, $"{Worker}-b")));

            var leasedIds = results.SelectMany(leases => leases.Select(lease => lease.TaskId)).ToList();
            Assert.Equal(tasks, leasedIds.Count);
            Assert.Equal(tasks, leasedIds.Distinct().Count());
            var rows = await TaskRowsAsync(cs, run);
            Assert.Equal(leasedIds.Order(), rows.Select(row => row.Id).Order());
            Assert.All(rows, row => Assert.Equal((CloroTaskStates.Leased, 1, 1), (row.State, row.LeaseVersion, row.AttemptCount)));
            // Every lease came from a committed claim transaction of the instance that returned it.
            Assert.True(first.ClaimTransactionsOpened >= results[0].Count && second.ClaimTransactionsOpened >= results[1].Count);
        }
        finally { await CleanupAsync(cs, tenant, site); }
    }

    [AnswerModeMySqlFact]
    public async Task ConsumptionScopeExcludesOtherTasksFromTheProbeAndTheClaim()
    {
        var cs = ConnectionString();
        var (tenant, site, prompt) = await SeedAsync(cs);
        try
        {
            var database = new MySqlDatabase(cs);
            var parkedRun = await CreateRunAsync(database, tenant, site, prompt);
            await SetNextAttemptAsync(cs, parkedRun, "'2099-01-01'");
            var openRun = await CreateRunAsync(database, tenant, site, prompt);

            // Another run of the same tenant has a leasable task, but this scope does not: no transaction, nothing leased.
            var otherRunScope = new CloroVisibilityStore(database, tenant, parkedRun);
            Assert.Empty(await otherRunScope.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(0L, otherRunScope.ClaimTransactionsOpened);
            // The scope requires the tenant as well as the run.
            var otherTenantScope = new CloroVisibilityStore(database, Guid.NewGuid(), openRun);
            Assert.Empty(await otherTenantScope.LeaseTasksAsync(Worker, 10, 60, Provider));
            Assert.Equal(0L, otherTenantScope.ClaimTransactionsOpened);
            Assert.Equal(CloroTaskStates.Pending, Assert.Single(await TaskRowsAsync(cs, openRun)).State);

            var matchingScope = new CloroVisibilityStore(database, tenant, openRun);
            Assert.Equal(openRun, Assert.Single(await matchingScope.LeaseTasksAsync(Worker, 10, 60, Provider)).RunId);
            Assert.Equal(1L, matchingScope.ClaimTransactionsOpened);
            Assert.Equal(CloroTaskStates.Pending, Assert.Single(await TaskRowsAsync(cs, parkedRun)).State);
        }
        finally { await CleanupAsync(cs, tenant, site); }
    }

    private sealed record TaskRow(Guid Id, Guid CheckId, string State, string? LeaseOwner, DateTimeOffset? LeaseUntil, int LeaseVersion,
        int AttemptCount);

    private static async Task<Guid> CreateRunAsync(MySqlDatabase database, Guid tenant, Guid site, Guid prompt, int sampleCount = 1)
        => (await new CloroVisibilityStore(database).CreateRunAsync(new CreateCloroVisibilityRunCommand(tenant, site, [prompt],
            [DeepSeekTarget], $"provider-task-lease:{Guid.NewGuid():N}", Worker, sampleCount))).RunId;

    private static Task SetNextAttemptAsync(string cs, Guid run, string nextAttemptSql)
        => ExecAsync(cs, $"UPDATE provider_tasks SET next_attempt_at = {nextAttemptSql} WHERE run_id = UUID_TO_BIN(@run);",
            ("@run", run.ToString()));

    private static async Task<List<TaskRow>> TaskRowsAsync(string cs, Guid run)
        => (await RowsAsync(cs, """
                SELECT BIN_TO_UUID(id), BIN_TO_UUID(check_id), state, lease_owner, lease_until, lease_version, attempt_count
                FROM provider_tasks WHERE run_id = UUID_TO_BIN(@run) ORDER BY id;
                """, ("@run", run.ToString())))
            .Select(r => new TaskRow(Guid.Parse((string)r[0]!), Guid.Parse((string)r[1]!), (string)r[2]!, (string?)r[3],
                r[4] is DateTime until ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)) : null,
                Convert.ToInt32(r[5], CultureInfo.InvariantCulture), Convert.ToInt32(r[6], CultureInfo.InvariantCulture)))
            .ToList();

    private static async Task<(Guid Tenant, Guid Site, Guid Prompt)> SeedAsync(string cs)
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var prompt = Guid.NewGuid();
        var version = Guid.NewGuid();
        await ExecAsync(cs, """
            INSERT INTO tenants (id,name,status,created_at,updated_at)
              VALUES (UUID_TO_BIN(@tenant),'provider-task-lease-test','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),@host,'Seed','active',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id,tenant_id,time_zone,created_at,updated_at)
              VALUES (UUID_TO_BIN(@site),UUID_TO_BIN(@tenant),'Asia/Shanghai',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO prompts (id,site_id,content,locale,enabled,created_at,updated_at)
              VALUES (UUID_TO_BIN(@prompt),UUID_TO_BIN(@site),@content,'zh-CN',TRUE,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO prompt_versions (id,site_id,prompt_id,version,content,locale,branded_status,branded_source,created_at)
              VALUES (UUID_TO_BIN(@version),UUID_TO_BIN(@site),UUID_TO_BIN(@prompt),1,@content,'zh-CN','unbranded','system',UTC_TIMESTAMP(6));
            UPDATE prompts SET current_version_id=UUID_TO_BIN(@version) WHERE id=UUID_TO_BIN(@prompt);
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@host", $"provider-task-lease-{site:N}.test"),
            ("@content", PromptText), ("@prompt", prompt.ToString()), ("@version", version.ToString()));
        return (tenant, site, prompt);
    }

    // Removes everything SeedAsync and CreateRunAsync wrote for this tenant, children first.
    private static Task CleanupAsync(string cs, Guid tenant, Guid site) => ExecAsync(cs, """
        DELETE t FROM provider_tasks t JOIN visibility_runs r ON r.id = t.run_id WHERE r.tenant_id = UUID_TO_BIN(@tenant);
        DELETE FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);
        DELETE e FROM run_engines e JOIN visibility_runs r ON r.id = e.run_id WHERE r.tenant_id = UUID_TO_BIN(@tenant);
        DELETE FROM outbox_events WHERE tenant_id = UUID_TO_BIN(@tenant);
        DELETE FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant);
        UPDATE prompts SET current_version_id = NULL WHERE site_id = UUID_TO_BIN(@site);
        DELETE FROM prompt_versions WHERE site_id = UUID_TO_BIN(@site);
        DELETE FROM prompts WHERE site_id = UUID_TO_BIN(@site);
        DELETE FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);
        DELETE FROM sites WHERE id = UUID_TO_BIN(@site);
        DELETE FROM tenants WHERE id = UUID_TO_BIN(@tenant);
        """, ("@tenant", tenant.ToString()), ("@site", site.ToString()));

    private static async Task ExecAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<object?[]>> RowsAsync(string cs, string sql, params (string Name, object? Value)[] args)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
}
