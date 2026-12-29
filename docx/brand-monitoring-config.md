# 品牌监控配置：平台 × 采集频率

> **2026-12-23 起按平台配置（源码与隔离库测试完成，未执行迁移 093/094，未发布）。** 国内平台不再分官方接口、手机 App、网页端，也没有深度思考；用哪个渠道采集由系统决定，见[国内平台主备渠道](platform-collection-routes.md)。§1、§2、§4、§5、§10 已按新源码改写。094 执行前，各环境仍按旧的分渠道方式运行。

> 对应 Trellis `11-09-brand-model-modes`，迁移 [047](../db/migrations/047_answer_mode_frequency.sql)。本文按 2026-11-09 的源码、已执行的迁移和本机真实验收编写；00:05 / 09:01 真实时隙已于 2026-11-11 核对。部署状态、已验证和未验证的事项见 [README](../README.md)「品牌监控模型配置：回答模式 × 采集频率」，命令与证据见 [verification.md](../.trellis/tasks/archive/2026-12/11-09-brand-model-modes/verification.md)。

> 2026-11-30 至 2026-12-16 曾提供五档频率（迁移 [055](../db/migrations/055_monitoring_every_three_days.sql)）。部署与回滚见 §6–7。

> **2026-12-16 起（源码完成，未发布；本机 `jogeoai` 已执行 088）：每天只有一轮监控，频率只留三档。** 「1天2次」「2天1次」取消，只剩 1天1次（默认）/ 3天1次 / 1周1次（`daily` / `every_three_days` / `weekly`），两个渠道相同；凌晨计划与 App 晚间计划退役。已保存的旧频率按 `twice_daily → daily`、`every_other_day → every_three_days` 解释，迁移 [088](../db/migrations/088_monitoring_single_round_frequency.sql) 改写数据并收紧 CHECK。对应 Trellis `12-16-monitoring-three-rounds-api`（父任务 `12-16-monitoring-three-rounds`）。现行口径见 §3、§5、§6、§7；下文其余提到「2次/天」「每2天1次」「凌晨轮 / 凌晨计划」的段落是历史记录。

## 新品牌的默认平台与首次开启

新品牌首次开启监控时，如果没有启用的平台，写入有效的团队默认配置；回退到系统基线时，启用全部可用平台，每个平台一份；频率是用户在引导里确认的那一档，没有选择时为 1天1次（见[注册引导说明](registration-onboarding.md)「首轮采集确认」）。没有任何可用平台时返回 503 `MONITORING_PROVIDER_UNAVAILABLE`。

只启用国内平台的品牌不建每日监控主计划，只建国内平台计划，并立即开始采集。引导完成接口在首次完成时会自动触发这一过程，不需要先打开「提问」页。规则细节见[团队默认配置](team-monitoring-config.md) §2。

## 目标变更与时隙排查

保存品牌目标、下发团队目标或恢复跟随时，同一 Provider、引擎和设备内一对一更换的目标键会同步迁入自定义提问范围。仅停用、多对多以及跨设备的变更保留旧范围，日志记录无法配对的组。新目标从下一次符合激活时间、频率和范围的时隙起生效。

转换（094）后主计划只含国外平台，国内平台由国内平台计划采集。时隙若剔除未配置的 Provider，将在备注中列出被剔除的 Provider 以及目标、提问、检测数。只发生 Provider 裁剪时说明码为 `PROVIDER_TARGETS_SKIPPED`；同时裁剪 Cloro 时沿用 `CLORO_TARGETS_SKIPPED`。没有可执行检测时，按原因记录为跳过。部署需同时更新 API 与 Worker，真实业务时隙须在发布后核对。

`completed` 时隙的 `skip_code` 是说明码，不表示跳过；只有 `status = skipped` 的时隙才是跳过。除上面两个和已有的 `MODEL_TARGETS_SKIPPED`、`CHANNEL_TARGETS_SKIPPED` 外，还有以下说明码，备注同样带剔除的目标数、提问数和检测数：

| 说明码 | 含义 |
|---|---|
| `MONITORING_PAIRS_SKIPPED` | 主时隙冻结时去掉了当天已立即采集过的「提问 × 平台」组合，其余照常采集。 |
| `RECOVERED_TARGETS_SKIPPED` | Worker 中断后重试，认领了上次已提交的 Run；该 Run 的目标比冻结选择少，备注列出未采集目标所属的 Provider。 |
| `APP_SELECTION_TRIMMED` | 国内平台实际生成的任务少于冻结选择，例如提问不符合国内平台的要求，或平台暂不可用。 |
| `CREDIT_PARTIAL` | 国内平台的即时采集或品牌侧补采只采了可用积分够的部分，备注列出其余条数。 |

跳过码 `PLAN_RETIRED` 表示该时隙属于已退役的 App 计划或网页计划，属于正常跳过。

冻结时就去掉的数量记在 `schedule_slots.selection_snapshot` 的 `removedAtMaterialization` 字段（`targets`、`prompts`、`checks`），只在确有剔除时写入。该字段不参与选择哈希和 Run 请求哈希，旧版本读取时忽略。

立即采集因国内 Provider 未配置而整体跳过（`TARGET_UNAVAILABLE`）时，返回里带被拦下的检测数和预估积分，不预留积分。只启用国内平台的品牌不建主计划属于正常状态，记 Information 日志。以上行为只在隔离测试库验证过。

## 1. 用户怎么用

入口：团队管理 →「大模型监控配置」（`/team/monitoring`），在顶部「配置对象」选中品牌（网址带 `?siteId=`）；品牌详情页「配置监控」直接跳到该品牌。owner / admin / member 可以编辑；viewer 只能查看。保存后品牌变为「单独配置」，不再跟随团队默认配置（048 起；团队默认配置、跟随与恢复跟随见 [团队默认监控配置说明](team-monitoring-config.md)。2026-12-01 起页面只按品牌配置，不再提供团队默认配置与恢复跟随入口）。2026-11-30 起品牌与团队默认共用同一套卡片式页面，原「{品牌名}大模型监控」弹窗与矩阵表格已下线（Trellis `11-30-monitoring-config-redesign`；2026-11-30 夹具走查后，已在本机真实 API 上完成优联科技品牌的回显、预估核对、保存与还原；恢复跟随和团队默认保存只有夹具证据，见[验收记录](../.trellis/tasks/archive/2026-11/11-30-monitoring-config-redesign/verification.md)）。

- **① 选择监测的平台**：每个平台一张卡片、一个启用开关，不分渠道，也没有回答模式。平台暂不可用时只显示「该平台暂不可用」；已启用的保持启用，恢复后继续采集，也可以关闭。
- **② 监测设置**：一个通用频率，三选一：1天1次（默认）、3天1次、1周1次，作用于全部已选平台；页面写明执行时间与品牌时区（时刻见 §3）。已保存的各平台频率不一致时，打开页面不改动草稿，设置区显示占多数的频率并提示；之后选择频率或修改平台卡片，全部已选平台统一为所选频率。团队默认与品牌视图用同一控件。
- **③ 预计消耗**（吸底）：按平台计算，10 积分 × 实际会采集的提问数 × 每周次数。因提问规则、人工排除或采集范围而不采的提问不计入，条数另外返回；暂不可用的平台也不计入。余额不足只提示，不阻止保存。预估失败显示「预估暂不可用」并可重试。
- 所有平台均不可用且没有已选平台时，页面提示「当前环境未接入可用模型」。系统管理员可前往「模型配置」，其他角色看到「请联系管理员」。已启用的不可用平台仍可取消。
- 点「保存」后才生效。没有选中任何项时不能保存，也就是说，不能在这里关掉全部每日监控。有未保存修改时切换对象或离开页面会先确认。
- 如果别人先保存了，会返回 409，页面提示「配置已被他人修改，已加载最新配置」，并按服务端最新配置重置草稿。
- 回答记录列表和回答详情会显示回答模式标签：「快速」「深度」；047 之前的历史回答显示「历史」，不回填推测值。

Google AI Overview 与 Google AI Mode 对外各为一个平台，库内仍分桌面和安卓两行：

- 已启用时，各设备行的启停保持不变；停用时两行一起停；重新启用时只启用桌面行。
- 读取的频率取已启用行中较高的一个。提交的频率与它相同时不改动各行，不同时写入全部已启用的行，包括因「Cloro 手机 App（安卓）」关闭而隐藏的安卓行；隐藏行的启停不变。团队默认配置与下发到品牌时相同。
- 设备口径见[设备说明](cloro-device.md)。

## 2. 模型能力

> 品牌监控配置不再提供回答模式：国内平台一律快速回答，国外平台使用各自的默认模式。下表只说明各官方接口的能力，国内官方接口现在只供公开行业榜单等内部调用。

每个模型支持哪些模式、默认是哪种模式，由源码 `AnswerProviderDefinition` 定义，对外接口不再返回。下表依据 2026-11-09 的真实探测（每个组合 1 次，共 8 次，见 [answer-mode-probe.md](../.trellis/tasks/archive/2026-12/11-09-brand-model-modes/research/answer-mode-probe.md)）和 Cloro 文档查阅（见 [cloro-modes.md](../.trellis/tasks/archive/2026-12/11-09-brand-model-modes/research/cloro-modes.md)）。

| 模型 | 快速回答 | 深度思考 | 默认模式 | 依据 |
|---|---|---|---|---|
| ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview | ✓ | — | 快速 | Cloro 各接口请求体是严格 schema，没有思考、推理或深度研究参数；只查了文档，没有实测 |
| DeepSeek | ✓ | ✓ | 快速 | fast（`thinking=disabled`）：13 秒，1231 字，36 条引用，0 个推理块；deep（`thinking=enabled`）：38 秒，3378 字，49 条引用，4 个推理块 |
| 千问 | ✓ | ✓ | 快速 | deep（`enable_thinking`）：98 秒，6511 字，61 条引用，10 个搜索词，开启思考后仍会联网搜索 |
| Kimi | ✓ | ✓ | 快速 | deep（`thinking=enabled`）：72 秒，2010 字，18 条引用，有推理块 |
| 豆包 | ✓ | ✓ | **深度** | 现网是 messages 模式且没有设置 thinking，模型默认开启思考，所以迁移前的采集实际是深度思考。fast（`thinking=disabled`）：17 秒，956 字，20 条引用，0 个推理块。快速回答只在 messages 模式下可用 |
| 腾讯元宝 | — | ✓ | **深度** | hy4 设置 `thinking=disabled` 后仍有推理块（169 秒），关不掉思考 |
| 智谱清言 | ✓ | — | 快速 | glm-5.3-flash 在 low / high 两档下都会推理，字数、引用、搜索次数几乎相同，单样本区分不出差异。用户 2026-11-09 决定只开放快速回答，避免为两条几乎一样的回答各付一次积分 |

说明：

- **默认模式 = 迁移前的实际行为**。豆包和腾讯元宝的官方接口默认就是深度思考。
- **国外模型的「快速回答」指 Cloro 的默认界面**。实际用哪个模型由平台自己决定，例如 ChatGPT 会按请求自动选择模型，可能路由到推理模型。我们无法也没有要求它关闭思考。Cloro 以后开放模式参数时，只需扩展支持列表，契约不变。
- 深度思考明显更慢（DeepSeek 约 3 倍，千问约 98 秒），但仍在 Worker 租约和 Provider 超时之内。
- 每日监控不读取 Provider 全局配置里的 `thinking` / `reasoningEffort`。管理员诊断接口（Provider test）仍按全局配置调用。

## 3. 采集频率和时刻

> 2026-12-16 起的口径（源码完成，未发布）。每天只有一轮监控，国外与国内平台都在这一轮采集，积分合并判断，不足则整轮跳过。

| 频率 | 存储值 | 每周次数（用于预估） | 什么时候采 |
|---|---|---|---|
| 1天1次（默认） | `daily` | 7 | 每天的每日监控时刻（默认 12:01） |
| 3天1次（需 055） | `every_three_days` | 7/3（约 2.33） | 每日监控时刻，从锚点日期起每隔 3 天（锚点当天算第一次） |
| 1周1次 | `weekly` | 1 | 每日监控时刻，与锚点日期相同的星期几 |

页面文案依次为 1天1次、3天1次、1周1次。每日监控时刻默认 12:01，可在后台系统设置修改，见[监控轮次时刻说明](monitoring-round-times.md)。国内平台按同一频率在国内平台计划的时隙（同一时刻）到期，周期分别为 1 / 3 / 7 天；任务在下一次到期轮次前 30 分钟截止。

- **已取消的两档**：「1天2次」（`twice_daily`）与「2天1次」（`every_other_day`）不再接受，写入返回 400（与其他未知取值一样在 JSON 绑定阶段拒绝）。已保存的旧值读取时按 `twice_daily → 1天1次`、`every_other_day → 3天1次` 解释（宁可少采，不在客户不知情时增加积分消耗），迁移 088 把它们改写为新值；锚点不动，「2天1次」改为「3天1次」后从原锚点按 3 天推算。
- **一个本地时刻**：每日监控时刻（主计划 `jogeoai:auto-prompt-monitoring:v1`，默认 12:01），租户不能经计划接口修改。按主计划的时区计算；主计划在创建时使用品牌（团队）时区。主计划原来是 09:00，047 改为 09:01，080 改为 12:01（与 App 计划同时开始，见 README「每日监控轮次改 12:01」）。
- **锚点 `frequencyAnchor`**：目标首次启用，或频率改为「3天1次」「1周1次」（有锚点的频率，源码 `MonitoringFrequencyRules.IsAnchored`）时，写为保存当天的本地日期；改成「1天1次」时保留原值（1天1次不使用锚点）。比较「频率是否变化」时，库里的旧值先按上面的映射折算，所以迁移 088 之前重新保存一条「2天1次」的目标为「3天1次」不会移动锚点。日期按主计划时区计算，没有主计划时按品牌时区。保存当天的时刻如果已经过去，第一次采集顺延到下一个满足条件的日期，不会补采。
- **未到期的单元格**：在当天的时隙中被跳过，不建检测、不预留积分。如果一个时隙里没有任何到期的单元格，时隙记为 `skipped`，`skip_code=MONITORING_NOT_DUE`，不建 run。
- **生效时间**：修改模式或频率后，从下一个还没冻结的时隙开始生效。已经冻结或正在运行的轮次不变。新开启的单元格同样从启用之后的下一个时隙开始，不补启用前的时隙。
- **与提问平台范围（042）的关系**：频率按「品牌 × 平台」设置，同一品牌的所有提问共用。提问的自定义平台范围只决定这条提问跑哪些单元格（取交集，交集为空时该提问本轮不采集）。

### 凌晨计划已退役（2026-12-16，源码完成，未发布）

2026-11-12 源码核对增量：新增提问 / 新增模型的立即采集不受频率到期限制；12:01 主时隙另剔除当天已立即采集的「提问 × 模型单元格」。合同与验收见 [提问管理说明](question-management.md#立即采集增量2026-11-12-核对)。

- 凌晨计划 `jogeoai:auto-prompt-monitoring:night:v1` 不再新建、启用或运行。站点目标保存后、每个主时隙展开前和 `prompt-monitoring` 的 GET / POST 对账时，已启用的凌晨计划一律停用（`enabled = FALSE`、`next_slot_at = NULL`）；Worker 领取到仍启用且到期的凌晨计划时同样停用并跳过，不建时隙。计划行和历史时隙保留，名称继续保留（租户不能占用），经计划接口修改返回 400 `INVALID_SCHEDULE`。
- 旧 Worker 在退役前物化、尚未处理的凌晨时隙：计划行仍启用时按原路径（每日监控运行、按提问范围展开、正常计费）收尾；计划已被停用时按 `SCHEDULE_DISABLED` 跳过（正常跳过，不扣费）。已经创建的运行照常结束。
- 同日去重、采集完成度与补采的「定时采集进行中」判定仍把凌晨计划当只读来源，发布当天已跑过的凌晨运行照常计入。
- 「1天2次」的历史口径（凌晨轮 00:05 只采 2次/天 单元格、快照只含这些单元格、与主轮各自结算）见本文的历史版本与 `.trellis/tasks/archive/2026-12/11-09-brand-model-modes/`。

## 4. 积分

- 单价不变：每条检测 10 积分（`PromptMonitoringPricing.UnitPrice`），国外平台按提问 × 已启用的设备行 × 采样数计算，国内平台每条提问每轮一次。
- **手动采集与采集计划同价计费（Trellis `11-27-sec-manual-run-charging`，本机 API / Worker 已于 2026-11-27 用该构建重启，预占与结算没有运行态验证，见 §9）**：是否计费不看计划名称，也不看客户端提交的任何字段，凡是会产生真实 Provider 调用的采集都先预占积分。
  - `POST /api/v1/visibility-runs` 的 `previewId` / `targetIds` / `tagIds` 形态和 `targets` 形态：创建运行时预占「检测数 × 10」，余额不足返回 402 `CREDIT_INSUFFICIENT`，不创建运行；同一 `Idempotency-Key` 重放返回原运行，不重复预占。系统管理员发起的手动采集同样扣所在租户的积分。结算规则与每日监控相同（提交成功扣除，未提交即失败的释放）。
  - 所有采集计划（每日监控主计划、凌晨计划和用户在 `collection-schedules` 自建的计划）的时隙运行都预占积分。余额不足时该时隙记为 `skipped`、`skip_code=CREDIT_INSUFFICIENT`，计划保持启用，下一个时隙照常尝试。只有每日监控计划按提问的平台范围展开，自建计划仍是提问 × 目标的全量组合。
  - `platforms` 形态（国内网页采集通道）不计费，见 §9。
  - 采集预览 `CollectionPreviewView.estimatedAmount` 返回「预期检测数 × 10」，即按该预览创建运行时会预占的积分。
- **国内平台的预留**：任务生成时整批预留，采到才扣，主备都没采到则退回。轮次、即时采集与补采在余额不足时的处理见[国内平台主备渠道](platform-collection-routes.md) §6。
- 预估（`POST /sites/{siteId}/targets/estimate`）按平台返回，合计含国内与国外：
  - `weeklyChecks`、`weeklyCredits`：各平台会采集的提问数 × 每周次数（3天1次按 7/3）× 10。
  - `nextSlotAt`、`nextSlotChecks`、`nextSlotCredits`：下一个每日监控时刻到期的部分。
  - `balance`、`shortfall`：余额不足只提示，不阻断保存。
  - `excludedPrompts`：因提问规则或人工排除而不采国内平台的提问，每条只计一次，按原因列出。
  - `scopeLimitedPrompts`：因采集范围而少采至少一个已选平台的提问数。
  - `platforms[].expectedUncollected`：按当前产能预计每周采不到的条数，不扣积分。
  - 阻断码只有 `MONITORING_TARGETS_REQUIRED`（没有启用任何平台）和 `MONITORING_TOO_LARGE`。已启用但全部暂不可用时不阻断。
- 上限：国外平台每轮最多 20 个目标、1000 条检测，超过返回 400 `MONITORING_TOO_LARGE`。国内平台每个只有一个目标，不占这 20 个名额；提问超过 200 个时，国内平台的时隙也会跳过。
- 已知口径差异：`prompt-monitoring/estimate` 的「每轮」按全部平台同时到期计算，所以它的 `shortfall` 是上限值。监控配置页以 `targets/estimate` 为准。

## 5. 保存语义（运维和接口调用方）

`PUT /api/v1/sites/{siteId}/targets`，请求为 `{ expectedVersion, platforms: [{ platformKey, enabled, frequency }] }`，整组替换。版本不符返回 409 `CONFIG_VERSION_CONFLICT`。保存成功后品牌标为单独配置（`followsTeamDefault=false`）。

| 保存前 | 请求 | 处理 |
|---|---|---|
| 可用 | 省略 | 停用 |
| 已启用、暂不可用 | `enabled:true` | 保持启用，接受频率修改 |
| 已启用、暂不可用 | 省略 | 保持不变 |
| 已启用、暂不可用 | `enabled:false` | 停用 |
| 未启用、暂不可用 | `enabled:true` | 400 `PLATFORM_UNAVAILABLE` |

- 频率只接受 `daily`、`every_three_days`、`weekly`，省略为 `daily`。未知字符串在 JSON 绑定阶段返回 400，数值越界返回 400 `FREQUENCY_INVALID`。
- 未知平台返回 400 `TARGET_NOT_ALLOWED`，同一平台重复返回 400 `DUPLICATE_TARGET`。
- 请求体出现旧字段 `targets` 时返回 409 `CONFIG_FORMAT_CHANGED`，不作任何写入。
- 启用国内平台须先执行 094，否则返回 503 `PLATFORM_CONVERSION_PENDING`；只保存国外平台不受影响。
- 响应的 `instantCollection` 只含国内平台：保存后立即采集本周期还缺的组合，积分不够时够几条采几条。国外平台从下一轮开始。品牌还没开始监控时不返回。
- `GET` 返回目录中的全部平台；从未保存过的平台 `enabled=false`、`frequency=null`。

**存储**：国内平台每个一行，provider `domestic_platform`、`captureMode=platform`、CN / zh-CN，目标键为 `Hex("domestic_platform|{平台}|platform|CN|zh-CN")`。旧的 App、网页端、国内官方接口行停用后保留，不再读取，也不能再写入。检测与任务仍记录实际采集的渠道。国外平台的目标键不变；各 Provider 的默认回答模式发布后不能修改，否则键的含义会漂移。

未执行 047、055 的库，保存相应配置时仍返回 503 `ANSWER_MODE_SCHEMA_NOT_MIGRATED`、`FREQUENCY_SCHEMA_NOT_MIGRATED`。

## 6. 部署

平台级配置（093 / 094）的发布与回滚见[国内平台主备渠道](platform-collection-routes.md) §9、§10。以下是更早各迁移的步骤。

1. 备份目标库。
2. 用 root 执行 047，mysql 客户端加 `--default-character-set=utf8mb4`。可重复执行。执行后核对：新列存在；主计划 `local_time=09:01:00`，`next_slot_at` 只顺延 1 分钟；`site_targets` 行数不变，全部是 `answer_mode IS NULL`、`frequency='daily'`。
3. **同时**发布 API 与 Worker。旧 Worker 不认识 `answer_mode`，会按全局配置的思考参数采集，记录的模式就会错；不支持新旧 Worker 滚动并存。
4. 发布前端，并从新构建重新生成 `src/types/generated/api.ts`。

**迁移 055（2026-11-30，五档频率与 App 全频率）** 在 047 / 048 之后执行：

1. 用 root 执行 [055](../db/migrations/055_monitoring_every_three_days.sql)，mysql 客户端加 `--default-character-set=utf8mb4`。它只放宽 `site_targets.ck_site_targets_frequency` 与 `tenant_monitoring_default_cells.ck_tmdc_frequency` 两个 CHECK（增加 `every_three_days`），不改任何数据；每个 CHECK 用一条 ALTER 同时删除并重建，可重复执行（已含 `every_three_days` 时跳过）。缺少 047 / 048 时 SIGNAL 中止。
2. **同时**发布 API 与 Worker。旧 Worker 不认识 `every_three_days`，也永远不会让 `weekly` 以外的 App 目标到期（不采集、不扣费），所以不能只发 API。055 同时是「能运行 App 非每周频率的 API / Worker 批次」的标志：未执行 055 时，新 API 拒绝这类保存（§5 的 503）。
3. 最后发布前端，并重新生成类型。

本机共享库于 2026-11-30 用 root、utf8mb4 执行 055，执行前未备份。2026-12-03 只读复核，两处 CHECK 均包含 `every_three_days`。其他环境须在各自目标库核对这两处约束，缺少 055 时的保存行为见 §5。

**迁移 088（2026-12-16，单轮与三档频率；源码完成；本机 `jogeoai` 已于 2026-12-16 执行，其他环境未执行，未发布）** 在 055 与（新版）087 之后执行，发布顺序是「先代码后数据」：

1. 尚未执行过 087 的库先执行（新版）087；已执行旧版三时刻 087 的库，先确认三个时刻都是默认值，按 [监控轮次时刻说明](monitoring-round-times.md) 回滚旧版再执行新版（执行前取得确认）。
2. 在目标库执行 088 头部注释里的只读 SELECT（各表按频率计数、旧频率按租户计数、两个退役计划的启用行与待处理时隙），列明结果并取得确认。
3. **同时**发布 API 与 Worker。新 Worker 第一次对账 / 领取时停用凌晨与 App 晚间计划；新 API 拒绝写入旧频率，读取按映射解释，所以新代码在 088 之前也能正常运行。
4. 用 root 执行 [088](../db/migrations/088_monitoring_single_round_frequency.sql)（`--default-character-set=utf8mb4`）：前置检查 055（缺少时 SIGNAL，不做修改）→ 两张表的旧频率改写（`twice_daily → daily`、`every_other_day → every_three_days`，锚点与跟随标记不动）→ 两个退役计划中仍启用的行停用 → 两个 CHECK 各用一条 ALTER 收为三值。可重复执行。
5. 重新生成前端类型并发布前端。第 3 步与第 5 步之间旧前端仍显示五档，选旧档保存会得到 400，窗口应尽量短。

不能先执行 088 再发布新 API：收紧 CHECK 后，旧 API 保存 `twice_daily` / `every_other_day` 会因 CHECK 失败返回 500。

## 7. 回滚

047 新增的数据会在回滚时丢失：所有 `visibility_checks.answer_mode`（之后历史 deep 检测都显示为模式未知），以及目标的频率和锚点。执行前列出受影响的对象和数量，并取得确认。

1. **先在新版产品里把配置改回默认**（推荐，API 会同步处理目标键和凌晨计划）：
   - 删除所有非默认模式的单元格，例如 DeepSeek 深度、豆包快速。**不能只把 `answer_mode` 清空**：非默认模式的目标键带 `|mode` 段，清空后旧代码会把它当成另一个同名目标。
   - 所有单元格的频率改回「1次/天」。
   - 确认凌晨计划已停用（没有 2次/天 单元格后，API 会自动停用）。
2. 如果只能手工处理，先用 rollback 脚本头部注释里的 SELECT 列出 `answer_mode IS NOT NULL OR frequency <> 'daily'` 的目标和启用的凌晨计划，逐行确认后再处理：非默认模式的行删除；`answer_mode` 等于默认模式的行可以置空；频率改为 `daily` 并清空锚点；凌晨计划设为停用并清空 `next_slot_at`（停用的凌晨计划行可以保留）。
3. 回滚前端，再回滚 API 与 Worker 到不含回答模式和频率的版本。
4. 执行 [rollback/047](../db/migrations/rollback/047_answer_mode_frequency_rollback.sql)（`--default-character-set=utf8mb4`）。以下任一情况存在时，脚本用 SIGNAL 拒绝执行，且不做任何修改：启用的凌晨计划、`answer_mode` 非空的目标、`frequency <> 'daily'` 的目标。通过后，主计划改回 09:00（`next_slot_at` 减 1 分钟），删除 3 个 CHECK 和 4 个新列。脚本可重复执行。

还没有任何非默认模式或非 daily 目标时（例如刚执行 047、尚未发布新 API），可以直接执行回滚脚本，或从第 1 步之前的备份恢复。

**回滚 088（单轮与三档频率）**：

1. 先执行 [rollback/088](../db/migrations/rollback/088_monitoring_single_round_frequency_rollback.sql)（root，`--default-character-set=utf8mb4`）：只把两个 CHECK 放宽回 055 的五个取值，不恢复数据（改写是有损的，需要原值时从执行 088 前的备份取，手工处理前列明对象并取得确认）。可重复执行。放宽 CHECK 对仍在运行的新代码没有影响（新代码只写三个新值）。
2. 再回滚前端，然后**同时**回滚 API 与 Worker（旧代码能正常读取三档数据；被改写的目标保持新频率；凌晨 / App 晚间计划保持停用，有人重新保存「1天2次」时旧代码会重新创建）。不能先回滚 API 再执行第 1 步：CHECK 仍是三值时，旧 API 保存 `twice_daily` / `every_other_day` 会因 CHECK 失败返回 500。
3. 需要时再按[监控轮次时刻说明](monitoring-round-times.md)回滚 087（时刻须为默认值）。

**只回滚 055（五档频率与 App 全频率）**：

1. 在新版产品里把「3天1次」的品牌目标和团队默认单元格改为其他频率，并把手机 App 目标与 App 团队单元格改回「1周1次」。旧版本永远不会让非每周的 App 目标到期，旧版前端 / API 也不接受保存它们（400 `FREQUENCY_INVALID`）。需要手工处理时，先用回滚脚本头部注释里的 SELECT 列明对象并取得确认。
2. 先回滚前端，再同时回滚 API 与 Worker。
3. 执行 [rollback/055](../db/migrations/rollback/055_monitoring_every_three_days_rollback.sql)（root，`--default-character-set=utf8mb4`），把两个 CHECK 恢复为四个取值。仍有 `frequency = 'every_three_days'` 的站点目标或团队默认单元格时脚本 SIGNAL 拒绝，不做任何修改；脚本不检查 App 目标的频率。可重复执行。

## 8. 已知限制

- `prompt-monitoring` 视图的「最近一轮」只看首轮和主计划的 run（凌晨计划已退役，历史凌晨 run 不显示）。
- `prompt-monitoring/estimate` 的每轮数是所有单元格同时到期时的上限（见 §4）。
- 文章工作台的目标快照里，同时开两种模式的模型会出现两次，只影响上下文文字。
- `CollectionPreviewView.targets[].frequency` 总是 daily；手动采集不看频率。
- 积分流水对外统一显示「AI 回答采集预留」「AI 回答采集」，手动采集和自建计划没有按来源区分；库内原文不改写。
- 回答记录没有按回答模式筛选的参数；MCP 输出不含回答模式。
- 五档频率已核对真实 API 的目录与预估。端到端验收仍需在实际到期时隙核对 09:01「3天1次」的到期判断、App 非每周频率的周期 Run 与平台截止、21:11 晚间时隙。团队从未保存默认配置时的主品牌回退仍待真实会话验收。

## 9. 手动采集与采集计划的计费、名称和权限（2026-11-27）

> 2026-12-23 起（未发布），手动采集、采集预览和自建计划只支持国外平台；包含国内平台时返回 400 `PLATFORM_MANUAL_RUN_UNSUPPORTED`。下文涉及国内官方接口的部分只适用于旧版。

Trellis `11-27-sec-manual-run-charging`。没有数据库迁移。状态（2026-11-27）：

- 代码与不连库的定向测试已完成。
- SQL 测试已在本机隔离测试库（已执行 001–052）运行：`ManualRunChargingSqlTests`、`CollectionScheduleSqlTests`、`InstantCollectionSqlTests`、`AnswerModeSqlTests` 合计 22 项通过（首次运行 19 项通过、1 项跳过；跳过的用例随后接上提问范围测试库运行，所在测试类 3/3 通过），`PromptImportSqlTests` 9 项通过。`GeminiAnswerPersistenceSqlTests` 没有运行：它只接受 33318 端口的专用实例，本机没有。
- 本机 5260 API 与 Worker 已于 2026-11-27 22:07 用该构建重启，健康检查为 200；`prompt-monitoring`、`collection-schedules`、`visibility-runs`、`targets` 的只读接口经 Development 的 `X-Tenant-Id` 兼容桥返回 200。
- 没有运行态验证的：手动采集和自建计划时隙的积分预占与结算，以及下面的名称、数量和权限规则（只有上述测试证据）。

### 计费

见 §4。计费只取决于运行是否带预占项，与计划名称、`requested_by`、Provider 无关。

### 计划名称与数量

| 情形 | 结果 |
|---|---|
| 创建计划，名称是每日监控主计划或凌晨计划的保留名称 | 409 `SCHEDULE_NAME_RESERVED` |
| 自建计划改名为上述保留名称 | 409 `SCHEDULE_NAME_RESERVED` |
| 每日监控主计划或凌晨计划改名 | 409 `SCHEDULE_NAME_LOCKED` |
| 站点的自建计划已达上限后再创建 | 409 `SCHEDULE_LIMIT_REACHED` |
| 创建或改名为 App 采集计划的名称 | 400 `INVALID_SCHEDULE_NAME`（原有行为，未变） |

- 保留名称的判断不区分大小写、全角 / 半角、重音符号和不可见字符：`collection_schedules.name` 列的排序规则是 `utf8mb4_0900_ai_ci`，这些写法在按名称查询计划时与保留名称相等。这类写法（包括 App 采集计划名称的变体）一律返回 409 `SCHEDULE_NAME_RESERVED`。
- 判断分两步，以第二步为准。第一步在应用层按 Unicode 规范化折叠后比较（`PromptMonitoringIdentity.IsReservedScheduleName`），不访问数据库，是近似判断：没有 Unicode 分解、但排序规则视为与基本字母相等的写法（如带删除线的 `ø`）会通过这一步。第二步在创建或改名的同一事务内，写入后由 MySQL 按 `name` 列自身的排序规则把这一行与三个保留名称比较（`CollectionScheduleStore.HasReservedNameAsync`，与对账逻辑按名称查计划用的是同一种比较），相等就不提交事务，返回 409 `SCHEDULE_NAME_RESERVED`。第二步除了一条按源码文本固定调用顺序的测试，还有隔离库用例，已于 2026-11-27 在本机隔离库运行并通过（比较由 MySQL 按 `utf8mb4_0900_ai_ci` 完成）。隔离库用例对 `ø` 是先问 MySQL 再按结果断言，所以用例通过不说明该排序规则把 `ø` 视为等于 `o`。
- 这次改动之前已经存在的、名称与保留名称仅写法不同的自建计划不会被处理（改名才会触发判断）；这类计划可能被按名称查询的对账逻辑当成监控计划。发布前盘点时请用 `name IN (...)` 按列的排序规则查询，再与精确名称比对。计费不依赖名称，所以这不是计费绕过。
- 每日监控计划只由服务端内部创建（`ICollectionScheduleStore.CreateAutomaticPlanAsync`，调用方只有 `PromptMonitoringService`），不经过保留名称与数量上限校验；公开接口只调用 `CreateAsync`。
- 上限由配置 `Collection:Schedules:MaxCustomPerSite` 决定，默认 20，只在 API 进程读取。启用和停用的自建计划都计入；主计划、凌晨计划和 App 采集计划不计入。
- 已知限制：上限不是严格上限。数量在创建事务内统计，该事务对站点行持有的是共享锁（`FOR SHARE`），不串行化同一站点的并发创建，并发请求可能同时通过检查，使计划数超过上限。上限只限制计划行数，不影响计费（每个计划的时隙都计费）。
- 已知限制：采集计划没有删除接口，也没有删除计划的代码路径。达到上限后只能修改并复用已有计划（停用的计划同样计入），所以上限实际是每个站点累计能创建的自建计划数。
- 改名前已经被改过名的历史计划不做数据修复：它们现在是自建计划，时隙同样计费。

### 已知限制：预占长期不结算的情形

预占在检测提交成功时扣除、在任务终态失败（且未提交到外部）时释放。下面两种情形任务到不了终态，预占一直是 `held`，对应积分留在「已预占」里不回到可用余额。这两种情形在每日监控中原本就存在；手动采集计费之后，用户发起的手动采集也会遇到。只读了源码，没有用真实任务验证；目前没有自动释放，需要人工处理。

- **对应 Provider 的 Worker 没有运行或被关闭**（`Doubao:Worker:Enabled=false`、`DeepSeek:Worker:Enabled=false`、`Packy:Worker:Enabled=false`，或 Worker 进程不在）：任务停在 `pending`。创建手动采集时接口只检查 Provider 是否已配置，不检查 Worker 是否在运行，所以运行可以创建成功并预占。关闭某个 Worker 之前先停用对应目标，或确认没有待处理任务。
- **任务租约反复过期**（Worker 在调用中途崩溃或被重启、单次调用超过租约时长）：过期的任务回到 `pending` 重新领取，这条路径没有次数上限（重试次数上限只在 Worker 收到 Provider 错误时生效）。

另外两条沿用既有规则、不属于本次改动：已提交到 Cloro 后失败的任务不退还；提交结果不明（`submission_unknown`）的检测保持预占，等人工对账。

### 发起人标识

`visibility_runs.requested_by` 由服务端写入：有会话用户时为 `user:{userId:N}`，Development 的 `X-Tenant-Id` 兼容桥（没有会话用户）为 `dev-bridge`。请求体中的 `requestedBy` 保留以兼容旧客户端，只参与 HTTP 请求摘要，不存储，也不参与任何判断。「当天是否已有监控运行」的判断（`prompt-monitor:{siteId}`、`schedule:{planId}`、`prompt-instant:{siteId}`）因此不会被手动采集命中。

兼容性：没有 `http_request_hash` 的早期运行（该列引入之前创建）用原幂等键重放时，会与新的服务端发起人标识比对不上，返回 409 `RUN_IDEMPOTENCY_CONFLICT`。有 `http_request_hash` 的运行重放不受影响。

### `platforms` 形态（国内网页采集通道）

- 非 Development 环境只允许系统管理员发起，其他人返回 403 `ADMIN_REQUIRED`，在幂等重放查询和任何运行存储调用之前判定。Development 下行为不变（`X-Tenant-Id` 兼容桥和已登录成员都可以发起）。
- 每次最多 200 个 Prompt、20 个平台入口，超出返回 400 `INVALID_RUN`。
- 这条通道不预占积分。

### 上线前后

- 发布后，已有的自建计划从下一个时隙开始计费；余额不足的租户会看到时隙被跳过。**发布前在目标库盘点自建计划**（名称不是三个保留名称的计划）的数量、所属租户和启用状态。本机开发库 `jogeoai` 由协调方在 2026-11-27 只读核对：没有自建计划，只有 3 个租户的 5 个主计划、1 个停用的凌晨计划和 1 个 App 采集计划，所以本机没有计划会因此开始计费。其他运行库尚未核对。
- 运营在本机用 `platforms` 形态 + Development 发起的国内采集不受影响。用 `targets` / `previewId` 形态做的手动采集会扣所在租户的积分，需要时由系统管理员用现有的积分发放接口补充。
- 验证脚本 `tests/stage1_api_smoke.py` 与 `tests/doubao_api_smoke.py` 用 `targets` / `previewId` 形态创建手动运行，现在同样预占积分：测试租户余额不足时脚本会在创建运行处得到 402。两个脚本没有随本次改动修改，也没有重新运行过。
- API 与 Worker 需要一起发布：计划时隙由 Worker 生成和处理。
- 回滚：还原代码后重启 API 与 Worker。已经预占或扣除的积分不随代码回滚，需要时用积分发放接口人工调整。
- 前端 `Jogeoai.web` 的类型尚未按新契约重新生成（`requestedBy` 的说明、`estimatedAmount` 有值、新的状态码）。

## 10. 复核与一键补采

> 新版按平台返回，2026-12-24 完成源码与隔离库测试，未执行迁移 093/094，未发布。旧版（Trellis `12-07-collection-completeness-coverage`）按 `api`、`app` 两个渠道返回，口径见 README「复核与一键补采」。

### 复核：`GET /api/v1/sites/{siteId}/collection-coverage`

所有成员可读（含查看者）。查看者响应里的 `estimatedBackfillCredits` 为 null，不是 0。只读，不加锁，不建计划。

返回 `generatedAt`、`state`、`localDate`、`timeZone`、`estimatedBackfillCredits` 和 `platforms[]`。`state` 是整个品牌的监控状态：`active`、`not_started` 或 `paused`。每个已启用的平台一项：

| 字段 | 含义 |
|---|---|
| `available` | 平台当前是否可用。不可用时只统计本周期已有任务的组合，不计入补采预计积分 |
| `cycleStartsAt`、`cycleEndsAt` | 当前周期的起止，终点是该平台下一次到期的每日监控时刻；还没开始时为 null |
| `counts` | `expected` 等于其余五项之和：`succeeded`、`inProgress`、`failed`、`notGenerated`、`notYetScheduled` |
| `excludedPrompts` | 因提问规则或人工排除不在国内平台采集的提问，按原因计数，不计入应采；国外平台为空 |
| `missing` | 缺失的提问（`failed` 与 `not_generated`），每条提问只出现一次 |

- **应采**按当前配置重算，套用提问的平台范围。
- **国内平台**按各自频率的周期计算，任一渠道采到即为已采。转换当周，官方接口在本周期采到的也算。
- **国外平台**按主计划时区的今天计算，只统计今天到期的平台；新启用的平台从启用后的下一轮起计入。一个平台有桌面和安卓两行时，按提问合并。
- 等待后台处理的时隙，以及轮次已到但时隙还没生成的组合，计入 `notYetScheduled`，不算缺失。
- `missing[].reasonCode` 只有 `NOT_COLLECTED_*`、`PLATFORM_UNAVAILABLE` 或 null，不含渠道。引用不合格为 `NOT_COLLECTED_CITATIONS`。因积分不足整轮跳过、只采了一部分，或可用积分不足 10 而没有生成的，都是 `NOT_COLLECTED_CREDIT`。

### 补采：`POST /api/v1/sites/{siteId}/collection-runs`

> 国内与国外平台合成一组结果，未发布。

- owner、admin、member 可调用；查看者返回 403 `CONTENT_FORBIDDEN`，在任何服务调用之前判定。前端没有租户侧补采入口，补采由系统管理员在[后台任务监控](admin-monitoring-overview.md)「全局补采」或[模型配置](model-visibility.md)「补采今日」发起。
- 必须带 `Idempotency-Key`：缺失返回 400 `IDEMPOTENCY_KEY_REQUIRED`，不足 8 个或超过 191 个字符返回 400 `INVALID_IDEMPOTENCY_KEY`。服务端只保存它的摘要；同一个键重试返回已提交的补采（`replayed = true`）。只重新下发、没有新排队的调用没有可重放的记录，重试会再检查一次。
- 业务结果一律 200。`status` 为 `queued`、`nothing_to_backfill` 或 `skipped`；计数有 `queuedCount`（新排队）、`requeuedCount`（重新下发）、`leasedCount`（正在采集）、`skippedForCredits`，并按平台列在 `platforms[]`。

**国外平台**，按以下顺序判断：

1. 主计划不存在 → `MONITORING_NOT_STARTED`；暂停 → `MONITORING_PAUSED`。补采不会自动开启监控。
2. 有未处理的主计划或凌晨计划时隙 → `SCHEDULED_SLOT_PENDING`。
3. 当天采集还没开始，或没有缺失 → `NOTHING_TO_BACKFILL`。
4. 其余沿用立即采集的同日去重、Provider 预检和余额检查，积分不够则整批不补。

**国内平台**：按周期判断，各状态的处理、积分与转备用见[国内平台主备渠道](platform-collection-routes.md) §7。

**日志**：不记提问正文和幂等键原文。

### 发布与回滚

国内平台补采随 094 一起发布，API 与 Worker 须同时更新，见[国内平台主备渠道](platform-collection-routes.md) §9、§10。
