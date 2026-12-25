# 国内七平台默认派单：主渠道与备用渠道

2026-12-24：客户只选平台。下表是[采集端的主备偏好](../../apps/collector/src/platform-routes.ts)，不是运行库的配置快照。实际派单、切换时机、引用判定与结算由 [API 和 Worker](../../../docx/platform-collection-routes.md) 决定。

| 平台     | 平台代码          | 主渠道 | 备用渠道 |
| -------- | ----------------- | ------ | -------- |
| DeepSeek | `deepseek`        | 网页端 | App      |
| 千问     | `qwen`            | 网页端 | App      |
| Kimi     | `kimi`            | 网页端 | App      |
| 豆包     | `doubao`          | 网页端 | App      |
| 文心一言 | `ernie`           | 网页端 | 无       |
| 智谱清言 | `zhipu_qingyan`   | App    | 网页端   |
| 腾讯元宝 | `tencent_yuanbao` | App    | 网页端   |

## 节点执行

- 网页按 `WEB_NODE_ACCOUNTS` 中的实际账号轮询，App 按设备轮询。每轮先检查本端为主的平台，同组保留配置顺序。网页并发满后从上次位置继续，空队列和领取失败不占名额。App 等待模式只在 API 返回的同批候选中优先检查本端为主的平台。
- 两端都要保留备用绑定。只有备用任务时正常领取，不由节点另设等待时间。文心 App 即使在旧配置中被启用，也不参与本地试采、绑定上报或领取。原有登录、验证码、人工停用、冷却与并发限制照常生效。
- 节点仍通过绑定区分 `consumer_web` 与 `consumer_app`，检查任务的平台和绑定后才执行。不在两端同时发题，也不因失败自行换端。服务端决定转备用后，备用节点只按新租约执行。

## 上线前核对

迁移 093 的初始值中，**DeepSeek 和豆包是 App 主、网页备**。已运行的环境以后台「模型配置」为准。只更新采集端不会改变 API 的派单配置。

系统管理员可将 `GET /api/v1/admin/platform-routes` 返回的完整 JSON 在本机通过标准输入传给 `pnpm -s collector:routes:plan`。示例（PowerShell，文件保存在仓库外）：

```powershell
Get-Content -Raw -Encoding utf8 "$HOME/platform-routes.json" | pnpm -s collector:routes:plan
```

该命令不联网，不需要管理员令牌。输出 `[]` 表示七个平台的主备一致，不表示渠道在线。否则仅列出有差异的 PUT 路径和请求体，保留原来的 `trial` 和版本号，不修改切换时长。管理员核对后在后台调整，再重新导出确认。设置从各品牌下一轮起生效，已有任务沿用原设置。
