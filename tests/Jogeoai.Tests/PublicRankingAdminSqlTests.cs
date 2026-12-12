using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using static Jogeoai.Tests.PublicRankingSqlFixture;

namespace Jogeoai.Tests;

/// <summary>公开榜单后台存储：配置写入、状态流转、版本与词冲突、审计、未迁移，在隔离库上执行。</summary>
[Collection("PublicRanking SQL")]
public sealed class PublicRankingAdminSqlTests
{
    [PublicRankingMySqlFact]
    public async Task EveryConfigurationWriteLeavesExactlyOneAuditRowAndNoOpWritesLeaveNone()
    {
        var f = await CreateAsync();
        var store = f.Store();
        var xiaomi = await f.AddBrandAsync("小米", "Redmi", "红米");
        await f.AddBrandAsync("华为");
        var question = await f.AddQuestionAsync("哪款手机拍照好", "拍照");
        Assert.Equal(2, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandCreate, f.RankingId));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionCreate, f.RankingId));

        var config = await f.ConfigAsync();
        Assert.Equal(["Redmi", "红米"], config.Brands.Single(b => b.Id == xiaomi).Aliases);
        Assert.Equal(1 + 3, config.Ranking.RowVersion);
        var prompt = Assert.Single(await f.RowsAsync("""
            SELECT BIN_TO_UUID(s.tenant_id), p.enabled, p.archived_at IS NULL FROM prompts p JOIN sites s ON s.id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, ("@prompt", config.Questions.Single().PromptId.ToString())));
        Assert.Equal(PublicRankingDefinition.TenantId.ToString(), prompt[0]);
        Assert.Equal(["True", "1"], prompt[1..]);

        await f.ActivateAsync();
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingStatusSet, f.RankingId));
        config = await f.ConfigAsync();
        Assert.Equal(PublicRankingStatuses.Active, config.Ranking.Status);
        Assert.NotNull(config.NextCollectAt);
        // 已经是目标状态：不写、不留痕，版本不变。
        var same = await store.SetStatusAsync(f.RankingId, PublicRankingStatuses.Active, config.Ranking.RowVersion, f.Actor);
        Assert.Equal(config.Ranking.RowVersion, same.Ranking.RowVersion);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingStatusSet, f.RankingId));

        var brand = config.Brands.Single(b => b.Id == xiaomi);
        await store.UpdateBrandAsync(f.RankingId, xiaomi, new(Aliases: ["Redmi", "红米"]), brand.RowVersion, f.Actor);
        await store.UpdateBrandAsync(f.RankingId, xiaomi, new(" 小米 "), brand.RowVersion, f.Actor);
        Assert.Equal(0, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandUpdate, f.RankingId));
        await store.UpdateBrandAsync(f.RankingId, xiaomi, new(Aliases: ["红米"]), brand.RowVersion, f.Actor);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandUpdate, f.RankingId));
        var row = Assert.Single(await f.RowsAsync("""
            SELECT CAST(before_json AS CHAR), CAST(after_json AS CHAR), BIN_TO_UUID(actor_user_id), tenant_id IS NULL
            FROM admin_audit_events WHERE action = @action AND target_id = @target;
            """, ("@action", AdminAuditActions.PublicRankingBrandUpdate), ("@target", f.RankingId.ToString("D"))));
        Assert.Contains("Redmi", row[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Redmi", row[1], StringComparison.Ordinal);
        Assert.Equal((f.Actor.UserId.ToString(), "1"), (row[2], row[3]));

        config = await f.ConfigAsync();
        await store.SetExclusionsAsync(f.RankingId, ["王者荣耀", "小米粥"], config.Ranking.RowVersion, f.Actor);
        config = await f.ConfigAsync();
        await store.SetExclusionsAsync(f.RankingId, ["王者荣耀", " 小米粥 "], config.Ranking.RowVersion, f.Actor);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingExclusionsSet, f.RankingId));
        Assert.Equal(["王者荣耀", "小米粥"], (await f.ConfigAsync()).Exclusions);

        var q = (await f.ConfigAsync()).Questions.Single(x => x.Id == question);
        await store.UpdateQuestionAsync(f.RankingId, question, new(Category: "拍照"), q.RowVersion, f.Actor);
        Assert.Equal(0, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionUpdate, f.RankingId));
        await store.UpdateQuestionAsync(f.RankingId, question, new($"拍照最好的手机（{f.Token}）", "影像", true), q.RowVersion, f.Actor);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionUpdate, f.RankingId));
        var updated = (await f.ConfigAsync()).Questions.Single(x => x.Id == question);
        Assert.Equal(($"拍照最好的手机（{f.Token}）", "影像", true), (updated.Content, updated.Category, updated.IsExample));
        Assert.NotEqual(q.PromptId, updated.PromptId);
        // 旧提问停用并归档，不改写内容。
        Assert.Equal(["False", "0", q.Content], Assert.Single(await f.RowsAsync(
            "SELECT enabled, archived_at IS NULL, content FROM prompts WHERE id = UUID_TO_BIN(@id);", ("@id", q.PromptId.ToString()))));
    }

    [PublicRankingMySqlFact]
    public async Task RejectedWritesKeepTheirCodesAndLeaveNoAuditRow()
    {
        var f = await CreateAsync();
        var store = f.Store();
        var xiaomi = await f.AddBrandAsync("小米", "红米");
        var config = await f.ConfigAsync();
        var version = config.Ranking.RowVersion;

        // 未就绪：没有问题、只有 1 个品牌。
        await ThrowsAsync(PublicRankingErrorCodes.NotReady, 409, () => store.SetStatusAsync(f.RankingId, "active", version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400, () => store.SetStatusAsync(f.RankingId, "draft", version, f.Actor));
        // 版本冲突。
        await ThrowsAsync(PublicRankingErrorCodes.VersionConflict, 409, () => store.SetStatusAsync(f.RankingId, "paused", version - 1, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.VersionConflict, 409, () => store.CreateBrandAsync(f.RankingId, new("华为", null), version + 1, f.Actor));
        var brandVersion = config.Brands.Single().RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.VersionConflict, 409,
            () => store.UpdateBrandAsync(f.RankingId, xiaomi, new("小米手机"), brandVersion + 1, f.Actor));
        // 词冲突：别名重复（大小写、全角半角视为同一个词）、与排除词相同。
        await ThrowsAsync(PublicRankingErrorCodes.TermConflict, 409, () => store.CreateBrandAsync(f.RankingId, new("Redmi 手机", ["红米"]), version, f.Actor));
        await store.UpdateBrandAsync(f.RankingId, xiaomi, new(Aliases: ["红米", "Redmi"]), brandVersion, f.Actor);
        version = (await f.ConfigAsync()).Ranking.RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.TermConflict, 409, () => store.CreateBrandAsync(f.RankingId, new("ＲＥＤＭＩ", null), version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.TermConflict, 409, () => store.SetExclusionsAsync(f.RankingId, ["redmi"], version, f.Actor));
        await store.SetExclusionsAsync(f.RankingId, ["王者荣耀"], version, f.Actor);
        config = await f.ConfigAsync();
        await ThrowsAsync(PublicRankingErrorCodes.TermConflict, 409,
            () => store.UpdateBrandAsync(f.RankingId, xiaomi, new(Aliases: ["王者荣耀"]), config.Brands.Single().RowVersion, f.Actor));
        // 被移出品牌的词仍被占用。
        await store.UpdateBrandAsync(f.RankingId, xiaomi, new(Status: "removed"), config.Brands.Single().RowVersion, f.Actor);
        version = (await f.ConfigAsync()).Ranking.RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.TermConflict, 409, () => store.CreateBrandAsync(f.RankingId, new("红米", null), version, f.Actor));
        // 输入不合规。
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400, () => store.CreateBrandAsync(f.RankingId, new(" ", null), version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400,
            () => store.CreateBrandAsync(f.RankingId, new("一加", Enumerable.Range(0, 21).Select(i => $"别名{i}").ToArray()), version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400,
            () => store.CreateQuestionAsync(f.RankingId, new("第一行\n第二行", "综合"), version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidInput, 400,
            () => store.SetExclusionsAsync(f.RankingId, Enumerable.Range(0, 101).Select(i => $"词{i}").ToArray(), version, f.Actor));
        // 示例问题最多 6 个。
        for (var i = 0; i < 6; i++) await f.AddQuestionAsync($"示例问题{i}", "综合", example: true);
        version = (await f.ConfigAsync()).Ranking.RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.ExampleLimit, 400,
            () => store.CreateQuestionAsync(f.RankingId, new($"第七个示例（{f.Token}）", "综合", true), version, f.Actor));
        var plain = await f.AddQuestionAsync("普通问题", "综合");
        var plainVersion = (await f.ConfigAsync()).Questions.Single(q => q.Id == plain).RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.ExampleLimit, 400,
            () => store.UpdateQuestionAsync(f.RankingId, plain, new(IsExample: true), plainVersion, f.Actor));
        // 停用一个示例后可以再标记。
        var example = (await f.ConfigAsync()).Questions.First(q => q.IsExample);
        await store.UpdateQuestionAsync(f.RankingId, example.Id, new(Status: "disabled"), example.RowVersion, f.Actor);
        await store.UpdateQuestionAsync(f.RankingId, plain, new(IsExample: true), plainVersion, f.Actor);
        // 恢复那个示例时又超了。
        await ThrowsAsync(PublicRankingErrorCodes.ExampleLimit, 400,
            () => store.UpdateQuestionAsync(f.RankingId, example.Id, new(Status: "active"), example.RowVersion + 1, f.Actor));
        // 同样的问题文本（与未归档的提问重复，含已停用问题的提问）：409，不再是 400。
        version = (await f.ConfigAsync()).Ranking.RowVersion;
        await ThrowsAsync(PublicRankingErrorCodes.QuestionDuplicate, 409,
            () => store.CreateQuestionAsync(f.RankingId, new($"普通问题（{f.Token}）", "综合"), version, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.QuestionDuplicate, 409,
            () => store.CreateQuestionAsync(f.RankingId, new(example.Content, "综合"), version, f.Actor));
        // 不存在的对象。
        await ThrowsAsync("RESOURCE_NOT_FOUND", 404, () => store.SetStatusAsync(Guid.NewGuid(), "paused", 1, f.Actor));
        await ThrowsAsync("RESOURCE_NOT_FOUND", 404, () => store.UpdateBrandAsync(f.RankingId, Guid.NewGuid(), new("x"), 1, f.Actor));
        await ThrowsAsync("RESOURCE_NOT_FOUND", 404, () => store.UpdateQuestionAsync(f.RankingId, Guid.NewGuid(), new(Category: "x"), 1, f.Actor));

        // 成功的写入各自一条：新增品牌 1、改品牌 2（改别名、移出）、排除词 1、新增问题 7、改问题 2；失败的都没有留痕。
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandCreate, f.RankingId));
        Assert.Equal(2, await f.AuditCountAsync(AdminAuditActions.PublicRankingBrandUpdate, f.RankingId));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingExclusionsSet, f.RankingId));
        Assert.Equal(7, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionCreate, f.RankingId));
        Assert.Equal(2, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionUpdate, f.RankingId));
        Assert.Equal(0, await f.AuditCountAsync(AdminAuditActions.PublicRankingStatusSet, f.RankingId));
        Assert.Single((await f.ConfigAsync()).Brands);
    }

    [PublicRankingMySqlFact]
    public async Task EditionTransitionsFollowTheAllowedStatesAndEachWritesOneAuditRow()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        var store = f.Store();

        // 采集中：不能发布、下线、放弃、重新计算、重新采集。
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.PublishAsync(edition.Id, edition.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.DiscardAsync(edition.Id, edition.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.RecomputeAsync(edition.Id, edition.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.RecollectAsync(edition.Id, edition.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.WithdrawAsync(edition.Id, edition.RowVersion, "原因", f.Actor));

        await f.AnswerAsync(edition.RunId!.Value, (_, _) => "小米和华为。");
        await f.Collector().ComputeDueAsync();
        var ready = await f.SingleEditionAsync();
        Assert.Equal(PublicRankingEditionStatuses.Ready, ready.Status);
        await ThrowsAsync(PublicRankingErrorCodes.VersionConflict, 409, () => store.PublishAsync(ready.Id, ready.RowVersion - 1, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.WithdrawAsync(ready.Id, ready.RowVersion, "原因", f.Actor));

        var published = await store.PublishAsync(ready.Id, ready.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Published, published.Status);
        Assert.NotNull(published.PublishedAt);
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.PublishAsync(published.Id, published.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.DiscardAsync(published.Id, published.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.RecollectAsync(published.Id, published.RowVersion, f.Actor));
        await ThrowsAsync("INVALID_REASON", 400, () => store.WithdrawAsync(published.Id, published.RowVersion, "  ", f.Actor));

        var withdrawn = await store.WithdrawAsync(published.Id, published.RowVersion, "品牌方申诉，核对中", f.Actor);
        Assert.Equal((PublicRankingEditionStatuses.Withdrawn, f.Actor.UserId, "品牌方申诉，核对中"),
            (withdrawn.Status, withdrawn.WithdrawnBy!.Value, withdrawn.WithdrawReason));
        Assert.Equal("品牌方申诉，核对中", Assert.Single(await f.RowsAsync(
            "SELECT reason FROM admin_audit_events WHERE action = @action AND target_id = @target;",
            ("@action", AdminAuditActions.PublicRankingEditionWithdraw), ("@target", ready.Id.ToString("D"))))[0]);
        // 下线后可以重新发布，也可以重新计算（回到 ready）。
        var recomputed = await store.RecomputeAsync(withdrawn.Id, withdrawn.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Ready, recomputed.Status);
        var discarded = await store.DiscardAsync(recomputed.Id, recomputed.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Discarded, discarded.Status);
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.DiscardAsync(discarded.Id, discarded.RowVersion, f.Actor));
        var recollected = await store.RecollectAsync(discarded.Id, discarded.RowVersion, f.Actor);
        Assert.Equal((PublicRankingEditionStatuses.Collecting, 2), (recollected.Status, recollected.CollectAttempt));
        Assert.Null(recollected.RunId);
        Assert.Null(recollected.Result);

        foreach (var action in new[]
                 {
                     AdminAuditActions.PublicRankingEditionPublish, AdminAuditActions.PublicRankingEditionWithdraw,
                     AdminAuditActions.PublicRankingEditionRecompute, AdminAuditActions.PublicRankingEditionDiscard,
                     AdminAuditActions.PublicRankingEditionRecollect,
                 })
            Assert.Equal(1, await f.AuditCountAsync(action, ready.Id));
        await f.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id = UUID_TO_BIN(@id);", ("@id", f.RankingId.ToString()));
    }

    [PublicRankingMySqlFact]
    public async Task AnEditionCannotBePublishedWithAnInsufficientSampleOrWithoutAContactEmail()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var edition = await f.SingleEditionAsync();
        await f.AnswerAsync(edition.RunId!.Value, (_, _) => "小米。");
        await f.Collector().ComputeDueAsync();

        var strict = new PublicRankingOptions { MinEligiblePerPlatform = 30, MinEligibleTotal = 150, ContactEmail = "appeal@example.com" };
        var insufficient = await f.Store(strict).RecomputeAsync(edition.Id, (await f.SingleEditionAsync()).RowVersion, f.Actor);
        Assert.True(insufficient.Result!.Scopes[0].Insufficient);
        Assert.True(insufficient.Quality!.AllInsufficient);
        Assert.Equal(6, insufficient.Quality.InsufficientPlatforms.Count);
        await ThrowsAsync(PublicRankingErrorCodes.SampleInsufficient, 409, () => f.Store(strict).PublishAsync(edition.Id, insufficient.RowVersion, f.Actor));

        var noEmail = new PublicRankingOptions { MinEligiblePerPlatform = 1, MinEligibleTotal = 1, ContactEmail = " " };
        var sufficient = await f.Store(noEmail).RecomputeAsync(edition.Id, insufficient.RowVersion, f.Actor);
        Assert.False(sufficient.Result!.Scopes[0].Insufficient);
        await ThrowsAsync(PublicRankingErrorCodes.ContactMissing, 409, () => f.Store(noEmail).PublishAsync(edition.Id, sufficient.RowVersion, f.Actor));

        Assert.Equal(0, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionPublish, edition.Id));
        Assert.Equal(PublicRankingEditionStatuses.Ready, (await f.SingleEditionAsync()).Status);
        Assert.Equal(PublicRankingEditionStatuses.Published,
            (await f.Store().PublishAsync(edition.Id, sufficient.RowVersion, f.Actor)).Status);
    }

    [PublicRankingMySqlFact]
    public async Task ReadsListTheRankingAndItsEditions()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        await f.Collector().StartDueAsync();
        var list = await f.Store().ListAsync();
        var item = Assert.Single(list, r => r.Id == f.RankingId);
        Assert.Equal((2, 2, (DateOnly?)Week, PublicRankingEditionStatuses.Collecting), (item.ActiveBrandCount, item.ActiveQuestionCount,
            item.LatestWeekStart, item.LatestStatus));
        // 本周已经有这一期：下一次是下周一 02:00（北京时间）。
        Assert.Equal(new DateTimeOffset(2027, 1, 10, 18, 0, 0, TimeSpan.Zero), item.NextCollectAt);
        Assert.Contains(list, r => r.Slug == "smartphone");
        var editions = await f.Store().ListEditionsAsync(f.RankingId);
        Assert.Equal(((int?)12, (long?)null), (Assert.Single(editions).PlannedChecks, editions[0].EligibleAnswers));
        await ThrowsAsync("RESOURCE_NOT_FOUND", 404, () => f.Store().ListEditionsAsync(Guid.NewGuid()));
        Assert.Null(await f.Store().GetAsync(Guid.NewGuid()));
        Assert.Null(await f.Store().GetEditionAsync(Guid.NewGuid()));
        await f.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id = UUID_TO_BIN(@id);", ("@id", f.RankingId.ToString()));
    }

    [PublicRankingMySqlFact]
    public async Task ActiveQuestionsAreCappedAt200OnCreateAndOnRestore()
    {
        var f = await CreateAsync();
        var store = f.Store();
        var parked = await f.AddQuestionAsync("先停用的问题");
        var first = (await f.ConfigAsync()).Questions.Single();
        await store.UpdateQuestionAsync(f.RankingId, parked, new(Status: PublicRankingQuestionStatuses.Disabled), first.RowVersion, f.Actor);
        await f.InsertQuestionsAsync(PublicRankingAdminLimits.MaxActiveQuestions, i => $"批量问题 {i}（{f.Token}）");
        var config = await f.ConfigAsync();
        Assert.Equal(200, config.Questions.Count(q => q.Status == PublicRankingQuestionStatuses.Active));

        // 新增第 201 个、恢复停用的问题：409，不写库、不留审计、版本不变。
        var extra = $"第 201 个问题（{f.Token}）";
        await ThrowsAsync(PublicRankingErrorCodes.QuestionLimit, 409,
            () => store.CreateQuestionAsync(f.RankingId, new(extra, "综合"), config.Ranking.RowVersion, f.Actor));
        var stopped = config.Questions.Single(q => q.Id == parked);
        await ThrowsAsync(PublicRankingErrorCodes.QuestionLimit, 409,
            () => store.UpdateQuestionAsync(f.RankingId, parked, new(Status: PublicRankingQuestionStatuses.Active), stopped.RowVersion, f.Actor));
        await ThrowsAsync(PublicRankingErrorCodes.QuestionLimit, 409,
            () => store.UpdateQuestionAsync(f.RankingId, parked, new($"改过再恢复（{f.Token}）", Status: PublicRankingQuestionStatuses.Active),
                stopped.RowVersion, f.Actor));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionCreate, f.RankingId));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionUpdate, f.RankingId));
        var after = await f.ConfigAsync();
        Assert.Equal((201, config.Ranking.RowVersion), (after.Questions.Count, after.Ranking.RowVersion));
        Assert.Equal((PublicRankingQuestionStatuses.Disabled, stopped.RowVersion, stopped.PromptId),
            (after.Questions.Single(q => q.Id == parked).Status, after.Questions.Single(q => q.Id == parked).RowVersion,
                after.Questions.Single(q => q.Id == parked).PromptId));
        Assert.Equal(0, await f.ScalarAsync("SELECT COUNT(*) FROM prompts WHERE content = @content;", ("@content", extra)));
        // 停用一个、其余不变时可以恢复（上限含 200）；已经启用的问题照常修改。
        var one = after.Questions.First(q => q.Status == PublicRankingQuestionStatuses.Active);
        await store.UpdateQuestionAsync(f.RankingId, one.Id, new(Status: PublicRankingQuestionStatuses.Disabled), one.RowVersion, f.Actor);
        var restored = await store.UpdateQuestionAsync(f.RankingId, parked, new(Status: PublicRankingQuestionStatuses.Active), stopped.RowVersion, f.Actor);
        Assert.Equal(200, restored.Questions.Count(q => q.Status == PublicRankingQuestionStatuses.Active));
        var active = restored.Questions.Last(q => q.Status == PublicRankingQuestionStatuses.Active);
        await store.UpdateQuestionAsync(f.RankingId, active.Id, new(Category: "改分类"), active.RowVersion, f.Actor);
        Assert.Equal(4, await f.AuditCountAsync(AdminAuditActions.PublicRankingQuestionUpdate, f.RankingId));
    }

    [PublicRankingMySqlFact]
    public async Task ACollectingEditionWithoutARunCanBeDiscardedButOneWithARunCannot()
    {
        var f = await CreateAsync();
        await f.StandardSetupAsync();
        var store = f.Store();
        // 建采集一直抛出非业务异常：这一期卡在「采集中、没有轮次」。
        Assert.Equal(0, await f.Collector(_ => throw new TimeoutException("模拟的瞬时错误")).StartDueAsync());
        var stuck = await f.SingleEditionAsync();
        Assert.Equal((PublicRankingEditionStatuses.Collecting, (Guid?)null), (stuck.Status, stuck.RunId));

        var discarded = await store.DiscardAsync(stuck.Id, stuck.RowVersion, f.Actor);
        Assert.Equal(PublicRankingEditionStatuses.Discarded, discarded.Status);
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionDiscard, stuck.Id));
        // 放弃之后：Worker 与按期发起都不再建轮次，也不会把这一期改回别的状态。
        Assert.Equal(0, await f.Collector().StartDueAsync());
        Assert.Equal(PublicRankingEditionStatuses.Discarded, (await f.Collector().StartCollectionAsync(stuck.Id))!.Status);
        Assert.Equal(0, await f.RunCountAsync());

        // 并发：建采集正在建轮次时放弃。放弃要等建采集写回 run_id 才拿到这一期的行锁，此时版本已变，409；这一期保留轮次。
        var recollected = await store.RecollectAsync(discarded.Id, discarded.RowVersion, f.Actor);
        Task<PublicRankingEdition>? racing = null;
        var started = await f.Collector(_ =>
        {
            racing = f.Store().DiscardAsync(recollected.Id, recollected.RowVersion, f.Actor);
            return Task.Delay(300);
        }).StartCollectionAsync(recollected.Id);
        Assert.NotNull(started!.RunId);
        var raced = await Assert.ThrowsAsync<CollectorStoreException>(() => racing!);
        Assert.Equal((PublicRankingErrorCodes.VersionConflict, 409), (raced.Code, raced.StatusCode));
        var collecting = await f.SingleEditionAsync();
        Assert.Equal((PublicRankingEditionStatuses.Collecting, started.RunId), (collecting.Status, collecting.RunId));

        // 已有轮次的采集中的期：用当前版本放弃也是 409 INVALID_STATE（那一轮已预留积分）。
        await ThrowsAsync(PublicRankingErrorCodes.InvalidState, 409, () => store.DiscardAsync(collecting.Id, collecting.RowVersion, f.Actor));
        Assert.Equal(1, await f.AuditCountAsync(AdminAuditActions.PublicRankingEditionDiscard, stuck.Id));
        Assert.Equal(1, await f.RunCountAsync());
        await f.ExecAsync("UPDATE public_rankings SET status = 'paused' WHERE id = UUID_TO_BIN(@id);", ("@id", f.RankingId.ToString()));
    }

    [PublicRankingMySqlFact]
    public async Task TheQuestionSnapshotConstraintAllowsOneMegabyte()
    {
        var f = await CreateAsync();
        var clause = Assert.Single(await f.RowsAsync("""
            SELECT check_clause FROM information_schema.check_constraints
            WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_public_ranking_editions_questions_size';
            """))[0];
        Assert.Contains(PublicRankingAdminLimits.MaxQuestionSnapshotBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), clause,
            StringComparison.Ordinal);
        Assert.DoesNotContain("262144", clause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedStartStillComputesInTheSamePassAndThenReportsTheFailure()
    {
        var collector = new PassCollector { StartFailure = new InvalidOperationException("模拟") };
        var worker = new PublicRankingWorker(NullLogger<PublicRankingWorker>.Instance, collector);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunPassAsync());
        Assert.Equal((1, 1), (collector.StartCalls, collector.ComputeCalls));

        // 两步都失败：先记建采集的错误，再抛出计算的异常。
        collector.ComputeFailure = new TimeoutException("模拟");
        await Assert.ThrowsAsync<TimeoutException>(() => worker.RunPassAsync());
        Assert.Equal((2, 2), (collector.StartCalls, collector.ComputeCalls));

        // 未迁移仍按原语义停用本任务（建采集或计算任一步报出都一样）。
        collector.StartFailure = new CollectorStoreException(PublicRankingErrorCodes.SchemaNotMigrated, "未迁移", 503);
        Assert.False(await worker.RunPassAsync());
        Assert.Equal((3, 2), (collector.StartCalls, collector.ComputeCalls));
        collector.StartFailure = null;
        collector.ComputeFailure = new CollectorStoreException(PublicRankingErrorCodes.SchemaNotMigrated, "未迁移", 503);
        Assert.False(await worker.RunPassAsync());

        // 取消照常向上抛，不执行计算。
        collector.ComputeFailure = null;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        collector.StartFailure = new OperationCanceledException(cancelled.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => worker.RunPassAsync(cancelled.Token));
        Assert.Equal(3, collector.ComputeCalls);

        collector.StartFailure = null;
        Assert.True(await worker.RunPassAsync());
    }

    private sealed class PassCollector : IPublicRankingCollector
    {
        public Exception? StartFailure { get; set; }
        public Exception? ComputeFailure { get; set; }
        public int StartCalls { get; private set; }
        public int ComputeCalls { get; private set; }

        public Task<int> StartDueAsync(CancellationToken cancellationToken = default)
        {
            StartCalls++;
            return StartFailure is { } failure ? Task.FromException<int>(failure) : Task.FromResult(0);
        }

        public Task<int> ComputeDueAsync(CancellationToken cancellationToken = default)
        {
            ComputeCalls++;
            return ComputeFailure is { } failure ? Task.FromException<int>(failure) : Task.FromResult(0);
        }

        public Task<PublicRankingEdition?> StartCollectionAsync(Guid editionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ComputeAsync(Guid editionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PublicRankingMentionPage> GetMentionsAsync(Guid editionId, Guid brandId, int offset, int limit,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [PublicRankingMySqlFact]
    public async Task MissingTablesReturn503AndStopTheWorker()
    {
        var f = await CreateAsync();
        await f.ExecAsync("RENAME TABLE public_ranking_editions TO public_ranking_editions_hidden;");
        try
        {
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Store().ListAsync());
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Store().GetEditionAsync(Guid.NewGuid()));
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Store().GetAsync(f.RankingId));
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Store().PublishAsync(Guid.NewGuid(), 1, f.Actor));
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Collector().StartDueAsync());
            await ThrowsAsync(PublicRankingErrorCodes.SchemaNotMigrated, 503, () => f.Collector().ComputeDueAsync());
            var worker = new PublicRankingWorker(NullLogger<PublicRankingWorker>.Instance, f.Collector());
            Assert.False(await worker.RunPassAsync());
        }
        finally
        {
            await f.ExecAsync("RENAME TABLE public_ranking_editions_hidden TO public_ranking_editions;");
        }
        Assert.True(await new PublicRankingWorker(NullLogger<PublicRankingWorker>.Instance, f.Collector()).RunPassAsync());
    }
}
