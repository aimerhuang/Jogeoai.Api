# 部署说明：API 与采集端

本文说明如何部署数据服务器、前端服务器和多台采集电脑。服务器命令在后端仓库根目录运行。

| 目录 | 内容 |
|---|---|
| 仓库根目录 | Jogeoai.Api（.NET 10）：`src/Jogeoai.Api`（HTTP API）、`src/Jogeoai.Worker`（后台任务）、`db/migrations`（MySQL 迁移） |
| `deploy/` | 服务器用的 Dockerfile、`compose.yml`、`.env.production.example` |
| 采集端根目录 | 本机双仓布局为 `../Ai-visiblility-collector/`，[公开导出脚本](../scripts/export-public-repo.sh)把它放在公开仓库的 `collector/`。其中的 `README.md` 和 `docs/runbooks/` 说明网页与安卓 App 采集 |

> 状态说明：本文中标注“已验证”的内容是在一台 Apple Silicon Mac 上用隔离的 compose 项目实测过的（见文末“验证记录”）。本文未记录生产服务器、真实网关、HTTPS 或多台采集电脑联合运行的验收。

## 1. 拓扑

```
浏览器 ──HTTPS──▶ 前端服务器 (Nginx)
                   ├─ /       → Jogeoai.web 的 dist/
                   └─ /api/   → 反代到 https://<后端域名>/api/

数据服务器（本仓库 deploy/compose.yml）
  宿主机网关 (Caddy / Nginx, :443) ──▶ 127.0.0.1:5260 → api 容器 :8080
  api、worker ──▶ mysql（只在 compose 内网，不映射端口）

采集电脑 A/B/C …（原生运行，不用 Docker）
  每台：1 个 App 节点（pnpm collector:app:serve）+ N 台安卓模拟器
  只向后端发起 HTTPS 出站请求：/internal/collector/app/*
```

- 采集端只连后端，不连数据库；后端不需要主动连采集电脑，采集电脑不用开放入站端口。
- 前端不在本仓库（Jogeoai.web）。保持**同源反代**：浏览器只访问前端域名，`/api/` 由前端服务器转发。不要把前端改成跨域直连后端（会话 Cookie 是 HttpOnly + SameSite=Lax，后端 CORS 不允许携带凭据）。

## 2. 数据服务器：API + Worker + MySQL

### 2.1 准备

- Linux 或 macOS，Docker 29+ 与 Compose v2。所用的官方基础镜像（.NET 10、MySQL 8.4）都提供 amd64 与 arm64；目前只在 arm64（Apple Silicon）上实测过构建。
- 至少 4 GB 内存、20 GB 磁盘（MySQL 数据与镜像）。
- 一个解析到本机的后端域名，供网关签发证书。

### 2.2 配置

```bash
git clone https://github.com/aimerhuang/Jogeoai.Api.git
cd Jogeoai.Api
cp deploy/.env.production.example deploy/.env
chmod 600 deploy/.env
```

编辑 `deploy/.env`（变量说明见文件内注释）。生成随机密钥可以用 `openssl rand -hex 24`。

| 变量 | 说明 |
|---|---|
| `MYSQL_PASSWORD`、`MYSQL_ROOT_PASSWORD` | 必填。首次启动时用来创建数据库账号；之后改这里**不会**改已有账号的密码 |
| `API_PORT` | API 在宿主机上监听的端口，只绑定 `127.0.0.1`，默认 5260 |
| `COLLECTOR_CHINA_SERVICE_TOKEN` | 网页采集端（Playwright）调用 `/internal/collector/*` 的令牌；不用网页采集可留空 |
| `COLLECTOR_CHINA_TENANT_ID_0` | 网页采集端允许的租户 GUID |
| `COLLECTOR_APP_TENANT_ID_0` | 单个开放 App 渠道的租户 GUID，可留空 |
| `APP_CHANNEL_OPEN_TO_ALL_TENANTS` | `true` 时 App 渠道对全部租户开放，不再看租户名单；默认 `false`。API 与 Worker 用同一个值。发布国内平台主备渠道前必须为 `true`，否则名单外的团队用不了 App |
| `COLLECTOR_APP_TENANT_IDS` | 可填写多个租户 GUID，用逗号、分号或空格分隔。与上一项合并，两项都留空时对所有租户关闭。修改后用 Compose 重新创建 API 和 Worker 容器 |
| `EMAIL_*` | 注册验证码、重置密码和免费体检报告邮件共用的 SMTP；密码填 SMTP 授权码。缺失时免费体检入口不可用 |
| `FREE_CHECK_*` | 首页免费体检的开关、名额与时效，只传给 api 容器。`FREE_CHECK_CAPTCHA_*` 是提交前的人机验证：`PROVIDER` 为 `none` 或 `aliyun`，取值无效或 `aliyun` 缺项时 API 拒绝启动。见 [免费体检说明](free-visibility-check.md) |
| `PASSWORD_RESET_SITE_URL` | 邮件里前端链接的站点地址（如 `https://app.example.com`），只传给 api 容器（`Auth__PasswordReset__SiteUrl`）。重置密码链接为 `{地址}/reset-password#token=…`，体检报告链接为 `{地址}/check/…`。留空时两个重置接口返回 503 `PASSWORD_RESET_NOT_CONFIGURED`，免费体检入口也不可用；不会退回到 `Blog:SiteUrl`。依赖迁移 073，见 [后台用户管理说明](admin-user-management.md) |
| `JOGEOAI_TAG` | 镜像标签；升级和回滚都靠它 |
| `JOGEOAI_SUBNET` | compose 网络的网段，默认 `172.30.250.0/24`。同一个值也传给 API，作为受信代理网段（`ForwardedHeaders__KnownNetworks__0`）。只在和宿主机已有网段冲突时才改 |
| `FRONTEND_PROXY_IP` | 前端服务器访问后端网关时的出口 IP（单个 IP，不是网段），传给 API 作为受信代理（`ForwardedHeaders__KnownProxies__0`）。留空表示只信任宿主机网关这一跳，API 看到的浏览器流量来源是前端服务器 IP |
| `FORWARDED_LIMIT` | API 最多采用 `X-Forwarded-For` 中的几项，默认 2（前端服务器 + 宿主机网关）。只能是 1–5，否则 API 拒绝启动 |

后三个变量只传给 api 容器，Worker 没有 HTTP 入口。它们怎样和网关配合见 2.4 节“转发头”。网络已经创建过的项目修改 `JOGEOAI_SUBNET` 后，旧网络不会自动换网段，需要先 `down`（不要加 `-v`）再 `up`；这一步没有实测过。

网页采集端需要第二个租户时，在 `deploy/compose.yml` 的 `x-dotnet-env` 里增加 `Collector__ChinaTenantIds__1`。

### 2.3 启动

先核对目标项目和卷。本地与服务器 Compose 都默认使用项目名 `jogeoai`。同机已有开发栈时，在服务器的 `deploy/.env` 设置独立的 `COMPOSE_PROJECT_NAME`、无冲突的网段和空闲的 `API_PORT`。

- **全新 MySQL 卷。** [Dockerfile.mysql](../deploy/Dockerfile.mysql) 把 `db/migrations/*.sql` 全部打入镜像，当前为 001–096。空库执行到 094 时没有可转换的数据，直接进入平台配置状态，不需要清单和确认。默认入口只在空卷首次启动时按文件名用 utf8mb4 执行，包含 063。即使三个回填数都是零，063 也会写入一次性完成标记，后来重放不会补入新增数据。用于正式发布时按下例推迟 063。
- **已有业务库或恢复备份。** 已初始化的数据卷不会自动补迁移。先按 2.5 节核实备份和实际结构，完成本次发布的前置迁移，再启 API 和 Worker。

在全新生产卷首次启动前，在部署机的 `deploy/` 下准备一个仅含 SQL 注释的普通文件 `defer-063.sql`，并将下列 Compose 覆盖保存为 `deploy/compose.defer-063.yml`。它只覆盖镜像内 063 的初始化文件，062、064 和完成标记脚本仍按序执行。下列挂载方案未在生产服务器实测。

```yaml
services:
  mysql:
    volumes:
      - type: bind
        source: ./defer-063.sql
        target: /docker-entrypoint-initdb.d/063_cloro_android_backfill.sql
        read_only: true
        bind:
          create_host_path: false
```

```bash
docker compose -f deploy/compose.yml -f deploy/compose.defer-063.yml --env-file deploy/.env up -d --build mysql
docker compose -f deploy/compose.yml -f deploy/compose.defer-063.yml --env-file deploy/.env ps
```

MySQL 健康检查要求初始化标记 `/var/lib/mysql/.jogeoai-initdb-complete` 和成功的数据库连接。在新库核对 062 的设备列、064 的批次表已存在，且尚无 063 的 `cloro_android_rollout` 表。若新卷初始化中断，先查看 MySQL 日志并修正失败原因。需要重置时列出实际项目、卷名和数据内容，核实该 MySQL 卷可重建并取得确认。保留单独存放知识库的 `knowledge_data` 卷。

完成前置迁移后启动服务。以下示例沿用新库的覆盖文件和默认端口 5260；已有业务卷若从未使用这个覆盖文件，省略第二个 `-f` 参数。

```bash
docker compose -f deploy/compose.yml -f deploy/compose.defer-063.yml --env-file deploy/.env up -d --build api worker
docker compose -f deploy/compose.yml -f deploy/compose.defer-063.yml --env-file deploy/.env ps
curl -fsS http://127.0.0.1:5260/health/live
curl -fsS http://127.0.0.1:5260/health/ready
```

API 使用 Production 配置，由网关终止 TLS；Swagger 关闭。Worker 运行采集、分析、计划与 App 截止处理等后台任务。Web 发布、真实冒烟、通知和 063 的执行时点见 2.5 节。

### 2.4 网关（必须）

API 只监听 `127.0.0.1`，需要在宿主机上放一个 TLS 网关转发到它。三组路径的放行方式不同（2026-11-27 确定；原雷电 9 网页节点的 `/internal/collector/android-web/*` 已于 2026-12-11 删除，网关上的对应放行可一并撤掉）：

| 路径 | 网关放行 | 应用层鉴权 |
|---|---|---|
| `/internal/collector/app/*`（App 采集节点） | **不限来源 IP**。采集电脑多、出口 IP 不固定，不做白名单 | `activate` 凭短期授权码激活，其他六个端点使用节点自己的令牌，可单独吊销或停用（见 3.1 节） |
| `/internal/collector/*` 的其余路径（桌面网页采集端） | 只放行网页采集电脑的出口 IP | 桌面网页采集端共用 `COLLECTOR_CHINA_SERVICE_TOKEN`，单台令牌不能独立吊销。`GET /internal/collector/health` 可匿名访问 |
| `/api/*`、`/health/*` | 只放行前端服务器的 IP | 受保护的 API 要求用户会话；健康探针和显式匿名的 API 入口可匿名访问 |

Caddy 示例（`/etc/caddy/Caddyfile`，自行替换域名和 IP）：

```
api.example.com {
    handle /internal/collector/app/* {
        reverse_proxy 127.0.0.1:5260
    }
    handle /internal/collector/* {
        @allowed remote_ip <网页采集电脑出口 IP …>
        handle @allowed {
            reverse_proxy 127.0.0.1:5260
        }
        handle {
            respond 403
        }
    }
    @api path /api/* /health/*
    handle @api {
        @allowed remote_ip <前端服务器 IP>
        handle @allowed {
            reverse_proxy 127.0.0.1:5260
        }
        handle {
            respond 403
        }
    }
    handle {
        respond 404
    }
}
```

这只是示例，未在真实服务器上验证。`/swagger`、`/openapi` 不要对外开放。如果要开放 `/mcp`，单独加规则（应用层用 MCP 令牌鉴权）。

- **采集接口分别限制请求体和访问频率。** 下述带令牌接口先鉴权再读取请求体。匿名 `POST /internal/collector/app/activate` 单独限制为 4 KiB，每个可信客户端地址每分钟默认 10 次（`COLLECTOR_ACTIVATION_PERMIT_PER_MINUTE`）；未知来源共用一个桶，包括本机开发环境。超限时返回 429 和 `Retry-After`。
  - **请求体上限**：App 的 `leases`、`sent`、`heartbeats`、`failures` 为 16 KiB，`bindings/report` 1 MiB，`results` 4 MiB；网页通道的 `results` 6 MiB，其余 16 KiB。超限返回 413，不反序列化。网关上的请求体上限不要小于这些值，否则合法的结果提交会被网关拒绝。
  - **先鉴权后读请求体**：令牌缺失、错误或节点被停用时直接返回 401 / 403，应用不读取也不解析请求体。带令牌的 App 请求仍然会查一次节点表；`/internal/*` 和 `/mcp` 的请求不再查用户会话表。
  - **按客户端 IP 限流**：除单独限流的 `activate` 外，`/internal/collector/*`（含匿名 `health`）对每个可识别客户端 IP 默认每分钟放行 600 次，超出返回 429 和 `Retry-After`，被拒的请求不查库。
    - **没有配置受信转发头时，带令牌接口跳过按 IP 的应用内限流**（请求体上限和先鉴权后读请求体照常生效）。这时 API 启动日志里有一行 Warning：`Collector rate limit inactive: …`。只能靠网关限流。
    - **转发头配好之后，只对“网关给出了客户端地址”的请求限流。** API 处理转发头之后得到的地址如果仍是受信代理自己（compose 网段里的地址或 `FRONTEND_PROXY_IP`），说明网关没有写 `X-Forwarded-For`，这个请求不限流。从前端服务器、宿主机本机或 compose 网络里其他容器自己发出的请求也因此不受限流。
    - 为什么这样设计（2026-11-27 评审后修订）：限流先于鉴权，不带令牌的请求同样计数，而 App 采集路径在网关上不限来源 IP。如果在不知道客户端地址时按网关地址限流，所有采集电脑共用一个桶，任何人每秒发约 10 个请求就能让它一直处于用完的状态，全部采集电脑收到 429 后各自退避 10 分钟。所以这种情况下不限流，而不是把所有人一起锁住。
    - 网关按下文“转发头”的第 1 条覆盖不受信来源的 `X-Forwarded-For`，API 才能按真实客户端地址限流。
    - 600 的依据：一个网页采集进程空闲时每秒轮询一次，加上心跳约 100 次 / 分钟；App 节点每个绑定约 1–5 次 / 分钟。同一出口 IP 后面的采集进程很多时需要调高：在 `deploy/compose.yml` 的 api 服务 `environment` 里增加 `Collector__RateLimit__PermitPerMinute: "<次数>"` 后重新 `up`。必须是不小于 1 的整数，否则 API 拒绝启动。这个写法没有在服务器上验证过。
    - 新版 App 节点对 429 遵守 `Retry-After`，401 会停止请求并提示重新授权。旧版仍以约 10 分钟退避处理拒绝。
  - **网关限流仍然建议配置**：没有配置转发头时，带令牌接口依赖网关限流；配置之后，分布在很多 IP 上的来源每个 IP 仍能以 600 次 / 分钟触发节点表查询，这部分也只能靠网关。限流按完整的 IP 地址分桶，IPv6 来源在自己的前缀里换一个地址就是一个新桶。Caddy 限流需要额外插件，Nginx 自带 `limit_req`。没有验证过。
- 不使用网页采集时，把 `COLLECTOR_CHINA_SERVICE_TOKEN` 留空，网页通道的领取和提交接口一律返回 401，网关上那一段可以直接改成 `respond 403`。
- 网页采集电脑的出口 IP 也不固定时，可以把那一段同样改成直接转发，风险高于 App 通道，原因见上表。

#### 转发头：让 API 看到真实的客户端 IP

宿主机网关经端口映射进入 api 容器，所以 API 看到的 TCP 对端是 compose 网络里的地址，不是真实客户端。注册、验证码、兑换失败等限流按客户端 IP 分区，会话记录也保存来源 IP，这些都依赖 `X-Forwarded-For`。API 的规则（2026-11-27 实现，见 README“代理与来源校验”）：

- 只有 TCP 对端在受信列表里，才读取 `X-Forwarded-For` 和 `X-Forwarded-Proto`。受信列表是 `JOGEOAI_SUBNET`（宿主机网关这一跳）加 `FRONTEND_PROXY_IP`（前端服务器这一跳）。
- 从 `X-Forwarded-For` **最右边**一项开始往左取。当前这一跳受信才取下一项；遇到不受信的地址，或取满 `FORWARDED_LIMIT` 项，就停。
- 不读取 `X-Forwarded-Host`。

对网关的要求：

1. **宿主机网关必须在每个请求上自己写 `X-Forwarded-For`，最右边一项是它看到的对端 IP。** 对端不受信时（采集电脑、MCP 客户端、其他任何直接访问者），必须**覆盖**客户端带来的值，不能追加，更不能原样透传。API 信任整个 compose 网段，宿主机网关送来的最右一项一定会被采用；如果网关原样透传，客户端就能随意填写自己的 IP，限流和来源记录都会失效，比不配置转发头更糟。
   - Caddy：`reverse_proxy` 默认会覆盖。对端不在 `trusted_proxies` 里时，客户端带来的 `X-Forwarded-*` 被丢弃，改写为对端 IP 和实际协议。
   - Nginx：默认把客户端的请求头**原样转给上游**。每个 `location` 都要显式写 `proxy_set_header X-Forwarded-For $remote_addr;` 和 `proxy_set_header X-Forwarded-Proto $scheme;`。
2. **只有来自前端服务器的请求，宿主机网关才保留它带来的值并在后面追加前端服务器 IP。**
   - Caddy：在全局选项里把前端服务器列为受信代理，例如 `{ servers { trusted_proxies static <前端服务器 IP> } }`。
   - Nginx：只在已经限制为前端服务器 IP 的 `/api/` 那一段使用 `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;`。
3. **前端服务器面对的是浏览器，全部不受信**：`/api/` 反代里写 `proxy_set_header X-Forwarded-For $remote_addr;`（覆盖）和 `proxy_set_header X-Forwarded-Proto $scheme;`。如果这里误用了追加，浏览器自带的值会排在最左边；`FORWARDED_LIMIT=2` 时 API 不会取到它。

各路径的跳数（`FORWARDED_LIMIT=2`）：

| 路径 | 链路 | 到达 API 的 `X-Forwarded-For` | API 得到的客户端 IP |
|---|---|---|---|
| `/api/*` | 浏览器 → 前端服务器 → 宿主机网关 → api，两跳 | `<浏览器 IP>, <前端服务器 IP>` | 浏览器 IP |
| `/internal/collector/*`、`/mcp` | 客户端 → 宿主机网关 → api，一跳 | `<客户端 IP>` | 客户端 IP。它不是受信代理，所以不会再往左取；客户端自带的值在网关覆盖时已被丢弃，即使残留在左边也不会被采用 |

- `FRONTEND_PROXY_IP` 留空，或宿主机网关没有把前端服务器列为受信代理（于是把头覆盖成前端服务器 IP）时，`/api/*` 得到的是前端服务器 IP。所有浏览器用户仍然落在同一个限流分区，和没有转发头时一样，不会被伪造，但问题也没有解决。
- 能直接连到宿主机 `127.0.0.1:${API_PORT}` 的进程，以及 compose 网络里的其他容器，都在受信网段内。不要让其他程序复用这个端口或这个 compose 网络。
- 不要给 api 容器设置 `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`，它会让框架信任所有来源的转发头。

部署后核对（**尚未在真实环境做过**）：

- API 启动日志里应有 `ForwardedHeaders enabled: knownProxies=1 knownNetworks=1 forwardLimit=2`。出现 `ForwardedHeaders disabled` 说明两个受信项都没有传进容器。
- 从浏览器故意输错一次密码，API 日志 `LoginRejected … ip=` 应是浏览器的出口 IP。
  - 是 `JOGEOAI_SUBNET` 里的地址：宿主机网关没有写 `X-Forwarded-For`。
  - 是一个不在 `JOGEOAI_SUBNET` 里的内网地址，而且转发头明显没有生效：容器看到的对端不在受信网段内。这取决于 Docker 的端口映射方式，本文假设对端是 compose 网络的网关地址，Linux 服务器和 Docker Desktop 上都还没有核对。
  - 是前端服务器 IP：第 2 条没有配好，或 `FRONTEND_PROXY_IP` 为空。
- 从一台不受信的机器带上伪造的 `X-Forwarded-For` 请求 `/internal/collector/*`，API 记录的来源仍应是那台机器的真实 IP。
- 不带令牌向 `/internal/collector/app/leases` 发送一段损坏的 JSON，应返回 401（不是 400）；带有效节点令牌发送超过 16 KiB 的请求体，应返回 413。API 启动日志里不应出现 `Collector rate limit inactive`；出现时应核对受信转发头配置。普通采集接口会跳过按 IP 的限流，激活接口仍对未知来源合并限流。

### 2.5 迁移已有数据 / 执行新迁移

**从备份恢复。** 在源库做一致性备份，核对备份文件完整性并记录关键表行数。下例在支持 `pipefail` 的 shell 运行，任一步失败即停止恢复流程。

```bash
set -e -o pipefail
mysqldump --default-character-set=utf8mb4 --single-transaction --routines --triggers \
  -h 127.0.0.1 -u root -p jogeoai | gzip > jogeoai-YYYYMMDD.sql.gz
gzip -t jogeoai-YYYYMMDD.sql.gz
```

在独立的恢复目标按 2.3 节只启动 MySQL。初始迁移已建表，直接导入旧备份会混合两个版本的结构。核对实例、项目、目标库名与卷，确认库中只有本次初始化的表和种子数据、没有业务数据。列明对象并取得确认后，由管理员重建这个目标库。保持 API 和 Worker 停止，再导入已核验的备份。

```bash
set -e -o pipefail
gunzip -c jogeoai-YYYYMMDD.sql.gz | docker compose -f deploy/compose.yml --env-file deploy/.env \
  exec -T mysql sh -c 'MYSQL_PWD="$MYSQL_ROOT_PASSWORD" mysql --default-character-set=utf8mb4 -uroot "$MYSQL_DATABASE"'
```

核对导入退出状态、关键表行数、列和迁移产物，再按恢复后的实际结构补迁移。MySQL 卷上的初始化标记不能证明导入的库已升级。已有业务库就地升级也先备份，按目标库缺失项逐个执行已审阅的 SQL。以下为单文件执行方式，按脚本要求选用应用账号或 root。

```bash
docker compose -f deploy/compose.yml --env-file deploy/.env exec -T mysql \
  sh -c 'MYSQL_PWD="$MYSQL_PASSWORD" mysql --default-character-set=utf8mb4 -u "$MYSQL_USER" "$MYSQL_DATABASE"' \
  < db/migrations/0NN_xxx.sql
```

- **Cloro 安卓网页采集。** 确认已迁移到 061 后备份并执行 062，再同时发布 API 与 Worker、发布新版 Web。取得真实调用的积分授权，分别验证两个 Google 引擎的安卓检测，向受影响团队通知检测数、积分和统计口径的变化，然后执行原始 063 文件并记录三个回填数。若目标库已经有 063 完成标记，先核对上线记录与目标配置；重放会直接返回零。首个到期时隙与回滚条件见[设备说明](cloro-device.md)。
- **国内平台主备渠道。** 已有业务库须按固定顺序执行：备份 → 补齐 075、079 等前置迁移 → 093 → 导出清单并由用户逐项确认 → 停旧 API、等旧 Worker 清空待处理时隙后停 Worker → 094 → **同时**启动新 API 与 Worker → 发布新版 Web → 打开「网页采集」。094 改写数据，执行期间不能有任何版本的 API 或 Worker 运行，并避开每日监控时刻前后 30 分钟。API 与 Worker 都须设置 `APP_CHANNEL_OPEN_TO_ALL_TENANTS=true`。**不能直接恢复旧镜像回滚**：须先构建带跨渠道覆盖补丁的回滚镜像。完整步骤见[国内平台主备渠道](platform-collection-routes.md) §9、§10。
- **全渠道统计。** 064 是独立的历史补算批次表迁移，可在 063 推迟期间执行。顺序为 064 → 同时发布 API 与 Worker → 升级采集节点 → 发布试点 Web。执行迁移后，历史补算仍须显式发起。见[全渠道统计与历史补算](all-channel-analytics.md)。

其他模块按 [README](../README.md) 对应章节核对前置迁移。

### 2.6 升级与回滚

选择本次版本，在 `deploy/.env` 写入唯一的 `JOGEOAI_TAG`。按 2.5 节完成发布前迁移，再执行 2.3 节的服务启动和检查。保留旧标签对应的本地镜像。

回滚前先核对模块的数据库和在途任务兼容条件，尤其是已存在安卓任务的 062 / 063，以及已执行 094 的库（须先执行 094 回滚，再启动专用回滚镜像）。符合回退条件后恢复旧标签，用同一套 Compose 配置执行 `up -d --no-build`。镜像回滚不会改变数据库；涉及数据移除时按模块说明确认对象、备份与回滚步骤。每日备份 MySQL 和存放知识库文件的 `knowledge_data` 卷，并异地保存。

### 2.7 内存与 GC

API 默认使用 Workstation 并发 GC（`src/Jogeoai.Api/Jogeoai.Api.csproj`），Worker 不变。2026-12-07 本机实测：

- 压测后 API 常驻内存约 205 MB；改动前使用 Server GC 时为约 750 MB。
- 并发 32 时，不查库的接口峰值吞吐低约 13%；查库接口吞吐不受影响，耗时主要在数据库往返。

需要更高的纯 CPU 吞吐时，在 `deploy/.env` 的 api 环境里设置 `DOTNET_gcServer=1` 并重启 api，不需要重新构建。数据见 [实测报告](../tests/perf/api-slim-perf-20261207.md)。

### 2.8 日志

```bash
docker compose -f deploy/compose.yml --env-file deploy/.env logs -f api worker
```

## 3. 采集端

以下路径相对于采集端根目录，命令也在此执行。公开导出版本进入 `collector/`，本机双仓布局进入相邻的 `../Ai-visiblility-collector/`。

| 通道 | 运行位置 | 采集端操作手册 |
|---|---|---|
| **App 通道**（安卓模拟器，主力） | 每台采集电脑上原生运行 | 本节步骤及 `docs/runbooks/app-channel-node.md`、`docs/runbooks/app-channel-local.md` |
| 网页节点（Camoufox 浏览器） | 需要有人登录浏览器账号的 Mac | `docs/12-19-web-camoufox-cn/`：PRD、[测试结果与环境配置汇总](../collector/docs/12-19-web-camoufox-cn/results-and-environment.md) |

> 为什么采集端不放进服务器的 Docker：安卓模拟器不能在 Mac 的 Docker 里运行，App 通道需要宿主机上的 adb 和模拟器；网页通道需要有人在浏览器里登录、处理验证码。`deploy/compose.yml` 里的 `collector` 服务（profile `collector`，默认不启动）以公开导出布局的 `collector/` 为构建上下文。双仓布局直接使用相邻采集端工作区。该镜像只包含 Node 工作区，真实采集需要原生运行的浏览器或 adb。

### 3.1 App 通道：加一台采集电脑

每台采集电脑运行**一个**节点，节点下可以挂多台模拟器。后端按设备派单：每台模拟器串行，不同模拟器并行；每台模拟器受到 100 秒间隔约束（确定已发送时，从服务器登记发送的时刻算起）；发送前失败的任务可以转给其他电脑的模拟器。加电脑、加模拟器都不需要改代码。

**1）后端准备（一次性）**

- 核对目标库的 049–053 基础迁移、054 设备详细状态及 055 五档频率。先迁移，再同时发布 API 与 Worker，随后升级采集端与管理页面。缺少 054 时连旧采集端的 `bindings/report` 也会返回 503 并停止领取；缺少 055 时无法保存非每周的 App 频率。见 [App 渠道说明](app-channel.md)。含旧版采集端时先设置 `APP_CHANNEL_TERMINAL_STALE_SECONDS=660`，待全部节点稳定按 60 秒上报后再改为 `180` 并重建 API 容器。
- 设置 `APP_CHANNEL_OPEN_TO_ALL_TENANTS=true`，或在 2.2 节的任一 App 名单变量中加入目标租户，并确认「App 采集」开关已打开。品牌只需启用平台，由系统按主备设置决定是否使用 App；094 执行前的旧版须为品牌单独开启 App 目标。
- 系统管理员在「设备管理」生成新终端授权码，填写名称、设备配额和有效期（默认 30 分钟）。将页面显示的激活命令交给该电脑的授权操作人。旧脚本可以继续调用 `POST /api/v1/admin/collector-app/nodes` 登记并单独轮换令牌。
- 一个节点默认最多登记 4 台不同的模拟器。这台电脑要接更多模拟器时，先调高上限：`PUT /api/v1/admin/collector-app/nodes/{nodeId}/max-devices`，请求体 `{"maxDevices": 8}`（1–64，不能低于已登记的台数）。超出上限的模拟器，它的绑定不会被登记。

**2）电脑环境**

- macOS（Apple Silicon，已有 launchd 常驻方法）；Linux / Windows 未测试。
- Node 24.x 与 pnpm 10.34.5（`node -v` 必须是 24）。
- Android SDK：`adb` 在 `PATH` 上，设置 `ANDROID_HOME`（或 `ANDROID_SDK_ROOT`）与 `JAVA_HOME`。
- 模拟器：Android 15、arm64-v8a、4k 页、系统语言 `zh-Hans-CN`、时区 `Asia/Shanghai`。每次启动模拟器后都要重设时区（`adb -s <serial> shell cmd alarm set-timezone Asia/Shanghai`），节点只检查、不修改。
- 每个 App 由人手动安装并登录。
- API 用服务器时间登记发送，采集端从响应的服务器时间和单调时钟判定租约。激活时两端时钟差超过 30 秒会提示，可继续使用。

**3）安装并激活采集端**

在采集端根目录安装依赖，再执行管理员提供的激活命令。远程 API 使用 HTTPS。

```bash
pnpm install --frozen-lockfile
pnpm --silent collector:app:activate --api https://api.example.com <授权码>
```

首次激活前会保存安装标识，超时后在原电脑用同一码原样重试。`ACTIVATION_CODE_INVALID` 需要管理员重新签发。命令输出终端名称和配额，凭证保存在本机。

**4）这台电脑的私有文件（都放在 Git 之外，路径里要有 `aivc/`）**

| 文件 / 目录 | 内容 |
|---|---|
| `~/.config/aivc/app-terminal/credentials.json` | 激活命令写入的凭证；目录 0700，文件 0600。可用 `APP_COLLECTOR_CREDENTIALS_FILE` 指定私有位置。 |
| `~/.config/aivc/app-node.env`（权限 600） | 环境变量，见下 |
| `~/aivc/app-bindings.json` | 这台电脑的设备与绑定，格式同采集端的 `apps/collector/app-bindings.json` |
| `~/aivc/app-contracts/` | 审核过的 App 界面合同，每个平台一个 `<platformCode>.json`（600），7 天内审核过；每台电脑都要有一份 |
| `~/aivc/app-evidence/` | 证据目录（发送账本、记录、截图）。只给这一台电脑用，不要共享、不要放在网络盘上 |

`app-bindings.json` 要点：

- `devices[].id` 是 AVD 名称（不是 adb 序列号），声明的系统版本、ABI、页大小、语言、时区要和真实模拟器一致，否则这台设备不会被使用。
- 每条绑定是“设备 × 平台 × 账号标签”。一个账号只登录在一台模拟器上；账号标签在**所有电脑之间**也建议保持唯一，方便排查。
- 不需要的平台把 `enabled` 设为 `false` 并写 `disabledReason`。

`app-node.env`：

```bash
APP_COLLECTOR_BINDINGS_FILE=/Users/<你>/aivc/app-bindings.json
APP_COLLECTOR_CONTRACT_DIR=/Users/<你>/aivc/app-contracts
APP_COLLECTOR_EVIDENCE_DIR=/Users/<你>/aivc/app-evidence
```

激活文件提供 API 地址、终端标识和令牌。兼容配置 `APP_COLLECTOR_API_URL`、`APP_COLLECTOR_NODE_ID`、`APP_COLLECTOR_NODE_TOKEN` 各自优先于文件里的对应值。4311 和 4312 是 Mock / 测试队列端口，会被拒绝。

**5）自检（可选）与首次运行**

```bash
# 在上述采集端仓库目录执行
set -a; source ~/.config/aivc/app-node.env; set +a
pnpm collector:app:check     # 只读：设备、App 版本、登录状态
pnpm collector:app:serve     # 第一次请在有人值守时前台运行
```

`check` 只是诊断，不是启动条件，不要把它包成“全部通过才启动”的脚本。

**5.1）查看设备和审批状态**

节点每 15 秒只读探测 AVD 与启动状态，设备变化时立即上报，每 60 秒上报全部启用的绑定。全部模拟器离线也会持续上报。系统管理员在「设备管理」查看终端、模拟器和平台绑定，以及最近上报时间。

配额内的新绑定默认根据健康状态自动批准。配额只限制可登记的不同设备数，同一设备可增加平台。希望人工核验的部署设置 `APP_CHANNEL_AUTO_APPROVE_BINDINGS=false` 并重建 API 容器；已有待批准、运营停用的绑定维持原状。对 `approvalPending=true` 的条目核对节点、AVD、平台和账号，然后调用 `POST /api/v1/admin/collector-app/bindings/{bindingId}/resume` 批准。超出配额的设备返回 `device_limit_exceeded`。发现未知设备先吊销终端凭证并核对绑定与审计记录，再为原终端重新授权。

**6）常驻运行（macOS）**

按采集端仓库 `docs/runbooks/app-channel-node.md` 的 launchd 示例创建 `~/Library/LaunchAgents/com.aivc.app-node.plist`（把工作目录设为本机的采集端仓库），然后：

```bash
launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/com.aivc.app-node.plist
launchctl bootout gui/$(id -u)/com.aivc.app-node   # 停止
```

停止时节点不再领新任务，正在进行的提问最多再等 10 分钟。

**7）需要人处理的情况**

- 登录失效、验证码、设备验证：节点只上报，这条绑定停止，直到有人在**那台电脑的模拟器上**处理完并在后台恢复该绑定。每台采集电脑都要能远程操作（屏幕共享，或经 SSH 隧道访问 VNC）。**不要**用任何自动化方式处理登录、验证码或设备验证，也不要改设备指纹。
- 模拟器掉线：第一版节点不会自动启动模拟器，也不会在重启后恢复语言和时区，会上报 `device_offline`，需要人处理。
- App 界面改版：该绑定会持续在发送前失败，后台告警（`GET /api/v1/admin/collector-app/alerts`）会列出，需要人手动停用并更新合同。

### 3.2 网页通道

网页采集于 2026-12-19 重做：网页节点在采集 Mac 上用 Camoufox 为每个账号固定一套设备身份，经 **App 节点协议**（`/internal/collector/app/*`，终端凭证，绑定 `channel=web`）领取网页任务，结果与 App 同结构、按网页渠道入库。任务有两类：品牌监控的网页任务，照常计费，依赖 091 与「网页采集」开关；系统管理员发起的测试运行，不计费，不进客户报表。094 执行后，网页端是千问、Kimi、文心一言的主渠道，也是其余国内平台的备用；文心一言没有备用，账号没备好就不采集。基础依赖迁移 090；发布顺序：090 → 同时发布 API / Worker → 后台发授权码、设备上限 ≥ 账号数 → 采集端 `collector:web:activate` / `serve`。登录与验证码由人在浏览器窗口里处理。环境参数与本机测试结论见采集端 `docs/12-19-web-camoufox-cn/results-and-environment.md`；生产环境尚未验证。旧的共享令牌网页通道（`/internal/collector/*`、`COLLECTOR_CHINA_SERVICE_TOKEN`）代码仍在但已不使用，它的运行手册已删除。采集端根目录的 `compose.yaml` 是 **Mock** 演示环境（API 4311），不是生产部署方式，生产采集不能指向 4311 / 4312。

## 4. 上线前必须完成

以下事项本仓库**没有**完成，部署到公网前必须处理：

1. **应用安全问题**：2026-11 的内部安全审计列出了上线前必须处理的五项问题（审计报告不在公开仓库中）。这五项在 2026-11-27 已有代码修复，验证只做到开发机（隔离测试库、本机开发库、本机运行的 API / Worker），上线前还要完成下面几件事。网络白名单和网关不能替代这些修复。
   - **已有的证据**（都来自 2026-11-27 的开发机）：源码与不需要数据库的进程内测试（845 个用例通过）。需要数据库的测试已在六个隔离测试库（Compose MySQL 8.4，执行了 001–052）上运行并通过，例外有两个：`GeminiAnswerPersistenceSqlTests` 没有运行（它只接受 33318 端口的专用实例），一个需要专用库的既有品牌研究用例被跳过。迁移 052 已在这六个隔离库（root）和本机开发库（应用账号，执行前有备份）上执行，回填结果符合预期。本机 API / Worker 已用新构建重启，健康检查为 200；用 HTTP 核对过：匿名 `GET /api/v1/auth/me` 返回 401；App 采集接口不带令牌时，请求体合法、损坏或超限（1.1 MB）都返回 401，带错误令牌加损坏的 JSON 也返回 401；带网页采集令牌时，损坏的 JSON 返回 400，超过上限的请求体返回 413。
   - **截至 2026-11-27 的验证边界**（后续设备接入记录见 [App 渠道说明](app-channel.md)）：当日没有任何一项在真实服务器、真实网关后面或用真实采集端验证过。开发机上后台接口的读取与设备上限接口的反例已用临时管理员会话验证过；开发机上也没有验证的：设备上限接口的成功写入；用真实节点令牌走 App 接口的 413；429 限流（开发环境按设计不生效）；手动采集和自定义计划时隙的积分预占与结算；品牌研究的 429（409 当晚已在本机真实页面验证）；真实 PDF 下的解析上限；真实采集端遇到待批准绑定、`device_limit_exceeded`、413、429 时的表现。迁移 052 没有在其他库上执行过。
   - App 设备接入的迁移与升级顺序见 3.1 节，其他模块的发布步骤见 2.5 节。
   - **发布前盘点**：自定义采集计划从发布后的下一个时隙开始扣积分，余额不足的时隙会被跳过；发布前在目标库盘点现有的自定义计划。
   - **前端配套**。发布包含品牌研究任务接管的 Web 版本。2026-11-27 本机预览已验证刷新后再次推荐收到 409、接管并取消原任务；每日额度 429 仍待运行态验证。见[注册引导说明](registration-onboarding.md)。
   - **终端接入**：系统管理员签发短期授权码，操作人激活采集电脑。053 的配额和人工审批切换见 3.1 节。
   - **仍未处理**：审计中优先级较低的其余事项没有在这一轮修复。
2. **反向代理链**：API 已支持受信转发头（2026-11-27，只有进程内测试，真实网关链路没有验证过）。上线前必须做完三件事：
   - 在 `deploy/.env` 里填 `FRONTEND_PROXY_IP`，并核对 `JOGEOAI_SUBNET`、`FORWARDED_LIMIT`（2.2 节）。
   - 按 2.4 节“转发头”配置网关：宿主机网关覆盖不受信来源的 `X-Forwarded-For`，只保留前端服务器带来的值；前端服务器覆盖浏览器带来的值。
   - 按 2.4 节的核对步骤确认 API 看到的是浏览器 IP，并且伪造的 `X-Forwarded-For` 不被采用。

   不配置时 API 不采用任何转发头，按 IP 的限流会把所有用户算作同一个地址。配置了受信网段但网关原样透传客户端的 `X-Forwarded-For` 时，客户端 IP 可以被伪造，这比不配置更糟。
3. **网关与 TLS**。按 2.4 节实测 `/api/*` 与网页采集路径的 IP 限制、App 采集接口的 401 / 413、激活接口的 4 KiB 上限和每分钟激活限额，确认 `/swagger`、`/openapi` 对公网关闭。未识别客户端地址时，普通采集接口跳过按 IP 限流，匿名激活仍对未知来源共用额度。真实网关后的行为需在目标环境验收。
4. **备份**：MySQL 与知识库数据卷的每日备份和异地保存。
5. **采集电脑联调**：多台电脑、多台模拟器同时连生产后端还没有实测过；先接一台电脑有人值守试跑，再逐台增加。

## 5. 验证记录

2026-11-20，Apple Silicon Mac，Docker 29.7.2（arm64），用公开仓库导出目录和隔离的 compose 项目实测：独立项目名、独立数据卷、API 端口 5390，没有碰本机 `jogeoai` 库和 5260。

| 项目 | 结果 |
|---|---|
| 构建 api、worker、mysql 镜像 | 成功 |
| 空库首次启动执行 001–051 | 全部成功，完成标记已写入，MySQL 没有重启；库中 125 张表 |
| `/health/live`、`/health/ready` | 200 |
| `/swagger/index.html` | 404（Production 关闭） |
| 匿名 `GET /api/v1/auth/me` | 401 |
| Worker | 启动并持续运行，日志显示 MySQL 连接与后台 Worker 已启动 |
| 采集端镜像（profile `collector`） | 成功（2026-11-20 重新构建，前两次因 Docker Hub 网络超时失败）：821 MB，Node v24.22.3，以 `node` 用户运行，`apps/{collector,api,worker}/dist` 都在；镜像内没有 adb、Chromium 或 Playwright 浏览器 |

实测中发现并已修复：镜像内 mysql 客户端默认 latin1，043 迁移在初始化时失败；失败后容器自动重启，又对**只迁移了一半的库**报告 healthy。现在客户端字符集固定为 utf8mb4，并用完成标记阻止这种情况。

上表的首次初始化实测止于 2026-11-20 的 051。当前镜像的迁移文件范围及 063 的推迟方式见 2.3 节；这里没有新版镜像空卷启动或 063 门槛的运行验收记录。

**没有验证的**：x86_64 服务器上的构建、真实生产服务器、网关与 HTTPS、从旧库导入数据（2.5 节）、真实采集任务端到端、多台采集电脑联合运行。

2026-11-27 补充（受信转发头）：`deploy/compose.yml` 固定了网络网段并给 api 传了三个 `ForwardedHeaders__*` 变量，只用 `docker compose … config` 检查过能正确展开，**没有启动容器**。固定网段后的网络创建、容器内看到的对端地址、Caddy / Nginx 的实际转发头，都没有验证过。
