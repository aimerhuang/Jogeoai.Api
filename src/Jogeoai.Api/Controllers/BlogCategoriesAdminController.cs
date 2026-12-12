namespace Jogeoai.Api.Controllers;

/// <summary>系统管理员维护官网文章分类；需要数据库迁移 065。</summary>
/// <param name="store">官网文章分类存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/blog-categories"), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class BlogCategoriesAdminController(IBlogCategoryStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>列出分类、各状态文章总数和已发布文章数，按排序值和名称排序。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<IReadOnlyList<BlogCategoryView>>(200)]
    public async Task<ActionResult<IReadOnlyList<BlogCategoryView>>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(cancellationToken));
    }

    /// <summary>创建分类。分类 slug 和名称分别唯一，冲突时返回 409。</summary>
    /// <param name="request">分类内容。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost, ProducesResponseType<BlogCategoryView>(201), ProducesResponseType(400), ProducesResponseType(409)]
    public async Task<ActionResult<BlogCategoryView>> Create([FromBody] BlogCategorySaveRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return StatusCode(StatusCodes.Status201Created, await store.CreateAsync(request, Actor(), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>保存分类。支持并发版本检查；分类内有已发布文章时更新 slug 返回 409。</summary>
    /// <param name="id">分类标识。</param>
    /// <param name="request">完整分类内容与并发版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{id:guid}"), ProducesResponseType<BlogCategoryView>(200), ProducesResponseType(400), ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<ActionResult<BlogCategoryView>> Update(Guid id, [FromBody] BlogCategorySaveRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.UpdateAsync(id, request, Actor(), cancellationToken));
    }

    /// <summary>删除分类。存在任意状态的文章引用时返回 409，可改为隐藏。</summary>
    /// <param name="id">分类标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpDelete("{id:guid}"), ProducesResponseType(204), ProducesResponseType(404), ProducesResponseType(409)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Execute(async () =>
        {
            await store.DeleteAsync(id, cancellationToken);
            return NoContent();
        });
    }

    private Guid Actor() => SessionAuthenticationMiddleware.GetContext(HttpContext)!.User.UserId;
}
