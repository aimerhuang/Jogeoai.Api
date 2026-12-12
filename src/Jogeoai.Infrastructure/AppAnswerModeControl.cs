using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 采集的回答模式控制（迁移 075，design 2.3 / 2.4）：读取各平台的开关与品牌 App 目标的模式，并按三种情况决定任务要求的模式。
/// 两道闸门默认都关：所有平台开关为 0 且没有深度的 App 目标时，这里读到的都是空集合，生成的检测与任务和引入本功能之前逐字节一致
/// （检测的回答模式为 fast，任务不带要求的模式）。迁移 075 未执行时同样全部读作空集合，不访问新列。
/// </summary>
internal static class AppAnswerModeControl
{
    private static readonly IReadOnlySet<string> NoPlatforms = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 一次任务生成用到的模式信息：<see cref="DeepTargets"/> 为目标勾选了深度思考的平台，<see cref="ControlledPlatforms"/> 为平台开关为 1 的平台，
    /// <see cref="Migrated"/> 为迁移 075 是否已执行（未执行时不写 collector_tasks.required_answer_mode 列）。
    /// </summary>
    internal sealed record TaskModes(IReadOnlySet<string> DeepTargets, IReadOnlySet<string> ControlledPlatforms, bool Migrated)
    {
        /// <summary>迁移 075 未执行时的取值：全部按快速回答、不带要求的模式，与引入本功能之前相同。</summary>
        internal static TaskModes Unmigrated { get; } = new(NoPlatforms, NoPlatforms, false);

        /// <summary>该平台检测的回答模式（visibility_checks.answer_mode）：目标为深度时是深度思考，否则是快速回答。</summary>
        internal AnswerMode CheckMode(string engine) => DeepTargets.Contains(engine) ? AnswerMode.Deep : AnswerMode.Fast;

        /// <summary>该平台任务要求的模式（collector_tasks.required_answer_mode），见 <see cref="AppAnswerModeControl.RequiredMode"/>。</summary>
        internal string? RequiredMode(string engine) => AppAnswerModeControl.RequiredMode(CheckMode(engine), ControlledPlatforms.Contains(engine));
    }

    /// <summary>
    /// 任务要求的模式（design 2.4 的三种情况）：目标为深度 → <c>deep</c>（不看平台开关，深度从不降级为快速）；
    /// 目标为快速且平台开关为 1 → <c>fast</c>（同一设备上的 App 会记住上一次的模式，快速也要先确认已关闭深度思考）；
    /// 目标为快速且平台开关为 0 → 空值（不控制模式，与引入本功能之前相同）。
    /// </summary>
    /// <param name="targetMode">目标的回答模式。</param>
    /// <param name="platformControl">该平台的开关是否为 1。</param>
    internal static string? RequiredMode(AnswerMode targetMode, bool platformControl)
        => targetMode == AnswerMode.Deep ? AnswerModeRules.Deep
            : platformControl ? AnswerModeRules.Fast
            : null;

    /// <summary>
    /// 平台开关为 1 的 App 平台（collector_app_platform_states.answer_mode_control）。迁移 075 未执行时为空集合（按「开关全关」处理），
    /// 不读取新列。普通读取，不加锁。
    /// </summary>
    internal static async Task<IReadOnlySet<string>> ControlledPlatformsAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
        => await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct) ? await ReadControlledAsync(c, t, ct) : NoPlatforms;

    private static async Task<IReadOnlySet<string>> ReadControlledAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        await using var query = new MySqlCommand(
            "SELECT platform_code FROM collector_app_platform_states WHERE answer_mode_control = 1;", c, t);
        var platforms = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) platforms.Add(reader.GetString(0));
        return platforms;
    }

    /// <summary>
    /// 生成一个品牌的 App 任务时用到的模式信息：品牌目标勾选了深度思考的平台（读取 site_targets 当前的取值，启用与否都读，
    /// 这样时隙冻结之后才被停用的深度目标不会被当作快速采集）与平台开关。任务生成时现读，不进入计划快照，所以快照与选择哈希不变，
    /// 配置的改动从下一个生成的时隙起生效，已生成的任务不改写。<paramref name="siteId"/> 为空（首页免费体检：从不提供深度）时
    /// 没有深度目标，只按平台开关得到 fast 或空值。
    /// </summary>
    internal static async Task<TaskModes> TaskModesAsync(MySqlConnection c, MySqlTransaction? t, Guid tenantId, Guid? siteId,
        CancellationToken ct)
    {
        if (!await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct)) return TaskModes.Unmigrated;
        var controlled = await ReadControlledAsync(c, t, ct);
        if (siteId is not { } site) return new(NoPlatforms, controlled, true);
        await using var query = new MySqlCommand("""
            SELECT engine FROM site_targets
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND provider = @provider AND answer_mode = @deep;
            """, c, t);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", site.ToString());
        query.Parameters.AddWithValue("@provider", AppChannelDefinition.Provider);
        query.Parameters.AddWithValue("@deep", AnswerModeRules.Deep);
        var deep = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) deep.Add(reader.GetString(0));
        return new(deep, controlled, true);
    }
}
