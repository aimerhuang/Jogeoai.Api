using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 文章写作模型列表（后台「模型配置」页的「文章写作模型」区）：文章写作（含旧向导）、结构提取与智能微调按优先级从小到大调用这些模型，
/// 某个模型失败（接口错误、超时或输出未通过校验）时自动改用下一个启用的模型。只支持 OpenAI 兼容 Chat Completions；最多 10 个模型；
/// API Key 只写不回显，响应只含末 4 位提示。文章联网搜索不使用本列表，仍由 deepseek-article 配置决定。仅系统管理员可用：未登录 401、
/// 非系统管理员 403；依赖迁移 058，未执行时返回 503 ARTICLE_MODEL_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">文章模型存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController]
[Route("api/v1/admin/article-models")]
public sealed class ArticleModelsController(IArticleModelStore store, IResearchStore adminStore) : ControllerBase
{
    /// <summary>按优先级（数字越小越先调用，同值按创建时间）列出全部文章写作模型，不含 API Key。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet]
    [ProducesResponseType(typeof(ArticleModelView[]), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<ArticleModelView>>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return Ok(await store.ListAsync(cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 新增文章写作模型并返回其视图（201）。API Key 必填；字段无效 400 INVALID_ARTICLE_MODEL，重名 409 ARTICLE_MODEL_NAME_EXISTS，
    /// 已有 10 个模型时 409 ARTICLE_MODEL_LIMIT_REACHED。
    /// </summary>
    /// <param name="request">模型名称、接口地址、模型名、API Key、优先级、启用、关闭思考与超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost]
    [ProducesResponseType(typeof(ArticleModelView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ArticleModelView>> Create([FromBody] ArticleModelWrite? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null) return EmptyBody();
        try { return StatusCode(StatusCodes.Status201Created, await store.CreateAsync(request, Actor(), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 修改文章写作模型（含启停与优先级）并返回新视图。API Key 留空表示保留原 Key；不存在 404 ARTICLE_MODEL_NOT_FOUND，
    /// 字段无效 400 INVALID_ARTICLE_MODEL，重名 409 ARTICLE_MODEL_NAME_EXISTS。
    /// </summary>
    /// <param name="id">模型标识。</param>
    /// <param name="request">修改后的完整字段；API Key 可留空。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(ArticleModelView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ArticleModelView>> Update(Guid id, [FromBody] ArticleModelWrite? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null) return EmptyBody();
        try { return Ok(await store.UpdateAsync(id, request, Actor(), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>删除文章写作模型（已生成文章的版本记录只保存模型名文本，不受影响）。不存在 404 ARTICLE_MODEL_NOT_FOUND。</summary>
    /// <param name="id">模型标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            await store.DeleteAsync(id, cancellationToken);
            return NoContent();
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private Guid Actor() => SessionAuthenticationMiddleware.GetContext(HttpContext)!.User.UserId;
    private ObjectResult EmptyBody()
        => BadRequest(new { error = new { code = ArticleModelRules.InvalidCode, message = "请求体不能为空。" } });
    private ObjectResult Error(CollectorStoreException exception) => StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception));
}
