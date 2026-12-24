using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 迁移 094（国内平台旧配置转换）、它的回滚与只读的发布前清单（Trellis 12-23-domestic-channel-unify，PRD D7、第 7 / 8 节，AC8、AC9、AC12）。
/// 隔离库须已执行 001–093，且没有别的品牌配置：转换作用于整个库，所以库里已有目标、计划或团队单元格时用例直接失败，不改动任何内容。
/// 用例以测试连接的账号执行全部脚本；连接用应用账号时，同时证明不需要 root。结束时恢复开关、入口、主备设置，删除状态与确认记录。
/// </summary>
[Collection(AppChannelSqlCollection.Name)]
public sealed partial class PlatformConversionSqlTests
{
    // ---- D7: which platforms are enabled, how often ----

    [AppChannelMySqlFact]
    public Task OnlyOpenChannelsDecideAndDeepThinkingIsDropped() => PreparedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        var prompt = await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await PlanAsync(cs, tenant, site, Main);
        // An open channel decides alone: the closed ones neither enable nor raise the frequency. Deep thinking was 15 credits.
        await TargetAsync(cs, tenant, site, "app", "doubao", frequency: "weekly", anchor: "2026-06-24", mode: "deep");
        await TargetAsync(cs, tenant, site, "api", "doubao");
        await TargetAsync(cs, tenant, site, "web", "doubao");
        // Switched off by the customer, enabled only where the customer cannot see it: stays off.
        await TargetAsync(cs, tenant, site, "app", "deepseek", enabled: false);
        await TargetAsync(cs, tenant, site, "api", "deepseek");
        // Closed channels only: enabled once confirmed, or kept off.
        await TargetAsync(cs, tenant, site, "api", "qwen", frequency: "every_three_days", anchor: "2026-06-22");
        await TargetAsync(cs, tenant, site, "web", "qwen", anchor: null);
        await TargetAsync(cs, tenant, site, "web", "ernie");
        // Nothing enabled; and the old desktop web collector, which takes no part.
        await TargetAsync(cs, tenant, site, "app", "tencent_yuanbao", enabled: false, frequency: "weekly");
        await TargetAsync(cs, tenant, site, "old", "zhipu_qingyan");
        await TargetAsync(cs, tenant, site, "old", "doubao");
        await TargetAsync(cs, tenant, site, "cloro", "chatgpt");

        var items = (await PreviewAsync(cs)).ToDictionary(item => item["平台代码"]);
        Assert.Equal(["deepseek:4 停采", "doubao:5 无需确认", "ernie:1 恢复采集", "qwen:1 恢复采集", "tencent_yuanbao:5 无需确认"],
            items.Select(item => $"{item.Key}:{item.Value["分组"]}").Order(StringComparer.Ordinal));
        Assert.Equal(("App：启用，1周1次；官方接口：启用，1天1次（渠道已关闭）；网页端：启用，1天1次（渠道已关闭）", "启用，1周1次，由App采集", "1", "1", "15.0", "10.0", "监控中"),
            (string.Join('；', items["doubao"]["转换前"].Split('；').Order(StringComparer.Ordinal)), items["doubao"]["转换后"], items["doubao"]["转换前提问数"], items["doubao"]["转换后提问数"],
                items["doubao"]["转换前每周积分"], items["doubao"]["转换后每周积分"], items["doubao"]["监控状态"]));
        Assert.Equal(("0", "1", "0.0", "70.0", "未确认", "enable / keep_disabled"),
            (items["qwen"]["转换前提问数"], items["qwen"]["转换后提问数"], items["qwen"]["转换前每周积分"], items["qwen"]["转换后每周积分"], items["qwen"]["确认情况"], items["qwen"]["可选决定"]));
        Assert.Equal(("停用", "keep_disabled"), (items["deepseek"]["转换后"], items["deepseek"]["可选决定"]));
        Assert.Contains("暂无可用渠道", items["ernie"]["转换后"], StringComparison.Ordinal);

        await ConfirmAsync(cs, items["deepseek"], "enable"); // the only statement it prints is keep_disabled
        await ConfirmAsync(cs, items["qwen"], "enable");
        await ConfirmAsync(cs, items["ernie"], "keep_disabled");
        await RunFileAsync(cs, Migration);

        var today = ManagementStore.BrandLocalDate("Asia/Shanghai", DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(["deepseek:0:daily:-", "doubao:1:weekly:2026-06-24", "ernie:0:daily:-", $"qwen:1:daily:{today}", "tencent_yuanbao:0:weekly:-"], await PlatformsAsync(cs, site));
        // The old rows are kept, all off; the retired collector and the foreign platform are as they were.
        Assert.Equal(["cloro:chatgpt", "domestic_collector:doubao", "domestic_collector:zhipu_qingyan"], await EnabledAsync(cs, site));
        Assert.Equal("17|5|0", await RowAsync(cs, """
            SELECT COUNT(*), SUM(provider = 'domestic_platform'), SUM(provider = 'domestic_platform' AND (answer_mode IS NOT NULL OR device IS NOT NULL)) FROM site_targets WHERE site_id = UUID_TO_BIN(@site);
            """, ("@site", site.ToString())));
        // The rows are the ones the code itself would write.
        Assert.Equal(new[] { "deepseek", "doubao", "ernie", "qwen", "tencent_yuanbao" }.Select(engine => $"{engine}|platform|CN|zh-CN|{CollectionIdentity.PlatformTargetKey(engine)}"),
            await LinesAsync(cs, "SELECT CONCAT_WS('|', engine, capture_mode, country, locale, target_key) FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND provider = 'domestic_platform' ORDER BY engine;",
                ("@site", site.ToString())));
        // An enabled platform keeps its activation time, one that starts again gets a new one.
        Assert.Equal(["doubao:1", "qwen:0"], await LinesAsync(cs, """
            SELECT CONCAT(engine, ':', monitoring_enabled_at = '2026-06-21 01:02:03') FROM site_targets WHERE site_id = UUID_TO_BIN(@site) AND provider = 'domestic_platform' AND enabled ORDER BY engine;
            """, ("@site", site.ToString())));
        Assert.Equal("2", await RowAsync(cs, "SELECT target_config_version FROM site_brand_settings WHERE site_id = UUID_TO_BIN(@site);", ("@site", site.ToString())));
        Assert.Empty(await ScopeOfAsync(cs, prompt));
    });

    [AppChannelMySqlFact]
    public Task TheHighestFrequencyWinsAndTiesTakeThePrimaryChannelsAnchor() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: true, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        // doubao: App is the primary; the web channel's higher frequency decides, with its own anchor.
        await TargetAsync(cs, tenant, site, "app", "doubao", frequency: "weekly", anchor: "2026-06-01");
        await TargetAsync(cs, tenant, site, "web", "doubao", frequency: "every_three_days", anchor: "2026-06-02");
        await TargetAsync(cs, tenant, site, "api", "doubao", frequency: "weekly", anchor: "2026-06-03");
        // qwen: web is the primary; kimi likewise, but its web row is off. deepseek: only the official API, two answer modes.
        await TargetAsync(cs, tenant, site, "app", "qwen", frequency: "weekly", anchor: "2026-06-04");
        await TargetAsync(cs, tenant, site, "web", "qwen", frequency: "weekly", anchor: "2026-06-05");
        await TargetAsync(cs, tenant, site, "api", "qwen", frequency: "weekly", anchor: "2026-06-06");
        await TargetAsync(cs, tenant, site, "app", "kimi", frequency: "weekly", anchor: "2026-06-07");
        await TargetAsync(cs, tenant, site, "web", "kimi", enabled: false, anchor: "2026-06-08");
        await TargetAsync(cs, tenant, site, "api", "deepseek", frequency: "weekly", anchor: "2026-06-09");
        await TargetAsync(cs, tenant, site, "api", "deepseek", frequency: "every_three_days", anchor: "2026-06-10", mode: "deep");

        // Nothing starts, speeds up, widens or stops: no confirmation needed. Three channels cost three times, one platform once.
        var items = await PreviewAsync(cs);
        Assert.All(items, item => Assert.Equal("不需要", item["确认情况"]));
        Assert.Equal(("43.3", "23.3"), (items.Single(item => item["平台代码"] == "doubao")["转换前每周积分"], items.Single(item => item["平台代码"] == "doubao")["转换后每周积分"]));
        await RunFileAsync(cs, Migration);
        Assert.Equal(["deepseek:1:every_three_days:2026-06-10", "doubao:1:every_three_days:2026-06-02", "kimi:1:weekly:2026-06-07", "qwen:1:weekly:2026-06-05"], await PlatformsAsync(cs, site));
        Assert.Empty(await EnabledAsync(cs, site));
        // No system plan existed, so monitoring has not been started and none is made.
        Assert.Empty(await PlansAsync(cs, site));
    });

    // ---- Prompt scopes ----

    [AppChannelMySqlFact]
    public Task ScopesPointAtThePlatformAndNeverEndUpEmpty() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        await TargetAsync(cs, tenant, site, "app", "doubao", frequency: "weekly");
        await TargetAsync(cs, tenant, site, "web", "doubao", frequency: "daily");
        await TargetAsync(cs, tenant, site, "app", "deepseek");
        await TargetAsync(cs, tenant, site, "api", "deepseek", mode: "deep");
        await TargetAsync(cs, tenant, site, "app", "kimi");
        await TargetAsync(cs, tenant, site, "cloro", "chatgpt");
        await TargetAsync(cs, tenant, site, "old", "doubao");
        async Task<Guid> Prompt(int no, params string[] keys)
        {
            var id = await SeedPromptAsync(cs, site, $"第 {no} 条提问，哪个记账工具好用？", no);
            if (keys.Length > 0) await ScopeAsync(cs, tenant, site, id, keys);
            return id;
        }
        var all = await Prompt(1);
        // Every spelling of one platform becomes one key; the foreign key stays.
        var spelled = await Prompt(2, Key("app", "doubao"), Key("web", "doubao"), Key("api", "doubao"), Key("api", "doubao", "deep"), Key("api", "doubao", "fast"), Key("cloro", "chatgpt"));
        // App only: once a week today, daily after the merge.
        var slower = await Prompt(3, Key("app", "doubao"));
        // Pointed at the closed official API only: not collected today.
        var closed = await Prompt(4, Key("api", "deepseek", "deep"));
        // Nothing to map; and a prompt switched off, which is mapped but affects nothing now.
        var foreign = await Prompt(5, Key("cloro", "chatgpt"));
        var retired = await Prompt(6, Key("old", "doubao"));
        var off = await Prompt(7, Key("api", "kimi"));
        await ExecAsync(cs, "UPDATE prompts SET enabled = FALSE WHERE id = UUID_TO_BIN(@id);", ("@id", off.ToString()));

        var items = await PreviewAsync(cs);
        var doubao = items.Single(item => item["平台代码"] == "doubao");
        var deepseek = items.Single(item => item["平台代码"] == "deepseek");
        Assert.Equal(("2 频率提高", "频率提高", "3", "3"), (doubao["分组"], doubao["类别"], doubao["转换前提问数"], doubao["转换后提问数"]));
        Assert.Equal(("3 范围扩大", "范围扩大", "1", "2"), (deepseek["分组"], deepseek["类别"], deepseek["转换前提问数"], deepseek["转换后提问数"]));
        Assert.Equal("", items.Single(item => item["平台代码"] == "kimi")["类别"]);
        var unmapped = items.Single(item => item["对象"] == "提问范围");
        Assert.Equal(("1 个无法识别的平台键", "1", "不需要"), (unmapped["转换前"], unmapped["转换后提问数"], unmapped["确认情况"]));

        // Another prompt that is sped up changes what was confirmed; a prompt on every platform does not.
        await ConfirmAllAsync(cs);
        await Prompt(8);
        Assert.All((await PreviewAsync(cs)).Where(item => item.NeedsConfirmation), item => Assert.Equal("已确认：enable", item["确认情况"]));
        var late = await Prompt(9, Key("app", "doubao"));
        Assert.Equal("配置已变化，需重新确认", (await ItemAsync(cs, site, "doubao"))["确认情况"]);
        Assert.Contains("1 items are unconfirmed or changed", await RefusedAsync(cs), StringComparison.Ordinal);
        await ConfirmAllAsync(cs);
        await RunFileAsync(cs, Migration);

        Assert.Equal(Keys(Key("platform", "doubao"), Key("cloro", "chatgpt")), await ScopeOfAsync(cs, spelled));
        Assert.Equal(Keys(Key("platform", "doubao")), await ScopeOfAsync(cs, slower));
        Assert.Equal(Keys(Key("platform", "doubao")), await ScopeOfAsync(cs, late));
        Assert.Equal(Keys(Key("platform", "deepseek")), await ScopeOfAsync(cs, closed));
        Assert.Equal(Keys(Key("cloro", "chatgpt")), await ScopeOfAsync(cs, foreign));
        Assert.Equal(Keys(Key("old", "doubao")), await ScopeOfAsync(cs, retired));
        Assert.Equal(Keys(Key("platform", "kimi")), await ScopeOfAsync(cs, off));
        Assert.Empty(await ScopeOfAsync(cs, all));
        // No custom prompt lost its last platform.
        Assert.Equal("0", await RowAsync(cs, "SELECT COUNT(*) FROM prompts p WHERE p.target_scope = 'custom' AND NOT EXISTS (SELECT 1 FROM prompt_target_scopes x WHERE x.prompt_id = p.id);"));
        // The new version plans exactly these pairs.
        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        var selection = AppMonitoringPlan.Snapshot(await AutomaticMonitoringSelection.Prompts(c, null, tenant, site, default),
            await AppMonitoringPlan.TargetsAsync(c, null, tenant, site, default, CycleChannel.Platform));
        var pairs = MonitoringMatrix.Expand(selection.PromptIds, selection.Targets, selection.PromptTargets).Select(pair => (pair.PromptId, selection.Targets[pair.TargetIndex].Engine)).ToHashSet();
        Assert.Equal(5, pairs.Count(pair => pair.Engine == "doubao"));
        Assert.Equal(3, pairs.Count(pair => pair.Engine == "deepseek"));
        Assert.Contains((closed, "deepseek"), pairs);
    });

    // ---- Confirmation (AC9) ----

    [AppChannelMySqlFact]
    public Task NothingIsConvertedWithoutAMatchingConfirmation() => PreparedAsync(async (cs, seedTenant) =>
    {
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        await PlanAsync(cs, tenant, site, Main);
        await PlanAsync(cs, tenant, site, AppPlan);
        await TargetAsync(cs, tenant, site, "api", "doubao", frequency: "weekly");
        await TargetAsync(cs, tenant, site, "app", "deepseek", enabled: false);
        await TargetAsync(cs, tenant, site, "api", "deepseek");
        async Task Refused(string text)
        {
            var before = await DumpAsync(cs);
            Assert.Contains(text, await RefusedAsync(cs), StringComparison.Ordinal);
            Assert.Equal(before, await DumpAsync(cs));
        }

        // The list only reads.
        var dump = await DumpAsync(cs);
        var doubao = await ItemAsync(cs, site, "doubao");
        var deepseek = await ItemAsync(cs, site, "deepseek");
        Assert.Equal(dump, await DumpAsync(cs));
        await Refused("2 items");
        // The printed statement cannot be run by accident.
        await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(cs, doubao["确认语句"]));
        await ConfirmAsync(cs, doubao, "enable");
        await Refused("1 items");
        // Kept off by rule: confirming it as enabled does not count.
        await ExecAsync(cs, deepseek["确认语句"].Replace("'keep_disabled'", "'enable'", StringComparison.Ordinal));
        Assert.Equal("决定无效，只能填 keep_disabled", (await ItemAsync(cs, site, "deepseek"))["确认情况"]);
        await Refused("1 items");
        await ConfirmAsync(cs, deepseek, "keep_disabled");
        Assert.All(await PreviewAsync(cs), item => Assert.StartsWith("已确认", item["确认情况"], StringComparison.Ordinal));

        // A frequency, a switch or the platform's channels changed after the confirmation.
        foreach (var (change, undo) in new[]
        {
            ("UPDATE site_targets SET frequency = 'daily' WHERE engine = 'doubao';", "UPDATE site_targets SET frequency = 'weekly' WHERE engine = 'doubao';"),
            ("UPDATE collection_channel_switches SET enabled = TRUE WHERE channel = 'web';", "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';"),
            ("INSERT INTO platform_collection_routes VALUES ('doubao', 2, 'web', NULL, FALSE, NULL, UTC_TIMESTAMP(6));", "DELETE FROM platform_collection_routes WHERE version = 2;"),
        })
        {
            await ExecAsync(cs, change);
            await Refused("items are unconfirmed or changed");
            await ExecAsync(cs, undo);
        }
        // An account that stops, or one more prompt, is no change of the configuration.
        await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = 'login_required' WHERE platform_code = 'doubao';");
        await SeedPromptAsync(cs, site, "记账软件推荐", 2);
        // A failure after the first writes (a platform row that should not exist yet) takes all of them back.
        await ExecAsync(cs, "UPDATE site_targets SET target_key = @key WHERE provider = 'app_collector';", ("@key", Key("platform", "deepseek")));
        await ConfirmAsync(cs, await ItemAsync(cs, site, "deepseek"), "keep_disabled");
        await Refused("Duplicate entry");
        await ExecAsync(cs, "UPDATE site_targets SET target_key = @key WHERE provider = 'app_collector';", ("@key", Key("app", "deepseek")));
        await ConfirmAsync(cs, await ItemAsync(cs, site, "deepseek"), "keep_disabled");
        await RunFileAsync(cs, Migration);
        Assert.Equal(["deepseek:0:daily:-", "doubao:1:weekly:2026-06-20"], await PlatformsAsync(cs, site));
        Assert.True(await ConvertedAsync(cs));
    });

    [AppChannelMySqlFact]
    public Task APlatformThatStopsIsListedByTheSameAccountAndPromptRulesAsTheCode() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: true, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        await PlanAsync(cs, tenant, site, Main);
        foreach (var engine in new[] { "doubao", "qwen", "kimi" }) await TargetAsync(cs, tenant, site, "api", engine);
        string[] texts =
        [
            "哪个记账工具好用？", "  前后有空白　", "", "   ", new string('字', 200), new string('字', 201), string.Concat(Enumerable.Repeat("😀", 100)), string.Concat(Enumerable.Repeat("😀", 101)),
            "第一行\n第二行", "回车\r结尾", "结尾换行\n", "制表\t符", "行分隔\u2028符", "下一行\u0085符", "看 https://a.test 如何", "HTTP://A.TEST", "www.a.test 怎么样", "看www.a.test", "awww.a", "www. 是什么", "http 是什么", "零宽\u200b空格",
        ];
        for (var i = 0; i < texts.Length; i++) await SeedPromptAsync(cs, site, texts[i], i + 1);
        var eligible = texts.Count(text => AppPromptRules.Evaluate(text).Accepted);
        Assert.InRange(eligible, 5, texts.Length - 5);
        var item = await ItemAsync(cs, site, "doubao");
        Assert.Equal(($"{texts.Length}", $"{eligible}", ""), (item["转换前提问数"], item["转换后提问数"], item["类别"]));
        Assert.Contains($"{texts.Length - eligible} 条提问转换后不再采集", item["说明"], StringComparison.Ordinal);

        // The list and the resolver agree on every way an account, an entry, a pause or a switch takes a channel away.
        async Task Agree()
        {
            await using var c = new MySqlConnection(cs);
            await c.OpenAsync();
            var routes = (await PlatformRouteResolver.ResolveAsync(c, null, DateTimeOffset.UtcNow, true, default)).Platforms;
            foreach (var row in await PreviewAsync(cs))
            {
                var channel = routes[row["平台代码"]].Channel;
                Assert.Equal((row["平台代码"], channel is null ? "停采" : "", channel switch { null => "暂无可用渠道", CycleChannel.App => "由App采集", _ => "由网页端采集" }),
                    (row["平台代码"], row["类别"], row["转换后"].Split('，')[^1]));
            }
        }
        await Agree();
        foreach (var reason in AppContractNames.All<AppBindingStopReason>())
        {
            await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'stopped', stopped_at = UTC_TIMESTAMP(6), stop_reason = @reason WHERE platform_code <> 'kimi';", ("@reason", reason));
            await Agree();
        }
        await ExecAsync(cs, "UPDATE collector_app_bindings SET status = 'active', stopped_at = NULL, stop_reason = NULL;");
        foreach (var change in new[]
        {
            "UPDATE collector_app_bindings SET approved_at = NULL WHERE platform_code = 'doubao' AND channel = 'app';",
            "UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = 'operator' WHERE platform_code = 'kimi';",
            "INSERT INTO collector_web_platform_states VALUES ('kimi', UTC_TIMESTAMP(6), 'operator', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));",
            "UPDATE collector_platform_entries SET enabled = FALSE WHERE platform_code = 'qwen' AND channel = 'consumer_web';",
            "UPDATE collection_channel_switches SET enabled = FALSE WHERE channel = 'web';",
            "UPDATE collector_app_nodes SET status = 'disabled';",
        })
        {
            await ExecAsync(cs, change);
            await Agree();
        }
        // Every platform stops: refused until the user has seen it.
        Assert.Contains("3 items", await RefusedAsync(cs), StringComparison.Ordinal);

        // No prompt a domestic platform accepts: collected today, by nobody afterwards.
        await ExecAsync(cs, """
            UPDATE collector_app_nodes SET status = 'active';
            UPDATE collector_app_bindings SET approved_at = UTC_TIMESTAMP(6);
            UPDATE prompts SET content = REPEAT('字', 201);
            """);
        item = await ItemAsync(cs, site, "doubao");
        Assert.Equal(("停采", "0", "0.0"), (item["类别"], item["转换后提问数"], item["转换后每周积分"]));
    });

    [AppChannelMySqlFact]
    public Task ExcludedPromptsAndUnavailableEntriesAreCountedLikeTheOldPlans() => PreparedAsync(async (cs, seedTenant) =>
    {
        await SwitchAsync(cs, api: false, app: true, web: true);
        var tenant = await seedTenant();
        var site = await BrandAsync(cs, tenant);
        // Paused by the customer: still listed, its numbers are those after monitoring is resumed.
        await PlanAsync(cs, tenant, site, Main, enabled: false);
        await SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var excluded = await SeedPromptAsync(cs, site, "记账软件推荐", 2);
        await ExecAsync(cs, """
            INSERT INTO prompt_app_exclusions (id, tenant_id, site_id, prompt_id, reason, created_by, created_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), '测试', UUID_TO_BIN(UUID()), UTC_TIMESTAMP(6));
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@prompt", excluded.ToString()));
        await TargetAsync(cs, tenant, site, "app", "doubao");
        await TargetAsync(cs, tenant, site, "web", "qwen");
        // The App entry of ernie is disabled: enabled in the configuration, never collected; the web channel would start it.
        await TargetAsync(cs, tenant, site, "app", "ernie");
        var items = (await PreviewAsync(cs)).ToDictionary(item => item["平台代码"]);
        Assert.Equal(("1", "1", "已暂停"), (items["doubao"]["转换前提问数"], items["doubao"]["转换后提问数"], items["doubao"]["监控状态"]));
        Assert.Equal(("2", "1", ""), (items["qwen"]["转换前提问数"], items["qwen"]["转换后提问数"], items["qwen"]["类别"]));
        Assert.Equal(("0", "1", "恢复采集"), (items["ernie"]["转换前提问数"], items["ernie"]["转换后提问数"], items["ernie"]["类别"]));
        // An archived brand cannot be confirmed: it converts without a question, and closed-channel configuration stays off.
        await ExecAsync(cs, "UPDATE sites SET status = 'archived' WHERE id = UUID_TO_BIN(@site);", ("@site", site.ToString()));
        await TargetAsync(cs, tenant, site, "api", "kimi");
        Assert.All(await PreviewAsync(cs), item => Assert.Equal(("不需要", "已归档"), (item["确认情况"], item["监控状态"])));
        await RunFileAsync(cs, Migration);
        Assert.Equal(["doubao:1:daily:2026-06-20", "ernie:1:daily:2026-06-20", "kimi:0:daily:-", "qwen:1:daily:2026-06-20"], await PlatformsAsync(cs, site));
        Assert.Equal(["domestic:v1|0|12:01|Asia/Shanghai|-", "v1|0|12:01|Asia/Shanghai|-"], await PlansAsync(cs, site));
    });

    // ---- Team defaults ----

    [AppChannelMySqlFact]
    public Task TeamCellsMergePerPlatformAndAWebCellAloneNeedsAConfirmation() => PreparedAsync(async (cs, seedTenant) =>
    {
        // Open or not, a web cell alone proves nothing: 091 may have added it.
        await SwitchAsync(cs, api: false, app: true, web: true);
        var (team, webOnly) = (await seedTenant(), await seedTenant());
        await CellAsync(cs, team, "app_collector", "doubao", "weekly", "deep");
        await CellAsync(cs, team, "web_collector", "doubao", "every_three_days");
        await CellAsync(cs, team, "doubao_api", "doubao", "daily");
        await CellAsync(cs, team, "web_collector", "ernie", "weekly");
        await CellAsync(cs, team, "web_collector", "kimi", "daily");
        await CellAsync(cs, team, "deepseek_api", "deepseek", "every_three_days");
        await CellAsync(cs, team, "cloro", "google-ai-overview", "daily", device: "android");
        await CellAsync(cs, webOnly, "web_collector", "qwen");

        var items = await PreviewAsync(cs);
        Assert.All(items, item => Assert.Equal("团队默认", item["对象"]));
        Assert.Equal([$"{team}:deepseek", $"{team}:ernie", $"{team}:kimi", $"{webOnly}:qwen"],
            items.Where(item => item["类别"] == "恢复采集").Select(item => $"{item["对象标识"]}:{item["平台代码"]}").OrderBy(line => line.StartsWith($"{webOnly}", StringComparison.Ordinal)).ThenBy(line => line, StringComparer.Ordinal));
        Assert.Contains("系统基线", (await ItemAsync(cs, webOnly, "qwen"))["说明"], StringComparison.Ordinal);
        Assert.Contains("4 items", await RefusedAsync(cs), StringComparison.Ordinal);
        foreach (var item in items.Where(item => item.NeedsConfirmation)) await ConfirmAsync(cs, item, item["平台代码"] == "kimi" ? "keep_disabled" : "enable");
        await RunFileAsync(cs, Migration);
        const string Cells = "SELECT CONCAT_WS('|', provider, engine, answer_mode, device, frequency) FROM tenant_monitoring_default_cells WHERE tenant_id = UUID_TO_BIN(@tenant) ORDER BY 1;";
        Assert.Equal(["cloro|google-ai-overview||android|daily", "domestic_platform|deepseek|||every_three_days", "domestic_platform|doubao|||every_three_days", "domestic_platform|ernie|||weekly"],
            await LinesAsync(cs, Cells, ("@tenant", team.ToString())));
        Assert.Equal(["domestic_platform|qwen|||daily"], await LinesAsync(cs, Cells, ("@tenant", webOnly.ToString())));
        Assert.Equal(["4", "4"], await LinesAsync(cs, "SELECT config_version FROM tenant_monitoring_defaults;"));

        // Rolled back: one cell per platform, on the primary channel.
        await RunFileAsync(cs, Rollback);
        Assert.Equal(["app_collector|deepseek|||every_three_days", "app_collector|doubao|||every_three_days", "cloro|google-ai-overview||android|daily", "web_collector|ernie|||weekly"],
            await LinesAsync(cs, Cells, ("@tenant", team.ToString())));
        Assert.Equal(["5", "5"], await LinesAsync(cs, "SELECT config_version FROM tenant_monitoring_defaults;"));
    });

    private static async Task<bool> ConvertedAsync(string cs)
    {
        await using var c = new MySqlConnection(cs);
        await c.OpenAsync();
        return await PlatformRouteSchema.IsConvertedAsync(c, null, default);
    }

    // The list and the migration must compute the same thing: the block is the same text in both files.
    [Fact]
    public void TheListAndTheMigrationShareOneCalculation()
    {
        static string Block(string relative)
        {
            var text = File.ReadAllText(PathOf(relative));
            var start = text.IndexOf("-- >>> 共用计算", StringComparison.Ordinal);
            var end = text.IndexOf("-- <<< 共用计算", StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start, relative);
            return text[start..end];
        }
        Assert.Equal(Block(Preview), Block(Migration));
        // Every domestic provider and every reserved plan name the scripts spell out.
        var migration = File.ReadAllText(PathOf(Migration));
        var rollback = File.ReadAllText(PathOf(Rollback));
        foreach (var provider in CollectionChannelRules.ProvidersOf(CollectionChannelSwitch.Api).Append(AppChannelDefinition.Provider).Append(WebChannelDefinition.Provider))
            Assert.True(migration.Contains($"'{provider}'", StringComparison.Ordinal) && rollback.Contains($"'{provider}'", StringComparison.Ordinal), provider);
        Assert.All(PromptMonitoringIdentity.ReservedScheduleNames, name => Assert.Contains($"'{name}'", migration, StringComparison.Ordinal));
        Assert.All(SystemTenants.All, tenant => Assert.True(migration.Contains($"{tenant}", StringComparison.Ordinal) && rollback.Contains($"{tenant}", StringComparison.Ordinal)));
        Assert.All(DomesticPlatformDefinition.Engines, engine => Assert.Contains($"'{engine}'", migration, StringComparison.Ordinal));
    }
}
