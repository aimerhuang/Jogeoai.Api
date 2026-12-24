namespace Jogeoai.Domain;

/// <summary>
/// 国内官方接口、国内原生 App、Cloro 安卓移动网页和国内大模型网页端（迁移 091）的全局开关。与模型可见性叠加，控制新采集、配置可见性及指标统计。
/// </summary>
public static class CollectionChannelRules
{
    /// <summary>写入试图新启用已关闭渠道的目标（站点目标、提问平台范围、团队默认单元格、手动运行只选了该渠道）：400。</summary>
    public const string DisabledCode = "CHANNEL_DISABLED";

    /// <summary>管理接口里的渠道不存在或不可开关：404。</summary>
    public const string ChannelNotFoundCode = "CHANNEL_NOT_FOUND";

    /// <summary>管理接口带的 expectedUpdatedAt 与当前最后修改时间不一致：409。</summary>
    public const string VersionConflictCode = "COLLECTION_CHANNEL_CONFLICT";

    /// <summary>迁移 060 未执行时管理接口返回的错误码（503）；其余读取视同所有渠道都开启。</summary>
    public const string SchemaNotMigratedCode = "COLLECTION_CHANNEL_SCHEMA_NOT_MIGRATED";

    /// <summary>迁移 091 未执行（开关表的渠道约束还不允许 web）时写入「网页采集」开关返回的错误码（503）；列表不返回该开关，读取按关闭。</summary>
    public const string WebSchemaNotMigratedCode = "WEB_CHANNEL_SCHEMA_NOT_MIGRATED";

    /// <summary>时隙说明码（非错误）：已关闭渠道的目标被剔除，其余目标照常采集，时隙状态为 completed。</summary>
    public const string TargetsSkippedCode = "CHANNEL_TARGETS_SKIPPED";

    /// <summary>可开关的渠道，按后台展示顺序。</summary>
    public static IReadOnlyList<CollectionChannelSwitch> Switchable { get; } =
        [CollectionChannelSwitch.Api, CollectionChannelSwitch.App, CollectionChannelSwitch.CloroAndroid, CollectionChannelSwitch.Web];

    /// <summary>
    /// 开关表（迁移 060）已存在但缺少该渠道的行时的有效状态：「国内 API 提问」按关闭（2026-12-15 决定，新环境默认不可用），
    /// 「网页采集」按关闭（2026-12-21 决定，091 写入关闭行；未执行 091 时也没有该行，所以网页端不显示、不排程），
    /// 「App 采集」与「Cloro 手机 App（安卓）」按开启。表不存在（未执行 060 或已回滚）时不适用本规则，所有渠道视同开启。
    /// </summary>
    /// <param name="channel">渠道。</param>
    public static bool EnabledWhenMissing(CollectionChannelSwitch channel) => channel switch
    {
        CollectionChannelSwitch.Api => false,
        CollectionChannelSwitch.App => true,
        CollectionChannelSwitch.CloroAndroid => true,
        CollectionChannelSwitch.Web => false,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>是否为已注册的全局开关。</summary>
    /// <param name="channel">渠道。</param>
    public static bool IsSwitchable(CollectionChannelSwitch channel) => Switchable.Contains(channel);

    /// <summary>渠道的存储代码（collection_channel_switches.channel）：api、app、cloro_android、web。</summary>
    /// <param name="channel">渠道。</param>
    public static string Code(CollectionChannelSwitch channel) => channel switch
    {
        CollectionChannelSwitch.Api => "api",
        CollectionChannelSwitch.App => "app",
        CollectionChannelSwitch.CloroAndroid => "cloro_android",
        CollectionChannelSwitch.Web => "web",
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>按代码解析可开关的渠道（忽略首尾空白与大小写）：api、app、cloro_android、web；未知代码返回 false。</summary>
    /// <param name="code">渠道代码。</param>
    /// <param name="channel">解析出的渠道。</param>
    public static bool TryParseSwitchable(string? code, out CollectionChannelSwitch channel)
    {
        switch (code?.Trim().ToLowerInvariant())
        {
            case "api": channel = CollectionChannelSwitch.Api; return true;
            case "app": channel = CollectionChannelSwitch.App; return true;
            case "cloro_android": channel = CollectionChannelSwitch.CloroAndroid; return true;
            case "web": channel = CollectionChannelSwitch.Web; return true;
            default: channel = default; return false;
        }
    }

    /// <summary>采集开关的中文显示名。</summary>
    /// <param name="channel">渠道。</param>
    public static string DisplayName(CollectionChannelSwitch channel) => channel switch
    {
        CollectionChannelSwitch.Api => "国内 API 提问",
        CollectionChannelSwitch.App => "App 采集",
        CollectionChannelSwitch.CloroAndroid => "Cloro 手机 App（安卓）",
        CollectionChannelSwitch.Web => WebChannelDefinition.DisplayName,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>渠道的中文说明（后台卡片的副标题）。</summary>
    /// <param name="channel">渠道。</param>
    public static string Description(CollectionChannelSwitch channel) => channel switch
    {
        CollectionChannelSwitch.Api => "国内平台的官方接口提问，现在只用于公开行业榜单；不影响品牌监控，也不含经 Cloro 接入的国际模型。",
        CollectionChannelSwitch.App => "在手机 App 中提问采集；关闭后以它为主的国内平台在新任务上改用备用渠道，没有备用的停采，首页免费体检同时暂停。",
        CollectionChannelSwitch.CloroAndroid => "经 Cloro 在安卓手机上访问 Google AI Overview、Google AI Mode 的移动版页面采集。",
        CollectionChannelSwitch.Web => "国内大模型网页端采集（网页节点）：豆包、DeepSeek、千问、智谱清言、Kimi、腾讯元宝、文心一言的网页版提问；关闭后以它为主的国内平台在新任务上改用备用渠道，没有备用的停采。",
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>
    /// Provider 受哪个渠道开关控制：app_collector 为 App；web_collector（国内大模型网页端）为 Web；已注册的国内官方接口 Provider（不含 Cloro）为 API；
    /// Cloro 移动网页单独受 CloroAndroid 控制；国内平台目标（domestic_platform）返回空：它能否采集由主备解析（<see cref="PlatformRouteRules"/>）
    /// 按两个渠道的开关判断，不受单个开关控制；Cloro 桌面网页、旧桌面网页采集（domestic_collector，含管理员发起的网页节点测试运行）与未注册的 Provider 返回空。
    /// </summary>
    /// <param name="provider">Provider 标识（忽略首尾空白与大小写）。</param>
    /// <param name="device">Cloro 设备；桌面为默认。</param>
    public static CollectionChannelSwitch? SwitchChannel(string? provider, string? device = null)
    {
        if (CloroDeviceRules.IsAndroid(device) && string.Equals(provider?.Trim(), "cloro", StringComparison.OrdinalIgnoreCase))
            return CollectionChannelSwitch.CloroAndroid;
        // Decided per channel when its tasks are created; never the 国内 API switch.
        if (MonitoringProviders.IsDomesticPlatform(provider)) return null;
        if (MonitoringProviders.IsApp(provider)) return CollectionChannelSwitch.App;
        if (MonitoringProviders.IsWeb(provider)) return CollectionChannelSwitch.Web;
        return AnswerProviderDefinition.TryGet(provider) is { } definition && definition != AnswerProviderDefinition.Cloro
            ? CollectionChannelSwitch.Api
            : null;
    }

    /// <summary>整组 Provider 都受此开关控制的标识；仅作用于特定设备的开关返回空。</summary>
    /// <param name="channel">渠道。</param>
    public static IReadOnlyList<string> ProvidersOf(CollectionChannelSwitch channel) => channel switch
    {
        CollectionChannelSwitch.Api => AnswerProviderDefinition.All.Where(d => d != AnswerProviderDefinition.Cloro).Select(d => d.Provider).ToArray(),
        CollectionChannelSwitch.App => [AppChannelDefinition.Provider],
        CollectionChannelSwitch.Web => [WebChannelDefinition.Provider],
        _ => [],
    };

    /// <summary>Provider 所属已关闭渠道的中文名称列表（用于错误与说明文案）。</summary>
    /// <param name="targets">目标的 Provider 和设备。</param>
    public static string DisplayNames(IEnumerable<(string? Provider, string? Device)> targets)
        => string.Join("、", targets.Select(t => SwitchChannel(t.Provider, t.Device)).OfType<CollectionChannelSwitch>().Distinct().Order().Select(DisplayName));

    /// <summary>保留未被排除的条目；没有任何条目被去掉时原样返回同一个列表实例。</summary>
    /// <param name="items">条目。</param>
    /// <param name="engine">取条目的引擎代码。</param>
    /// <param name="provider">取条目的 Provider 标识。</param>
    /// <param name="exclusion">排除判定；为空表示没有。</param>
    /// <param name="device">取条目的设备。</param>
    public static IReadOnlyList<T> Visible<T>(IReadOnlyList<T> items, Func<T, string?> engine, Func<T, string?> provider,
        CollectionExclusion? exclusion, Func<T, string?>? device = null)
    {
        if (exclusion is null || exclusion.IsEmpty || !items.Any(item => exclusion.IsExcluded(engine(item), provider(item), device?.Invoke(item)))) return items;
        return items.Where(item => !exclusion.IsExcluded(engine(item), provider(item), device?.Invoke(item))).ToArray();
    }

    /// <summary>
    /// 从冻结选择中剔除被排除的目标（规则同 <see cref="MonitoringMatrix.WithoutTargets"/>）；没有命中任何目标时原样返回同一个选择实例，
    /// 冻结快照与选择哈希逐字节不变。
    /// </summary>
    /// <param name="selection">冻结选择。</param>
    /// <param name="exclusion">排除判定；为空表示没有。</param>
    public static CollectionScheduleSelection WithoutExcluded(CollectionScheduleSelection selection, CollectionExclusion? exclusion)
        => exclusion is null || exclusion.IsEmpty ? selection : MonitoringMatrix.WithoutTargets(selection, exclusion.IsExcluded);

    /// <summary>
    /// 时隙 / 立即采集的剔除决定（先模型、后渠道）：没有命中时选择不变、没有说明；只有模型被剔除时与
    /// <see cref="ModelVisibilityRules.Trim"/> 完全一致；有渠道目标被剔除且仍有检测时附 <see cref="TargetsSkippedCode"/> 说明
    /// （同时有模型被剔除时说明文字依次拼接两段）；什么都不剩时返回 <see cref="ModelVisibilityRules.SelectionEmptyCode"/> 跳过
    /// （不提交、不预留积分）。剔除必须发生在 Provider 可用性判定之前。
    /// </summary>
    /// <param name="selection">冻结选择。</param>
    /// <param name="exclusion">排除判定；为空表示没有。</param>
    /// <param name="subject">说明里的主语（如「本时隙」）。</param>
    public static ModelSelectionTrim Trim(CollectionScheduleSelection selection, CollectionExclusion? exclusion, string subject = "本时隙")
    {
        if (exclusion is null || exclusion.IsEmpty) return new(selection, null, null, null, null);
        var byModel = ModelVisibilityRules.WithoutDisabled(selection, exclusion.DisabledEngines);
        var byChannel = exclusion.DisabledChannels.Count == 0 ? byModel
            : MonitoringMatrix.WithoutTargets(byModel, t => exclusion.IsTargetChannelDisabled(t.Provider, t.Engine, t.Device));
        var reason = exclusion.ModelReason(selection.Targets.Select(t => t.Engine));
        if (ReferenceEquals(byChannel, byModel)) return ModelVisibilityRules.Trim(selection, exclusion.DisabledEngines, subject, reason);
        var modelDropped = !ReferenceEquals(byModel, selection);
        var models = ModelVisibilityRules.DisplayNames(selection.Targets.Where(t => exclusion.IsModelDisabled(t.Engine)).Select(t => t.Engine));
        var channels = DisplayNames(byModel.Targets.Where(t => exclusion.IsTargetChannelDisabled(t.Provider, t.Engine, t.Device)).Select(t => ((string?)t.Provider, t.Device)));
        if (byChannel.Targets.Count == 0 || byChannel.PromptIds.Count == 0 || MonitoringMatrix.CountChecks(byChannel) == 0)
            return new(selection, ModelVisibilityRules.SelectionEmptyCode, modelDropped
                ? $"所选模型（{models}）{reason}、采集渠道（{channels}）已在全系统关闭，{subject}没有可采集的模型，未提交，也未预留积分。"
                : $"所选采集渠道（{channels}）已在全系统关闭，{subject}没有可采集的模型，未提交，也未预留积分。", null, null);
        var modelNote = modelDropped ? ModelVisibilityRules.Trim(selection, exclusion.DisabledEngines, subject, reason).NoteMessage : null;
        return new(byChannel, null, null, TargetsSkippedCode,
            modelNote + $"采集渠道（{channels}）已在全系统关闭，{subject}跳过该渠道的目标（未提交、未预留其积分），其余目标照常采集。");
    }

    /// <summary>
    /// 新启用被排除目标时的 400：其中任一目标的模型已停用时报 <see cref="ModelVisibilityRules.DisabledCode"/>（只列这些模型），
    /// 否则报 <see cref="PlatformConfigRules.UnavailableCode"/>（列出暂不可用的平台）。<paramref name="refused"/> 为空时返回空。
    /// </summary>
    /// <param name="refused">被拒绝的目标（引擎、Provider）。</param>
    /// <param name="exclusion">排除判定。</param>
    /// <param name="action">动作说明（如「不能新启用」）。</param>
    public static CollectorStoreException? NewlyEnabledError(IEnumerable<(string? Engine, string? Provider, string? Device)> refused, CollectionExclusion exclusion,
        string action = "不能新启用")
    {
        var items = refused.ToArray();
        if (items.Length == 0) return null;
        var models = items.Where(i => exclusion.IsModelDisabled(i.Engine)).Select(i => i.Engine).ToArray();
        if (models.Length > 0)
            return new(exclusion.ModelErrorCode(models), $"模型（{ModelVisibilityRules.DisplayNames(models)}）{exclusion.ModelReason(models)}，{action}。", 400);
        // Told to customers: the platform is not available, not which channel of it is closed (design §9.4).
        return new(PlatformConfigRules.UnavailableCode, $"平台（{ModelVisibilityRules.DisplayNames(items.Select(i => i.Engine))}）暂不可用，{action}。", 400);
    }
}
