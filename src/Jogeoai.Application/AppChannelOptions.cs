using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// App 渠道的开放范围（配置项 Collector:AppTenantIds 与 AppChannel:OpenToAllTenants）。不在开放范围里的租户看不到 App 目录行和站点目标行，
/// 保存 App 目标被拒绝；开关关闭且名单为空或缺失时对所有租户如此。
/// </summary>
public sealed class AppChannelOptions
{
    /// <summary>配置键：租户标识（GUID 字符串）数组，形态与 Collector:ChinaTenantIds 相同。</summary>
    public const string TenantIdsKey = "Collector:AppTenantIds";

    /// <summary>配置键：App 渠道是否对全部租户开放（默认 false）。API 与 Worker 必须配置相同的值；关闭时回到名单模式。</summary>
    public const string OpenToAllTenantsKey = "AppChannel:OpenToAllTenants";

    /// <summary>
    /// App 渠道是否对全部租户开放。开启时每个租户都视为已开放，<see cref="AppTenantIds"/> 不再限制开放范围；关闭（默认）时只有名单里的租户开放。
    /// </summary>
    public bool OpenToAllTenants { get; set; }

    /// <summary>解析「对全部租户开放」开关：缺失或为空时为 false，其他非布尔配置值在启动时拒绝（异常信息只含配置键名）。</summary>
    /// <param name="raw">配置里的原始值。</param>
    public static bool ParseOpenToAllTenants(string? raw) => string.IsNullOrWhiteSpace(raw)
        ? false
        : bool.TryParse(raw.Trim(), out var value) ? value : throw new InvalidOperationException($"{OpenToAllTenantsKey} 必须是 true 或 false。");

    /// <summary>配置键：一次 App 租约从领取起最多可以续到多少秒（900–86400，默认 1800）。只有 API 进程读取它。</summary>
    public const string MaxLeaseTotalSecondsKey = "AppChannel:MaxLeaseTotalSeconds";

    /// <summary>配置键：配额内新登记的绑定是否按健康状态自动批准，默认开启。</summary>
    public const string AutoApproveBindingsKey = "AppChannel:AutoApproveBindings";

    /// <summary>配置键：终端多久未出现即在设备管理中显示为失联。</summary>
    public const string TerminalStaleSecondsKey = "AppChannel:TerminalStaleSeconds";

    /// <summary>终端失联的默认时限，单位为秒。</summary>
    public const int DefaultTerminalStaleSeconds = 180;

    /// <summary>配额内新登记的绑定是否自动批准；已登记且待批准的绑定继续等待人工批准。</summary>
    public bool AutoApproveBindings { get; set; } = true;

    /// <summary>终端未出现超过此秒数后显示为失联，范围 60–3600。</summary>
    public int TerminalStaleSeconds { get; set; } = DefaultTerminalStaleSeconds;

    /// <summary>解析自动批准开关，缺省为 true，其他非布尔配置值在启动时拒绝。</summary>
    public static bool ParseAutoApproveBindings(string? raw) => raw is null ||
        (bool.TryParse(raw, out var value) ? value : throw new InvalidOperationException($"{AutoApproveBindingsKey} 必须是 true 或 false。"));

    /// <summary>解析终端失联时限，缺省为 180 秒，超出 60–3600 的配置在启动时拒绝。</summary>
    public static int ParseTerminalStaleSeconds(string? raw)
    {
        if (raw is null) return DefaultTerminalStaleSeconds;
        if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= 60 and <= 3600) return seconds;
        throw new InvalidOperationException($"{TerminalStaleSecondsKey} 必须是 60–3600 之间的整数。");
    }

    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// 一次 App 租约从领取起最多可以续到多少秒；心跳不能把租约延长到这之后，也不能超过任务的截止时点。默认 1800。
    /// 取值不在 900–86400 之间时按默认值处理（启动时 <see cref="ParseMaxLeaseTotalSeconds"/> 已经拒绝这样的配置）。
    /// </summary>
    public int MaxLeaseTotalSeconds { get; set; } = AppPoolRules.DefaultMaxLeaseTotalSeconds;

    /// <summary>实际生效的租约总时长上限：<see cref="MaxLeaseTotalSeconds"/> 在 900–86400 之内时取它，否则取默认值 1800。</summary>
    public int EffectiveMaxLeaseTotalSeconds()
        => MaxLeaseTotalSeconds is >= AppPoolRules.MaxLeaseSeconds and <= AppPoolRules.MaxLeaseTotalSecondsLimit
            ? MaxLeaseTotalSeconds
            : AppPoolRules.DefaultMaxLeaseTotalSeconds;

    /// <summary>
    /// 解析配置项 <see cref="MaxLeaseTotalSecondsKey"/>：缺失或为空取默认值 1800；必须是 900–86400 之间的整数，否则抛出异常让进程启动失败。
    /// 下限是单次租约的上限（900 秒），这样领取时给出的租约不会超过总时长上限。异常信息只含配置键名。
    /// </summary>
    /// <param name="raw">配置里的原始值。</param>
    public static int ParseMaxLeaseTotalSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return AppPoolRules.DefaultMaxLeaseTotalSeconds;
        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || seconds < AppPoolRules.MaxLeaseSeconds || seconds > AppPoolRules.MaxLeaseTotalSecondsLimit)
            throw new InvalidOperationException(
                $"配置无效：{MaxLeaseTotalSecondsKey} 必须是 {AppPoolRules.MaxLeaseSeconds}–{AppPoolRules.MaxLeaseTotalSecondsLimit} 之间的整数。");
        return seconds;
    }

    /// <summary>
    /// 已开放 App 渠道的租户标识；默认为空，即不对任何租户开放。一项里可以用逗号、分号或空白分隔多个 GUID
    /// （部署时 <c>COLLECTOR_APP_TENANT_IDS</c> 以一个变量传入多个租户）。无法解析为 GUID 的部分被忽略。
    /// </summary>
    public string[] AppTenantIds { get; set; } = [];

    /// <summary>候选等待与终端轻心跳（配置节 AppChannel:CandidateWait），默认关闭。</summary>
    public AppCandidateWaitOptions CandidateWait { get; set; } = new();

    /// <summary>失败重试预算（配置节 AppChannel:RetryPolicy），默认关闭。</summary>
    public AppRetryPolicyOptions RetryPolicy { get; set; } = new();

    /// <summary>长截图存证（配置节 AppChannel:Screenshot，迁移 086）；只有 API 进程读取。</summary>
    public AppScreenshotOptions Screenshot { get; set; } = new();

    /// <summary>
    /// 从配置读取 <see cref="CandidateWait"/> 与 <see cref="RetryPolicy"/> 两节并校验；取值无效时抛出异常让进程启动失败（异常信息只含配置键名）。
    /// API 与 Worker 共用（Worker 只用候选等待开关决定截止前是否补齐阻塞原因）。
    /// </summary>
    /// <param name="candidateWait">按键读取配置节 AppChannel:CandidateWait 的原始值（例如 <c>key =&gt; configuration[$"AppChannel:CandidateWait:{key}"]</c>）。</param>
    /// <param name="retryPolicy">按键读取配置节 AppChannel:RetryPolicy 的原始值。</param>
    public static (AppCandidateWaitOptions CandidateWait, AppRetryPolicyOptions RetryPolicy) ParseDispatchSections(
        Func<string, string?> candidateWait, Func<string, string?> retryPolicy)
    {
        static bool Bool(Func<string, string?> section, string key, string path)
            => section(key) is not { } raw || string.IsNullOrWhiteSpace(raw) ? false : bool.TryParse(raw.Trim(), out var value)
                ? value
                : throw new InvalidOperationException($"{path}:{key} 必须是 true 或 false。");
        static int Int(Func<string, string?> section, string key, string path, int fallback, int min, int max)
        {
            if (section(key) is not { } raw || string.IsNullOrWhiteSpace(raw)) return fallback;
            if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value >= min && value <= max) return value;
            throw new InvalidOperationException($"{path}:{key} 必须是 {min}–{max} 之间的整数。");
        }
        const string wait = AppCandidateWaitOptions.SectionName, retry = AppRetryPolicyOptions.SectionName;
        var defaults = new AppRetryPolicyOptions();
        return (new AppCandidateWaitOptions
        {
            Enabled = Bool(candidateWait, nameof(AppCandidateWaitOptions.Enabled), wait),
            ProbeIntervalMs = Int(candidateWait, nameof(AppCandidateWaitOptions.ProbeIntervalMs), wait, AppCandidateWaitOptions.DefaultProbeIntervalMs, 500, 10_000),
            HintTtlSeconds = Int(candidateWait, nameof(AppCandidateWaitOptions.HintTtlSeconds), wait, AppCandidateWaitOptions.DefaultHintTtlSeconds, 5, 120),
        }, new AppRetryPolicyOptions
        {
            Enabled = Bool(retryPolicy, nameof(AppRetryPolicyOptions.Enabled), retry),
            NotSentGapSeconds = Int(retryPolicy, nameof(AppRetryPolicyOptions.NotSentGapSeconds), retry, defaults.NotSentGapSeconds, 0, 3600),
            BindingContractStreak = Int(retryPolicy, nameof(AppRetryPolicyOptions.BindingContractStreak), retry, defaults.BindingContractStreak, 1, 20),
            BindingContractWindowMinutes = Int(retryPolicy, nameof(AppRetryPolicyOptions.BindingContractWindowMinutes), retry,
                defaults.BindingContractWindowMinutes, 1, 1440),
            BindingContractPauseMinutes = Int(retryPolicy, nameof(AppRetryPolicyOptions.BindingContractPauseMinutes), retry,
                defaults.BindingContractPauseMinutes, 1, 1440),
            TaskContractBudget = Int(retryPolicy, nameof(AppRetryPolicyOptions.TaskContractBudget), retry, defaults.TaskContractBudget, 0, 100),
        });
    }

    /// <summary>
    /// 租户是否已开放 App 渠道：<see cref="OpenToAllTenants"/> 开启时任何非空租户都为 true；否则名单为空、缺失或不含该租户时为 false。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    public bool IsOpen(Guid tenantId) => tenantId != Guid.Empty && (OpenToAllTenants || OpenTenantIds().Contains(tenantId));

    /// <summary>
    /// 按租户过滤 App 数据的 SQL 查询使用的开放范围：开关开启时为「全部租户」，否则为名单（可能为空）。
    /// </summary>
    public AppTenantScope Scope() => OpenToAllTenants ? AppTenantScope.AllTenants : new AppTenantScope(false, OpenTenantIds());

    /// <summary>名单里已开放 App 渠道的全部租户标识（不含「对全部租户开放」开关的效果，按租户过滤数据时用 <see cref="Scope"/>）（拆分各项、去重；无法解析为 GUID 的部分与全零 GUID 被忽略）；名单为空或缺失时为空列表。</summary>
    public IReadOnlyList<Guid> OpenTenantIds()
        => (AppTenantIds ?? []).Where(value => value is not null)
            .SelectMany(value => value.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => Guid.TryParse(value, out var tenant) ? tenant : Guid.Empty)
            .Where(tenant => tenant != Guid.Empty).Distinct().ToArray();
}

/// <summary>
/// App 渠道在按租户过滤的 SQL 查询里的开放范围（<see cref="AppChannelOptions.Scope"/>）。<see cref="All"/> 为 true 时不按租户过滤；
/// 否则只包含 <see cref="Tenants"/>。<see cref="IsEmpty"/> 时调用方保持原有的短路（不生成空的 IN ()）。
/// </summary>
/// <param name="All">是否对全部租户开放。</param>
/// <param name="Tenants">名单里的租户；<paramref name="All"/> 为 true 时为空。</param>
public sealed record AppTenantScope(bool All, IReadOnlyList<Guid> Tenants)
{
    /// <summary>对全部租户开放。</summary>
    public static AppTenantScope AllTenants { get; } = new(true, []);

    /// <summary>不对任何租户开放。</summary>
    public static AppTenantScope Closed { get; } = new(false, []);

    /// <summary>不对任何租户开放（开关关闭且名单为空）。</summary>
    public bool IsEmpty => !All && Tenants.Count == 0;

    /// <summary>租户是否在开放范围内。</summary>
    /// <param name="tenantId">租户标识。</param>
    public bool Contains(Guid tenantId) => tenantId != Guid.Empty && (All || Tenants.Contains(tenantId));

    /// <summary>
    /// SQL 条件：<see cref="All"/> 时为 <c>TRUE</c>，否则为 <c>{column} IN (UUID_TO_BIN(@{prefix}0), …)</c>（与引入开关之前的写法逐字相同）。
    /// 调用前须先判断 <see cref="IsEmpty"/>。
    /// </summary>
    /// <param name="column">租户列（BINARY(16)）。</param>
    /// <param name="parameterPrefix">参数名前缀（不含 @）。</param>
    public string Filter(string column, string parameterPrefix)
        => All ? "TRUE" : $"{column} IN ({string.Join(", ", Tenants.Select((_, index) => $"UUID_TO_BIN(@{parameterPrefix}{index})"))})";

    /// <summary><see cref="Filter"/> 用到的参数（名、GUID 字符串）；<see cref="All"/> 时为空。</summary>
    /// <param name="parameterPrefix">参数名前缀（不含 @）。</param>
    public IReadOnlyList<(string Name, object? Value)> Parameters(string parameterPrefix)
        => All ? [] : Tenants.Select((tenant, index) => ($"@{parameterPrefix}{index}", (object?)tenant.ToString())).ToArray();
}

/// <summary>候选等待与终端轻心跳（配置节 AppChannel:CandidateWait）。关闭时两个新路由返回 404，绑定上报不返回对应能力。</summary>
public sealed class AppCandidateWaitOptions
{
    /// <summary>配置节路径。</summary>
    public const string SectionName = "AppChannel:CandidateWait";

    /// <summary>有等待者时每个 API 实例探测一次的默认间隔（毫秒）。</summary>
    public const int DefaultProbeIntervalMs = 2000;

    /// <summary>候选提示的默认有效秒数。</summary>
    public const int DefaultHintTtlSeconds = 20;

    /// <summary>总开关，默认 false。</summary>
    public bool Enabled { get; set; }

    /// <summary>有等待者时每个 API 实例的探测间隔（毫秒），500–10000，默认 2000。</summary>
    public int ProbeIntervalMs { get; set; } = DefaultProbeIntervalMs;

    /// <summary>候选提示的 expiresInSeconds，5–120，默认 20。</summary>
    public int HintTtlSeconds { get; set; } = DefaultHintTtlSeconds;
}

/// <summary>失败重试预算（配置节 AppChannel:RetryPolicy）。关闭时全部规则与引入本功能之前相同；未执行迁移 079 时即使打开也按关闭处理。</summary>
public sealed class AppRetryPolicyOptions
{
    /// <summary>配置节路径。</summary>
    public const string SectionName = "AppChannel:RetryPolicy";

    /// <summary>总开关，默认 false。</summary>
    public bool Enabled { get; set; }

    /// <summary>同任务同设备两次未发题尝试之间的最小间隔秒数，0–3600，默认 60。</summary>
    public int NotSentGapSeconds { get; set; } = 60;

    /// <summary>同一绑定连续发题前契约异常达到多少次暂停绑定，1–20，默认 3。</summary>
    public int BindingContractStreak { get; set; } = 3;

    /// <summary>连续次数的时间窗口（分钟），1–1440，默认 10。</summary>
    public int BindingContractWindowMinutes { get; set; } = 10;

    /// <summary>绑定暂停分钟数，1–1440，默认 15。</summary>
    public int BindingContractPauseMinutes { get; set; } = 15;

    /// <summary>同一任务累计发题前契约异常的上限（达到后停到截止），0 = 不限，0–100，默认 4。</summary>
    public int TaskContractBudget { get; set; } = 4;

    /// <summary>转换为纯规则使用的取值。</summary>
    public AppRetryPolicy ToPolicy() => new(Enabled, NotSentGapSeconds, BindingContractStreak, BindingContractWindowMinutes,
        BindingContractPauseMinutes, TaskContractBudget);
}

/// <summary>App 回答长截图存证（配置节 AppChannel:Screenshot，迁移 086）。只有 API 进程读取，Worker 不需要配置。</summary>
public sealed class AppScreenshotOptions
{
    /// <summary>配置键：结果被接受后多少小时内可以上传长截图（1–8760，默认 168）。</summary>
    public const string UploadWindowHoursKey = "AppChannel:Screenshot:UploadWindowHours";

    /// <summary>结果被接受后多少小时内可以上传长截图，1–8760，默认 168（7 天）；超过后上传返回 410。</summary>
    public int UploadWindowHours { get; set; } = AppScreenshotRules.DefaultUploadWindowHours;

    /// <summary>实际生效的上传窗口：<see cref="UploadWindowHours"/> 在 1–8760 之内时取它，否则取默认值 168。</summary>
    public int EffectiveUploadWindowHours() => UploadWindowHours is >= 1 and <= 8760 ? UploadWindowHours : AppScreenshotRules.DefaultUploadWindowHours;

    /// <summary>解析 <see cref="UploadWindowHoursKey"/>：缺失或为空取 168；必须是 1–8760 之间的整数，否则抛出异常让进程启动失败（异常信息只含配置键名）。</summary>
    /// <param name="raw">配置里的原始值。</param>
    public static int ParseUploadWindowHours(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return AppScreenshotRules.DefaultUploadWindowHours;
        if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var hours)
            && hours is >= 1 and <= 8760) return hours;
        throw new InvalidOperationException($"{UploadWindowHoursKey} 必须是 1–8760 之间的整数。");
    }
}
