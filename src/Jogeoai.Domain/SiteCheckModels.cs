namespace Jogeoai.Domain;

/// <summary>官网 AI 可读性检测的结果。</summary>
/// <param name="Url">检测的地址（已补全协议）。</param>
/// <param name="FinalUrl">跳转后的首页地址；首页没有打开时为空。</param>
/// <param name="CheckedAt">检测时间；短时间内重复检测返回同一份结果。</param>
/// <param name="Reachable">检测程序是否读到了首页。</param>
/// <param name="Passed">通过的项数。</param>
/// <param name="Issues">有问题的项数。</param>
/// <param name="Unread">没读到的项数；三者合计 12。</param>
/// <param name="Items">12 项结果，次序固定。</param>
/// <param name="Crawlers">各爬虫能否访问首页（只依据 robots.txt）。</param>
/// <param name="Pages">实际抽查的页面，第一个是首页。</param>
/// <param name="HasLlmsTxt">是否有 llms.txt，不计入 12 项；没读到时为空。</param>
public sealed record SiteCheckResult(string Url, string? FinalUrl, DateTimeOffset CheckedAt, bool Reachable, int Passed, int Issues, int Unread,
    IReadOnlyList<SiteCheckItem> Items, IReadOnlyList<SiteCheckCrawler> Crawlers, IReadOnlyList<SiteCheckPageView> Pages, bool? HasLlmsTxt);

/// <summary>一项检测结果。</summary>
/// <param name="Key">稳定标识，例如 static_text。</param>
/// <param name="Group">所属分组：access 能不能进来、readable 能不能读到、content 内容够不够。</param>
/// <param name="Title">检测项名称。</param>
/// <param name="Status">pass 通过、issue 有问题、unread 没读到。</param>
/// <param name="Evidence">查到了什么。</param>
/// <param name="Advice">怎么改；只有 issue 时有值。</param>
public sealed record SiteCheckItem(string Key, string Group, string Title, string Status, string Evidence, string? Advice);

/// <summary>一个爬虫能否访问首页。</summary>
/// <param name="Name">robots.txt 里使用的名称。</param>
/// <param name="Vendor">所属公司或产品。</param>
/// <param name="Purpose">search 搜索和问答（计入结果）、training 模型训练（只说明）、reference 名称没有官方说明（仅供参考）。</param>
/// <param name="Allowed">robots.txt 是否允许；没读到 robots.txt 时为空。</param>
public sealed record SiteCheckCrawler(string Name, string Vendor, string Purpose, bool? Allowed);

/// <summary>抽查的一个页面。</summary>
/// <param name="Url">页面地址。</param>
/// <param name="Kind">home 首页、about 公司介绍、product 产品或服务、faq 常见问题、contact 联系方式。</param>
/// <param name="Status">read 已读、failed 读取失败、skipped 没有读取（robots.txt 不允许，或在其他域名）。</param>
/// <param name="TextLength">不运行脚本时的正文字数；没有读到时为空。</param>
public sealed record SiteCheckPageView(string Url, string Kind, string Status, int? TextLength);
