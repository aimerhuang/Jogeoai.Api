using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Providers.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Jogeoai.Tests;

[CollectionDefinition("PublicRanking SQL", DisableParallelization = true)]
public sealed class PublicRankingSqlCollection;

/// <summary>需要已迁移至 076 的公开榜单隔离库（库名 jogeoai_public_ranking_*_test）；没设连接变量时跳过。</summary>
public sealed class PublicRankingMySqlFactAttribute : FactAttribute
{
    public PublicRankingMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PublicRankingSqlFixture.ConnectionVariable)))
            Skip = "需要已迁移至 076 的公开榜单测试库 JOGEOAI_PUBLIC_RANKING_TEST_CONNECTION。";
    }
}

/// <summary>
/// 每个用例自己的一张测试榜单（slug 为 test-xxxx，采集用品牌行用迁移 076 的种子），以及固定在某个周二凌晨（北京时间）的时钟。
/// 创建时暂停库里其他启用的榜单、放弃其他采集中的期，用例之间不互相影响，也不依赖执行顺序。
/// </summary>
internal sealed class PublicRankingSqlFixture
{
    public const string ConnectionVariable = "JOGEOAI_PUBLIC_RANKING_TEST_CONNECTION";
    public static readonly Guid SeedSite = Guid.Parse("e01a0760-0000-4000-8000-000000000077");

    // 2027-01-05 03:00 北京时间（周二）：已过本周（2027-01-04 那一周）周一 02:00 的采集时刻。
    public static readonly DateTimeOffset DefaultNow = new(2027, 1, 4, 19, 0, 0, TimeSpan.Zero);
    public static readonly DateOnly Week = new(2027, 1, 4);

    private PublicRankingSqlFixture(string cs, Guid rankingId, string token)
    {
        Cs = cs;
        Db = new MySqlDatabase(cs);
        RankingId = rankingId;
        Token = token;
    }

    public string Cs { get; }
    public MySqlDatabase Db { get; }
    public Guid RankingId { get; }
    public string Token { get; }
    public FixedClock Clock { get; } = new(DefaultNow);
    public AdminActor Actor { get; } = TestAudit.Actor(Guid.NewGuid());

    public PublicRankingOptions Options { get; } = new()
    {
        MinEligiblePerPlatform = 1, MinEligibleTotal = 1, ContactEmail = "appeal@example.com",
    };

    public PublicRankingAdminStore Store(PublicRankingOptions? options = null)
        => new(Db, TestAudit.Writer, Microsoft.Extensions.Options.Options.Create(options ?? Options), Clock);

    public PublicRankingCollector Collector(PublicRankingOptions? options = null)
        => new(Db, new CloroVisibilityStore(Db), Microsoft.Extensions.Options.Options.Create(options ?? Options), null, Clock);

    /// <summary>建采集前先执行 <paramref name="before"/>（可以抛异常、可以并发做别的事）的采集器。</summary>
    public PublicRankingCollector Collector(Func<CreateCloroVisibilityRunCommand, Task> before)
        => new(Db, new RunsProbe(new CloroVisibilityStore(Db), before), Microsoft.Extensions.Options.Options.Create(Options), null, Clock);

    /// <summary>直接写入 <paramref name="count"/> 个启用的问题（不经后台接口，用来越过数量上限或写入超长文本）。</summary>
    public async Task InsertQuestionsAsync(int count, Func<int, string> content)
    {
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        for (var i = 0; i < count; i++)
        {
            var prompt = await ManagementStore.CreatePublicRankingPromptAsync(connection, transaction, PublicRankingDefinition.TenantId, SeedSite,
                content(i), default);
            await using var command = new MySqlCommand("""
                INSERT INTO public_ranking_questions (id, ranking_id, prompt_id, category, is_example, status, row_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), UUID_TO_BIN(@prompt), '批量', FALSE, 'active', 1, @at, @at);
                """, connection, transaction);
            command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("@ranking", RankingId.ToString());
            command.Parameters.AddWithValue("@prompt", prompt.ToString());
            command.Parameters.AddWithValue("@at", Clock.Now.UtcDateTime.AddTicks(i * 10L));
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        Tick();
    }

    public static string ConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable(ConnectionVariable)!;
        var name = new MySqlConnectionStringBuilder(cs).Database;
        Assert.StartsWith("jogeoai_public_ranking_", name);
        Assert.Contains("_test", name);
        return TestCollectionChannels.WithApiOpen(cs);
    }

    public static async Task<PublicRankingSqlFixture> CreateAsync()
    {
        var cs = ConnectionString();
        var token = Guid.NewGuid().ToString("N")[..10];
        var fixture = new PublicRankingSqlFixture(cs, Guid.NewGuid(), token);
        // 上一个用例中断时可能留下改名的表（见缺表用例）：改回来。
        if (await fixture.ScalarAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'public_ranking_editions_hidden';") > 0
            && await fixture.ScalarAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'public_ranking_editions';") == 0)
            await fixture.ExecAsync("RENAME TABLE public_ranking_editions_hidden TO public_ranking_editions;");
        await fixture.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE status = 'active';");
        await fixture.ExecAsync("UPDATE public_ranking_editions SET status = 'discarded' WHERE status = 'collecting';");
        await fixture.ExecAsync("""
            INSERT INTO public_rankings (id, slug, name, industry, summary, site_id, platforms_json, status, row_version, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @slug, '测试榜单', '测试', '', UUID_TO_BIN(@site),
                JSON_ARRAY('doubao_api', 'deepseek_api', 'packy_qwen', 'packy_yuanbao', 'packy_glm', 'packy_kimi'), 'draft', 1,
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@id", fixture.RankingId.ToString()), ("@slug", "test-" + token), ("@site", SeedSite.ToString()));
        return fixture;
    }

    // ---- 配置 ----

    public async Task<PublicRankingConfiguration> ConfigAsync() => (await Store().GetAsync(RankingId))!;

    public async Task<Guid> AddBrandAsync(string name, params string[] aliases)
    {
        var config = await Store().CreateBrandAsync(RankingId, new(name, aliases), (await ConfigAsync()).Ranking.RowVersion, Actor);
        Tick();
        return config.Brands.Single(b => b.DisplayName == name).Id;
    }

    public async Task<Guid> AddQuestionAsync(string text, string category = "综合", bool example = false)
    {
        var content = $"{text}（{Token}）";
        var config = await Store().CreateQuestionAsync(RankingId, new(content, category, example), (await ConfigAsync()).Ranking.RowVersion, Actor);
        Tick();
        return config.Questions.Single(q => q.Content == content).Id;
    }

    // 时钟是固定的：每次新增后前进 1 秒，让按创建时间排序的品牌与问题保持录入顺序（实际运行时两次录入不会落在同一微秒）。
    private void Tick() => Clock.Now = Clock.Now.AddSeconds(1);

    public async Task ActivateAsync()
        => await Store().SetStatusAsync(RankingId, PublicRankingStatuses.Active, (await ConfigAsync()).Ranking.RowVersion, Actor);

    /// <summary>两个品牌（小米、华为）、两个问题，启用。</summary>
    public async Task<(Guid Xiaomi, Guid Huawei)> StandardSetupAsync()
    {
        var xiaomi = await AddBrandAsync("小米");
        var huawei = await AddBrandAsync("华为");
        await AddQuestionAsync("哪款手机拍照好", "拍照", example: true);
        await AddQuestionAsync("哪款手机续航好", "续航");
        await ActivateAsync();
        return (xiaomi, huawei);
    }

    public async Task<List<PublicRankingEdition>> EditionsAsync()
    {
        var store = Store();
        var list = await store.ListEditionsAsync(RankingId);
        var result = new List<PublicRankingEdition>();
        foreach (var item in list) result.Add((await store.GetEditionAsync(item.Id))!);
        return result;
    }

    public async Task<PublicRankingEdition> SingleEditionAsync() => Assert.Single(await EditionsAsync());

    /// <summary>为这一期的每条检测写入回答：<paramref name="answer"/> 按 Provider 与问题文本返回正文；返回空值时记为失败。</summary>
    public async Task AnswerAsync(Guid runId, Func<string, string, string?> answer)
    {
        var checks = await RowsAsync("""
            SELECT BIN_TO_UUID(id), provider, prompt_snapshot FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run);
            """, ("@run", runId.ToString()));
        foreach (var check in checks)
        {
            var text = answer(check[1], check[2]);
            if (text is null)
                await ExecAsync("""
                    UPDATE visibility_checks SET status = 'failed', error_code = 'PROVIDER_ERROR', updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@id);
                    """, ("@id", check[0]));
            else
                await ExecAsync("""
                    UPDATE visibility_checks SET status = 'succeeded', answer = @answer, answer_present = @present,
                        captured_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@id);
                    """, ("@answer", text), ("@present", text.Trim().Length > 0), ("@id", check[0]));
        }
    }

    public Task<long> AuditCountAsync(string action, Guid targetId)
        => ScalarAsync("""
            SELECT COUNT(*) FROM admin_audit_events WHERE action = @action AND target_type = 'public_ranking' AND target_id = @target;
            """, ("@action", action), ("@target", targetId.ToString("D")));

    public Task<long> RunCountAsync()
        => ScalarAsync("""
            SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key LIKE @key;
            """, ("@tenant", PublicRankingDefinition.TenantId.ToString()), ("@key", $"public-ranking:{RankingId:D}:%"));

    // ---- SQL ----

    public async Task ExecAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public async Task<List<string[]>> RowsAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(Cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string[]>();
        while (await reader.ReadAsync())
        {
            var row = new string[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";
            rows.Add(row);
        }
        return rows;
    }

    public static async Task<CollectorStoreException> ThrowsAsync(string code, int status, Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (exception.Code, exception.StatusCode));
        return exception;
    }
}

/// <summary>真实的采集轮次存储，建采集前先执行一段测试代码（模拟某一期出错，或在建采集期间并发放弃）。</summary>
internal sealed class RunsProbe(ICloroVisibilityStore inner, Func<CreateCloroVisibilityRunCommand, Task> before) : ICloroVisibilityStore
{
    public async Task<VisibilityRunCreated> CreateRunAsync(CreateCloroVisibilityRunCommand command, CancellationToken ct = default)
    {
        await before(command);
        return await inner.CreateRunAsync(command, ct);
    }
    public Task<Guid?> GetExistingRunByKeyAsync(CreateCloroVisibilityRunCommand expected, CancellationToken ct = default) => inner.GetExistingRunByKeyAsync(expected, ct);
    public Task<VisibilityRunSummary?> GetRunAsync(Guid tenantId, Guid runId, CancellationToken ct = default) => inner.GetRunAsync(tenantId, runId, ct);
    public Task<string?> GetRunProviderAsync(Guid tenantId, Guid runId, CancellationToken ct = default) => inner.GetRunProviderAsync(tenantId, runId, ct);
    public Task<CursorPage<CloroVisibilityCheckView>> GetChecksAsync(Guid tenantId, Guid runId, string? cursor, int limit, string? engine, string? status, CancellationToken ct = default) => inner.GetChecksAsync(tenantId, runId, cursor, limit, engine, status, ct);
    public Task<CloroVisibilityCheckView?> GetCheckAsync(Guid tenantId, Guid checkId, CancellationToken ct = default) => inner.GetCheckAsync(tenantId, checkId, ct);
    public Task<IReadOnlyList<CloroTaskLease>> LeaseTasksAsync(string workerId, int limit = 1, int leaseSeconds = 90, string provider = "cloro", CancellationToken ct = default) => throw new NotSupportedException();
    public Task MarkSubmittingAsync(CloroTaskLease task, string workerId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RecordSubmissionAsync(CloroTaskLease task, string workerId, CloroSubmittedTask submitted, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RecordPollAsync(CloroTaskLease task, string workerId, CloroTaskStatusSnapshot snapshot, TimeSpan delay, CancellationToken ct = default) => throw new NotSupportedException();
    public Task CompleteTaskAsync(CloroTaskLease task, string workerId, CloroAnswerSnapshot answer, int durationMs, CancellationToken ct = default) => throw new NotSupportedException();
    public Task CompleteSynchronousTaskAsync(CloroTaskLease task, string workerId, CloroAnswerSnapshot answer, long durationMs, string externalId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task FailTaskAsync(CloroTaskLease task, string workerId, string errorCode, bool retryable, TimeSpan? retryAfter = null, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DeferTaskAsync(CloroTaskLease task, string workerId, string errorCode, DateTimeOffset nextAttemptAt, bool creditsExhausted, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> ResetForResubmissionAsync(CloroTaskLease task, string workerId, int maxResubmits, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> RecoverExpiredTasksAsync(string provider = "cloro", CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> RecoverTimedOutTasksAsync(Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>可调的固定时钟。</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
