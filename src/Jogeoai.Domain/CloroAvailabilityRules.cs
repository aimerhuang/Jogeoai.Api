namespace Jogeoai.Domain;

/// <summary>
/// 国外模型（Cloro）在服务目录里是否可用，以及不可用时的原因。目录与 key 池概览共用这里的判定，
/// 后台「模型配置」页与用户的监控配置因此显示同一状态和同一原因。
/// </summary>
public static class CloroAvailabilityRules
{
    /// <summary>Cloro 设置被停用。</summary>
    public const string Disabled = "CLORO_DISABLED";

    /// <summary>接口地址无效，或没有启用中的 key。</summary>
    public const string NotConfigured = "CLORO_NOT_CONFIGURED";

    /// <summary>有启用中的 key，但都已耗尽额度（或额度不足），且没有仅在短暂冷却中的 key。</summary>
    public const string KeysExhausted = "CLORO_KEYS_EXHAUSTED";

    /// <summary>启用中的 key 全部被判定为无效。</summary>
    public const string KeysInvalid = "CLORO_KEYS_INVALID";

    /// <summary>
    /// 只看 key 池的原因。没有启用的 key 时返回空（由设置层面的 <see cref="NotConfigured"/> 说明）；有可选 key，或有仅在
    /// 冷却期内、冷却结束即可再选的 key 时也返回空。否则全部无效为 <see cref="KeysInvalid"/>，其余为 <see cref="KeysExhausted"/>。
    /// </summary>
    /// <param name="enabledKeys">启用且未归档的 key 数。</param>
    /// <param name="availableKeys">当前可被选中的 key 数。</param>
    /// <param name="coolingKeys">启用中、未耗尽也未无效、仍在冷却期的 key 数。</param>
    /// <param name="invalidKeys">启用中、被判定为无效的 key 数。</param>
    public static CollectionTargetUnavailableReason? KeyPoolReason(int enabledKeys, int availableKeys, int coolingKeys, int invalidKeys)
    {
        if (enabledKeys <= 0 || availableKeys > 0 || coolingKeys > 0) return null;
        return invalidKeys >= enabledKeys
            ? new(KeysInvalid, "国外模型的采集凭证已失效")
            : new(KeysExhausted, "国外模型的采集额度已用完");
    }

    /// <summary>
    /// 目录里 Cloro 模型的不可用原因；返回空表示可用。依次判断：设置停用、接口地址无效或没有启用的 key、key 池原因。
    /// </summary>
    /// <param name="settingsEnabled">Cloro 设置是否启用。</param>
    /// <param name="validApiUrl">接口地址是否为合法的 http/https 绝对地址。</param>
    /// <param name="enabledKeys">启用且未归档的 key 数。</param>
    /// <param name="keyPoolReason"><see cref="KeyPoolReason"/> 的结果。</param>
    public static CollectionTargetUnavailableReason? CatalogReason(bool settingsEnabled, bool validApiUrl, int enabledKeys,
        CollectionTargetUnavailableReason? keyPoolReason)
    {
        if (!settingsEnabled) return new(Disabled, "国外模型采集已停用");
        if (!validApiUrl || enabledKeys <= 0) return new(NotConfigured, "国外模型采集尚未配置完成");
        return keyPoolReason;
    }
}
