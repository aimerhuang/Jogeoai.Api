# 每日监控时刻可配置（迁移 087，单轮）

Trellis `12-16-monitoring-round-time-api`（父任务 `12-16-monitoring-round-time-config`，口径 D1–D7）建立了这项设置；2026-12-16 由 Trellis `12-16-monitoring-three-rounds-api`（父任务 `12-16-monitoring-three-rounds`，口径 S1–S7）改为**每天只有一轮监控**：设置只剩一个「每日监控时刻」，凌晨计划与 App 晚间计划退役，频率只剩 1天1次 / 3天1次 / 1周1次（见[品牌监控配置](brand-monitoring-config.md) §3 与迁移 088）。前端子任务 `12-16-monitoring-three-rounds-frontend` 另行实现。命令与结果见两个任务的 `verification.md`。

> **2026-12-24（源码与隔离库测试完成，未执行迁移 093/094，未发布）**：App 计划与网页端计划由国内平台计划取代，本文第 1–4 节已按新源码改写，见[国内平台主备渠道](platform-collection-routes.md)。094 执行前，各环境仍由 App 计划与网页端计划采集国内模型。

> 状态（2026-12-16）：**单轮版本源码完成**；构建、不连库的定向测试与隔离库定向 SQL 测试通过。本机 `jogeoai` 已于 2026-12-16 15:56 备份后按切换顺序执行（旧版 087 回滚 → 同时重建 5260 API / Worker → 新版 087 → 088），其他环境未执行，未发布，过程见 [本机状态核对](local-state-verification.md)。旧版的本机验证记录见第 9 节「历史」。

## 1. 口径

系统级设置「每日监控时刻」，存在 087 新建的单行表 `monitoring_round_settings`（`id = 1`，列 `main_local_time`、`updated_at`、`updated_by`）里，API 与 Worker 读同一份，只有系统管理员能改，作用于所有租户的系统监控计划。时刻是整分钟 `HH:mm`，默认 12:01，按各计划自己的时区解释：

| 时刻 | 默认 | 驱动的系统计划 |
| --- | --- | --- |
| 每日监控时刻 | 12:01 | 每日监控主计划 `jogeoai:auto-prompt-monitoring:v1`（转换后只含国外平台）**和**国内平台计划 `jogeoai:auto-prompt-monitoring:domestic:v1`。两者用同一个时刻，同一轮合并判断积分，不足则都跳过。 |

094 执行后，App 计划 `…:app:v1` 与网页端计划 `…:web:v1` 退役，不再采集，遗留的待处理时隙记为 `PLAN_RETIRED`；计划行保留，时刻仍随保存对齐。

已退役、不再跟随任何时刻的计划：凌晨计划 `…:night:v1`（原 00:05）、App 晚间计划 `…:app-evening:v1`（原 21:11）。它们不再新建、启用或运行，对账与 Worker 领取时停用，名称继续保留，见[品牌监控配置](brand-monitoring-config.md) §3 与 [App 渠道说明](app-channel.md)。

不受这个设置影响：免费体检、公开品牌榜、用户自建计划、即时时隙与补采时隙。

**校验**（`MonitoringRoundTimes.Validate`）：只要求整分钟（087 另有 CHECK `ck_monitoring_round_settings_minutes` 保证秒为 0）。原来的「凌晨 < 主轮 < 晚间、相邻至少 60 分钟、晚间不晚于 23:00」随两个附属轮次一起删除。库里的值被手写 SQL 改成带秒时，所有读取按默认值处理。

**租户不能改系统计划的时刻**（D6）：`PATCH /api/v1/collection-schedules/{id}` 对主计划传入与现值不同的 `localTime` 返回 400 `SYSTEM_SCHEDULE_TIME_LOCKED`；传入与现值相同视为未修改，时区与启停照旧可改。国内平台计划只能改启停；品牌有主计划时它跟随主计划，直接修改返回 409 `SCHEDULE_FOLLOWS_MAIN`。已退役的凌晨 / App 晚间计划任何字段都不能改（400 `INVALID_SCHEDULE`）。

## 2. 接口与错误码

后台（系统管理员；权限校验在任何读写之前）：

- `GET /api/v1/admin/system-settings/monitoring-round-times` → `mainLocalTime`、`updatedAt`、`updatedBy`、`updatedByName`、`defaults`（`{ mainLocalTime: "12:01" }`）。原来的 `nightLocalTime`、`appEveningLocalTime`、`constraints`（`minGapMinutes`、`latestEveningLocalTime`）已从契约删除（087 未发布，直接修改）。
- `PUT` 同一路径，请求 `{ mainLocalTime, expectedUpdatedAt?, reason? }` → 200 `{ settings, alignedPlanCount, adjustedTaskCount }`。旧页面多传的 `nightLocalTime` / `appEveningLocalTime` 被忽略。`expectedUpdatedAt` 省略时不检查并发；`reason` 写入审计。

| 情况 | 返回 |
| --- | --- |
| 未登录 / 非系统管理员 | 401 `AUTHENTICATION_REQUIRED` / 403 `ADMIN_REQUIRED` |
| 请求体为空 | 400 `INVALID_REQUEST` |
| `mainLocalTime` 缺失、不是 `HH:mm` 或不是整分钟 | 400 `MONITORING_ROUND_TIMES_INVALID` |
| `reason` 超过 500 字符 | 400 `INVALID_REASON` |
| `expectedUpdatedAt` 与当前最后修改时间不一致（按微秒比较） | 409 `MONITORING_ROUND_TIMES_CONFLICT` |
| 保存与采集计划事务死锁（1213）且重试一次仍失败，或等计划行锁超时（1205） | 409 `MONITORING_ROUND_TIMES_CONFLICT`（未做任何修改，可重试） |
| 未执行 087 | 503 `MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED` |

提交值与现值相同时返回 200、`alignedPlanCount = adjustedTaskCount = 0`，不写设置行、不写审计。

租户只读：`GET /api/v1/monitoring/round-times` → `{ mainLocalTime }`。任何已登录会话可读（未登录 401），系统管理员只读视角下可读；未迁移时返回默认值；值最多缓存 30 秒。供前端显示「每天 / 每 3 天 / 每周 HH:mm」一类文案。

审计：实际变化时在同一事务写一条 072 审计，动作 `monitoring_round_times.update`，目标类型 `feature_flag`，目标 ID `monitoring_round_times`；before 是 `{ mainLocalTime }`，after 是 `{ mainLocalTime, alignedPlanCount, adjustedTaskCount }`。

## 3. 保存时做什么

一个事务（READ COMMITTED，所有影响结果的读都是加锁读）：

1. 锁设置行（`FOR UPDATE`），核对 `expectedUpdatedAt`，值未变直接提交返回。
2. **对齐计划**：所有租户的主计划、国内平台计划、App 计划与网页端计划（含停用的）按 id `FOR UPDATE`，`local_time` 改为新时刻，`version + 1`，每批 500 行。凌晨计划与 App 晚间计划不对齐。
   - `next_slot_at` 的重算规则：**保留 `next_slot_at` 在计划时区下的本地日期，换成新时刻**。今天还没跑 → 今天新时刻（已过则 Worker 立即补跑这一次，时隙键仍是今天）；今天已跑 → 明天新时刻。同一计划同一本地日期不会多出一个常规时隙。
   - `next_slot_at` 为空（停用）的只改时刻；该日期在新时刻没有有效当地时间时退回「现在之后的第一个新时刻」；计划时区无法解析时 `next_slot_at` 保持原值。
3. **在途截止**（D4）：
   - 先锁已退役的 App 晚间计划行（`FOR UPDATE`；退役前留下的晚间时隙可能在发布当天展开）。
   - 范围：国内平台计划的两种渠道任务、App 计划与（已退役的）App 晚间计划的 App 任务、网页端计划的网页任务，截止还没到的，**不看任务状态**（覆盖判断不看状态，只移未结束任务会造成「改早丢轮」）。
   - 国内平台计划的任务和全部网页任务在轮次前 30 分钟截止：先加回 30 分钟再与旧时刻比较，移动后仍提前 30 分钟。轮次前最后 30 分钟内，它们已截止但轮次还没开始，也一并移动；否则改晚时刻后不再算已采集，会被再采一次、再扣一次积分。
   - 规则：截止换算到计划时区后**正好等于其本地日期的旧时刻** → 同一日期的新时刻；其他截止不动，包括旧 21:11 晚间截止（按原截止结束）。`next_attempt_at` 等于原截止的一并移动。`visibility_runs.selection_snapshot.$.app.deadlineAt` 只是运行审计，不改。
4. 写设置行、写审计、提交。提交后本进程缓存立即失效；其他进程的展示类读取最多 30 秒后看到新值。写计划、决定截止和覆盖的路径都在事务内直接读表。

## 4. 运行时如何使用这个时刻

- 新建的主计划、国内平台计划用当前设置（事务内 `FOR SHARE` 读取）；已有计划按自己行上的 `local_time` 推下一个时隙。
- 国内平台每天只有一个常规时隙：截止 = 该频率下一个到期的时刻（1天1次 次日、3天1次 3 天后、1周1次 7 天后）再提前 30 分钟；即时时隙与补采沿用同一截止。
- 国内平台的截止、覆盖、整轮预留、同轮合并积分检查、采集完成度在时隙 / 查询内读取当前设置；合并积分跳过说明里的时刻取本时隙键的实际时刻。
- 预估（下一轮时刻，`nextSlotKind` 恒为 `main`）、租户只读接口用 30 秒缓存值。
- 主备设置按轮次时刻取生效版本，所以改时刻也会影响即时采集和补采取哪一版设置，见[国内平台主备渠道](platform-collection-routes.md) §2。
- 不按固定时刻识别时隙：即时时隙只认 15 位键，13 位键一律是常规时隙（历史 `T0911` / `T1201` / `T2111` 键都按常规时隙处理）。

## 5. 未迁移时

未执行 087（或 087 已回滚）时：所有采集路径按 12:01 运行；后台 GET / PUT 返回 503（PUT 的格式错误先返回 400）；租户只读接口返回默认值。

## 6. 并发

- 锁顺序：保存是「设置行 → 系统计划行（按 id）→ App 晚间计划行 → 任务行」，不锁站点；新建计划是「站点 → 设置行（`FOR SHARE`）→ 计划行」，两者不成环。
- `collection_schedules.name` 没有索引，保存时按名称扫描计划是全表 `FOR UPDATE`，会排在任何持有计划行锁的事务之后。
- 死锁 1213：整体重试一次，再失败返回 409；锁等待超时 1205：返回 409。两种情况事务都回滚。

## 7. 发布顺序（单轮版本，未执行）

与迁移 088 一起发布，完整顺序见[品牌监控配置](brand-monitoring-config.md) §6「迁移 088」：

1. 在目标库执行只读核对（发布前、最迟首次修改时刻之前）：

   ```sql
   -- App 计划下 13 位且不是 1201 / 2111 / 0911 的时隙键：应为 0 行，否则不能按键长度判断即时时隙
   SELECT p.name, s.local_slot_key FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
   WHERE p.name IN ('jogeoai:auto-prompt-monitoring:app:v1','jogeoai:auto-prompt-monitoring:app-evening:v1')
     AND LENGTH(s.local_slot_key) = 13 AND RIGHT(s.local_slot_key, 4) NOT IN ('1201','2111','0911');
   -- 系统计划时刻分布与当前设置
   SELECT name, local_time, enabled, COUNT(*) FROM collection_schedules WHERE name LIKE 'jogeoai:auto-prompt-monitoring:%' GROUP BY 1, 2, 3;
   SELECT * FROM monitoring_round_settings;
   ```

2. 执行 [087](../db/migrations/087_monitoring_round_times.sql)：应用账号即可，mysql 客户端加 `--default-character-set=utf8mb4`；前置 005，可重放。
   - **已执行旧版（三个时刻）087 的库**（例如本机 `jogeoai`）：先备份；确认三个时刻都是 12:01 / 00:05 / 21:11（不是时先在旧版后台改回默认）；执行 [087 回滚脚本](../db/migrations/rollback/087_monitoring_round_times_rollback.sql)（它兼容旧版三列表，任一时刻不是默认值时拒绝）。表删除后旧版与新版代码都按默认时刻运行。**不要在旧版 API / Worker 仍在运行时执行新版 087**：旧代码按三列读表，读新版单列表会报未知列错误（1054，不是按默认值降级）。所以这类库的顺序是「回滚旧版 087 → 第 3 步同时发布新版 API / Worker → 执行新版 087」。
3. **同时**发布 API 与 Worker。
4. 用 root 执行 088。
5. 发布前端（`/admin/system-settings` 改为单字段「每日监控时刻」与租户侧时刻文案）。

## 8. 回滚

1. 先在后台把每日监控时刻改回 **12:01**（保存会同时把系统计划与在途截止对齐回默认时刻）。
2. 再回退代码（前端，然后同时回退 API / Worker）。需要回滚 088 时，必须在回退 API 之前执行 088 回滚，见[品牌监控配置](brand-monitoring-config.md) §7。
3. 最后可执行 [087 回滚脚本](../db/migrations/rollback/087_monitoring_round_times_rollback.sql)（应用账号、utf8mb4，可重放）。时刻不是 12:01 时脚本以 `087 rollback refused: set the monitoring round time back to 12:01 first`（SQLSTATE 45000）拒绝执行。

## 9. 已验证与未验证

单轮版本（2026-12-16，详见 `.trellis/tasks/12-16-monitoring-three-rounds-api/verification.md`）：

- 已验证：`dotnet build Jogeoai.slnx` 0 错误；隔离库上新版 087 执行 / 重放 / 回滚 / 再执行，旧版三列表上回滚脚本按凌晨 / 晚间时刻拒绝、改回默认后删除，再执行新版 087；`MonitoringRoundSettingsSqlTests` 8 项（单独运行）、`MonitoringRoundTimesTests`、`MonitoringRoundTimesApiTests` 等定向测试通过。
- 本机（2026-12-16 15:56）：按第 7 节顺序切换完成，健康检查、未登录 401、OpenAPI 只剩 `mainLocalTime`。未验证：单轮代码下的真实 Worker 轮次、管理员会话下的真实保存与页面、其他环境；1205 分支没有专门测试。

历史（旧版三个时刻，2026-12-16 上午，已被单轮版本替代）：本机 `jogeoai` 于 11:43 备份（`.backups/jogeoai-db-pre-087-20261216-114317.sql.gz`）后执行旧版 087，11:44 同时重建 5260 的 API / Worker（回滚镜像 `pre-087-20261216`），真实接口与一次主轮 12:01→12:31→12:01 往返已核对，详见 [本机状态核对](local-state-verification.md) 与归档任务 `12-16-monitoring-round-time-api`。

平台口径（2026-12-24）：隔离库上验证了国内平台计划随时刻对齐，两个渠道的截止移动后仍提前 30 分钟，以及轮次前 30 分钟内改时刻不会重复采集。最后一项是发布与回滚演练中发现并修复的。未验证：真实环境修改时刻。

## 10. 已知小问题

- 截止改晚后，App 任务在原截止前 60 秒写下的 `last_block_reason` 不会被清除，到新截止时仍按这个旧原因记未采集原因码（影响小，未处理）。
- 保存时的计划扫描没有索引（见第 6 节），系统计划在千级时可接受。
