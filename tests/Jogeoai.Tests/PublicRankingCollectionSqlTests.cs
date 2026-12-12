using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.PublicRankingSqlFixture;

namespace Jogeoai.Tests;

/// <summary>公开榜单的建期、建采集与计算（design.md 4.1、4.2），在隔离库上执行。</summary>
[Collection("PublicRanking SQL")]
public sealed class PublicRankingCollectionSqlTests
{
    [PublicRankingMySqlFact]
    public async Task TwoConcurrentStartsInTheSameWeekCreateOneEditionAndOneRun()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await Task.WhenAll(f.Collector().StartDueAsync(), f.Collector().StartDueAsync());
        await Task.WhenAll(f.Collector().StartDueAsync(), f.Collector().StartDueAsync());

        var edition = await f.SingleEditionAsync();
        Assert.Equal((Week, PublicRankingEditionStatuses.Collecting, 1), (edition.WeekStart, edition.Status, edition.CollectAttempt));
        Assert.NotNull(edition.RunId);
        Assert.Equal(12, edition.PlannedChecks);
        Assert.Equal(1, await f.RunCountAsync());
        var run = Assert.Single(await f.RowsAsync("""
            SELECT idempotency_key, total_checks, requested_by FROM visibility_runs WHERE id = UUID_TO_BIN(@run);
            """, ("@run", edition.RunId!.Value.ToString())));
        Assert.Equal(PublicRankingCollector.IdempotencyKey(f.RankingId, Week, 1), run[0]);
        Assert.Equal(("12", PublicRankingCollector.RequestedBy), (run[1], run[2]));
        // 本周之前（采集时刻之前）不建期。
        var early = await CreateAsync();
        await early.StandardSetupAsync();
        early.Clock.Now = new DateTimeOffset(2027, 1, 3, 17, 59, 0, TimeSpan.Zero); // 周一 01:59 北京时间
        await early.Collector().StartDueAsync();
        Assert.Empty(await early.EditionsAsync());
        await early.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id = UUID_TO_BIN(@id);", ("@id", early.RankingId.ToString()));
    }

    [PublicRankingMySqlFact]
    public async Task ReplayingTheIdempotencyKeyNeverCreatesASecondRun()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var first = await f.SingleEditionAsync();

        // 模拟写回 run_id 之前中断：同一个请求重放取回同一轮。
        await f.ExecAsync("UPDATE public_ranking_editions SET run_id = NULL WHERE id = UUID_TO_BIN(@id);", ("@id", first.Id.ToString()));
        Assert.Equal(1, await f.Collector().StartDueAsync());
        Assert.Equal(first.RunId, (await f.SingleEditionAsync()).RunId);

        // 中断期间问题集变了：同一个键的请求不同（409 RUN_IDEMPOTENCY_CONFLICT），按（榜单租户，幂等键）取回已有轮次。
        await f.AddQuestionAsync("哪款手机性价比高", "价格");
        await f.ExecAsync("UPDATE public_ranking_editions SET run_id = NULL WHERE id = UUID_TO_BIN(@id);", ("@id", first.Id.ToString()));
        var again = await f.Collector().StartCollectionAsync(first.Id);
        Assert.Equal(first.RunId, again!.RunId);
        Assert.Equal(12, again.PlannedChecks);
        Assert.Equal(1, await f.RunCountAsync());
    }

    [PublicRankingMySqlFact]
    public async Task ACollectionThatCannotBeCreatedMarksTheEditionFailedAndCanBeRetried()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        // 采集用品牌行不存在：CreateRunAsync 返回 404，没有建出任何轮次。
        await f.ExecAsync("UPDATE public_rankings SET site_id = UUID_TO_BIN(@site) WHERE id = UUID_TO_BIN(@id);",
            ("@site", Guid.NewGuid().ToString()), ("@id", f.RankingId.ToString()));
        Assert.Equal(0, await f.Collector().StartDueAsync());
        var failed = await f.SingleEditionAsync();
        Assert.Equal((PublicRankingEditionStatuses.Failed, "RESOURCE_NOT_FOUND"), (failed.Status, failed.FailureCode));
        Assert.False(string.IsNullOrWhiteSpace(failed.FailureMessage));
        Assert.Null(failed.RunId);
        Assert.Equal(0, await f.RunCountAsync());
        // 失败的期不阻止下一轮建期判断（本周已有这一期，所以不会再建）。
        await f.Collector().StartDueAsync();
        Assert.Single(await f.EditionsAsync());

        // 修好之后重新采集：采集次数加 1，新的幂等键建出一轮。
        await f.ExecAsync("UPDATE public_rankings SET site_id = UUID_TO_BIN(@site) WHERE id = UUID_TO_BIN(@id);",
            ("@site", SeedSite.ToString()), ("@id", f.RankingId.ToString()));
        var reset = await f.Store().RecollectAsync(failed.Id, failed.RowVersion, f.Actor);
        Assert.Equal((PublicRankingEditionStatuses.Collecting, 2, (string?)null), (reset.Status, reset.CollectAttempt, reset.FailureCode));
        var started = await f.Collector().StartCollectionAsync(failed.Id);
        Assert.NotNull(started!.RunId);
        Assert.Equal(PublicRankingCollector.IdempotencyKey(f.RankingId, Week, 2), Assert.Single(await f.RowsAsync(
            "SELECT idempotency_key FROM visibility_runs WHERE id = UUID_TO_BIN(@run);", ("@run", started.RunId!.Value.ToString())))[0]);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionRecollect, failed.Id));
    }

    [PublicRankingMySqlFact]
    public async Task APlatformTrimmedBySwitchesIsReportedAndTheRestIsComputed()
    {
        var f = await CreateAsync();
        var (xiaomi, huawei) = await f.StandardSetupAsync();
        var previous = await f.RowsAsync("SELECT enabled FROM model_visibility WHERE engine = 'kimi';");
        await f.ExecAsync("""
            INSERT INTO model_visibility (engine, enabled, updated_by, updated_at) VALUES ('kimi', FALSE, NULL, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE enabled = FALSE;
            """);
        try
        {
            await f.Collector().StartDueAsync();
        }
        finally
        {
            if (previous.Count == 0) await f.ExecAsync("DELETE FROM model_visibility WHERE engine = 'kimi';");
            else await f.ExecAsync("UPDATE model_visibility SET enabled = @enabled WHERE engine = 'kimi';", ("@enabled", previous[0][0] is "1" or "True"));
        }
        var edition = await f.SingleEditionAsync();
        Assert.Equal(10, edition.PlannedChecks);
        Assert.Equal(["kimi"], edition.Quality!.MissingPlatforms);
        Assert.Equal(0, await f.ScalarAsync("SELECT COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) AND provider = 'packy_kimi';",
            ("@run", edition.RunId!.Value.ToString())));

        await f.AnswerAsync(edition.RunId!.Value, (_, _) => "推荐华为和小米。");
        Assert.Equal(1, await f.Collector().ComputeDueAsync());
        var ready = await f.SingleEditionAsync();
        Assert.Equal(PublicRankingEditionStatuses.Ready, ready.Status);
        var result = ready.Result!;
        Assert.Equal(7, result.Scopes.Count);
        var all = result.Scopes[0];
        Assert.Equal(((string?)null, 10L, false), (all.Platform, all.EligibleAnswers, all.Insufficient));
        Assert.Equal([huawei, xiaomi], all.Rows.Select(r => r.BrandId));
        Assert.Equal([1, 2], all.Rows.Select(r => r.Rank));
        var kimi = result.Scopes.Single(s => s.Platform == "kimi");
        Assert.Equal((0L, true), (kimi.EligibleAnswers, kimi.Insufficient));
        Assert.Equal(["kimi"], ready.Quality!.MissingPlatforms);
        Assert.Equal(["kimi"], ready.Quality.InsufficientPlatforms);
        Assert.False(ready.Quality.AllInsufficient);
        Assert.Equal((10, 0), (ready.Quality.PlannedChecks, ready.Quality.FailedChecks));
        Assert.Equal((PublicRankingDefinition.CalcVersion, MentionMatcher.Version, Week, 2),
            (result.CalcVersion, result.MentionVersion, result.WeekStart, result.QuestionCount));
        Assert.Equal(["拍照", "续航"], result.Categories.Select(c => c.Name));
        Assert.Single(result.Examples);
    }

    [PublicRankingMySqlFact]
    public async Task ComputeWaitsForAllChecksOrTheDeadlineAndCountsFailures()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        // 只回答豆包：其余仍在采集中，没到等待上限时不计算。
        await f.ExecAsync("""
            UPDATE visibility_checks SET status = 'succeeded', answer = '小米很好', answer_present = TRUE, captured_at = UTC_TIMESTAMP(6)
            WHERE run_id = UUID_TO_BIN(@run) AND provider = 'doubao_api';
            UPDATE visibility_checks SET status = 'failed', error_code = 'PROVIDER_BUSY'
            WHERE run_id = UUID_TO_BIN(@run) AND provider = 'deepseek_api';
            """, ("@run", edition.RunId!.Value.ToString()));
        Assert.Equal(0, await f.Collector().ComputeDueAsync());
        Assert.Equal(PublicRankingEditionStatuses.Collecting, (await f.SingleEditionAsync()).Status);

        // 超过 MaxCollectHours：用已有的回答计算。
        f.Clock.Now = edition.CollectStartedAt!.Value.AddHours(f.Options.MaxCollectHours);
        Assert.Equal(1, await f.Collector().ComputeDueAsync());
        var ready = await f.SingleEditionAsync();
        Assert.Equal((2L, 10), (ready.Result!.Scopes[0].EligibleAnswers, ready.Quality!.FailedChecks));
        Assert.Contains(ready.Quality.Errors, e => e is { Code: "PROVIDER_BUSY", Count: 2 });
        Assert.Contains(ready.Quality.Errors, e => e is { Code: "NOT_FINISHED", Count: 8 });
        Assert.Empty(ready.Quality.MissingPlatforms);
    }

    [PublicRankingMySqlFact]
    public async Task ChangingAnAliasAndRecomputingChangesTheNumbersAndSnippetsUseFrozenTerms()
    {
        var f = await CreateAsync();
        var (xiaomi, huawei) = await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        await f.AnswerAsync(edition.RunId!.Value, (provider, question) =>
            question.Contains("拍照", StringComparison.Ordinal) ? "红米拍照不错，华为也可以。" : "华为续航最好。");
        await f.Collector().ComputeDueAsync();
        var before = await f.SingleEditionAsync();
        Assert.Equal(0, before.Result!.Scopes[0].Rows.Single(r => r.BrandId == xiaomi).Mentions);
        Assert.Equal(12, before.Result.Scopes[0].Rows.Single(r => r.BrandId == huawei).Mentions);

        var config = await f.ConfigAsync();
        var brand = config.Brands.Single(b => b.Id == xiaomi);
        await f.Store().UpdateBrandAsync(f.RankingId, xiaomi, new(Aliases: ["红米"]), brand.RowVersion, f.Actor);
        // 改别名后还没重新计算：命中片段按结果快照里冻结的词，小米仍然没有命中。
        Assert.Equal(0, (await f.Collector().GetMentionsAsync(before.Id, xiaomi, 0, 10)).Total);

        var after = await f.Store().RecomputeAsync(before.Id, before.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Ready, after.Status);
        var xiaomiRow = after.Result!.Scopes[0].Rows.Single(r => r.BrandId == xiaomi);
        // 华为 12 次排第 1；小米 6 次排第 2，每条提到它的回答里它都最先出现（单条名次都是 1）。
        Assert.Equal((6L, 2), (xiaomiRow.Mentions, xiaomiRow.Rank));
        Assert.Equal(new PublicRankingAverage(6, 6), xiaomiRow.AverageRank);
        Assert.Equal(["小米", "红米"], after.Result.Brands.Single(b => b.Id == xiaomi).Terms);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionRecompute, before.Id));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandUpdate, f.RankingId));

        var page = await f.Collector().GetMentionsAsync(after.Id, xiaomi, 0, 4);
        Assert.Equal((6, 4), (page.Total, page.Items.Count));
        Assert.All(page.Items, item =>
        {
            Assert.Equal("红米", item.MatchedText);
            Assert.Equal(0, item.OffsetStart);
            Assert.Contains("拍照", item.Question, StringComparison.Ordinal);
            Assert.Equal("红米拍照不错，华为也可以。", item.Snippet);
        });
        Assert.Equal("doubao", page.Items[0].Platform);
        Assert.Equal(2, (await f.Collector().GetMentionsAsync(after.Id, xiaomi, 4, 4)).Items.Count);
        await ThrowsAsync("RESOURCE_NOT_FOUND", 404, () => f.Collector().GetMentionsAsync(after.Id, Guid.NewGuid(), 0, 10));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400, () => f.Collector().GetMentionsAsync(after.Id, xiaomi, 0, 101));
    }

    [PublicRankingMySqlFact]
    public async Task APublishedEditionIsNeverRecomputedAndConfigurationChangesLeaveItUntouched()
    {
        var f = await CreateAsync();
        var (xiaomi, huawei) = await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        await f.AnswerAsync(edition.RunId!.Value, (_, _) => "小米和华为都不错。");
        await f.Collector().ComputeDueAsync();
        var ready = await f.SingleEditionAsync();
        var published = await f.Store().PublishAsync(ready.Id, ready.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Published, published.Status);
        Assert.Equal(f.Actor.UserId, published.PublishedBy);
        var json = await StoredResultAsync(f, published.Id);

        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => f.Store().RecomputeAsync(published.Id, published.RowVersion, f.Actor));
        Assert.False(await f.Collector().ComputeAsync(published.Id));
        Assert.Equal(0, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionRecompute, published.Id));

        // 名单与问题改动：改名、加别名、移出品牌、新增品牌、改问题文本与分类、停用问题、替换排除词。
        var config = await f.ConfigAsync();
        await f.Store().UpdateBrandAsync(f.RankingId, xiaomi, new("小米集团", ["MI"]), config.Brands.Single(b => b.Id == xiaomi).RowVersion, f.Actor);
        await f.Store().UpdateBrandAsync(f.RankingId, huawei, new(Status: PublicRankingBrandStatuses.Removed),
            config.Brands.Single(b => b.Id == huawei).RowVersion, f.Actor);
        await f.AddBrandAsync("荣耀");
        config = await f.ConfigAsync();
        var question = config.Questions[0];
        await f.Store().UpdateQuestionAsync(f.RankingId, question.Id, new($"拍照最强的手机（{f.Token}）", "影像"), question.RowVersion, f.Actor);
        question = (await f.ConfigAsync()).Questions[1];
        await f.Store().UpdateQuestionAsync(f.RankingId, question.Id, new(Status: PublicRankingQuestionStatuses.Disabled), question.RowVersion, f.Actor);
        await f.Store().SetExclusionsAsync(f.RankingId, ["小米之家"], (await f.ConfigAsync()).Ranking.RowVersion, f.Actor);
        Assert.False(await f.Collector().ComputeAsync(published.Id));
        await f.Collector().ComputeDueAsync();

        var still = (await f.Store().GetEditionAsync(published.Id))!;
        Assert.Equal((PublicRankingEditionStatuses.Published, published.RowVersion), (still.Status, still.RowVersion));
        Assert.Equal(json, await StoredResultAsync(f, published.Id));
        Assert.Equal(["小米", "华为"], still.Result!.Brands.Select(b => b.DisplayName));
    }

    [PublicRankingMySqlFact]
    public async Task RecomputingAfterQuestionEditsKeepsTheCategoriesAndExamplesFrozenAtCollection()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        // 建采集成功时冻结了两个问题：文本、分类、示例标记。
        var frozen = Assert.Single(await f.RowsAsync("""
            SELECT JSON_LENGTH(questions_json), JSON_UNQUOTE(JSON_EXTRACT(questions_json, '$[0].category')),
                   JSON_EXTRACT(questions_json, '$[0].isExample')
            FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);
            """, ("@id", edition.Id.ToString())));
        Assert.Equal(["2", "拍照", "true"], frozen);
        await f.AnswerAsync(edition.RunId!.Value, (_, _) => "小米和华为都不错。");
        await f.Collector().ComputeDueAsync();
        var ready = await f.SingleEditionAsync();
        var originalExample = $"哪款手机拍照好（{f.Token}）";
        Assert.Equal([originalExample], ready.Result!.Examples);

        // 采集之后：改第一个问题的文本与分类并取消示例；把第二个问题改分类并标为示例。
        var config = await f.ConfigAsync();
        await f.Store().UpdateQuestionAsync(f.RankingId, config.Questions[0].Id,
            new($"改过的拍照问题（{f.Token}）", "影像", IsExample: false), config.Questions[0].RowVersion, f.Actor);
        await f.Store().UpdateQuestionAsync(f.RankingId, config.Questions[1].Id, new(Category: "电池", IsExample: true),
            config.Questions[1].RowVersion, f.Actor);

        var after = await f.Store().RecomputeAsync(ready.Id, ready.RowVersion, f.Actor);
        Assert.Equal([new PublicRankingCategoryCount("拍照", 1), new PublicRankingCategoryCount("续航", 1)], after.Result!.Categories);
        Assert.Equal([originalExample], after.Result.Examples);
        Assert.Equal(2, after.Result.QuestionCount);

        // 旧数据没有快照时退回读当前问题集：改过文本的旧提问归入「其他」，分类与示例按当前的问题。
        await f.ExecAsync("UPDATE public_ranking_editions SET questions_json = NULL WHERE id = UUID_TO_BIN(@id);", ("@id", ready.Id.ToString()));
        var legacy = await f.Store().RecomputeAsync(after.Id, after.RowVersion, f.Actor);
        Assert.Equal([new PublicRankingCategoryCount("电池", 1), new PublicRankingCategoryCount("其他", 1)], legacy.Result!.Categories);
        Assert.Equal([$"哪款手机续航好（{f.Token}）"], legacy.Result.Examples);

        // 重新采集清掉快照，新一轮按当时的问题重新冻结。
        var recollecting = await f.Store().RecollectAsync(legacy.Id, legacy.RowVersion, f.Actor);
        Assert.Equal(0, await f.ScalarAsync("SELECT COUNT(questions_json) FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);",
            ("@id", recollecting.Id.ToString())));
        await f.Collector().StartCollectionAsync(recollecting.Id);
        Assert.Equal(["影像", "电池"], (await f.RowsAsync("""
            SELECT JSON_UNQUOTE(JSON_EXTRACT(questions_json, '$[0].category')), JSON_UNQUOTE(JSON_EXTRACT(questions_json, '$[1].category'))
            FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);
            """, ("@id", recollecting.Id.ToString())))[0]);
    }

    [PublicRankingMySqlFact]
    public async Task AnswersOfACustomerTenantNeverAffectTheRankingNumbers()
    {
        var f = await CreateAsync();
        var (xiaomi, huawei) = await f.StandardSetupAsync();
        // 一个客户租户：品牌、提问和一轮已经成功的回答，回答里全是上榜品牌名。
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        await f.ExecAsync("""
            INSERT INTO tenants (id, name, status, created_at, updated_at) VALUES (UUID_TO_BIN(@tenant), @name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO sites (id, tenant_id, host, display_name, report_title, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), NULL, '客户品牌', '客户品牌', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id, tenant_id, default_country, default_locale, time_zone, subject_config_version, created_at, updated_at)
            VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), 'CN', 'zh-CN', 'Asia/Shanghai', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", "客户-" + f.Token));
        Guid prompt;
        await using (var connection = new MySqlConnection(f.Cs))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            prompt = await ManagementStore.CreatePublicRankingPromptAsync(connection, transaction, tenant, site, "哪款手机拍照好", default);
            await transaction.CommitAsync();
        }
        var customerRun = await new CloroVisibilityStore(f.Db).CreateRunAsync(new(tenant, site, [prompt],
            PublicRankingDefinition.Platforms.Select(p => new CloroVisibilityTarget(p.Provider, p.Engine)).ToArray(), "customer-" + f.Token));
        await f.AnswerAsync(customerRun.RunId, (_, _) => "小米小米小米，华为华为。");

        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        await f.AnswerAsync(edition.RunId!.Value, (provider, _) => provider == "doubao_api" ? "华为最好。" : "都不推荐。");
        await f.Collector().ComputeDueAsync();
        var result = (await f.SingleEditionAsync()).Result!;
        var all = result.Scopes[0];
        Assert.Equal(12, all.EligibleAnswers);
        Assert.Equal((2L, 0L), (all.Rows.Single(r => r.BrandId == huawei).Mentions, all.Rows.Single(r => r.BrandId == xiaomi).Mentions));
        Assert.Equal(2, result.QuestionCount);
        Assert.Equal(6, await f.ScalarAsync("SELECT COUNT(*) FROM visibility_checks WHERE run_id = UUID_TO_BIN(@run) AND status = 'succeeded';",
            ("@run", customerRun.RunId.ToString())));
    }

    [PublicRankingMySqlFact]
    public async Task AFailingEditionIsIsolatedAndTheOthersAreStartedAndComputed()
    {
        var a = await CreateAsync();
        await a.StandardSetupAsync();
        var b = await CreateAsync(); // 会暂停 a：下面再启用回来，两张榜单同时启用。
        await b.StandardSetupAsync();
        await a.ExecAsync("UPDATE public_rankings SET status = 'active' WHERE id = UUID_TO_BIN(@id);", ("@id", a.RankingId.ToString()));
        try
        {
            // 建采集：a 的这一期抛出非业务异常（如数据库瞬时错误），只记日志；b 照常建出轮次。
            var aKey = $"public-ranking:{a.RankingId:D}:";
            var flaky = b.Collector(command => command.IdempotencyKey.StartsWith(aKey, StringComparison.Ordinal)
                ? throw new InvalidOperationException("模拟的瞬时错误")
                : Task.CompletedTask);
            Assert.Equal(1, await flaky.StartDueAsync());
            var failing = await a.SingleEditionAsync();
            Assert.Equal((PublicRankingEditionStatuses.Collecting, (Guid?)null), (failing.Status, failing.RunId));
            Assert.Equal(0, await a.RunCountAsync());
            var healthy = await b.SingleEditionAsync();
            Assert.NotNull(healthy.RunId);

            // 下一轮恢复正常：a 这一期补建轮次。
            Assert.Equal(1, await b.Collector().StartDueAsync());
            failing = await a.SingleEditionAsync();
            Assert.NotNull(failing.RunId);
            Assert.Equal(1, await a.RunCountAsync());

            // 计算：a 的问题快照损坏（计算时读不出来），b 照常算出结果；a 保持采集中，下一轮再试。
            await a.AnswerAsync(failing.RunId!.Value, (_, _) => "小米和华为。");
            await b.AnswerAsync(healthy.RunId!.Value, (_, _) => "小米和华为。");
            await a.ExecAsync("UPDATE public_ranking_editions SET questions_json = JSON_OBJECT('broken', TRUE) WHERE id = UUID_TO_BIN(@id);",
                ("@id", failing.Id.ToString()));
            Assert.Equal(1, await b.Collector().ComputeDueAsync());
            Assert.Equal(PublicRankingEditionStatuses.Ready, (await b.SingleEditionAsync()).Status);
            Assert.Equal(PublicRankingEditionStatuses.Collecting, (await a.SingleEditionAsync()).Status);
        }
        finally
        {
            await a.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id IN (UUID_TO_BIN(@a), UUID_TO_BIN(@b));",
                ("@a", a.RankingId.ToString()), ("@b", b.RankingId.ToString()));
        }
    }

    [PublicRankingMySqlFact]
    public async Task AQuestionSnapshotOverOneMegabyteFailsTheEditionBeforeAnyRunIsCreated()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        // 40 个各约 1 万字的问题（只能绕过后台接口写入）：快照按 JSON_STORAGE_SIZE 约 1.2MB。
        await f.InsertQuestionsAsync(40, i => $"{i}-{f.Token}-" + new string('长', 9_970));
        Assert.Equal(0, await f.Collector().StartDueAsync());

        var edition = await f.SingleEditionAsync();
        Assert.Equal((PublicRankingEditionStatuses.Failed, PublicRankingErrorCodes.QuestionLimit, (Guid?)null),
            (edition.Status, edition.FailureCode, edition.RunId));
        Assert.Contains("问题集过大", edition.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(0, await f.RunCountAsync());
        Assert.Equal(0, await f.ScalarAsync("SELECT COUNT(questions_json) FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);",
            ("@id", edition.Id.ToString())));
        await f.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id = UUID_TO_BIN(@id);", ("@id", f.RankingId.ToString()));
    }

    private static async Task<string> StoredResultAsync(PublicRankingSqlFixture f, Guid editionId)
        => Assert.Single(await f.RowsAsync("SELECT CAST(result_json AS CHAR) FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);",
            ("@id", editionId.ToString())))[0];
}
