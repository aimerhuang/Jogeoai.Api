# Windows 网页采集：六平台单题试采

试采运行工作区源码，复用本机 `web-node` 已初始化的 Camoufox 和专用浏览器目录，不覆盖独立安装包。与 `serve` 分开执行，先确认同一账号没有运行其他浏览器或采集任务。不会激活节点、上报绑定、领取服务器任务、提交结果或写入报表。

## 1. 人工登录

在 `collector` 目录运行 `./scripts/web-trial-windows.cmd`。逐项选择 `Y` 打开、`N` 跳过、`Q` 退出。只在对应窗口人工登录或完成验证。确认已登录后回到命令窗口按 Enter 保存并关闭。不要把密码或验证码发给其他人。该菜单不会发题。

依次为豆包 `doubao`、千问 `qwen`、腾讯元宝 `tencent_yuanbao`、Kimi `kimi`、智谱清言 `zhipu_qingyan`、文心 `ernie`；本机使用 `<平台>-01`。需要其它别名时使用 `pnpm collector:web:trial <平台> <别名>` 并配置正确的浏览器与外部账号数据目录。

## 2. 先检查，再试一题

```powershell
# 不发题。确认当前平台的出口与国家探测站点同路，且使用授权专用账号。
.\scripts\web-trial-windows.cmd doubao
# 明确发一题；会在该平台产生真实对话，不会向 Jogeoai 提交。
.\scripts\web-trial-windows.cmd doubao --send
```

固定问题：「请联网查找中国国家博物馆和故宫博物院公布的参观预约方式，分别简述预约步骤、入馆证件和注意事项，并列出官方资料来源。」

- `preflight_ok`：同一浏览器上下文访问 `ipinfo.io/country` 返回 CN，平台页语言和时区符合要求，未见登录、验证或草稿等阻塞。不能替代人工确认账号与实际平台路由。
- `blocked`：没有进入发送。`login_required` / `challenge_required` 需要人工处理，`egress_unconfirmed` / `environment_mismatch` 先核查网络、语言和时区，不自动修改环境或账号身份。
- `answered`：当前问题之后的回答已稳定并通过归属检查。`declared` 为页面声明数（不展示时为 null），`searchRead` 为读取条数，`urls` 为合并行内引用后可用链接的去重数量。Kimi 不同搜索步骤可以重复引用同一网页。
- `screenshot: saved`：本轮回答正文长截图已保存，Windows 脚本默认在 `%LOCALAPPDATA%\Jogeoai\web-node\data\trials\<平台>\<随机编号>\answer.png`，不上传。`skipped` 或 `write_failed` 表示未取得可用图片；不要为截图自动发第二次。详见[网页回答长截图](prd.md#33-网页回答长截图)。
- `attempted: true` 表示可能已发送；失败也不自动重发。重新执行 `--send` 会再次发送，应先检查该平台历史对话。真实试采不产生服务器样本 ID，不能替代领取和入库验收。

## 本机核对（2026-12-21）

六个平台真实主页均可达、输入框可见；六个独立目录都显示登录提示，检查均以 `login_required` 停止，未向平台发题。离线合成网页通过，不等同真实账号试采。尚未更新 Windows 常驻安装包或启动正式任务。
