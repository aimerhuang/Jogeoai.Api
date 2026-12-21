using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 检测的计费（design 第 7 节，总 PRD KD-23；12-14-monitoring-round-1201）：常规时隙（每日监控时刻，含已停用的 App 晚间计划停用前留下的时隙）在时隙执行时为整轮一次性预留
/// （<see cref="ReserveRunAsync"/>，每条检测一个 held 计费项）；即时时隙、补采时隙和免费体检仍在领取时为这一个检测预留一次的积分
/// （<see cref="ReserveAsync"/>，已有 held 计费项时不再预留）。结果被接受时结算，任务终态或到截止时点时释放。
/// 结算、释放和预留汇总用的是 API 监控的同一套方法（<see cref="CloroVisibilityStore"/>）。
/// <para>
/// 加锁顺序：调用方已经持有任务行的锁（绑定 → 平台 → 任务），这里再锁租户的 credit_accounts 行，之后才是检测、
/// site_analysis_state 和 Run。API 路径同样先锁账户行再锁 site_analysis_state，所以两条路径不会在这两把锁上互相等待；
/// App 的 Run、检测、计费项与 API 的不是同一批行。
/// </para>
/// </summary>
internal static class AppCreditReservations
{
    /// <summary>预留流水（credit_ledger.reason）的说明。</summary>
    internal const string ReserveReason = "App 采集预留";

    /// <summary>结算流水（credit_ledger.reason）的说明。</summary>
    internal const string CaptureReason = "App 采集已提交";

    /// <summary>网页端预留流水的说明（Trellis 12-21-web-channel-monitoring：网页端所有时隙都在展开时整批预留）。</summary>
    internal const string WebReserveReason = "网页采集预留";

    /// <summary>网页端结算流水的说明。</summary>
    internal const string WebCaptureReason = "网页采集已提交";

    /// <summary>领取时逐条预留的流水 external_reference 前缀，后接检测标识；整轮预留（API 与 App 常规时隙）是 monitoring:reserve:&lt;runId&gt;。</summary>
    internal const string ReserveReferencePrefix = "monitoring:reserve:check:";

    internal enum Outcome
    {
        /// <summary>这个检测已经有一条 held 的计费项（失败后重新排队、租约过期后再次领取）：不重复预留。</summary>
        AlreadyHeld,

        /// <summary>刚刚预留了一次的积分。</summary>
        Reserved,

        /// <summary>可用积分不够一次检测：这个任务这一次不领取。</summary>
        Insufficient,

        /// <summary>这个检测的计费项已经结算或释放过，不能再预留（不应出现）。</summary>
        Closed,
    }

    /// <summary>
    /// 为一个即将被领取的检测预留一次的积分，金额按该检测的回答模式取 <see cref="AppChannelPricing.UnitPrice(string?)"/>（快速 10、深度思考 15），
    /// 计费项记下这个金额，之后的结算与释放都按计费项自己的金额。余额条件只有一条：可用积分不少于这一次的价格，不为 API 监控留保护额（先到先用）。
    /// 余额先不加锁读一次，不够就直接返回，这样余额不足的租户的账户行不会被这次领取一直锁到提交。
    /// </summary>
    internal static async Task<Outcome> ReserveAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid runId, Guid checkId,
        CancellationToken ct)
    {
        var (tenant, check, run) = (("@tenant", (object)tenantId.ToString()), ("@check", (object)checkId.ToString()), ("@run", (object)runId.ToString()));
        var item = await QuerySingleAsync(c, t, """
            SELECT status FROM monitoring_credit_items
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND check_id = UUID_TO_BIN(@check) FOR UPDATE;
            """, ct, tenant, check);
        if (item is not null) return item[0] == "held" ? Outcome.AlreadyHeld : Outcome.Closed;

        // The check's own price (design 2.6): 15 for a deep check, 10 otherwise. Plain read; the check's answer mode never changes.
        var mode = await QuerySingleAsync(c, t, "SELECT answer_mode FROM visibility_checks WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant);",
            ct, check, tenant);
        var price = AppChannelPricing.UnitPrice(mode?[0]);
        const string balanceSql = "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant)";
        var glance = await QuerySingleAsync(c, t, balanceSql + ";", ct, tenant);
        if (glance is null)
            await ExecuteAsync(c, t, "INSERT IGNORE INTO credit_accounts (tenant_id, updated_at) VALUES (UUID_TO_BIN(@tenant), UTC_TIMESTAMP(6));", ct, tenant);
        else if (Amount(glance[0]) < price) return Outcome.Insufficient;
        var account = await QuerySingleAsync(c, t, balanceSql + " FOR UPDATE;", ct, tenant);
        if (account is null || Amount(account[0]) < price) return Outcome.Insufficient;

        await ExecuteAsync(c, t, """
            UPDATE credit_accounts
            SET available_credits = available_credits - @amount, reserved_credits = reserved_credits + @amount,
                version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, tenant, ("@amount", price));
        // One reservation per run, created by the run's first lease. Leases of one tenant are serialized by the account lock.
        var reservation = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(id) FROM monitoring_credit_reservations
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND run_id = UUID_TO_BIN(@run) FOR UPDATE;
            """, ct, tenant, run);
        var reservationId = reservation is null ? Guid.NewGuid() : Guid.Parse(reservation[0]);
        var id = ("@reservation", (object)reservationId.ToString());
        if (reservation is null)
            // estimated_credits is the whole cycle: the sum of its checks' prices (total checks × the base unit price, plus the
            // deep-thinking surcharge for every deep check of the run); unit_price stays the base price. Without a deep check
            // it is total checks × unit price, as before. held / captured / released follow the items.
            await ExecuteAsync(c, t, """
                INSERT INTO monitoring_credit_reservations
                    (id, tenant_id, site_id, run_id, unit_price, estimated_credits, held_credits, captured_credits, released_credits, status, created_at)
                SELECT UUID_TO_BIN(@reservation), tenant_id, site_id, id, @unit,
                       GREATEST(total_checks, 1) * @unit
                         + (SELECT COUNT(*) FROM visibility_checks deep WHERE deep.run_id = visibility_runs.id AND deep.answer_mode = @deep) * @surcharge,
                       0, 0, 0, 'held', UTC_TIMESTAMP(6)
                FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@run);
                """, ct, tenant, run, id, ("@unit", AppChannelPricing.UnitPrice(AnswerMode.Fast)), ("@deep", AnswerModeRules.Deep),
                ("@surcharge", AppChannelPricing.UnitPrice(AnswerMode.Deep) - AppChannelPricing.UnitPrice(AnswerMode.Fast)));
        await ExecuteAsync(c, t, """
            INSERT INTO monitoring_credit_items (id, tenant_id, site_id, reservation_id, run_id, check_id, amount, status, created_at)
            SELECT UUID_TO_BIN(@item), tenant_id, site_id, id, run_id, UUID_TO_BIN(@check), @amount, 'held', UTC_TIMESTAMP(6)
            FROM monitoring_credit_reservations WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@reservation);
            INSERT INTO credit_ledger
                (id, tenant_id, entry_type, amount, balance_after, monitoring_reservation_id, monitoring_check_id,
                 external_reference, reason, created_at)
            SELECT UUID_TO_BIN(@ledger), tenant_id, 'reserve', -@amount, available_credits, UUID_TO_BIN(@reservation), UUID_TO_BIN(@check),
                   CONCAT(@prefix, @check), @reason, UTC_TIMESTAMP(6)
            FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, tenant, check, id, ("@item", Guid.NewGuid().ToString()), ("@ledger", Guid.NewGuid().ToString()), ("@amount", price),
            ("@prefix", ReserveReferencePrefix), ("@reason", ReserveReason));
        await CloroVisibilityStore.RefreshMonitoringReservationAsync(c, t, tenantId, reservationId, ct);
        return Outcome.Reserved;
    }

    /// <summary>
    /// 结果被接受时结算这个检测的预留。返回 false 表示它没有 held 的计费项（不应出现）：什么都不结算，由调用方记录。
    /// 无论有没有计费项都先锁账户行，保持“账户 → 检测 / 分析状态 / Run”的顺序。
    /// </summary>
    internal static async Task<bool> CaptureAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid checkId, CancellationToken ct,
        string reason = CaptureReason)
    {
        await LockAccountAsync(c, t, tenantId, ct);
        var item = await QuerySingleAsync(c, t, """
            SELECT status FROM monitoring_credit_items
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND check_id = UUID_TO_BIN(@check) FOR UPDATE;
            """, ct, ("@tenant", tenantId.ToString()), ("@check", checkId.ToString()));
        if (item is null || item[0] != "held") return false;
        await CloroVisibilityStore.CaptureMonitoringItemAsync(c, t, tenantId, checkId, reason, ct);
        return true;
    }

    /// <summary>
    /// 任务终态（重试用尽）或到截止时点时释放这个检测的预留；没有 held 的计费项时什么都不做。
    /// 同样先锁账户行：之后调用方要锁检测和 site_analysis_state。
    /// </summary>
    internal static async Task ReleaseAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid checkId, string reason, CancellationToken ct)
    {
        await LockAccountAsync(c, t, tenantId, ct);
        await CloroVisibilityStore.ReleaseMonitoringItemAsync(c, t, tenantId, checkId, reason, ct);
    }

    /// <summary>
    /// 锁住租户的账户行并返回可用积分（App 常规时隙在写运行之前调用，见 <see cref="AppCollectionStore.CreateCycleRunAsync"/>）。
    /// 没有账户行时先建一行（可用 0）。之后同一事务里的 <see cref="ReserveRunAsync"/> 依赖这把锁。
    /// </summary>
    internal static async Task<decimal> LockAvailableAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, CancellationToken ct)
    {
        var tenant = ("@tenant", (object)tenantId.ToString());
        await ExecuteAsync(c, t, "INSERT IGNORE INTO credit_accounts (tenant_id, updated_at) VALUES (UUID_TO_BIN(@tenant), UTC_TIMESTAMP(6));", ct, tenant);
        var account = await QuerySingleAsync(c, t, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;", ct, tenant);
        return account is null ? 0m : Amount(account[0]);
    }

    /// <summary>
    /// 为一个 App 常规时隙的周期运行一次性预留整轮积分（12-14-monitoring-round-1201），形状与 API 的整轮预留相同：一条预留
    /// （estimated = held = <paramref name="amount"/>）、一条 reserve 流水（monitoring:reserve:&lt;runId&gt;），另为运行的每条检测写一个
    /// held 计费项，金额按检测自己的回答模式（快速 10、深度 15），合计等于 <paramref name="amount"/>。调用方已在同一事务里用
    /// <see cref="LockAvailableAsync"/> 锁住账户行并确认余额足够，且刚写入这个运行的检测。之后领取时 <see cref="ReserveAsync"/> 见到
    /// held 计费项返回 <see cref="Outcome.AlreadyHeld"/>，不再预留；结算与释放按计费项逐条进行。
    /// 网页端周期运行（常规、即时、补采时隙）同样走这里，流水说明为 <see cref="WebReserveReason"/>。
    /// </summary>
    internal static async Task ReserveRunAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, Guid runId, decimal amount,
        CancellationToken ct, string reason = ReserveReason)
    {
        var reservationId = Guid.NewGuid();
        object[] parameters = [("@tenant", tenantId.ToString()), ("@run", runId.ToString()), ("@reservation", reservationId.ToString()),
            ("@ledger", Guid.NewGuid().ToString()), ("@amount", amount), ("@unit", AppChannelPricing.UnitPrice(AnswerMode.Fast)),
            ("@deepPrice", AppChannelPricing.UnitPrice(AnswerMode.Deep)), ("@deep", AnswerModeRules.Deep), ("@reason", reason)];
        await ExecuteAsync(c, t, """
            UPDATE credit_accounts
            SET available_credits = available_credits - @amount, reserved_credits = reserved_credits + @amount,
                version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            INSERT INTO monitoring_credit_reservations
                (id, tenant_id, site_id, run_id, unit_price, estimated_credits, held_credits, captured_credits, released_credits, status, created_at)
            SELECT UUID_TO_BIN(@reservation), tenant_id, site_id, id, @unit, @amount, @amount, 0, 0, 'held', UTC_TIMESTAMP(6)
            FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@run);
            INSERT INTO monitoring_credit_items (id, tenant_id, site_id, reservation_id, run_id, check_id, amount, status, created_at)
            SELECT UUID_TO_BIN(UUID()), chk.tenant_id, chk.site_id, UUID_TO_BIN(@reservation), chk.run_id, chk.id,
                   CASE WHEN chk.answer_mode = @deep THEN @deepPrice ELSE @unit END, 'held', UTC_TIMESTAMP(6)
            FROM visibility_checks chk WHERE chk.tenant_id = UUID_TO_BIN(@tenant) AND chk.run_id = UUID_TO_BIN(@run);
            INSERT INTO credit_ledger
                (id, tenant_id, entry_type, amount, balance_after, monitoring_reservation_id, external_reference, reason, created_at)
            SELECT UUID_TO_BIN(@ledger), tenant_id, 'reserve', -@amount, available_credits, UUID_TO_BIN(@reservation),
                   CONCAT('monitoring:reserve:', @run), @reason, UTC_TIMESTAMP(6)
            FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ct, parameters);
        await CloroVisibilityStore.RefreshMonitoringReservationAsync(c, t, tenantId, reservationId, ct);
    }

    private static Task LockAccountAsync(MySqlConnection c, MySqlTransaction t, Guid tenantId, CancellationToken ct)
        => QuerySingleAsync(c, t, "SELECT 1 FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant) FOR UPDATE;", ct,
            ("@tenant", tenantId.ToString()));

    private static decimal Amount(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);
}
