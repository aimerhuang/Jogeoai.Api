# 官网文章与分类管理

官网文章是全站内容，由系统管理员维护。首页从公开 JSON 接口读取最新文章，文章列表、详情和收录文件由 API 直接生成。前端后台现有编辑页使用 Markdown 文本框。

## 部署与回滚

1. 使用应用账号和 `mysql --default-character-set=utf8mb4` 先执行 [061](../db/migrations/061_blog_articles.sql)，再执行 [065](../db/migrations/065_blog_articles_cms.sql)。两项迁移都支持重放。若旧文章占用 `category` 或 `videos`，065 在创建业务表前拒绝执行，需先处理地址冲突。
2. 发布 API。仅有 061 时，管理接口返回 503 `BLOG_SCHEMA_NOT_MIGRATED` 并提示 065。公开文章和图片按 061 读取，分类页和视频返回 404。缺少 061 时，后台提示 061，公开列表为空。
3. nginx 将 `/blog`、`/blog/*`、`/sitemap.xml`、`/robots.txt`、`/llms.txt` 转给 API；`/blog.css` 来自前端静态目录。对视频上传路径 `/api/v1/admin/blog-articles/videos` 设置 `client_max_body_size 101m`，图片上传路径至少 11m。视频读取代理须传递 Range，可关闭响应缓冲。Worker 无需发布。
4. 回滚时先回退 API，再执行 [065 回滚脚本](../db/migrations/rollback/065_blog_articles_cms_rollback.sql)。有文章引用分类时脚本拒绝执行。回滚会删除分类、视频元数据和文章新增字段；061 的文章、图片及对象存储文件保留。061 另有[回滚脚本](../db/migrations/rollback/061_blog_articles_rollback.sql)。

`Blog:SiteUrl` 用于 canonical、结构化数据与收录文件，默认 `https://jogeoai.com`。`Blog:SiteName` 控制站点名称，`Blog:SiteDescription` 为 llms.txt 的可选简介（最多 300 字）。`Blog:StylesheetUrl` 默认 `/blog.css`，开发时可指向 Vite 的 `/src/blog/blog.css`。

## 管理接口

所有接口均须通过系统管理员会话。未登录返回 401，权限不足返回 403。图片和视频上传接口在读取 multipart 请求体之前完成这项校验（授权过滤器 `SystemAdministratorBeforeBinding`），非管理员不会让服务器先接收文件。文章接口前缀为 `/api/v1/admin/blog-articles`，分类接口前缀为 `/api/v1/admin/blog-categories`。

| 方法与路径（相对于接口前缀） | 行为 |
| --- | --- |
| 文章 GET / | `status`、`categoryId` 可选，按更新时间倒序，`cursor` 翻页，`limit` 最大 100。 |
| 文章 GET /{id}、POST /、PUT /{id} | 详情、新建草稿、完整替换。返回 `updatedAt`，编辑时用 `expectedUpdatedAt` 检查并发。 |
| 文章 POST /{id}/publish、POST /{id}/unpublish | 发布、下线。首次发布时间保留，发布过的 slug 锁定。 |
| 文章 DELETE /{id} | 仅草稿可删除。 |
| 文章 POST /images | multipart 的 `file` 按文件头识别，GIF ≤10 MiB，PNG、JPEG、WebP ≤5 MiB。超限返回 413 `BLOG_IMAGE_TOO_LARGE`。 |
| 文章 POST /videos | multipart 的 `file` 为 MP4 或 WebM，≤100 MiB。MP4 须有完整的 ftyp 盒，主品牌或兼容品牌属于浏览器可播放的 MP4（isom、mp41/mp42、avc1 等）；HEIC、AVIF、QuickTime、3GP 等同样使用 ftyp 的格式返回 415。可选整数 `width`、`height`（1–8192）和 `durationSeconds`（1–86400）。返回 201 及 `videoId`、`url`、文件类型、长度与展示信息。 |
| 分类 GET /、POST /、PUT /{id}、DELETE /{id} | 列表含所有状态文章数、已发布数和地址锁定状态。编辑接受 `expectedUpdatedAt`，使用中无法删除（409），有当前已发布文章时无法修改地址（409）。 |

标题与 SEO 标题最多 80 字，摘要与 SEO 描述最多 160 字，正文最多 100000 字符。文章和分类的 slug 为 3–80 个小写字母、数字或单个连接符，保留 `images`、`page`、`category`、`videos`。封面地址必须引用本站已上传图片。文章保存时须带上要保留的全部字段，包括以下可选字段。旧版编辑页保存会清空其未回传的新字段。

| 字段 | 规则 |
| --- | --- |
| `keywords` | 最多 10 个，每个至多 20 字，去除首尾空白、空项并按大小写不敏感去重。不能含中英文逗号或控制字符（返回 400），多个词请分开填写。 |
| `categoryId` | 至多一个分类，须存在；允许选择隐藏分类。 |
| `coverAlt`、`authorName` | 封面替代文字最多 120 字，署名最多 40 字。署名为空时 Article 的 author 为站点组织。 |

## 正文与媒体

正文保存为 Markdown，同次保存生成经过校验的 HTML。迁移不会重新渲染旧快照。现有标题、列表、表格、引用和代码继续可用；h1 输出为 h2。普通原始 HTML 按文本显示，直接粘贴 iframe 会返回 400。仅支持站内文章图片和允许的链接协议。

```markdown
~~已取消的说明~~

![替代文字](/blog/images/0123456789abcdef0123456789abcdef.gif "图片说明")

:::tip
这里可以写 **Markdown**。也支持 note、warning。
:::

::video{src="/blog/videos/0123456789abcdef0123456789abcdef.mp4" title="演示"}
::video{src="https://cdn.example.com/demo.webm" title="演示"}
::video{provider="bilibili" id="BV1xx411c7mu"}
::video{provider="youtube" id="dQw4w9WgXcQ"}
::video{provider="tencent" id="x0012abcd34"}
```

图片单独成段且带引号说明时生成 figure 和 figcaption。视频写在单独一行，示例里的站内 ID 要替换为上传结果；可选 `poster` 必须指向本站已上传的图片。平台 iframe 的播放器地址由服务器生成。外部文件直链须为 HTTPS。`title` 为空或只有空白时视为未填写，不输出空标题、空观看链接或空说明。视频服务保持原文件格式，不进行转码。

## 公开页面与收录

| 路径 | 内容与缓存 |
| --- | --- |
| `GET /api/v1/public/blog-articles?limit=3` | 1–12 篇最新已发布文章。已有关键信息外增加可选 `categorySlug`、`categoryName`、`coverAlt`。 |
| `/blog`、`/blog/category/{slug}` | 每页 12 篇，支持 `?page=2`。只有可见且有已发布文章的分类才在导航、分类页和网站地图中出现。 |
| `/blog/{slug}` | 服务端 HTML、canonical、Open Graph、关键词、RSS 和 Markdown alternate、带可见分类的面包屑以及 Article JSON-LD。有视频且有 poster 或文章封面时输出 VideoObject。 |
| `/blog/{slug}.md` | 标题、摘要、元数据、Markdown 正文。已渲染的视频指令转为观看链接。返回 `text/markdown`、指向 HTML 的 canonical Link 及 `X-Robots-Tag: noindex`。 |
| `/blog/rss.xml` | RSS 2.0，含最近 20 篇已发布文章、摘要、可见分类以及封面 enclosure。 |
| `/llms.txt` | 可选站点简介，按可见分类组织最多 200 篇已发布文章，链接到 Markdown，缓存 3600 秒。截取后没有文章的分类不输出小节；摘要为空的文章只列标题链接。`/blog/{slug}.md` 中行首像列表、表格或标题下划线的摘要会被转义。 |
| `/sitemap.xml`、`/robots.txt` | 网站地图含首页、文章、列表与可见非空分类；robots 声明 sitemap。 |
| `/blog/images/{file}`、`/blog/videos/{file}` | 文件名只接受小写 32 位十六进制 ID，大写写法返回 404；扩展名须匹配实际类型。媒体使用一年 immutable 缓存、nosniff 和 sandbox CSP。视频支持 GET/HEAD、单段 Range（206）和越界响应（416）。对象存储中的文件比记录短时返回 404，不会中途断开连接。 |

草稿、下线、未知文章和不可见的分类页均返回 404，缓存 60 秒。隐藏分类后，已发布文章仍可访问，公开接口和页面省略其分类信息。文章页面正常缓存 300 秒。

## CMS 验收（2026-12-03）

独立 MySQL 8.4.11 与临时 API 已验证 061 降级、065 重放及回滚、隔离管理员登录与发布、图片与视频上传、Range 和全部公开收录输出。180 项定向测试通过，无跳过。两个项目的类型已同步。共享库执行 065、生产 nginx 及生产管理员写入未验证。详细命令与结果见[任务验收记录](../.trellis/tasks/archive/2026-12/12-03-blog-articles-cms/verification.md)。

## 验证记录（2026-12-02）

- `dotnet build Jogeoai.slnx` 0 警告 0 错误。
- 定向单测：`BlogTests`、`SessionAuthorizationEndpointTests`、`SessionMiddlewareBypassTests`、`ContentImage*` 通过。
- `BlogStoreSqlTests`：需环境变量 `JOGEOAI_BLOG_TEST_CONNECTION`，库名必须以 `jogeoai_blog_` 开头；已在本机隔离库通过（完整生命周期、游标、删除限制、slug 冲突）。
- 隔离库 curl：临时 API 连接隔离库，经真实 `BlogStore` 写入已发布 / 草稿 / 已下线各一篇。已发布文章页 200 且含 h1、canonical、两段 JSON-LD（`</script>` 已转义）、带宽高的懒加载图片；草稿、已下线、不存在的 slug 与越界页 404；sitemap 与公开接口只含已发布文章；图片返回 immutable 缓存头；匿名访问管理接口 401。
- 未验证：共享库执行 061、真实管理员会话下的后台写入、生产 nginx 转发。
