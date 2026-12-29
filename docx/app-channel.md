# App 渠道采集（安卓模拟器上的消费级 App）

> **2026-12-23 起 App 是国内平台的一种采集渠道，不再是单独的监控目标（源码与隔离库测试完成，未执行迁移 093/094，未发布）。** 主备渠道、转备用、引用要求、积分与补采见[国内平台主备渠道](platform-collection-routes.md)。本文继续说明 App 终端、绑定、领取、限速与运营。094 执行前，各环境仍按旧的 App 计划运行。

## 新版对 App 终端与运营的影响（2026-12-23）

- **计划**：App 计划 `jogeoai:auto-prompt-monitoring:app:v1` 退役，由每个品牌一个的国内平台计划取代。平台用 App 还是网页端，在生成任务时决定。
- **预留**：常规、即时和补采时隙都在展开时整批预留，领取时不再预留。只有首页免费体检和上线前的旧任务仍在领取时预留。
- **截止**：国内平台任务在下一次到期轮次前 30 分钟截止。旧 App 任务按原截止结束。
- **回答模式**：国内平台一律快速回答。平台开启回答模式控制后，任务的要求模式只会是快速。
- **引用要求**：领取响应带 `citationRule: { minUsablePercent: 80 }`，为空时按旧规则处理。结果可带 `citationsDisplayed`（平台展示的来源总数）与 `citationsOmitted`（因上限没提交的可用来源数），均为 0–10000。
  - 不合格的结果返回 200，`disposition` 为 `stale`，并带 `reason: "citation_unqualified"` 与 `citations` 计数。采集端不应重交，也不应重新提问。
  - 采集端自己判为不合格时，上报 `citation_incomplete`，细因可用 `no_citations`。这类失败不再回到 App 队列，立即转网页端或结束。
- **转备用**：转走的任务换成新的租约版本。原节点迟到的结果或失败上报返回 `stale`，不再返回 403；同一结果重复提交仍返回 `duplicate`。
- **任务已删除**：访客要求删除体检后，采集任务也删除。迟到的失败上报返回 `stale`，不再返回 404，否则采集端会一直重复上报；迟到的结果仍返回 404，采集端会放弃它。
- **候选与领取**：从网页端转来的任务与首次尝试的 App 任务一起排队。
- **暂停平台**：暂停 App 平台后，新任务改用备用渠道；没有可用渠道的平台不建任务，补采也不再为它排队。已有任务仍会保留或转备用。
- **人工排除提问**：对平台生效，两个渠道都不采。

## 绑定按渠道过滤（091，2026-12-21；本机已执行 091 并重建 API / Worker，未发布）

网页节点复用本文的节点协议（090），绑定带 `channel=web`，任务为 `consumer_web` + `required_web_executor=web_node`。

- App 的产能、候选、派单、告警、验证熔断、「全部绑定被拒」和截止前的可用绑定判断只算 `channel='app'`；网页产能只算 `channel='web'`。网页账号掉登录不会触发 App 平台熔断。后台设备列表两种都列，标出 App / 网页。
- 网页任务一旦可能已发出（已发、状态不明、租约过期），不会由网页端自动重派。新版会转到备用渠道，或由补采重新排队。
- **验证**：隔离库定向测试；本机 2026-12-21 旧版的即时时隙有 15 条网页任务经网页节点采集入库、积分结算，见[本机状态核对](local-state-verification.md) 2026-12-21 一节。

## 首领优先与跨设备退避

2026-12-17：服务端源码与隔离库定向测试通过，未部署到远程 API。无迁移，仅需发布 API。以下规则覆盖旧说明中的「其他设备不受影响」与「5 分钟即可重领」；5 分钟仍是同设备最低间隔。

- 只在同一平台、当前绑定可领、积分满足的 App 任务中排序。先按 `attempt_count` 升序，再按 `fair_rank, created_at, id`。新建补采与普通新任务均为 0，补采失败后不保留首领优先权；曾领过而未上报的过期租约也是重试。持续有新任务时，重试可能一直等到截止。
- 每次有效可重试失败仍记一次；前 3 次不另加任务延迟，第 4 / 5 / ≥6 次分别延迟 15 / 30 / 60 分钟。以数据库时间写入 `next_attempt_at`；已存在的排队行不批量回写，下次失败时按累计次数生效。未上报的过期租约从 `lease_until` 起算同样的延迟，仍在重领时记一次失败。候选探测和正式领取共用 `AppDispatchSql.ReadyForDispatch`。不因退避延长截止或重复预留，原有安全停止和 079 契约预算继续有效。
- 回滚 API 不改写已经设置的下次可领时间。生产量级的排序成本和实际队列顺序仍需发布时核对。

## 终端引用与页面恢复（2026-12-17）

本机常驻节点于 08:50 UTC 更新为 `app-recovery-44c5ff08cbb3`，09:05 UTC 再更新为 `app-hint-35d4bdc8b6c9`。仅更新采集端，远程派单仍需单独发布 API。以下为截至 09:18 UTC 的实跑观察，不代表长期成功率或积分结算。

- DeepSeek 在 Android 选择器出现时核对两次当前外跳链接，保留原 80% 校验，未点击证书警告。两次发布后累计 4 笔真实回答均得到 `accepted`，分别提取 13/13、13/13、15/15、10/12 条链接。
- Kimi 一台退出历史侧栏后显示「额度已用尽 去升级」，第二版已核对其在当前问题之后且无完成标记，真实上报 `rate_limited`，服务端对本任务回 `failed`，不再反复排队。另两台未识别的 WebView 分别触发 15 分钟退避，需人工核对；验证停用不自动解除。
- 千问真实繁忙通知触发追问等待。第一版将输入框占位提示误判为草稿，第二版新增原生 `showing-hint` 与提示内容双重检查，在同一会话分别等待 340 秒、341 秒后，两次追问均已真实发出，第 2 次追问取得有效答复并收到服务端 `accepted`。设备与平台的真实发题间隔不变。

## 终端发题降频（2026-12-14，本机雷电采集节点已更新）

本机 Linux 虚拟机已切换到 `596cc41-ld-pacing-75b97a58656b`。发布目录 189 项定向测试、采集端类型检查通过。切换前无在途或待补交任务；重启后核对单实例、发送参数、连续两次绑定上报（36 个绑定，33 个活动，3 个待人工验证，0 个拒收）。服务端未提供 wait 所需能力，实际使用 legacy。未主动发题，未验证真实提问间隔；其他环境未更新。

`serve`（含 wait、legacy）和本地 `run` 默认在同设备跨 App 间隔 300 秒、同终端同平台跨设备间隔 120 秒的基础上，每次发送额外错开 0–60 秒。按同一证据目录的发送账本恢复，取各限制中最晚的时间。常驻节点在领题前等待，同平台一次只处理一条；平台排队拒答后按 2、4、8、15 分钟逐级退避。服务端 100 秒规则、任务截止时间、心跳和人工验证要求不变。仅需更新并重启采集端，留意排队时长。见[终端参数](../collector/docs/runbooks/app-channel-node.md#terminal-send-limits)。

## 设备重试耗尽与页面恢复

- **采集端**：本机常驻节点已更新。千问整句排队提示不作为回答，常驻节点的受限追问见[千问说明](../collector/docs/runbooks/app-channel-node.md#qwen-busy-replies)；手机号登录页交给人工。DeepSeek 对已审阅的外跳确认框只点取消。DeepSeek、Kimi 仅按私有配置识别残留来源页并返回。元宝复制时读取剪贴板基线，旧值不会当新回答。先更新采集程序，再启用 `newConversation.restoreSources`；回滚顺序相反。见[本机采集说明](../collector/docs/runbooks/app-channel-local.md)。
- **服务端「设备重试耗尽后提前收尾」已撤回（2026-12-16，用户决定）**：公开仓库提交 `81b3a7f` 曾在截止处理后按「同设备未发题最多 3 次 / `NotSentPerDevice`」判定设备耗尽，提前把任务置为未采集并释放积分。它依赖的上限已被下文 2026-12-15「同一设备 5 分钟后可以重新领取同一任务，不限次数」取代，在该规则下永远不会触发，因此合并时撤掉了这部分代码与测试。App 任务仍只在截止时点按未采集收尾；领取规则见下文。

## 设备详细状态上报（054）

采集端可随原绑定上报发送进程运行时长和各模拟器的观察结果。每台已登记的模拟器可以区分已开机、开机中、未启动、标识冲突、ADB 不可用。系统管理员读取设备列表可见活动租约的平台和开始时间；任务结束后可继续看到设备冷却截止时间。超过失联阈值或终端被停用时，页面可以同时展示终端状态和最后一次设备观察。

发布时先执行 [054 迁移](../db/migrations/054_app_device_status.sql)，然后依次发布 API、采集端和页面。旧采集端继续用绑定健康值报告在线状态。

**顺序不能反。** API 不在启动时执行迁移。新版 API 在库里缺少 054 时，`bindings/report` 对所有采集端都返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`，包括不带新字段的旧采集端；终端列表、模拟器列表和返回终端视图的终端操作同样返回 503。采集端上报不成功就不领取任务，所以先发 API 后迁移会让整个 App 渠道停止派发，直到执行 054。这与 053 的做法相同（缺迁移时依赖新列的采集接口返回 503）。发布前在目标库确认 `collector_app_devices.detail_state` 列已存在。
回退时先切换回旧 API；需要移除新列时执行 [054 回滚](../db/migrations/rollback/054_app_device_status_rollback.sql)，此前保存的详细状态与进程运行信息会随列移除。接口、错误码和隔离验证见 [契约](../.trellis/tasks/archive/2026-12/11-30-app-device-status-api/contract.md) 与 [验证记录](../.trellis/tasks/archive/2026-12/11-30-app-device-status-api/verification.md)。

> 对应 Trellis `11-16-app-channel-monitoring-api`（总 PRD 的子任务 A），迁移 [049](../db/migrations/049_app_channel.sql)，回滚 [rollback/049](../db/migrations/rollback/049_app_channel_rollback.sql)。本文按 2026-11-17 的源码和隔离库上的测试结果编写。每一项验证的命令和结果见 [verification.md](../.trellis/tasks/archive/2026-12/11-16-app-channel-monitoring-api/verification.md)，接口约定见 [contract.md](../.trellis/tasks/archive/2026-12/11-16-app-channel-monitoring-api/contract.md)（第 9 节给采集器，第 10 节给前端），设计见同目录的 `design.md`、`results.md`。

## 长截图存证（086，2026-12-16；只有构建与隔离库定向测试；本机 `jogeoai` 未执行 086，5260 未重建，未在真实终端验证，未发布）

Trellis `12-16-app-screenshot-api`（父任务 `12-16-app-answer-long-screenshot`，需求见父任务 `prd.md`，技术方案见子任务 `design.md`）。采集端采完一条回答后，把整条回答（提问、正文、引用来源）的长截图上传到 API 永久保存，租户在回答详情里查看。[采集端说明](../collector/docs/runbooks/app-answer-screenshot.md)：默认关闭，开启 `APP_COLLECTOR_LONG_SCREENSHOT=on` 且平台私有契约通过布局、版本和语言检查才生成。同平台多设备可按 `longScreenshotByDevice` 分开审核。2026-12-16 本机正式采集端已开启，已核对绑定上报和任务领取；尚无真实截图保存回执，未验证前端读图。

- **存储**：迁移 [086](../db/migrations/086_app_answer_screenshots.sql) 新建 `app_answer_screenshots`（主键 `check_id`，一条回答最多一张），记录租户、被接受的任务 / 租约版本 / 上传节点、SHA-256、格式、字节数、宽高、对象键与保存时间。文件写入现有对象存储（`Knowledge:Storage`，本地目录或 S3 桶，不新增存储配置），对象键 `app-screenshots/{tenantId:N}/{checkId:N}`，由检测决定，采集端不能指定路径。永久保留，没有清理任务；容量按「每条 App 回答约 1–5 MiB × 每日回答量」评估。
- **状态不落库**：回答元数据 `result_metadata.app.screenshotSha256` 为空是 `none`（历史回答、不报截图的旧采集端），有哈希但没有存证行是 `pending`，有行是 `stored`。历史回答不回填。
- **上传接口**（采集端）：`PUT /internal/collector/app/results/{taskId}/screenshot?leaseVersion={n}`，节点令牌鉴权、`collector-internal` 限流，与其他 App 采集接口相同。请求体是图片原始字节，请求头 `X-Content-Sha256` 是文件的 SHA-256（64 位十六进制）。服务端上限 20 MiB + 64 KiB（`CollectorRequestLimits.AppScreenshot`），业务上限 20 MiB；**网关对该路径的请求体上限须 ≥ 21 MiB**。
  - 先提交 `results` 并被接受（`accepted`），再上传；只接受**本节点在该租约版本上被接受**的结果，且结果声明的 `screenshotSha256` 与文件哈希一致。
  - 格式以文件头为准（PNG / JPEG / WebP），`Content-Type` 不作判断；宽 ≤ 4096、高 ≤ 30000 px。WebP 单边最多 16383 px，更高的长图只能用 JPEG 或 PNG。
  - 幂等：同一文件重复上传返回 `duplicate`，不再写对象；已保存后上传不同文件返回 409，原文件不变。并发的两次上传由被接受结果行的行锁串行，一次写对象、一次 `duplicate`。
  - 先写对象再写存证行：写行失败时对象留在确定性键上，下次上传先删掉残留再写同样的字节。
  - 上传失败或一直不上传，结果入库、积分结算和统计完全不变；回答保持 `pending`。上传窗口：结果被接受后 `AppChannel:Screenshot:UploadWindowHours` 小时内（默认 168，1–8760，只有 API 读取，取值无效时 API 启动失败）。
  - 响应 200：`{ "disposition": "stored" | "duplicate", "checkId", "sha256", "contentType", "byteSize", "width", "height" }`。

| 情况 | 状态码与错误码 | 采集端处理 |
| --- | --- | --- |
| taskId 不是 UUID、leaseVersion 不是正整数、缺 `X-Content-Sha256` 或格式不对 | 400 `APP_SCREENSHOT_INVALID` | 修正请求，不重试 |
| 请求体哈希与 `X-Content-Sha256` 不一致 | 400 `APP_SCREENSHOT_CORRUPTED` | 传输损坏，可重传 |
| 请求体超过 20 MiB | 413 `APP_SCREENSHOT_TOO_LARGE` | 不换图；检查网关，压缩必须在提交结果前完成 |
| 文件头不是 PNG / JPEG / WebP（含 GIF） | 415 `APP_SCREENSHOT_UNSUPPORTED_TYPE` | 不重试 |
| 读不到尺寸、宽 > 4096 或高 > 30000 | 400 `APP_SCREENSHOT_DIMENSIONS_EXCEEDED` | 不换图；整图缩放必须在提交结果前完成 |
| 086 未执行 | 503 `APP_SCREENSHOT_SCHEMA_NOT_MIGRATED` | 有限次重试，不阻塞领取 |
| 任务不存在或不是 App 任务 | 404 `TASK_NOT_FOUND` | 不重试 |
| 没有本节点在该租约版本上被接受的结果（stale、未提交、别的节点） | 404 `APP_SCREENSHOT_RESULT_NOT_FOUND` | 不重试 |
| 结果被接受超过上传窗口 | 410 `APP_SCREENSHOT_UPLOAD_WINDOW_CLOSED` | 不重试 |
| 结果没有声明 `screenshotSha256` | 409 `APP_SCREENSHOT_NOT_DECLARED` | 不重试 |
| 文件哈希与声明值不同（含已保存后换文件） | 409 `APP_SCREENSHOT_HASH_MISMATCH` | 不重试 |
| 对象存储写入失败，或同一结果的另一次上传正在写入（等锁超时） | 503 `APP_SCREENSHOT_STORAGE_UNAVAILABLE` | 有限次重试 |

  鉴权、停用节点、限流的通用错误与其他 App 采集接口相同（见 4.7）。

- **租户查看**：回答详情 `GET /api/v1/sites/{siteId}/monitoring/records/{checkId}` 新增 `screenshot`：`{ status, contentType, byteSize, width, height, storedAt, url }`；不是 App 回答、记录尚未到达快照或 086 未执行时为 `null`，其余字段不变；回答记录列表不带它。`stored` 时 `url` 指向 `GET /api/v1/sites/{siteId}/monitoring/records/{checkId}/screenshot`：需要登录，按租户与品牌工作区隔离（其他租户的截图 404），响应是图片字节，带 `ETag`（文件 SHA-256，`If-None-Match` 相同返回 304）、`Cache-Control: private, max-age=86400`、`X-Content-Type-Options: nosniff`；086 未执行返回 503 `APP_SCREENSHOT_SCHEMA_NOT_MIGRATED`。浏览器 `<img>` 带不了租户请求头，前端需要用带请求头的请求取回后再显示。系统管理员跨租户只读视角可读（`[AdminViewReadable(Monitoring)]`）。
- **发布顺序**：执行 086（应用账号，`--default-character-set=utf8mb4`，依赖 002 / 003 / 049，只做加法、可重放）→ 发布 API（Worker 不读写新表，不需要发布）→ 核对网关对上传路径的请求体上限 ≥ 21 MiB → 升级采集端 → 重新生成前端类型并发布前端。旧采集端不调用上传接口，结果照常；新采集端在未迁移的环境收到 503，按可重试失败处理。
- **回滚**：前端、采集端可单独回退；回退 API 后上传接口消失（采集端收到 404 不应无限重试）；最后才执行 [086 回滚](../db/migrations/rollback/086_app_answer_screenshots_rollback.sql)（先只读统计并备份）。对象存储里 `app-screenshots/` 下的文件不自动删除，清理方法见回滚脚本说明，须另行确认。
- **已验证（2026-12-16）**：`dotnet build Jogeoai.slnx`；不连库的规则与接口测试（哈希、格式伪装、大小、尺寸、错误码、ETag / 304、未登录 401、非成员 403、其他租户 404、OpenAPI 中文说明）；进程内 Kestrel 上声明长度超限的 413；隔离库 `jogeoai_app_channel_test_shot`（001–086）上 086 用应用账号执行、重放、回滚、回滚重放、再执行，以及上传与详情的 SQL 测试（stored、重复、并发重复、已存后换文件、哈希不一致、未声明、stale / 别的节点 / 别的租约版本 / 未提交、任务不存在、上传窗口、存储失败、残留对象、表不存在时 503；上传前后任务、检测、结果提交与积分不变）。**未验证**：本机 `jogeoai` 未执行 086，5260 未重建；没有真实采集端或真实设备上传过；网关请求体上限、S3 存储、生产量级未核对；未与前端、采集端真实联调；未发布。

## 等待模式、终端轻心跳与重试预算（079，2026-12-12；全部默认关闭；未在真实终端验证）

Trellis `12-12-app-collector-wait-api`（父任务 `12-12-app-collector-idle-dispatch` 的 API 部分）。线上契约见[共享契约](../.trellis/tasks/archive/2026-12/12-12-app-collector-idle-dispatch/design.md)，服务端实现与偏差见[任务设计](../.trellis/tasks/archive/2026-12/12-12-app-collector-wait-api/design.md)「实现偏差」。

- **能力协商**：`bindings/report` 响应可带 `capabilities`。`AppChannel:CandidateWait:Enabled=true` 时含 `candidate-wait-v1`、`terminal-heartbeat-v1`；已执行 079 时含 `failure-detail-v1`。一个都没有时省略该字段（与旧版逐字节一致）。采集端只有同时协商到前两项、且本地 `APP_COLLECTOR_DISPATCH_MODE=wait` 时才进入等待模式。
- **候选等待** `POST internal/collector/app/tasks/wait`（16 KiB，节点令牌）：长轮询至多 25 秒，返回 `{"candidates":[{bindingId, deviceId, platformCode, kind: lease|recheck, expiresInSeconds}], "retryAfterSeconds": null}`。等待期间不占数据库连接、不写任何内容、不进入领取事务；每个终端只保留一个在途等待（新的到达时旧的以空集合结束），客户端断开即注销。每个 API 实例只在有等待者时按 `ProbeIntervalMs`（默认 2 秒）跑一轮聚合只读查询（先 EXISTS 预检查），查询数与终端数、绑定数无关；结果、失败、绑定上报、运营恢复与免费体检建单之后进程内提前一轮。提示不是租约，正式领取仍走 `/leases`。提示不含题文、账号、品牌、租户、余额或其他节点信息。网关读超时须大于 40 秒，采集端此请求的超时不小于 `waitSeconds + 10`。
- **终端轻心跳** `POST internal/collector/app/terminal/heartbeat`（16 KiB，节点令牌）：刷新终端与其已批准绑定的最近出现时间（不改健康状态与停止原因），返回 `runtime` 与 `resync`。`resync` 在终端从未上报运行标识、运行标识不同或清单摘要（`inventoryRevision`，算法见任务设计）不同时为 true，直到下一次绑定上报成功。终端失联阈值仍为 max(`AppChannel:TerminalStaleSeconds`, 3 × 心跳间隔)。
- **失败细因**：`failures` 可带 `failureDetail`（受限枚举，未知值 400）；新失败码 `citation_incomplete`、`recording_failed` 处置同 `collection_timeout`、保留原码。后台尝试查询 `GET tasks/{taskId}/attempts` 的每条尝试多一个可空的 `failureDetail`。
- **重试预算**（`AppChannel:RetryPolicy:Enabled=true` 且已执行 079 才生效）：同任务同设备两次 not_sent 尝试间隔 ≥ `NotSentGapSeconds`（不超过 300 秒时被下面的 5 分钟重领间隔覆盖）；同一绑定 10 分钟内连续 3 次发题前 `contract_changed` → 冷却 15 分钟（事件 `contract_paused`），期满后的那一次试探再失败 → 停止 `contract_changed`（事件 `contract_review_required`），开关开启期间 ok 上报不解除，只能运营恢复；同一任务累计 4 次发题前 `contract_changed` → 停到截止（`last_block_reason = contract_retry_paused`，截止时记 `APP_NOT_COLLECTED_FAILED` 并释放积分）；同平台多设备同类异常只记一条聚合警告日志。更严格的停止原因与更长的冷却不被覆盖。截止前恢复被停任务没有入口（人工 SQL）。
- **截止补齐阻塞原因**：等待模式下不再有空领取，`CandidateWait:Enabled=true` 时截止处理先给仍没有原因的到期任务补上 `platform_paused` / `platform_unavailable` / `binding_stopped` / `credit_insufficient`。开关关闭时不执行，与旧版相同。

| 配置（API；Worker 读同名 `CandidateWait:Enabled`） | 默认 | 范围 |
|---|---|---|
| `AppChannel:CandidateWait:Enabled` | `false` | 关闭时两个新路由 404 `APP_CANDIDATE_WAIT_DISABLED` |
| `AppChannel:CandidateWait:ProbeIntervalMs` | `2000` | 500–10000 |
| `AppChannel:CandidateWait:HintTtlSeconds` | `20` | 5–120 |
| `AppChannel:RetryPolicy:Enabled` | `false` | 关闭时不启用 079 专项预算，通用跨设备退避仍生效 |
| `AppChannel:RetryPolicy:NotSentGapSeconds` | `60` | 0–3600（`NotSentPerDevice` 已于 2026-12-15 删除，配置了也不再读取） |
| `AppChannel:RetryPolicy:BindingContractStreak` / `BindingContractWindowMinutes` / `BindingContractPauseMinutes` | `3` / `10` / `15` | 1–20 / 1–1440 / 1–1440 |
| `AppChannel:RetryPolicy:TaskContractBudget` | `4` | 0–100（0 = 不限） |

取值无效时 API / Worker 启动失败。环境变量写法如 `AppChannel__CandidateWait__Enabled=true`。

- **079 发布顺序**：先执行 [079](../db/migrations/079_app_collector_wait.sql)（应用账号，`--default-character-set=utf8mb4`，依赖 049 / 051 / 075，只做加法、可重放；`collector_attempts` 的 CHECK 替换会重建该表一次）→ **同时**发布 API 与 Worker（两个开关保持默认关闭）→ 最后升级采集端。之后先在一个终端灰度：打开 `CandidateWait:Enabled`（API 与 Worker 同值），采集端设 `APP_COLLECTOR_DISPATCH_MODE=wait`；重试预算单独打开。回退只需把开关关回；需要移除结构时先回退采集端，再回退 API / Worker，最后执行 [079 回滚](../db/migrations/rollback/079_app_collector_wait_rollback.sql)（`collector_attempts` 已有新失败码的记录时拒绝执行）。
- **已验证（2026-12-12）**：`dotnet build Jogeoai.slnx`；隔离库 `jogeoai_app_channel_test_wait` 上 079 执行、重放、回滚、回滚重放、再执行；不连库的规则、登记表与接口形状测试；隔离库上的候选探测（过滤与零写入、500 ms 节奏的后台探测在一个周期内发现新任务）、轻心跳与 resync、截止补齐、重试预算开 / 关两套与失败细因，以及受影响的既有 App 领取、派单、截止与积分 SQL 测试（开关关闭）。**未验证**：本机 `jogeoai` 未执行 079，5260 API / Worker 未重建；没有真实终端或采集端调用过两个新接口；网关长轮询超时、多实例与生产量级下的探测执行计划未核对；未发布。

## 补采按新任务统计

- 品牌一键补采和后台「补采今日」沿用新建的任务 ID、检测和运行。内部 `POST /internal/collector/app/leases` 的 `task.backfill` 取自运行快照 `$.app.backfill`，只认 JSON 布尔值 `true`，同一任务重领不改变来源。
- 采集端用 `app_task_admitted` 统计通过绑定和历史租约检查的实际接收次数。`kind=new` 为首次领取，`backfill=true` 表示其中的补采；新任务不会继承同题旧任务的失败次数。`kind=retry` 为同一任务的后续租约，重放同一租约不重复计入。旧 API 缺少来源标记时记 `null`，不按问题内容推断。该事件不代表发题成功、结果接收或积分结算。
- `GET /api/v1/sites/{siteId}/app-collection/status` 按平台、周期和提问排除已被补采替代的旧 `cancelled` 检测。补采进行中、成功或再次未采集只算当前这次；历史记录不删除。主轮前的补采以紧接的到期轮次为截止，普通即时时隙规则不变。
- 不重置仍在排队的失败重试，不变更积分、设备与平台限速、验证停用或幂等规则。无迁移，先发布 API，再升级采集端，Worker 不变；旧采集端忽略新增字段。

## 0. 当前部署与历史记录

**2026-12-07，App 补采时隙（Trellis `12-07-collection-completeness-coverage`，无迁移；隔离库 SQL 测试通过，本机 API / Worker 未重启，真实时隙与真实设备未验证）**。

- **入口**：`POST /api/v1/sites/{siteId}/collection-runs` 由 API 进程在 App 计划下插入一个待处理的即时时隙（键为当地秒）。快照只保留要补的提问与平台，并附 `"backfill": {"keyHash": "<幂等键摘要>", "requeueCancelled": true}`。锁顺序与对账相同：站点 `FOR UPDATE` → App 计划行 `FOR UPDATE`。
- **补哪些组合**：
  - 本周期没有任务的组合，以及任务的检测已记为未采集（`cancelled`，积分已释放）的组合。
  - 仍在排队的组合不动，包括普通失败后等待重新领取的（检测仍为 `pending`）。所以同一组合不会有两条检测同时排队，也不会重复扣费。
  - 平台暂停（`collector_app_platform_states.paused_at` 非空）时不排队，响应里给出 `APP_PLATFORM_PAUSED`。（这一条与上一条「仍在排队的组合不动」已被 2026-12-17 的口径取代：开着的任务原地重新下发，暂停平台照常排队，见下一条记录。）
  - 周期还没开始的平台不补。
- **何时不插入**（不绕开即时时隙原有的条件）：
  - 租户未开放；
  - 没有 App 计划（`MONITORING_NOT_STARTED`）；
  - 计划暂停（`MONITORING_PAUSED`）；
  - 最近一个时隙为 `APP_CHANNEL_NOT_OPEN`；
  - App 计划（或已退役、仍残留启用行的 App 晚间计划）的常规时隙已到期、两者任一有未处理的时隙，或同一秒已有时隙（`SCHEDULED_SLOT_PENDING`）；
  - 可用积分不足 10（`CREDIT_INSUFFICIENT`）。

  同一个幂等键已插入过时，直接返回原时隙。
- **Worker 展开**：`CollectionScheduleStore.ProcessSlotAsync` 用 `JSON_EXTRACT(selection_snapshot, '$.backfill.requeueCancelled')` 读标记。只有值为 JSON `true`、时隙属于 App 计划且键是即时键时，才在覆盖判断里加 `chk.status <> 'cancelled'`。截止上限、创建下限、晚展开丢弃已过截止的组合、`fair_rank` 的规则不变。补采 Run 的审计快照 `$.app` 带 `backfill: true`；时隙与 Run 的幂等键仍为 `schedule:{计划}:{时隙键}`。常规时隙、普通即时时隙和免费体检的行为不变。
- **发布**：API 与 Worker 同版本发布，先停旧 Worker。旧 Worker 忽略标记，把补采时隙当普通即时时隙：已记为未采集的组合仍算覆盖，最坏结果是以 `MONITORING_ALREADY_COLLECTED` 跳过，不建 Run、不扣费（隔离库已模拟验证）。回滚只需回退 API 与 Worker 构建。
- **已知取舍**：
  - 补采任务的截止是本周期结束：该平台按当前频率与锚点、严格晚于补采时刻的下一个到期 App 时隙（`AppCycleRules.NextDueUtc`，`DeadlineFunc(..., backfill: true)`）。不套用普通即时时隙「同一天的到期时隙再往后推一个」的规则，所以 1天1次在主轮（默认 12:01）前补采截止当天主轮，当天主轮仍采。覆盖判断的上限与创建下限仍按即时时隙规则计算，同一周期里普通即时时隙排入的组合不会被再排一次。离周期结束很近时补采可能来不及采，到截止以未采集结束（通常为 `APP_NOT_COLLECTED_CAPACITY`），积分释放，不扣费；Worker 展开时截止已过的组合直接丢弃（由随后的常规时隙采集）。
  - `fair_rank` 从 1 开始，会排在其他品牌第 2 条及之后的提问前面。
  - 规划不看设备容量和绑定，没有可用绑定的平台会排队后以 `APP_NOT_COLLECTED_BINDING` 结束。
  - 不套用每轮 1000 次检测上限，沿用 200 个提问上限。

  复核口径见 [品牌监控配置 §10](brand-monitoring-config.md#10-复核与一键补采)。

**2026-12-17，补采不受采集端状态影响：开着的任务原地重新下发（Trellis `12-17-backfill-today-regardless-collector`，无迁移，只发布 API；隔离库定向测试通过，本机 5260 未重建，真实设备未验证，未发布）**。

- **入口**：品牌侧 `collection-runs`、管理员按模型「补采今日」、后台「全局补采」（`POST /api/v1/admin/monitoring/backfill-today`）共用 `AppMonitoringPlan.InsertBackfillSlotAsync`。周期口径不变（平台当前频率的周期，已采到或周期没开始的不补）。
- **开着的任务原地重新下发**（`RequeueOpenTasksAsync`，与补采同一事务，站点 → App 计划之后锁任务行 `FOR UPDATE OF task SKIP LOCKED`，锁内复核仍在 `AppDispatchSql.LeasableStatus`、`deadline_at > now`、检测仍为 pending / running）：
  - 只改 `next_attempt_at = UTC_TIMESTAMP(6)`、`last_block_reason = NULL`（含重试预算的 `contract_retry_paused`）、`failure_count = 0`、`updated_at`；
  - 不动 `status`、`lease_*`、`deadline_at`、`attempt_count`、`last_error_code`、检测与积分。租约已过期的任务本来就可领，下一次领取照常把过期租约记为那次尝试的失败；
  - 同设备 5 分钟重领、设备 100 秒冷却、绑定冷却、平台暂停与 `required_answer_mode` 是设备 / 绑定 / 平台上的门槛，不重置。
- **跳过**：设备持有有效租约的任务（`lease_until > now`），以及此刻被领取或截止处理锁住的任务，不改，计入结果的 `leasedCount`「正在采集中」，下次补采再看。
- **新排**：检测已作废（含验证码 / 模拟器被拒 / 限流提前关闭）或没有任务的组合，照旧排入带 `backfill` 标记的补采时隙，Worker 展开路径不变。
- **平台暂停**：不再以 `APP_PLATFORM_PAUSED` 跳过，暂停平台的组合照常排队 / 重新下发，结果列入 `pausedPlatforms`；领取路径仍按平台暂停挡住，恢复后才会被领取，周期结束仍未恢复的按未采集（`APP_NOT_COLLECTED_PLATFORM`）作废、不扣费。Worker 展开补采时隙本来就不按暂停过滤（隔离库已确认），所以 Worker 不需要发布。
- **积分**：重新下发不新增也不释放预留（常规时隙的 held 计费项原样保留，即时 / 补采任务仍在第一次领取时预留）。有新组合要排入且余额不足时整个 App 部分不补，开着的任务也不重置；只重新下发时不检查余额。
- **对任务与未采集原因的影响**：`failure_count` 清零后，到截止仍没采到时，未采集原因不再因失败次数判为 `APP_NOT_COLLECTED_FAILED`，改按保留的 `last_error_code` 与之后新写的 `last_block_reason` 判断（`AppNotCollectedRules.Resolve`）：重置后没有新的失败、也没有失败码时会落为 `APP_NOT_COLLECTED_CAPACITY`。重试预算按设备尝试行累计，重新下发后再遇一次发题前 `contract_changed` 会立即再次暂停（预算本意，不改）。被反复失败的任务会在每次补采后再被领取，由管理员人工触发，不自动循环。
- **回滚**：回退 API。已重置的任务只是提前可领取，不需要数据回滚。

**2026-12-15，同一设备 5 分钟后可以重新领取同一任务（无迁移，无 Trellis 任务；未发布）**。

- **起因**：原规则下，设备发过题（或可能发过、没有回报）就永久不能再领这条任务，没发出去的失败也最多 3 次。全部可用设备都试过之后，任务一直显示排队中，却没有设备能领；任务仍在排队时一键补采也不会重新建任务。
- **领取规则**：同一节点、同一虚机对同一任务，从上一次尝试最晚可能发题的时刻起（已发题取发题时间，发送状态未知取失败时间，没发题取失败时间，没有回报取租约截止），满 5 分钟（`AppPoolRules.SameTaskRetrySeconds = 300`）就可以再领、重新提问，不限次数。仍在租约中的尝试始终排除。正式领取与候选探测共用 `AppDispatchSql.DeviceMayTake`。其他设备不受影响，设备 100 秒冷却、积分预留（每条检测只预留一次）、失败处置与截止判定不变。
- **配置**：`AppChannel:RetryPolicy:NotSentPerDevice` 删除，配置了也不再读取；`NotSentGapSeconds` 保留，大于 300 秒时才比 5 分钟更严格。
- **采集端**：`apps/collector/src/app-channel/node.ts` 不再拒绝同一设备领到自己试过的任务，只拒绝答案已被接受的任务以及人工验证、限流类停止的既有规则。
- **发布顺序**：先升级采集端（它只执行服务端发出的租约，单独上线不改变行为），再**同时**发布 API / Worker。反过来的话，旧采集端会每 5 分钟把重领拒成 `app_crashed`（计入失败、退避 30 分钟）。回滚只需退回源码，先退服务端。
- **验证（2026-12-15）**：构建通过；隔离库 `jogeoai_app_channel_test_1215c`（001–085）上 `AppLeaseSqlTests`、`AppDeviceDispatchSqlTests`、`AppCandidateWaitSqlTests`、`AppCollectorWaitRulesTests` 70 项通过；其余 App SQL 测试类 112 项中 5 项失败，均不经过领取规则（模型目录行数、统计口径与残留审计行、缺少 collector pool 测试库，以及一项单独重跑即通过的锁竞争用例）。采集端 `node.test.ts` 80 项通过。真实终端、本机 5260 未重建，未发布。

**2026-12-02，发题前失败不占设备机会、旧周期任务不算覆盖（Trellis `12-02-app-not-sent-retry-and-coverage`，无迁移；领取规则已被 2026-12-15 的 5 分钟规则取代）**。

- **起因**：12-02 本机 App 渠道全天零采集。11-26 按每周建的 Run 还剩 46 条任务，12-01 在两台模拟器上各试过一次，全部是发题前失败（`not_sent`，主要是 `device_offline`），按原规则「每台设备对同一任务只试一次」再也没有设备能领；同一批任务的截止时间（12-03 09:11）又恰好等于 12-02 每日时隙的覆盖上限，于是 12-02 09:11 的 App 时隙以 `MONITORING_ALREADY_COLLECTED` 跳过。
- **领取规则**：一台设备对一条任务，只有在已发题、不确定有没有发（`unknown`）、或者没有任何回报（含租约过期）之后才不能再领；确定没发题的失败不占机会，但同一设备对同一任务累计 3 次后不再领。其他设备不受影响。失败处置、积分预留（每条检测只预留一次）、设备 100 秒冷却、截止判定都不变。
- **采集端**：同一设备再次领到自己上次确定没发、失败回报已送达且无冲突的任务时，正常执行，不再以 `app_crashed` 拒绝；其他情况照旧拒绝。改动在采集端仓库 `apps/collector/src/app-channel/node.ts`。
- **覆盖判定**：非每周的平台，任务还要求创建时间不早于本周期上限往前推两个频率周期；旧周期留下的任务不再吞掉新时隙。每周平台不变。
- **发布顺序**：先同时重启 API 与 Worker，再重启采集端。任一侧单独上线都不会比之前更差。回滚只需退回源码。
- **验证**：见 Trellis 任务记录；部署记录在本段下方补充。

**2026-12-16，每天只有一轮、频率只留三档（Trellis `12-16-monitoring-three-rounds-api`，迁移 [088](../db/migrations/088_monitoring_single_round_frequency.sql)；源码完成；本机 `jogeoai` 已于 2026-12-16 执行 088，未发布）**。App 与官方接口同为 1天1次 / 3天1次 / 1周1次，App 晚间计划退役，规则见第 1 节「三档频率」。发布顺序：（新版）087 → **同时**发布 API 和 Worker → root 执行 088 → 发布前端，完整步骤见 [品牌监控模型配置说明](brand-monitoring-config.md) §6 / §7。

**2026-11-30，手机 App 支持全部五档频率（历史口径，已被上一段取代；Trellis `11-30-monitoring-unified-frequency`，迁移 [055](../db/migrations/055_monitoring_every_three_days.sql)）**。App 目标和 App 团队单元格可选 1天2次 / 1天1次 / 2天1次 / 3天1次 / 1周1次，周期随频率变化，新增 App 晚间计划（21:11）；规则见第 1 节「五档频率」。1周1次的 App 目标行为不变：时隙键、截止和 Run 幂等键与此前逐字节相同。发布顺序：先在目标库执行 055，再**同时**发布 API 和 Worker（旧 Worker 永远不会让非每周的 App 目标到期），最后发布前端；未执行 055 时，给 App 写入 weekly 以外频率的保存返回 503 `FREQUENCY_SCHEMA_NOT_MIGRATED`。本机 055 部署与真实时隙待验项见文末「2026-11-30，App 全频率」。迁移、回滚的完整步骤见 [品牌监控模型配置说明](brand-monitoring-config.md) §6 / §7。

**2026-11-30，本机 `jogeoai` 补执行 [054](../db/migrations/054_app_device_status.sql)**。当天 11:39 启动的 5260 API 已包含 054 代码，但库仍停在 053，后台设备管理页因 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED` 显示「后端尚未完成升级」。用应用账号、utf8mb4 客户端执行，执行前没有备份（只新增可空或带默认值的列，可用回滚脚本移除）。执行后 5 列齐全，原有 2 个节点、3 台模拟器保留。API 未重启：用临时系统管理员会话（验证后已删除）请求 `devices`、`nodes`、`enrollment-codes` 均返回 200，不带会话返回 401。两个节点分别为失联（最后上报 11-19）和已停用，没有在线采集端，因此迁移前后都没有发生派单；没有在浏览器中重新查看页面，也没有用支持新字段的采集端实际上报。

**2026-11-29 前端监控配置页**。对目录返回 App 目标的租户，团队默认配置和品牌弹窗在同一矩阵分别展示 API 和 App。App 固定快速回答、每周一次，可独立勾选。团队汇总跟随品牌的分渠道预估，品牌弹窗另列各平台容量、排队与提问排除原因。品牌恢复跟随后，团队未选择的 App 会停用。页面和夹具验收范围见[监控配置页验证记录](../.trellis/tasks/archive/2026-11/11-29-monitoring-config-page-rework/verification.md)。

**2026-11-28**，本机 `jogeoai` 已执行 [053](../db/migrations/053_app_node_enrollment.sql)，API / Worker 已重启。迁移时原有 1 个节点回填为已激活，回填 2 台模拟器，保留 12 条绑定。终端授权、配额与模拟器管理见第 4.1、4.2 节；本次运行证据与现场验收项见 [053 验证记录](../.trellis/tasks/archive/2026-12/11-28-collector-device-auth-api/verification.md)。以下按日期保留 049–052 阶段的部署记录。

> **2026-11-27 更新（Trellis `11-27-sec-app-node-binding-approval`，本机已部署）：绑定审批、节点设备上限、心跳总时长上限。** 依赖迁移 [052](../db/migrations/052_app_binding_approval.sql)（回滚 [rollback/052](../db/migrations/rollback/052_app_binding_approval_rollback.sql)）。本机 `jogeoai` 已于 2026-11-27 用应用账号执行 052（执行前备份 `.backups/jogeoai-db-pre-052-20261127-220615.sql.gz`），API / Worker 已于同日 22:07 用新构建重启，健康检查为 200；SQL 用例已在本机隔离测试库运行并通过（457 项）。需要系统管理员会话的接口和真实采集节点没有验证，其他库没有执行 052，见第 7 节。发布顺序：先执行 052，再同时发布 API 与 Worker。内容：
> - 采集节点新上报的绑定登记为 `stopped` / `disabled_by_operator` 且未批准，运营调用恢复接口批准后才能领取任务（4.2 节）。
> - 每个节点可登记的不同设备数默认最多 4 台，超出的绑定在上报响应的 `rejected` 里以 `device_limit_exceeded` 返回，不入库（4.1 节）。
> - 未批准绑定的失败上报不写事件、不改任何状态；验证熔断和“全部绑定都被 App 拒绝”只统计已批准的绑定（4.3 节）。
> - 心跳不能把一次租约续到领取后 1800 秒（`AppChannel:MaxLeaseTotalSeconds`）之后，也不能超过任务的截止时点（第 2 节）。
> - 运营视图和告警区分“待批准”和“运营停用”（4.2、4.6 节）。
> - 不新增停止原因的取值，采集端的请求和响应结构不变，采集端不需要升级。残余风险见第 7 节。

> **2026-11-27 源码更新（Trellis `11-27-app-first-cycle-now`；该任务自身的验收未做，但本机 API / Worker 在 2026-11-27 22:07 随安全修复一起重启后已在运行这部分代码，重启后没有产生新的时隙、任务或积分流水）：新配置当天立即采集。** 新启用的 App 平台、新建 / 启用 / 导入的提问、平台范围新加入 App 平台的提问，保存后不再等次日或下一周：App 计划在对账时插入一条「即时时隙」（键 `yyyyMMddTHHmmss`，当地时刻到秒），Worker 下一轮（约 10 秒）展开成采集任务。只展开当前周期还没有排过的「提问 × 平台」：某个组合只要有截止时间晚于本时隙的 App 任务（任何状态），就不再重复。即时周期的截止是该平台下一个常规 09:11 时隙，所以每周节奏不变；新启用平台的锚点改为启用当天（原为次日），之后每周同一星期几 09:11。当天 09:11 常规时隙里已排过的组合被剔除，全部剔除时记 `skipped / MONITORING_ALREADY_COLLECTED`。不插入的情况：租户不在 `Collector:AppTenantIds`、计划暂停、常规时隙已到期待 Worker 处理、本计划还有 pending 时隙、所有组合都已覆盖或会被提问检查 / 平台入口筛掉。积分、派单、设备间隔、截止处理都不变；不需要 migration。**须先发布 Worker 再发布 API**（旧 Worker 展开即时时隙时不做覆盖筛选）。本机的 API 与 Worker 已在 2026-11-27 22:07 同时重启到包含这部分代码的构建。设计与验收见该任务的 `design.md`、`prd.md`。

> **2026-11-19 更新：device-v1 已部署到本机。** 按设备派单、设备级 100 秒问题冷却（从实际发题时刻起算）、失败后同一任务转给其他设备，取消绑定和平台间隔、每日配额等约束。来源是 Collector 仓库 `.trellis/tasks/11-18-app-device-dispatch-retry/` 的补丁，测试结果见那里的 `verification.md`。执行 051 前，用 root 全库备份到 `.backups/jogeoai-db-pre-051-20261119-114756.sql.gz`；用应用账号执行 [051](../db/migrations/051_app_device_dispatch.sql)，只新增 `collector_app_device_attempts` 一张表，App 任务数不变（pending 60、succeeded 55、terminal_failed 5），执行时没有在途租约。API 与 Worker（监控模式 `--MonitoringOnly=true`，与重启前相同）已用新构建重启，健康检查为 200，OpenAPI 已包含 `device-v1` 和尝试历史接口。051 没有回滚脚本，回滚做法是回退源码，表保留。还没有采集节点用 device-v1 接入过，也没有做两台模拟器的联调。下文中“绑定 100 秒、平台 30 秒间隔”等派单规则已经不再适用。

**2026-11-17 的 049 快照**

- **当日源码已完成，本机已部署，尚未对任何租户开放。** 阶段 0–10 的代码在隔离库（`jogeoai_app_channel_test` 等，名称都含 `_test` 或 `_app049`）上通过了各阶段的定向测试和兼容性回归；这些隔离库已在 2026-11-17 部署后按用户确认删除，重跑 SQL 测试时按 `research/preflight.md` 0.7 重建。
- **本机 `jogeoai` 已执行 049（2026-11-17 22:16，用户确认后）。** 执行前用 root 备份到 `~/jogeoai-backups/jogeoai-pre049-20261117-221551.sql.gz`；用应用账号执行，1 秒完成。表从 118 张变为 124 张，现有各表的行数和关键内容哈希不变。API 与 Worker 已用新构建重启（Worker 为完整模式），`/health/live`、`/health/ready` 均为 200。详见 `verification.md`“闸门 7”。其他运行库没有执行 049。
- **真实请求只做过只读核对。** 重启后对本机 API 做了几个只读请求：目录和站点目标里没有 App 行；App 采集状态为未开启；不带令牌调用采集节点接口、不带会话调用运营接口都返回 401。没有任何采集节点接入，也没有用真实设备做过端到端验证。
- **默认不对任何租户开放。** `Collector:AppTenantIds` 默认为空。提问检查规则（DC-01）还没有经过用户确认，确认之前保持为空，或者只放测试租户。（2026-12-15 更新：用户决定 App 渠道可对全部租户开放，见第 2 节 `AppChannel:OpenToAllTenants`；国内模型默认走 App 渠道。）
- **当日的采集器和前端状态**：2026-11-17，采集器尚未接入这些接口，前端尚未展示 App 行。
- 接口约定第 9 节（给采集器）已与源码逐项对照，还没有用 Collector 仓库的 zod 契约校验过，因为子任务 B 还没有提供契约。

## 1. 模块概览

> 本节的目标、计划、频率与计费是 094 执行前的旧版口径，新版见本文开头与[国内平台主备渠道](platform-collection-routes.md)。平台、绑定、设备间隔、结果与运营两版相同。

App 渠道把“在安卓模拟器上的 App 里提问”当作一种正式的监控目标：

- **目标身份**：Provider `app_collector`，采集模式 `app`，引擎是平台代码，国家和语言固定为 CN / zh-CN，只支持快速回答。频率 2026-12-16 起为三档（1天1次 / 3天1次 / 1周1次；源码完成、未发布），见下文「三档频率」。
- **平台**：豆包、DeepSeek、腾讯元宝、千问、Kimi、智谱清言，共 6 个可用平台。文心一言的入口存在，但种子就是停用的，原因是 `APP_CONTENT_UNREADABLE`。
- **目标键**：`CollectionIdentity.TargetKey("app_collector", engine, "app", "CN", "zh-CN")`。它与同平台 API 目标的键不同，现有的目标键都没有变。
- **原有配置与旧客户端默认集合**：App 没有加入 `AnswerProviderDefinition.All`。主计划、夜间计划、立即采集、手动采集、默认统计口径都不包含 App。
  - 立即采集和手动采集里如果带了 App 目标，返回 400 `APP_TARGET_NOT_ALLOWED`。
  - 有三处文章相关功能不筛选来源，App 回答里带 URL 的引用照常计入：文章监控、文章列表的被引次数、引用发现。团队汇总的“被引用文章数”取自文章监控，所以也包含 App 引用（用户 2026-11-17 决定）。
- **App 计划**：每个开启了监控的品牌有一个单独的 App 计划 `jogeoai:auto-prompt-monitoring:app:v1`，每天在主轮时刻物化（默认 12:01，可在后台系统设置修改，见[监控轮次时刻说明](monitoring-round-times.md)；迁移 080 起，原 09:11；与每日监控主计划同时），时区与主计划相同。目标按各自频率到期，到期后建一个周期 Run 和对应的任务；1周1次的截止时间是 7 天后，其他频率见下文「三档频率」。
  - App 计划独立于主计划：只启用 App 目标的品牌也可以开启监控。
  - 品牌有主计划时，App 计划的启用状态跟随主计划；没有主计划时，App 计划自己的 `enabled` 就是开关。
  - 新启用的 App 目标、新增的提问立即开始第一个周期（即时时隙，2026-11-27 源码，见第 0 节）；之前是从次日开始。
- **三档频率**（2026-12-16 源码完成，未发布；取代 2026-11-30 的「五档频率」）：每天只有一轮监控，App 计划在每日监控时刻（默认 12:01）一个时隙。
  - **频率**：1天1次（默认）/ 3天1次 / 1周1次（`daily` / `every_three_days` / `weekly`），与官方接口相同；「1天2次」「2天1次」取消，写入返回 400。已保存的旧值读取时按 `twice_daily → daily`、`every_other_day → every_three_days` 解释，迁移 088 改写。
  - **到期**：锚点为空的 App 目标不到期；时隙日期不早于锚点后，1天1次每天到期，3天1次按（时隙日期 − 锚点）能被 3 整除时到期，1周1次与锚点同一星期几。锚点在目标首次启用或频率改为 3天1次 / 1周1次时写为当天，规则同 API 目标。
  - **App 晚间计划已退役** `jogeoai:auto-prompt-monitoring:app-evening:v1`：不再新建、启用或运行；App 计划对账时已启用的行一律停用（`enabled = FALSE`、`next_slot_at = NULL`），Worker 领取到仍启用且到期的晚间计划时同样停用并跳过，不建时隙；经计划接口修改返回 400 `INVALID_SCHEDULE`；暂停 App 计划不再连带处理它。名称继续保留。退役前已物化的晚间时隙：计划行仍启用时按 App 路径收尾（建周期 Run 与任务），计划已停用时按 `SCHEDULE_DISABLED` 跳过；已建的任务照常到截止。补采的「定时采集进行中」判定仍读它的待处理时隙。
  - **截止**：每个平台单独计算，等于该平台按其频率与锚点、在本时隙之后的下一个到期 App 时隙：1天1次 → 次日、3天1次 → 3 天后、1周1次 → 7 天后的每日监控时刻（改时刻时在途截止随之移动，见[监控轮次时刻说明](monitoring-round-times.md)）。即时时隙：先找该频率下即时时刻之后的下一个到期常规时隙，若它与即时时隙在同一个当地日期，截止取这个常规时隙自己的截止，否则截止就是这个常规时隙。已在途、截止为旧 21:11 的任务不改写，按原截止结束。
  - **改频率**：由低频改为高频（如每周改为每天）立即按新频率判定覆盖，按旧频率排出的长截止任务不再挡住新周期；过渡期同一「提问 × 平台」可能多采一次，按实际检测计费。旧任务照常领取和结算。
  - **容量、预估、状态**：周需求 = 通过检查的提问数 × 该频率每周轮数（7 / 7/3 / 1，向上取整），容量公平分配按需求加权；预估的每周检测数、积分和预计首次结果时间按单元格频率计算（容量只体现在 `platforms` 的 `expectedUncollected` 与 `firstResultAt`，实际扣费仍按采到的检测）；采集状态的「当前周期 / 上一周期」以该目标频率的到期时隙为界，周期开始一律归 App 计划。每日汇报仍以「每周」为单位。
  - 2026-11-30 至 2026-12-16 的「五档频率」（含 1天2次 的 App 晚间计划 21:11、2天1次）是历史口径，见本文历史版本与归档任务 `11-30-monitoring-unified-frequency`。
- **采集节点**：一台电脑上运行一个采集节点。一条“绑定”是设备 × App × 账号。全部节点的绑定组成一个全局账号池，不属于任何租户，共同消化同一个任务队列。节点经 `/internal/collector/app/*` 领取和提交，用节点自己的令牌认证。
- **设备间隔**：device-v1 下，一台模拟器同时只持有一个租约。发送已确认时，下一次提问最早在服务器登记发送的 100 秒后。
- **计费**（迁移 080 起，Trellis `12-14-monitoring-round-1201`）：常规时隙（每日监控时刻，默认 12:01；含已退役 App 晚间计划停用前留下的时隙）在时隙执行时一次性预留整轮积分，形状与 API 整轮预留相同（一条预留、一条 reserve 流水 `monitoring:reserve:<runId>`），另为每条检测写一个 held 计费项（快速 10、深度 15）；余额不够整轮时时隙记 `skipped` / `CREDIT_INSUFFICIENT`，不建运行。主轮这一轮还要求余额同时够每日监控主时隙（合并判断，见 README「每日监控轮次改 12:01」）。领取时见到 held 计费项不再预留。即时时隙、补采时隙和免费体检仍按次预留：任务第一次被领取时为这一条检测预留，领取的条件是租户可用积分不少于这一次的价格，不为 API 监控留保护额。采到有效回答时结算，任务终态或到截止时释放。
- **未采集**：到截止还没有成功的检测，状态置为 `cancelled` 并写原因码（`APP_NOT_COLLECTED_CAPACITY` / `_CREDIT` / `_BINDING` / `_PLATFORM` / `_FAILED`），不计入失败数。
- **结果**：回答写入 `visibility_checks`（`capture_mode=app`）。带 URL 的引用进入引用表；无链接来源在回答详情展示，并贡献新版报表的「有来源回答」与「仅无链接来源回答」覆盖数；域名、URL 和文章引用排行使用可验证链接。
- 新版统计使用 [全渠道统计契约](all-channel-analytics.md)，App 历史默认进入新版报表。
- **旧版统计**：只有请求里明确带 `captureMode=app&provider=app_collector` 时才是 App 口径；`app` 不能与其他采集模式出现在同一个筛选里，否则返回 400 `INVALID_FILTER`。引用域名汇总一族用 `channel=api|app` 参数，默认是 `api`。团队汇总、文章工作台和 MCP 只读工具首期不提供 App 口径。
- **运营**：系统管理员接口 `/api/v1/admin/collector-app/*`，以及 Worker 的每日告警汇报。汇报首期只存档、不发送。

主要源码位置：

| 部分 | 文件 |
|---|---|
| 定义与规则 | `src/Jogeoai.Domain/AppChannelDefinition.cs`、`AppPromptRules.cs`、`AppCycleRules.cs`、`MonitoringProviders.cs` |
| 计划与周期 Run | `src/Jogeoai.Infrastructure/AppMonitoringPlan.cs`、`AppCollectionStore*.cs` |
| 账号池、领取与结果 | `src/Jogeoai.Infrastructure/AppCollectorPoolStore*.cs`、`AppCreditReservations.cs` |
| 容量、预估、状态 | `AppCapacityQuery.cs`、`AppMonitoringEstimate.cs`；旧版另有 `AppCollectionStatusQuery.cs`，新版源码已删除 |
| 告警与每日汇报 | `AppAlertQuery.cs`、`AppDailyReportStore.cs`、`src/Jogeoai.Worker/AppDailyReportWorker.cs` |
| 接口 | `src/Jogeoai.Api/Controllers/AppCollectorController.cs`、`AppCollectorAdminController.cs`；旧版另有 `AppCollectionStatusController.cs`，新版源码已删除 |
| 迁移是否已执行 | `src/Jogeoai.Infrastructure/AppChannelSchema.cs`（未执行时 App 相关入口返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`） |

## 2. 配置项

| 配置 | 进程 | 默认值 | 说明 |
|---|---|---|---|
| `Collector:AppTenantIds` | API 和 Worker | 空 | 已开放 App 渠道的租户 ID 数组，写法与 `Collector:ChinaTenantIds` 相同（环境变量用 `Collector__AppTenantIds__0`、`__1` …）。无法解析为 GUID 的条目会被忽略。为空、缺失或不含某个租户时，对该租户：目录、站点目标和团队默认里都不返回 App 行；保存或预估带 App 目标时返回 400 `TARGET_NOT_ALLOWED`；App 时隙按 `skipped / APP_CHANNEL_NOT_OPEN` 跳过，不生成任务。已有的 App 行保留，不会被停用或删除。**API 和 Worker 必须配置成相同的值。** |
| `AppChannel:OpenToAllTenants` | API 和 Worker | `false` | 2026-12-15 新增（Trellis `12-15-new-user-monitoring-autostart`）。为 `true` 时 App 渠道对全部租户开放：每个租户都按已开放处理（目录、站点目标、团队默认、时隙、领取、容量、截止、后台目录），不再看 `Collector:AppTenantIds`；为 `false` 时按名单，与之前一致。非布尔值启动失败（只报键名）。环境变量 `AppChannel__OpenToAllTenants`，`deploy/compose.yml` 经 `APP_CHANNEL_OPEN_TO_ALL_TENANTS` 同时传给 API 与 Worker。**API 和 Worker 必须配置成相同的值**；回滚即两边同时改回 `false` 重启。按用户 2026-12-15 决定开启时跳过 DC-01 的前置约束；打开前先按生产数据量核对领取 / 容量 / 截止查询的执行计划。 |
| `AppChannel:AutoApproveBindings` | API | `true` | 配额内的新绑定按健康状态自动批准。设为 `false` 时，须由运营逐条恢复批准。仅影响新登记的绑定。 |
| `AppChannel:TerminalStaleSeconds` | API | `180` | 终端在线状态的失联阈值，60–3600 秒。仍有旧节点每 5 分钟上报时设为 660 秒；确认全部改为 60 秒全量上报后恢复 180 秒。原有 15 分钟失联告警口径沿用。2026-12-09 起这个值是下限：实际阈值 = max(配置值, 3 × 心跳间隔)，心跳间隔是后台「采集参数」里的值（见表后「采集参数」）。心跳间隔为默认 60 秒时，配置值不低于 180 的照旧，低于 180 的按 180 生效；心跳间隔调到上限 300 秒时阈值至少 900 秒。 |
| `Collector:RateLimit:ActivationPermitPerMinute` | API | `10` | 短期授权码激活每分钟的请求上限，至少 1。可信客户端地址分别计数，无法辨认来源的请求共用一个桶。 |
| `AppChannel:MaxLeaseTotalSeconds` | API | `1800` | 一次租约从领取起最多可以续到多少秒（2026-11-27）。心跳把新的截止时间取“现在 + 延长秒数”“领取时刻 + 这个值”“任务的截止时点”三者中最早的一个；领取已超过这个值，或任务已过截止时点时，心跳返回 409 `STALE_LEASE`，租约不再延长，按已有的截止时间自然到期。必须是 900–86400 之间的整数，否则 API 启动失败（下限 900 是单次租约的上限）。环境变量写法 `AppChannel__MaxLeaseTotalSeconds`，`deploy/compose.yml` 里没有这一项，需要改默认值时自行加到 api 服务的 `environment`。 |
| `AppChannel:DailyReport:Enabled` | Worker | `true` | 为 `false` 时不注册每日汇报任务。 |
| `AppChannel:DailyReport:LocalTime` | Worker | `09:30` | 每天生成汇报的本地时刻，格式 `HH:mm`；无法解析时按默认值。 |
| `AppChannel:DailyReport:TimeZone` | Worker | `Asia/Shanghai` | 本地时刻所在的时区；无法识别时按默认值。 |
| `AppChannel:DailyReport:PollInterval` | Worker | 1 分钟 | 检查是否到期的间隔。 |

- 每日汇报只在完整模式的 Worker 里注册，用 `--MonitoringOnly=true`、`--ResearchOnly=true`、`--ReputationOnly=true` 这些分拆模式启动时不运行。App 截止处理（`AppDeadlineWorker`，每 30 秒一次）与 App 时隙的物化（`CollectionScheduleWorker`）注册在一起，完整模式和 `MonitoringOnly` 模式都运行。注册方式只读代码核对过，没有用真实进程验证。
- 重启后只补当天的汇报，不补之前漏掉的日子。
- 首期没有任何发送配置。汇报的发送状态记为 `not_configured`，不会发出任何网络请求，也没有机器人地址之类的配置项。
- 新终端从激活接口取得节点令牌，由采集端存入专属私有目录（0700）的凭证文件（0600）。兼容脚本使用原有登记、轮换接口和环境变量。

**采集参数：心跳间隔与网页探测间隔（2026-12-09，Trellis `12-09-zero-touch-heartbeat-interval`，迁移 [068](../db/migrations/068_collector_runtime_settings.sql)）**

这两个值不在配置文件里，而是存在库里（`collector_runtime_settings`，固定一行），由系统管理员在后台「设备管理」页的「采集参数」里修改。保存后不需要重启 API、Worker 或采集端。全局只有一组，不能按终端单独设置。

| 参数 | 默认值 | 范围 | 作用 |
|---|---|---|---|
| 心跳间隔 | 60 秒 | 15–300 秒 | App 终端的全量上报 |
| 网页探测间隔 | 120 秒 | 60–300 秒 | 安卓网页采集已于 2026-12-11 下线，只为兼容保留，不参与任何判定 |

- **管理接口**：`GET / PUT /api/v1/admin/collector-runtime-settings`，只限系统管理员（未登录 401，不是系统管理员 403）。
  - `GET` 返回两个值、各自的范围与默认值、最后修改人和时间。
  - `PUT` 的心跳间隔必填；网页探测间隔可省略（保留库内原值，2026-12-11 起），给出时仍须在范围内。不合规时 400 `INVALID_RUNTIME_SETTINGS`。带 `expectedUpdatedAt` 且与当前最后修改时间不一致时 409 `COLLECTOR_RUNTIME_SETTINGS_CONFLICT`。值没有变化时不写入。
  - 每次实际变更在同一事务里向 `collector_app_events` 写一条 `runtime_settings_changed`，记录操作者和两个参数的旧值、新值。
- **生效时间**：API 与 Worker 各自在进程内缓存 30 秒。处理保存请求的那个进程立即生效，其他进程最长 30 秒。采集端从下一次响应里读到新值，最长晚一个旧周期。
- **下发给采集端**：激活（`POST /internal/collector/app/activate`）和 App 绑定上报（`bindings/report`）的响应末尾多了一个成员（原先的网页绑定列表与网页在线心跳已随安卓网页采集于 2026-12-11 删除） `runtime: { heartbeatIntervalSeconds, webProbeIntervalSeconds }`，不会为 null。原有成员和取值都没有变，旧采集端忽略它即可。
- **终端自报间隔**：App 上报的 `terminal` 可带 `heartbeatIntervalSeconds`（正在使用的值，1–86400 的整数）；网页探测间隔只有已删除的网页在线心跳会记录，现存值为历史数据。服务端记在 `collector_app_nodes.reported_heartbeat_seconds`、`reported_web_probe_seconds`，`GET nodes` 的每个终端返回 `reportedHeartbeatSeconds`、`reportedWebProbeSeconds`（可空）。自报值只用于展示，不参与任何阈值；上报里不带时对应的值被清空，旧采集端一直为空。
- **阈值随间隔联动**（都不低于 068 之前的值，所以把间隔调短不会让判定比原来更严）：
  - 终端失联 = max(`AppChannel:TerminalStaleSeconds`, 3 × 心跳间隔)；
  - （安卓网页侧的设备与探测新鲜度已随安卓网页采集于 2026-12-11 删除）；
  - 15 分钟的失联告警、绑定离线和容量口径不变。
- **设备数口径**（同一任务里统一）：设备配额的判定、`PUT nodes/{nodeId}/max-devices` 调低上限时的下限、终端视图的设备数，都按「App 绑定的设备 ∪ 设备行（`collector_app_devices`）」计数，同一终端的同一设备只算一台。历史上由网页采集登记、没有任何 App 绑定的设备行也占一个名额。
- **页面**：设备管理页头部的「采集参数」入口只对系统管理员显示。终端头显示终端自报的间隔，与当前设置不一致时标「尚未生效」，已上报过但没有自报值的终端显示「旧版采集端，按 60 秒上报」。设备行「近期未上报此模拟器」的阈值是 max(90, 3 × 心跳间隔) 秒。
- **发布顺序**：先在目标库执行 068（应用账号即可，`--default-character-set=utf8mb4`，依赖 049，只做加法、可重放）→ **同时**发布 API 与 Worker → 发布前端 → 最后升级采集端。采集端升级之前修改间隔只影响服务端阈值（只会放宽），终端仍按 60 秒上报。
- **未执行 068 时**：所有读取按默认值 60 / 120 运行，采集接口照常工作并下发默认值，终端自报间隔不记录；只有上面两个管理接口返回 503 `COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED`。
- **回滚**：把两个值改回 60 / 120 即恢复原行为。需要移除结构时先回退采集端和前端，再回退 API / Worker，最后执行 [068 回滚](../db/migrations/rollback/068_collector_runtime_settings_rollback.sql)（删表、删两列）。
- **验证范围**：隔离库上的定向测试、前端单测和夹具预览已通过。本机 `jogeoai` 已于 2026-12-09 执行 068 并重建 API 与 Worker 容器，用系统管理员会话在真实接口上核对了读取、保存、409、400 和审计事件，见[本机状态核对](local-state-verification.md)与[验证记录](../.trellis/tasks/archive/2026-12/12-09-zero-touch-heartbeat-interval/verification.md)。**未验证**：真实终端。采集端尚未按[采集端说明](../.trellis/tasks/archive/2026-12/12-09-zero-touch-heartbeat-interval/collector-brief.md)升级，没有终端自报过间隔，也没有终端调用过网页在线心跳，改间隔后的上报节奏和在线保持都没有观察过。其他运行库是否已执行 068 不能由本机推导。

## 3. 部署顺序

1. **备份目标库。**
2. **在目标库执行 049**（mysql 客户端加 `--default-character-set=utf8mb4`）。
   - 049 只做加法，可以重复执行。重放不会把运营停用的 App 入口重新启用，也不会改回已调整的限速。
   - 可以用应用账号执行，不需要 root。049 不建触发器，`collector_app_events` 的“只追加”由代码保证。
   - 049 改动了 4 张现有表，`collector_platforms` 完全不动：
     - `visibility_checks`：`capture_mode` 的 CHECK 增加 `app`，新增 `app_binding_id`。
     - `collector_platform_entries`：`channel` 的 CHECK 放开为 `consumer_web` / `consumer_app`，新增 `unavailable_reason`，并插入 7 条 `consumer_app` 入口。
     - `collector_tasks`：`channel` 的 CHECK 同样放开，新增 5 列和 App 领取用的索引。
     - `collector_attempts`：新增 `app_binding_id` 和索引，失败码的 CHECK 增加 App 的取值。
   - 049 另外新增 6 张表：`collector_app_nodes`、`collector_app_bindings`、`collector_app_platform_states`、`collector_app_events`、`collector_app_daily_reports`、`prompt_app_exclusions`。
   - **大表提示**：替换 `visibility_checks` 的 CHECK 会重建整张表。本机 `jogeoai`（2,262 条检测）上整个 049 用了 1 秒；更大的库没有测过要多久、锁表多久，执行前先评估，并先停 API 与 Worker。
   - 执行后核对：表数量比执行前多 6 张；`consumer_web` 入口不变；`consumer_app` 入口 7 条，其中 6 条启用；平台状态 7 行，间隔都是 30 秒；没有新增触发器；没有遗留名为 `jogeoai_049_*` 的存储过程。
3. **同时发布 API 和 Worker。** 两者都读 `Collector:AppTenantIds`，Worker 负责 App 时隙、截止处理和每日汇报。发布后检查 `/health/live`、`/health/ready`。
4. **保持 `Collector:AppTenantIds` 为空**，确认没有任何 App 时隙生成任务，现有品牌的站点目标、预估和主计划时隙与部署前一致。
5. 等 DC-01 确认、子任务 B 和 C 完成并做完全链路验证之后，才把租户加进 `Collector:AppTenantIds`，并且 API 和 Worker 要同时改。

**迁移 052（2026-11-27，绑定审批与节点设备上限）** 在 049–051 之后执行，同样先备份、加 `--default-character-set=utf8mb4`：

- 只加两列和一个 CHECK：`collector_app_bindings.approved_at`（可空）、`collector_app_nodes.max_devices`（默认 4，CHECK 1–64）。不改 `ck_collector_app_bindings_stop_reason`，没有新的停止原因。
- 回填：已有绑定的 `approved_at` 取登记时间（全部视为已批准，状态不变）；已有节点的上限取 4 与已登记设备数中较大的一个。
- 可重放：两条回填与最后一步“加 CHECK”绑在一起，CHECK 已存在时什么都不做。所以新版本上线后重放 052，不会把待批准的绑定批准掉。中途失败（列已加、CHECK 未加）时重跑会补完；新版 API 在 CHECK 出现之前把 052 视为未执行。
- 拒绝条件：某个节点已登记超过 64 台不同设备时 SIGNAL 中止，不做任何修改；查询语句在脚本开头的注释里。
- 可以用应用账号执行，不需要 root（与 049 相同：ALTER 加存储过程，没有触发器）。2026-11-27 已在本机 `jogeoai` 用应用账号执行，执行前备份 `.backups/jogeoai-db-pre-052-20261127-220615.sql.gz`（58.6 MB，权限 600）。结果：两列和 CHECK 都存在；1 个节点 `max_devices = 4`；原有 12 条绑定仍是 `active`，全部已批准（`approved_at = created_at`），待批准 0 条；没有遗留的存储过程。另在六个本机隔离测试库用 root 执行过（随 001–052）。其他库没有执行。
- 执行后核对：`SELECT COUNT(*) FROM collector_app_bindings WHERE approved_at IS NULL;` 为 0；`SELECT node_id, max_devices FROM collector_app_nodes;` 每个节点不低于它已登记的设备数；没有遗留名为 `jogeoai_052_*` 的存储过程。
- 然后**同时发布 API 和 Worker**。未执行 052 时，新版本的绑定上报、领取、发题回执、失败上报和运营的节点 / 绑定接口返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`（心跳和结果提交不读这两列，不受影响）；告警和每日汇报照常生成，只是没有“待批准”一类。运营接口里，节点的列表 / 停用 / 恢复 / 设备上限和绑定的列表 / 停用 / 恢复都在写入之前返回 503，不产生任何修改；节点登记和令牌轮换不读这两列，仍然可用（这时要拦住一个节点，用令牌轮换）。
- 在执行 052 和发布新版本之间由旧版本登记的绑定，`approved_at` 为空：新版本上线后它们不能领取任务，下一次上报时变为待批准（写一条 `binding_stopped`，来源 `approval_required`），需要运营批准一次。这样的绑定如果之后不再上报，库里的状态仍是 `active`，但它不能领取任务，领取请求不刷新它的最近出现时间，判断“平台还有没有可用绑定”时也不算它；它一直列在“待批准”里，运营可以批准它，或者停用它（停用后就是普通的待批准状态）。容量视图只看状态和最近出现时间，在它最后一次上报后的 15 分钟内仍会把它算作可用绑定。

如果 049 还没有执行：目录不返回 App 行，App 相关的写入、领取和运营接口返回 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED`，现有功能不受影响。这条退化路径只有纯逻辑测试，没有在未迁移的库上实测（见第 7 节）。

**迁移 053（终端授权与设备状态）** 依赖 051 和 052。备份目标库后用应用账号执行 `053_app_node_enrollment.sql`（`--default-character-set=utf8mb4`），核对原有已激活节点数、不同的节点 / 设备组合数、绑定数及配额，再发布 API / Worker，最后更新后台和采集端。`collector_app_devices` 的原子建表和回填是完成标记，重放保留之后创建的待激活终端和设备状态。

## 4. 运营操作

全部运营接口在 `/api/v1/admin/collector-app/` 下，只限系统管理员：未登录返回 401，不是系统管理员返回 403。每个实际发生了变化的写操作都追加一条审计事件。本机调用需要临时的系统管理员会话，做法同 账号池说明（文档已于 2026-12-19 删除，见 git 历史）。各路由的本机 HTTP 验证范围见第 7 节及对应日期的验证记录。

### 4.1 终端授权、设备视图与令牌

系统管理员在「设备管理」签发 `POST enrollment-codes`，填写终端名称、模拟器配额（默认 4）和有效时间（10、30、120、1440 分钟，默认 30）。授权码明文只在签发响应里提供。采集电脑执行页面生成的 `pnpm --silent collector:app:activate --api <API地址> <授权码>`，通过免 Bearer 的 `POST /internal/collector/app/activate` 取得节点令牌并存入私有凭证文件，之后启动 `pnpm collector:app:serve`。激活响应丢失时，在有效期内用原安装标识和同一码重试会轮换令牌。库中保存授权码和令牌的 SHA-256 摘要。

已有终端可 `PUT nodes/{nodeId}/name` 改名，`POST nodes/{nodeId}/enrollment-codes` 重新签发授权码，`POST nodes/{nodeId}/revoke-credential` 吊销凭证。签发重新授权码时原令牌仍能使用，新码激活成功时才替换它；凭证已泄露时先吊销。`GET enrollment-codes` 查看记录，`POST enrollment-codes/{id}/revoke` 撤销未使用的码。`GET devices?nodeId=&state=` 返回模拟器状态，终端不可用时为 `unknown`，`reportedOnline` 保留设备上一次报告的事实。完整字段和限制见[接口约定](../.trellis/tasks/archive/2026-12/11-28-collector-device-auth-api/contract.md)。

| 路由 | 作用 |
|---|---|
| `GET nodes` | 终端列表含 `state`、最近活动、设备数、绑定数与 `maxDevices`。页面使用可配置的终端状态阈值，既有 `offline` 告警字段保留 15 分钟口径 |
| `POST nodes` | 登记节点并签发令牌（`{ nodeId }`，1–128 个字符）。重复登记返回 409 `APP_NODE_EXISTS` |
| `POST nodes/{nodeId}/token` | 轮换令牌，旧令牌立即失效 |
| `POST nodes/{nodeId}/disable`、`resume` | 停用或恢复节点。停用后该节点的全部请求返回 403 `APP_NODE_DISABLED`，它的绑定不计入容量，其他节点不受影响 |
| `PUT nodes/{nodeId}/max-devices` | 设置该节点可登记的不同设备（AVD）数上限，请求体 `{ "maxDevices": n }`，1–64，默认 4（2026-11-27，迁移 052）。缺失或越界返回 400 `INVALID_APP_LIMITS`；低于该节点已登记的设备数返回 409 `APP_NODE_MAX_DEVICES_BELOW_REGISTERED`；节点不存在返回 404。与现值相同时不做修改 |

- 旧的 `POST nodes` 和轮换接口供脚本使用，同样只在成功响应里显示令牌，立即保存到节点的私有配置。
- 网页采集器的共享令牌调不通 App 接口，节点令牌也调不通网页采集器的接口。
- **设备上限**（2026-11-27）：节点上报绑定时，设备已经登记过的（同一台设备的另一个平台）照常处理；新设备只有在该节点已登记的不同设备数还没到上限时才登记，否则这一条出现在响应的 `rejected` 里，`code` 为 `device_limit_exceeded`，不入库，也不写审计事件。一台电脑要接超过 4 台模拟器时，先调高它的上限。设备名的比较不区分大小写（与绑定表的唯一键一致）。同一个节点的并发上报按节点行加锁逐个处理，上限不会被并发突破。 **2026-12-29 起网页账号（`channel=web`）不占、也不受这个上限限制**（源码完成，未发布）：每台终端最多登记 1000 个网页账号，只用于防止终端凭证泄露后被无限登记，超出返回 `web_account_limit_exceeded`；终端视图的 `devices` 只算模拟器，网页账号见 `webAccounts`。一次绑定上报最多 1000 条。
- 令牌泄露时先吊销，再核对终端的设备、绑定与审计事件。

### 4.2 绑定

绑定由采集节点通过 `POST /internal/collector/app/bindings/report` 上报，控制面负责登记。同一平台的同一个账号代号只能属于一个绑定，重复上报会被拒绝（`APP_ACCOUNT_ALREADY_BOUND`），并写一条审计事件。

**配额内新登记的绑定默认自动批准（053）。** 上报 `ok` 时可生效，其他健康状态按既有停止原因处理。配额先按不同 AVD 名检查，超限的设备既不登记绑定也不登记设备状态。持有有效凭证的终端可用完剩余设备名额，也可在原设备上新增平台。需要逐条核对设备和账号时，API 配置 `AppChannel:AutoApproveBindings=false`，新绑定进入 `stopped / disabled_by_operator` 且 `approvalPending=true`。

已有待批准的绑定继续等待运营核对后调用 `POST bindings/{id}/resume`。首次批准写入 `approvedAt`，以后停用、恢复均保留。运营停用不能被健康上报解除。待批准时领取返回 `binding_stopped`，失败上报不改变绑定、任务、平台或熔断统计。

新版节点每 15 秒通过 ADB 检查上线和启动完成状态，变化时立即上报，每 60 秒上报全部启用绑定，全部掉线时照常上报。对已登记过绑定的设备，本次至少一条合法上报条目的健康值不是 `device_offline` 时记为在线，未出现在本次上报的设备保留最近状态和 `lastReportedAt`。

| 路由 | 作用 |
|---|---|
| `GET bindings?nodeId=&platformCode=&status=` | 绑定列表：状态、停止原因与停止时长、是否待批准（`approvalPending`）与批准时间（`approvedAt`）、冷却、是否离线、最近出现、领取和成功的时间、限速。账号只以代号出现 |
| `POST bindings/{id}/disable` | 运营停用（`disabled_by_operator`）。之后采集器无论上报什么都不会解除，只能由运营恢复。正在执行的租约不收回 |
| `POST bindings/{id}/resume` | 恢复一个已停止的绑定，任何停止原因都可以；对待批准的绑定，这就是批准。冷却不受影响；不会顺带恢复 App 入口 |
| `PUT bindings/{id}/limits` | `{ minIntervalSeconds, dailyQuota }`，间隔 60–86400 秒，上限 1–10000，或为 `null` 表示不设。两个值整体替换，省略 `dailyQuota` 就等于不设上限。越界返回 400 `INVALID_APP_LIMITS` |

- 停止原因分两类。`device_offline`、`version_mismatch`、`contract_unverified` 在采集器之后上报 `ok` 时会自动恢复。`login_required`、`challenge_required`、`contract_changed`、`emulator_rejected`、`disabled_by_operator` 只能由运营恢复。
- 遇到需要登录或需要人工验证时，**只能由授权人员在模拟器里手动处理**，处理好之后再调 `resume`。控制面和采集器都不会自动处理验证。
- 绑定间隔和平台间隔的下限（60 秒、10 秒）是实现时定的，设计里没有，目的是防止误操作让真实账号提问过于频繁。

### 4.3 平台的启停、限速与入口恢复

| 路由 | 作用 |
|---|---|
| `GET platforms` | 每个平台的合计间隔、每日上限、是否暂停及原因、App 入口是否可用及原因、入口能否由运营恢复 |
| `POST platforms/{code}/pause`、`resume` | 暂停或恢复平台的 App 渠道；网页端目前不能在后台暂停。恢复时也会解除验证熔断，熔断计数从这一刻重新开始 |
| `PUT platforms/{code}/limits` | `{ minIntervalSeconds, dailyCap }`，间隔 10–86400 秒，上限 1–100000，或为 `null` 表示不设（按 Asia/Shanghai 的自然日计算）。两个值整体替换 |
| `POST platforms/{code}/entry/restore` | 恢复因为“App 拒绝模拟器”而被置为不可用的入口。其他原因停用的入口（例如文心一言的 `APP_CONTENT_UNREADABLE`）返回 409 `APP_ENTRY_NOT_RESTORABLE` |

- **验证熔断**：60 分钟内有 2 个不同的绑定上报 `login_required` 或 `challenge_required` 时，平台自动暂停。只统计运营最近一次恢复该平台之后的上报。2026-11-27 起只统计已批准的绑定，阈值不变：只有一台采集电脑时熔断照常工作。
- **入口不可用**：该平台所有已批准、没有被运营停用的绑定都因为 `emulator_rejected` 而停止时，入口被置为不可用。恢复绑定不会自动恢复入口，恢复入口也不会恢复任何绑定，两者要分别操作。
- **未批准绑定的失败上报不生效**（2026-11-27）：不写审计事件，不改绑定、任务和平台，不计入验证熔断，也不去查上报里的任务。响应与“租约已不是当前租约”的上报相同：绑定的当前状态（`stopped` / `disabled_by_operator`），带任务时 `taskDisposition` 为 `stale`。

### 4.4 容量与队列

`GET capacity` 返回每个平台的限速上限、实测产能、周容量、周需求、预计排不到的条数，以及当前队列里待领取和进行中的数量。周需求按各品牌 App 目标的频率加权（见第 1 节「三档频率」）。

- 实测产能按单条任务的耗时计算：取最近 14 天成功任务耗时的中位数，再把每台设备的时间平均分给它有绑定的平台。样本少于 20 条时不使用实测，只用限速上限。
- 这个值只用于预估和运营视图，不用于拒绝保存，也不影响领取。
- 公式见 `design.md` 6.5。

### 4.5 提问排除

- 自动检查：`AppPromptRules`（候选规则 v1）。长度 1–200（按 UTF-16 码元计），单行，不含控制字符，不含 URL。**这套规则还没有经用户确认（DC-01）。** 没有通过检查的提问不生成 App 任务，新版在提问接口里返回 `domesticEligibility`（是否可采与原因），取代 `appEligibility`。
- 人工排除：`POST prompt-exclusions`（`{ tenantId, siteId, promptId, reason }`，原因 1–500 个字符），撤销用 `POST prompt-exclusions/revoke`。
  - 从下一个尚未展开的周期开始生效。新版对国内平台的两个渠道都生效，国外平台不受影响；旧版只对 App 生效。
  - 排除记录只追加和撤销，不会被删除，它本身就是审计记录。另外还会写一条审计事件，事件里只有标识，不含提问原文和原因。
  - 审计事件在单独的事务里写。如果它写入失败，排除仍然有效，只记一条警告日志。

### 4.6 告警、审计事件与每日汇报

| 路由 | 作用 |
|---|---|
| `GET events` | 审计事件，可按时间、节点、绑定、平台、种类筛选，用游标分页 |
| `GET alerts` | 当前告警信息，与每日汇报用的是同一个查询 |
| `GET daily-reports`、`GET daily-reports/{yyyy-MM-dd}` | 汇报历史与单份汇报 |

告警信息包括：

- 失联的节点及失联时长；
- 停止的绑定，以及停止原因和停止时长；
- 被暂停或判定为不可用的平台；
- 过去 24 小时未采集的任务数，按平台和原因分列；
- 过去 24 小时的领取、成功、失败次数；
- 各平台本周的容量占用；
- 最近连续在发题前失败的绑定（只提示）；
- 待批准的绑定（`pendingApprovalBindings`，2026-11-27）：按节点、设备、平台列出，带登记时间。它们不出现在“停止的绑定”里，每日汇报里是单独的第八节。迁移 052 之前存档的汇报读出来这一项是空数组。

文心一言的入口种子就是停用的，不算告警。汇报里只有节点、设备、平台、账号代号和计数，不含提问原文、租户名或品牌名，也不含账号凭证。没有告警的日子也会生成一份，写明“无告警”。

### 4.7 采集节点接口的通用错误

激活接口单独校验授权码，最多接收 4 KiB。无效、过期、被撤销或不允许重试的授权码统一返回 403 `ACTIVATION_CODE_INVALID`。超过激活窗口上限返回 429 `RATE_LIMITED` 和 `Retry-After`。其余六个采集接口使用 Bearer 令牌。

`/internal/collector/app/*` 的 6 个带令牌接口在进入各自的业务处理之前，按下表从上到下检查，先命中的先返回（Trellis `11-27-sec-collector-preauth-cost`；有进程内测试，2026-11-27 在本机 5260 上只核对了不带令牌和错误令牌的 401，其余没有用真实节点或本机 5260 验证，见第 7 节）。业务处理自己的错误码（`INVALID_BINDING`、`STALE_LEASE`、`INVALID_RESULT` 等）不在此表。

| 顺序 | 条件 | 响应 | 是否读取请求体 |
|---|---|---|---|
| 1 | 同一客户端 IP 一分钟内的请求超过 `Collector:RateLimit:PermitPerMinute`（缺省 600，与网页采集接口合计）。只在客户端地址已知时检查，见表后说明 | 429 `RATE_LIMITED`，带 `Retry-After`（秒） | 否 |
| 2 | 没有 Bearer 令牌，或令牌未知（网页采集的共享令牌在这里也算未知） | 401 `UNAUTHORIZED` | 否 |
| 2 | 未执行 049（查令牌时发现） | 503 `APP_CHANNEL_SCHEMA_NOT_MIGRATED` | 否 |
| 3 | 节点被停用 | 403 `APP_NODE_DISABLED` | 否 |
| 4 | 请求体超过上限：`leases`、`sent`、`heartbeats`、`failures` 为 16 KiB，`bindings/report` 1 MiB，`results` 4 MiB | 413，没有响应体 | 声明的长度超限时不读；不声明长度（chunked）时读到超限为止 |
| 5 | 请求体缺失、JSON 损坏或类型不对 | 400，框架默认的校验错误体（不是 `error` 对象） | 是 |
| 6 | 显式提供的非 null `nodeId` 长度不在 1–128 之间 | 400 `INVALID_REQUEST` | 是 |
| 7 | `nodeId` 与令牌对应的节点不一致 | 403 `APP_NODE_MISMATCH` | 是 |

- 第 2、3 步在读取请求体之前完成，所以令牌不对的请求不论带什么请求体都得到 401。此前损坏的 JSON 会先得到 400。
- 令牌正确的合法请求行为不变。每个带令牌的请求查一次节点表；这组接口不再查用户会话表。
- `nodeId` 缺省或为 `null` 时取令牌身份。领取请求省略 `dispatchProtocol` / `deviceOnline` 时按 `device-v1` / `true`。新版采集端收到 401 后停止请求并提示重新激活，403 `APP_NODE_DISABLED` 按上报周期复查，429 按 `Retry-After` 恢复。
- 限流按客户端 IP 分区，只在客户端地址已知时生效（2026-11-27 评审后修订）：没有配置受信转发头，或网关没有写 `X-Forwarded-For`（API 处理后的地址仍是受信代理自己）时，第 1 步不检查，采集节点接口**没有应用内限流**，其余各步照常。这样做是为了避免所有采集电脑共用一个桶、被少量匿名请求一起锁住。部署要求见 [部署说明](deployment.md) 2.4 节。

## 5. 回滚

按影响从小到大分三级（`design.md` 第 12 节）：

1. **第一级：清空 `Collector:AppTenantIds`**，API 和 Worker 都要改并重启。之后 App 时隙全部跳过，不再生成新任务，已有的数据保留。
2. **第二级：停用全部 `consumer_app` 入口。** 目录会显示不可用，新的 App 目标不能再启用，领取会返回 `platform_unavailable`。
3. **第三级：执行回滚脚本**，先回退前端和 API / Worker，最后执行 `db/migrations/rollback/049_app_channel_rollback.sql`。
   - 脚本可以用应用账号执行，mysql 客户端加 `--default-character-set=utf8mb4`，可以重放。
   - 下列任一情况存在时，脚本会 SIGNAL 拒绝执行，不做任何修改：
     1. 有 `capture_mode='app'` 的回答；
     2. 有 `provider='app_collector'` 的站点目标；
     3. 有启用的 App 计划（停用的 App 计划不阻止回滚）；
     4. 有 `channel='consumer_app'` 的采集任务；
     5. 有任务引用了 `consumer_app` 入口；
     6. 有领取记录带 App 的失败码。
   - 后两条正常情况下已被第 4 条覆盖，只在数据不一致时触发，作用是防止回滚做到一半失败。
   - 这些数据是采集证据和计费依据，脚本不会代为删除。需要清理时，先列明对象并取得确认。
   - 回滚会删除节点、绑定、审计事件、每日汇报和提问排除。删除前先导出审计事件和每日汇报，查询语句写在脚本开头的注释里。
   - 被拒绝的回滚会留下存储过程 `jogeoai_049_app_channel_rollback`，下次执行时会被清除。

回滚脚本的拒绝路径只通过测试运行器验证过，没有用 mysql 客户端手工触发过。

**只回滚绑定审批（迁移 052）**：先把 API / Worker 回退到不含绑定审批的版本并重启，再按需执行 `db/migrations/rollback/052_app_binding_approval_rollback.sql`（删除 CHECK 和两列，其余数据不动，没有拒绝条件）。

- 回退代码之后，新上报的绑定恢复为立即生效，没有设备上限，心跳没有总时长上限。回滚前待批准的绑定仍是 `stopped` / `disabled_by_operator`，只有运营恢复才会生效。
- 回滚后再次执行 052 时，当时库里的全部绑定（包括回滚前待批准的）都会被回填为已批准。重新执行之前先删除或确认那些绑定，查询语句在回滚脚本开头的注释里。
- 只想撤回心跳上限时不需要回滚：把 `AppChannel:MaxLeaseTotalSeconds` 调到 86400 即可。

**回滚 App 全频率（055，2026-11-30）**：回退 API / Worker 之前，先把 App 目标和 App 团队单元格改回 1周1次。旧版本永远不会让非每周的 App 目标到期（不采集、不扣费），旧版前端 / API 也不接受保存它们。055 回滚脚本不检查 App 频率，只在存在 `every_three_days` 行时拒绝；完整步骤见 [品牌监控模型配置说明](brand-monitoring-config.md) §7。

**回滚 053**：先回退 API / Worker，并保留备份。按需在确认导出授权审计、设备状态、终端资料和发送原值后执行 [rollback/053](../db/migrations/rollback/053_app_node_enrollment_rollback.sql)。脚本删除新增表和列，为没有令牌的节点补不可登录的随机摘要；原有脚本可再轮换令牌。已回滚的服务不能用激活命令接入新终端。

## 6. 兼容性

- 没有 App 目标的品牌：站点目标（除新增的三个字段外）、目标键、主计划的选择、快照、`SelectionHash` 和预估，改动前后相同（`AppSiteTargetsSqlTests.Compat`）。
- 没有 App 单元格的预估响应与以前逐字节相同，不会多出 `channels` 字段。
- 有 App 目标的品牌：主计划的快照、`SelectionHash` 和预估里的 API 数字不变。
- 网页采集路径有五处加了 `channel = 'consumer_web'` 条件，另有一处在统计平台当日领取次数时加了渠道条件。对只有网页任务的库，结果没有变化。`CollectorSessionPoolSqlTests` 和 `CollectorResultIntakeTests` 在执行过 049 的隔离库上全部通过。
- 未采集的 App 检测会写 `captured_at`，值是判定未采集的时刻，这样默认口径的“缺少采集时间的检测数”不会变。
- 有两处可见的接口变化：
  - 显式传空的 `captureMode=`，同时 `provider` 为空或含 `app_collector` 时，现在返回 400。
  - MCP 读取 App 回答的详情现在返回 400。
- `GET /credits/usage`：同一天既有 API 又有 App 的监控消耗时，`prompt_monitoring` 会有两条。按类型只取第一条的旧前端会漏掉 App 那一条。这种情况只有在 App 对租户开放后才会出现。

## 7. 已知限制与未验证项

**2026-11-28，053**。本机保留旧节点使用的 660 秒失联阈值。请按[本次验证记录](../.trellis/tasks/archive/2026-12/11-28-collector-device-auth-api/verification.md)区分隔离 SQL、HTTP、采集端模拟验证及实际设备验收。迁移从绑定回填的 2 台设备只能证明历史登记。设备现场开关机和页面刷新时间需要用变化事件与后台读数共同核对。令牌泄露时，配额限制设备数量，无法核实终端所声明的物理设备身份。要求人工复核的环境可使用 `AppChannel:AutoApproveBindings=false`。

**2026-11-30，App 全频率**。本机库已于 2026-11-30 执行 055，API / Worker 已重启为新构建，但还没有运行态证据：App 非每周频率的真实周期 Run、按平台截止、21:11 晚间时隙、低频改高频的过渡多采，以及夏令时时区下 21:11 时隙都没有在真实进程上验证。

下文各项保留相应阶段的验证范围。

汇总自 `verification.md` 各阶段的“未验证”。

**部署与运行**

- 049 没有在本机 `jogeoai` 或任何其他运行库上执行过。
- API 和 Worker 没有用新构建启动过，所以下面这些都没有经过真实运行：
  - 模型绑定、中间件、真实路由、Worker 的调度循环和依赖注入解析；
  - Worker 循环里的截止处理（只通过直接调用 Store 验证过）；
  - 每日汇报在真实 Worker 里的生成。
- 没有用真实设备做过端到端验证（总 PRD AC-C18），要等子任务 B、C 完成并确认 DC-01。
- 第 9 节的接口没有用 Collector 仓库的 zod 契约校验（implement 10.3）。

**迁移与数据库**

- 049 在有真实数据的库上的耗时和锁表时间没有测过，见第 3 节的大表提示。
- 只在 MySQL 8.4.11 上执行过，没有用 root 执行过。
- 在未执行 049 的库上返回 503（以及状态接口返回空列表），只有纯逻辑测试。
- 新增查询和 JOIN 在大表上的执行计划没有看过，包括领取、截止、耗时中位数和回答记录列表多出的那次读取。
- `deviceId` 匹配和 `accountLabel` 唯一性不区分大小写，这一点是从 DDL 推断的，没有在库上验证。

**并发**

- 没有测试的并发情形：
  - 死锁重试；
  - 两个截止处理同时运行；
  - 同一任务的结果提交与失败上报竞争；
  - 对账与时隙物化同时发生；
  - 两个并行的开启监控请求；
  - 两个进程同时生成同一天的汇报；
  - 并发上报同一绑定。
- 两个节点并发领取同一平台、同一设备并发领取两个平台、积分并发：执行代理报告这些测试用例是真正并行的，主会话重跑通过，但没有另外验证“确实并行”。

**接口行为**

- 请求体缺失、JSON 损坏或类型不对时，由框架返回默认形状的 400。2026-11-27 起它晚于节点令牌鉴权（令牌不对时是 401），见 4.7 节。这个顺序已在本机 5260 上用 HTTP 核对（2026-11-27）：`/internal/collector/app/leases` 不带令牌时，合法 JSON、损坏的 JSON 和 1.1 MB 的请求体都返回 401，错误令牌加损坏的 JSON 也返回 401。用真实节点令牌时的 413 和 429 限流只有进程内测试，没有用真实节点或本机 5260 验证过（429 在本机按设计不生效）。
- 省略 `leaseSeconds`、`extendSeconds` 时取 60：靠记录类型的默认值，没有测试从 JSON 里省略这两个字段的情况。
- 不带时区偏移的时间按服务器本地时区解析，结果取决于部署机器的时区。
- 每次领取最多查看 8 条候选，这个上限被用满的情况没有测过。
- 汇报 JSON 超过 256 KB 时返回 500，并每分钟重试一次，不会截断。
- 超过 16 KB 的 App 回答在真实入库后再读详情，只有不连库的测试。
- 夏令时时区下 09:11 时隙的行为没有测过。
- 数据库时钟与应用时钟有偏差时的表现没有测过。

**绑定审批与限速（2026-11-27，迁移 052）**

- 052 已在六个本机隔离测试库（root，随 001–052）和本机 `jogeoai`（2026-11-27，应用账号）执行，结果见第 3 节；用应用账号可以执行已经实测，不再是按 049 推断。迁移用例 `Migration052ApprovesExistingBindingsSizesEachNodesCapIsReplayableAndRollsBack`（回填、重放、回滚）也用应用账号通过。其他库没有执行过（目前没有生产库）。
- 相关的 SQL 用例已在本机隔离测试库运行并通过：新绑定待批准与批准、设备上限与并发上报、未批准绑定的失败上报、只统计已批准绑定的熔断、心跳总时长与截止时点、告警里的待批准分类、052 的回填 / 重放 / 回滚 / 拒绝。全部 `App*` 测试类加 `CollectorSessionPoolSqlTests` 共 457 项，首次运行 456 通过、1 失败；失败的是 `AppChannelMigrationTests.NewTablesCarryTheAgreedDefaultsAndConstraints` 里一处原有的、依赖执行顺序的断言（它期望绑定间隔是 049 的默认值 300 秒，而迁移 050 把它改成 100 秒，表上是哪个值取决于回滚重放用例是否先运行）。断言改为两个值都接受，并在测试库重新执行 050 之后，完整运行 457 通过、0 失败、0 跳过。既有 App SQL 测试文件里辅助方法的改动没有再引出需要修的断言。
- 新版本已于 2026-11-27 22:07 在本机启动（API 与 Worker，Development，健康检查为 200）。在 5260 上用 HTTP 核对过：不带令牌调用 `/internal/collector/app/leases` 返回 401；不带会话调用运营的 `collector-app` 接口返回 401；`app-collection/status` 经 Development 的 `X-Tenant-Id` 兼容桥返回 200。Worker 重启后运行一分多钟日志没有错误。
- 本机已用临时系统管理员会话验证（2026-11-27）：节点列表 `maxDevices = 4`；12 条绑定全部 `active`、`approvalPending = false`、`approvedAt` 有值；告警含 `pendingApprovalBindings`（0 条）；`max-devices` 的越界返回 400、低于已登记设备数返回 409、无会话返回 401。
- 没有在运行态验证的：`max-devices` 的成功写入、非管理员会话的 403；真实采集节点遇到待批准绑定和 `device_limit_exceeded` 时的表现。“采集端不需要升级”依据的仍是对采集端源码的阅读（停止原因是封闭枚举，`rejected[].code` 是自由字符串），没有用真实采集节点确认。
- 在未执行 052 的库上返回 503，只有代码核对，没有实测。
- 残余风险：
  - 持有令牌的人仍然可以用**已批准的设备**领取任务、提交伪造的回答，或者在领取后上报 `challenge_required`、`emulator_rejected`、`rate_limited` 让任务终止。这是采集端固有的信任边界；影响范围现在受设备数和每台设备 100 秒的发送间隔限制，不能再靠虚报设备放大。
  - 待批准的绑定仍然占用“平台 + 账号代号”的唯一键，可以抢先占用账号代号。数量受“设备上限 × 平台数”限制，运营能在告警里看到。
  - 052 时设备冷却从节点自报的发送时间算起。053 起从服务器登记的发送时刻计，采集端原始时刻单独保存。
  - 已批准、后来被运营停用的绑定，它的失败上报仍然计入验证熔断（原有行为）。怀疑某个已批准的绑定时，停用节点或轮换令牌，而不是只停用绑定。
  - 未批准的绑定仍然能留下少量审计事件：发题回执会写一条 `sent_stale`；上报时改账号代号会写 `binding_account_changed`，账号代号与别的绑定重复会写 `binding_rejected`；用不属于自己的绑定标识请求会写 `binding_forbidden`（这些对任何持有令牌的人都一样，这次没有改）。它的领取请求和失败上报不写任何内容。这些事件不参与熔断或任何判断。
  - 心跳要用到当前租约在 `collector_app_device_attempts` 里的那一行（取领取时刻）。迁移 051 之前领取、没有这一行的租约不能再续期（返回 409 `STALE_LEASE`，租约按原截止时间到期）；051 上线时已经要求排空旧租约，正常情况下不存在这样的租约。
  - 每日汇报在告警内容超过 256 KiB 时不生成（返回 500，每分钟重试，不截断）。待批准的绑定数量受“设备上限 × 7 个平台”限制，但每一条里的设备名和账号代号是节点自己报的，各自最长 128 个字符，写成 JSON 后一条最坏约 1.9 KB。默认上限 4 台时一个节点最多 28 条、约 52 KB，单独撑不破这个上限；上限调到 20 台左右及以上时，一个节点就可以让当天的汇报生成不出来（运营接口的告警视图不受这个上限影响，仍然能看到）。几个节点的令牌同时泄露时数量相加。调高上限前先确认确实需要；汇报连续生成失败时先看告警视图里的待批准绑定。

**已知现状（只记录，没有改）**

- 失败上报带着错误的 `taskId` 时返回 404 / 403，整条上报都不生效，绑定也不会停止。采集器应改用 `probe` 阶段重新上报。
- 续租是把截止时间设为“现在 + `extendSeconds`”（2026-11-27 起再与总时长上限、任务截止时点取最早的一个），可能反而缩短租约；续租也不刷新绑定的最近出现时间。领取时给出的第一段租约不受任务截止时点限制，最多会超出截止时点 900 秒。
- 实测产能只用成功任务的耗时，会偏高；设备时间是按平台平均分的。
- 团队预估对每个跟随品牌各读一次容量，品牌多时会重复读取。

**其他测试缺口**

- `GeminiAnswerPersistenceSqlTests` 要求本机没有的端口和库名，没有运行。阶段 6 抽取 API 积分结算代码时，用机械核对代替了它。
- `CitationDomainSqlTests` 的 8 个数据库用例要求本机没有的库，改动前后都失败，没有运行。
- 文档与配置：`.env.example` 已加 `Collector__AppTenantIds`（默认空）。

**确认状态**

- DC-01 提问检查规则：未确认。
- 两项按设计建议采用、用户没有逐项确认的做法：新目标从次日开始第一个周期（2026-11-27 按用户要求改为立即开始，见第 0 节）；“一周内分散执行”用“一次创建、7 天截止”实现。
