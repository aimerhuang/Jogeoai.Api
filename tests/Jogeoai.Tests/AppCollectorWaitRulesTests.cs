using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using static Jogeoai.Tests.AppCollectorContractTests;

namespace Jogeoai.Tests;

/// <summary>
/// 等待模式（12-12-app-collector-wait-api）的纯规则与接口形状，不连数据库：候选裁剪、等待秒数、清单摘要、能力协商、重试预算的判定、
/// 截止补齐阻塞原因的优先级、配置解析、等待登记表（替换、注销、投递、停止），以及两个新接口的开关、校验与 JSON 字段名。
/// </summary>
public sealed class AppCollectorWaitRulesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static AppCandidate C(string device, string platform, AppCandidateKind kind = AppCandidateKind.Lease, string node = "mac-1")
        => new(node, Guid.NewGuid(), device, platform, kind);

    [Fact]
    public void SelectTrimsByCapacityUnavailablePlatformTaskCountAndOnePerDevice()
    {
        var rows = new[]
        {
            C("A", "doubao"), C("A", "kimi"), C("B", "doubao"), C("C", "doubao"), C("D", "kimi"), C("E", "qwen", AppCandidateKind.Recheck),
        };
        var counts = new Dictionary<string, int> { ["doubao"] = 2, ["kimi"] = 5, ["qwen"] = 1 };

        // One per device, doubao limited to its two tasks, lease before recheck.
        var all = AppCandidateWaitRules.Select(rows, counts, 64, []);
        Assert.Equal(["A/doubao", "B/doubao", "D/kimi", "E/qwen"], all.Select(h => $"{h.DeviceId}/{h.PlatformCode}"));
        Assert.Equal(AppCandidateKind.Recheck, all[^1].Kind);

        // Capacity.
        Assert.Equal(2, AppCandidateWaitRules.Select(rows, counts, 2, []).Count);
        Assert.Empty(AppCandidateWaitRules.Select(rows, counts, 0, []));

        // A whole device, and one platform of a device (case-insensitive device id like the column collation).
        var trimmed = AppCandidateWaitRules.Select(rows, counts, 64,
            [new AppCandidateUnavailable("a", "doubao"), new AppCandidateUnavailable("B", null)]);
        Assert.Equal(["A/kimi", "C/doubao", "D/kimi", "E/qwen"], trimmed.Select(h => $"{h.DeviceId}/{h.PlatformCode}"));

        // A platform with no leasable task never wakes anyone.
        Assert.Empty(AppCandidateWaitRules.Select([C("A", "deepseek")], counts, 64, []));
    }

    [Theory]
    [InlineData(null, 25)]
    [InlineData(1, 1)]
    [InlineData(25, 25)]
    [InlineData(26, 25)]
    [InlineData(600, 25)]
    [InlineData(0, null)]
    [InlineData(-3, null)]
    public void WaitSecondsAreCappedAt25(int? requested, int? expected) => Assert.Equal(expected, AppCandidateWaitRules.EffectiveWaitSeconds(requested));

    [Fact]
    public void InventoryRevisionIsTheDocumentedHash()
    {
        // Reference values computed independently (Python hashlib) with the rule written in design.md.
        AppBindingReport B(string device, string platform, string label, string package, string? reviewed)
            => new(device, platform, label, package, reviewed, "x", "15", "ok");
        var bindings = new[] { B("AI_Apps_4KB_2", "kimi", "kimi-a", "com.moonshot.kimichat", "2.4.1"), B("AI_Apps_4KB", "doubao", "豆包-a", "com.larus.nova", null) };
        Assert.Equal("1a87c6f456620809", AppInventoryRevision.Compute(bindings));
        // Order of the request, installed version, health and other fields do not matter; a reviewed version does.
        Assert.Equal("1a87c6f456620809", AppInventoryRevision.Compute(bindings.Reverse().Select(b => b with { InstalledAppVersion = "9", Health = "device_offline" })));
        Assert.NotEqual("1a87c6f456620809", AppInventoryRevision.Compute([bindings[0], bindings[1] with { ReviewedAppVersion = "15.7.0" }]));
        Assert.Equal("e3b0c44298fc1c14", AppInventoryRevision.Compute([]));
        Assert.True(AppInventoryRevision.IsWellFormed("0123456789abcdef"));
        foreach (var bad in new[] { null, "", "0123456789ABCDEF", "0123456789abcde", "0123456789abcdefa", "0123456789abcdeg" })
            Assert.False(AppInventoryRevision.IsWellFormed(bad));
    }

    [Fact]
    public void CapabilitiesFollowTheSwitchAndTheMigration()
    {
        Assert.Null(AppCollectorCapabilities.For(false, false));
        Assert.Equal(["failure-detail-v1"], AppCollectorCapabilities.For(false, true)!);
        Assert.Equal(["candidate-wait-v1", "terminal-heartbeat-v1"], AppCollectorCapabilities.For(true, false)!);
        Assert.Equal(["candidate-wait-v1", "terminal-heartbeat-v1", "failure-detail-v1"], AppCollectorCapabilities.For(true, true)!);
    }

    [Fact]
    public void RetryPolicyOffKeepsTheOldRulesAndOnAppliesTheBudgets()
    {
        var off = AppRetryPolicy.Disabled;
        Assert.Equal(0, off.NotSentGap);
        Assert.False(off.TaskBudgetExhausted(100));
        Assert.Equal(AppBindingContractAction.None, off.BindingAction(true, true, true, [(true, true), (true, true), (true, true)]));

        var on = new AppRetryPolicy(true);
        Assert.Equal((60, 3, 10, 15, 4), (on.NotSentGap, on.BindingContractStreak, on.BindingContractWindowMinutes,
            on.BindingContractPauseMinutes, on.TaskContractBudget));
        Assert.False(on.TaskBudgetExhausted(3));
        Assert.True(on.TaskBudgetExhausted(4));
        Assert.False((on with { TaskContractBudget = 0 }).TaskBudgetExhausted(50));

        (bool, bool) hit = (true, true), old = (true, false), other = (false, true);
        Assert.Equal(AppBindingContractAction.None, on.BindingAction(true, true, false, [hit, hit]));
        Assert.Equal(AppBindingContractAction.Pause, on.BindingAction(true, true, false, [hit, hit, hit]));
        Assert.Equal(AppBindingContractAction.None, on.BindingAction(true, true, false, [hit, hit, old]));
        Assert.Equal(AppBindingContractAction.None, on.BindingAction(true, true, false, [hit, other, hit]));
        // Paused once since the last success: the one trial after the pause failed.
        Assert.Equal(AppBindingContractAction.Stop, on.BindingAction(true, true, true, [hit]));
        // A stricter stop is never replaced; a failure that is not a pre-send contract change does nothing.
        Assert.Equal(AppBindingContractAction.None, on.BindingAction(true, false, true, [hit, hit, hit]));
        Assert.Equal(AppBindingContractAction.None, on.BindingAction(false, true, true, [hit, hit, hit]));
    }

    [Fact]
    public void DeadlineBlockReasonsFollowTheirOrder()
    {
        Assert.Equal("platform_paused", AppDeadlineBlockRules.Resolve(true, false, false, true));
        Assert.Equal("platform_unavailable", AppDeadlineBlockRules.Resolve(false, false, false, true));
        Assert.Equal("binding_stopped", AppDeadlineBlockRules.Resolve(false, true, false, true));
        Assert.Equal("credit_insufficient", AppDeadlineBlockRules.Resolve(false, true, true, true));
        Assert.Null(AppDeadlineBlockRules.Resolve(false, true, true, false));
        // The task budget's reason closes as "tried but failed".
        Assert.Equal(AppNotCollectedCodes.Failed, AppNotCollectedRules.Resolve(0, AppTaskBlockReasons.ContractRetryPaused, null));
        Assert.Equal(AppNotCollectedCodes.Failed, AppNotCollectedRules.Resolve(0, null, "citation_incomplete"));
        Assert.Equal(AppNotCollectedCodes.Failed, AppNotCollectedRules.Resolve(0, null, "recording_failed"));
    }

    [Fact]
    public void DispatchSectionsDefaultOffAndRejectInvalidValues()
    {
        var (wait, retry) = AppChannelOptions.ParseDispatchSections(_ => null, _ => null);
        Assert.Equal((false, 2000, 20), (wait.Enabled, wait.ProbeIntervalMs, wait.HintTtlSeconds));
        Assert.Equal(AppRetryPolicy.Disabled with { }, retry.ToPolicy() with { Enabled = false });
        Assert.False(retry.Enabled);

        var values = new Dictionary<string, string> { ["Enabled"] = "true", ["ProbeIntervalMs"] = "500", ["TaskContractBudget"] = "0" };
        (wait, retry) = AppChannelOptions.ParseDispatchSections(key => values.GetValueOrDefault(key), key => values.GetValueOrDefault(key));
        Assert.Equal((true, 500), (wait.Enabled, wait.ProbeIntervalMs));
        Assert.Equal((true, 0), (retry.Enabled, retry.TaskContractBudget));

        foreach (var (key, value) in new[] { ("Enabled", "yes"), ("ProbeIntervalMs", "499"), ("ProbeIntervalMs", "10001"), ("HintTtlSeconds", "x") })
        {
            var exception = Assert.Throws<InvalidOperationException>(() => AppChannelOptions.ParseDispatchSections(k => k == key ? value : null, _ => null));
            Assert.Contains("AppChannel:CandidateWait:" + key, exception.Message);
        }
        foreach (var (key, value) in new[] { ("NotSentGapSeconds", "-1"), ("BindingContractStreak", "21"), ("TaskContractBudget", "101") })
            Assert.Throws<InvalidOperationException>(() => AppChannelOptions.ParseDispatchSections(_ => null, k => k == key ? value : null));
    }

    [Fact]
    public async Task TheRegistryKeepsOneWaitPerNodeDeliversTrimmedHintsAndEndsEverythingOnStop()
    {
        var registry = new AppCandidateWaitRegistry();
        var first = registry.Register("mac-1", 2, []);
        Assert.Equal(1, registry.Count);
        // A new wait of the same node ends the old one with an empty set at once.
        var second = registry.Register("mac-1", 1, [new AppCandidateUnavailable("A", null)]);
        Assert.Empty(await first.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, registry.Count);
        // The old request's own clean-up does not remove the new wait.
        registry.Unregister(first);
        Assert.Equal(1, registry.Count);
        var other = registry.Register("mac-2", 5, []);

        var snapshot = new AppCandidateSnapshot([C("A", "doubao"), C("B", "doubao"), C("A", "doubao", node: "mac-2"), C("C", "kimi", node: "mac-3")],
            new Dictionary<string, int> { ["doubao"] = 1 });
        Assert.Equal(2, registry.Deliver(snapshot));
        Assert.Equal(["B"], (await second.Completion).Select(h => h.DeviceId));
        Assert.Equal(["A"], (await other.Completion).Select(h => h.DeviceId));
        Assert.Equal(0, registry.Count);

        // A wait that the probe found nothing for keeps waiting; a disconnect unregisters it.
        var idle = registry.Register("mac-1", 3, []);
        Assert.Equal(0, registry.Deliver(new AppCandidateSnapshot([], new Dictionary<string, int>())));
        Assert.False(idle.Completion.IsCompleted);
        registry.Unregister(idle);
        Assert.Equal(0, registry.Count);
        Assert.Empty(await idle.Completion);

        var pending = registry.Register("mac-1", 3, []);
        registry.Stop();
        Assert.True(registry.Stopping);
        Assert.Empty(await pending.Completion);
        Assert.True(registry.Register("mac-1", 3, []).Completion.IsCompleted);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task PulsesWakeTheProbeAndCollapse()
    {
        var registry = new AppCandidateWaitRegistry();
        Assert.False(await registry.WaitForSignalAsync(TimeSpan.FromMilliseconds(20), default));
        registry.Pulse();
        registry.Pulse();
        Assert.True(await registry.WaitForSignalAsync(TimeSpan.FromMilliseconds(20), default));
        Assert.False(await registry.WaitForSignalAsync(TimeSpan.FromMilliseconds(20), default));
    }

    // ---- the two endpoints, without a database ----

    private sealed class Endpoint
    {
        internal Endpoint(bool enabled)
        {
            (var store, Store) = McpStoreProxy.Create<IAppCollectorPoolStore>();
            Store.Handlers[nameof(IAppCollectorPoolStore.AuthenticateNodeAsync)] = _ => Task.FromResult<AppNodeIdentity?>(new AppNodeIdentity("mac-1", AppNodeStatus.Active));
            Store.Handlers[nameof(IAppCollectorPoolStore.TerminalHeartbeatAsync)] = args => Task.FromResult(new AppTerminalHeartbeatResult(new(180, 120), true));
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer token";
            Controller = new AppCollectorController(store) { ControllerContext = new() { HttpContext = context } };
            Options = Microsoft.Extensions.Options.Options.Create(new AppChannelOptions());
            Options.Value.CandidateWait.Enabled = enabled;
        }

        internal McpStoreProxy Store { get; }
        internal AppCollectorController Controller { get; }
        internal IOptions<AppChannelOptions> Options { get; }
        internal AppCandidateWaitRegistry Registry { get; } = new();
        internal int Work => Store.Calls.Count(call => call.Method != nameof(IAppCollectorPoolStore.AuthenticateNodeAsync));
    }

    [Fact]
    public async Task BothRoutesAre404WhileTheSwitchIsOff()
    {
        var f = new Endpoint(false);
        AssertError((await f.Controller.Wait(new AppCandidateWaitRequest(null, Capacity: 1), f.Options, f.Registry, default)).Result, 404,
            "APP_CANDIDATE_WAIT_DISABLED");
        AssertError((await f.Controller.TerminalHeartbeat(new AppTerminalHeartbeatRequest(null, "run-0000000000001"), f.Options, default)).Result, 404,
            "APP_CANDIDATE_WAIT_DISABLED");
        Assert.Equal((0, 0), (f.Work, f.Registry.Count));
    }

    [Fact]
    public async Task WaitValidatesTheRequestShape()
    {
        var f = new Endpoint(true);
        AppCandidateWaitRequest Ok() => new(null, WaitSeconds: 1, Capacity: 1);
        foreach (var bad in new[]
        {
            Ok() with { CapabilityVersion = "candidate-wait-v2" }, Ok() with { WaitSeconds = 0 }, Ok() with { Capacity = 65 }, Ok() with { Capacity = -1 },
            Ok() with { RunId = "short" }, Ok() with { Unavailable = [new AppCandidateUnavailableRequest("", null)] },
            Ok() with { Unavailable = [new AppCandidateUnavailableRequest("A", "not-a-platform")] }, Ok() with { Unavailable = [null] },
            Ok() with { Unavailable = Enumerable.Range(0, 257).Select(i => (AppCandidateUnavailableRequest?)new($"D{i}")).ToArray() },
        })
            AssertError((await f.Controller.Wait(bad, f.Options, f.Registry, default)).Result, 400, "INVALID_WAIT");
        Assert.Equal((0, 0), (f.Work, f.Registry.Count));
    }

    [Fact]
    public async Task WaitReturnsHintsWithoutTouchingTheStoreAndEndsEmptyOnTimeoutOrReplacement()
    {
        var f = new Endpoint(true);
        // Capacity 0: at once, nothing registered.
        var zero = Assert.IsType<OkObjectResult>((await f.Controller.Wait(new(null, Capacity: 0), f.Options, f.Registry, default)).Result);
        Assert.Equal("""{"candidates":[],"retryAfterSeconds":null}""", JsonSerializer.Serialize(zero.Value, Json));

        // A timeout ends with an empty set and leaves nothing behind.
        var timedOut = Assert.IsType<OkObjectResult>((await f.Controller.Wait(new(null, WaitSeconds: 1, Capacity: 2), f.Options, f.Registry, default)).Result);
        Assert.Empty(Assert.IsType<AppCandidateWaitResponse>(timedOut.Value).Candidates);
        Assert.Equal(0, f.Registry.Count);

        // Hints arrive through the registry; the response carries only binding, device, platform, kind and TTL.
        var binding = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var waiting = f.Controller.Wait(new(null, WaitSeconds: 25, Capacity: 3, Unavailable: [new("B", "kimi")]), f.Options, f.Registry, default);
        await WaitUntilAsync(() => f.Registry.Count == 1);
        f.Registry.Deliver(new AppCandidateSnapshot([new("mac-1", binding, "A", "doubao", AppCandidateKind.Lease), new("mac-1", binding, "B", "kimi", AppCandidateKind.Recheck),
            new("mac-2", binding, "C", "doubao", AppCandidateKind.Lease)], new Dictionary<string, int> { ["doubao"] = 3, ["kimi"] = 3 }));
        var body = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>((await waiting).Result).Value, Json);
        Assert.Equal("""{"candidates":[{"bindingId":"11111111-2222-3333-4444-555555555555","deviceId":"A","platformCode":"doubao","kind":"lease","expiresInSeconds":20}],"retryAfterSeconds":null}""",
            body);

        // A second wait of the same node ends the first one with an empty set.
        var older = f.Controller.Wait(new(null, WaitSeconds: 25, Capacity: 1), f.Options, f.Registry, default);
        await WaitUntilAsync(() => f.Registry.Count == 1);
        var newer = f.Controller.Wait(new(null, WaitSeconds: 1, Capacity: 1), f.Options, f.Registry, default);
        Assert.Empty(Assert.IsType<AppCandidateWaitResponse>(Assert.IsType<OkObjectResult>((await older.WaitAsync(TimeSpan.FromSeconds(5))).Result).Value).Candidates);
        await newer;

        // A disconnect (request aborted) unregisters at once.
        using var abort = new CancellationTokenSource();
        var aborted = f.Controller.Wait(new(null, WaitSeconds: 25, Capacity: 1), f.Options, f.Registry, abort.Token);
        await WaitUntilAsync(() => f.Registry.Count == 1);
        abort.Cancel();
        await aborted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, f.Registry.Count);

        // Stopping: empty with retryAfterSeconds.
        f.Registry.Stop();
        var stopping = Assert.IsType<OkObjectResult>((await f.Controller.Wait(new(null, WaitSeconds: 25, Capacity: 1), f.Options, f.Registry, default)).Result);
        Assert.Equal("""{"candidates":[],"retryAfterSeconds":5}""", JsonSerializer.Serialize(stopping.Value, Json));
        Assert.Equal(0, f.Work);
    }

    [Fact]
    public async Task TerminalHeartbeatPassesTheTokensNodeAndReturnsRuntimeAndResync()
    {
        var f = new Endpoint(true);
        var ok = Assert.IsType<OkObjectResult>((await f.Controller.TerminalHeartbeat(new AppTerminalHeartbeatRequest(null, "run-0000000000001", "rev-1", 12, 180,
            "0123456789abcdef"), f.Options, default)).Result);
        Assert.Equal("""{"runtime":{"heartbeatIntervalSeconds":180,"webProbeIntervalSeconds":120},"resync":true}""", JsonSerializer.Serialize(ok.Value, Json));
        var command = Assert.IsType<AppTerminalHeartbeatCommand>(f.Store.Calls.Last().Args[0]);
        Assert.Equal(("mac-1", "run-0000000000001", "rev-1", 12L, 180L, "0123456789abcdef"),
            (command.NodeId, command.RunId, command.CollectorBuildRevision, command.UptimeSeconds, command.HeartbeatIntervalSeconds, command.InventoryRevision));
        var request = JsonSerializer.Deserialize<AppTerminalHeartbeatRequest>("""
            {"nodeId":"mac-1","runId":"run-0000000000001","collectorBuildRevision":"r","uptimeSeconds":1234,"heartbeatIntervalSeconds":180,"inventoryRevision":"0123456789abcdef"}
            """, Json)!;
        Assert.Equal(("run-0000000000001", 1234L, "0123456789abcdef"), (request.RunId, request.UptimeSeconds, request.InventoryRevision));
        var wait = JsonSerializer.Deserialize<AppCandidateWaitRequest>("""
            {"nodeId":"n","runId":"r","capabilityVersion":"candidate-wait-v1","waitSeconds":25,"capacity":3,
             "unavailable":[{"deviceId":"AI_Apps_4KB","platformCode":null},{"deviceId":"X","platformCode":"doubao"}]}
            """, Json)!;
        Assert.Equal((25, 3, 2, "doubao"), (wait.WaitSeconds, wait.Capacity, wait.Unavailable!.Count, wait.Unavailable[1]!.PlatformCode));
    }

    [Fact]
    public void TheReportResponseOmitsCapabilitiesUnlessThereAreSomeAndFailuresAcceptOnlyKnownDetails()
    {
        Assert.DoesNotContain("capabilities", JsonSerializer.Serialize(new AppBindingReportResponse([], []), Json));
        Assert.EndsWith("""
            "capabilities":["candidate-wait-v1","terminal-heartbeat-v1","failure-detail-v1"]}
            """.Trim(), JsonSerializer.Serialize(new AppBindingReportResponse([], []) { Capabilities = AppCollectorCapabilities.For(true, true) }, Json));
        Assert.Equal(["required_view_missing", "selector_ambiguous", "answer_container_missing", "conversation_not_empty", "composer_readback_differs",
            "clipboard_unchanged", "citation_list_unreadable", "citation_list_partial", "citation_limit", "citation_url_unusable", "citation_url_missing",
            "no_citations", "completion_deadline", "platform_declined", "other"], AppContractNames.All<AppFailureDetail>());
        Assert.All(AppContractNames.All<AppFailureDetail>(), name => Assert.True(name.Length <= 48));
    }

    [Fact]
    public async Task FailureDetailIsValidatedAndPassedToTheStore()
    {
        var f = new Fixture();
        var task = new CollectorReportedTaskRequest(Guid.NewGuid().ToString(), 2);
        AssertError((await f.Controller.Failure(new AppFailureRequest(null, Guid.NewGuid().ToString(), "contract_changed", "pre_send", task, "not_sent",
            FailureDetail: "Required_View_Missing"), default)).Result, 400, "INVALID_FAILURE");
        AssertError((await f.Controller.Failure(new AppFailureRequest(null, Guid.NewGuid().ToString(), "contract_changed", "pre_send", task, "not_sent",
            FailureDetail: "made_up"), default)).Result, 400, "INVALID_FAILURE");
        Assert.IsType<OkObjectResult>((await f.Controller.Failure(new AppFailureRequest(null, Guid.NewGuid().ToString(), "contract_changed", "pre_send", task,
            "not_sent", FailureDetail: "composer_readback_differs"), default)).Result);
        Assert.Equal(AppFailureDetail.ComposerReadbackDiffers, f.Last<AppFailureCommand>().Detail);
        foreach (var code in new[] { "citation_incomplete", "recording_failed" })
        {
            Assert.IsType<OkObjectResult>((await f.Controller.Failure(new AppFailureRequest(null, Guid.NewGuid().ToString(), code, "post_send", task,
                "sent", DateTimeOffset.UtcNow, "citation_list_partial"), default)).Result);
            Assert.Equal(code, AppContractNames.ToStorage(f.Last<AppFailureCommand>().FailureCode));
        }

        // 093: the counts of an answer without enough sources are optional and bounded.
        AppFailureRequest Counts(int? displayed, int? usable) => new(null, Guid.NewGuid().ToString(), "citation_incomplete", "post_send", task, "sent",
            DateTimeOffset.UtcNow, "no_citations", displayed, usable);
        foreach (var (displayed, usable) in new (int?, int?)[] { (-1, 0), (10_001, 0), (10, -1), (10, 10_001) })
            AssertError((await f.Controller.Failure(Counts(displayed, usable), default)).Result, 400, "INVALID_FAILURE");
        Assert.IsType<OkObjectResult>((await f.Controller.Failure(Counts(10, 7), default)).Result);
        Assert.Equal((AppFailureDetail.NoCitations, 10, 7), (f.Last<AppFailureCommand>().Detail, f.Last<AppFailureCommand>().CitationsDisplayed,
            f.Last<AppFailureCommand>().CitationsUsable));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
