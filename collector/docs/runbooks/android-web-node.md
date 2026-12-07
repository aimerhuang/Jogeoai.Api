# 雷电 9 安卓网页节点

在 Windows 宿主机运行节点，通过雷电自带浏览器的现有 WebView 访问官方网页。节点主动向 Jogeoai .NET API 的 `/internal/collector/android-web` 领题。目标库需要迁移 066、067，API 和 Worker 均使用配套版本。管理员先登记账号、节点及品牌平台绑定，再将返回的 `bindingId` 填入配置。新绑定须由节点探测通过才能开启单机验收路由。

## Windows 配置

安装仓库指定的 Node 24 和 pnpm，在 collector 目录按 README 安装依赖。启动已配置的雷电实例，使用宿主机 Android SDK 的 adb.exe 与雷电安装目录内的 ldconsole.exe。节点核对实例 index 和 vbox 中的 Machine UUID，每次连接都重新解析 ADB serial。以下示例中的 UUID、API 地址和路径均须替换成该环境的实际值。配置、契约、加密密钥和采集证据存放于 Git 工作区之外。

```json
{
  "api": "https://collector.example.org",
  "nodeId": "ld9-windows",
  "adb": "C:/Android/platform-tools/adb.exe",
  "ldconsole": "E:/leidian/LDPlayer9/ldconsole.exe",
  "vmRoot": "E:/leidian/LDPlayer9/vms",
  "spool": "D:/collector-private/android-web/spool",
  "devices": [
    {
      "deviceId": "ai03",
      "index": 2,
      "instanceUuid": "10000000-0000-4000-8000-000000000001",
      "browserPackage": "com.android.browser",
      "bindings": [
        {
          "bindingId": "10000000-0000-4000-8000-000000000002",
          "tenantId": "10000000-0000-4000-8000-000000000003",
          "siteId": "10000000-0000-4000-8000-000000000004",
          "platformCode": "deepseek",
          "contract": "D:/collector-private/contracts/deepseek.json"
        }
      ]
    }
  ]
}
```

将该终端在目标 API 登记或激活时取得的节点令牌注入 `ANDROID_WEB_NODE_TOKEN`，配置中的 `nodeId` 使用同一终端 ID。`COLLECTOR_SPOOL_KEY` 为该节点专用的 32 字节随机密钥，接受 64 位十六进制或 Base64 编码。同一加密目录须沿用同一节点 ID 和密钥。将目录 NTFS 权限限制到服务账号和运维人员。开发验收可使用回环 HTTP，其他主机使用 HTTPS。使用部署示例的网关时，需要允许雷电宿主机的出口 IP 访问网页采集路径。节点配置会拒绝 4311 和 4312 端口。

```powershell
pnpm collector:android-web:serve D:/collector-private/config.json
```

节点并行处理不同虚机，同一台虚机依序运行绑定。原生 App 节点与网页节点按当前 ADB serial 争用同一前台锁。在调查登录、验证码或设备验证前先暂停相应绑定，由操作人员处理。节点只连接指定包当前进程已有的调试套接字。浏览器无进程时，使用其正常启动入口恢复标签页。

## 从 API 派单并确认发送

节点上报 `ready` 后，管理员可通过品牌的 `PUT /api/v1/sites/{siteId}/web-collection/routes/{platform}` 将 `mode` 设为 `qualification`，并在 `candidateDevices` 中填写这台设备的 `deviceId`。在可访问管理 API 的终端，向进程注入 `JOGEOAI_ADMIN_SESSION` 系统管理员会话。以下命令在 `collector` 目录执行，`$apiBase` 为该环境的 API 根地址，`$siteId` 和 `$promptId` 分别为目标品牌及该品牌已启用提问的 UUID。

```powershell
$order = @{
    ApiBase = $apiBase
    SiteId = $siteId
    PromptIds = @($promptId)
    Platforms = @('deepseek')
    IdempotencyKey = [guid]::NewGuid().ToString()
}
# 多租户管理员可在 $order 中补上 TenantId。
../scripts/submit-android-web-run.ps1 @order -EstimateOnly
# 确认预检 canSubmit 后提交。重试同一单时保留 $order。
$run = ../scripts/submit-android-web-run.ps1 @order
$headers = @{ Authorization = "Bearer $env:JOGEOAI_ADMIN_SESSION" }
if ($order.TenantId) { $headers['X-Tenant-Id'] = $order.TenantId }
$page = Invoke-RestMethod -Uri $run.checksUrl -Headers $headers -MaximumRedirection 0
$page.items | Select-Object checkId, status, @{n='sendState';e={$_.webProgress.sendState}}, @{n='receipt';e={$_.webProgress.receiptStatus}}, @{n='waitReason';e={$_.webProgress.waitReason}}
```

脚本先查询 `availability`，再用 `requiredWebExecutor=android_browser` 创建运行。HTTP 202 表示已排队。运行中的检查可反复用最后两行查询，`sendState=sent` 表示已核实发题，`status=succeeded` 且 `receipt=accepted` 表示回答已入库。若一直排队，检查 `waitReason`、绑定探测时间及设备是否被占用。完整建单、绑定和试点步骤见[后端说明](../../../README.md#手动安卓网页采集2026-12-04开发与隔离联调)。

## 无发题巡检与页面契约

```powershell
$env:LDPLAYER_HOME = "E:/leidian/LDPlayer9"
$env:ANDROID_ADB = "C:/Android/platform-tools/adb.exe"
pnpm collector:android-web:survey 2 deepseek
pnpm collector:android-web:survey 2 deepseek D:/collector-private/contracts/deepseek.json
```

巡检打开指定官网入口，输出时间、DOM 可读性、输入框及认证提示。诊断会改变前台页面，应在设备空闲时运行。未提供已审核契约时，仅输出观察到的页面特征。登录入口和需要登录才能继续提问的弹窗分别记录。发现验证码、登录门槛或限流即停止该绑定。

每份外置契约须指定平台、契约版本、reviewedAt、browserVersion，以及登录／挑战／限流状态、已登录账号、选中模式、编辑器、发送按钮、用户及回答容器、正文、生成中和完成标志。来源字段按实际页面审核，可以使用所属回答的卡片或由该回答打开的来源面板。契约审核有效期为七天，版本须与控制面登记一致。Slate 编辑器可用 composerKind=slate。每站可配 answerWaitSeconds，默认 180 秒，实际等待受服务端执行截止限制。长文可以指定回答内的 expandAnswer 按钮以及 scrollAnswer，节点展开后重新核对原题、完成标志及稳定正文。完整契约结构见[校验代码](../../apps/collector/src/android-web/contracts.ts)。

## 回答、来源与恢复

节点先把原题快照和幂等键写入加密账本，再向 API 登记发送意图。首次确认登记成功且写入账本后才可点击一次。若请求失败且账本明确记录仍未点击，节点上报 `not_sent`。回执丢失时会用原任务和租约版本重试这项失败上报。旧账本缺少确认标记时，沿用只读恢复。

点击后，节点核实当前会话中唯一的用户气泡与原题逐字一致，并上报 `sent`。确认请求遇到临时错误时，节点继续读页，并在后续轮询中重试确认。心跳遇到临时错误时，继续使用最近一次已确认的有效租约。页面须显示生成结束、完成标记和稳定正文。来源状态按页面证据记录；标为 `partial` 时，页面声明数和实际取得的链接数分别上报。

若来源侧栏已打开，节点会核对它是否属于本轮回答：内嵌面板按回答容器定位，外置面板按本轮按钮的展开状态及 `aria-controls` 指向定位。归属不明时，结果仍保留正文和可见的来源声明数，来源状态记为 `unreadable`。

重启后，已绑定的会话须匹配账本中的地址摘要。原标签还在、但账本缺少会话指纹时，仅可在发题时的原入口核对并读取。原标签已更换时，还须找到唯一匹配的同域会话并核对原设备前台及原题。运行中已绑定的标签切换会话后，也会停止读取并上报 `send_unknown`。可在执行截止前将原会话切回前台，等待节点只读恢复。

完整回答及其 UTC 采集时间 `completedAt` 一起写入加密账本。Windows 宿主机应启用系统时间同步，可用 `w32tm /query /status` 检查上次成功同步时间。重传沿用原时间和幂等键；旧账本缺少时间时由 API 按兼容规则处理。

| 结果回传情况                                               | 节点处理                                                                                    |
| ---------------------------------------------------------- | ------------------------------------------------------------------------------------------- |
| 首次签收，或重放后原处置为 `accepted`                      | 核对检查 ID、幂等键和结果摘要，成功后清除活动账本。                                         |
| 网络错误、超时、429、5xx、401 或 403                       | 保留密文，下轮重传。即使短租约已过期，仍可在执行截止前向 API 提交属于原尝试的回答。         |
| 400、404、409、413 等确定性拒收                            | 上报 `result_rejected`、阶段 `upload`。API 确认尝试已结束后归档；本机拒收日志只记录错误码。 |
| 回执无法核实、原处置为 `stale`，或执行截止后仍无法确认签收 | 收到服务端待核对确认、核实过期回执，或最后一次重传仍无结果后，将密文归档并释放绑定。        |

待核对文件位于 `spool/review/`，文件名包含绑定 ID、任务 ID 与租约版本，可用来关联运行详情。复核前应保留密文和原节点密钥，并沿用 spool 的访问权限。下文的七天自动清理仅适用于诊断截图。

默认关闭截图。管理员在宿主机的节点配置中显式设置 `"diagnosticScreenshots": true` 并重启后，节点在已核实的本机前台网页发生任务失败时，每个检查最多保存一张视口 PNG，遮盖密码、电话和一次性验证码输入框。截图只写入本地固定磁盘 spool 下属于该节点的专用子目录，API 请求不含图片或文件路径。Windows 目录 ACL 限制为节点服务账号、SYSTEM 和本机管理员。路径重定向、目录权限过宽或页面身份不符时跳过截图。节点启动和此后每分钟清理满七天的自有截图，关闭截图开关后仍会清理；节点停机期间逾期的文件于下次启动时处理。保留原 spool、节点 ID 和密钥直至最后一张截图完成清理。

## 2026-12-07 API 联调

用管理员派单脚本向当前 .NET API 建立一条隔离库任务。生产采集节点的领题、发送与回传逻辑驱动本机 Edge 中的合成页面，点击一次。API 已收到发送确认后，测试模拟客户端丢失该回执，最终仍读回完整回答。同键重传得到 `duplicate`，原处置为 `accepted`。MySQL 中检查 `e16ca381-5565-40eb-b678-2656403c176b` 仅有一次采集尝试，入库的采集时间与节点记录一致。这次使用合成页面，雷电真机与各平台的历史记录见下表。

## 2026-12-04 本机记录

| 平台           | 实际设备和证据                                                                                                                                                                           |
| -------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| DeepSeek       | AI-03 技术验证读取 397 字正文、13 张来源卡。独立短题已通过正式 API 回传到隔离库。                                                                                                        |
| Kimi           | AI-03 技术验证读取 666 字正文、来源面板 2 张卡。独立短题点击后发生浏览器进程崩溃，人工恢复可见 34 字，旧检查以 send_unknown 结束。独立行星短题在打开阶段再遇 SIGTRAP，正式记录为未发送。 |
| 豆包、腾讯元宝 | AI-04 豆包与 AI-02 元宝均已通过独立短题的正式 API 回传。来源读取另用真实网页验证，豆包 1 张、元宝 5 张。                                                                                 |
| 千问           | AI-01 技术验证采得 874 字符，23 张来源卡有标题但缺 URL。隔离 API 的短题已入库，契约 v2 的 Slate 编辑器预填核对通过。                                                                     |
| 文心、智谱清言 | AI-01 已读取页面，账号身份、模式或来源等正向证据仍待补齐。                                                                                                                               |

上述样本的原始回答、正式检查、各绑定短题／业务题资格分别统计。其余设备或契约版本的验收状态，以当前控制面和对应实测记录为准。
