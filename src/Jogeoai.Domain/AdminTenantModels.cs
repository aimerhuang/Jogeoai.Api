namespace Jogeoai.Domain;

/// <summary>后台租户列表的查询条件；省略的条件不过滤，各条件可以组合使用。</summary>
/// <param name="Q">租户名包含匹配，不区分大小写，最多 200 个字符；空串等同于不筛选。</param>
/// <param name="TenantId">租户标识精确匹配。</param>
/// <param name="MemberEmail">成员邮箱精确匹配（不区分大小写）：返回该邮箱对应用户所属的全部租户，包括成员关系已停用的。</param>
/// <param name="Status">租户状态：active（正常）或 frozen（已冻结）。</param>
/// <param name="PlanCode">生效套餐编码；付费套餐已到期但尚未被降级的按 free_trial 匹配。</param>
/// <param name="Expiry">到期筛选：expired（付费套餐到期后尚未续费）或 expiring（付费套餐未到期，且在 <paramref name="ExpiringWithinDays"/> 天内到期）。</param>
/// <param name="ExpiringWithinDays">即将到期的天数窗口，1–90，默认 7；只在 <paramref name="Expiry"/> 为 expiring 时生效。</param>
/// <param name="AppChannelOpen">是否开放 App 渠道（按 API 进程当前的 App 开放名单判断）。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminTenantListQuery(string? Q = null, Guid? TenantId = null, string? MemberEmail = null,
    string? Status = null, string? PlanCode = null, string? Expiry = null, int? ExpiringWithinDays = null,
    bool? AppChannelOpen = null, string? Cursor = null, int? Limit = null);

/// <summary>后台租户列表分页（按创建时间倒序，同一时间按租户标识倒序）。</summary>
/// <param name="Items">本页租户。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminTenantPage(IReadOnlyList<AdminTenantListItem> Items, string? NextCursor);

/// <summary>后台租户列表中的一行。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="Name">租户名称。</param>
/// <param name="Status">租户状态：active（正常）或 frozen（已冻结）；历史数据可能出现其他值。</param>
/// <param name="IsSystem">是否为内部流程使用的系统租户（首页免费体检、网页采集验证题）；系统租户不能冻结，也不能做成员操作。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="Owner">所有者：最早加入的 active owner；没有时为空。</param>
/// <param name="Plan">当前生效套餐；没有订阅记录的租户（目前只有系统租户）为空。</param>
/// <param name="AvailableCredits">可用积分。</param>
/// <param name="ReservedCredits">预占中的积分。</param>
/// <param name="Brands">活跃品牌数与上限；上限为空表示不限。</param>
/// <param name="Prompts">活跃提问数（启用、未归档且所属品牌 active）与上限；上限为空表示不限。</param>
/// <param name="Members">成员数（active 与 invited）与上限；上限为空表示不限。</param>
/// <param name="ChecksLast7Days">最近 7×24 小时内创建的检测数，不分状态和渠道，包含立即采集与补采。</param>
/// <param name="AppChannelOpen">是否开放 App 渠道。</param>
public sealed record AdminTenantListItem(Guid TenantId, string Name, string Status, bool IsSystem, DateTimeOffset CreatedAt,
    AdminTenantOwnerView? Owner, AdminTenantPlanView? Plan, decimal AvailableCredits, decimal ReservedCredits,
    UsageItem Brands, UsageItem Prompts, UsageItem Members, long ChecksLast7Days, bool AppChannelOpen);

/// <summary>租户所有者摘要。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Email">注册邮箱（规范化后的小写形式）。</param>
/// <param name="DisplayName">显示名；未设置时为空。</param>
public sealed record AdminTenantOwnerView(Guid UserId, string Email, string? DisplayName);

/// <summary>租户当前生效套餐摘要。</summary>
/// <param name="Code">生效套餐编码；付费套餐已到期但尚未被降级时为 free_trial。</param>
/// <param name="Name">生效套餐名称。</param>
/// <param name="ExpiresAt">到期时间（UTC）；免费体验版或已到期时为空。</param>
/// <param name="ExpiryState">到期状态：none（未到期也不在即将到期的窗口内，或免费体验版）、expiring（付费套餐未到期，且在即将到期的天数窗口内到期）、expired（付费套餐到期后尚未续费）之一；口径与列表的到期筛选相同。</param>
public sealed record AdminTenantPlanView(string Code, string Name, DateTimeOffset? ExpiresAt, string ExpiryState);

/// <summary>后台租户详情：基础信息、成员、订阅与配额、积分、旗下品牌和已开启的特性。</summary>
/// <param name="Tenant">基础信息；冻结中的租户带本次冻结的时间、原因和操作人。</param>
/// <param name="Members">成员列表（最多 200 条）与总数。</param>
/// <param name="Subscription">订阅与配额，内容与后台订阅接口相同；没有订阅记录的租户为空。</param>
/// <param name="Credits">积分账户概况与最近账本记录。</param>
/// <param name="Brands">旗下品牌（最多 200 条）与总数。</param>
/// <param name="Features">已开启的特性（只读）。</param>
public sealed record AdminTenantDetailView(AdminTenantBaseView Tenant, AdminTenantMembersView Members,
    AdminTenantSubscriptionView? Subscription, AdminTenantCreditsView Credits, AdminTenantBrandsView Brands,
    AdminTenantFeaturesView Features);

/// <summary>租户基础信息。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="Name">租户名称。</param>
/// <param name="Status">租户状态：active（正常）或 frozen（已冻结）；历史数据可能出现其他值。</param>
/// <param name="IsSystem">是否为内部流程使用的系统租户。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最近更新时间（UTC）。</param>
/// <param name="Freeze">本次冻结的信息；租户未冻结、或后台审计表（迁移 072）未执行时为空。</param>
public sealed record AdminTenantBaseView(Guid TenantId, string Name, string Status, bool IsSystem,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, AdminTenantFreezeView? Freeze);

/// <summary>租户本次冻结的信息（取自最近一条冻结审计记录）。</summary>
/// <param name="FrozenAt">冻结时间（UTC）。</param>
/// <param name="Reason">冻结原因；只在后台返回，不向租户侧返回。</param>
/// <param name="ActorUserId">执行冻结的系统管理员用户标识。</param>
/// <param name="ActorEmail">操作人邮箱；用户已删除时为空。</param>
/// <param name="ActorDisplayName">操作人显示名；用户已删除或未设置时为空。</param>
public sealed record AdminTenantFreezeView(DateTimeOffset FrozenAt, string? Reason, Guid ActorUserId,
    string? ActorEmail, string? ActorDisplayName);

/// <summary>租户成员列表。</summary>
/// <param name="Items">成员：所有状态都列出，owner 在前，其余按加入时间；最多 200 条。</param>
/// <param name="Total">成员总数（可能大于 <paramref name="Items"/> 的条数）。</param>
public sealed record AdminTenantMembersView(IReadOnlyList<AdminTenantMemberView> Items, int Total);

/// <summary>租户的一名成员。</summary>
/// <param name="UserId">用户标识。</param>
/// <param name="Email">注册邮箱（规范化后的小写形式）。</param>
/// <param name="DisplayName">显示名；未设置时为空。</param>
/// <param name="UserStatus">账号状态：active（启用）、disabled（已禁用）、pending（待激活）之一。</param>
/// <param name="Role">成员角色：owner、admin、member、viewer 之一。</param>
/// <param name="Status">成员状态：active、invited、suspended 之一。</param>
/// <param name="JoinedAt">加入时间（UTC）。</param>
public sealed record AdminTenantMemberView(Guid UserId, string Email, string? DisplayName, string UserStatus,
    string Role, string Status, DateTimeOffset JoinedAt);

/// <summary>租户积分账户概况。</summary>
/// <param name="Available">可用积分。</param>
/// <param name="Reserved">预占中的积分。</param>
/// <param name="LifetimeGranted">累计入账。</param>
/// <param name="LifetimeCaptured">累计结算。</param>
/// <param name="RecentEntries">最近 10 条账本记录（时间倒序）。</param>
public sealed record AdminTenantCreditsView(decimal Available, decimal Reserved, decimal LifetimeGranted,
    decimal LifetimeCaptured, IReadOnlyList<AdminTenantLedgerEntryView> RecentEntries);

/// <summary>一条积分账本记录。</summary>
/// <param name="Id">账本记录标识。</param>
/// <param name="EntryType">记录类型：grant（入账）、reserve（预占）、capture（结算）、release（释放）、reversal（冲正）、expire（周期清零）之一。</param>
/// <param name="Amount">数额。</param>
/// <param name="BalanceAfter">记账后的可用余额。</param>
/// <param name="Reason">原因；未填写时为空。</param>
/// <param name="CreatedAt">记账时间（UTC）。</param>
public sealed record AdminTenantLedgerEntryView(Guid Id, string EntryType, decimal Amount, decimal BalanceAfter,
    string? Reason, DateTimeOffset CreatedAt);

/// <summary>租户旗下品牌列表。</summary>
/// <param name="Items">品牌：含已归档，按创建时间升序；最多 200 条。</param>
/// <param name="Total">品牌总数（可能大于 <paramref name="Items"/> 的条数）。</param>
public sealed record AdminTenantBrandsView(IReadOnlyList<AdminTenantBrandView> Items, int Total);

/// <summary>租户旗下的一个品牌。</summary>
/// <param name="SiteId">品牌标识。</param>
/// <param name="Name">品牌名称。</param>
/// <param name="Host">主域名；未填写时为空。</param>
/// <param name="Status">品牌状态：active 或 archived。</param>
/// <param name="ActivePrompts">活跃提问数（启用且未归档）。</param>
/// <param name="EnabledTargets">启用的监控目标数（配置值，不扣除被全局开关隐藏或因 App 渠道未开放而不生效的目标）。</param>
/// <param name="MonitoringState">每日监控状态：enabled（开启）、paused（已暂停）、none（未建立）之一。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
public sealed record AdminTenantBrandView(Guid SiteId, string Name, string? Host, string Status, int ActivePrompts,
    int EnabledTargets, string MonitoringState, DateTimeOffset CreatedAt);

/// <summary>租户已开启的特性（只读）。全局开关（模型显示、采集渠道）不分租户，不在这里重复。</summary>
/// <param name="PlanFeatures">生效套餐的功能标记；没有订阅记录的租户为空。</param>
/// <param name="AppChannelOpen">App 渠道是否对该租户开放。</param>
/// <param name="IsFreeCheckTenant">是否为首页免费体检使用的内部租户。</param>
/// <param name="ActiveMcpTokenCount">有效 MCP 访问令牌数量（未吊销且未过期）。</param>
public sealed record AdminTenantFeaturesView(PlanFeaturesView? PlanFeatures, bool AppChannelOpen,
    bool IsFreeCheckTenant, int ActiveMcpTokenCount);

/// <summary>冻结或恢复租户的请求。</summary>
/// <param name="Status">目标状态：active（恢复）或 frozen（冻结）；缺失或其他值返回 400 INVALID_STATUS。</param>
/// <param name="Reason">操作原因（必填），去掉首尾空白后 1–500 字符；缺失、全空白或超长返回 400 INVALID_REASON。</param>
public sealed record AdminTenantStatusRequest(string? Status, string? Reason);

/// <summary>调整成员角色或状态的请求；<paramref name="Role"/> 与 <paramref name="Status"/> 恰好给一个，否则返回 400 INVALID_MEMBER_UPDATE。</summary>
/// <param name="Role">新角色：owner、admin、member、viewer 之一；其他值返回 400 INVALID_ROLE。</param>
/// <param name="Status">新状态：active（恢复）或 suspended（停用）；其他值返回 400 INVALID_STATUS。</param>
/// <param name="Reason">操作原因（必填），去掉首尾空白后 1–500 字符；缺失、全空白或超长返回 400 INVALID_REASON。</param>
/// <param name="AllowExceedMemberLimit">恢复成员时是否允许超出生效套餐的成员上限；默认不允许，超出时返回 409 PLAN_LIMIT_EXCEEDED。</param>
public sealed record AdminTenantMemberUpdateRequest(string? Role, string? Status, string? Reason,
    bool AllowExceedMemberLimit = false);

/// <summary>把已有注册用户加入租户的请求；<paramref name="UserId"/> 与 <paramref name="Email"/> 恰好给一个，否则返回 400 INVALID_MEMBER_TARGET。</summary>
/// <param name="UserId">目标用户标识。</param>
/// <param name="Email">目标用户的注册邮箱（不区分大小写）。</param>
/// <param name="Role">成员角色：owner、admin、member、viewer 之一；缺失或其他值返回 400 INVALID_ROLE。</param>
/// <param name="Reason">操作原因（必填），去掉首尾空白后 1–500 字符；缺失、全空白或超长返回 400 INVALID_REASON。</param>
/// <param name="AllowExceedMemberLimit">是否允许超出生效套餐的成员上限；默认不允许，超出时返回 409 PLAN_LIMIT_EXCEEDED。</param>
public sealed record AdminTenantMemberAddRequest(Guid? UserId, string? Email, string? Role, string? Reason,
    bool AllowExceedMemberLimit = false);

/// <summary>冻结 / 恢复租户的结果。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="Status">操作后的租户状态：active 或 frozen。</param>
/// <param name="Changed">是否实际发生变化；提交与当前相同的状态时为 false（不做任何改动，不写审计）。</param>
public sealed record AdminTenantStatusResult(Guid TenantId, string Status, bool Changed);

/// <summary>调整成员或加入成员的结果。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="UserId">成员的用户标识。</param>
/// <param name="Role">操作后的成员角色：owner、admin、member、viewer 之一。</param>
/// <param name="Status">操作后的成员状态：active、suspended，或保持原样的 invited（对待加入的成员改角色，或提交与当前相同的值时）。</param>
/// <param name="Changed">是否实际发生变化；提交与当前相同的值时为 false（不做任何改动，不写审计）。</param>
/// <param name="RevokedMcpTokenCount">本次吊销的该用户在这个租户创建的有效 MCP 访问令牌数（只有停用成员会吊销）。</param>
/// <param name="MemberLimitExceeded">操作后成员数是否超过生效套餐的成员上限（只有声明允许超限的加入或恢复才可能为 true）。</param>
public sealed record AdminTenantMemberResult(Guid TenantId, Guid UserId, string Role, string Status, bool Changed,
    int RevokedMcpTokenCount, bool MemberLimitExceeded);

/// <summary>后台品牌目录的查询条件；省略的条件不过滤，各条件可以组合使用。</summary>
/// <param name="Q">品牌名或主域名包含匹配，不区分大小写，最多 200 个字符；不搜索别名和附加域名。</param>
/// <param name="TenantId">所属租户精确匹配。</param>
/// <param name="Status">品牌状态：active 或 archived。</param>
/// <param name="MonitoringEnabled">每日监控是否开启：true 只返回开启的品牌，false 返回已暂停或从未建立的品牌。</param>
/// <param name="HasFailure24h">最近 24 小时内是否有检测失败或未采集。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record AdminSiteListQuery(string? Q = null, Guid? TenantId = null, string? Status = null,
    bool? MonitoringEnabled = null, bool? HasFailure24h = null, string? Cursor = null, int? Limit = null);

/// <summary>后台品牌目录分页（按品牌创建时间倒序，同一时间按品牌标识倒序）。</summary>
/// <param name="Items">本页品牌。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record AdminSitePage(IReadOnlyList<AdminSiteListItem> Items, string? NextCursor);

/// <summary>后台品牌目录中的一行。已删除租户的品牌不出现；冻结租户的品牌照常出现。</summary>
/// <param name="SiteId">品牌标识。</param>
/// <param name="Name">品牌名称。</param>
/// <param name="Host">主域名；未填写时为空。</param>
/// <param name="Status">品牌状态：active 或 archived。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="TenantId">所属租户标识。</param>
/// <param name="TenantName">所属租户名称。</param>
/// <param name="TenantStatus">所属租户状态：active（正常）或 frozen（已冻结）；历史数据可能出现其他值。</param>
/// <param name="ActivePrompts">活跃提问数（启用且未归档）。</param>
/// <param name="EnabledTargets">启用的监控目标数（配置值，不扣除被全局开关隐藏或因 App 渠道未开放而不生效的目标）。</param>
/// <param name="MonitoringState">每日监控状态：enabled（开启）、paused（已暂停）、none（未建立）之一。</param>
/// <param name="LastCollectedAt">最近一条成功检测的完成时间（UTC）；没有时为空。</param>
/// <param name="Today">今日检测数（北京时间自然日），与租户侧「任务透视」同口径；不套用模型显示开关。</param>
/// <param name="HasFailure24h">最近 24 小时内是否有检测失败（failed）或未采集（cancelled）；之后补采成功不会让它变回否。</param>
public sealed record AdminSiteListItem(Guid SiteId, string Name, string? Host, string Status, DateTimeOffset CreatedAt,
    Guid TenantId, string TenantName, string TenantStatus, int ActivePrompts, int EnabledTargets, string MonitoringState,
    DateTimeOffset? LastCollectedAt, AdminSiteTodayChecksView Today, bool HasFailure24h);

/// <summary>品牌的今日检测数（北京时间自然日）。</summary>
/// <param name="Completed">今日完成：今日采集成功的检测，按完成时间归日。</param>
/// <param name="Queued">排队中：当前值，不分哪天创建。</param>
/// <param name="Running">执行中：当前值，不分哪天创建。</param>
/// <param name="Failed">今日失败（failed）：按完成时间归日，没有完成时间的按创建时间。</param>
/// <param name="NotCollected">今日未采集（cancelled）：按完成时间归日，没有完成时间的按创建时间。</param>
public sealed record AdminSiteTodayChecksView(long Completed, long Queued, long Running, long Failed, long NotCollected);
