# 雷电 9 安卓网页节点

在 Windows 宿主机运行节点，通过雷电自带浏览器的现有 WebView 访问官方网页。节点主动向 Jogeoai .NET API 的 `/internal/collector/android-web` 领题。目标库需要迁移 066、067，API 和 Worker 均使用配套版本。宿主机用管理员生成的终端授权码激活一次，之后节点按心跳间隔向 API 发送在线心跳，在心跳里声明每台虚机上的网站和账号代号。API 已执行 070 / 071 并开启共享绑定时，服务端据此按「设备 × 网站」自动登记所有品牌共用的绑定，探测通过后自动派一道验证题，验证通过即开始接各品牌的正式任务，全程不用在后台逐格登记（见下文「心跳、网站声明与共享绑定」）。连接更早的 API 时，仍由管理员登记品牌平台绑定，节点从 API 读取名下的绑定，不用把 `bindingId` 抄进配置，新绑定须由节点探测通过才能开启单机验收路由。

## Windows 配置

安装仓库指定的 Node 24 和 pnpm，在 collector 目录按 README 安装依赖。启动已配置的雷电实例，使用宿主机 Android SDK 的 adb.exe 与雷电安装目录内的 ldconsole.exe。节点核对实例 index 和 vbox 中的 Machine UUID，每次连接都重新解析 ADB serial。以下示例中的 UUID、API 地址和路径均须替换成该环境的实际值。配置、契约、加密密钥和采集证据存放于 Git 工作区之外。

```json
{
  "adb": "C:/Android/platform-tools/adb.exe",
  "ldconsole": "E:/leidian/LDPlayer9/ldconsole.exe",
  "vmRoot": "E:/leidian/LDPlayer9/vms",
  "spool": "D:/collector-private/android-web/spool",
  "contractDir": "D:/collector-private/contracts",
  "devices": [
    {
      "deviceId": "ai03",
      "index": 2,
      "instanceUuid": "10000000-0000-4000-8000-000000000001",
      "browserPackage": "com.android.browser",
      "sites": [
        { "platform": "doubao", "accountLabel": "豆包-01" },
        { "platform": "deepseek", "accountLabel": "deepseek-01" },
        { "platform": "kimi" }
      ]
    },
    {
      "deviceId": "ai04",
      "index": 3,
      "instanceUuid": "10000000-0000-4000-8000-000000000002",
      "browserPackage": "com.android.browser",
      "sites": [{ "platform": "doubao", "accountLabel": "豆包-01" }]
    }
  ]
}
```

配置只写这台宿主机自己的事实：工具路径、spool、每台虚机的 `deviceId`、实例序号、实例 UUID，以及可选的 `sites`。`contractDir` 里每个平台放一份已审核的契约，文件名是平台代码，例如 `deepseek.json`。API 地址、终端 ID、令牌和各个绑定的标识都不写在配置里，前三项来自授权码激活，绑定由服务端按心跳登记、节点从 API 读取。上例中 `ai03` 和 `ai04` 登录的是同一个豆包账号，所以两台都写 `豆包-01`。

`sites` 的写法：

- 每项写 `platform`（`doubao`、`ernie`、`kimi`、`qwen`、`deepseek`、`zhipu_qingyan`、`tencent_yuanbao` 之一），同一台虚机每个平台只写一次，最多 16 项。
- `accountLabel` 是账号代号，可省，1–128 个字符，首尾空白会去掉，不能含控制字符。它只是给人看的名字，不要写手机号、邮箱等账号本身。**同一个真实账号登在两台虚机上时，两台必须写同一个代号**：服务端按「平台 + 代号」认账号，同一代号共用一份配额，也一起计入熔断。反过来，不同的账号不要写同一个代号，否则会被当作一个账号限额。节点只能判断页面「已登录」，分辨不出登的是哪个账号，代号写错不会被发现，换账号或改代号时请同时核对相关虚机的配置。
- 代号不能以 `auto:` 开头（不分大小写，去掉首尾空白后判断）。这个前缀留给服务端：没写代号的网站会得到这台设备专属的代号 `auto:<终端>/<设备>`，不与其他设备共用。配置里写了这种代号，节点启动时直接报配置错误。
- 不写 `sites` 时，虚机声明 `contractDir` 下所有能读出的契约对应的平台（列了 `bindings` 的旧写法虚机则声明这些绑定的平台）。读不出或不合格的契约文件对应的网站不会声明。
- 删掉某一项，下一次心跳后服务端撤回该绑定，它不再出现在绑定列表里，也不再派单；加回来后要重新探测、重新验证。修改配置后重启节点生效。

`COLLECTOR_SPOOL_KEY` 为该节点专用的 32 字节随机密钥，接受 64 位十六进制或 Base64 编码，激活和启动都要提供。同一加密目录须沿用同一节点 ID 和密钥。将目录 NTFS 权限限制到服务账号和运维人员。开发验收可使用回环 HTTP，其他主机使用 HTTPS。使用部署示例的网关时，需要允许雷电宿主机的出口 IP 访问网页采集路径；激活走的 `/internal/collector/app/activate` 不限来源 IP。节点配置会拒绝 4311 和 4312 端口。

## 用授权码接入

2026-12-07 实现。同日在 Linux 沙箱里对一个本机模拟的 API 跑通了激活、启动和读取绑定；还没有在 Windows 宿主机和真实 API 上执行过，首次使用时按下面的输出逐步核对。API 需要先升级到带 `GET /internal/collector/android-web/bindings` 的版本，再更新采集端。

1. 系统管理员在设备管理里为这台宿主机生成终端授权码（`POST /api/v1/admin/collector-app/enrollment-codes`）。它和原生 App 终端用的是同一种授权码，形如 `XXXXX-XXXXX-XXXXX`，有效期 10 分钟到 24 小时。
2. 在宿主机的 collector 目录激活。`--silent` 让 pnpm 不回显命令，授权码不会进入输出。

   ```powershell
   $env:COLLECTOR_SPOOL_KEY = '<本节点密钥>'
   pnpm --silent collector:android-web:activate D:/collector-private/config.json --api https://collector.example.org <授权码>
   ```

   成功时输出一行 `android_web_node_activated`，带 API 地址、`nodeId`、终端名称、设备配额，以及 API 当时下发的 `runtime`（心跳间隔和网页探测间隔，旧 API 没有这一项）。终端 ID 和令牌用 `COLLECTOR_SPOOL_KEY` 加密后写在 spool 的 `node-credential.enc` 里，不需要 `ANDROID_WEB_NODE_TOKEN`。本机时钟与服务器相差超过 30 秒时另有一行 `android_web_clock_skew`，只是提示。

3. 只在 API 还没有共享绑定时（未迁移 070，或心跳响应的 `webProtocol` 为 1）：管理员用上一步输出的 `nodeId` 和配置里的 `deviceId`，通过 `PUT /api/v1/sites/{siteId}/web-collection/bindings/{platform}` 登记绑定，账号、浏览器包、契约版本和审核时间在这一步填写。共享绑定下不需要这一步，该接口返回 410。
4. 启动节点，命令见下一节。启动时输出一行 `android_web_node_started`，带 `api`、`nodeId` 和 `credentialSource`。需要和 API 一侧核对这台宿主机连的是哪个控制面、哪个终端时，发这一行即可，里面没有令牌和密钥。

节点启动时先发一次在线心跳，再开始各虚机的轮询；之后每个心跳间隔读取一次登记在本终端名下的绑定，按 `deviceId` 分给配置里的虚机，契约取 `contractDir` 下同名文件。新登记、暂停或恢复的绑定在一个心跳间隔内生效，不用改配置，也不用重启。已暂停的绑定只在它还有未收尾的任务时才被访问。读取失败时沿用上一次的结果，15 秒后再试。

## 心跳、网站声明与共享绑定

2026-12-10 实现，只在本机单元测试和合成测试中验证过，还没有在 Windows 宿主机和真实 API 上运行，联调步骤见本节末尾。

- **心跳间隔**：由服务端下发（后台「设备管理 → 采集参数」，需迁移 068），默认 60 秒，范围 15–300 秒。激活、绑定列表和心跳的响应都带 `runtime`，节点从下一个周期起按新值发心跳和读绑定，不用重启。旧 API 不带 `runtime` 时沿用上一次的值，从未收到过就是 60 秒；超出范围的值被忽略并记一次 `collector_runtime_ignored`。重启后先按 60 秒，第一次心跳回来即改用服务端的值。
- **在线心跳**：`POST /internal/collector/android-web/heartbeat`，没有任何绑定也照常发送。请求带构建版本、本次运行的标识和运行时长、正在使用的两个间隔，以及每台虚机的状态（`ready`、`booting`、`not_running`、`ambiguous`、`adb_unavailable`）和安卓版本。状态只用只读命令取得（vbox 里的实例 UUID、`ldconsole` 的 serial、`adb get-state`、启动完成标志、安卓和浏览器版本），不拿前台锁、不打开页面。后台据此显示终端在线和设备列表；超出终端设备配额的虚机记 `android_web_device_ignored`，不会登记。
- **网站声明（网页协议 2）**：心跳顶层带 `webProtocol: 2`，每台虚机带全量 `sites`：平台、账号代号（可省）、浏览器包、浏览器版本（虚机在线时）、契约版本和契约的 `reviewedAt`。服务端按「设备 × 网站」自动登记共享绑定；本次没带的网站视为撤回。账号代号或契约版本变化时，服务端清空验证、重新派验证题；浏览器包变化时绑定进入「身份不符」，等管理员在后台确认。
- **验证题**：探测 `ready` 之后服务端自动派一道验证题。它就是一条普通任务，节点照常领取、发题、回传；验证通过后这条绑定开始接所有品牌的正式任务，同一条绑定可能先后领到不同品牌的任务。
- **共享绑定**：绑定列表和租约里没有 `tenantId` / `siteId` 的绑定是所有品牌共用的，节点接受任何品牌的任务；带这两个字段的存量绑定仍只接原品牌的任务。绑定、设备、浏览器包、平台、契约版本和题文摘要照常核对。
- **探测状态**：找不到浏览器的调试套接字、CDP 连接失败、等登录标记超时（页面上既没有已登录标记，也没有登录 / 验证 / 限流提示），报 `page_unreadable`：本次读不到页面，不能派单，但不清空验证，下一轮再探测。契约文件缺失或不合格、平台或浏览器版本不符、已登录但页面不是审核过的模式、任务契约版本不符，仍报 `contract_invalid`，服务端会清空验证、重新派验证题。任务执行中的失败上报不变，读页失败仍记 `contract_invalid`。节点不会因为持续的 `page_unreadable` 自动重启浏览器；连续出现时请在虚机上手动重开浏览器。
- **未登录的网站**：不写 `sites` 时 7 个网站都会声明。未登录的网站报 `login_required`，不发题；开启 W2 巡检（`periodicProbes` 等）时该绑定停到节点重启，不会反复打开登录页。节点不会自动登录。只想接部分网站时，用 `sites` 只列已登录的那几个。
- **旧 API**：心跳返回 404 时，本次运行不再发心跳，探测、领取和回传不受影响。心跳响应的 `webProtocol` 小于 2 或没有时，节点下一次起不再声明网站（也不带 `webProtocol`），只使用服务端绑定列表里的绑定，`page_unreadable` 仍报成 `contract_invalid`，行为与升级前相同；之后某次响应变成 2，下一次心跳恢复声明。
- **不支持降级**：服务端开始下发共享绑定后，旧版采集端解析不了没有租户的绑定，会停止领取。升级后不要再换回旧采集端。

| 日志事件 | 含义和处理 |
| --- | --- |
| `android_web_protocol` | 服务端的网页协议版本，首次和变化时各一行。`2` 表示网站声明和共享绑定已启用；`1` 表示 API 未迁移 070 或关闭了共享绑定。 |
| `android_web_site_ignored` | 某台虚机的某个网站没被登记，带 `reason`：`device_over_quota`（设备超出终端配额）、`platform_unsupported`、`invalid_site`、`duplicate_site`、`invalid_device`。同一原因只在首次出现时记一行。 |
| `android_web_device_ignored` | 某台虚机没被登记，带 `code`，常见为 `device_limit_exceeded`（超出终端设备配额，请管理员调整配额）。 |
| `android_web_heartbeat_unsupported` | API 没有心跳接口（404），本次运行不再发送。升级 API 后重启节点。 |
| `android_web_heartbeat_failed` | 本次心跳失败，带 HTTP 状态，下一个间隔再发。401 时按下文重新授权。 |
| `collector_runtime_changed` | 心跳间隔或网页探测间隔变了，带新值和来源。 |
| `collector_runtime_ignored` | 服务端下发的间隔超出范围，已忽略，沿用原值。 |

联调步骤（Windows 宿主机 + 雷电，尚未执行）：

1. API / Worker 已迁移 068、070、071 并重启，后台「采集参数」能看到心跳间隔。
2. 宿主机拉取本版本并安装依赖，按上文配置 `sites`（先只写一两个已登录的网站）。已激活的宿主机不用重新激活。
3. 启动节点，确认日志依次出现 `android_web_node_started`、`android_web_protocol` 为 `2`、`android_web_bindings`；一个心跳间隔内后台网页采集矩阵出现这台终端、各虚机和声明的网站，不再显示「采集端未升级」。
4. 已登录的网站探测为 `ready` 后，服务端派验证题；在矩阵里看到验证题入库、绑定变为已验证，再为两个不同品牌建单，确认同一条绑定先后接单入库。
5. 后台把心跳改成 30 秒：两个旧周期内节点日志出现 `collector_runtime_changed`，心跳和读绑定改为约 30 秒；改成 300 秒后设备保持在线、绑定照常领题；只改心跳时探测频率不变。
6. 从某台虚机的 `sites` 删掉一个网站并重启：下一次心跳后该绑定从绑定列表消失。
7. 在某个网站上退出登录：节点报 `login_required`；重新登录后（W2 巡检模式需重启节点）探测恢复 `ready`，收到一道验证题后恢复接正式任务。
8. 两台虚机登同一账号时写同一个代号，在后台账号页确认两条绑定指向同一个账号。
9. 把 API 指到未迁移 070 或关闭共享绑定开关的环境各跑一轮，确认行为与升级前相同。

| 日志事件                           | 含义和处理                                                                                                                                           |
| ---------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| `android_web_bindings`             | 某台虚机的绑定有变化，带启用数和暂停数。                                                                                                             |
| `android_web_device_undeclared`    | API 里有绑定的 `deviceId` 不在本机配置里。核对登记时的设备 ID，或把这台虚机加进配置。                                                                |
| `android_web_platform_unsupported` | 绑定的平台这个版本的采集端不认识，已跳过。                                                                                                           |
| `android_web_bindings_unavailable` | 读不到绑定，带 HTTP 状态。401 表示令牌已失效，按下文重新授权；404 表示 API 还没有这个接口，先升级 API 或暂时沿用旧配置；没有状态表示网络不通或超时。 |

激活失败时输出一行 `android_web_activate_failed`，`reason` 的含义如下。

| `reason`                         | 原因和处理                                                                                                                |
| -------------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| `activation_code_invalid`        | API 拒绝了授权码：输错、已用过或已过期。请管理员重新生成，不会自动重试。                                                  |
| `activation_unavailable`         | API 不可用、版本不匹配或被网关拒绝。网络错误、超时、5xx 和 429 最多尝试三次。核对地址后重新执行。                         |
| `activation_terminal_mismatch`   | 授权码属于另一个终端。什么都不会写入，处理办法见下文。                                                                    |
| `api_invalid`                    | `--api` 不是 HTTPS 根地址（本机回环可用 HTTP），或指向 4311、4312。授权码没有发出。                                       |
| `spool_key_invalid`              | 没有设置 `COLLECTOR_SPOOL_KEY`，或它不是 32 字节。                                                                        |
| `credential_unreadable`          | spool 里已有的激活记录用当前密钥解不开。恢复原密钥；确认不再需要原记录时，删除 `node-credential.enc` 后用重新授权码激活。 |
| `credential_storage_unavailable` | spool 目录不可写。                                                                                                        |
| `config_invalid`                 | 配置文件不存在或不合法。                                                                                                  |
| `invalid_command`                | 参数不对。`hint` 里是用法；配置里没有 `api` 时必须带 `--api`。                                                            |

重新授权和更换终端有三点要注意：

- 节点日志出现 `node_forbidden`，或 `android_web_bindings_unavailable` 带 401 时，请管理员为**这个终端**生成重新授权码（`POST /api/v1/admin/collector-app/nodes/{nodeId}/enrollment-codes`），重新执行激活命令，再重启节点。未收尾的任务记录和待上传的回答留在 spool 里，重启后继续。
- 每次激活都会换发令牌，旧令牌立即失效。一个终端只在一处激活；同一个终端不要同时给另一台宿主机或原生 App 节点使用。
- spool 里的任务记录按终端 ID 加密。授权码属于另一个终端时，激活会以 `activation_terminal_mismatch` 拒绝。确实要换终端时，在授权码有效期内加 `--switch-terminal` 重新执行，旧终端名下尚未上传的记录此后不再提交。

## 沿用旧配置

原来的写法仍然有效，不必立刻迁移：配置里写 `api`、`nodeId`，每台虚机列出 `bindings`（`bindingId`、`tenantId`、`siteId`、`platformCode`、`contract`），令牌放在 `ANDROID_WEB_NODE_TOKEN`。只要设置了这个环境变量，节点就使用它和配置里的 `api`、`nodeId`，此时已保存的激活不起作用，启动时会输出 `android_web_environment_override` 提醒。两种写法可以按虚机混用：写了 `bindings` 的虚机用配置里的，没写的从 API 读取。

把已在运行的宿主机改成授权码方式时，用该终端的**重新授权码**激活，不要新建终端，否则原 spool 里的记录读不出来。激活成功后删掉 `ANDROID_WEB_NODE_TOKEN`，并从配置里去掉 `nodeId`。`api` 可以留着，它只覆盖激活时记下的地址。契约文件按平台代码命名并填好 `contractDir` 后，再去掉各虚机的 `bindings`。

## 启动

```powershell
pnpm collector:android-web:serve:built D:/collector-private/config.json
```

常驻运行使用上面的命令。它每次启动先构建再运行产物，所以更新代码后直接重启即可，不会跑到旧产物。2026-12-07 在 Linux 沙箱中实测，启动完成时进程内存约 138 MB、启动约 0.25 秒（不含约 0.5 秒构建）。这种方式还没有在 Windows 宿主机上启动过，首次启用时先确认探测和一条任务正常。如果它在宿主机上无法启动，改用从源码运行的命令，配置、环境变量和行为相同，内存约 197 MB：

```powershell
pnpm collector:android-web:serve D:/collector-private/config.json
```

配置文件支持以下可选项，修改后重启节点生效。

| 配置项              | 默认     | 说明                                                                                                                                                      |
| ------------------- | -------- | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `bindingIntervalMs` | `1000`   | 同一台虚机上两个绑定之间的等待，500–60000 毫秒。调小能更快发现新任务，同时每个绑定的探测和领取请求更频繁，原生 App 节点抢到前台锁的机会更少               |
| `pageReads`         | `"auto"` | 页面读取的发送方式。`auto` 在每台虚机首次连接时对转发链路计时一次，同时发送明显更快就同时发送，否则逐个发送。可写 `"sequential"` 或 `"together"` 强制指定 |
| `idleLeaseFirst` | `false` | 在前台锁内先领题。空领后仅在需要续期时打开浏览器。得到新任务后立即重新核对设备、已装版本、契约与页面。 |
| `periodicProbes` | `false` | 按绑定错开完整就绪探测及上报，间隔见 `probeIntervalSeconds`。关闭时每轮都在领题前检查页面并探测，这是有意的：领题前本来就要确认页面就绪，此时网页探测间隔不起作用。 |
| `probeIntervalSeconds` | `120` | 续期目标间隔，接受 1–300 的整数秒，只在 `periodicProbes` 开启时起作用。服务端下发 `webProbeIntervalSeconds`（60–300）后以服务端为准。节点在绑定轮到且设备锁可用时执行；服务端就绪有效期为 5 分钟，间隔超过 120 秒时为 3 个间隔。 |
| `pacedIdlePolling` | `false` | 用本机成功完成一次完整空闲巡检的实测耗时安排后续轮询，避免空领变快后增加请求密度。 |
| `cacheIdleIdentity` | `false` | 复用空闲巡检的设备识别结果。本机 ADB transport 变化、监听中断或设备命令失败后重新识别。 |

`auto` 的计时结果在节点日志里每台虚机输出一行，例如 `{"event":"android_web_page_reads","link":"emulator-5556","mode":"together","sequentialMs":21.4,"togetherMs":6.2}`。`mode` 是之后采用的方式，重启节点会重新计时。

节点并行处理不同虚机，同一台虚机依序运行绑定，每个绑定之后等待 `bindingIntervalMs`。按每个空闲绑定探测约 1.5 秒估算，七个绑定轮一圈约 18 秒（等待 3 秒时约 32 秒），每台虚机每分钟约 48 次 API 请求。API 默认按来源 IP 限流每分钟 600 次，同一出口 IP 后面的虚机和其他采集进程合计不要接近这个数。原生 App 节点与网页节点按当前 ADB serial 争用同一前台锁。在调查登录、验证码或设备验证前先暂停相应绑定，由操作人员处理。节点只连接指定包当前进程已有的调试套接字。浏览器无进程时，使用其正常启动入口恢复标签页。

四个 W2 开关全开、续期配置为 120 秒时，稳定的两次续期之间只持锁领题；禁用身份缓存会恢复现场识别，禁用周期探测会恢复逐轮探测。节点通过本机 ADB 服务订阅设备列表。缺少可核验的 transport_id 时改为现场识别。进程刚启动时，服务端仍就绪的绑定可立即参与轮询，新绑定需等首次探测成功。七绑定合成测量与真实设备验收状态见 [W2 离线验收](../12-08-collector-throughput-w2-android-web-idle/implement.md)。

使用 W2 巡检时，发现登录、验证或限流会停止该绑定。操作人员处理后，动态绑定可先停用、待节点同步后再启用；静态绑定重启节点重新探测。已有发送意图仍按原任务恢复。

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

每份外置契约须指定平台、契约版本、reviewedAt、browserVersion，以及登录／挑战／限流状态、已登录账号、选中模式、编辑器、发送按钮、用户及回答容器、正文、生成中和完成标志。来源字段按实际页面审核，可以使用所属回答的卡片或由该回答打开的来源面板。契约审核不按时间过期（2026-12-09 起取消原七天有效期），reviewedAt 不得晚于当前时间，版本须与控制面登记一致；页面改版由契约自身的页面检查拦截。Slate 编辑器可用 composerKind=slate。每站可配 answerWaitSeconds，默认 180 秒，实际等待受服务端执行截止限制。长文可以指定回答内的 expandAnswer 按钮以及 scrollAnswer，节点展开后重新核对原题、完成标志及稳定正文。完整契约结构见[校验代码](../../apps/collector/src/android-web/contracts.ts)。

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
