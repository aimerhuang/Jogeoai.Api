# 雷电 9 安卓网页节点

在 Windows 宿主机运行节点，通过雷电自带浏览器的现有 WebView 访问官方网页。控制面为 Jogeoai .NET API 的 `/internal/collector/android-web`。先在管理员端配置租户、账号、虚机、平台和执行方式，并启用验收路由。各平台的验证情况见本文末尾的本机记录。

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

为该节点进程注入服务端配置的 ANDROID_WEB_NODE_TOKEN 和专用 COLLECTOR_SPOOL_KEY。后者为 32 字节随机密钥，接受 64 位十六进制或 Base64 编码。同一加密目录须沿用同一节点 ID 和密钥。将目录 NTFS 权限限制到服务账号和运维人员。开发验收可使用回环 HTTP，其他主机使用 HTTPS。

```powershell
pnpm collector:android-web:serve D:/collector-private/config.json
```

节点并行处理不同虚机，同一台虚机依序运行绑定。原生 App 节点与网页节点按当前 ADB serial 争用同一前台锁。在调查登录、验证码或设备验证前先暂停相应绑定，由操作人员处理。节点只连接指定包当前进程已有的调试套接字。浏览器无进程时，使用其正常启动入口恢复标签页。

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

发送前先在加密账本中保存原题快照与幂等键，再等待控制面接受意图。点击返回时记录 clickObserved，找到唯一、逐字相符的用户气泡后上报 sent。收到完成标记、生成结束且正文稳定后采集结果。来源分别记录完整、明确为空、未展示、部分取得或不可读。正文提供的链接与独立来源面板中的卡片有不同含义。

遇到意图后中断，后续租约只读恢复。原标签身份丢失时，需要断开前已绑定的同域会话 URL 摘要、唯一原题及原设备前台。证据不足时保留未知发送状态，等待服务端截止处理。已捕获的回答使用原幂等键和结果摘要重传，确认签收或确认为过期回执后释放本地账本。维护期间须保留未决账本及原密钥。默认关闭截图。管理员在宿主机的节点配置中显式设置 `"diagnosticScreenshots": true` 并重启后，节点在已核实的本机前台网页发生任务失败时，每个检查最多保存一张视口 PNG，遮盖密码、电话和一次性验证码输入框。截图只写入本地固定磁盘 spool 下属于该节点的专用子目录，API 请求不含图片或文件路径。Windows 目录 ACL 限制为节点服务账号、SYSTEM 和本机管理员。路径重定向、目录权限过宽或页面身份不符时跳过截图。节点启动和此后每分钟清理满七天的自有截图，关闭截图开关后仍会清理；节点停机期间逾期的文件于下次启动时处理。保留原 spool、节点 ID 和密钥直至最后一张截图完成清理。

## 2026-12-04 本机记录

| 平台           | 实际设备和证据                                                                                                                                                                           |
| -------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| DeepSeek       | AI-03 技术验证读取 397 字正文、13 张来源卡。独立短题已通过正式 API 回传到隔离库。                                                                                                        |
| Kimi           | AI-03 技术验证读取 666 字正文、来源面板 2 张卡。独立短题点击后发生浏览器进程崩溃，人工恢复可见 34 字，旧检查以 send_unknown 结束。独立行星短题在打开阶段再遇 SIGTRAP，正式记录为未发送。 |
| 豆包、腾讯元宝 | AI-04 豆包与 AI-02 元宝均已通过独立短题的正式 API 回传。来源读取另用真实网页验证，豆包 1 张、元宝 5 张。                                                                                 |
| 千问           | AI-01 技术验证采得 874 字符，23 张来源卡有标题但缺 URL。隔离 API 的短题已入库，契约 v2 的 Slate 编辑器预填核对通过。                                                                     |
| 文心、智谱清言 | AI-01 已读取页面，账号身份、模式或来源等正向证据仍待补齐。                                                                                                                               |

上述样本的原始回答、正式检查、各绑定短题／业务题资格分别统计。其余设备或契约版本的验收状态，以当前控制面和对应实测记录为准。
