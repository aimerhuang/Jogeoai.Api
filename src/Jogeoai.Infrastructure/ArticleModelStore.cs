using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 文章写作模型列表（迁移 058 article_model_settings）的 MySQL 实现，显式 SQL。API Key 只经 <see cref="ListUsableAsync"/> 流向调用方，
/// 管理视图只返回末 4 位提示。未迁移时运行侧读取退回 deepseek-article 研究配置，管理读写返回 503。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="research">未迁移时退回读取 deepseek-article 配置。</param>
public sealed class ArticleModelStore(MySqlDatabase database, IResearchStore research) : IArticleModelStore
{
    private const int TableMissing = 1146;
    private const int DuplicateKey = 1062;
    private const int Deadlock = 1213;

    private const string ViewColumns = """
        BIN_TO_UUID(id), name, api_url, model, credential_hint,
        (credential IS NOT NULL AND credential <> ''), priority, enabled, disable_thinking, timeout_seconds, updated_at
        """;

    /// <summary>把 deepseek-article 研究配置映射为单个文章模型（升级前的固定行为：deepseek-flash、关闭思考）；未配置时为空列表。</summary>
    /// <param name="configuration">deepseek-article 研究配置。</param>
    public static IReadOnlyList<ArticleModelConfiguration> FromLegacy(ResearchProviderConfiguration? configuration)
        => configuration is null || string.IsNullOrWhiteSpace(configuration.Credential)
            ? []
            : [new ArticleModelConfiguration(Guid.Empty, ArticleModelRules.LegacyResearchProvider, configuration.ApiUrl,
                ArticleModelRules.LegacyModel, configuration.Credential, configuration.TimeoutSeconds, DisableThinking: true)];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArticleModelConfiguration>> ListUsableAsync(CancellationToken cancellationToken = default)
    {
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            if (await ArticleModelSchema.IsMigratedAsync(connection, null, cancellationToken))
            {
                try
                {
                    await using var command = new MySqlCommand($"""
                        SELECT BIN_TO_UUID(id), name, api_url, model, credential, timeout_seconds, disable_thinking
                        FROM article_model_settings
                        WHERE enabled = TRUE AND credential IS NOT NULL AND credential <> ''
                        ORDER BY priority, created_at, id
                        LIMIT {ArticleModelRules.MaxModels};
                        """, connection);
                    var models = new List<ArticleModelConfiguration>();
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        models.Add(new ArticleModelConfiguration(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                            reader.GetString(3), reader.GetString(4), Convert.ToInt32(reader.GetValue(5)), reader.GetBoolean(6)));
                    return models;
                }
                // The 058 rollback dropped the table after a positive probe: behave as if 058 was never applied.
                catch (MySqlException exception) when (exception.Number == TableMissing) { }
            }
        }
        return FromLegacy(await research.GetProviderConfigurationAsync(ArticleModelRules.LegacyResearchProvider, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArticleModelView>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        return await GuardAsync(() => ReadViewsAsync(connection, null, null, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<ArticleModelView> CreateAsync(ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default)
    {
        var normalized = ArticleModelRules.Normalize(write, creating: true);
        await using var connection = await OpenMigratedAsync(cancellationToken);
        var id = Guid.NewGuid();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await InsertAsync();
                break;
            }
            // On an empty table the locking COUNT only takes gap locks, which do not conflict with each other, so two concurrent
            // creates deadlock on their inserts (verified on MySQL 8.4). InnoDB rolled the victim back; replay it from the start.
            catch (MySqlException exception) when (exception.Number == Deadlock && attempt < 3) { }
        }
        return (await ReadViewsAsync(connection, null, id, cancellationToken)).Single();

        Task<bool> InsertAsync() => GuardAsync(async () =>
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            // Locking read over the whole (small) table serializes concurrent creates, so the 10-model limit holds.
            await using (var count = new MySqlCommand("SELECT COUNT(*) FROM article_model_settings FOR UPDATE;", connection, transaction))
                if (Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)) >= ArticleModelRules.MaxModels)
                    throw new CollectorStoreException(ArticleModelRules.LimitReachedCode, $"文章模型最多配置 {ArticleModelRules.MaxModels} 个。", 409);
            await using (var insert = new MySqlCommand("""
                INSERT INTO article_model_settings
                    (id, name, api_url, model, credential, credential_hint, priority, enabled, disable_thinking, timeout_seconds,
                     created_by, updated_by, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), @name, @url, @model, @credential, @hint, @priority, @enabled, @thinking, @timeout,
                        UUID_TO_BIN(@actor), UUID_TO_BIN(@actor), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, connection, transaction))
            {
                Bind(insert, normalized, actor);
                insert.Parameters.AddWithValue("@id", id.ToString());
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return true;
        });
    }

    /// <inheritdoc />
    public async Task<ArticleModelView> UpdateAsync(Guid id, ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default)
    {
        var normalized = ArticleModelRules.Normalize(write, creating: false);
        await using var connection = await OpenMigratedAsync(cancellationToken);
        await GuardAsync(async () =>
        {
            // An empty credential keeps the stored key and its hint.
            await using var update = new MySqlCommand("""
                UPDATE article_model_settings
                SET name = @name, api_url = @url, model = @model,
                    credential = COALESCE(@credential, credential), credential_hint = COALESCE(@hint, credential_hint),
                    priority = @priority, enabled = @enabled, disable_thinking = @thinking, timeout_seconds = @timeout,
                    updated_by = UUID_TO_BIN(@actor), updated_at = UTC_TIMESTAMP(6)
                WHERE id = UUID_TO_BIN(@id);
                """, connection);
            Bind(update, normalized, actor);
            update.Parameters.AddWithValue("@id", id.ToString());
            return await update.ExecuteNonQueryAsync(cancellationToken);
        });
        // Read back instead of trusting the affected-row count (found vs changed rows depends on the connection options).
        return (await ReadViewsAsync(connection, null, id, cancellationToken)).SingleOrDefault() ?? throw NotFound();
    }

    /// <inheritdoc />
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedAsync(cancellationToken);
        var deleted = await GuardAsync(async () =>
        {
            await using var delete = new MySqlCommand("DELETE FROM article_model_settings WHERE id = UUID_TO_BIN(@id);", connection);
            delete.Parameters.AddWithValue("@id", id.ToString());
            return await delete.ExecuteNonQueryAsync(cancellationToken);
        });
        if (deleted == 0) throw NotFound();
    }

    private async Task<MySqlConnection> OpenMigratedAsync(CancellationToken cancellationToken)
    {
        var connection = database.CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ArticleModelSchema.RequireAsync(connection, null, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (MySqlException exception) when (exception.Number == TableMissing) { throw ArticleModelSchema.Missing(); }
        catch (MySqlException exception) when (exception.Number == DuplicateKey)
        { throw new CollectorStoreException(ArticleModelRules.NameExistsCode, "已有同名的文章模型。", 409); }
    }

    private static void Bind(MySqlCommand command, ArticleModelNormalizedWrite write, Guid actor)
    {
        command.Parameters.AddWithValue("@name", write.Name);
        command.Parameters.AddWithValue("@url", write.ApiUrl);
        command.Parameters.AddWithValue("@model", write.Model);
        command.Parameters.AddWithValue("@credential", (object?)write.Credential ?? DBNull.Value);
        command.Parameters.AddWithValue("@hint", (object?)write.CredentialHint ?? DBNull.Value);
        command.Parameters.AddWithValue("@priority", write.Priority);
        command.Parameters.AddWithValue("@enabled", write.Enabled);
        command.Parameters.AddWithValue("@thinking", write.DisableThinking);
        command.Parameters.AddWithValue("@timeout", write.TimeoutSeconds);
        command.Parameters.AddWithValue("@actor", actor.ToString());
    }

    private static async Task<IReadOnlyList<ArticleModelView>> ReadViewsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid? id, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand($"""
            SELECT {ViewColumns} FROM article_model_settings
            {(id is null ? "" : "WHERE id = UUID_TO_BIN(@id)")}
            ORDER BY priority, created_at, id;
            """, connection, transaction);
        if (id is not null) command.Parameters.AddWithValue("@id", id.Value.ToString());
        var views = new List<ArticleModelView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            views.Add(new ArticleModelView(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), Convert.ToInt64(reader.GetValue(5)) != 0, Convert.ToInt32(reader.GetValue(6)),
                reader.GetBoolean(7), reader.GetBoolean(8), Convert.ToInt32(reader.GetValue(9)),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc))));
        return views;
    }

    private static CollectorStoreException NotFound() => new(ArticleModelRules.NotFoundCode, "文章模型不存在。", 404);
}
